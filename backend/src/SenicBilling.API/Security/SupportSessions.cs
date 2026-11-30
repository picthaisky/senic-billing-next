using Microsoft.AspNetCore.Mvc;
using SenicBilling.Infrastructure.Auth;
using SenicBilling.Infrastructure.Entitlements;

namespace SenicBilling.API.Security;

/// <summary>
/// What a support session ("sign in as") is told when it tries to change who can sign in. The rule
/// itself is <see cref="PlatformRoles.MayChangeAccess"/>.
/// </summary>
public static class SupportSessions
{
    public static ObjectResult CannotChangeAccess() => new(new
    {
        success = false,
        code = EntitlementMessages.SupportCannotChangeAccessCode,
        message = EntitlementMessages.SupportCannotChangeAccess
    })
    {
        StatusCode = StatusCodes.Status403Forbidden
    };

    /// <summary>An empty address and no address are the same.</summary>
    public static bool IsAnotherEmail(string? stored, string? given) =>
        !string.Equals((stored ?? string.Empty).Trim(), (given ?? string.Empty).Trim(), StringComparison.Ordinal);
}
