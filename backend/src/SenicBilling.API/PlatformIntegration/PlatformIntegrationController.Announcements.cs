using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SenicBilling.Domain.Entities;
using SenicBilling.Infrastructure.Entitlements;

namespace SenicBilling.API.PlatformIntegration;

/// <summary>
/// listAnnouncements, putAnnouncement and deleteAnnouncement. They see and change only rows whose
/// Source is Platform: an announcement made in this product's own Super Admin console is never
/// listed, changed or deleted here. Tenant users get them from GET /api/announcements/active.
/// </summary>
public partial class PlatformIntegrationController
{
    private const int AnnouncementTitleMaxLength = 200;
    private const int AnnouncementMessageMaxLength = 2000;
    private const int AudiencePlanCodeMaxLength = 50;
    private const int AudiencePlanCodesMaxItems = 100;
    private const int AudienceTenantIdsMaxItems = 1000;
    private static readonly string[] AnnouncementSeverities = ["Info", "Warning", "Critical"];

    // ── announcements ───────────────────────────────────────────────────────

    [HttpGet("announcements")]
    public async Task<IActionResult> ListAnnouncements(CancellationToken ct)
    {
        var rows = await dbContext.PlatformAnnouncements.AsNoTracking()
            .Where(a => a.Source == AnnouncementSource.Platform)
            .OrderBy(a => a.StartsAt).ThenBy(a => a.Id)
            .ToListAsync(ct);

        return Ok(new AnnouncementListDto(rows.Select(ToAnnouncementDto).ToList()));
    }

    [HttpPut("announcements/{announcementId:guid}")]
    public async Task<IActionResult> PutAnnouncement(
        [FromRoute] Guid announcementId, [FromBody] AnnouncementDto? body, CancellationToken ct)
    {
        if (body is null || !ModelState.IsValid) return InvalidBody();
        if (announcementId == Guid.Empty) return Invalid("announcementId must not be the empty UUID.");
        if (ValidateAnnouncement(announcementId, body, out var planCodes, out var tenantIds) is { } invalid)
            return invalid;

        var version = body.Version!.Value;
        // PostgreSQL keeps microseconds: cut the times the same way before the first answer, so a
        // repeated call is answered with exactly the same body.
        var startsAt = ToMicroseconds(ToUtc(body.StartsAt))!.Value;
        var endsAt = ToMicroseconds(ToUtc(body.EndsAt));

        for (var attempt = 1; ; attempt++)
        {
            var stored = await dbContext.PlatformAnnouncements.FirstOrDefaultAsync(a => a.Id == announcementId, ct);

            // The id of an announcement this product's own operators made: never touched from here.
            if (stored is not null && stored.Source != AnnouncementSource.Platform)
                return Invalid("announcementId is already used by an announcement this product's own operators made; send this one with another id.");

            // The highest version wins: an older or repeated version changes nothing.
            if (stored is not null && version <= (stored.PlatformVersion ?? 0))
                return Ok(ToAnnouncementDto(stored));

            var before = stored is null ? null : JsonSerializer.Serialize(AnnouncementAuditValues(stored));
            var now = DateTime.UtcNow;
            if (stored is null)
            {
                stored = new PlatformAnnouncement
                {
                    Id = announcementId,
                    Source = AnnouncementSource.Platform,
                    CreatedAt = now,
                    CreatedBy = AuditUsername
                };
                dbContext.PlatformAnnouncements.Add(stored);
            }
            else
            {
                stored.UpdatedAt = now;
            }

            stored.PlatformVersion = version;
            stored.Title = body.Title!;
            stored.Message = body.Message!;
            stored.Severity = body.Severity!;
            stored.IsActive = true; // the time window alone decides when a platform announcement shows
            stored.StartsAt = startsAt;
            stored.EndsAt = endsAt;
            stored.AudiencePlanCodes = planCodes;
            stored.AudienceTenantIds = tenantIds;

            AddAudit(
                PlatformTenant.OwnerTenantId,
                "PlatformPutAnnouncement",
                nameof(PlatformAnnouncement),
                before,
                new { announcement = AnnouncementAuditValues(stored), correlationId = CorrelationId },
                announcementId.ToString());

            try
            {
                await dbContext.SaveChangesAsync(ct);
                return Ok(ToAnnouncementDto(stored));
            }
            catch (DbUpdateException) when (attempt < 3)
            {
                // Another push for the same announcement got in first: look again and re-apply the version rule.
                dbContext.ChangeTracker.Clear();
            }
        }
    }

    [HttpDelete("announcements/{announcementId:guid}")]
    public async Task<IActionResult> DeleteAnnouncement([FromRoute] Guid announcementId, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            var stored = await dbContext.PlatformAnnouncements.FirstOrDefaultAsync(
                a => a.Id == announcementId && a.Source == AnnouncementSource.Platform, ct);

            // Unknown, already withdrawn, or one of the product's own announcements: nothing to do.
            if (stored is null) return NoContent();

            dbContext.PlatformAnnouncements.Remove(stored);
            AddAudit(
                PlatformTenant.OwnerTenantId,
                "PlatformDeleteAnnouncement",
                nameof(PlatformAnnouncement),
                JsonSerializer.Serialize(AnnouncementAuditValues(stored)),
                new { correlationId = CorrelationId },
                announcementId.ToString());

            try
            {
                await dbContext.SaveChangesAsync(ct);
                return NoContent();
            }
            catch (DbUpdateException) when (attempt < 3)
            {
                // Changed or withdrawn by another call meanwhile: look again.
                dbContext.ChangeTracker.Clear();
            }
        }
    }

    // ── announcement helpers ────────────────────────────────────────────────

    /// <summary>The Announcement schema's rules; null when the body follows them.</summary>
    private ObjectResult? ValidateAnnouncement(
        Guid announcementId, AnnouncementDto body, out List<string> planCodes, out List<Guid> tenantIds)
    {
        planCodes = [];
        tenantIds = [];

        if (body.Id is null) return Invalid("id is required.");
        if (body.Id != announcementId) return Invalid("id must be the announcementId of the path.");
        if (body.Version is not >= 1) return Invalid("version is required and must be at least 1.");
        if (!IsText(body.Title, AnnouncementTitleMaxLength))
            return Invalid($"title is required and must be 1 to {AnnouncementTitleMaxLength} characters.");
        if (!IsText(body.Message, AnnouncementMessageMaxLength))
            return Invalid($"message is required and must be 1 to {AnnouncementMessageMaxLength} characters.");
        if (body.Severity is null || !AnnouncementSeverities.Contains(body.Severity))
            return Invalid("severity must be one of Info, Warning, Critical.");
        if (body.StartsAt is null) return Invalid("startsAt is required.");

        var audience = body.Audience;
        if (audience?.PlanCodes is null || audience.TenantIds is null)
            return Invalid("audience with planCodes and tenantIds is required (both empty: every tenant).");
        if (audience.PlanCodes.Count > AudiencePlanCodesMaxItems)
            return Invalid($"audience.planCodes must have at most {AudiencePlanCodesMaxItems} entries.");
        if (audience.TenantIds.Count > AudienceTenantIdsMaxItems)
            return Invalid($"audience.tenantIds must have at most {AudienceTenantIdsMaxItems} entries.");

        foreach (var code in audience.PlanCodes)
        {
            if (code is null || code.Contains('\0') || TextLength(code) > AudiencePlanCodeMaxLength)
                return Invalid($"every audience.planCodes entry must be a string of at most {AudiencePlanCodeMaxLength} characters.");
            planCodes.Add(code);
        }

        foreach (var text in audience.TenantIds)
        {
            if (!Guid.TryParseExact(text, "D", out var tenantId))
                return Invalid("every audience.tenantIds entry must be a UUID.");
            tenantIds.Add(tenantId);
        }

        return null;
    }

    /// <summary>
    /// The schema's rule: at least 1 character (minLength 1) and at most <paramref name="maxLength"/>,
    /// plus no NUL (PostgreSQL text cannot hold one). Text made only of spaces or line breaks is
    /// valid under the schema, so it is accepted and stored as sent.
    /// </summary>
    private static bool IsText(string? value, int maxLength) =>
        !string.IsNullOrEmpty(value) && !value.Contains('\0') && TextLength(value) <= maxLength;

    /// <summary>Characters as the contract (JSON Schema) and PostgreSQL count them: code points, not UTF-16 units.</summary>
    private static int TextLength(string value) => value.EnumerateRunes().Count();

    private static DateTime? ToMicroseconds(DateTime? value) =>
        value is { } v ? new DateTime(v.Ticks - v.Ticks % 10, v.Kind) : null;

    private static AnnouncementDto ToAnnouncementDto(PlatformAnnouncement a) => new()
    {
        Id = a.Id,
        Version = a.PlatformVersion,
        Title = a.Title,
        Message = a.Message,
        Severity = a.Severity,
        StartsAt = ToUtc(a.StartsAt),
        EndsAt = ToUtc(a.EndsAt),
        Audience = new AnnouncementAudienceBodyDto
        {
            PlanCodes = a.AudiencePlanCodes.Select(code => (string?)code).ToList(),
            TenantIds = a.AudienceTenantIds.Select(id => (string?)id.ToString()).ToList()
        }
    };

    private static object AnnouncementAuditValues(PlatformAnnouncement a) => new
    {
        version = a.PlatformVersion,
        title = a.Title,
        message = a.Message,
        severity = a.Severity,
        startsAt = a.StartsAt,
        endsAt = a.EndsAt,
        planCodes = a.AudiencePlanCodes.ToList(),
        tenantIds = a.AudienceTenantIds.ToList()
    };
}
