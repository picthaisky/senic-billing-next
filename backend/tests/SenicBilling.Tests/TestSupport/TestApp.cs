using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SenicBilling.API.Security;
using SenicBilling.Application.Interfaces;
using SenicBilling.Domain.Entities;
using SenicBilling.Infrastructure.Auth;
using SenicBilling.Infrastructure.Data;

namespace SenicBilling.Tests.TestSupport;

/// <summary>
/// The real application in the Production environment on real PostgreSQL. Nothing here calls Omise,
/// a mail server or MinIO. Of the background work, only the reset emails and the live connection
/// checks run.
/// </summary>
public sealed class TestApp(string database, string? jwtKey, params (string Key, string Value)[] settings)
    : WebApplicationFactory<Program>
{
    public LogRecorder Log { get; } = new();
    public FakePaymentGateway Gateway { get; } = new();
    public FakeEmail Email { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Production");
        builder.UseSetting("ConnectionStrings:DefaultConnection", database);
        if (jwtKey is not null) builder.UseSetting("JwtSettings:SecretKey", jwtKey);
        foreach (var (key, value) in settings) builder.UseSetting(key, value);
        builder.ConfigureLogging(l => l.AddProvider(Log));
        builder.ConfigureServices(services =>
        {
            services.RemoveAll<IHostedService>(); // the workers would send mail and need MinIO
            services.AddHostedService<PasswordResetWorker>();
            services.AddHostedService<HubSessionMonitor>();
            services.AddSingleton<IPaymentService>(Gateway); // Omise is never called
            services.AddSingleton<IEmailService>(Email);
        });
    }

    public static string NewKey() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(48));

    public static AppUser NewUser(Guid tenantId, string role = "Admin", string? username = null, string password = "a-test-password") => new()
    {
        Id = Guid.NewGuid(), TenantId = tenantId, Username = username ?? "u" + Guid.NewGuid().ToString("N")[..8],
        DisplayName = "User", Role = role, IsActive = true, PasswordHash = PasswordHasher.HashPassword(password)
    };

    /// <summary>A token as signing in would give it. The user is saved first: a token counts only while its user exists.</summary>
    public string Token(AppUser user, string? impersonatedBy = null, TimeSpan? lifetime = null)
    {
        using var scope = Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SenicBillingDbContext>();
        if (!db.AppUsers.Any(u => u.Id == user.Id))
        {
            db.AppUsers.Add(user);
            db.SaveChanges();
        }

        return scope.ServiceProvider.GetRequiredService<JwtTokenService>().GenerateToken(user, "T", impersonatedBy, lifetime);
    }

    public async Task<HttpStatusCode> SendAsync(string? token, HttpMethod method, string path) =>
        (await RequestAsync(token, method, path)).StatusCode;

    public async Task<HttpResponseMessage> RequestAsync(string? token, HttpMethod method, string path, object? body = null, string? cookie = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (cookie is not null) request.Headers.Add("Cookie", cookie);
        if (body is not null || method == HttpMethod.Post) request.Content = JsonContent.Create(body ?? new { });
        return await CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false }).SendAsync(request);
    }

    public Task<HttpResponseMessage> LoginAsync(string username, string password, string? cookie = null) =>
        RequestAsync(null, HttpMethod.Post, "/api/auth/login", new { username, password }, cookie);

    public static async Task<JsonElement> JsonAsync(HttpResponseMessage response) =>
        await response.Content.ReadFromJsonAsync<JsonElement>();

    public static async Task<string?> CodeAsync(HttpResponseMessage response) =>
        (await JsonAsync(response)).TryGetProperty("code", out var code) ? code.GetString() : null;

    /// <summary>The token with other claims, signed again: what an earlier version could have issued.</summary>
    public static string Rewrite(string token, string key, Func<string, string?> changeClaim)
    {
        var parts = token.Split('.');
        var payload = parts[1].Replace('-', '+').Replace('_', '/');
        var claims = JsonDocument.Parse(Convert.FromBase64String(payload.PadRight((payload.Length + 3) / 4 * 4, '='))).RootElement;

        var changed = new Dictionary<string, object?>();
        foreach (var claim in claims.EnumerateObject())
        {
            var value = changeClaim(claim.Name);
            if (value is null) continue; // left out
            changed[claim.Name] = value == claim.Name ? claim.Value : long.TryParse(value, out var number) ? number : value;
        }

        var content = parts[0] + "." + Base64Url(JsonSerializer.SerializeToUtf8Bytes(changed));
        return content + "." + Base64Url(HMACSHA256.HashData(Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes(content)));
    }

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
