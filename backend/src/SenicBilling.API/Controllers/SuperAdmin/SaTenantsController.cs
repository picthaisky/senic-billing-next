using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using SenicBilling.API.Extensions;
using SenicBilling.API.Services;
using SenicBilling.Application.DTOs;
using SenicBilling.Application.Interfaces;
using SenicBilling.Domain.Entities;
using SenicBilling.Infrastructure.Auth;
using SenicBilling.Infrastructure.Data;
using SenicBilling.Infrastructure.Entitlements;
using SenicBilling.Infrastructure.Payments;

namespace SenicBilling.API.Controllers.SuperAdmin;

public record AssignTenantPlanRequest(Guid PlanId);

[ApiController]
[Route("api/superadmin/tenants")]
[Authorize(Policy = "PlatformAdmin")]
public class SaTenantsController : ControllerBase
{
    private readonly SenicBillingDbContext dbContext;
    private readonly JwtTokenService jwtTokenService;
    private readonly IConfiguration? _configuration;

    public SaTenantsController(SenicBillingDbContext dbContext, JwtTokenService jwtTokenService)
        : this(dbContext, jwtTokenService, null)
    {
    }

    [Microsoft.Extensions.DependencyInjection.ActivatorUtilitiesConstructor]
    public SaTenantsController(
        SenicBillingDbContext dbContext,
        JwtTokenService jwtTokenService,
        IConfiguration? configuration)
    {
        this.dbContext = dbContext;
        this.jwtTokenService = jwtTokenService;
        _configuration = configuration;
    }
    [HttpGet]
    public async Task<IActionResult> GetAllTenants([FromQuery] string? search, CancellationToken ct)
    {
        var query = dbContext.Tenants
            .Include(t => t.CurrentPlan)
            .AsQueryable();

        if (!string.IsNullOrWhiteSpace(search))
        {
            var s = search.Trim();
            query = query.Where(t =>
                t.CompanyName.Contains(s) ||
                (t.Email != null && t.Email.Contains(s)) ||
                (t.TaxId != null && t.TaxId.Contains(s)));
        }

        var tenants = await query
            .OrderByDescending(t => t.CreatedAt)
            .ToListAsync(ct);

        // While entitlements are enforced, they decide. The old plan fields would be misleading.
        var entitlements = Entitlements;
        var managed = tenants.Where(t => entitlements.IsManagedByPlatform(t.Id)).Select(t => t.Id).ToList();
        var states = managed.Count == 0
            ? new Dictionary<Guid, EntitlementState>()
            : await entitlements.GetStatesAsync(managed, ct);
        // Next to a limit of the entitlement: what that limit really counts.
        var managedDocCounts = managed.Count == 0
            ? new Dictionary<Guid, int>()
            : await entitlements.CountDocumentsThisMonthAsync(managed, ct);

        var currentYearMonth = DateTime.UtcNow.ToString("yyyy-MM");

        var userCounts = await dbContext.AppUsers
            .IgnoreQueryFilters()
            .Where(u => u.IsActive)
            .GroupBy(u => u.TenantId)
            .Select(g => new { TenantId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.TenantId, x => x.Count, ct);

        var docCounts = await dbContext.TenantUsageStats
            .AsNoTracking()
            .Where(u => u.YearMonth == currentYearMonth)
            .GroupBy(u => u.TenantId)
            .Select(g => new { TenantId = g.Key, DocumentsCreated = g.Sum(x => x.DocumentsCreated) })
            .ToDictionaryAsync(x => x.TenantId, x => x.DocumentsCreated, ct);

        var payload = tenants.Select(t =>
        {
            var state = states.GetValueOrDefault(t.Id);
            return new
            {
                t.Id,
                t.CompanyName,
                t.Email,
                t.Phone,
                t.CreatedAt,
                IsActive = state?.Access.MayWork ?? t.IsActive,
                CurrentPlanId = state is null ? t.CurrentPlanId : null,
                CurrentPlan = state is not null
                    ? (state.Access.PlanName.Length > 0 ? state.Access.PlanName : "N/A")
                    : t.CurrentPlan != null ? t.CurrentPlan.Name : "N/A",
                // -1 is unlimited. Zero is a real limit in an entitlement, but not in an old plan.
                MaxUsers = state is not null ? state.Access.MaxUsers ?? -1 : t.CurrentPlan?.MaxUsers ?? -1,
                MaxDocumentsPerMonth = state is not null
                    ? state.Access.MaxDocumentsPerMonth ?? -1
                    : t.CurrentPlan?.MaxDocumentsPerMonth ?? -1,
                UserCount = userCounts.GetValueOrDefault(t.Id, 0),
                DocumentsCreatedThisMonth = state is not null
                    ? managedDocCounts.GetValueOrDefault(t.Id, 0)
                    : docCounts.GetValueOrDefault(t.Id, 0),
                SubscriptionStatus = state is not null ? state.Status : t.SubscriptionStatus,
                SubscriptionValidUntil = state is not null ? state.ValidUntil : t.SubscriptionValidUntil,
                ManagedByPlatform = state is not null,
                state?.BlockedReason
            };
        }).ToList();

        // The console hides what it can no longer do while the platform manages tenants.
        return Ok(new { success = true, data = payload, managedByPlatform = entitlements.SnapshotMode });
    }

    private IEntitlementService Entitlements =>
        EntitlementService.Resolve(HttpContext?.RequestServices, dbContext);

    private ConflictObjectResult ManagedByPlatform() => Conflict(new
    {
        success = false,
        code = EntitlementMessages.ManagedByPlatformCode,
        message = EntitlementMessages.TenantManagedByPlatform
    });

    /// <summary>
    /// Gives the tenant a plan for one month from now. It never lifts a suspension: the operator
    /// activates the tenant first, which is a step of its own in the audit log.
    /// </summary>
    [HttpPut("{id}/plan")]
    public async Task<IActionResult> AssignPlan(Guid id, [FromBody] AssignTenantPlanRequest request, CancellationToken ct)
    {
        if (Entitlements.IsManagedByPlatform(id)) return ManagedByPlatform();

        // The lock that payments take, so a suspension or a payment at the same time is not undone.
        dbContext.ChangeTracker.Clear();
        await using var transaction = await SubscriptionBilling.BeginAsync(dbContext, ct);
        await SubscriptionBilling.LockTenantAsync(dbContext, id, ct);

        var tenant = await dbContext.Tenants.FirstOrDefaultAsync(t => t.Id == id, ct);
        if (tenant == null) return NotFound();

        var plan = await dbContext.SubscriptionPlans.FirstOrDefaultAsync(p => p.Id == request.PlanId, ct);
        if (plan == null) return BadRequest(new { success = false, message = "Plan not found" });

        if (await SubscriptionBilling.IsBlockedAsync(Entitlements, tenant, ct))
            return Conflict(new
            {
                success = false,
                code = "tenant_blocked",
                message = "องค์กรนี้ถูกระงับหรือปิดใช้งานอยู่ กรุณาเปิดใช้งานองค์กรก่อนเปลี่ยนแพ็กเกจ " +
                          "(This organization is suspended or inactive. Activate it before you change its plan.)"
            });

        object Snapshot() => new { PlanId = tenant.CurrentPlanId, tenant.SubscriptionStatus, tenant.SubscriptionValidUntil };

        // IsActive is already true, or the tenant would be blocked.
        var now = DateTime.UtcNow;
        var before = JsonSerializer.Serialize(Snapshot());
        tenant.CurrentPlanId = plan.Id;
        tenant.SubscriptionStatus = SubscriptionBilling.Active;
        tenant.SubscriptionValidUntil = now.AddMonths(1);
        tenant.UpdatedAt = now;

        dbContext.AuditLogs.Add(new AuditLog
        {
            Id = Guid.NewGuid(),
            TenantId = tenant.Id,
            Username = User.GetUsername(),
            Action = "AssignTenantPlan",
            EntityName = "Tenant",
            EntityId = tenant.Id.ToString(),
            OldValues = before,
            NewValues = JsonSerializer.Serialize(Snapshot()),
            Timestamp = now
        });

        await dbContext.SaveChangesAsync(ct);
        if (transaction is not null)
            await transaction.CommitAsync(ct);

        return Ok(new { success = true, message = $"Assigned plan {plan.Name} successfully" });
    }

    [HttpPost("{id}/suspend")]
    public async Task<IActionResult> SuspendTenant(Guid id, CancellationToken ct)
    {
        // It would look suspended here and still work.
        if (Entitlements.IsManagedByPlatform(id)) return ManagedByPlatform();

        var tenant = await dbContext.Tenants.FirstOrDefaultAsync(t => t.Id == id, ct);
        if (tenant == null) return NotFound();

        tenant.SubscriptionStatus = "Suspended";
        tenant.IsActive = false;
        tenant.UpdatedAt = DateTime.UtcNow;

        dbContext.AuditLogs.Add(new AuditLog
        {
            Id = Guid.NewGuid(),
            TenantId = tenant.Id,
            Username = User.Identity?.Name ?? "SuperAdmin",
            Action = "SuspendTenant",
            EntityName = "Tenant",
            EntityId = tenant.Id.ToString(),
            Timestamp = DateTime.UtcNow
        });

        await dbContext.SaveChangesAsync(ct);

        return Ok(new { success = true, message = "Tenant suspended successfully" });
    }

    [HttpPost("{id}/activate")]
    public async Task<IActionResult> ActivateTenant(Guid id, CancellationToken ct)
    {
        if (Entitlements.IsManagedByPlatform(id)) return ManagedByPlatform();

        var tenant = await dbContext.Tenants.FirstOrDefaultAsync(t => t.Id == id, ct);
        if (tenant == null) return NotFound();

        tenant.SubscriptionStatus = "Active";
        tenant.IsActive = true;
        tenant.UpdatedAt = DateTime.UtcNow;

        dbContext.AuditLogs.Add(new AuditLog
        {
            Id = Guid.NewGuid(),
            TenantId = tenant.Id,
            Username = User.Identity?.Name ?? "SuperAdmin",
            Action = "ActivateTenant",
            EntityName = "Tenant",
            EntityId = tenant.Id.ToString(),
            Timestamp = DateTime.UtcNow
        });

        await dbContext.SaveChangesAsync(ct);

        return Ok(new { success = true, message = "Tenant activated successfully" });
    }

    [HttpPost("{id}/impersonate")]
    public async Task<IActionResult> ImpersonateTenant(Guid id, CancellationToken ct)
    {
        var tenant = await dbContext.Tenants.FirstOrDefaultAsync(t => t.Id == id, ct);
        if (tenant == null)
            return NotFound(new { success = false, message = "ไม่พบองค์กร" });

        var operatorName = User.GetUsername();

        // Signing in as an owner-tenant user would give platform-admin rights in another
        // person's name. The refused attempt is recorded like a successful one.
        if (tenant.Id == ClaimsPrincipalExtensions.PlatformOwnerTenantId)
        {
            dbContext.AuditLogs.Add(new AuditLog
            {
                Id = Guid.NewGuid(),
                TenantId = tenant.Id,
                Username = operatorName,
                Action = "ImpersonateRefused",
                EntityName = "Tenant",
                EntityId = tenant.Id.ToString(),
                NewValues = JsonSerializer.Serialize(new { operatorUserId = User.TryGetUserId(), reason = "platform_owner_tenant" }),
                Timestamp = DateTime.UtcNow
            });
            await dbContext.SaveChangesAsync(ct);

            return StatusCode(StatusCodes.Status403Forbidden,
                new { success = false, message = "ไม่สามารถเข้าใช้งานแทนองค์กรเจ้าของระบบได้" });
        }

        // Short while entitlements are enforced, and as long as an ordinary sign-in otherwise.
        var options = HttpContext?.RequestServices?.GetService<IOptions<PlatformIntegrationOptions>>()?.Value
                      ?? new PlatformIntegrationOptions();
        var issued = await TenantImpersonationHelper.IssueAsync(
            dbContext, jwtTokenService, tenant, operatorName, lifetime: UserSessions.SupportLifetime(options), ct: ct);

        if (issued is null)
            return NotFound(new { success = false, message = "ไม่พบบัญชีผู้ใช้งานที่เปิดใช้งานอยู่ในองค์กรนี้" });

        var token = issued.Token;
        var targetUser = issued.TargetUser;

        var frontendUrl = (_configuration?["App:FrontendBaseUrl"] ?? "http://localhost:5173").Trim().TrimEnd('/');

        var result = new TenantImpersonationResultDto(
            Token: token,
            TenantId: tenant.Id,
            CompanyName: tenant.CompanyName,
            Username: targetUser.Username,
            DisplayName: targetUser.DisplayName,
            Role: targetUser.Role,
            ImpersonatedBy: operatorName,
            ExpiresAt: issued.ExpiresAt,
            FrontendUrl: frontendUrl);

        return Ok(new { success = true, data = result });
    }

    /// <summary>
    /// User names that more than one account has, from before they had to be unique (see
    /// docs/access-release-notes.md). It only reads: nobody is renamed, signed out or removed.
    /// </summary>
    [HttpGet("~/api/superadmin/users/duplicate-usernames")]
    public async Task<IActionResult> GetDuplicateUsernames(CancellationToken ct)
    {
        const int limit = 500;
        var rows = await Usernames.FindDuplicatesAsync(dbContext, limit + 1, ct);
        return Ok(new
        {
            success = true,
            truncated = rows.Count > limit,
            data = rows.Take(limit).GroupBy(r => r.NormalizedName).Select(g => new
            {
                normalizedName = g.Key,
                users = g.Select(u => new { u.UserId, u.TenantId, u.TenantName, u.Username, u.IsActive, u.LastLoginAt })
            })
        });
    }

    /// <summary>สร้างองค์กรใหม่พร้อมคลังหลัก ผังบัญชีเริ่มต้น และผู้ดูแลระบบองค์กร</summary>
    [HttpPost]
    public async Task<IActionResult> CreateTenant([FromBody] CreateTenantRequest request, CancellationToken ct)
    {
        // Without an entitlement it could never be used. Refused before anything is saved.
        if (Entitlements.SnapshotMode)
            return Conflict(new
            {
                success = false,
                code = EntitlementMessages.ManagedByPlatformCode,
                message = EntitlementMessages.CreationManagedByPlatform
            });

        var operatorName = User.GetUsername();
        Guid? operatorTenantId = User.TryGetTenantId(out var parsedTenantId) && parsedTenantId != Guid.Empty
            ? parsedTenantId
            : null;
        var accountingService = HttpContext?.RequestServices?.GetService<IAccountingService>();

        var result = await TenantOnboardingHelper.ProvisionTenantAsync(
            dbContext,
            accountingService,
            request.CompanyName,
            request.TaxId,
            request.Email,
            request.Phone,
            request.Address,
            request.BranchName,
            request.AdminUsername,
            request.AdminPassword,
            request.AdminDisplayName,
            request.PlanId,
            auditActor: operatorName,
            auditAction: "SuperAdminCreateTenant",
            auditTenantId: operatorTenantId,
            ct: ct);

        if (!result.Success || result.Tenant is null || result.AdminUser is null)
            return BadRequest(new { success = false, message = result.Message });

        return Ok(new
        {
            success = true,
            message = "สร้างองค์กรใหม่สำเร็จ",
            data = new
            {
                result.Tenant.Id,
                result.Tenant.CompanyName,
                result.Tenant.SubscriptionStatus,
                result.Tenant.CurrentPlanId,
                AdminUsername = result.AdminUser.Username
            }
        });
    }
}

public record CreateTenantRequest(
    string CompanyName,
    string AdminUsername,
    string AdminPassword,
    string? AdminDisplayName = null,
    string? TaxId = null,
    string? Email = null,
    string? Phone = null,
    string? Address = null,
    string? BranchName = null,
    Guid? PlanId = null);
