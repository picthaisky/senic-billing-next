using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace SenicBilling.API.Security;

/// <summary>
/// Remembers, in a signed cookie, that a browser has signed in with a name before (or has used that
/// account's password reset link). Such a browser has its own counter in <see cref="AuthThrottle"/>,
/// so wrong passwords that someone else enters for the name never stop it. The cookie does not sign
/// anyone in: the password is still needed, and is limited too. Replacing JWT_SECRET ends every cookie.
/// </summary>
public sealed class KnownBrowser(IConfiguration configuration, TimeProvider? clock = null)
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromDays(180);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <summary>One cookie for each name, so several people can share one computer.</summary>
    private string CookieName(string name) => "senic_kb_" + Convert.ToHexString(Sign("cookie", name))[..16].ToLowerInvariant();

    /// <returns>The browser's id, or null when this browser is not known for the name.</returns>
    public string? Find(HttpRequest? request, string name)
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

        var expected = Encoding.ASCII.GetBytes(Signature(name, parts[0], parts[1]));
        return CryptographicOperations.FixedTimeEquals(expected, Encoding.ASCII.GetBytes(parts[2])) ? parts[1] : null;
    }

    /// <summary>Call it only when nobody else has the name: then only its owner can get the cookie.</summary>
    public void Remember(HttpContext? context, string name)
    {
        if (context is null || Key is null) return;

        var id = Find(context.Request, name) ?? Guid.NewGuid().ToString("N");
        var expires = _clock.GetUtcNow().Add(Lifetime);
        var expiresAt = expires.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);

        context.Response.Cookies.Append(
            CookieName(name),
            $"{expiresAt}.{id}.{Signature(name, expiresAt, id)}",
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

    private string Signature(string name, string expiresAt, string id) =>
        Convert.ToHexString(Sign("browser", $"{expiresAt}.{id}.{name}"));

    private byte[] Sign(string purpose, string value) =>
        HMACSHA256.HashData(Key!, Encoding.UTF8.GetBytes(purpose + ":" + value));

    /// <summary>Its own key, made from the token key, so a cookie can never be used as a token or the reverse.</summary>
    private byte[]? Key =>
        configuration["JwtSettings:SecretKey"] is { Length: > 0 } secret
            ? HKDF.DeriveKey(HashAlgorithmName.SHA256, Encoding.UTF8.GetBytes(secret), 32, info: "senic-billing known browser"u8.ToArray())
            : null;
}
