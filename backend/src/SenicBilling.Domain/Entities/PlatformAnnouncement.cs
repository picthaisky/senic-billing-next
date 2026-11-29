namespace SenicBilling.Domain.Entities;

/// <summary>
/// Announcement shown as a banner to signed-in SME tenant users. It comes from one of two places
/// (<see cref="Source"/>): this product's own Super Admin console, or senic-tenants-platform
/// through the integration API. Neither side can change or delete the other's announcements.
/// </summary>
public class PlatformAnnouncement
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Title { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    /// <summary>Info, Warning, Critical</summary>
    public string Severity { get; set; } = "Info";
    public bool IsActive { get; set; } = true;
    public DateTime? StartsAt { get; set; }
    public DateTime? EndsAt { get; set; }
    public string? CreatedBy { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? UpdatedAt { get; set; }

    /// <summary>
    /// <see cref="AnnouncementSource.Local"/> (made in this product's Super Admin console; every row
    /// made before the platform integration) or <see cref="AnnouncementSource.Platform"/>.
    /// </summary>
    public string Source { get; set; } = AnnouncementSource.Local;

    /// <summary>The platform's version of the announcement; the highest one wins. Null for local rows.</summary>
    public long? PlatformVersion { get; set; }

    /// <summary>
    /// Platform rows only. Both lists empty: every tenant. Otherwise a tenant sees it when its id is
    /// in <see cref="AudienceTenantIds"/> or the plan code of its current entitlement is in
    /// <see cref="AudiencePlanCodes"/>. Local rows keep both empty and are shown to everyone.
    /// </summary>
    public List<string> AudiencePlanCodes { get; set; } = [];

    /// <inheritdoc cref="AudiencePlanCodes"/>
    public List<Guid> AudienceTenantIds { get; set; } = [];
}

public static class AnnouncementSource
{
    /// <summary>Made by this product's own operators.</summary>
    public const string Local = "Local";

    /// <summary>Sent by senic-tenants-platform.</summary>
    public const string Platform = "Platform";
}
