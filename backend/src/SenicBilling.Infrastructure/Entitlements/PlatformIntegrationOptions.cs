namespace SenicBilling.Infrastructure.Entitlements;

/// <summary>
/// Settings for the senic-tenants-platform integration (section "PlatformIntegration").
/// The defaults leave the integration API off and enforcement on the legacy fields.
/// </summary>
public sealed class PlatformIntegrationOptions
{
    public const string SectionName = "PlatformIntegration";

    /// <summary>Port that serves only the integration API and /health. Never published or proxied. 0 = no listener.</summary>
    public int InternalPort { get; set; } = 8081;

    /// <summary>CIDR ranges or single addresses allowed to call the integration API. Empty allows nobody.</summary>
    public List<string> AllowedNetworks { get; set; } = [];

    /// <summary>SHA-256 hashes (lowercase hex) of accepted service keys. Empty switches the integration API off.</summary>
    public List<string> KeyHashes { get; set; } = [];

    /// <summary>false = enforce from Tenant/SubscriptionPlan (legacy); true = enforce from the entitlement snapshot.</summary>
    public bool EnforceEntitlements { get; set; }

    /// <summary>
    /// Lifetime of a login issued through the integration API's impersonation operation. With
    /// EnforceEntitlements it is the limit for the old console's "sign in as" too.
    /// </summary>
    public int ImpersonationMinutes { get; set; } = 60;

    /// <summary>
    /// Optional https page where customers manage their plan or get help. It is shown only while
    /// entitlements are enforced. Any other kind of address is ignored.
    /// </summary>
    public string? ManageUrl { get; set; }

    /// <summary><see cref="ManageUrl"/> when it may be shown, otherwise null.</summary>
    public string? ManageLink => EnforceEntitlements ? Auth.HttpsLink.Parse(ManageUrl) : null;
}

public static class PlatformTenant
{
    /// <summary>The platform-owner tenant. It is never managed by, or shown to, the external platform.</summary>
    public static readonly Guid OwnerTenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");
}
