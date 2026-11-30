using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SenicBilling.API.Hubs;
using SenicBilling.API.Security;
using SenicBilling.Domain.Entities;
using SenicBilling.Infrastructure.Auth;
using SenicBilling.Infrastructure.Data;
using SenicBilling.Infrastructure.Entitlements;
using SenicBilling.Tests.TestSupport;

namespace SenicBilling.Tests;

/// <summary>
/// Sessions and blocked tenants in the real application, on real PostgreSQL: the middleware order,
/// the token checks and the live connections are exactly as deployed.
/// </summary>
[Collection(PostgresCollection.Name)]
public class AccessReleaseSessionTests(PostgresServer server)
{
    private static readonly Guid Owner = PlatformTenant.OwnerTenantId;
    private const string Enforce = "PlatformIntegration:EnforceEntitlements";

    private static async Task<Guid> AddTenantAsync(string database, string? status = "Active", bool legacyActive = true, DateTime? blockAfter = null)
    {
        var tenantId = Guid.NewGuid();
        await using var db = PostgresServer.Context(database);
        db.Tenants.Add(new Tenant
        {
            Id = tenantId, CompanyName = "Shop", IsActive = legacyActive, SubscriptionStatus = legacyActive ? "Active" : "Suspended"
        });
        if (status is not null)
            db.TenantEntitlements.Add(new TenantEntitlement
            {
                TenantId = tenantId, Version = 1, Status = status, PlanCode = "pro", PlanName = "Pro", BlockAfter = blockAfter
            });
        await db.SaveChangesAsync();
        return tenantId;
    }

    private static async Task SetEntitlementAsync(string database, Guid tenantId, string status, DateTime? blockAfter = null)
    {
        await using var db = PostgresServer.Context(database);
        await db.TenantEntitlements.Where(e => e.TenantId == tenantId).ExecuteUpdateAsync(s => s
            .SetProperty(e => e.Status, status).SetProperty(e => e.BlockAfter, blockAfter).SetProperty(e => e.Version, e => e.Version + 1));
    }

    // ── a user's sessions end when the user changes ─────────────────────────

    [Theory]
    [InlineData("false")]
    [InlineData("true")]
    public async Task ChangingAUser_EndsOnlyThatUsersSessions_InBothModes(string enforce)
    {
        var database = await server.CreateDatabaseAsync();
        var tenantId = await AddTenantAsync(database);
        await using var app = new TestApp(database, TestApp.NewKey(), (Enforce, enforce));
        var admin = app.Token(TestApp.NewUser(tenantId, "Admin"));

        async Task EndsTheSessionAsync(string what, Func<AppUser, Task<HttpResponseMessage>> change, bool canSignInAgain = true, string password = "a-test-password")
        {
            AppUser user = TestApp.NewUser(tenantId, "User"), other = TestApp.NewUser(tenantId, "User");
            string token = app.Token(user), otherToken = app.Token(other);
            Assert.Equal(HttpStatusCode.OK, await app.SendAsync(token, HttpMethod.Get, "/api/customers"));

            Assert.Equal((what, HttpStatusCode.OK), (what, (await change(user)).StatusCode));

            foreach (var path in new[] { "/api/auth/me", "/api/customers", "/api/subscriptions/current" })
                Assert.Equal((what, HttpStatusCode.Unauthorized), (what, await app.SendAsync(token, HttpMethod.Get, path)));
            Assert.Equal((what, HttpStatusCode.Unauthorized),
                (what, await app.SendAsync(token, HttpMethod.Post, "/hubs/billing/negotiate?negotiateVersion=1")));
            Assert.Equal(HttpStatusCode.OK, await app.SendAsync(otherToken, HttpMethod.Get, "/api/customers"));
            Assert.Equal(HttpStatusCode.OK, await app.SendAsync(admin, HttpMethod.Get, "/api/customers"));

            var login = await app.LoginAsync(user.Username, password);
            Assert.Equal((what, canSignInAgain ? HttpStatusCode.OK : HttpStatusCode.Unauthorized), (what, login.StatusCode));
            if (!canSignInAgain) return;
            var fresh = (await TestApp.JsonAsync(login)).GetProperty("data").GetProperty("token").GetString();
            Assert.Equal((what, HttpStatusCode.OK), (what, await app.SendAsync(fresh, HttpMethod.Get, "/api/customers")));
        }

        await EndsTheSessionAsync("role, user management", u =>
            app.RequestAsync(admin, HttpMethod.Put, $"/api/admin/users/{u.Id}", new { role = "Manager" }));
        await EndsTheSessionAsync("role, team", u =>
            app.RequestAsync(admin, HttpMethod.Put, $"/api/tenant-users/{u.Id}/role", new { role = "Manager" }));
        await EndsTheSessionAsync("password set by an administrator", u =>
            app.RequestAsync(admin, HttpMethod.Put, $"/api/admin/users/{u.Id}", new { password = "another-password" }), password: "another-password");
        await EndsTheSessionAsync("deactivated, user management", u =>
            app.RequestAsync(admin, HttpMethod.Put, $"/api/admin/users/{u.Id}/status", new { isActive = false }), canSignInAgain: false);
        await EndsTheSessionAsync("deactivated, team", u =>
            app.RequestAsync(admin, HttpMethod.Delete, $"/api/tenant-users/{u.Id}"), canSignInAgain: false);
        await EndsTheSessionAsync("deactivated and activated again", async u =>
        {
            await app.RequestAsync(admin, HttpMethod.Put, $"/api/admin/users/{u.Id}/status", new { isActive = false });
            return await app.RequestAsync(admin, HttpMethod.Put, $"/api/admin/users/{u.Id}/status", new { isActive = true });
        });
        await EndsTheSessionAsync("password reset by link", async u =>
        {
            await using (var db = PostgresServer.Context(database))
                await db.AppUsers.Where(x => x.Id == u.Id).ExecuteUpdateAsync(s => s
                    .SetProperty(x => x.PasswordResetTokenHash, PasswordResetLinks.Hash("reset-token"))
                    .SetProperty(x => x.PasswordResetTokenExpiresAt, DateTime.UtcNow.AddMinutes(5)));
            return await app.RequestAsync(null, HttpMethod.Post, "/api/auth/reset-password", new { token = "reset-token", newPassword = "from-the-link" });
        }, password: "from-the-link");

        // Other changes, and saving the same values again, do not end a session.
        var same = TestApp.NewUser(tenantId, "User");
        var sameToken = app.Token(same);
        Assert.Equal(HttpStatusCode.OK, (await app.RequestAsync(admin, HttpMethod.Put, $"/api/admin/users/{same.Id}",
            new { displayName = "New name", email = "new@example.test", role = "User" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await app.RequestAsync(admin, HttpMethod.Put, $"/api/admin/users/{same.Id}/status", new { isActive = true })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await app.LoginAsync(same.Username, "a-test-password")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, await app.SendAsync(sameToken, HttpMethod.Get, "/api/customers"));
    }

    [Fact]
    public async Task ChangingYourOwnPassword_KeepsThisBrowserSignedIn_ButNeverASupportSession()
    {
        var database = await server.CreateDatabaseAsync();
        var tenantId = await AddTenantAsync(database);
        await using var app = new TestApp(database, TestApp.NewKey());
        var user = TestApp.NewUser(tenantId, "Admin");
        string here = app.Token(user), elsewhere = app.Token(user);

        var changed = await app.RequestAsync(here, HttpMethod.Put, "/api/user/change-password",
            new { currentPassword = "a-test-password", newPassword = "my-next-password" });
        var next = (await TestApp.JsonAsync(changed)).GetProperty("data").GetString();
        Assert.Equal(HttpStatusCode.OK, await app.SendAsync(next, HttpMethod.Get, "/api/customers"));
        Assert.Equal(HttpStatusCode.Unauthorized, await app.SendAsync(here, HttpMethod.Get, "/api/customers"));
        Assert.Equal(HttpStatusCode.Unauthorized, await app.SendAsync(elsewhere, HttpMethod.Get, "/api/customers"));

        await using var db = PostgresServer.Context(database);
        var support = app.Token(await db.AppUsers.AsNoTracking().SingleAsync(u => u.Id == user.Id), "operator");
        changed = await app.RequestAsync(support, HttpMethod.Put, "/api/user/change-password",
            new { currentPassword = "my-next-password", newPassword = "third-password" });
        Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
        Assert.False((await TestApp.JsonAsync(changed)).TryGetProperty("data", out _));

        // The same rules for every new password.
        next = (await TestApp.JsonAsync(await app.LoginAsync(user.Username, "third-password"))).GetProperty("data").GetProperty("token").GetString();
        foreach (var bad in new[] { "short", new string('x', 201) })
        {
            Assert.Equal(HttpStatusCode.BadRequest, (await app.RequestAsync(next, HttpMethod.Put, "/api/user/change-password",
                new { currentPassword = "third-password", newPassword = bad })).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await app.RequestAsync(next, HttpMethod.Put, $"/api/admin/users/{user.Id}", new { password = bad })).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await app.RequestAsync(next, HttpMethod.Post, "/api/admin/users",
                new { username = "new.person", password = bad, role = "User" })).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await app.RequestAsync(next, HttpMethod.Post, "/api/tenant-users",
                new { username = "new.person", password = bad, displayName = "New", role = "User" })).StatusCode);
        }
    }

    [Fact]
    public async Task ATokenFromBeforeThisRelease_Works_UntilItsUserChanges()
    {
        var database = await server.CreateDatabaseAsync();
        var tenantId = await AddTenantAsync(database);
        var key = TestApp.NewKey();
        await using var app = new TestApp(database, key);

        // The account has the old hash format too. Signing in upgrades it, and the password stays.
        var user = TestApp.NewUser(tenantId, "User");
        user.PasswordHash = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes("old-format")));
        // Before this release, a token had neither of the two new claims.
        var old = TestApp.Rewrite(app.Token(user), key, c => c is UserSessions.StampClaim or UserSessions.IssuedAtClaim ? null : c);

        Assert.Equal(HttpStatusCode.OK, await app.SendAsync(old, HttpMethod.Get, "/api/customers"));
        Assert.Equal(HttpStatusCode.OK, (await app.LoginAsync(user.Username, "old-format")).StatusCode);
        await using var db = PostgresServer.Context(database);
        var stored = await db.AppUsers.SingleAsync(u => u.Id == user.Id);
        Assert.StartsWith("PBKDF2$", stored.PasswordHash);
        Assert.Null(stored.SecurityStamp);
        Assert.Equal(HttpStatusCode.OK, await app.SendAsync(old, HttpMethod.Get, "/api/customers"));

        stored.PasswordHash = PasswordHasher.HashPassword("changed");
        await db.SaveChangesAsync();
        Assert.NotNull(stored.SecurityStamp);
        Assert.Equal(HttpStatusCode.Unauthorized, await app.SendAsync(old, HttpMethod.Get, "/api/customers"));
    }

    [Fact]
    public async Task AToken_IsRefused_WhenItsUserDoesNotExist_OrWasChangedDirectlyInTheDatabase_OrCannotBeChecked()
    {
        var database = await server.CreateDatabaseAsync();
        var tenantId = await AddTenantAsync(database);
        var key = TestApp.NewKey();
        await using var app = new TestApp(database, key);
        async Task ExecuteAsync(string sql)
        {
            await using var db = PostgresServer.Context(database);
            await db.Database.ExecuteSqlRawAsync(sql);
        }

        var token = app.Token(TestApp.NewUser(tenantId, "Admin"));
        Assert.Equal(HttpStatusCode.Unauthorized, await app.SendAsync(
            TestApp.Rewrite(token, key, c => c == "id" ? Guid.NewGuid().ToString() : c), HttpMethod.Get, "/api/customers"));
        Assert.Equal(HttpStatusCode.Unauthorized, await app.SendAsync(
            TestApp.Rewrite(token, key, c => c == "tenantId" ? Guid.NewGuid().ToString() : c), HttpMethod.Get, "/api/customers"));

        foreach (var change in new[] { "\"Role\" = 'User'", "\"IsActive\" = false" })
        {
            var user = TestApp.NewUser(tenantId, "Admin");
            var direct = app.Token(user);
            Assert.Equal(HttpStatusCode.OK, await app.SendAsync(direct, HttpMethod.Get, "/api/customers"));
            await ExecuteAsync($"UPDATE \"AppUsers\" SET {change} WHERE \"Id\" = '{user.Id}'");
            Assert.Equal(HttpStatusCode.Unauthorized, await app.SendAsync(direct, HttpMethod.Get, "/api/customers"));
            // A refused token is the same as none: pages for anonymous visitors still open.
            Assert.Equal(HttpStatusCode.OK, await app.SendAsync(direct, HttpMethod.Get, "/api/auth/config"));
        }

        // When the check itself fails, the request fails. It is never let through.
        await ExecuteAsync("ALTER TABLE \"AppUsers\" RENAME TO \"AppUsersAway\"");
        await Assert.ThrowsAnyAsync<Exception>(() => app.SendAsync(token, HttpMethod.Get, "/api/customers"));
        await ExecuteAsync("ALTER TABLE \"AppUsersAway\" RENAME TO \"AppUsers\"");
        Assert.Equal(HttpStatusCode.OK, await app.SendAsync(token, HttpMethod.Get, "/api/customers"));
    }

    // ── a tenant that may not work ──────────────────────────────────────────

    /// <summary>Every endpoint of the application, with each method it answers to.</summary>
    private static List<(RouteEndpoint Endpoint, string Method, string Route)> Endpoints(TestApp app) =>
        app.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .SelectMany(e => (e.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods is { Count: > 0 } methods ? methods : ["GET"])
                .Select(m => (e, m, e.RoutePattern.RawText!.Trim('/'))))
            .ToList();

    [Fact]
    public async Task EveryEndpoint_RefusesABlockedTenant_ExceptTheShortList()
    {
        var database = await server.CreateDatabaseAsync();
        var tenantId = await AddTenantAsync(database, "Suspended");
        await using var app = new TestApp(database, TestApp.NewKey(), (Enforce, "true"),
            ("PlatformIntegration:ManageUrl", "https://account.example.test/billing"));
        var token = app.Token(TestApp.NewUser(tenantId, "Admin"));

        var endpoints = Endpoints(app);
        var refused = 0;
        foreach (var (endpoint, method, route) in endpoints)
        {
            if (route.StartsWith("internal/") || TenantGate.IsAllowedWhenBlocked(endpoint, method)) continue;

            var path = "/" + Regex.Replace(route, @"\{[^}]+\}", Guid.NewGuid().ToString());
            var response = await app.RequestAsync(token, new HttpMethod(method), path);
            Assert.Equal((method, route, HttpStatusCode.Forbidden), (method, route, response.StatusCode));
            var body = await TestApp.JsonAsync(response);
            Assert.Equal(("subscription_inactive", "Suspended", "status", "https://account.example.test/billing"),
                (body.GetProperty("code").GetString(), body.GetProperty("status").GetString(),
                    body.GetProperty("reason").GetString(), body.GetProperty("manageUrl").GetString()));
            refused++;
        }
        Assert.True(refused > 100, $"only {refused} endpoints were checked");

        // Every action says which method it answers to. One that does not is a public helper method
        // that became an endpoint by accident.
        Assert.DoesNotContain(
            app.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>(),
            e => e.Metadata.GetMetadata<Microsoft.AspNetCore.Mvc.Controllers.ControllerActionDescriptor>() is not null &&
                 e.Metadata.GetMetadata<IHttpMethodMetadata>() is null);

        // Each entry of the list is a real endpoint that only reads, and it answers.
        foreach (var (method, route) in TenantGate.AllowedWhenBlocked)
        {
            Assert.Equal("GET", method);
            Assert.Contains(endpoints, e => e.Method == method && string.Equals(e.Route, route, StringComparison.OrdinalIgnoreCase));
            if (route.EndsWith("health")) continue; // this test has no MinIO
            var path = "/" + Regex.Replace(route, @"\{[^}]+\}", Guid.NewGuid().ToString());
            Assert.NotEqual((route, HttpStatusCode.Forbidden), (route, await app.SendAsync(token, HttpMethod.Get, path)));
        }

        // What anyone can call without signing in stays available. A new endpoint of this kind has
        // to be added here on purpose.
        Assert.Equal(
            [
                "GET api/Auth/config", "GET api/Notifications/vapid-public-key", "GET api/Payments/callback-status",
                "GET api/Tenants/logo/{tenantId:guid}/{fileName}",
                "GET api/documents/{id:guid}/pdf", "GET api/documents/{id:guid}/public", "GET api/documents/{id:guid}/view-receipt",
                "GET view-receipt",
                "POST api/Auth/demo-login", "POST api/Auth/forgot-password", "POST api/Auth/login", "POST api/Auth/reset-password",
                "POST api/Auth/signup-tenant",
                "POST api/Payments/webhook", "POST api/Payments/{documentId}/payment-link", "POST api/Payments/{documentId}/promptpay",
                "POST api/documents/{id:guid}/public/approve", "POST api/documents/{id:guid}/public/reject",
                "POST api/subscriptions/webhook/omise", "POST api/webhooks/line/{tenantId:guid}"
            ],
            endpoints
                .Where(e => !e.Route.StartsWith("internal/") && e.Endpoint.Metadata.GetMetadata<IAllowAnonymous>() is not null)
                // Each kind of document has its own address for the same page.
                .Select(e => e.Route.EndsWith("{id:guid}/view-receipt") && !e.Route.StartsWith("api/documents/")
                    ? "GET view-receipt" : $"{e.Method} {e.Route}")
                .Distinct().Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task TheSameToken_StopsAndWorksAgain_WithEachNewEntitlement()
    {
        var database = await server.CreateDatabaseAsync();
        var tenantId = await AddTenantAsync(database, legacyActive: false); // the old fields no longer count
        await using var app = new TestApp(database, TestApp.NewKey(), (Enforce, "true"));
        var user = TestApp.NewUser(tenantId, "Admin");
        var token = app.Token(user);

        async Task<(HttpStatusCode, string?, string?)> WriteAsync()
        {
            var response = await app.RequestAsync(token, HttpMethod.Post, "/api/vendors", new { name = "Vendor " + Guid.NewGuid() });
            if (response.IsSuccessStatusCode) return (HttpStatusCode.OK, null, null);
            var body = await TestApp.JsonAsync(response);
            return (response.StatusCode, body.GetProperty("code").GetString(), body.GetProperty("reason").GetString());
        }

        foreach (var working in new[] { "Trial", "Active", "PastDue" })
        {
            await SetEntitlementAsync(database, tenantId, working);
            Assert.Equal((HttpStatusCode.OK, null, null), await WriteAsync());
            await SetEntitlementAsync(database, tenantId, working, DateTime.UtcNow.AddHours(1));
            Assert.Equal((HttpStatusCode.OK, null, null), await WriteAsync());
            await SetEntitlementAsync(database, tenantId, working, DateTime.UtcNow.AddSeconds(-1));
            Assert.Equal((HttpStatusCode.Forbidden, "subscription_inactive", "ended"), await WriteAsync());
        }
        foreach (var blocked in new[] { "Suspended", "Cancelled", "Expired" })
        {
            await SetEntitlementAsync(database, tenantId, blocked);
            Assert.Equal((HttpStatusCode.Forbidden, "subscription_inactive", "status"), await WriteAsync());
            // Not 401: the web application would sign the user out, and signing in again would fail.
            Assert.Equal(HttpStatusCode.OK, await app.SendAsync(token, HttpMethod.Get, "/api/auth/me"));
            var login = await app.LoginAsync(user.Username, "a-test-password");
            Assert.Equal((HttpStatusCode.Forbidden, "subscription_inactive"), (login.StatusCode, await TestApp.CodeAsync(login)));
        }

        await using (var db = PostgresServer.Context(database))
            await db.TenantEntitlements.ExecuteDeleteAsync();
        Assert.Equal((HttpStatusCode.Forbidden, "subscription_inactive", "no_entitlement"), await WriteAsync());

        // When the entitlement cannot be read, the request fails. It is never let through.
        await using (var db = PostgresServer.Context(database))
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE \"TenantEntitlements\" RENAME TO \"EntitlementsAway\"");
        await Assert.ThrowsAnyAsync<Exception>(() => app.SendAsync(token, HttpMethod.Get, "/api/customers"));
    }

    [Fact]
    public async Task WithEnforcementOff_NoTenantIsBlockedAfterSignIn_AsBefore()
    {
        var database = await server.CreateDatabaseAsync();
        var tenantId = await AddTenantAsync(database, "Suspended", legacyActive: false);
        var key = TestApp.NewKey();
        await using var app = new TestApp(database, key);
        var user = TestApp.NewUser(tenantId, "Admin");
        var token = app.Token(user);

        Assert.Equal(HttpStatusCode.OK, await app.SendAsync(token, HttpMethod.Get, "/api/customers"));
        Assert.True((await app.RequestAsync(token, HttpMethod.Post, "/api/vendors", new { name = "Vendor" })).IsSuccessStatusCode);
        Assert.Equal(HttpStatusCode.OK, await app.SendAsync(token, HttpMethod.Post, "/hubs/billing/negotiate?negotiateVersion=1"));

        // Sign-in is refused with the same answer as before, without the new code.
        var login = await app.LoginAsync(user.Username, "a-test-password");
        Assert.Equal((HttpStatusCode.Forbidden, null), (login.StatusCode, await TestApp.CodeAsync(login)));

        // A support session stays as long as it was.
        var support = TestApp.Rewrite(app.Token(user, "operator"), key, c => c == UserSessions.IssuedAtClaim ? null : c);
        Assert.True((await app.RequestAsync(support, HttpMethod.Post, "/api/vendors", new { name = "Vendor 2" })).IsSuccessStatusCode);
    }

    [Fact]
    public async Task ASupportSession_OnlyReadsABlockedTenant_AndIsShort()
    {
        var database = await server.CreateDatabaseAsync();
        var blocked = await AddTenantAsync(database, "Expired");
        var working = await AddTenantAsync(database);
        var key = TestApp.NewKey();
        await using var app = new TestApp(database, key, (Enforce, "true"), ("PlatformIntegration:ImpersonationMinutes", "30"));
        var support = app.Token(TestApp.NewUser(blocked, "Admin"), "operator");

        Assert.Equal(HttpStatusCode.OK, await app.SendAsync(support, HttpMethod.Get, "/api/customers"));
        foreach (var (method, path) in new[]
                 {
                     (HttpMethod.Post, "/api/vendors"), (HttpMethod.Put, "/api/tenants/profile"),
                     (HttpMethod.Delete, $"/api/customers/{Guid.NewGuid()}"), (HttpMethod.Patch, $"/api/tax-invoices/{Guid.NewGuid()}/mark-paid"),
                     (HttpMethod.Post, "/hubs/billing/negotiate?negotiateVersion=1")
                 })
        {
            var response = await app.RequestAsync(support, method, path);
            Assert.Equal((path, HttpStatusCode.Forbidden, "support_read_only"), (path, response.StatusCode, await TestApp.CodeAsync(response)));
        }

        // In a tenant that may work, support can still help.
        var helping = app.Token(TestApp.NewUser(working, "Admin"), "operator");
        Assert.True((await app.RequestAsync(helping, HttpMethod.Post, "/api/vendors", new { name = "Vendor" })).IsSuccessStatusCode);

        // A session from the old console, or one issued with a longer lifetime, is short as well.
        var console = app.Token(TestApp.NewUser(Owner, "Admin"));
        var issued = await TestApp.JsonAsync(await app.RequestAsync(console, HttpMethod.Post, $"/api/superadmin/tenants/{working}/impersonate"));
        Assert.InRange(issued.GetProperty("data").GetProperty("expiresAt").GetDateTime(),
            DateTime.UtcNow.AddMinutes(28), DateTime.UtcNow.AddMinutes(31));
        string Issued(long minutesAgo) => TestApp.Rewrite(helping, key, c => c == UserSessions.IssuedAtClaim
            ? DateTimeOffset.UtcNow.AddMinutes(-minutesAgo).ToUnixTimeSeconds().ToString() : c);
        Assert.Equal(HttpStatusCode.OK, await app.SendAsync(Issued(29), HttpMethod.Get, "/api/customers"));
        Assert.Equal(HttpStatusCode.Unauthorized, await app.SendAsync(Issued(31), HttpMethod.Get, "/api/customers"));
        Assert.Equal(HttpStatusCode.Unauthorized, await app.SendAsync(
            TestApp.Rewrite(helping, key, c => c == UserSessions.IssuedAtClaim ? null : c), HttpMethod.Get, "/api/customers"));
    }

    [Fact]
    public async Task TheOwnerTenant_KeepsItsOwnRule_AndItsAdministratorsAreNeverLockedOut()
    {
        var database = await server.CreateDatabaseAsync();
        await using var app = new TestApp(database, TestApp.NewKey(), (Enforce, "true")); // it has no entitlement
        string admin = app.Token(TestApp.NewUser(Owner, "Admin")), staff = app.Token(TestApp.NewUser(Owner, "User"));
        Assert.Equal(HttpStatusCode.OK, await app.SendAsync(admin, HttpMethod.Get, "/api/superadmin/tenants"));
        Assert.Equal(HttpStatusCode.OK, await app.SendAsync(staff, HttpMethod.Get, "/api/customers"));
        Assert.Equal(HttpStatusCode.Forbidden, await app.SendAsync(staff, HttpMethod.Get, "/api/superadmin/tenants"));

        await using (var db = PostgresServer.Context(database))
            await db.Tenants.Where(t => t.Id == Owner).ExecuteUpdateAsync(s => s.SetProperty(t => t.IsActive, false));
        Assert.Equal(HttpStatusCode.OK, await app.SendAsync(admin, HttpMethod.Get, "/api/superadmin/tenants"));
        var refused = await app.RequestAsync(staff, HttpMethod.Get, "/api/customers");
        Assert.Equal((HttpStatusCode.Forbidden, "subscription_inactive"), (refused.StatusCode, await TestApp.CodeAsync(refused)));
    }

    // ── live connections ────────────────────────────────────────────────────

    private static async Task<(HubConnection Connection, Task Closed)> ConnectAsync(TestApp app, string token)
    {
        var connection = new HubConnectionBuilder()
            .WithUrl("http://localhost/hubs/billing", o =>
            {
                o.HttpMessageHandlerFactory = _ => app.Server.CreateHandler();
                o.Transports = HttpTransportType.LongPolling;
                o.AccessTokenProvider = () => Task.FromResult<string?>(token);
            })
            .Build();
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.Closed += _ =>
        {
            closed.TrySetResult();
            return Task.CompletedTask;
        };
        await connection.StartAsync();
        return (connection, closed.Task);
    }

    [Theory]
    [InlineData("false")]
    [InlineData("true")]
    public async Task AnOpenConnection_Closes_WhenItsUserOrTenantMayNoLongerUseIt(string enforce)
    {
        var database = await server.CreateDatabaseAsync();
        Guid first = await AddTenantAsync(database), second = await AddTenantAsync(database);
        await using var app = new TestApp(database, TestApp.NewKey(), (Enforce, enforce));
        AppUser leaving = TestApp.NewUser(first, "User"), staying = TestApp.NewUser(first, "User"), elsewhere = TestApp.NewUser(second, "User");
        var (leavingConnection, leavingClosed) = await ConnectAsync(app, app.Token(leaving));
        var (stayingConnection, stayingClosed) = await ConnectAsync(app, app.Token(staying));
        var (elsewhereConnection, elsewhereClosed) = await ConnectAsync(app, app.Token(elsewhere));
        await using var _1 = leavingConnection;
        await using var _2 = stayingConnection;
        await using var _3 = elsewhereConnection;
        var sessions = app.Services.GetRequiredService<HubSessions>();
        await WaitUntilAsync(() => sessions.Count == 3); // the client is ready a moment before the server

        await using (var db = PostgresServer.Context(database))
        {
            (await db.AppUsers.SingleAsync(u => u.Id == leaving.Id)).IsActive = false;
            await db.SaveChangesAsync();
        }
        await leavingClosed.WaitAsync(TimeSpan.FromSeconds(30));

        await SetEntitlementAsync(database, second, "Suspended");
        if (enforce == "true")
            await elsewhereClosed.WaitAsync(TimeSpan.FromSeconds(30));
        else
            await Task.Delay(HubSessionMonitor.Interval + TimeSpan.FromSeconds(2));

        // Nobody else's connection is closed, and with enforcement off only the user's change counts.
        Assert.False(stayingClosed.IsCompleted);
        Assert.Equal(enforce == "true", elsewhereClosed.IsCompleted);
        await WaitUntilAsync(() => sessions.Count == (enforce == "true" ? 1 : 2));
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (var i = 0; i < 300 && !condition(); i++) await Task.Delay(50);
        Assert.True(condition());
    }

    private sealed class FakeCaller(ClaimsPrincipal user) : HubCallerContext
    {
        public bool Aborted { get; private set; }
        public override string ConnectionId { get; } = Guid.NewGuid().ToString();
        public override string? UserIdentifier => null;
        public override ClaimsPrincipal? User => user;
        public override IDictionary<object, object?> Items { get; } = new Dictionary<object, object?>();
        public override IFeatureCollection Features { get; } = new FeatureCollection();
        public override CancellationToken ConnectionAborted => CancellationToken.None;
        public override void Abort() => Aborted = true;
    }

    [Fact]
    public async Task ACallOnAnOpenConnection_IsCheckedFirst_AndNothingIsLeftBehind()
    {
        var database = await server.CreateDatabaseAsync();
        var tenantId = await AddTenantAsync(database);
        await using var app = new TestApp(database, TestApp.NewKey(), (Enforce, "true"));
        var user = TestApp.NewUser(tenantId, "User");
        app.Token(user); // saves the user
        ClaimsPrincipal Principal(string role) => new(new ClaimsIdentity(
            [new Claim("id", user.Id.ToString()), new Claim("tenantId", tenantId.ToString()), new Claim(ClaimTypes.Role, role)], "Test"));

        var filter = app.Services.GetRequiredService<HubSessionFilter>();
        var sessions = app.Services.GetRequiredService<HubSessions>();
        var hub = new SenicBillingHub(Microsoft.Extensions.Logging.Abstractions.NullLogger<SenicBillingHub>.Instance);
        HubLifetimeContext Lifetime(HubCallerContext caller) => new(caller, app.Services, hub);
        ValueTask<object?> CallAsync(HubCallerContext caller) => filter.InvokeMethodAsync(
            new HubInvocationContext(caller, app.Services, hub, typeof(object).GetMethod(nameof(ToString))!, []),
            _ => ValueTask.FromResult<object?>("done"));

        // A token whose role is out of date never reaches the hub.
        var wrong = new FakeCaller(Principal("Admin"));
        await filter.OnConnectedAsync(Lifetime(wrong), _ => throw new InvalidOperationException("must not be called"));
        Assert.True(wrong.Aborted);
        await filter.OnDisconnectedAsync(Lifetime(wrong), null, (_, _) => throw new InvalidOperationException("must not be called"));

        var caller = new FakeCaller(Principal("User"));
        await filter.OnConnectedAsync(Lifetime(caller), _ => Task.CompletedTask);
        Assert.Equal("done", await CallAsync(caller));
        Assert.False(caller.Aborted);

        await SetEntitlementAsync(database, tenantId, "Cancelled");
        await Assert.ThrowsAsync<HubException>(async () => await CallAsync(caller));
        Assert.True(caller.Aborted);

        var left = false;
        await filter.OnDisconnectedAsync(Lifetime(caller), null, (_, _) =>
        {
            left = true;
            return Task.CompletedTask;
        });
        Assert.True(left);

        // An error while connecting leaves nothing behind either.
        await SetEntitlementAsync(database, tenantId, "Active");
        await Assert.ThrowsAsync<IOException>(() =>
            filter.OnConnectedAsync(Lifetime(new FakeCaller(Principal("User"))), _ => throw new IOException()));
        Assert.Equal(0, sessions.Count);
    }
}
