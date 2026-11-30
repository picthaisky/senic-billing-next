using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using SenicBilling.Domain.Entities;
using SenicBilling.Infrastructure.Data;
using SenicBilling.Infrastructure.Entitlements;

namespace SenicBilling.Infrastructure.Payments;

/// <summary>
/// What every path that changes a tenant's plan has in common: free checkout, a confirmed online
/// payment, and an operator's mark-paid. All of them lock the tenant and then the subscription,
/// read both again, accept only a Pending subscription, and never lift a suspension. None of them
/// runs for a tenant whose plan the platform decides (IEntitlementService.IsManagedByPlatform):
/// it would change fields that no longer decide anything. An operator who assigns a plan locks the
/// tenant too.
/// </summary>
public static class SubscriptionBilling
{
    public const string Pending = "Pending";
    public const string Active = "Active";
    public const string Paid = "Paid";

    /// <summary>Null when the provider has no transactions (the in-memory provider of the unit tests).</summary>
    public static async Task<IDbContextTransaction?> BeginAsync(SenicBillingDbContext db, CancellationToken ct) =>
        db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;

    /// <summary>
    /// Holds the tenant row until the transaction ends. Always lock the tenant before the
    /// subscription. NO KEY UPDATE does not stop other work from adding rows for this tenant.
    /// </summary>
    public static async Task LockTenantAsync(SenicBillingDbContext db, Guid tenantId, CancellationToken ct)
    {
        if (db.Database.IsNpgsql())
            await db.Database.ExecuteSqlAsync(
                $"""SELECT 1 FROM "Tenants" WHERE "Id" = {tenantId} FOR NO KEY UPDATE""", ct);
    }

    public static async Task LockSubscriptionAsync(SenicBillingDbContext db, Guid subscriptionId, CancellationToken ct)
    {
        if (db.Database.IsNpgsql())
            await db.Database.ExecuteSqlAsync(
                $"""SELECT 1 FROM "TenantSubscriptions" WHERE "Id" = {subscriptionId} FOR NO KEY UPDATE""", ct);
    }

    /// <summary>Lock a charge record last: after the tenant and the subscription, when those are locked too.</summary>
    public static async Task LockChargeRecordAsync(SenicBillingDbContext db, string chargeId, CancellationToken ct)
    {
        if (db.Database.IsNpgsql())
            await db.Database.ExecuteSqlAsync(
                $"""SELECT 1 FROM "GatewayChargeRecords" WHERE "ChargeId" = {chargeId} FOR NO KEY UPDATE""", ct);
    }

    /// <summary>
    /// Whether the tenant is suspended or inactive. Its own fields always count, because they are
    /// what an activation would overwrite. The platform's entitlement counts when it is enforced.
    /// </summary>
    public static async Task<bool> IsBlockedAsync(
        IEntitlementService entitlements, Tenant tenant, CancellationToken ct) =>
        !EntitlementService.FromLegacy(tenant).MayWork ||
        !(await entitlements.GetAccessAsync(tenant.Id, ct)).MayWork;

    public static int Months(string billingCycle) =>
        string.Equals(billingCycle, "Yearly", StringComparison.OrdinalIgnoreCase) ? 12 : 1;

    /// <summary>
    /// Gives the tenant a Pending purchase that is now paid, online or confirmed by an operator.
    /// One billing period is added after the time the tenant still has. The end date written at
    /// checkout is not used: the tenant may have paid for more time since then. The caller holds
    /// both locks, and has checked that the purchase is Pending and the tenant is not blocked.
    /// </summary>
    public static void ActivatePurchase(Tenant tenant, TenantSubscription subscription, string status, DateTime utcNow)
    {
        var from = tenant.SubscriptionValidUntil is { } until && until > utcNow ? until : utcNow;
        subscription.StartDate = utcNow;
        subscription.EndDate = from.AddMonths(Months(subscription.BillingCycle));
        ApplyPlan(tenant, subscription, status, utcNow);
    }

    /// <summary>
    /// Gives the tenant the subscription's plan. The caller has checked that the tenant is not
    /// blocked, so IsActive is already true and is never written here.
    /// </summary>
    public static void ApplyPlan(Tenant tenant, TenantSubscription subscription, string status, DateTime utcNow)
    {
        subscription.Status = status;
        subscription.UpdatedAt = utcNow;

        tenant.CurrentPlanId = subscription.PlanId;
        tenant.SubscriptionValidUntil = subscription.EndDate;
        tenant.SubscriptionStatus = Active;
        tenant.UpdatedAt = utcNow;
    }

    /// <summary>
    /// The amount, in satang, the subscription's charge was created with. A subscription started
    /// before that amount was stored uses the audit record written when its charge was created.
    /// Null when the amount cannot be established without doubt.
    /// </summary>
    public static async Task<long?> ExpectedSatangAsync(
        SenicBillingDbContext db, TenantSubscription subscription, CancellationToken ct)
    {
        if (subscription.ChargedAmountSatang is { } stored) return stored;

        var entityId = subscription.Id.ToString();
        var records = await db.AuditLogs.AsNoTracking()
            .Where(a => a.TenantId == subscription.TenantId &&
                        a.Action == "InitiateSubscriptionPromptPay" &&
                        a.EntityName == nameof(TenantSubscription) &&
                        a.EntityId == entityId)
            .Select(a => a.NewValues)
            .ToListAsync(ct);

        var amounts = records
            .Select(json => RecordedSatang(json, subscription.OmiseChargeId))
            .OfType<long>()
            .Distinct()
            .ToList();
        return amounts.Count == 1 ? amounts[0] : null;
    }

    private static long? RecordedSatang(string? json, string? chargeId)
    {
        if (string.IsNullOrWhiteSpace(json) || string.IsNullOrEmpty(chargeId)) return null;
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object &&
                   root.TryGetProperty("ChargeId", out var id) &&
                   id.ValueKind == JsonValueKind.String &&
                   id.GetString() == chargeId &&
                   root.TryGetProperty("Amount", out var amount) &&
                   amount.ValueKind == JsonValueKind.Number &&
                   amount.TryGetDecimal(out var value)
                ? Application.Services.GatewayCharges.ToSatang(value)
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
