using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SenicBilling.Infrastructure.Data;

namespace SenicBilling.Infrastructure.Auth;

public class PermissionAuthorizationHandler : AuthorizationHandler<PermissionRequirement>
{
    private readonly IServiceProvider _serviceProvider;

    public PermissionAuthorizationHandler(IServiceProvider serviceProvider)
    {
        _serviceProvider = serviceProvider;
    }

    protected override async Task HandleRequirementAsync(
        AuthorizationHandlerContext context, 
        PermissionRequirement requirement)
    {
        if (context.User.Identity?.IsAuthenticated != true)
        {
            return;
        }

        // Null for a reserved platform role outside the platform-owner tenant: it grants nothing.
        var roleClaim = PlatformRoles.EffectiveRole(context.User);
        var tenantClaim = context.User.FindFirst("tenantId")?.Value;

        if (string.IsNullOrEmpty(roleClaim) || string.IsNullOrEmpty(tenantClaim))
        {
            return;
        }

        // Admin / Platform Admin has all permissions
        if (roleClaim is "Admin" or "SystemAdmin" or "SuperAdmin")
        {
            context.Succeed(requirement);
            return;
        }

        if (!Guid.TryParse(tenantClaim, out var tenantId))
        {
            return;
        }

        using var scope = _serviceProvider.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<SenicBillingDbContext>();

        var hasPermission = await dbContext.RolePermissions
            .Include(rp => rp.Permission)
            .AnyAsync(rp => 
                rp.TenantId == tenantId && 
                rp.RoleName == roleClaim && 
                rp.Permission.Name == requirement.Permission);

        if (hasPermission)
        {
            context.Succeed(requirement);
        }
    }
}
