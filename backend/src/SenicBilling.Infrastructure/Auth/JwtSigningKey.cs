using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Configuration;

namespace SenicBilling.Infrastructure.Auth;

public enum JwtKeyProblem
{
    None,
    Missing,
    TooShort,
    Published
}

/// <summary>
/// Makes sure tokens are never signed or validated with a key that is missing, too short or
/// publicly known. Such a key is replaced, for this process only, by a random one that is put on
/// top of the configuration, so everything that reads <see cref="ConfigurationKey"/> uses the
/// same key. The application keeps running; everybody is signed out when it restarts.
/// </summary>
public static class JwtSigningKey
{
    public const string ConfigurationKey = "JwtSettings:SecretKey";
    public const int MinimumBytes = 32;

    /// <summary>
    /// SHA-256 (lowercase hex) of the keys this repository has contained: the one that was in its
    /// settings files, and the placeholder in stack.env.example. Never the keys themselves.
    /// </summary>
    private static readonly HashSet<string> PublishedKeyHashes = new(StringComparer.Ordinal)
    {
        "aae1f0cbe0ef125347bd12492c598cc4415be49b016846a08caed641323b9304",
        "b3cf5152a10b7a596ff461bfb6e04203341d08239fc80a56ce135f187ef29e6e"
    };

    /// <param name="key">The configured key.</param>
    /// <param name="isPublishedHash">Tests only: decides which hashes count as published.</param>
    public static JwtKeyProblem Check(string? key, Func<string, bool>? isPublishedHash = null)
    {
        if (string.IsNullOrWhiteSpace(key)) return JwtKeyProblem.Missing;

        isPublishedHash ??= PublishedKeyHashes.Contains;
        // A published key is still published with spaces, a line break or quotes around it.
        if (isPublishedHash(Hash(key)) || isPublishedHash(Hash(key.Trim().Trim('"', '\'').Trim())))
            return JwtKeyProblem.Published;

        return Encoding.UTF8.GetByteCount(key) < MinimumBytes ? JwtKeyProblem.TooShort : JwtKeyProblem.None;
    }

    /// <summary>
    /// Call before authentication is set up. Returns why the configured key was replaced, so the
    /// caller can log it (the key itself is never logged), or None when it was kept. In Development
    /// a published key is left alone; a missing or short one is still replaced, so a developer
    /// needs no configuration.
    /// </summary>
    public static JwtKeyProblem EnsureUsable(
        IConfigurationManager configuration, bool isDevelopment, Func<string, bool>? isPublishedHash = null)
    {
        var problem = Check(configuration[ConfigurationKey], isPublishedHash);
        if (problem == JwtKeyProblem.None ||
            (isDevelopment && problem == JwtKeyProblem.Published &&
             Encoding.UTF8.GetByteCount(configuration[ConfigurationKey]!) >= MinimumBytes))
        {
            return JwtKeyProblem.None;
        }

        // The last source added wins over every other one, including environment variables.
        configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            [ConfigurationKey] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(64))
        });
        return problem;
    }

    private static string Hash(string value) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
