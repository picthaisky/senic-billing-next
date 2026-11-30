namespace SenicBilling.Infrastructure.Entitlements;

/// <summary>
/// The only place the product asks whether a tenant may work and what its limits are.
/// With PlatformIntegration:EnforceEntitlements=false the answer comes from the legacy fields
/// (Tenant.IsActive / SubscriptionStatus / CurrentPlan); with true it comes from the
/// entitlement snapshot pushed by the platform.
/// </summary>
public interface IEntitlementService
{
    /// <summary>true when the entitlement snapshot is the source of truth.</summary>
    bool SnapshotMode { get; }

    /// <summary>
    /// true when the platform, and not this product, decides the tenant's plan: the snapshot is
    /// enforced and this is not the platform-owner tenant, which always uses its own fields.
    /// </summary>
    bool IsManagedByPlatform(Guid tenantId) => SnapshotMode && tenantId != PlatformTenant.OwnerTenantId;

    Task<TenantAccess> GetAccessAsync(Guid tenantId, CancellationToken ct = default);

    /// <summary>What to show about the tenant's entitlement, and why it may not work. It agrees with <see cref="GetAccessAsync"/>.</summary>
    Task<EntitlementState> GetStateAsync(Guid tenantId, CancellationToken ct = default);

    /// <summary>The entitlement state of these tenants. Every one is in the answer.</summary>
    Task<IReadOnlyDictionary<Guid, EntitlementState>> GetStatesAsync(
        IReadOnlyCollection<Guid> tenantIds, CancellationToken ct = default);

    /// <summary>Access for every tenant in one go (background workers). A tenant missing from the map is unknown.</summary>
    Task<IReadOnlyDictionary<Guid, TenantAccess>> GetAccessForAllTenantsAsync(CancellationToken ct = default);

    /// <summary>Blocked tenant, or monthly document limit reached.</summary>
    Task<EntitlementDecision> CheckCanCreateDocumentAsync(Guid tenantId, CancellationToken ct = default);

    /// <summary>User limit reached (and, in snapshot mode only, blocked tenant).</summary>
    Task<EntitlementDecision> CheckCanAddUserAsync(Guid tenantId, CancellationToken ct = default);

    /// <summary>Active users, counted exactly as the user limit counts them.</summary>
    Task<int> CountActiveUsersAsync(Guid tenantId, CancellationToken ct = default);

    /// <summary>Non-cancelled documents created in the current UTC month, counted exactly as the document limit counts them.</summary>
    Task<int> CountDocumentsThisMonthAsync(Guid tenantId, CancellationToken ct = default);

    /// <summary>The same count for several tenants. One that is missing from the map has none.</summary>
    Task<IReadOnlyDictionary<Guid, int>> CountDocumentsThisMonthAsync(
        IReadOnlyCollection<Guid> tenantIds, CancellationToken ct = default);
}
