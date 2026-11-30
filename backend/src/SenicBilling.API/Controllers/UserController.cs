using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SenicBilling.API.Extensions;
using SenicBilling.API.Security;
using SenicBilling.Application.DTOs;
using SenicBilling.Infrastructure.Auth;
using SenicBilling.Infrastructure.Data;

namespace SenicBilling.API.Controllers;

[ApiController]
[Route("api/[controller]")]
[Authorize]
public class UserController(SenicBillingDbContext dbContext) : ControllerBase
{
    /// <summary>Get current user profile</summary>
    [HttpGet("profile")]
    public async Task<ActionResult<ApiResponse<UserProfileDto>>> GetProfile(CancellationToken ct)
    {
        var userId = GetUserId();
        var tenantId = GetTenantId();
        var user = await dbContext.AppUsers
            .FirstOrDefaultAsync(u => u.Id == userId && u.TenantId == tenantId, ct);
        
        if (user is null || !user.IsActive)
        {
            return NotFound(new ApiResponse<UserProfileDto>(false, "ไม่พบข้อมูลผู้ใช้งาน", null));
        }

        var profile = new UserProfileDto(user.Id, user.Username, user.DisplayName, user.Email, user.Role);
        return Ok(new ApiResponse<UserProfileDto>(true, "ดึงข้อมูลสำเร็จ", profile));
    }

    /// <summary>Update current user profile</summary>
    [HttpPut("profile")]
    public async Task<ActionResult<ApiResponse<UserProfileDto>>> UpdateProfile(
        [FromBody] UpdateProfileRequest request, CancellationToken ct)
    {
        var userId = GetUserId();
        var tenantId = GetTenantId();
        var user = await dbContext.AppUsers
            .FirstOrDefaultAsync(u => u.Id == userId && u.TenantId == tenantId, ct);
        
        if (user is null || !user.IsActive)
        {
            return NotFound(new ApiResponse<UserProfileDto>(false, "ไม่พบข้อมูลผู้ใช้งาน", null));
        }

        // A password reset link goes to this address.
        if (SupportSessions.IsAnotherEmail(user.Email, request.Email) && !PlatformRoles.MayChangeAccess(User))
            return SupportSessions.CannotChangeAccess();

        user.DisplayName = request.DisplayName;
        user.Email = request.Email;

        await dbContext.SaveChangesAsync(ct);

        var profile = new UserProfileDto(user.Id, user.Username, user.DisplayName, user.Email, user.Role);
        return Ok(new ApiResponse<UserProfileDto>(true, "อัปเดตข้อมูลสำเร็จ", profile));
    }

    /// <summary>Change password for current user</summary>
    [HttpPut("change-password")]
    public async Task<ActionResult<ApiResponse<string>>> ChangePassword(
        [FromBody] ChangePasswordRequest request, CancellationToken ct)
    {
        var userId = GetUserId();
        var tenantId = GetTenantId();
        var user = await dbContext.AppUsers
            .FirstOrDefaultAsync(u => u.Id == userId && u.TenantId == tenantId, ct);
        
        if (user is null || !user.IsActive)
        {
            return NotFound(new ApiResponse<string>(false, "ไม่พบข้อมูลผู้ใช้งาน", null));
        }

        if (request.CurrentPassword is not { Length: <= PasswordRules.MaxSubmittedLength } ||
            !VerifyPassword(request.CurrentPassword, user.PasswordHash))
        {
            return BadRequest(new ApiResponse<string>(false, "รหัสผ่านปัจจุบันไม่ถูกต้อง", null));
        }

        if (!PasswordRules.IsAcceptable(request.NewPassword))
        {
            return BadRequest(new ApiResponse<string>(false, PasswordRules.Message, null));
        }

        user.PasswordHash = HashPassword(request.NewPassword);

        await dbContext.SaveChangesAsync(ct);

        // Every session has ended now, this one too. The user has just given the password, so this
        // browser gets a new token. A support session never does: it must not become a real sign-in.
        var tokens = HttpContext?.RequestServices?.GetService<JwtTokenService>();
        var newToken = tokens is null || PlatformRoles.IsImpersonation(User)
            ? null
            : tokens.GenerateToken(user, User.FindFirst("tenantName")?.Value ?? string.Empty);

        // The new password ended the browser's place in the sign-in limits as well. It gets it back.
        if (newToken is not null && HttpContext?.RequestServices?.GetService<KnownBrowser>() is { } browsers)
            await browsers.RememberAsync(HttpContext, dbContext, user, ct);

        return Ok(new ApiResponse<string>(true, "เปลี่ยนรหัสผ่านสำเร็จ", newToken));
    }

    private Guid GetUserId() => User.GetUserId();

    private Guid GetTenantId() => User.GetTenantId();

    private static string HashPassword(string password) =>
        PasswordHasher.HashPassword(password);

    private static bool VerifyPassword(string password, string storedHash) =>
        PasswordHasher.VerifyPassword(password, storedHash, out _);
}
