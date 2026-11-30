using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SenicBilling.Domain.Entities;
using SenicBilling.Infrastructure.Entitlements;

namespace SenicBilling.API.PlatformIntegration;

/// <summary>
/// The legacy import: listLegacyPlans and TenantState.legacy. Read-only. The platform creates its
/// plans from /legacy/plans and gives each imported tenant the subscription its legacy block
/// describes, then EnforceEntitlements is switched on. Everything here is derived through the
/// rules legacy mode enforces (<see cref="EntitlementService.FromLegacy"/>, through
/// <see cref="EntitlementService.LegacyLimits"/> and <see cref="EntitlementService.LegacyStatus"/>), so
/// the entitlement made from it lets every tenant do exactly what it does today.
/// </summary>
public partial class PlatformIntegrationController
{
    /// <summary>
    /// The legacy plan of a tenant with no CurrentPlanId: legacy mode applies no limit to it. Every
    /// tenant that the platform created has no plan, so this is not proof that a tenant is older
    /// than the platform.
    /// Always listed, so that a tenant whose plan is removed later (the foreign key sets null)
    /// still names a code the platform has.
    /// </summary>
    public const string NoPlanCode = "no-plan";
    public const string NoPlanName = "No plan (no limits)";

    private const string LegacyPlanCodePrefix = "plan-";

    // ── listLegacyPlans ─────────────────────────────────────────────────────

    [HttpGet("legacy/plans")]
    public async Task<IActionResult> ListLegacyPlans(CancellationToken ct)
    {
        // Retired plans (IsActive = false) are listed too: tenants may still be on them.
        var plans = await dbContext.SubscriptionPlans.AsNoTracking()
            .OrderBy(p => p.MonthlyPrice).ThenBy(p => p.Id)
            .ToListAsync(ct);

        var items = plans.Select(ToLegacyPlan).Append(NoPlan()).ToList();
        return Ok(new LegacyPlanListDto(items));
    }

    // ── legacy helpers ──────────────────────────────────────────────────────

    /// <summary>
    /// Derived from the plan's Id, never from its name (operators edit names): the whole Id, so
    /// two plans can never share a code (the seeded plans share their first eight hex digits).
    /// "plan-" + 32 lowercase hex digits = 37 characters.
    /// </summary>
    private static string LegacyPlanCode(SubscriptionPlan? plan) =>
        plan is null ? NoPlanCode : LegacyPlanCodePrefix + plan.Id.ToString("N");

    /// <summary>Every limit key of the capabilities, as legacy mode applies the plan; unlimited is -1.</summary>
    private static Dictionary<string, long> LegacyLimits(SubscriptionPlan? plan)
    {
        var (maxUsers, maxDocumentsPerMonth) = EntitlementService.LegacyLimits(plan);
        return new Dictionary<string, long>
        {
            [EntitlementService.LimitMaxUsers] = maxUsers ?? -1,
            [EntitlementService.LimitMaxDocumentsPerMonth] = maxDocumentsPerMonth ?? -1
        };
    }

    private static LegacyPlanDto ToLegacyPlan(SubscriptionPlan plan) => new()
    {
        Code = LegacyPlanCode(plan),
        Name = string.IsNullOrWhiteSpace(plan.Name) ? LegacyPlanCode(plan) : plan.Name,
        MonthlyPrice = NotNegative(plan.MonthlyPrice),
        // Checkout charges the yearly price only when it is above zero (otherwise the monthly
        // price buys a year), so 0 is a yearly price only on a free plan; otherwise there is none.
        YearlyPrice = plan.YearlyPrice > 0m ? plan.YearlyPrice : plan.MonthlyPrice <= 0m ? 0m : null,
        Limits = LegacyLimits(plan),
        // SubscriptionPlan.Features is text for the pricing cards; nothing gates on it and the
        // capabilities declare no feature keys.
        Features = [],
        IsActive = plan.IsActive
    };

    private static LegacyPlanDto NoPlan() => new()
    {
        Code = NoPlanCode,
        Name = NoPlanName,
        MonthlyPrice = 0m,
        YearlyPrice = null,
        Limits = LegacyLimits(null),
        Features = [],
        IsActive = false // never offered: only tenants that have no plan are on it
    };

    /// <summary>The legacy block of each tenant, keyed by tenant id; plans and subscriptions read in two queries.</summary>
    private async Task<Dictionary<Guid, LegacySubscriptionDto?>> LegacySubscriptionsAsync(
        IReadOnlyCollection<Tenant> tenants, CancellationToken ct)
    {
        var planIds = tenants.Select(t => t.CurrentPlanId).OfType<Guid>().Distinct().ToList();
        var plans = await dbContext.SubscriptionPlans.AsNoTracking()
            .Where(p => planIds.Contains(p.Id))
            .ToDictionaryAsync(p => p.Id, ct);

        // Paid subscription rows, as the checkout status treats them ("Active" or "Paid");
        // Pending rows are not in force yet.
        var tenantIds = tenants.Select(t => t.Id).ToList();
        var paid = await dbContext.TenantSubscriptions.AsNoTracking()
            .Where(s => tenantIds.Contains(s.TenantId) && (s.Status == "Active" || s.Status == "Paid"))
            .ToListAsync(ct);
        var now = DateTime.UtcNow; // one instant for the whole answer

        return tenants.ToDictionary(t => t.Id, t =>
        {
            // A plan id that resolves to nothing is no plan, as legacy mode's Include sees it.
            var plan = t.CurrentPlanId is { } planId ? plans.GetValueOrDefault(planId) : null;
            var current = plan is null
                ? null
                : paid.Where(s => s.TenantId == t.Id && s.PlanId == plan.Id)
                    .OrderByDescending(s => s.EndDate)
                    .ThenByDescending(s => s.StartDate)
                    .ThenByDescending(s => s.CreatedAt)
                    .ThenBy(s => s.Id)
                    .FirstOrDefault();
            return (LegacySubscriptionDto?)ToLegacy(t, plan, current, now);
        });
    }

    private static LegacySubscriptionDto ToLegacy(
        Tenant tenant, SubscriptionPlan? plan, TenantSubscription? current, DateTime utcNow)
    {
        // Every place that renews treats anything but "Yearly" as a month.
        string? cycle = current is null
            ? null
            : string.Equals(current.BillingCycle, "Yearly", StringComparison.OrdinalIgnoreCase) ? "Yearly" : "Monthly";
        var status = EntitlementService.LegacyStatus(tenant);

        return new LegacySubscriptionDto
        {
            PlanCode = LegacyPlanCode(plan),
            Status = status,
            ValidUntil = LegacyValidUntil(tenant, status, utcNow),
            BillingCycle = cycle,
            Price = plan is null || cycle is null ? null : NotNegative(RenewalPrice(plan, cycle))
        };
    }

    /// <summary>
    /// The end legacy mode puts on the tenant today. It puts none on a tenant that works: nothing
    /// reads SubscriptionValidUntil to block it (<see cref="EntitlementService.FromLegacy"/>) and
    /// nothing moves the status when the date passes, so the date of every tenant that signed up or
    /// was created in the old console (Active for 30 days) and never checked out has simply passed.
    /// The platform makes an end date
    /// and a blockAfter of validUntil (the end itself for a trial, the end plus its grace otherwise)
    /// and its clock expires a running subscription whose end has passed, so such a date would cut
    /// the tenant off the moment EnforceEntitlements is switched on. A working tenant's date that is
    /// not after <paramref name="utcNow"/> is therefore null ("no end today"); a later one is kept,
    /// so the platform bills the renewal from it. A blocked (Suspended) tenant keeps its true date:
    /// its status already stops it. A tenant created by the platform has no date. PostgreSQL keeps microseconds: the date is cut the same way so a
    /// newly created tenant's first answer equals every later one.
    /// </summary>
    private static DateTime? LegacyValidUntil(Tenant tenant, string legacyStatus, DateTime utcNow)
    {
        var until = ToMicroseconds(ToUtc(tenant.SubscriptionValidUntil));
        if (legacyStatus == EntitlementService.LegacyBlockedStatus) return until;
        return until > utcNow ? until : null;
    }

    /// <summary>The amount checkout charges for one cycle of the plan (TenantSubscriptionController.Checkout).</summary>
    private static decimal RenewalPrice(SubscriptionPlan plan, string cycle) =>
        cycle == "Yearly" && plan.YearlyPrice > 0m ? plan.YearlyPrice : plan.MonthlyPrice;

    /// <summary>The plan screens refuse negative prices; the contract does too.</summary>
    private static decimal NotNegative(decimal value) => value < 0m ? 0m : value;
}
