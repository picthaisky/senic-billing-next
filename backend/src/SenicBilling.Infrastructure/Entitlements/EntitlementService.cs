using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using SenicBilling.Domain.Entities;
using SenicBilling.Domain.Enums;
using SenicBilling.Infrastructure.Data;

namespace SenicBilling.Infrastructure.Entitlements;

public sealed class EntitlementService : IEntitlementService
{
    public const string LimitMaxUsers = "max_users";
    public const string LimitMaxDocumentsPerMonth = "max_documents_per_month";

    private static readonly HashSet<string> WorkingStatuses =
        new(StringComparer.OrdinalIgnoreCase) { "Trial", "Active", "PastDue" };

    private readonly SenicBillingDbContext _db;
    private readonly PlatformIntegrationOptions _options;
    private readonly TimeProvider _clock;

    public EntitlementService(
        SenicBillingDbContext db,
        IOptions<PlatformIntegrationOptions> options,
        TimeProvider? clock = null)
    {
        _db = db;
        _options = options.Value;
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>The legacy behaviour, for code that is built by hand without a service container.</summary>
    public static EntitlementService Legacy(SenicBillingDbContext db) =>
        new(db, Options.Create(new PlatformIntegrationOptions()));

    /// <summary>
    /// The registered service, or the legacy behaviour when none is registered
    /// (controllers and workers constructed directly, as the existing tests do).
    /// </summary>
    public static IEntitlementService Resolve(IServiceProvider? services, SenicBillingDbContext db) =>
        services?.GetService<IEntitlementService>() ?? Legacy(db);

    public bool SnapshotMode => _options.EnforceEntitlements;

    private DateTime UtcNow => _clock.GetUtcNow().UtcDateTime;

    public async Task<TenantAccess> GetAccessAsync(Guid tenantId, CancellationToken ct = default)
    {
        if (UsesLegacyFields(tenantId))
        {
            var tenant = await _db.Tenants
                .AsNoTracking()
                .Include(t => t.CurrentPlan)
                .FirstOrDefaultAsync(t => t.Id == tenantId, ct);
            return FromLegacy(tenant);
        }

        var entitlement = await _db.TenantEntitlements
            .AsNoTracking()
            .FirstOrDefaultAsync(e => e.TenantId == tenantId, ct);
        return FromSnapshot(entitlement, UtcNow);
    }

    public async Task<EntitlementState> GetStateAsync(Guid tenantId, CancellationToken ct = default) =>
        (await GetStatesAsync([tenantId], ct))[tenantId];

    public async Task<IReadOnlyDictionary<Guid, EntitlementState>> GetStatesAsync(
        IReadOnlyCollection<Guid> tenantIds, CancellationToken ct = default)
    {
        var ids = tenantIds.Distinct().ToList();
        var legacyIds = ids.Where(UsesLegacyFields).ToList();
        var snapshotIds = ids.Except(legacyIds).ToList();

        var tenants = legacyIds.Count == 0
            ? []
            : await _db.Tenants.AsNoTracking()
                .Include(t => t.CurrentPlan)
                .Where(t => legacyIds.Contains(t.Id))
                .ToDictionaryAsync(t => t.Id, ct);
        var entitlements = snapshotIds.Count == 0
            ? []
            : await _db.TenantEntitlements.AsNoTracking()
                .Where(e => snapshotIds.Contains(e.TenantId))
                .ToDictionaryAsync(e => e.TenantId, ct);
        var now = UtcNow;

        return ids.ToDictionary(id => id, id => UsesLegacyFields(id)
            ? StateFromLegacy(tenants.GetValueOrDefault(id))
            : StateFromSnapshot(entitlements.GetValueOrDefault(id), now));
    }

    public async Task<IReadOnlyDictionary<Guid, TenantAccess>> GetAccessForAllTenantsAsync(CancellationToken ct = default)
    {
        var tenants = await _db.Tenants
            .AsNoTracking()
            .Include(t => t.CurrentPlan)
            .ToListAsync(ct);

        if (!SnapshotMode)
            return tenants.ToDictionary(t => t.Id, t => FromLegacy(t));

        var entitlements = await _db.TenantEntitlements
            .AsNoTracking()
            .ToDictionaryAsync(e => e.TenantId, ct);
        var now = UtcNow;

        return tenants.ToDictionary(
            t => t.Id,
            t => UsesLegacyFields(t.Id)
                ? FromLegacy(t)
                : FromSnapshot(entitlements.GetValueOrDefault(t.Id), now));
    }

    public async Task<EntitlementDecision> CheckCanCreateDocumentAsync(Guid tenantId, CancellationToken ct = default)
    {
        var access = await GetAccessAsync(tenantId, ct);
        if (!access.MayWorkExactStatus)
            return new EntitlementDecision(EntitlementDenial.TenantBlocked, access.PlanName);

        if (access.MaxDocumentsPerMonth is not { } limit)
            return EntitlementDecision.Allow;

        var current = await CountDocumentsThisMonthAsync(tenantId, ct);
        return current >= limit
            ? new EntitlementDecision(EntitlementDenial.LimitReached, access.PlanName, limit, current)
            : EntitlementDecision.Allow;
    }

    public async Task<EntitlementDecision> CheckCanAddUserAsync(Guid tenantId, CancellationToken ct = default)
    {
        var access = await GetAccessAsync(tenantId, ct);

        // The legacy code never looked at the tenant's status when adding a user; that stays
        // true for as long as the legacy fields are in force.
        if (!access.MayWork && !UsesLegacyFields(tenantId))
            return new EntitlementDecision(EntitlementDenial.TenantBlocked, access.PlanName);

        if (access.MaxUsers is not { } limit)
            return EntitlementDecision.Allow;

        var current = await CountActiveUsersAsync(tenantId, ct);
        return current >= limit
            ? new EntitlementDecision(EntitlementDenial.LimitReached, access.PlanName, limit, current)
            : EntitlementDecision.Allow;
    }

    public Task<int> CountActiveUsersAsync(Guid tenantId, CancellationToken ct = default) =>
        _db.AppUsers.CountAsync(u => u.TenantId == tenantId && u.IsActive, ct);

    public Task<int> CountDocumentsThisMonthAsync(Guid tenantId, CancellationToken ct = default) =>
        DocumentsThisMonth().CountAsync(d => d.TenantId == tenantId, ct);

    public async Task<IReadOnlyDictionary<Guid, int>> CountDocumentsThisMonthAsync(
        IReadOnlyCollection<Guid> tenantIds, CancellationToken ct = default) =>
        await DocumentsThisMonth()
            .Where(d => tenantIds.Contains(d.TenantId))
            .GroupBy(d => d.TenantId)
            .Select(g => new { TenantId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(g => g.TenantId, g => g.Count, ct);

    private IQueryable<DocumentHeader> DocumentsThisMonth()
    {
        var now = UtcNow;
        return _db.DocumentHeaders.Where(
            d => d.Status != DocumentStatus.Cancelled &&
                 d.CreatedAt.Year == now.Year &&
                 d.CreatedAt.Month == now.Month);
    }

    /// <summary>
    /// The platform-owner tenant is never managed by the platform, so it never has a snapshot
    /// and always stays on its own fields.
    /// </summary>
    private bool UsesLegacyFields(Guid tenantId) =>
        !SnapshotMode || tenantId == PlatformTenant.OwnerTenantId;

    /// <summary>
    /// What the inline checks did: an unknown tenant is not checked at all; a tenant is blocked
    /// when inactive or Suspended; a plan limit applies only when it is greater than zero.
    /// </summary>
    public static TenantAccess FromLegacy(Tenant? tenant)
    {
        if (tenant is null)
            return TenantAccess.Unrestricted;

        // Login and the workers: any casing of "Suspended" blocks.
        var mayWork = tenant.IsActive &&
                      !string.Equals(tenant.SubscriptionStatus, "Suspended", StringComparison.OrdinalIgnoreCase);
        // Document creation and the LINE webhook: only the exact word blocks.
        var mayWorkExactStatus = tenant.IsActive && tenant.SubscriptionStatus != "Suspended";
        var plan = tenant.CurrentPlan;

        return new TenantAccess(
            mayWork,
            plan?.Name ?? string.Empty,
            plan is { MaxUsers: > 0 } ? plan.MaxUsers : null,
            plan is { MaxDocumentsPerMonth: > 0 } ? plan.MaxDocumentsPerMonth : null,
            TenantAccess.Unrestricted.Features)
        {
            MayWorkExactStatus = mayWorkExactStatus
        };
    }

    /// <summary>
    /// The limits a SubscriptionPlan sets in legacy mode, read from <see cref="FromLegacy"/> itself
    /// so the legacy import (listLegacyPlans) cannot drift from it: only a value greater than zero
    /// limits; 0, -1, any other value and no plan at all are unlimited (null).
    /// </summary>
    public static (int? MaxUsers, int? MaxDocumentsPerMonth) LegacyLimits(SubscriptionPlan? plan)
    {
        var access = FromLegacy(new Tenant { IsActive = true, CurrentPlan = plan });
        return (access.MaxUsers, access.MaxDocumentsPerMonth);
    }

    /// <summary>The <see cref="LegacyStatus"/> of every tenant legacy mode does not let work.</summary>
    public const string LegacyBlockedStatus = "Suspended";

    /// <summary>
    /// The contract status (TenantState.legacy) that lets the tenant do, once the platform's
    /// entitlement is enforced, what the legacy fields let it do today. Whether it works is
    /// <see cref="TenantAccess.MayWork"/> of <see cref="FromLegacy"/>, the answer login and the
    /// workers use: inactive, or "Suspended" in any casing, is Suspended. A tenant whose status is
    /// "suspended" in another casing can still make documents through the LINE webhook today
    /// (<see cref="TenantAccess.MayWorkExactStatus"/>) but nobody can sign in to it, so it counts as
    /// blocked. Every other tenant works: Trial and PastDue keep their name, and any other value
    /// (Active, or a word the code never writes such as "Expired") is Active, because the legacy
    /// checks treat it exactly like Active. SubscriptionValidUntil never blocks in legacy mode, so
    /// the legacy block reports no end (validUntil null) for a working tenant whose date has passed.
    /// </summary>
    public static string LegacyStatus(Tenant tenant)
    {
        if (!FromLegacy(tenant).MayWork)
            return LegacyBlockedStatus;

        var status = tenant.SubscriptionStatus?.Trim();
        if (string.Equals(status, "Trial", StringComparison.OrdinalIgnoreCase)) return "Trial";
        if (string.Equals(status, "PastDue", StringComparison.OrdinalIgnoreCase)) return "PastDue";
        return "Active";
    }

    /// <summary>
    /// No entitlement, a status that does not allow work, or blockAfter in the past = blocked.
    /// A limit that is absent or negative is unlimited.
    /// </summary>
    public static TenantAccess FromSnapshot(TenantEntitlement? entitlement, DateTime utcNow)
    {
        if (entitlement is null)
            return TenantAccess.Blocked();

        var mayWork = WorkingStatuses.Contains(entitlement.Status) &&
                      !(entitlement.BlockAfter is { } blockAfter && utcNow > blockAfter);

        var limits = ParseLimits(entitlement.LimitsJson);
        return new TenantAccess(
            mayWork,
            entitlement.PlanName,
            Limit(limits, LimitMaxUsers),
            Limit(limits, LimitMaxDocumentsPerMonth),
            ParseFeatures(entitlement.FeaturesJson));
    }

    /// <summary>The same decision as <see cref="FromSnapshot"/>, with the reason and the dates.</summary>
    public static EntitlementState StateFromSnapshot(TenantEntitlement? entitlement, DateTime utcNow)
    {
        var access = FromSnapshot(entitlement, utcNow);
        return new EntitlementState(
            access,
            entitlement?.Status,
            access.MayWork ? null
                : entitlement is null ? EntitlementState.ReasonMissing
                : WorkingStatuses.Contains(entitlement.Status) ? EntitlementState.ReasonEnded
                : EntitlementState.ReasonStatus,
            entitlement?.ValidUntil,
            entitlement?.BlockAfter);
    }

    private static EntitlementState StateFromLegacy(Tenant? tenant)
    {
        var access = FromLegacy(tenant);
        return new EntitlementState(
            access,
            tenant is null ? null : LegacyStatus(tenant),
            access.MayWork ? null : EntitlementState.ReasonStatus,
            tenant?.SubscriptionValidUntil,
            BlockAfter: null);
    }

    public static bool IsKnownStatus(string? status) =>
        status is "Trial" or "Active" or "PastDue" or "Suspended" or "Cancelled" or "Expired";

    private static int? Limit(IReadOnlyDictionary<string, long> limits, string key) =>
        limits.TryGetValue(key, out var value) && value >= 0
            ? (int)Math.Min(value, int.MaxValue)
            : null;

    public static IReadOnlyDictionary<string, long> ParseLimits(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return new Dictionary<string, long>();
        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, long>>(json) ?? [];
        }
        catch (JsonException)
        {
            return new Dictionary<string, long>();
        }
    }

    public static IReadOnlySet<string> ParseFeatures(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return new HashSet<string>(StringComparer.Ordinal);
        try
        {
            return new HashSet<string>(JsonSerializer.Deserialize<List<string>>(json) ?? [], StringComparer.Ordinal);
        }
        catch (JsonException)
        {
            return new HashSet<string>(StringComparer.Ordinal);
        }
    }
}
