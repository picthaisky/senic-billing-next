using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.Options;
using SenicBilling.Infrastructure.Auth;
using SenicBilling.Infrastructure.Data;
using SenicBilling.Infrastructure.Entitlements;

namespace SenicBilling.API.Security;

/// <summary>
/// Runs on every correctly signed token, before any policy, role attribute, hub or permission check
/// reads it. A refused token is the same as no token: pages for anonymous visitors still work.
/// </summary>
public static class SessionValidation
{
    public const string Refused = "This token is not accepted.";

    public static async Task ValidateAsync(TokenValidatedContext context)
    {
        var user = context.Principal;
        if (user is null)
        {
            context.Fail(Refused);
            return;
        }

        var services = context.HttpContext.RequestServices;
        var options = services.GetRequiredService<IOptions<PlatformIntegrationOptions>>().Value;

        if (!PlatformRoles.ApplyToValidatedToken(user) ||
            UserSessions.IsSupportSessionTooOld(user, options, DateTimeOffset.UtcNow) ||
            // An error here ends the request with an error. It never lets the token through.
            !await UserSessions.IsCurrentAsync(
                services.GetRequiredService<SenicBillingDbContext>(),
                UserSessions.Read(user),
                context.HttpContext.RequestAborted))
        {
            context.Fail(Refused);
        }
    }
}
