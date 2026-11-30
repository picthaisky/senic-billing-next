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
[Route("api/admin/users")]
[Authorize(Roles = "Admin,SystemAdmin,SuperAdmin")]
public class AdminUsersController(SenicBillingDbContext dbContext) : ControllerBase
{
    [HttpGet]
    public async Task<ActionResult<ApiResponse<List<UserProfileDto>>>> GetUsers(CancellationToken ct)
    {
        var tenantId = GetTenantId();
        var users = await dbContext.AppUsers
            .Where(u => u.TenantId == tenantId)
            .OrderByDescending(u => u.CreatedAt)
            .ToListAsync(ct);

        var dtos = users.Select(u => new UserProfileDto(u.Id, u.Username, u.DisplayName, u.Email, u.Role, u.IsActive)).ToList();
        
        return Ok(new ApiResponse<List<UserProfileDto>>(true, "สำเร็จ", dtos));
    }

    [HttpPost]
    public async Task<ActionResult<ApiResponse<UserProfileDto>>> CreateUser([FromBody] CreateUserRequest request, CancellationToken ct)
    {
        var tenantId = GetTenantId();

        if (!PlatformRoles.MayChangeAccess(User))
            return SupportSessions.CannotChangeAccess();

        if (!PlatformRoles.MayAssign(User, tenantId, request.Role))
        {
            return Forbid();
        }

        if (Usernames.Clean(request.Username) is not { } username)
            return BadRequest(new ApiResponse<UserProfileDto>(false, Usernames.InvalidMessage, null));
        if (!PasswordRules.IsAcceptable(request.Password))
            return BadRequest(new ApiResponse<UserProfileDto>(false, PasswordRules.Message, null));

        var userQuota = await EntitlementService.Resolve(HttpContext?.RequestServices, dbContext)
            .CheckCanAddUserAsync(tenantId, ct);
        if (!userQuota.Allowed)
            return BadRequest(new ApiResponse<UserProfileDto>(false, EntitlementMessages.ForUsers(userQuota), null));

        await using var transaction = await SubscriptionBilling.BeginAsync(dbContext, ct);
        if (!await Usernames.TryReserveAsync(dbContext, username, ct))
        {
            return BadRequest(new ApiResponse<UserProfileDto>(false, Usernames.TakenMessage, null));
        }

        var user = new AppUser
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            Username = username,
            DisplayName = request.DisplayName ?? username,
            Email = request.Email,
            PasswordHash = HashPassword(request.Password),
            Role = PlatformRoles.Normalize(request.Role, "User"),
            IsActive = true,
            CreatedAt = DateTime.UtcNow
        };

        dbContext.AppUsers.Add(user);
        await dbContext.SaveChangesAsync(ct);
        if (transaction is not null)
            await transaction.CommitAsync(ct);

        var dto = new UserProfileDto(user.Id, user.Username, user.DisplayName, user.Email, user.Role, user.IsActive);
        return Ok(new ApiResponse<UserProfileDto>(true, "สร้างผู้ใช้งานสำเร็จ", dto));
    }

    [HttpPut("{id:guid}")]
    public async Task<ActionResult<ApiResponse<UserProfileDto>>> UpdateUser(Guid id, [FromBody] UpdateUserRequest request, CancellationToken ct)
    {
        var tenantId = GetTenantId();
        var user = await dbContext.AppUsers.FirstOrDefaultAsync(u => u.Id == id && u.TenantId == tenantId, ct);
        
        if (user is null)
            return NotFound(new ApiResponse<UserProfileDto>(false, "ไม่พบผู้ใช้งาน", null));

        if (!string.IsNullOrWhiteSpace(request.Password) && !PasswordRules.IsAcceptable(request.Password))
            return BadRequest(new ApiResponse<UserProfileDto>(false, PasswordRules.Message, null));

        // A new user name, when one is given that differs from the stored one.
        string? newUsername = null;
        if (request.Username is not null && !string.Equals(request.Username.Trim(), user.Username, StringComparison.Ordinal))
        {
            newUsername = Usernames.Clean(request.Username);
            if (newUsername is null)
                return BadRequest(new ApiResponse<UserProfileDto>(false, Usernames.InvalidMessage, null));
        }

        var changesAccess =
            newUsername is not null ||
            !string.IsNullOrWhiteSpace(request.Password) ||
            (!string.IsNullOrWhiteSpace(request.Role) && PlatformRoles.Normalize(request.Role, user.Role) != user.Role) ||
            (request.Email is not null && SupportSessions.IsAnotherEmail(user.Email, request.Email));
        if (changesAccess && !PlatformRoles.MayChangeAccess(User))
            return SupportSessions.CannotChangeAccess();

        if (!string.IsNullOrWhiteSpace(request.Role))
        {
            if (!PlatformRoles.MayAssign(User, tenantId, request.Role))
            {
                return Forbid();
            }
            user.Role = PlatformRoles.Normalize(request.Role, user.Role);
        }

        // The name is checked and saved in one transaction, like the name of a new user. Changing it
        // ends the user's sessions (see SenicBillingDbContext).
        await using var transaction = newUsername is null ? null : await SubscriptionBilling.BeginAsync(dbContext, ct);
        if (newUsername is not null)
        {
            if (!await Usernames.TryReserveAsync(dbContext, newUsername, ct, exceptUserId: user.Id))
                return BadRequest(new ApiResponse<UserProfileDto>(false, Usernames.TakenMessage, null));
            user.Username = newUsername;
        }

        user.DisplayName = request.DisplayName ?? user.DisplayName;
        user.Email = request.Email ?? user.Email;

        if (!string.IsNullOrWhiteSpace(request.Password))
        {
            user.PasswordHash = HashPassword(request.Password);
        }

        await dbContext.SaveChangesAsync(ct);
        if (transaction is not null)
            await transaction.CommitAsync(ct);

        var dto = new UserProfileDto(user.Id, user.Username, user.DisplayName, user.Email, user.Role, user.IsActive);
        return Ok(new ApiResponse<UserProfileDto>(true, "อัปเดตผู้ใช้งานสำเร็จ", dto));
    }

    [HttpPut("{id:guid}/status")]
    public async Task<ActionResult<ApiResponse<bool>>> ToggleUserStatus(Guid id, [FromBody] ToggleStatusRequest request, CancellationToken ct)
    {
        var tenantId = GetTenantId();
        var user = await dbContext.AppUsers.FirstOrDefaultAsync(u => u.Id == id && u.TenantId == tenantId, ct);
        
        if (user is null)
            return NotFound(new ApiResponse<bool>(false, "ไม่พบผู้ใช้งาน", false));

        if (!PlatformRoles.MayChangeAccess(User))
            return SupportSessions.CannotChangeAccess();

        // Prevent admin from disabling themselves
        var currentUserId = GetUserId();
        if (user.Id == currentUserId && !request.IsActive)
        {
            return BadRequest(new ApiResponse<bool>(false, "ไม่สามารถระงับการใช้งานบัญชีของตนเองได้", false));
        }

        if (!user.IsActive && request.IsActive)
        {
            var userQuota = await EntitlementService.Resolve(HttpContext?.RequestServices, dbContext)
                .CheckCanAddUserAsync(tenantId, ct);
            if (!userQuota.Allowed)
                return BadRequest(new ApiResponse<bool>(false, EntitlementMessages.ForUsers(userQuota), false));
        }

        user.IsActive = request.IsActive;
        await dbContext.SaveChangesAsync(ct);

        return Ok(new ApiResponse<bool>(true, "อัปเดตสถานะสำเร็จ", true));
    }

    private Guid GetTenantId() => User.GetTenantId();

    private Guid GetUserId() => User.TryGetUserId() ?? Guid.Empty;

    private static string HashPassword(string password) =>
        PasswordHasher.HashPassword(password);
}

public record CreateUserRequest(string Username, string? DisplayName, string? Email, string Password, string Role);
/// <param name="Username">A new user name. Left out, or the same as now, changes nothing.</param>
public record UpdateUserRequest(string? DisplayName, string? Email, string? Password, string? Role, string? Username = null);
public record ToggleStatusRequest(bool IsActive);
