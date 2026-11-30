using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace SenicBilling.Infrastructure.Services;

/// <summary>
/// The link to the document's own page in a payment reminder: a PromptPay payment made there is
/// matched to the document. A payment made through a gateway payment link cannot be.
/// </summary>
public sealed class PaymentReminderLink
{
    private const string DevelopmentDefault = "http://localhost:5173";

    private readonly string? _baseUrl;

    /// <summary>The address always comes from the settings, never from a request.</summary>
    public PaymentReminderLink(IServiceProvider? services)
    {
        var configured = services?.GetService<IConfiguration>()?["App:FrontendBaseUrl"];
        var isDevelopment = services?.GetService<IHostEnvironment>()?.IsDevelopment() == true;
        _baseUrl = BaseUrl(configured, isDevelopment);
    }

    /// <summary>False when customers could not open the link. Reminders are then sent without it.</summary>
    public bool IsUsable => _baseUrl is not null;

    /// <summary>The link, or an empty string when it is not usable.</summary>
    public string For(Guid documentId) => _baseUrl is null ? string.Empty : $"{_baseUrl}/print/{documentId}";

    public static void LogUnusable(ILogger? logger) =>
        logger?.LogError(
            "Payment reminders are sent without a link: App:FrontendBaseUrl (APP_FRONTEND_BASE_URL) is not a public web address");

    private static string? BaseUrl(string? configured, bool isDevelopment)
    {
        if (isDevelopment && string.IsNullOrWhiteSpace(configured)) configured = DevelopmentDefault;

        return Uri.TryCreate(configured?.Trim(), UriKind.Absolute, out var uri) &&
               (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp) &&
               (isDevelopment || !uri.IsLoopback)
            ? uri.GetLeftPart(UriPartial.Path).TrimEnd('/')
            : null;
    }
}
