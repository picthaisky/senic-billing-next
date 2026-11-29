using Microsoft.Extensions.Options;
using SenicBilling.Infrastructure.Entitlements;

namespace SenicBilling.API.PlatformIntegration;

public static class PlatformIntegrationSetup
{
    /// <summary>
    /// Registers the options, the entitlement service and the access policy, and makes Kestrel
    /// listen on the internal port in addition to whatever public address is configured.
    /// </summary>
    public static WebApplicationBuilder AddPlatformIntegration(this WebApplicationBuilder builder)
    {
        var section = builder.Configuration.GetSection(PlatformIntegrationOptions.SectionName);
        builder.Services.Configure<PlatformIntegrationOptions>(section);
        builder.Services.AddScoped<IEntitlementService, EntitlementService>();
        builder.Services.AddSingleton(sp =>
            new PlatformAccessPolicy(sp.GetRequiredService<IOptions<PlatformIntegrationOptions>>().Value));

        var internalPort = section.GetValue<int?>(nameof(PlatformIntegrationOptions.InternalPort))
                           ?? new PlatformIntegrationOptions().InternalPort;

        var change = InternalListenerSetting(
            builder.Configuration[WebHostDefaults.ServerUrlsKey],
            builder.Configuration[WebHostDefaults.HttpPortsKey],
            builder.Configuration[WebHostDefaults.HttpsPortsKey],
            internalPort);

        if (change is { } setting)
            builder.WebHost.UseSetting(setting.Key, setting.Value);

        return builder;
    }

    /// <summary>
    /// Works out which server setting has to change so that the internal port is listened on
    /// as well, without replacing the public address. Returns null when nothing has to change.
    /// </summary>
    /// <remarks>
    /// The public address comes from "urls" (ASPNETCORE_URLS, launchSettings) or from
    /// "http_ports"/"https_ports" (ASPNETCORE_HTTP_PORTS, 8080 in the container image); adding a
    /// Kestrel Listen() call in code would silently discard those, so the setting is extended instead.
    /// </remarks>
    public static (string Key, string Value)? InternalListenerSetting(
        string? urls, string? httpPorts, string? httpsPorts, int internalPort)
    {
        if (internalPort <= 0) return null;

        var internalUrl = $"http://*:{internalPort}";

        if (!string.IsNullOrWhiteSpace(urls))
        {
            var alreadyThere = urls
                .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Any(u => u.EndsWith($":{internalPort}", StringComparison.Ordinal) ||
                          u.EndsWith($":{internalPort}/", StringComparison.Ordinal));
            return alreadyThere ? null : (WebHostDefaults.ServerUrlsKey, $"{urls.TrimEnd(';')};{internalUrl}");
        }

        if (!string.IsNullOrWhiteSpace(httpPorts) || !string.IsNullOrWhiteSpace(httpsPorts))
        {
            var ports = (httpPorts ?? string.Empty)
                .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (ports.Contains(internalPort.ToString())) return null;
            return (WebHostDefaults.HttpPortsKey, string.Join(';', ports.Append(internalPort.ToString())));
        }

        // Nothing configured: Kestrel's own default plus the internal port.
        return (WebHostDefaults.ServerUrlsKey, $"http://localhost:5000;{internalUrl}");
    }
}
