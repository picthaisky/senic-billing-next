using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SenicBilling.Domain.Entities;
using SenicBilling.Infrastructure.Auth;
using SenicBilling.Infrastructure.Data;
using SenicBilling.Infrastructure.Entitlements;

namespace SenicBilling.API.Services;

/// <summary>
/// Issues a login for an operator who needs to look at a tenant as one of its users.
/// Shared by the super-admin console and the platform integration API so both pick the
/// same target user and both leave an audit record.
/// </summary>
public static class TenantImpersonationHelper
{
    public record Issued(string Token, AppUser TargetUser, DateTime ExpiresAt);

    /// <returns>
    /// null when the tenant has no active user to sign in as. A user with a reserved platform role
    /// is never chosen, and the platform-owner tenant is always refused.
    /// </returns>
    public static async Task<Issued?> IssueAsync(
        SenicBillingDbContext dbContext,
        JwtTokenService jwtTokenService,
        Tenant tenant,
        string operatorName,
        string? reason = null,
        TimeSpan? lifetime = null,
        string? correlationId = null,
        CancellationToken ct = default)
    {
        if (tenant.Id == PlatformTenant.OwnerTenantId)
            return null;

        var targetUser = await dbContext.AppUsers
            .IgnoreQueryFilters()
            .Where(u => u.TenantId == tenant.Id && u.IsActive &&
                        !PlatformRoles.ReservedLowercase.Contains(u.Role.Trim().ToLower()))
            .OrderByDescending(u => u.Role == "Admin" ? 3 : u.Role == "Manager" ? 2 : 1)
            .ThenBy(u => u.CreatedAt)
            .FirstOrDefaultAsync(ct);

        if (targetUser == null)
            return null;

        var now = DateTime.UtcNow;
        var token = jwtTokenService.GenerateToken(targetUser, tenant.CompanyName, operatorName, lifetime);

        var details = new Dictionary<string, object?>
        {
            ["targetUserId"] = targetUser.Id,
            ["targetUsername"] = targetUser.Username,
            ["impersonatedBy"] = operatorName
        };
        if (!string.IsNullOrWhiteSpace(reason)) details["reason"] = reason;
        if (!string.IsNullOrWhiteSpace(correlationId)) details["correlationId"] = correlationId;

        dbContext.AuditLogs.Add(new AuditLog
        {
            Id = Guid.NewGuid(),
            TenantId = tenant.Id,
            Username = operatorName,
            Action = "Impersonate",
            EntityName = "Tenant",
            EntityId = tenant.Id.ToString(),
            NewValues = JsonSerializer.Serialize(details),
            Timestamp = now
        });

        await dbContext.SaveChangesAsync(ct);

        // The token carries the user's security stamp, so it also ends when that user changes.
        // Without an explicit lifetime it lives for JwtSettings:ExpiryMinutes (8 hours by default).
        return new Issued(token, targetUser, now.Add(lifetime ?? TimeSpan.FromHours(8)));
    }
}
