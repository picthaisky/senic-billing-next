using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SenicBilling.Application.DTOs;
using SenicBilling.Domain.Entities;
using SenicBilling.Infrastructure.Data;

namespace SenicBilling.API.Controllers.SuperAdmin;

/// <summary>
/// The announcements this product's own operators make. Announcements sent by
/// senic-tenants-platform are listed too (marked <c>source: "Platform"</c>) but are read-only
/// here: they are changed or withdrawn only through the platform.
/// </summary>
[ApiController]
[Route("api/superadmin/announcements")]
[Authorize(Policy = "PlatformAdmin")]
public class SaAnnouncementsController(SenicBillingDbContext dbContext) : ControllerBase
{
    private static readonly HashSet<string> AllowedSeverities = ["Info", "Warning", "Critical"];

    public const string PlatformReadOnlyMessage =
        "ประกาศนี้ส่งมาจาก Senic Tenants Platform จึงแก้ไขหรือลบที่นี่ไม่ได้ กรุณาจัดการที่ Platform";

    [HttpGet]
    public async Task<IActionResult> GetAll(CancellationToken ct)
    {
        var rows = await dbContext.PlatformAnnouncements
            .AsNoTracking()
            .OrderByDescending(a => a.CreatedAt)
            .ToListAsync(ct);

        return Ok(new { success = true, data = rows.Select(ToDto).ToList() });
    }

    [HttpPost]
    public async Task<IActionResult> Create([FromBody] UpsertAnnouncementRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Title) || string.IsNullOrWhiteSpace(request.Message))
            return BadRequest(new { success = false, message = "กรุณาระบุหัวข้อและข้อความประกาศ" });

        var severity = AllowedSeverities.Contains(request.Severity) ? request.Severity : "Info";
        var entity = new PlatformAnnouncement
        {
            Id = Guid.NewGuid(),
            Title = request.Title.Trim(),
            Message = request.Message.Trim(),
            Severity = severity,
            IsActive = request.IsActive,
            StartsAt = NormalizeUtc(request.StartsAt),
            EndsAt = NormalizeUtc(request.EndsAt),
            CreatedBy = User.Identity?.Name ?? "SuperAdmin",
            CreatedAt = DateTime.UtcNow,
            Source = AnnouncementSource.Local
        };

        dbContext.PlatformAnnouncements.Add(entity);
        await dbContext.SaveChangesAsync(ct);

        return Ok(new { success = true, data = ToDto(entity) });
    }

    [HttpPut("{id:guid}")]
    public async Task<IActionResult> Update(Guid id, [FromBody] UpsertAnnouncementRequest request, CancellationToken ct)
    {
        var entity = await dbContext.PlatformAnnouncements.FirstOrDefaultAsync(a => a.Id == id, ct);
        if (entity is null)
            return NotFound(new { success = false, message = "ไม่พบประกาศ" });
        if (entity.Source == AnnouncementSource.Platform)
            return Conflict(new { success = false, message = PlatformReadOnlyMessage });

        if (string.IsNullOrWhiteSpace(request.Title) || string.IsNullOrWhiteSpace(request.Message))
            return BadRequest(new { success = false, message = "กรุณาระบุหัวข้อและข้อความประกาศ" });

        entity.Title = request.Title.Trim();
        entity.Message = request.Message.Trim();
        entity.Severity = AllowedSeverities.Contains(request.Severity) ? request.Severity : "Info";
        entity.IsActive = request.IsActive;
        entity.StartsAt = NormalizeUtc(request.StartsAt);
        entity.EndsAt = NormalizeUtc(request.EndsAt);
        entity.UpdatedAt = DateTime.UtcNow;

        await dbContext.SaveChangesAsync(ct);
        return Ok(new { success = true, data = ToDto(entity) });
    }

    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Delete(Guid id, CancellationToken ct)
    {
        var entity = await dbContext.PlatformAnnouncements.FirstOrDefaultAsync(a => a.Id == id, ct);
        if (entity is null)
            return NotFound(new { success = false, message = "ไม่พบประกาศ" });
        if (entity.Source == AnnouncementSource.Platform)
            return Conflict(new { success = false, message = PlatformReadOnlyMessage });

        dbContext.PlatformAnnouncements.Remove(entity);
        await dbContext.SaveChangesAsync(ct);
        return Ok(new { success = true, message = "ลบประกาศสำเร็จ" });
    }

    private static DateTime? NormalizeUtc(DateTime? dt)
    {
        if (!dt.HasValue) return null;
        return dt.Value.Kind == DateTimeKind.Unspecified
            ? DateTime.SpecifyKind(dt.Value, DateTimeKind.Utc)
            : dt.Value.ToUniversalTime();
    }

    private static PlatformAnnouncementDto ToDto(PlatformAnnouncement a) =>
        a.Source == AnnouncementSource.Platform
            ? new(a.Id, a.Title, a.Message, a.Severity, a.IsActive, a.StartsAt, a.EndsAt, a.CreatedBy, a.CreatedAt, a.UpdatedAt,
                Source: AnnouncementSource.Platform,
                Version: a.PlatformVersion,
                Audience: new AnnouncementAudienceDto(a.AudiencePlanCodes, a.AudienceTenantIds))
            : new(a.Id, a.Title, a.Message, a.Severity, a.IsActive, a.StartsAt, a.EndsAt, a.CreatedBy, a.CreatedAt, a.UpdatedAt,
                Source: AnnouncementSource.Local);
}

