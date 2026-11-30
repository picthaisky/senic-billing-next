using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using SenicBilling.Domain.Entities;
using SenicBilling.Infrastructure.Auth;
using SenicBilling.Infrastructure.Data;

namespace SenicBilling.API.Security;

/// <summary>
/// Remembers, in a signed cookie, that a browser has signed in with a name before (or has used that
/// account's password reset link). Such a browser has its own counter in <see cref="AuthThrottle"/>,
/// so wrong passwords that someone else enters for the name do not stop it. The cookie does not sign
/// anyone in: the password is still needed, and is limited too. The cookie belongs to the account as
/// it was when the cookie was made: a new password, role, user name or active flag ends every cookie
/// of the account, and so does replacing JWT_SECRET.
/// </summary>
public sealed class KnownBrowser(IConfiguration configuration, TimeProvider? clock = null)
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromDays(180);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <summary>One cookie for each name, so several people can share one computer.</summary>
    private string CookieName(string name) => "senic_kb_" + Convert.ToHexString(Sign("cookie", name))[..16].ToLowerInvariant();

    /// <summary>
    /// The browser's id when it is known for the one account that has this name, as that account is
    /// now. Nothing is read from the database unless the request brings a cookie for the name.
    /// </summary>
    public async Task<string?> FindAsync(HttpRequest? request, SenicBillingDbContext db, string name, CancellationToken ct)
    {
        if (request is null || Key is null || !request.Cookies.ContainsKey(CookieName(name)))
            return null;

        var stamps = await db.AppUsers.IgnoreQueryFilters().AsNoTracking()
            .Where(u => u.Username.Trim().ToLower() == name)
            .OrderBy(u => u.Id)
            .Select(u => u.SecurityStamp)
            .Take(2)
            .ToListAsync(ct);
        return stamps.Count == 1 ? Find(request, name, stamps[0]) : null;
    }

    /// <returns>The browser's id, or null when this browser is not known for the name and the account's stamp.</returns>
    public string? Find(HttpRequest? request, string name, Guid? stamp)
    {
        if (request is null || Key is null ||
            !request.Cookies.TryGetValue(CookieName(name), out var value) || value.Length > 200)
            return null;

        // <expiry in seconds>.<id>.<signature>
        var parts = value.Split('.');
        if (parts.Length != 3 ||
            !long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var expiresAt) ||
            expiresAt <= _clock.GetUtcNow().ToUnixTimeSeconds() ||
            !Guid.TryParseExact(parts[1], "N", out _))
            return null;

        var expected = Encoding.ASCII.GetBytes(Signature(name, parts[0], parts[1], stamp));
        return CryptographicOperations.FixedTimeEquals(expected, Encoding.ASCII.GetBytes(parts[2])) ? parts[1] : null;
    }

    /// <summary>Makes this browser known for the user's name, but only when nobody else has the name.</summary>
    /// <returns>False when the name is shared, so no browser can be known for it.</returns>
    public async Task<bool> RememberAsync(HttpContext? context, SenicBillingDbContext db, AppUser user, CancellationToken ct)
    {
        var name = Usernames.Normalize(user.Username);
        if (await Usernames.IsUsedAsync(db, name, user.Id, ct))
            return false;

        Remember(context, name, user.SecurityStamp);
        return true;
    }

    /// <summary>Call it only when nobody else has the name: then only its owner can get the cookie.</summary>
    public void Remember(HttpContext? context, string name, Guid? stamp)
    {
        if (context is null || Key is null) return;

        var id = Find(context.Request, name, stamp) ?? Guid.NewGuid().ToString("N");
        var expires = _clock.GetUtcNow().Add(Lifetime);
        var expiresAt = expires.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);

        context.Response.Cookies.Append(
            CookieName(name),
            $"{expiresAt}.{id}.{Signature(name, expiresAt, id, stamp)}",
            new CookieOptions
            {
                HttpOnly = true,
                Secure = true,
                SameSite = SameSiteMode.Strict,
                Path = "/api/auth",
                Expires = expires,
                IsEssential = true
            });
    }

    /// <summary>The stamp is signed but not sent, so the cookie says nothing about the account.</summary>
    private string Signature(string name, string expiresAt, string id, Guid? stamp) =>
        Convert.ToHexString(Sign("browser", $"{expiresAt}.{id}.{stamp?.ToString("N") ?? "-"}.{name}"));

    private byte[] Sign(string purpose, string value) =>
        HMACSHA256.HashData(Key!, Encoding.UTF8.GetBytes(purpose + ":" + value));

    /// <summary>Its own key, made from the token key, so a cookie can never be used as a token or the reverse.</summary>
    private byte[]? Key =>
        configuration["JwtSettings:SecretKey"] is { Length: > 0 } secret
            ? HKDF.DeriveKey(HashAlgorithmName.SHA256, Encoding.UTF8.GetBytes(secret), 32, info: "senic-billing known browser"u8.ToArray())
            : null;
}
