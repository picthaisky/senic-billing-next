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

    public Task<int> CountDocumentsThisMonthAsync(Guid tenantId, CancellationToken ct = default)
    {
        var now = UtcNow;
        return _db.DocumentHeaders.CountAsync(
            d => d.TenantId == tenantId &&
                 d.Status != DocumentStatus.Cancelled &&
                 d.CreatedAt.Year == now.Year &&
                 d.CreatedAt.Month == now.Month, ct);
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
