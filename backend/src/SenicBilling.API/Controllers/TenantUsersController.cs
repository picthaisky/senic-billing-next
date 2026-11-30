using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SenicBilling.API.Extensions;
using SenicBilling.API.Security;
using SenicBilling.Application.DTOs;
using SenicBilling.Domain.Entities;
using SenicBilling.Infrastructure.Auth;
using SenicBilling.Infrastructure.Data;
using SenicBilling.Infrastructure.Entitlements;
using SenicBilling.Infrastructure.Payments;

namespace SenicBilling.API.Controllers;

[ApiController]
[Route("api/tenant-users")]
[Authorize]
public class TenantUsersController : ControllerBase
{
    private readonly SenicBillingDbContext _dbContext;

    public TenantUsersController(SenicBillingDbContext dbContext)
    {
        _dbContext = dbContext;
    }

    private Guid GetTenantId() => User.GetTenantId();

    [HttpGet]
    [Authorize(Roles = "Admin,SystemAdmin,SuperAdmin")]
    public async Task<IActionResult> GetUsers(CancellationToken ct)
    {
        var tenantId = GetTenantId();
        var users = await _dbContext.AppUsers
            .Where(u => u.TenantId == tenantId && u.IsActive)
            .Select(u => new UserProfileDto(u.Id, u.Username, u.DisplayName, u.Email, u.Role, u.IsActive))
            .ToListAsync(ct);

        return Ok(new ApiResponse<List<UserProfileDto>>(true, "สำเร็จ", users));
    }

    [HttpPost]
    [Authorize(Roles = "Admin,SystemAdmin,SuperAdmin")]
    public async Task<IActionResult> InviteUser([FromBody] RegisterRequest req, CancellationToken ct)
    {
        var tenantId = GetTenantId();

        if (!PlatformRoles.MayChangeAccess(User))
            return SupportSessions.CannotChangeAccess();

        if (!PlatformRoles.MayAssign(User, tenantId, req.Role))
        {
            return Forbid();
        }

        if (Usernames.Clean(req.Username) is not { } username)
            return BadRequest(new ApiResponse<object>(false, Usernames.InvalidMessage, null));
        if (!PasswordRules.IsAcceptable(req.Password))
            return BadRequest(new ApiResponse<object>(false, PasswordRules.Message, null));

        var userQuota = await EntitlementService.Resolve(HttpContext?.RequestServices, _dbContext)
            .CheckCanAddUserAsync(tenantId, ct);
        if (!userQuota.Allowed)
            return BadRequest(new ApiResponse<object>(false, EntitlementMessages.ForUsers(userQuota), null));

        await using var transaction = await SubscriptionBilling.BeginAsync(_dbContext, ct);
        if (!await Usernames.TryReserveAsync(_dbContext, username, ct))
            return Conflict(new ApiResponse<object>(false, Usernames.TakenMessage, null));

        var user = new AppUser
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            Username = username,
            DisplayName = req.DisplayName,
            Email = req.Email,
            PasswordHash = HashPassword(req.Password),
            Role = PlatformRoles.Normalize(req.Role, "User"),
            IsActive = true,
            CreatedAt = DateTime.UtcNow
        };

        _dbContext.AppUsers.Add(user);
        await _dbContext.SaveChangesAsync(ct);
        if (transaction is not null)
            await transaction.CommitAsync(ct);

        return Ok(new ApiResponse<UserProfileDto>(true, "เพิ่มผู้ใช้สำเร็จ", 
            new UserProfileDto(user.Id, user.Username, user.DisplayName, user.Email, user.Role, user.IsActive)));
    }

    [HttpPut("{id}/role")]
    [Authorize(Roles = "Admin,SystemAdmin,SuperAdmin")]
    public async Task<IActionResult> UpdateRole(Guid id, [FromBody] UpdateRoleRequest req, CancellationToken ct)
    {
        var tenantId = GetTenantId();
        var user = await _dbContext.AppUsers.FirstOrDefaultAsync(u => u.Id == id && u.TenantId == tenantId, ct);
        
        if (user == null) return NotFound("User not found");

        if (!PlatformRoles.MayChangeAccess(User))
            return SupportSessions.CannotChangeAccess();

        if (!PlatformRoles.MayAssign(User, tenantId, req.Role))
        {
            return Forbid();
        }
        
        user.Role = PlatformRoles.Normalize(req.Role, user.Role);
        await _dbContext.SaveChangesAsync(ct);

        return Ok(new ApiResponse<object>(true, "อัปเดตสิทธิ์สำเร็จ", null));
    }

    [HttpDelete("{id}")]
    [Authorize(Roles = "Admin,SystemAdmin,SuperAdmin")]
    public async Task<IActionResult> DeleteUser(Guid id, CancellationToken ct)
    {
        var tenantId = GetTenantId();
        var user = await _dbContext.AppUsers.FirstOrDefaultAsync(u => u.Id == id && u.TenantId == tenantId, ct);
        
        if (user == null) return NotFound("User not found");

        if (!PlatformRoles.MayChangeAccess(User))
            return SupportSessions.CannotChangeAccess();

        var callerId = User.TryGetUserId();
        if (callerId.HasValue && callerId.Value == user.Id)
            return BadRequest(new ApiResponse<object>(false, "ไม่สามารถระงับการใช้งานบัญชีของตนเองได้", null));

        // Soft delete
        user.IsActive = false;
        await _dbContext.SaveChangesAsync(ct);

        return Ok(new ApiResponse<object>(true, "ลบผู้ใช้สำเร็จ", null));
    }

    private static string HashPassword(string password) =>
        PasswordHasher.HashPassword(password);
}

public class UpdateRoleRequest
{
    public string Role { get; set; } = string.Empty;
}
