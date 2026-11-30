using System.Globalization;
using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using SenicBilling.Domain.Entities;
using SenicBilling.Infrastructure.Data;
using SenicBilling.Infrastructure.Entitlements;

namespace SenicBilling.Infrastructure.Auth;

/// <summary>
/// Whether a signed token still belongs to a current session. The answer comes from the user's row,
/// so a changed password, role or active flag ends every session at its next request, whichever
/// path made the change. A token from before the stamps has none, and neither has a user whose
/// account has not changed since: such a token works until it expires or the user changes.
/// </summary>
public static class UserSessions
{
    /// <summary>The user's <see cref="AppUser.SecurityStamp"/> when the token was issued. Left out when there was none.</summary>
    public const string StampClaim = "sst";

    /// <summary>When the token was issued, in seconds since 1970 (UTC).</summary>
    public const string IssuedAtClaim = "iat";

    /// <summary>What a token says about its user.</summary>
    public sealed record Claimed(Guid UserId, Guid TenantId, string? Role, Guid? Stamp);

    /// <summary>What the database says about the user.</summary>
    public sealed record Stored(Guid TenantId, string Role, bool IsActive, Guid? Stamp);

    /// <returns>Null when the token does not name a user and a tenant, or its stamp cannot be read.</returns>
    public static Claimed? Read(ClaimsPrincipal user)
    {
        var id = user.FindFirst("id")?.Value
                 ?? user.FindFirst(ClaimTypes.NameIdentifier)?.Value
                 ?? user.FindFirst("sub")?.Value;
        if (!Guid.TryParse(id, out var userId) ||
            !Guid.TryParse(user.FindFirst(PlatformRoles.TenantIdClaim)?.Value, out var tenantId))
            return null;

        Guid? stamp = null;
        if (user.FindFirst(StampClaim)?.Value is { } value)
        {
            if (!Guid.TryParse(value, out var parsed)) return null;
            stamp = parsed;
        }

        return new Claimed(userId, tenantId, user.FindFirst(ClaimTypes.Role)?.Value ?? user.FindFirst("role")?.Value, stamp);
    }

    /// <summary>One lookup by primary key. An error is never taken for a yes: it reaches the caller.</summary>
    public static async Task<bool> IsCurrentAsync(
        SenicBillingDbContext db, Claimed? claimed, CancellationToken ct) =>
        claimed is not null &&
        IsCurrent(claimed, (await LoadAsync(db, [claimed.UserId], ct)).GetValueOrDefault(claimed.UserId));

    public static bool IsCurrent(Claimed claimed, Stored? stored) =>
        stored is { IsActive: true } &&
        stored.TenantId == claimed.TenantId &&
        stored.Stamp == claimed.Stamp &&
        string.Equals(Effective(stored.Role, stored.TenantId), Effective(claimed.Role, claimed.TenantId), StringComparison.Ordinal);

    /// <summary>
    /// A platform role that the user may not hold counts as no role, because it is taken off a token
    /// once the token has been checked (<see cref="PlatformRoles.ApplyToValidatedToken"/>).
    /// </summary>
    private static string? Effective(string? role, Guid tenantId) =>
        PlatformRoles.MayHold(role, tenantId) ? role : null;

    public static Task<Dictionary<Guid, Stored>> LoadAsync(
        SenicBillingDbContext db, IReadOnlyCollection<Guid> userIds, CancellationToken ct) =>
        db.AppUsers.IgnoreQueryFilters().AsNoTracking()
            .Where(u => userIds.Contains(u.Id))
            .Select(u => new { u.Id, u.TenantId, u.Role, u.IsActive, u.SecurityStamp })
            .ToDictionaryAsync(u => u.Id, u => new Stored(u.TenantId, u.Role, u.IsActive, u.SecurityStamp), ct);

    /// <summary>Holds the user's row until the transaction ends.</summary>
    public static async Task LockAsync(SenicBillingDbContext db, Guid userId, CancellationToken ct)
    {
        if (db.Database.IsNpgsql())
            await db.Database.ExecuteSqlAsync(
                $"""SELECT 1 FROM "AppUsers" WHERE "Id" = {userId} FOR NO KEY UPDATE""", ct);
    }

    /// <summary>
    /// How long the old console's "sign in as" lasts. Null means as long as an ordinary sign-in,
    /// which stays so until entitlements are enforced.
    /// </summary>
    public static TimeSpan? SupportLifetime(PlatformIntegrationOptions options) =>
        options.EnforceEntitlements ? ShortSupportLifetime(options) : null;

    /// <summary>How long a support session that the platform asked for lasts.</summary>
    public static TimeSpan ShortSupportLifetime(PlatformIntegrationOptions options) =>
        TimeSpan.FromMinutes(Math.Clamp(options.ImpersonationMinutes, 1, 480));

    /// <summary>
    /// With entitlements enforced every support session is short, also one that was issued earlier
    /// with a longer lifetime. One that does not say when it was issued is refused.
    /// </summary>
    public static bool IsSupportSessionTooOld(
        ClaimsPrincipal user, PlatformIntegrationOptions options, DateTimeOffset utcNow) =>
        PlatformRoles.IsImpersonation(user) &&
        SupportLifetime(options) is { } lifetime &&
        !(long.TryParse(user.FindFirst(IssuedAtClaim)?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var issuedAt) &&
          utcNow.ToUnixTimeSeconds() - issuedAt < (long)lifetime.TotalSeconds);
}
