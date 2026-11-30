using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SenicBilling.Application.Interfaces;
using SenicBilling.Domain.Entities;
using SenicBilling.Infrastructure.Auth;
using SenicBilling.Infrastructure.Entitlements;
using SenicBilling.Tests.TestSupport;
using static SenicBilling.Tests.TestSupport.SecurityTestHelpers;

namespace SenicBilling.Tests;

/// <summary>
/// The real application in the Production environment on real PostgreSQL: the token checks, the
/// role attributes, the policies and the startup work exactly as deployed.
/// </summary>
[Collection(PostgresCollection.Name)]
public class SecurityReleaseHostTests(PostgresServer server)
{
    private static readonly Guid Owner = PlatformTenant.OwnerTenantId;

    private sealed class App(string database, string? jwtKey, params (string Key, string Value)[] settings)
        : WebApplicationFactory<Program>
    {
        public LogRecorder Log { get; } = new();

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
                services.AddScoped<IPaymentService, FakePaymentGateway>(); // Omise is never called
            });
        }

        public string Token(AppUser user, string? impersonatedBy = null)
        {
            using var scope = Services.CreateScope();
            return scope.ServiceProvider.GetRequiredService<JwtTokenService>().GenerateToken(user, "T", impersonatedBy);
        }

        public async Task<HttpStatusCode> SendAsync(string? token, HttpMethod method, string path)
        {
            using var request = new HttpRequestMessage(method, path);
            if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            if (method == HttpMethod.Post) request.Content = JsonContent.Create(new { });
            return (await CreateClient().SendAsync(request)).StatusCode;
        }
    }

    private static string NewKey() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(48));

    private static AppUser NewUser(Guid tenantId, string role, string? username = null) => new()
    {
        Id = Guid.NewGuid(), TenantId = tenantId, Username = username ?? "u" + Guid.NewGuid().ToString("N")[..8],
        DisplayName = "User", Role = role, IsActive = true, PasswordHash = PasswordHasher.HashPassword("a-test-password")
    };

    [Fact]
    public async Task ReservedRoles_GiveNothing_OutsideTheOwnerTenant_InTheWholePipeline()
    {
        var database = await server.CreateDatabaseAsync();
        var tenantId = Guid.NewGuid();
        await using (var db = PostgresServer.Context(database))
        {
            db.Tenants.Add(new Tenant { Id = tenantId, CompanyName = "Shop", SubscriptionStatus = "Active" });
            await db.SaveChangesAsync();
        }
        await using var app = new App(database, NewKey());

        string[] platform = ["/api/superadmin/tenants", "/api/superadmin/billing/stats", "/api/superadmin/billing/payments-to-review", "/api/superadmin/plans"];
        string[] admin = ["/api/admin/users", "/api/admin/roles", "/api/tenant-users", "/api/audit-logs"];

        foreach (var role in new[] { "SuperAdmin", "SystemAdmin" })
        {
            var misplaced = app.Token(NewUser(tenantId, role));
            foreach (var path in platform.Concat(admin)) // the policy, and every [Authorize(Roles = ...)]
                Assert.Equal((path, HttpStatusCode.Forbidden), (path, await app.SendAsync(misplaced, HttpMethod.Get, path)));
            Assert.Equal(HttpStatusCode.Forbidden, await app.SendAsync(misplaced, HttpMethod.Post, "/api/subscriptions/checkout"));
            // Still an ordinary signed-in user, including on the hub.
            Assert.Equal(HttpStatusCode.OK, await app.SendAsync(misplaced, HttpMethod.Get, "/api/subscriptions/plans"));
            Assert.Equal(HttpStatusCode.OK, await app.SendAsync(misplaced, HttpMethod.Post, "/hubs/billing/negotiate?negotiateVersion=1"));

            var owner = app.Token(NewUser(Owner, role));
            foreach (var path in platform.Concat(admin))
                Assert.Equal((path, HttpStatusCode.OK), (path, await app.SendAsync(owner, HttpMethod.Get, path)));
        }

        var tenantAdmin = app.Token(NewUser(tenantId, "Admin"));
        foreach (var path in platform)
            Assert.Equal((path, HttpStatusCode.Forbidden), (path, await app.SendAsync(tenantAdmin, HttpMethod.Get, path)));
        foreach (var path in admin)
            Assert.Equal((path, HttpStatusCode.OK), (path, await app.SendAsync(tenantAdmin, HttpMethod.Get, path)));

        // Only a platform admin may decide about a payment. The caller is checked first.
        const string resolve = "/api/superadmin/billing/payments-to-review/chrg_unknown/resolve";
        Assert.Equal(HttpStatusCode.Unauthorized, await app.SendAsync(null, HttpMethod.Post, resolve));
        Assert.Equal(HttpStatusCode.Forbidden, await app.SendAsync(tenantAdmin, HttpMethod.Post, resolve));
        Assert.Equal(HttpStatusCode.Forbidden, await app.SendAsync(app.Token(NewUser(tenantId, "SuperAdmin")), HttpMethod.Post, resolve));
        Assert.Equal(HttpStatusCode.BadRequest, await app.SendAsync(app.Token(NewUser(Owner, "Admin")), HttpMethod.Post, resolve));

        // Register no longer exists, for anyone.
        foreach (var token in new[] { null, tenantAdmin, app.Token(NewUser(Owner, "SuperAdmin")) })
            Assert.Equal(HttpStatusCode.NotFound, await app.SendAsync(token, HttpMethod.Post, "/api/auth/register"));

        // Impersonation works for a tenant, and is refused everywhere for the owner tenant, so a
        // token issued before this release is worth nothing.
        Assert.Equal(HttpStatusCode.OK, await app.SendAsync(app.Token(NewUser(tenantId, "Admin"), "operator"), HttpMethod.Get, "/api/admin/users"));
        var oldToken = app.Token(NewUser(Owner, "Admin"), "operator");
        foreach (var path in platform.Concat(admin).Append("/api/subscriptions/plans"))
            Assert.Equal((path, HttpStatusCode.Unauthorized), (path, await app.SendAsync(oldToken, HttpMethod.Get, path)));
        Assert.Equal(HttpStatusCode.Unauthorized, await app.SendAsync(oldToken, HttpMethod.Post, "/hubs/billing/negotiate?negotiateVersion=1"));
        Assert.Equal(HttpStatusCode.Unauthorized, await app.SendAsync(null, HttpMethod.Get, $"/hubs/billing?access_token={oldToken}"));
    }

    public static TheoryData<string?, string> BadKeys => new()
    {
        { null, "Missing" }, // the setting is absent: appsettings.json has an empty value
        { "", "Missing" },   // what compose sends when JWT_SECRET is not set
        { "a-key-that-is-too-short-12345", "TooShort" }
    };

    [Theory]
    [MemberData(nameof(BadKeys))]
    public async Task InProduction_ABadKey_IsNeverUsed_AndTheApplicationRuns(string? key, string problem)
    {
        var database = await server.CreateDatabaseAsync();
        var user = NewUser(Owner, "Admin", "operator1");
        await using (var db = PostgresServer.Context(database))
        {
            db.AppUsers.Add(user);
            await db.SaveChangesAsync();
        }
        await using var app = new App(database, key);

        // Sign in and use the token: signing and validation use the same replacement key.
        var login = await app.CreateClient().PostAsJsonAsync("/api/auth/login", new { username = "operator1", password = "a-test-password" });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var token = (await login.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("data").GetProperty("token").GetString()!;
        Assert.Equal(HttpStatusCode.OK, await app.SendAsync(token, HttpMethod.Get, "/api/auth/me"));
        Assert.Equal(HttpStatusCode.OK, await app.SendAsync(token, HttpMethod.Get, "/api/superadmin/tenants"));

        // A token signed with the configured value is refused.
        if (!string.IsNullOrEmpty(key))
            Assert.Equal(HttpStatusCode.Unauthorized, await app.SendAsync(Resign(token, key), HttpMethod.Get, "/api/auth/me"));
        // Another process has another key.
        await using var other = new App(database, key);
        Assert.Equal(HttpStatusCode.Unauthorized, await other.SendAsync(token, HttpMethod.Get, "/api/auth/me"));

        var critical = app.Log.Entries.Where(e => e.Level == LogLevel.Critical && e.Text.Contains("JWT_SECRET")).ToList();
        Assert.Contains(problem, Assert.Single(critical).Text);
        var used = app.Services.GetRequiredService<IConfiguration>()["JwtSettings:SecretKey"]!;
        Assert.DoesNotContain(app.Log.Entries, e => e.Text.Contains(used) || (!string.IsNullOrEmpty(key) && e.Text.Contains(key)));
    }

    [Fact]
    public async Task InProduction_AGoodKey_IsKept_AndSurvivesARestart()
    {
        var database = await server.CreateDatabaseAsync();
        var key = NewKey();
        var user = NewUser(Owner, "Admin", "operator1");
        await using (var db = PostgresServer.Context(database))
        {
            db.AppUsers.Add(user);
            await db.SaveChangesAsync();
        }

        string token;
        await using (var app = new App(database, key))
        {
            token = app.Token(user);
            Assert.Equal(HttpStatusCode.OK, await app.SendAsync(token, HttpMethod.Get, "/api/auth/me"));
            Assert.DoesNotContain(app.Log.Entries, e => e.Text.Contains("JWT_SECRET"));
        }
        await using var restarted = new App(database, key);
        Assert.Equal(HttpStatusCode.OK, await restarted.SendAsync(token, HttpMethod.Get, "/api/auth/me"));
        Assert.Equal(HttpStatusCode.OK, await restarted.SendAsync(Resign(token, key), HttpMethod.Get, "/api/auth/me"));
    }

    private static string Resign(string token, string key)
    {
        var content = token[..token.LastIndexOf('.')];
        var signature = HMACSHA256.HashData(Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes(content));
        return content + "." + Convert.ToBase64String(signature).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    [Fact]
    public async Task InProduction_TheSeededAdmin_NeedsTheBootstrapPassword_WhichWorksOnce()
    {
        var database = await server.CreateDatabaseAsync();

        async Task<HttpStatusCode> Login(App app, string password) =>
            (await app.CreateClient().PostAsJsonAsync("/api/auth/login", new { username = "admin", password })).StatusCode;

        await using (var app = new App(database, NewKey()))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, await Login(app, "first-private-password"));
            Assert.Contains(app.Log.Entries, e => e.Level == LogLevel.Critical && e.Text.Contains(SeededOwnerAdmin.BootstrapPasswordKey));
        }

        // Compose sends an empty value when the optional variable is not set.
        await using (var app = new App(database, NewKey(), (SeededOwnerAdmin.BootstrapPasswordKey, "")))
            Assert.Equal(HttpStatusCode.Unauthorized, await Login(app, "first-private-password"));

        await using (var app = new App(database, NewKey(), (SeededOwnerAdmin.BootstrapPasswordKey, "first-private-password")))
        {
            Assert.Equal(HttpStatusCode.OK, await Login(app, "first-private-password"));
            Assert.DoesNotContain(app.Log.Entries, e => e.Text.Contains("first-private-password"));
        }

        await using (var app = new App(database, NewKey(), (SeededOwnerAdmin.BootstrapPasswordKey, "second-private-password")))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, await Login(app, "second-private-password"));
            Assert.Equal(HttpStatusCode.OK, await Login(app, "first-private-password"));
        }
    }

    [Fact]
    public async Task ABill_IsConfirmedWithoutABody_AndAReviewIsResolvedWithOne()
    {
        var database = await server.CreateDatabaseAsync();
        Guid tenantId = Guid.NewGuid(), planId = Guid.NewGuid();
        TenantSubscription Bill(string reference) => new()
        {
            Id = Guid.NewGuid(), TenantId = tenantId, PlanId = planId, Status = "Pending", PaymentMethod = "promptpay", OmiseChargeId = reference
        };
        TenantSubscription transfer = Bill("BANK-1"), online = Bill("chrg_online");
        GatewayChargeRecord Review(string chargeId, string reason, Guid? billId) => new()
        {
            ChargeId = chargeId, TenantId = tenantId, TenantSubscriptionId = billId, AmountSatang = 99_000, Currency = "THB", Source = "test",
            Purpose = billId is null ? GatewayChargeRecord.PurposeDocument : GatewayChargeRecord.PurposeSubscription,
            Outcome = GatewayChargeRecord.OutcomeNeedsReview, ReviewReason = reason
        };
        await using (var db = PostgresServer.Context(database))
        {
            db.SubscriptionPlans.Add(new SubscriptionPlan { Id = planId, Name = "Pro", IsActive = true });
            db.Tenants.Add(new Tenant { Id = tenantId, CompanyName = "Shop", IsActive = true, SubscriptionStatus = "Active" });
            db.TenantSubscriptions.AddRange(transfer, online);
            db.GatewayChargeRecords.AddRange(
                Review("chrg_online", "amount_unknown", online.Id), Review("chrg_document", "document_missing", null));
            await db.SaveChangesAsync();
        }
        await using var app = new App(database, NewKey());
        var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", app.Token(NewUser(Owner, "Admin")));

        var listed = await client.GetFromJsonAsync<JsonElement>("/api/superadmin/billing/payments-to-review?page=1&pageSize=1");
        Assert.Equal((2, 1), (listed.GetProperty("total").GetInt32(), listed.GetProperty("data").GetArrayLength()));
        Assert.Equal("chrg_online", listed.GetProperty("data")[0].GetProperty("chargeId").GetString());
        var bills = await client.GetFromJsonAsync<JsonElement>("/api/superadmin/billing/invoices?status=Pending&search=sHoP");
        Assert.Equal((2, 2), (bills.GetProperty("total").GetInt32(), bills.GetProperty("data").GetArrayLength()));

        // The console sends no body at all for a bank transfer, as before.
        var markPaid = $"/api/superadmin/billing/invoices/{transfer.Id}/mark-paid";
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsync(markPaid, null)).StatusCode);

        markPaid = $"/api/superadmin/billing/invoices/{online.Id}/mark-paid";
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(markPaid, new { reviewedChargeId = "chrg_online" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK,
            (await client.PostAsJsonAsync(markPaid, new { reviewedChargeId = "chrg_online", amountConfirmed = true })).StatusCode);

        const string resolve = "/api/superadmin/billing/payments-to-review/chrg_document/resolve";
        Assert.Equal(HttpStatusCode.OK,
            (await client.PostAsJsonAsync(resolve, new { decision = "refunded", reference = "RF-1" })).StatusCode);

        await using var check = PostgresServer.Context(database);
        Assert.Equal(2, await check.TenantSubscriptions.CountAsync(s => s.TenantId == tenantId && s.Status == "Paid"));
        Assert.Equal(2, await check.GatewayChargeRecords.CountAsync(r => r.Outcome == "Resolved"));
        Assert.Equal(1, await check.AuditLogs.CountAsync(a => a.Action == "ResolveOnlinePaymentReview" && a.TenantId == tenantId));
    }

    [Fact]
    public async Task TheWebhooks_AcceptUnusableBodies_WithoutALogin()
    {
        await using var app = new App(await server.CreateDatabaseAsync(), NewKey());
        foreach (var path in new[] { "/api/payments/webhook", "/api/subscriptions/webhook/omise" })
        {
            foreach (var body in new object[] { new { }, ChargeComplete(null), ChargeComplete("chrg_unknown") })
                Assert.Equal(HttpStatusCode.OK, (await app.CreateClient().PostAsJsonAsync(path, body)).StatusCode);
        }
    }
}
