using System.Text.Json.Serialization;

namespace SenicBilling.API.PlatformIntegration;

// Shapes of contracts/product-integration.v1.yaml (senic-tenants-platform).
// The API serialises camelCase and normally drops nulls; properties the contract marks
// "nullable" are written as explicit nulls here.

public sealed record KeyLabelDto(string Key, string Label);

public sealed record CapabilitiesDto(
    string Product,
    string ContractVersion,
    string OwnerLoginField,
    IReadOnlyList<KeyLabelDto> LimitKeys,
    IReadOnlyList<KeyLabelDto> FeatureKeys,
    bool SupportsImpersonation,
    string OwnerLoginScope,
    bool OneTenantPerTaxId,
    bool SupportsAnnouncements,
    bool SupportsLegacyImport,
    bool SupportsOwnerRecovery);

public sealed class TenantOwnerDto
{
    public string? Email { get; set; }
    public string? Username { get; set; }
    public string? DisplayName { get; set; }
    public string? Password { get; set; }
}

public sealed class TenantUpsertDto
{
    public string? Name { get; set; }
    public string? TaxId { get; set; }
    public string? Email { get; set; }
    public string? Phone { get; set; }
    public string? Address { get; set; }
    public TenantOwnerDto? Owner { get; set; }
}

public sealed class EntitlementDto
{
    public long? Version { get; set; }
    public string? Status { get; set; }
    public string? PlanCode { get; set; }
    public string? PlanName { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public DateTime? ValidUntil { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public DateTime? BlockAfter { get; set; }

    public Dictionary<string, long>? Limits { get; set; }
    public List<string>? Features { get; set; }
    public DateTime? IssuedAt { get; set; }
}

public sealed class TenantStateDto
{
    public Guid TenantId { get; set; }
    public string Name { get; set; } = string.Empty;

    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public string? TaxId { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public string? Email { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public string? Phone { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public string? Address { get; set; }

    public DateTime CreatedAt { get; set; }

    /// <summary>
    /// What the tenant's legacy fields hold, whether or not an entitlement exists. Every Billing
    /// tenant has one. A tenant without a plan, such as one that the platform created, gets the
    /// "no-plan" legacy plan, so it is not proof that the tenant is older than the platform.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public LegacySubscriptionDto? Legacy { get; set; }

    /// <summary>null until the platform has pushed one.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public EntitlementDto? Entitlement { get; set; }
}

/// <summary>TenantState.legacy: what the legacy fields give the tenant today.</summary>
public sealed class LegacySubscriptionDto
{
    /// <summary>A code from GET /legacy/plans.</summary>
    public string PlanCode { get; set; } = string.Empty;

    public string Status { get; set; } = string.Empty;

    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public DateTime? ValidUntil { get; set; }

    /// <summary>Monthly or Yearly, from the tenant's current paid subscription; null when it has none.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public string? BillingCycle { get; set; }

    /// <summary>What a renewal of that cycle costs today; null when there is no cycle.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public decimal? Price { get; set; }
}

/// <summary>Items of GET /legacy/plans.</summary>
public sealed class LegacyPlanDto
{
    public string Code { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public decimal MonthlyPrice { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public decimal? YearlyPrice { get; set; }

    /// <summary>Every limit key of the capabilities, -1 for unlimited.</summary>
    public Dictionary<string, long> Limits { get; set; } = [];

    public List<string> Features { get; set; } = [];
    public bool IsActive { get; set; }
}

public sealed record LegacyPlanListDto(IReadOnlyList<LegacyPlanDto> Items);

public sealed record TenantPageDto(IReadOnlyList<TenantStateDto> Items, int Total, int Page, int PageSize);

public sealed record UsageDto(DateTime AsOf, IReadOnlyDictionary<string, long> Metrics);

public sealed class ImpersonationRequestDto
{
    public string? Actor { get; set; }
    public string? Reason { get; set; }
}

public sealed record ImpersonationResultDto(string LoginUrl, DateTime ExpiresAt);

/// <summary>Request body and answer of PUT /announcements/{announcementId}; items of GET /announcements.</summary>
public sealed class AnnouncementDto
{
    public Guid? Id { get; set; }
    public long? Version { get; set; }
    public string? Title { get; set; }
    public string? Message { get; set; }
    public string? Severity { get; set; }
    public DateTime? StartsAt { get; set; }

    /// <summary>Exclusive. Null means until withdrawn.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public DateTime? EndsAt { get; set; }

    public AnnouncementAudienceBodyDto? Audience { get; set; }
}

/// <summary>Both lists empty: every tenant.</summary>
public sealed class AnnouncementAudienceBodyDto
{
    public List<string?>? PlanCodes { get; set; }

    /// <summary>UUIDs, read as text so that a malformed one gets a precise validation message.</summary>
    public List<string?>? TenantIds { get; set; }
}

public sealed record AnnouncementListDto(IReadOnlyList<AnnouncementDto> Items);
