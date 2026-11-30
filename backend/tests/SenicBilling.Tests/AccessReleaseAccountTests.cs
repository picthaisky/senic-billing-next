using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SenicBilling.API.Controllers;
using SenicBilling.API.Controllers.SuperAdmin;
using SenicBilling.API.PlatformIntegration;
using SenicBilling.API.Security;
using SenicBilling.API.Services;
using SenicBilling.Application.DTOs;
using SenicBilling.Domain.Entities;
using SenicBilling.Infrastructure.Auth;
using SenicBilling.Infrastructure.Data;
using SenicBilling.Infrastructure.Data.Interceptors;
using SenicBilling.Infrastructure.Entitlements;
using SenicBilling.Tests.TestSupport;
using static SenicBilling.Tests.TestSupport.SecurityTestHelpers;

namespace SenicBilling.Tests;

/// <summary>
/// Sign-up, user names, sign-in limits, password reset and the audit log. Races, locks and the whole
/// application run on real PostgreSQL.
/// </summary>
[Collection(PostgresCollection.Name)]
public class AccessReleaseAccountTests(PostgresServer server)
{
    private static readonly Guid Owner = PlatformTenant.OwnerTenantId;
    private const string Enforce = "PlatformIntegration:EnforceEntitlements";
    private const string Password = "a-test-password";

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset _now = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
        public void Pass(TimeSpan time) => _now += time;
    }

    private static async Task<Guid> AddTenantAsync(string database, string name = "Shop")
    {
        var tenantId = Guid.NewGuid();
        await using var db = PostgresServer.Context(database);
        db.Tenants.Add(new Tenant { Id = tenantId, CompanyName = name, IsActive = true, SubscriptionStatus = "Active", Email = $"{tenantId:N}@example.test" });
        db.TenantEntitlements.Add(new TenantEntitlement { TenantId = tenantId, Version = 1, Status = "Active", PlanCode = "pro", PlanName = "Pro" });
        await db.SaveChangesAsync();
        return tenantId;
    }

    /// <summary>Users from before names had to be unique: saved directly, as the old rules allowed.</summary>
    private static async Task<AppUser> AddUserAsync(
        string database, string username, string password = Password, Guid? tenantId = null, bool active = true, string? email = null)
    {
        var user = TestApp.NewUser(tenantId ?? await AddTenantAsync(database), "User", username, password);
        user.IsActive = active;
        user.Email = email;
        await using var db = PostgresServer.Context(database);
        db.AppUsers.Add(user);
        await db.SaveChangesAsync();
        return user;
    }

    private static object Signup(string username, Guid? planId = null) =>
        new { companyName = "New shop", username, password = Password, planId };

    private static PlatformIntegrationController Integration(SenicBillingDbContext db, bool enforce)
    {
        var options = Options.Create(new PlatformIntegrationOptions { EnforceEntitlements = enforce });
        var configuration = new ConfigurationBuilder().Build();
        return new PlatformIntegrationController(db, new JwtTokenService(configuration), new EntitlementService(db, options), options, configuration)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
    }

    private static TenantUpsertDto PlatformTenantBody(string username) => new()
    {
        Name = "Platform shop",
        Owner = new TenantOwnerDto { Username = username, DisplayName = "Owner", Password = "initial-password" }
    };

    // ── sign-up ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task Signup_NeverTakesThePlanFromTheVisitor()
    {
        var database = await server.CreateDatabaseAsync();
        await using var app = new TestApp(database, TestApp.NewKey());
        var config = (await TestApp.JsonAsync(await app.RequestAsync(null, HttpMethod.Get, "/api/auth/config"))).GetProperty("data");
        Assert.True(config.GetProperty("signupEnabled").GetBoolean());
        Assert.False(config.TryGetProperty("signupUrl", out _));

        // The plans every new installation gets: one is free and three are paid.
        await using var db = PostgresServer.Context(database);
        var free = await db.SubscriptionPlans.SingleAsync(p => p.MonthlyPrice == 0m);
        var paid = await db.SubscriptionPlans.OrderByDescending(p => p.MonthlyPrice).FirstAsync();
        var retired = new SubscriptionPlan { Id = Guid.NewGuid(), Name = "Retired", MonthlyPrice = 0m, MaxUsers = 1, IsActive = false };
        db.SubscriptionPlans.Add(retired);
        await db.SaveChangesAsync();

        foreach (var (planId, i) in new Guid?[] { paid.Id, retired.Id, Guid.NewGuid(), Guid.Empty, null }.Select((p, i) => (p, i)))
        {
            var response = await app.RequestAsync(null, HttpMethod.Post, "/api/auth/signup-tenant", Signup($"founder{i}", planId));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var data = (await TestApp.JsonAsync(response)).GetProperty("data");
            var tenantId = data.GetProperty("user").GetProperty("tenantId").GetGuid();
            Assert.Equal(free.Id, (await db.Tenants.AsNoTracking().SingleAsync(t => t.Id == tenantId)).CurrentPlanId);
            Assert.Equal(HttpStatusCode.OK, await app.SendAsync(data.GetProperty("token").GetString(), HttpMethod.Get, "/api/customers"));
        }

        // Without a free plan, sign-up is refused. It never falls back to the cheapest paid plan.
        await db.SubscriptionPlans.Where(p => p.Id == free.Id).ExecuteUpdateAsync(s => s.SetProperty(p => p.MonthlyPrice, 1m));
        var tenants = await db.Tenants.CountAsync();
        var refused = await app.RequestAsync(null, HttpMethod.Post, "/api/auth/signup-tenant", Signup("late.founder"));
        Assert.Equal((HttpStatusCode.ServiceUnavailable, "signup_unavailable"), (refused.StatusCode, await TestApp.CodeAsync(refused)));
        Assert.Equal(tenants, await db.Tenants.CountAsync());

        // The login page is told, so it does not offer a form that cannot work.
        config = (await TestApp.JsonAsync(await app.RequestAsync(null, HttpMethod.Get, "/api/auth/config"))).GetProperty("data");
        Assert.False(config.GetProperty("signupEnabled").GetBoolean());
    }

    [Fact]
    public async Task TheSignupPlan_IsTheConfiguredOne_OrTheFreePlanThatAllowsTheLeast()
    {
        await using var db = InMemory();
        SubscriptionPlan Plan(string name, int users, decimal price = 0m, decimal yearly = 0m, bool active = true) =>
            new() { Id = Guid.NewGuid(), Name = name, MonthlyPrice = price, YearlyPrice = yearly, MaxUsers = users, MaxDocumentsPerMonth = 10, IsActive = active };
        SubscriptionPlan unlimited = Plan("Custom", 0), large = Plan("Large", 50), small = Plan("Small", 2),
            paid = Plan("Paid", 1, 10m), yearly = Plan("Paid by the year", 1, 0m, 100m), off = Plan("Off", 1, active: false);
        db.SubscriptionPlans.AddRange(unlimited, large, small, paid, yearly, off);
        await db.SaveChangesAsync();

        async Task<string?> Chosen(string? planId) => (await SelfSignup.FindPlanAsync(
            db, new ConfigurationBuilder().AddInMemoryCollection([new(SelfSignup.PlanKey, planId)]).Build(), default))?.Name;

        Assert.Equal("Small", await Chosen(null));
        Assert.Equal("Small", await Chosen(" "));
        Assert.Equal("Custom", await Chosen(unlimited.Id.ToString()));
        foreach (var unusable in new[] { paid.Id.ToString(), yearly.Id.ToString(), off.Id.ToString(), Guid.NewGuid().ToString(), "Small" })
            Assert.Null(await Chosen(unusable));
    }

    [Theory]
    [InlineData("false", "false", "signup_closed")]
    [InlineData("no", "false", "signup_closed")]    // not a valid value: closed, to be safe
    [InlineData("true", "true", "tenant_managed_by_platform")]
    [InlineData("", "true", "tenant_managed_by_platform")]
    public async Task WhenSignupIsClosed_NothingIsSaved_AndThePagesKnow(string enabled, string enforce, string code)
    {
        var database = await server.CreateDatabaseAsync();
        await using var app = new TestApp(database, TestApp.NewKey(),
            (SelfSignup.EnabledKey, enabled), (Enforce, enforce), (SelfSignup.UrlKey, "https://signup.example.test/start"));
        await using var db = PostgresServer.Context(database);
        var console = app.Token(TestApp.NewUser(Owner, "Admin"));
        var before = (await db.Tenants.CountAsync(), await db.AppUsers.CountAsync(), await db.AuditLogs.CountAsync());

        var refused = await app.RequestAsync(null, HttpMethod.Post, "/api/auth/signup-tenant", Signup("founder"));
        var body = await TestApp.JsonAsync(refused);
        Assert.Equal((HttpStatusCode.Forbidden, code, "https://signup.example.test/start"),
            (refused.StatusCode, body.GetProperty("code").GetString(), body.GetProperty("signupUrl").GetString()));
        Assert.False(body.TryGetProperty("data", out _)); // no token

        var config = (await TestApp.JsonAsync(await app.RequestAsync(null, HttpMethod.Get, "/api/auth/config"))).GetProperty("data");
        Assert.False(config.GetProperty("signupEnabled").GetBoolean());
        Assert.Equal("https://signup.example.test/start", config.GetProperty("signupUrl").GetString());

        // The old console is closed only by enforcement.
        var create = await app.RequestAsync(console, HttpMethod.Post, "/api/superadmin/tenants",
            new { companyName = "Console shop", adminUsername = "console.admin", adminPassword = Password });
        var listed = await TestApp.JsonAsync(await app.RequestAsync(console, HttpMethod.Get, "/api/superadmin/tenants"));
        Assert.Equal(enforce == "true", listed.GetProperty("managedByPlatform").GetBoolean());
        if (enforce != "true")
        {
            Assert.Equal(HttpStatusCode.OK, create.StatusCode);
            return;
        }
        Assert.Equal((HttpStatusCode.Conflict, "tenant_managed_by_platform"), (create.StatusCode, await TestApp.CodeAsync(create)));
        Assert.Equal(before, (await db.Tenants.CountAsync(), await db.AppUsers.CountAsync(), await db.AuditLogs.CountAsync()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ThePlatform_CanAlwaysCreateATenant_WhichHasNoOldPlan(bool enforce)
    {
        var database = await server.CreateDatabaseAsync();
        await using var db = PostgresServer.Context(database);
        db.SubscriptionPlans.Add(new SubscriptionPlan { Id = Guid.NewGuid(), Name = "Cheapest", MaxUsers = 1, MaxDocumentsPerMonth = 1, IsActive = true });
        await db.SaveChangesAsync();
        var controller = Integration(db, enforce);
        var tenantId = Guid.NewGuid();

        var created = Assert.IsType<ObjectResult>(await controller.UpsertTenant(tenantId, PlatformTenantBody("platform.owner"), default));
        Assert.Equal(201, created.StatusCode);
        var tenant = await db.Tenants.AsNoTracking().SingleAsync(t => t.Id == tenantId);
        Assert.Equal((null, null, "Active", true),
            ((Guid?)tenant.CurrentPlanId, (DateTime?)tenant.SubscriptionValidUntil, tenant.SubscriptionStatus, tenant.IsActive));
        Assert.True(await db.ChartOfAccounts.AnyAsync(a => a.TenantId == tenantId));

        var first = JsonSerializer.Serialize(created.Value);
        Assert.Contains("\"PlanCode\":\"no-plan\",\"Status\":\"Active\",\"ValidUntil\":null,\"BillingCycle\":null,\"Price\":null", first);
        // A repeat, a read and the list all give the same answer.
        Assert.Equal(first, JsonSerializer.Serialize(((ObjectResult)await controller.UpsertTenant(tenantId, PlatformTenantBody("platform.owner"), default)).Value));
        Assert.Equal(first, JsonSerializer.Serialize(((ObjectResult)await controller.GetTenant(tenantId, default)).Value));
        Assert.Contains(first, JsonSerializer.Serialize(((ObjectResult)await controller.ListTenants(1, 50, default)).Value));

        // With enforcement off the tenant works without limits. With it on, it needs an entitlement.
        var access = await new EntitlementService(db, Options.Create(new PlatformIntegrationOptions { EnforceEntitlements = enforce })).GetAccessAsync(tenantId);
        Assert.Equal((!enforce, null, null), (access.MayWork, access.MaxUsers, access.MaxDocumentsPerMonth));
    }

    [Fact]
    public async Task TheConsole_RefusesAPlanThatDoesNotExistOrIsNotActive_AndTooLongValues()
    {
        await using var db = InMemory();
        var off = new SubscriptionPlan { Id = Guid.NewGuid(), Name = "Off", IsActive = false };
        var cheapest = new SubscriptionPlan { Id = Guid.NewGuid(), Name = "Cheapest", MonthlyPrice = 10m, IsActive = true };
        db.SubscriptionPlans.AddRange(off, cheapest, new SubscriptionPlan { Id = Guid.NewGuid(), Name = "Other", MonthlyPrice = 20m, IsActive = true });
        await db.SaveChangesAsync();
        var console = new SaTenantsController(db, new JwtTokenService(new ConfigurationBuilder().Build())).As(Owner);
        CreateTenantRequest Request(Guid? plan, string company = "Shop", string user = "shop.admin") => new(company, user, Password, PlanId: plan);

        Assert.Equal(400, StatusOf(await console.CreateTenant(Request(off.Id), default)));
        Assert.Equal(400, StatusOf(await console.CreateTenant(Request(Guid.NewGuid()), default)));
        Assert.Equal(400, StatusOf(await console.CreateTenant(Request(null, company: new string('x', 201)), default)));
        Assert.Equal(400, StatusOf(await console.CreateTenant(Request(null, user: new string('x', 101)), default)));
        Assert.Empty(db.Tenants);

        // Without a plan it uses the cheapest active one, as before.
        Assert.Equal(200, StatusOf(await console.CreateTenant(Request(null), default)));
        var tenant = Assert.Single(db.Tenants);
        Assert.Equal(cheapest.Id, tenant.CurrentPlanId);
        Assert.NotNull(tenant.SubscriptionValidUntil);
    }

    // ── one user name in the whole product ──────────────────────────────────

    private sealed record Route(string Name, Func<SenicBillingDbContext, string, Task<int>> Create);

    private static int Status(IConvertToActionResult result) => StatusOf(result.Convert());

    private static List<Route> Routes(Guid first, Guid second)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection([new("JwtSettings:SecretKey", TestApp.NewKey())]).Build();
        return
        [
            new("user management", async (db, name) => Status(await new AdminUsersController(db).As(first)
                .CreateUser(new CreateUserRequest(name, null, null, Password, "User"), default))),
            new("team", async (db, name) => StatusOf(await new TenantUsersController(db).As(second)
                .InviteUser(new RegisterRequest(name, Password, "Member", null), default))),
            new("sign-up", async (db, name) => Status(await new AuthController(db, new JwtTokenService(configuration)).As(Guid.Empty)
                .SignupTenant(new SignupTenantRequest("Sign-up shop", name, Password), default))),
            new("old console", async (db, name) => StatusOf(await new SaTenantsController(db, new JwtTokenService(configuration)).As(Owner)
                .CreateTenant(new CreateTenantRequest("Console shop", name, Password), default))),
            new("platform", async (db, name) => StatusOf(await Integration(db, enforce: false)
                .UpsertTenant(Guid.NewGuid(), PlatformTenantBody(name), default)))
        ];
    }

    private static async Task AddFreePlanAsync(string database)
    {
        await using var db = PostgresServer.Context(database);
        db.SubscriptionPlans.Add(new SubscriptionPlan { Id = Guid.NewGuid(), Name = "Free", IsActive = true });
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task EveryRoute_RefusesANameThatAnyoneHas_WithoutSayingWho()
    {
        var database = await server.CreateDatabaseAsync();
        await AddFreePlanAsync(database);
        Guid first = await AddTenantAsync(database, "First"), second = await AddTenantAsync(database, "Second");
        await AddUserAsync(database, " Somchai ", active: false); // inactive, with spaces and capitals

        foreach (var route in Routes(first, second))
        {
            foreach (var name in new[] { "somchai", "SOMCHAI", "  Somchai" })
            {
                await using var db = PostgresServer.Context(database);
                Assert.True(await route.Create(db, name) is 400 or 409, route.Name);
            }

            await using (var db = PostgresServer.Context(database))
                Assert.True(await route.Create(db, $"  New.{route.Name.Replace(' ', '.')} ") is 200 or 201, route.Name);
            await using var check = PostgresServer.Context(database);
            Assert.True(await check.AppUsers.AnyAsync(u => u.Username == $"New.{route.Name.Replace(' ', '.')}"), route.Name); // trimmed, with its capitals
        }

        Assert.DoesNotContain("First", Usernames.TakenMessage);
        await using var after = PostgresServer.Context(database);
        Assert.Equal(1, await after.AppUsers.CountAsync(u => u.Username.Trim().ToLower() == "somchai"));
    }

    [Fact]
    public async Task OneNameThroughEveryRoute_AtTheSameTime_IsCreatedOnce()
    {
        for (var round = 0; round < 6; round++)
        {
            var database = await server.CreateDatabaseAsync();
            await AddFreePlanAsync(database);
            var routes = Routes(await AddTenantAsync(database), await AddTenantAsync(database));
            string[] spellings = ["race.name", "RACE.NAME", " Race.Name "];

            var attempts = Enumerable.Range(0, 15).Select(i => (Route: routes[i % routes.Count], Name: spellings[i % spellings.Length])).ToList();
            using var start = new Barrier(attempts.Count);
            var statuses = await Task.WhenAll(attempts.Select(a => Task.Factory.StartNew(async () =>
            {
                await using var db = PostgresServer.Context(database);
                await db.Database.OpenConnectionAsync();
                start.SignalAndWait(TimeSpan.FromSeconds(30));
                return await a.Route.Create(db, a.Name);
            }, TaskCreationOptions.LongRunning).Unwrap()));

            Assert.Equal(1, statuses.Count(s => s is 200 or 201));
            Assert.All(statuses, s => Assert.True(s is 200 or 201 or 400 or 409));
            await using var check = PostgresServer.Context(database);
            Assert.Equal(1, await check.AppUsers.CountAsync(u => u.Username.Trim().ToLower() == "race.name"));
            // A refused tenant leaves nothing behind.
            Assert.Equal(await check.Tenants.CountAsync(t => t.Id != Owner && t.CompanyName != "Shop"),
                await check.AppUsers.Where(u => u.Tenant.CompanyName != "Shop" && u.TenantId != Owner).Select(u => u.TenantId).Distinct().CountAsync());
        }
    }

    [Fact]
    public async Task TheSamePlatformCall_AtTheSameTime_StillAnswersAsARepeat()
    {
        for (var round = 0; round < 5; round++)
        {
            var database = await server.CreateDatabaseAsync();
            var tenantId = Guid.NewGuid();
            using var start = new Barrier(6);
            var statuses = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Task.Factory.StartNew(async () =>
            {
                await using var db = PostgresServer.Context(database);
                await db.Database.OpenConnectionAsync();
                start.SignalAndWait(TimeSpan.FromSeconds(30));
                return StatusOf(await Integration(db, enforce: true).UpsertTenant(tenantId, PlatformTenantBody("platform.owner"), default));
            }, TaskCreationOptions.LongRunning).Unwrap()));

            Assert.Equal([200, 200, 200, 200, 200, 201], statuses.Order());
        }
    }

    [Fact]
    public async Task ANameCannotBeReserved_OutsideATransaction()
    {
        await using var db = PostgresServer.Context(await server.CreateDatabaseAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() => Usernames.TryReserveAsync(db, "someone", default));
    }

    // ── names that are already shared ───────────────────────────────────────

    [Fact]
    public async Task SignIn_WithASharedName_FindsTheRightAccount_OrNone()
    {
        var database = await server.CreateDatabaseAsync();
        AppUser first = await AddUserAsync(database, "cashier", "first-password"), second = await AddUserAsync(database, "cashier", "second-password");
        await AddUserAsync(database, "cashier", "inactive-password", active: false);
        await AddUserAsync(database, "Cashier", "other-case-password");
        await AddUserAsync(database, "twin", "same-password");
        await AddUserAsync(database, "twin", "same-password");
        for (var i = 0; i < 6; i++) await AddUserAsync(database, "crowd", $"crowd-password-{i}");
        await AddUserAsync(database, "alone", "alone-password");
        await using var app = new TestApp(database, TestApp.NewKey(), ("Auth:Throttling:FailuresBeforePause", "100"));

        async Task<Guid?> SignIn(string name, string password)
        {
            var response = await app.LoginAsync(name, password);
            if (response.StatusCode == HttpStatusCode.Unauthorized) return null;
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return (await TestApp.JsonAsync(response)).GetProperty("data").GetProperty("user").GetProperty("id").GetGuid();
        }

        Assert.Equal(first.Id, await SignIn("cashier", "first-password"));
        Assert.Equal(second.Id, await SignIn("cashier", "second-password"));
        Assert.NotNull(await SignIn("alone", "alone-password"));
        foreach (var (name, password) in new[]
                 {
                     ("cashier", "inactive-password"), ("cashier", "other-case-password"), ("CASHIER", "first-password"),
                     ("twin", "same-password"), // it does not say which of the two is meant
                     ("crowd", "crowd-password-0"), ("nobody", "first-password")
                 })
            Assert.Null(await SignIn(name, password));

        // The warning to the operators names nobody.
        var warnings = app.Log.Entries.Where(e => e.Level == LogLevel.Warning && e.Text.Contains("share the user name")).ToList();
        Assert.Equal(2, warnings.Count);
        Assert.All(warnings, w => Assert.False(w.Text.Contains("twin") || w.Text.Contains("crowd")));
    }

    [Fact]
    public async Task TheDuplicateReport_ListsEverySharedName_AndChangesNothing()
    {
        var database = await server.CreateDatabaseAsync();
        Guid first = await AddTenantAsync(database, "First shop"), second = await AddTenantAsync(database, "Second shop");
        await AddUserAsync(database, "Cashier", tenantId: first);
        await AddUserAsync(database, " cashier ", tenantId: second, active: false);
        await AddUserAsync(database, "unique.name", tenantId: first);
        await using var app = new TestApp(database, TestApp.NewKey());
        const string path = "/api/superadmin/users/duplicate-usernames";

        Assert.Equal(HttpStatusCode.Forbidden, await app.SendAsync(app.Token(TestApp.NewUser(first, "Admin")), HttpMethod.Get, path));
        var console = app.Token(TestApp.NewUser(Owner, "Admin"));
        await using var db = PostgresServer.Context(database);
        var before = (await db.AppUsers.AsNoTracking().OrderBy(u => u.Id).ToListAsync()).Select(u => JsonSerializer.Serialize(u)).ToList();

        var report = await TestApp.JsonAsync(await app.RequestAsync(console, HttpMethod.Get, path));
        Assert.False(report.GetProperty("truncated").GetBoolean());
        var group = Assert.Single(report.GetProperty("data").EnumerateArray());
        Assert.Equal("cashier", group.GetProperty("normalizedName").GetString());
        Assert.Equal([("Cashier", "First shop", true), (" cashier ", "Second shop", false)],
            group.GetProperty("users").EnumerateArray().Select(u => (
                u.GetProperty("username").GetString()!, u.GetProperty("tenantName").GetString()!, u.GetProperty("isActive").GetBoolean())));
        Assert.DoesNotContain("assword", group.ToString());

        // The operator guide's query finds the same accounts, in a session that cannot write.
        var names = new List<(string Name, string Username)>();
        await using (var connection = new Npgsql.NpgsqlConnection(database))
        {
            await connection.OpenAsync();
            await using (var readOnly = new Npgsql.NpgsqlCommand("SET default_transaction_read_only = on", connection))
                await readOnly.ExecuteNonQueryAsync();
            await using var query = new Npgsql.NpgsqlCommand(GuideQueries()[0], connection);
            await using var reader = await query.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                names.Add((reader.GetString(reader.GetOrdinal("name")), reader.GetString(reader.GetOrdinal("Username"))));
        }
        Assert.Equal([("cashier", "Cashier"), ("cashier", " cashier ")], names);

        Assert.Equal(before, (await db.AppUsers.AsNoTracking().OrderBy(u => u.Id).ToListAsync()).Select(u => JsonSerializer.Serialize(u)));
    }

    /// <summary>The SQL in docs/access-release-notes.md, in the order it appears there.</summary>
    private static List<string> GuideQueries()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder is not null && !File.Exists(Path.Combine(folder.FullName, "docs", "access-release-notes.md")))
            folder = folder.Parent;
        Assert.NotNull(folder);
        var guide = File.ReadAllText(Path.Combine(folder.FullName, "docs", "access-release-notes.md")).Replace("\r\n", "\n");
        var queries = Regex.Matches(guide, "```sql\n(.*?)```", RegexOptions.Singleline).Select(m => m.Groups[1].Value).ToList();
        Assert.Equal(3, queries.Count);
        return queries;
    }

    [Fact]
    public async Task ResetLinks_AreSentOnlyForAClearMatch_AndTheAnswerIsAlwaysTheSame()
    {
        var database = await server.CreateDatabaseAsync();
        var victim = await AddUserAsync(database, "victim", email: "victim@example.test");
        // Anyone can set their own email address. It must not get in the way of a user name.
        await AddUserAsync(database, "attacker", email: "victim");
        await AddUserAsync(database, "shared", email: "one@example.test");
        await AddUserAsync(database, "Shared", email: "two@example.test");
        await AddUserAsync(database, "staff1", email: "office@example.test");
        var staff = await AddUserAsync(database, "staff2", email: "Office@example.test");
        await AddUserAsync(database, "gone", active: false, email: "gone@example.test");
        await using var app = new TestApp(database, TestApp.NewKey(), ("Auth:Throttling:ResetEmailWaitSeconds", "0"));

        string? answer = null;
        async Task<string?> RequestAsync(string identifier)
        {
            var already = app.Email.Sent.Count;
            var response = await app.RequestAsync(null, HttpMethod.Post, "/api/auth/forgot-password", new { emailOrUsername = identifier });
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var text = await response.Content.ReadAsStringAsync();
            Assert.Equal(answer ??= text, text);
            // Requests are handled in order: once this marker's email has arrived, so has the other one.
            await app.RequestAsync(null, HttpMethod.Post, "/api/auth/forgot-password", new { emailOrUsername = marker.Username });
            for (var i = 0; i < 200 && app.Email.Sent.Skip(already).All(m => m.To != "marker@example.test"); i++) await Task.Delay(25);
            return app.Email.Sent.Skip(already).Where(m => m.To != "marker@example.test").Select(m => m.To).SingleOrDefault();
        }
        marker = await AddUserAsync(database, "marker", email: "marker@example.test");
        // The marker is used more often than one account may be in an hour.
        app.Services.GetRequiredService<IOptions<AuthThrottleOptions>>().Value.ResetEmailsPerHour = 100;

        Assert.Equal("victim@example.test", await RequestAsync("victim"));
        Assert.Equal("victim@example.test", await RequestAsync(" VICTIM@example.test "));
        Assert.Equal("Office@example.test", await RequestAsync("staff2")); // the user name says which account
        foreach (var unclear in new[] { "shared", "office@example.test", "gone", "gone@example.test", "nobody", new string('x', 5000), "a\u0000b" })
            Assert.Null(await RequestAsync(unclear));

        await using var db = PostgresServer.Context(database);
        Assert.Equal(new[] { marker.Id, staff.Id, victim.Id }.Order(),
            (await db.AppUsers.Where(u => u.PasswordResetTokenHash != null).Select(u => u.Id).ToListAsync()).Order());
    }

    private AppUser marker = null!;

    [Fact]
    public async Task OneResetLink_UsedManyTimesAtOnce_WorksOnce()
    {
        for (var round = 0; round < 5; round++)
        {
            var database = await server.CreateDatabaseAsync();
            var user = await AddUserAsync(database, "someone");
            await using (var db = PostgresServer.Context(database))
                await db.AppUsers.Where(u => u.Id == user.Id).ExecuteUpdateAsync(s => s
                    .SetProperty(u => u.PasswordResetTokenHash, PasswordResetLinks.Hash("the-link"))
                    .SetProperty(u => u.PasswordResetTokenExpiresAt, DateTime.UtcNow.AddMinutes(5)));

            var configuration = new ConfigurationBuilder().Build();
            using var start = new Barrier(6);
            var statuses = await Task.WhenAll(Enumerable.Range(0, 6).Select(i => Task.Factory.StartNew(async () =>
            {
                await using var db = PostgresServer.Context(database);
                await db.Database.OpenConnectionAsync();
                start.SignalAndWait(TimeSpan.FromSeconds(30));
                return Status(await new AuthController(db, new JwtTokenService(configuration)).As(Guid.Empty)
                    .ResetPassword(new ResetPasswordRequest("the-link", $"new-password-{i}"), default));
            }, TaskCreationOptions.LongRunning).Unwrap()));

            Assert.Equal([200, 400, 400, 400, 400, 400], statuses.Order());
            var winner = Array.IndexOf(statuses, 200);
            await using var check = PostgresServer.Context(database);
            Assert.True(PasswordHasher.VerifyPassword(
                $"new-password-{winner}", (await check.AppUsers.SingleAsync(u => u.Id == user.Id)).PasswordHash, out _));
        }
    }

    // ── limits ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task TooManyWrongPasswords_PauseEveryNameAlike_ButNeverAKnownBrowser()
    {
        var database = await server.CreateDatabaseAsync();
        await AddUserAsync(database, "person", email: "person@example.test");
        await using var app = new TestApp(database, TestApp.NewKey(), ("Auth:Throttling:FirstPauseSeconds", "600"), ("Auth:Throttling:MaxPauseSeconds", "600"));

        var signedIn = await app.LoginAsync("person", Password);
        var setCookie = Assert.Single(signedIn.Headers.GetValues("Set-Cookie"));
        foreach (var flag in new[] { "httponly", "secure", "samesite=strict", "path=/api/auth" })
            Assert.Contains(flag, setCookie, StringComparison.OrdinalIgnoreCase);
        var cookie = setCookie.Split(';')[0];
        Assert.DoesNotContain("person", cookie);

        async Task<List<string>> GuessAsync(string name)
        {
            var answers = new List<string>();
            for (var i = 0; i < 7; i++)
            {
                var response = await app.LoginAsync(i % 2 == 0 ? name : name.ToUpperInvariant(), "wrong-password");
                Assert.False(response.Headers.Contains("Set-Cookie"));
                Assert.Equal(response.StatusCode == HttpStatusCode.TooManyRequests, response.Headers.RetryAfter is not null);
                answers.Add($"{(int)response.StatusCode} {Regex.Replace(await response.Content.ReadAsStringAsync(), @"\d+", "n")}");
            }
            return answers;
        }

        var known = await GuessAsync("person");
        Assert.Equal([401, 401, 401, 401, 401, 429, 429], known.Select(a => int.Parse(a[..3])));
        Assert.Equal(known, await GuessAsync("no.such.person"));

        // Another browser has to wait, even with the right password. The known one does not.
        var other = await app.LoginAsync("person", Password);
        Assert.Equal((HttpStatusCode.TooManyRequests, "too_many_attempts"), (other.StatusCode, await TestApp.CodeAsync(other)));
        Assert.Equal(HttpStatusCode.OK, (await app.LoginAsync("person", Password, cookie)).StatusCode);

        // The cookie alone signs nobody in, works for one name only and cannot be made up.
        Assert.Equal(HttpStatusCode.Unauthorized, (await app.LoginAsync("person", "wrong-password", cookie)).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await app.LoginAsync("no.such.person", Password, cookie)).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await app.LoginAsync("person", Password, cookie[..^4] + "0000")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, await app.SendAsync(cookie.Split('=')[1], HttpMethod.Get, "/api/auth/me"));

        // The person's own reset link makes a new browser known as well.
        await app.RequestAsync(null, HttpMethod.Post, "/api/auth/forgot-password", new { emailOrUsername = "person" });
        for (var i = 0; i < 200 && app.Email.Sent.Count == 0; i++) await Task.Delay(25);
        var link = Regex.Match(Assert.Single(app.Email.Sent).Body, "resetToken=([^\"<&\\s]+)").Groups[1].Value;
        var reset = await app.RequestAsync(null, HttpMethod.Post, "/api/auth/reset-password", new { token = link, newPassword = "a-new-password" });
        Assert.Equal(HttpStatusCode.OK, reset.StatusCode);
        var newCookie = Assert.Single(reset.Headers.GetValues("Set-Cookie")).Split(';')[0];
        Assert.Equal(HttpStatusCode.TooManyRequests, (await app.LoginAsync("person", "a-new-password")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await app.LoginAsync("person", "a-new-password", newCookie)).StatusCode);
    }

    [Fact]
    public async Task ASharedName_NeverMakesABrowserKnown_OrClearsTheCount()
    {
        var database = await server.CreateDatabaseAsync();
        await AddUserAsync(database, "shared", "first-password");
        await AddUserAsync(database, "Shared", "second-password"); // the same name to the limits
        await using var app = new TestApp(database, TestApp.NewKey());

        // Someone with one of the accounts must not get more guesses at the other one: signing in
        // between the guesses takes none of them back.
        for (var i = 0; i < 4; i++)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await app.LoginAsync("shared", "guess")).StatusCode);
            var own = await app.LoginAsync("Shared", "second-password");
            Assert.Equal(HttpStatusCode.OK, own.StatusCode);
            Assert.False(own.Headers.Contains("Set-Cookie"));
        }
        Assert.Equal(HttpStatusCode.Unauthorized, (await app.LoginAsync("shared", "guess")).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await app.LoginAsync("shared", "guess")).StatusCode);
    }

    [Fact]
    public async Task InputThatIsTooLong_GetsTheUsualAnswer()
    {
        var database = await server.CreateDatabaseAsync();
        await AddUserAsync(database, "person");
        await using var app = new TestApp(database, TestApp.NewKey());
        var usual = await (await app.LoginAsync("person", "wrong")).Content.ReadAsStringAsync();

        foreach (var (name, password) in new[]
                 {
                     (new string('x', 101), Password), ("person", new string('x', 1025)), ("per\u0000son", Password), ("   ", Password)
                 })
        {
            var response = await app.LoginAsync(name, password);
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            Assert.Equal(usual, await response.Content.ReadAsStringAsync());
        }
        Assert.Equal(1, app.Services.GetRequiredService<AuthThrottle>().TrackedNames); // none of them takes up memory

        Assert.Equal(HttpStatusCode.BadRequest, (await app.RequestAsync(null, HttpMethod.Post, "/api/auth/reset-password",
            new { token = new string('x', 101), newPassword = Password })).StatusCode);
    }

    private static AuthThrottle Throttle(ManualClock clock, Action<AuthThrottleOptions>? change = null)
    {
        var options = new AuthThrottleOptions();
        change?.Invoke(options);
        return new AuthThrottle(Options.Create(options), clock);
    }

    [Fact]
    public void APause_IsShort_IsNeverMadeLongerByAttempts_AndIsForgotten()
    {
        var clock = new ManualClock();
        using var throttle = Throttle(clock);

        // Someone who never stops trying gets a few attempts, then a pause of at most a minute.
        foreach (var pause in new[] { 15, 30, 60, 60, 60 })
        {
            for (var i = 0; i < 5; i++) Assert.Null(throttle.Begin("name", null));
            for (var second = 0; second < pause; second++)
            {
                Assert.Equal(TimeSpan.FromSeconds(pause - second), throttle.Begin("name", null));
                Assert.Equal(TimeSpan.FromSeconds(pause - second), throttle.PauseFor("name", null));
                Assert.Null(throttle.PauseFor("name", "browser")); // a known browser is never affected
                Assert.Null(throttle.PauseFor("another", null));
                clock.Pass(TimeSpan.FromSeconds(1));
            }
            Assert.Null(throttle.PauseFor("name", null));
        }

        // A known browser has its own limit, so a stolen cookie does not allow endless guessing.
        for (var i = 0; i < 10; i++) Assert.Null(throttle.Begin("name", "browser"));
        Assert.NotNull(throttle.Begin("name", "browser"));
        Assert.Null(throttle.PauseFor("name", "another-browser"));

        // A correct password clears the count. So does a quiet quarter of an hour.
        throttle.Succeeded("name", "browser");
        Assert.Null(throttle.PauseFor("name", "browser"));
        for (var i = 0; i < 5; i++) throttle.Begin("name", null);
        clock.Pass(TimeSpan.FromMinutes(16));
        for (var i = 0; i < 5; i++) Assert.Null(throttle.Begin("name", null));
        Assert.Equal(TimeSpan.FromSeconds(15), throttle.PauseFor("name", null));
    }

    [Fact]
    public async Task ManyAttemptsAtTheSameTime_AreLimitedToo_AndMemoryStaysBounded()
    {
        using var throttle = Throttle(new ManualClock(), o => o.MaxTrackedNames = 200);
        var waits = await Task.WhenAll(Enumerable.Range(0, 200).Select(_ => Task.Run(() => throttle.Begin("name", null))));
        Assert.Equal(5, waits.Count(w => w is null));

        for (var i = 0; i < 5_000; i++)
        {
            throttle.Begin("name" + i, null);
            Assert.InRange(throttle.TrackedNames, 1, 200);
        }
    }

    [Fact]
    public async Task AFloodOfPasswordChecks_WaitsItsTurn_AndLeavesRoomForKnownBrowsers()
    {
        using var throttle = Throttle(new ManualClock(), o => (o.ConcurrentPasswordChecks, o.QueuedPasswordChecks) = (2, 1));
        var first = await throttle.WaitForTurnAsync(false, default);
        var second = await throttle.WaitForTurnAsync(false, default);
        var queued = throttle.WaitForTurnAsync(false, default).AsTask();
        using (var refused = await throttle.WaitForTurnAsync(false, default)) Assert.False(refused.IsAcquired);
        using (var known = await throttle.WaitForTurnAsync(true, default)) Assert.True(known.IsAcquired);

        Assert.False(queued.IsCompleted);
        first.Dispose(); // the turn goes on at once
        Assert.True((await queued).IsAcquired);
        second.Dispose();
    }

    [Fact]
    public void ResetEmailsAndSignups_AreLimited_AndAlwaysBecomePossibleAgain()
    {
        var clock = new ManualClock();
        using var throttle = Throttle(clock, o => (o.ResetEmailsPerHourInTotal, o.SignupsPerHour) = (8, 4));
        Guid person = Guid.NewGuid(), other = Guid.NewGuid();

        Assert.True(throttle.TryCountResetEmail(person));
        Assert.False(throttle.TryCountResetEmail(person)); // too soon after the last one
        Assert.True(throttle.TryCountResetEmail(other));
        for (var i = 0; i < 4; i++)
        {
            clock.Pass(TimeSpan.FromSeconds(61));
            Assert.True(throttle.TryCountResetEmail(person));
        }
        clock.Pass(TimeSpan.FromSeconds(61));
        Assert.False(throttle.TryCountResetEmail(person)); // five in the hour
        clock.Pass(TimeSpan.FromMinutes(12));
        Assert.True(throttle.TryCountResetEmail(person)); // one more every 12 minutes, however often it was asked for

        while (throttle.TryCountResetEmail(Guid.NewGuid())) { }
        Assert.False(throttle.TryCountResetEmail(Guid.NewGuid())); // the limit for all accounts together
        clock.Pass(TimeSpan.FromMinutes(8));
        Assert.True(throttle.TryCountResetEmail(Guid.NewGuid()));

        for (var i = 0; i < 4; i++) Assert.True(throttle.TryCountSignup());
        Assert.False(throttle.TryCountSignup());
        clock.Pass(TimeSpan.FromMinutes(15));
        Assert.True(throttle.TryCountSignup());
        Assert.False(throttle.TryCountSignup());
    }

    [Theory]
    [InlineData("https://account.example.test/billing?x=1", true)]
    [InlineData("  https://account.example.test  ", true)]
    [InlineData("http://account.example.test", false)]
    [InlineData("javascript:alert(1)", false)]
    [InlineData("//account.example.test", false)]
    [InlineData("https://user:word@account.example.test", false)]
    [InlineData("https://localhost/x", false)]
    [InlineData("account", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void OnlyHttpsLinks_AreShown(string? address, bool shown)
    {
        Assert.Equal(shown, HttpsLink.Parse(address) is not null);
        Assert.Equal(shown, new PlatformIntegrationOptions { EnforceEntitlements = true, ManageUrl = address }.ManageLink is not null);
        Assert.Null(new PlatformIntegrationOptions { ManageUrl = address }.ManageLink); // never with enforcement off
    }

    // ── the audit log ───────────────────────────────────────────────────────

    [Fact]
    public async Task TheAuditLog_KeepsNoSecrets_AndHidesThoseInOldRows()
    {
        var database = await server.CreateDatabaseAsync();
        var tenantId = await AddTenantAsync(database);
        await using var app = new TestApp(database, TestApp.NewKey());
        var adminUser = TestApp.NewUser(tenantId, "Admin");
        var admin = app.Token(adminUser);

        var created = await app.RequestAsync(admin, HttpMethod.Post, "/api/admin/users",
            new { username = "new.person", password = Password, role = "User", email = "new.person@example.test" });
        var userId = (await TestApp.JsonAsync(created)).GetProperty("data").GetProperty("id").GetGuid();
        await app.RequestAsync(admin, HttpMethod.Put, $"/api/admin/users/{userId}", new { password = "another-password" });
        Assert.True((await app.RequestAsync(admin, HttpMethod.Put, "/api/tenants/profile", new
        {
            companyName = "Shop", lineNotifyToken = "line-secret-1", lineChannelAccessToken = "line-secret-2", lineChannelSecret = "line-secret-3"
        })).IsSuccessStatusCode);
        Assert.True((await app.RequestAsync(admin, HttpMethod.Post, "/api/notifications/subscribe",
            new { endpoint = "https://push.example.test/push-secret-1", p256dh = "push-secret-2", auth = "push-secret-3" })).IsSuccessStatusCode);

        await using var db = PostgresServer.Context(database);
        var rows = await db.AuditLogs.AsNoTracking().Select(a => (a.OldValues ?? "") + (a.NewValues ?? "")).ToListAsync();
        Assert.Contains(rows, r => r.Contains("new.person@example.test")); // it still shows what changed
        Assert.Equal(2, rows.Count(r => r.Contains("\"PasswordHash\":\"[hidden]\""))); // and that a password did
        foreach (var secret in new[] { "PBKDF2", "line-secret", "push-secret", "push.example" })
            Assert.DoesNotContain(rows, r => r.Contains(secret));

        // A row from before this release is kept as it is, but its secrets are no longer shown.
        db.AuditLogs.Add(new AuditLog
        {
            TenantId = tenantId, Username = "old", Action = "Modified", EntityName = "AppUser", EntityId = userId.ToString(),
            OldValues = "{\"PasswordHash\":\"old-secret-hash\",\"Email\":\"before@example.test\"}", NewValues = "{\"passwordhash\":\"old-secret-hash-2\",\"Role\":null}"
        });
        await db.SaveChangesAsync();
        var page = await (await app.RequestAsync(admin, HttpMethod.Get, "/api/audit-logs?pageSize=100")).Content.ReadAsStringAsync();
        Assert.Contains("before@example.test", page);
        Assert.DoesNotContain("old-secret", page);
        var search = await TestApp.JsonAsync(await app.RequestAsync(admin, HttpMethod.Get, "/api/audit-logs?search=old-secret"));
        Assert.Equal(0, search.GetProperty("data").GetProperty("totalCount").GetInt32());
        Assert.Equal(1, await db.AuditLogs.CountAsync(a => a.OldValues!.Contains("old-secret-hash")));

        using var workbook = new ClosedXML.Excel.XLWorkbook(
            await (await app.RequestAsync(admin, HttpMethod.Get, "/api/audit-logs/export")).Content.ReadAsStreamAsync());
        var cells = workbook.Worksheets.Single().CellsUsed().Select(c => c.GetString()).ToList();
        Assert.Contains(cells, c => c.Contains("before@example.test"));
        Assert.DoesNotContain(cells, c => c.Contains("old-secret"));
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("", "")]
    [InlineData("{\"Name\":\"ร้าน\"}", "{\"Name\":\"ร้าน\"}")] // untouched, byte for byte
    [InlineData("{\"PasswordHash\":\"x\",\"N\":1}", "{\"PasswordHash\":\"[hidden]\",\"N\":1}")]
    [InlineData("{\"PasswordHash\":null}", "{\"PasswordHash\":null}")]
    [InlineData("{\"PasswordHash\":\"x", "[hidden]")]        // damaged
    [InlineData("[{\"PasswordHash\":\"x\"}]", "[hidden]")]   // not one record
    public void OldAuditValues_AreHiddenWhenRead(string? saved, string? shown) => Assert.Equal(shown, AuditSecrets.ForReading(saved));

    [Fact]
    public void EveryFieldThatLooksLikeASecret_IsHidden()
    {
        using var db = InMemory();
        var suspicious = new Regex("password|secret|token|security|^auth$|p256dh|hash", RegexOptions.IgnoreCase);
        var found = db.Model.GetEntityTypes()
            .SelectMany(e => e.GetProperties().Select(p => (Entity: e.ClrType.Name, p.Name)))
            .Where(p => suspicious.IsMatch(p.Name) && p.Name != nameof(AppUser.PasswordResetTokenExpiresAt))
            .ToList();

        Assert.True(found.Count >= 7);
        Assert.All(found, p => Assert.True(AuditSecrets.IsSecret(p.Name), $"{p.Entity}.{p.Name} would be saved in the audit log"));
        Assert.All(found, p => Assert.Contains(p.Entity, AuditSecrets.Entities));
    }
}
