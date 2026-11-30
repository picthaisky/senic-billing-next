using System.Security.Cryptography;
using System.Text;

namespace SenicBilling.Infrastructure.Auth;

public static class PasswordHasher
{
    private const string Prefix = "PBKDF2";
    private const int Iterations = 100_000;
    private const int SaltSize = 16;
    private const int KeySize = 32;

    public static string HashPassword(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(SaltSize);
        var hash = Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(password),
            salt,
            Iterations,
            HashAlgorithmName.SHA256,
            KeySize);

        return $"{Prefix}${Iterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}";
    }

    private static readonly Lazy<string> NobodysHash = new(() => HashPassword(Guid.NewGuid().ToString()));

    /// <summary>
    /// Does the work of one check that cannot succeed, so an unknown user name takes as long to
    /// answer as a wrong password.
    /// </summary>
    public static void VerifyNothing(string password) => VerifyPassword(password, NobodysHash.Value, out _);

    public static bool VerifyPassword(string password, string storedHash, out bool needsUpgrade)
    {
        needsUpgrade = false;
        if (string.IsNullOrWhiteSpace(storedHash))
            return false;

        if (storedHash.StartsWith($"{Prefix}$", StringComparison.Ordinal))
        {
            var parts = storedHash.Split('$');
            if (parts.Length != 4 || !int.TryParse(parts[1], out var iterations))
                return false;

            try
            {
                var salt = Convert.FromBase64String(parts[2]);
                var expectedHash = Convert.FromBase64String(parts[3]);
                var actualHash = Rfc2898DeriveBytes.Pbkdf2(
                    Encoding.UTF8.GetBytes(password),
                    salt,
                    iterations,
                    HashAlgorithmName.SHA256,
                    expectedHash.Length);

                return CryptographicOperations.FixedTimeEquals(actualHash, expectedHash);
            }
            catch
            {
                return false;
            }
        }

        // Legacy unsalted SHA-256 fallback (for existing seeded/migrated accounts). It also does the
        // work of the current format, so the time does not show which format an account has.
        VerifyNothing(password);
        var legacyHash = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(password)));
        var matched = CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(legacyHash),
            Encoding.UTF8.GetBytes(storedHash));

        if (matched)
        {
            needsUpgrade = true;
        }

        return matched;
    }
}

