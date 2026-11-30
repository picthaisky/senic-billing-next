using System.Security.Claims;
using SenicBilling.Infrastructure.Entitlements;

namespace SenicBilling.Infrastructure.Auth;

/// <summary>
/// The one rule for the reserved platform roles. SuperAdmin and SystemAdmin mean something only
/// in the platform-owner tenant; in any other tenant they grant nothing and cannot be assigned.
/// Every path that writes a user or a role, and every place that trusts a role, uses this class.
/// The tenant and the role always come from the validated token (or, at login, from the stored user).
/// </summary>
public static class PlatformRoles
{
    public const string SuperAdmin = "SuperAdmin";
    public const string SystemAdmin = "SystemAdmin";

    /// <summary>A tenant's own administrator. In the platform-owner tenant it is also a platform admin.</summary>
    public const string TenantAdmin = "Admin";

    /// <summary>For database queries: compare with <c>role.Trim().ToLower()</c>.</summary>
    public static readonly string[] ReservedLowercase = ["superadmin", "systemadmin"];

    /// <summary>Set on a token issued so that an operator can look at a tenant as one of its users.</summary>
    public const string ImpersonatedByClaim = "impersonatedBy";

    public const string TenantIdClaim = "tenantId";

    /// <summary>Spaces around the name and letter case are ignored.</summary>
    public static bool IsReserved(string? role) =>
        role is not null && ReservedLowercase.Contains(role.Trim().ToLowerInvariant());

    /// <summary>Whether a user of this tenant may hold the role at all.</summary>
    public static bool MayHold(string? role, Guid tenantId) =>
        !IsReserved(role) || tenantId == PlatformTenant.OwnerTenantId;

    /// <summary>
    /// Whether the caller may give this role to a user, or store permissions for it, in the tenant.
    /// A reserved role needs a platform admin and the platform-owner tenant.
    /// </summary>
    public static bool MayAssign(ClaimsPrincipal? caller, Guid tenantId, string? role) =>
        !IsReserved(role) || (MayHold(role, tenantId) && IsPlatformAdmin(caller));

    /// <summary>The role as it is stored: trimmed, or the fallback when nothing was given.</summary>
    public static string Normalize(string? role, string fallback) =>
        string.IsNullOrWhiteSpace(role) ? fallback : role.Trim();

    /// <summary>Platform admin = an administrator role AND the platform-owner tenant.</summary>
    public static bool GrantsPlatformAdmin(string? role, Guid tenantId) =>
        tenantId == PlatformTenant.OwnerTenantId &&
        role is TenantAdmin or SystemAdmin or SuperAdmin;

    public static bool IsPlatformAdmin(ClaimsPrincipal? user) =>
        user is not null &&
        TenantIdOf(user) == PlatformTenant.OwnerTenantId &&
        !IsImpersonation(user) &&
        (user.IsInRole(TenantAdmin) || user.IsInRole(SystemAdmin) || user.IsInRole(SuperAdmin));

    public static bool IsImpersonation(ClaimsPrincipal user) =>
        user.HasClaim(c => c.Type == ImpersonatedByClaim);

    /// <summary>
    /// Whether the caller may change who can sign in to its tenant: add a user, or change a user's
    /// name, password, role, active flag or email address (a password reset link goes there). A
    /// support session never may, so it ends when its time is up. Every such path asks here.
    /// </summary>
    public static bool MayChangeAccess(ClaimsPrincipal? caller) =>
        caller is not null && !IsImpersonation(caller);

    /// <summary>The length of the audit log's user name column.</summary>
    private const int MaxActorLength = 100;

    /// <summary>
    /// Who the audit log names for a change. In a support session that is the operator, followed by
    /// the user the session acts as. Null when nobody is signed in.
    /// </summary>
    public static string? AuditActor(ClaimsPrincipal? caller)
    {
        var name = caller?.Identity?.Name;
        var supportedBy = caller?.FindFirst(ImpersonatedByClaim)?.Value;
        if (string.IsNullOrWhiteSpace(supportedBy))
            return name;

        var actor = $"{supportedBy.Trim()} (as {name})";
        return actor.Length <= MaxActorLength ? actor : actor[..MaxActorLength];
    }

    /// <summary>
    /// The caller's role, or null when it is a reserved role outside the platform-owner tenant.
    /// Use this instead of reading the role claim directly.
    /// </summary>
    public static string? EffectiveRole(ClaimsPrincipal user)
    {
        var role = user.FindFirst(ClaimTypes.Role)?.Value ?? user.FindFirst("role")?.Value;
        return IsReserved(role) && TenantIdOf(user) != PlatformTenant.OwnerTenantId ? null : role;
    }

    /// <summary>
    /// Runs on every validated token, before any policy, [Authorize(Roles = ...)] attribute, hub or
    /// permission check sees it. Removes the reserved roles of a user outside the platform-owner
    /// tenant, so every later check agrees. Returns false when the token must not be accepted at
    /// all: the platform-owner tenant can never be opened through impersonation.
    /// </summary>
    public static bool ApplyToValidatedToken(ClaimsPrincipal user)
    {
        if (TenantIdOf(user) == PlatformTenant.OwnerTenantId)
            return !IsImpersonation(user);

        foreach (var identity in user.Identities)
        {
            var untrusted = identity.Claims
                .Where(c => IsReserved(c.Value) &&
                            (c.Type == identity.RoleClaimType || c.Type == ClaimTypes.Role || c.Type == "role"))
                .ToList();
            foreach (var claim in untrusted)
                identity.RemoveClaim(claim);
        }

        return true;
    }

    private static Guid? TenantIdOf(ClaimsPrincipal user) =>
        Guid.TryParse(user.FindFirst(TenantIdClaim)?.Value, out var tenantId) ? tenantId : null;
}
