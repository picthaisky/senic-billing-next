using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SenicBilling.API.Extensions;
using SenicBilling.Application.DTOs;
using SenicBilling.Domain.Entities;
using SenicBilling.Infrastructure.Data;

namespace SenicBilling.API.Controllers;

/// <summary>
/// The announcements the signed-in tenant user should see now: those made in this product's
/// Super Admin console, plus those senic-tenants-platform sent for this user's tenant.
/// </summary>
[ApiController]
[Route("api/announcements")]
[Authorize]
public class AnnouncementsController(SenicBillingDbContext dbContext, TimeProvider? clock = null) : ControllerBase
{
    /// <remarks>
    /// The tenant is always the one in the caller's token; there is deliberately no parameter
    /// that could name another tenant.
    /// </remarks>
    [HttpGet("active")]
    public async Task<ActionResult<ApiResponse<List<PlatformAnnouncementDto>>>> GetActive(CancellationToken ct)
    {
        var now = (clock ?? TimeProvider.System).GetUtcNow().UtcDateTime;

        // The product's own announcements: shown to every tenant, exactly as before.
        var rows = await dbContext.PlatformAnnouncements
            .AsNoTracking()
            .Where(a =>
                a.Source != AnnouncementSource.Platform &&
                a.IsActive &&
                (a.StartsAt == null || a.StartsAt <= now) &&
                (a.EndsAt == null || a.EndsAt >= now))
            .ToListAsync(ct);

        if (User.TryGetTenantId(out var tenantId))
        {
            // The audience is matched against the plan of the tenant's current entitlement snapshot.
            // No snapshot: only announcements that name the tenant itself (or everyone) match.
            var planCode = await dbContext.TenantEntitlements
                .AsNoTracking()
                .Where(e => e.TenantId == tenantId)
                .Select(e => e.PlanCode)
                .FirstOrDefaultAsync(ct);

            // Platform announcements: startsAt <= now < endsAt (endsAt null = until withdrawn).
            rows.AddRange(await dbContext.PlatformAnnouncements
                .AsNoTracking()
                .Where(a =>
                    a.Source == AnnouncementSource.Platform &&
                    a.StartsAt != null && a.StartsAt <= now &&
                    (a.EndsAt == null || now < a.EndsAt))
                .Where(a =>
                    (a.AudiencePlanCodes.Count == 0 && a.AudienceTenantIds.Count == 0) ||
                    a.AudienceTenantIds.Contains(tenantId) ||
                    (planCode != null && a.AudiencePlanCodes.Contains(planCode)))
                .ToListAsync(ct));
        }

        var items = rows
            .OrderByDescending(a => a.CreatedAt)
            .ThenBy(a => a.Id)
            .Select(ToTenantDto)
            .ToList();

        return Ok(new ApiResponse<List<PlatformAnnouncementDto>>(true, "สำเร็จ", items));
    }

    /// <summary>
    /// What a tenant user may see. A platform announcement's audience (other tenants' ids) and the
    /// platform admin who sent it stay out of the answer.
    /// </summary>
    private static PlatformAnnouncementDto ToTenantDto(PlatformAnnouncement a)
    {
        var fromPlatform = a.Source == AnnouncementSource.Platform;
        return new PlatformAnnouncementDto(
            a.Id,
            a.Title,
            a.Message,
            a.Severity,
            a.IsActive,
            a.StartsAt,
            a.EndsAt,
            fromPlatform ? null : a.CreatedBy,
            a.CreatedAt,
            a.UpdatedAt,
            Source: fromPlatform ? AnnouncementSource.Platform : AnnouncementSource.Local,
            Version: fromPlatform ? a.PlatformVersion : null);
    }
}
