namespace SenicBilling.Infrastructure.Auth;

/// <summary>A web address from the settings that users may be sent to.</summary>
public static class HttpsLink
{
    /// <summary>The address, or null when it is missing or is not an https address of another computer.</summary>
    public static string? Parse(string? configured) =>
        Uri.TryCreate(configured?.Trim(), UriKind.Absolute, out var uri) &&
        uri.Scheme == Uri.UriSchemeHttps &&
        uri.Host.Length > 0 &&
        !uri.IsLoopback &&
        uri.UserInfo.Length == 0
            ? uri.AbsoluteUri
            : null;
}
