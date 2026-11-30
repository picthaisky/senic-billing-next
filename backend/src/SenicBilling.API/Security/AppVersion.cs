using Microsoft.AspNetCore.Diagnostics.HealthChecks;

namespace SenicBilling.API.Security;

/// <summary>
/// Which build is running. The image is built with APP_VERSION set to its tag (for example
/// <c>sha-0123abc</c>), and the health endpoints return it in the <c>X-App-Version</c> header, so
/// a deployment can be confirmed from outside. The health body and status codes are unchanged.
/// </summary>
public static class AppVersion
{
    public const string Header = "X-App-Version";
    public const string Unknown = "unknown";

    public static string Current { get; } = Read(Environment.GetEnvironmentVariable("APP_VERSION"));

    /// <summary>Only a plain tag is repeated in a response header; anything else is "unknown".</summary>
    public static string Read(string? value)
    {
        var text = value?.Trim();
        if (string.IsNullOrEmpty(text) || text.Length > 64) return Unknown;
        foreach (var c in text)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-')) return Unknown;
        }
        return text;
    }

    public static HealthCheckOptions HealthOptions() => new()
    {
        // Same body as the default writer (the status as plain text), plus the header.
        ResponseWriter = (context, report) =>
        {
            context.Response.Headers[Header] = Current;
            context.Response.ContentType = "text/plain";
            return context.Response.WriteAsync(report.Status.ToString());
        }
    };
}
