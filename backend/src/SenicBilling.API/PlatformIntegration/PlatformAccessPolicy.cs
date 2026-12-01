using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using SenicBilling.Infrastructure.Entitlements;

namespace SenicBilling.API.PlatformIntegration;

public enum PlatformAccessResult
{
    /// <summary>Not an integration request and not on the internal port: the normal pipeline handles it.</summary>
    NotIntegration,
    /// <summary>Answer 404 with no body, exactly like a path that does not exist.</summary>
    NotFound,
    /// <summary>Right port and address, wrong or missing key: 401.</summary>
    Unauthorized,
    /// <summary>All checks passed: an integration request.</summary>
    Allowed,
    /// <summary>/health on the internal port.</summary>
    Health
}

/// <summary>
/// The access rules of docs/integration-security.md as one pure decision, taken from the
/// facts of the connection: local port, real TCP peer address, request path and key header.
/// </summary>
public sealed class PlatformAccessPolicy
{
    public const string IntegrationPathPrefix = "/internal";
    public const string KeyHeader = "X-Platform-Key";
    public const string ActorHeader = "X-Platform-Actor";
    public const string CorrelationHeader = "X-Correlation-Id";

    private readonly int _internalPort;
    private readonly IReadOnlyList<(IPAddress Network, int PrefixLength)> _networks;
    private readonly IReadOnlyList<byte[]> _keyHashes;

    public PlatformAccessPolicy(PlatformIntegrationOptions options)
    {
        _internalPort = options.InternalPort;
        _networks = (options.AllowedNetworks ?? [])
            .Select(ParseNetwork)
            .Where(n => n is not null)
            .Select(n => n!.Value)
            .ToList();
        _keyHashes = (options.KeyHashes ?? [])
            .Select(ParseHash)
            .Where(h => h is not null)
            .Select(h => h!)
            .ToList();
    }

    /// <summary>
    /// What is set but cannot be used, for the log at the start. Every such mistake makes the
    /// integration API answer 404, which looks the same as "off": the platform cannot tell why.
    /// A value is never repeated: someone may have pasted the key itself where its hash belongs.
    /// </summary>
    public static IReadOnlyList<string> Problems(PlatformIntegrationOptions options)
    {
        var problems = new List<string>();
        var hashes = (options.KeyHashes ?? []).Where(h => !string.IsNullOrWhiteSpace(h)).ToList();
        var networks = (options.AllowedNetworks ?? []).Where(n => !string.IsNullOrWhiteSpace(n)).ToList();
        var badHashes = hashes.Count(h => ParseHash(h) is null);
        var badNetworks = networks.Count(n => ParseNetwork(n) is null);

        if (badHashes > 0)
            problems.Add($"PlatformIntegration:KeyHashes (PLATFORM_KEY_HASH): {badHashes} of {hashes.Count} cannot be used. " +
                         "Each must be the SHA-256 of a key as 64 hex characters, not the key itself.");
        if (badNetworks > 0)
            problems.Add($"PlatformIntegration:AllowedNetworks (PLATFORM_ALLOWED_NETWORK): {badNetworks} of {networks.Count} " +
                         "is not an address or a CIDR range (e.g. 172.30.0.10/32).");
        if (hashes.Count > badHashes && networks.Count == badNetworks)
            problems.Add("PlatformIntegration:AllowedNetworks (PLATFORM_ALLOWED_NETWORK) allows no address, so every call of the platform is answered 404.");
        if (hashes.Count > 0 && options.InternalPort <= 0)
            problems.Add("PlatformIntegration:InternalPort (PLATFORM_INTERNAL_PORT) is 0, so the integration API has no port to answer on.");
        return problems;
    }

    /// <summary>With no usable key hash the integration API is off.</summary>
    public bool IsEnabled => _keyHashes.Count > 0 && _internalPort > 0;

    public PlatformAccessResult Evaluate(int localPort, IPAddress? remoteAddress, PathString path, string? presentedKey)
    {
        var onInternalPort = _internalPort > 0 && localPort == _internalPort;
        var isIntegrationPath = path.StartsWithSegments(IntegrationPathPrefix, StringComparison.OrdinalIgnoreCase);

        if (!isIntegrationPath)
        {
            if (!onInternalPort)
                return PlatformAccessResult.NotIntegration;

            // The internal port serves nothing but the integration API and /health.
            return path.Equals("/health", StringComparison.OrdinalIgnoreCase)
                ? PlatformAccessResult.Health
                : PlatformAccessResult.NotFound;
        }

        if (!IsEnabled) return PlatformAccessResult.NotFound;            // off
        if (!onInternalPort) return PlatformAccessResult.NotFound;       // check 2
        if (!IsAddressAllowed(remoteAddress)) return PlatformAccessResult.NotFound; // check 3
        return IsKeyValid(presentedKey)                                  // check 4
            ? PlatformAccessResult.Allowed
            : PlatformAccessResult.Unauthorized;
    }

    public bool IsAddressAllowed(IPAddress? address)
    {
        if (address is null) return false;
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();

        var bytes = address.GetAddressBytes();
        foreach (var (network, prefixLength) in _networks)
        {
            if (network.AddressFamily != address.AddressFamily) continue;
            if (PrefixMatches(network.GetAddressBytes(), bytes, prefixLength)) return true;
        }

        return false;
    }

    public bool IsKeyValid(string? presentedKey)
    {
        if (string.IsNullOrEmpty(presentedKey)) return false;

        var presentedHash = SHA256.HashData(Encoding.UTF8.GetBytes(presentedKey));
        var match = false;
        // No early exit: every configured hash is compared in constant time.
        foreach (var hash in _keyHashes)
        {
            match |= CryptographicOperations.FixedTimeEquals(presentedHash, hash);
        }

        return match;
    }

    private static bool PrefixMatches(byte[] network, byte[] address, int prefixLength)
    {
        var fullBytes = prefixLength / 8;
        for (var i = 0; i < fullBytes; i++)
        {
            if (network[i] != address[i]) return false;
        }

        var remainingBits = prefixLength % 8;
        if (remainingBits == 0) return true;

        var mask = (byte)(0xFF << (8 - remainingBits));
        return (network[fullBytes] & mask) == (address[fullBytes] & mask);
    }

    private static (IPAddress Network, int PrefixLength)? ParseNetwork(string? entry)
    {
        if (string.IsNullOrWhiteSpace(entry)) return null;

        var text = entry.Trim();
        var slash = text.IndexOf('/');
        var addressPart = slash >= 0 ? text[..slash] : text;
        if (!IPAddress.TryParse(addressPart, out var address)) return null;
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();

        var maxPrefix = address.AddressFamily == AddressFamily.InterNetwork ? 32 : 128;
        var prefixLength = maxPrefix;
        if (slash >= 0 &&
            (!int.TryParse(text[(slash + 1)..], out prefixLength) || prefixLength < 0 || prefixLength > maxPrefix))
        {
            return null; // an entry that cannot be read allows nobody
        }

        return (address, prefixLength);
    }

    private static byte[]? ParseHash(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex)) return null;
        var text = hex.Trim();
        if (text.Length != 64) return null;
        try
        {
            return Convert.FromHexString(text);
        }
        catch (FormatException)
        {
            return null;
        }
    }
}
