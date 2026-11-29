namespace SenicBilling.Domain.Entities;

/// <summary>
/// The entitlement snapshot pushed by senic-tenants-platform (one row per tenant).
/// The product stores what it receives and enforces from this copy; it never calls
/// the platform while serving a tenant's request.
/// </summary>
public class TenantEntitlement
{
    /// <summary>Primary key and foreign key to <see cref="Tenant"/>.</summary>
    public Guid TenantId { get; set; }
    public Tenant Tenant { get; set; } = null!;

    /// <summary>Grows by one each time the platform changes the entitlement. Highest version wins.</summary>
    public long Version { get; set; }

    /// <summary>Trial, Active, PastDue (may work) or Suspended, Cancelled, Expired (may not).</summary>
    public string Status { get; set; } = string.Empty;

    public string PlanCode { get; set; } = string.Empty;
    public string PlanName { get; set; } = string.Empty;

    /// <summary>End of the paid or trial period (informational; the platform decides expiry).</summary>
    public DateTime? ValidUntil { get; set; }

    /// <summary>Safety net: once this moment has passed the tenant is blocked whatever the status says.</summary>
    public DateTime? BlockAfter { get; set; }

    /// <summary>JSON object: limit key to maximum. -1 or an absent key means unlimited.</summary>
    public string LimitsJson { get; set; } = "{}";

    /// <summary>JSON array of the feature keys that are switched on.</summary>
    public string FeaturesJson { get; set; } = "[]";

    /// <summary>When the platform issued this entitlement.</summary>
    public DateTime IssuedAt { get; set; }

    /// <summary>When this product stored it.</summary>
    public DateTime ReceivedAt { get; set; }
}
