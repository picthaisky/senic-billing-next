using System.Net;
using System.Security.Claims;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SenicBilling.API.Controllers;
using SenicBilling.API.Security;
using SenicBilling.Application.DTOs;
using SenicBilling.Application.Interfaces;
using SenicBilling.Domain.Entities;
using SenicBilling.Domain.Enums;
using SenicBilling.Infrastructure.Auth;
using SenicBilling.Infrastructure.Data;
using SenicBilling.Infrastructure.Services;
using SenicBilling.Tests.TestSupport;
using static SenicBilling.Tests.TestSupport.SecurityTestHelpers;

namespace SenicBilling.Tests;

/// <summary>
/// What the review of the access release added: support sessions and who can sign in, renaming a
/// user, the sign-in limits for shared names and known browsers, sign-up, reset links and bank
/// matching. Everything that needs a database runs on real PostgreSQL.
/// </summary>
[Collection(PostgresCollection.Name)]
public class AccessReleaseReviewTests(PostgresServer server)
{
    private const string Password = "a-test-password";
    private const string Refused = "support_cannot_change_access";

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset _now = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
        public void Pass(TimeSpan time) => _now += time;
    }

    private static async Task<Guid> AddTenantAsync(string database, string? email = null)
    {
        var tenantId = Guid.NewGuid();
        await using var db = PostgresServer.Context(database);
        db.Tenants.Add(new Tenant { Id = tenantId, CompanyName = "Shop", IsActive = true, SubscriptionStatus = "Active", Email = email ?? $"{tenantId:N}@example.test" });
        await db.SaveChangesAsync();
        return tenantId;
    }

    private static async Task<AppUser> AddUserAsync(
        string database, string username, string password = Password, Guid? tenantId = null, bool active = true, string? email = null, string role = "User")
    {
        var user = TestApp.NewUser(tenantId ?? await AddTenantAsync(database), role, username, password);
        user.IsActive = active;
        user.Email = email;
        await using var db = PostgresServer.Context(database);
        db.AppUsers.Add(user);
        await db.SaveChangesAsync();
        return user;
    }

    private static AuthThrottle Throttle(ManualClock clock, Action<AuthThrottleOptions>? change = null)
    {
        var options = new AuthThrottleOptions();
        change?.Invoke(options);
        return new AuthThrottle(Options.Create(options), clock);
    }

    private static string CookieOf(HttpResponseMessage response) =>
        Assert.Single(response.Headers.GetValues("Set-Cookie")).Split(';')[0];

    // ── a support session never changes who can sign in ─────────────────────

    [Theory]
    [InlineData("false")]
    [InlineData("true")]
    public async Task ASupportSession_CannotChangeWhoCanSignIn_AndTheLogNamesTheOperator(string enforce)
    {
        var database = await server.CreateDatabaseAsync();
        var tenantId = await AddTenantAsync(database, "shop@example.test");
        await using (var seed = PostgresServer.Context(database))
        {
            seed.TenantEntitlements.Add(new TenantEntitlement { TenantId = tenantId, Version = 1, Status = "Active", PlanCode = "pro", PlanName = "Pro" });
            await seed.SaveChangesAsync();
        }
        var owner = await AddUserAsync(database, "shop.owner", tenantId: tenantId, email: "owner@example.test", role: "Admin");
        var staff = await AddUserAsync(database, "shop.staff", tenantId: tenantId, email: "staff@example.test");
        await using var app = new TestApp(database, TestApp.NewKey(), ("PlatformIntegration:EnforceEntitlements", enforce));
        var support = app.Token(owner, "operator.one");
        var profile = new { companyName = "Shop", email = "shop@example.test" };

        var newUser = new { username = "added.user", password = Password, displayName = "Added", role = "Admin" };
        foreach (var (method, path, body) in new (HttpMethod, string, object?)[]
                 {
                     (HttpMethod.Post, "/api/admin/users", newUser),
                     (HttpMethod.Post, "/api/tenant-users", newUser),
                     (HttpMethod.Put, $"/api/admin/users/{owner.Id}", new { password = "another-password" }),
                     (HttpMethod.Put, $"/api/admin/users/{staff.Id}", new { role = "Admin" }),
                     (HttpMethod.Put, $"/api/admin/users/{staff.Id}", new { email = "elsewhere@example.test" }),
                     (HttpMethod.Put, $"/api/admin/users/{staff.Id}", new { username = "another.name" }),
                     (HttpMethod.Put, $"/api/admin/users/{staff.Id}/status", new { isActive = false }),
                     (HttpMethod.Put, $"/api/tenant-users/{staff.Id}/role", new { role = "Admin" }),
                     (HttpMethod.Delete, $"/api/tenant-users/{staff.Id}", null),
                     (HttpMethod.Put, "/api/user/profile", new { displayName = "Owner", email = "elsewhere@example.test" }),
                     (HttpMethod.Put, "/api/tenants/profile", new { companyName = "Shop", email = "elsewhere@example.test" })
                 })
        {
            var response = await app.RequestAsync(support, method, path, body);
            Assert.Equal((path, HttpStatusCode.Forbidden, Refused), (path, response.StatusCode, await TestApp.CodeAsync(response)));
        }

        // Nothing about the users changed, so the session and every other one go on.
        await using var db = PostgresServer.Context(database);
        var users = await db.AppUsers.AsNoTracking().Where(u => u.TenantId == tenantId).OrderBy(u => u.Username).ToListAsync();
        Assert.Equal(
            new[]
            {
                ("shop.owner", "Admin", true, "owner@example.test", owner.PasswordHash, (Guid?)null),
                ("shop.staff", "User", true, "staff@example.test", staff.PasswordHash, (Guid?)null)
            },
            users.Select(u => (u.Username, u.Role, u.IsActive, u.Email!, u.PasswordHash, u.SecurityStamp)));
        Assert.Equal("shop@example.test", (await db.Tenants.AsNoTracking().SingleAsync(t => t.Id == tenantId)).Email);

        // Support can still help with everything else, and the same values are not a change.
        Assert.Equal(HttpStatusCode.OK, (await app.RequestAsync(support, HttpMethod.Put, $"/api/admin/users/{staff.Id}",
            new { displayName = "Renamed by support", email = "staff@example.test", role = "User" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await app.RequestAsync(support, HttpMethod.Put, "/api/user/profile",
            new { displayName = "Owner", email = "owner@example.test" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await app.RequestAsync(support, HttpMethod.Put, "/api/tenants/profile", profile)).StatusCode);
        Assert.True((await app.RequestAsync(support, HttpMethod.Post, "/api/vendors", new { name = "Vendor" })).IsSuccessStatusCode);

        // The log names the operator, in the rows written for every change and in a controller's own row.
        var rows = await db.AuditLogs.AsNoTracking().Where(a => a.TenantId == tenantId).ToListAsync();
        Assert.NotEmpty(rows);
        Assert.All(rows, r => Assert.Equal("operator.one (as shop.owner)", r.Username));
        Assert.Contains(rows, r => r.Action == "UpdateTenantProfile");
        Assert.Contains(rows, r => r.Action == "Added");

        // The organization's own administrator does all of it, under their own name.
        var admin = app.Token(owner);
        Assert.Equal(HttpStatusCode.OK, (await app.RequestAsync(admin, HttpMethod.Post, "/api/admin/users", newUser)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await app.RequestAsync(admin, HttpMethod.Put, "/api/tenants/profile",
            new { companyName = "Shop", email = "elsewhere@example.test" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await app.RequestAsync(admin, HttpMethod.Put, $"/api/admin/users/{staff.Id}", new { password = "another-password" })).StatusCode);
        Assert.Contains(await db.AuditLogs.AsNoTracking().Where(a => a.TenantId == tenantId).Select(a => a.Username).ToListAsync(), n => n == "shop.owner");
    }

    private static ClaimsPrincipal Caller(string name, string? supportedBy)
    {
        var claims = new List<Claim> { new(ClaimTypes.Name, name) };
        if (supportedBy is not null) claims.Add(new Claim(PlatformRoles.ImpersonatedByClaim, supportedBy));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "Test"));
    }

    [Fact]
    public void TheAuditActor_IsTheOperator_AndFitsTheColumn()
    {
        Assert.Equal("owner", PlatformRoles.AuditActor(Caller("owner", null)));
        Assert.Equal("operator (as owner)", PlatformRoles.AuditActor(Caller("owner", " operator ")));
        Assert.Equal(100, PlatformRoles.AuditActor(Caller("owner", new string('x', 300)))!.Length);
        Assert.Null(PlatformRoles.AuditActor(null));

        Assert.True(PlatformRoles.MayChangeAccess(Caller("owner", null)));
        Assert.False(PlatformRoles.MayChangeAccess(Caller("owner", "operator")));
        Assert.False(PlatformRoles.MayChangeAccess(null));
    }

    // ── renaming a user ─────────────────────────────────────────────────────

    [Fact]
    public async Task AnAdministrator_CanRenameAUser_ToANameNobodyHas_AndThatEndsTheUsersSessions()
    {
        var database = await server.CreateDatabaseAsync();
        var tenantId = await AddTenantAsync(database);
        var admin = await AddUserAsync(database, "the.admin", tenantId: tenantId, role: "Admin");
        var mine = await AddUserAsync(database, "somchai", "my-password", tenantId);
        var theirs = await AddUserAsync(database, "Somchai", "their-password"); // another organization, from before names were unique
        await AddUserAsync(database, "taken", active: false);
        await using var app = new TestApp(database, TestApp.NewKey());
        string adminToken = app.Token(admin), session = app.Token(mine);

        Task<HttpResponseMessage> Rename(Guid id, string? username, string token) =>
            app.RequestAsync(token, HttpMethod.Put, $"/api/admin/users/{id}", new { username, displayName = "Somchai" });

        // The shared name cannot get a reset link, and the report lists both accounts.
        await using var db = PostgresServer.Context(database);
        Assert.Equal(2, (await Usernames.FindDuplicatesAsync(db, 10, default)).Count);

        foreach (var unusable in new[] { "TAKEN", " taken ", "the.admin", "Somchai", "   ", new string('x', 101), "a\u0000b" })
        {
            var refused = await Rename(mine.Id, unusable, adminToken);
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            Assert.DoesNotContain("Shop", await refused.Content.ReadAsStringAsync()); // it never says who has the name
        }
        Assert.Equal(HttpStatusCode.OK, await app.SendAsync(session, HttpMethod.Get, "/api/customers"));
        Assert.Equal(HttpStatusCode.NotFound, (await Rename(theirs.Id, "stolen", adminToken)).StatusCode); // not this organization's user
        Assert.Equal(HttpStatusCode.Forbidden, (await Rename(mine.Id, "by.user", session)).StatusCode);

        // The same name, or no name, changes nothing and ends no session.
        Assert.Equal(HttpStatusCode.OK, (await Rename(mine.Id, "somchai", adminToken)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Rename(mine.Id, null, adminToken)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, await app.SendAsync(session, HttpMethod.Get, "/api/customers"));

        var renamed = await Rename(mine.Id, " Somchai.S ", adminToken);
        Assert.Equal(HttpStatusCode.OK, renamed.StatusCode);
        Assert.Equal("Somchai.S", (await TestApp.JsonAsync(renamed)).GetProperty("data").GetProperty("username").GetString());
        Assert.Equal(HttpStatusCode.Unauthorized, await app.SendAsync(session, HttpMethod.Get, "/api/customers"));
        Assert.Equal(HttpStatusCode.OK, await app.SendAsync(adminToken, HttpMethod.Get, "/api/customers"));

        Assert.Equal(HttpStatusCode.OK, (await app.LoginAsync("Somchai.S", "my-password")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await app.LoginAsync("somchai", "my-password")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await app.LoginAsync("Somchai", "their-password")).StatusCode);
        Assert.Empty(await Usernames.FindDuplicatesAsync(db, 10, default));

        // Only the letter case of one's own name: allowed, because nobody else has it.
        Assert.Equal(HttpStatusCode.OK, (await Rename(mine.Id, "somchai.s", adminToken)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Rename(mine.Id, "SOMCHAI", adminToken)).StatusCode);

        var logged = await db.AuditLogs.AsNoTracking().Where(a => a.EntityName == "AppUser" && a.EntityId == mine.Id.ToString() && a.NewValues!.Contains("Somchai.S")).ToListAsync();
        Assert.Equal("the.admin", Assert.Single(logged).Username);
    }

    [Fact]
    public async Task OneNewName_ForTwoUsersAtTheSameTime_IsGivenOnce()
    {
        for (var round = 0; round < 3; round++)
        {
            var database = await server.CreateDatabaseAsync();
            var users = new List<AppUser>();
            for (var i = 0; i < 4; i++) users.Add(await AddUserAsync(database, $"person{i}", role: "Admin"));

            using var start = new Barrier(users.Count);
            var statuses = await Task.WhenAll(users.Select(user => Task.Factory.StartNew(async () =>
            {
                await using var db = PostgresServer.Context(database);
                await db.Database.OpenConnectionAsync();
                start.SignalAndWait(TimeSpan.FromSeconds(30));
                IConvertToActionResult result = await new AdminUsersController(db).As(user.TenantId)
                    .UpdateUser(user.Id, new UpdateUserRequest(null, null, null, null, "The.Name"), default);
                return StatusOf(result.Convert());
            }, TaskCreationOptions.LongRunning).Unwrap()));

            Assert.Equal([200, 400, 400, 400], statuses.Order());
            await using var check = PostgresServer.Context(database);
            Assert.Equal(1, await check.AppUsers.CountAsync(u => u.Username.ToLower() == "the.name"));
        }
    }

    // ── shared names ────────────────────────────────────────────────────────

    [Fact]
    public async Task RightPasswords_ForASharedName_AreNeverCountedAsWrong()
    {
        var database = await server.CreateDatabaseAsync();
        for (var i = 0; i < 3; i++) await AddUserAsync(database, "cashier", $"cashier-password-{i}");
        await using var app = new TestApp(database, TestApp.NewKey());

        for (var i = 0; i < 12; i++)
            Assert.Equal(HttpStatusCode.OK, (await app.LoginAsync("cashier", $"cashier-password-{i % 3}")).StatusCode);

        // Wrong ones are, whoever of them signs in between.
        for (var i = 0; i < 4; i++)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await app.LoginAsync("cashier", "a-guess")).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await app.LoginAsync("cashier", "cashier-password-0")).StatusCode);
        }
        Assert.Equal(HttpStatusCode.Unauthorized, (await app.LoginAsync("cashier", "a-guess")).StatusCode);
        var paused = await app.LoginAsync("cashier", "cashier-password-1");
        Assert.Equal((HttpStatusCode.TooManyRequests, "too_many_attempts"), (paused.StatusCode, await TestApp.CodeAsync(paused)));
        Assert.Contains("Forgot password", await paused.Content.ReadAsStringAsync()); // the way in for a unique name
    }

    [Fact]
    public void ASharedName_UnderWrongGuessesWithoutEnd_GetsInBetweenThePauses_AndOnlyWrongGuessesCount()
    {
        var clock = new ManualClock();
        using var throttle = Throttle(clock);

        // What sign-in does for a name that has no known browsers.
        bool SignIn(bool rightPassword)
        {
            if (throttle.PauseFor("shared", null) is not null || throttle.Begin("shared", null) is not null) return false;
            if (rightPassword) throttle.TakeBack("shared", null);
            return rightPassword;
        }

        foreach (var pause in new[] { 15, 30, 60, 60 })
        {
            for (var i = 0; i < 4; i++)
            {
                Assert.False(SignIn(false));
                Assert.True(SignIn(true)); // the owners' own sign-ins add nothing
            }
            Assert.False(SignIn(false)); // the fifth wrong one starts the pause
            Assert.False(SignIn(true));  // an owner waits, like everyone else without a known browser
            clock.Pass(TimeSpan.FromSeconds(pause - 1));
            Assert.False(SignIn(true));
            clock.Pass(TimeSpan.FromSeconds(1));
            Assert.True(SignIn(true));   // and gets in as soon as it ends
        }

        // Taking back never goes below nothing. A right password that is the fifth attempt starts
        // no pause, and the four wrong ones before it stay counted.
        using var other = Throttle(clock);
        other.TakeBack("name", null);
        for (var i = 0; i < 5; i++) Assert.Null(other.Begin("name", null));
        other.TakeBack("name", null);
        Assert.Null(other.PauseFor("name", null));
        Assert.Null(other.Begin("name", null));
        Assert.Equal(TimeSpan.FromSeconds(15), other.PauseFor("name", null));
        other.TakeBack("name", null); // this one is the fifth too
        Assert.Null(other.PauseFor("name", null));
    }

    [Fact]
    public async Task MoreThanFiveAccountsWithOneSpelling_CannotSignIn_AndTheGuidesQueryFindsThem()
    {
        var database = await server.CreateDatabaseAsync();
        for (var i = 0; i < 6; i++) await AddUserAsync(database, "staff", $"staff-password-{i}");
        await AddUserAsync(database, "staff", "inactive-password", active: false);
        for (var i = 0; i < 5; i++) await AddUserAsync(database, "desk", $"desk-password-{i}");
        await AddUserAsync(database, "Desk", "other-spelling"); // another spelling is not counted with them
        await using var app = new TestApp(database, TestApp.NewKey(), ("Auth:Throttling:FailuresBeforePause", "100"));

        for (var i = 0; i < 6; i++)
            Assert.Equal(HttpStatusCode.Unauthorized, (await app.LoginAsync("staff", $"staff-password-{i}")).StatusCode);
        for (var i = 0; i < 5; i++)
            Assert.Equal(HttpStatusCode.OK, (await app.LoginAsync("desk", $"desk-password-{i}")).StatusCode);

        // The guide's query, which operators run before they deploy.
        var guide = File.ReadAllText(GuidePath()).Replace("\r\n", "\n");
        var query = Regex.Matches(guide, "```sql\n(.*?)```", RegexOptions.Singleline).Select(m => m.Groups[1].Value).Single(q => q.Contains("> 5"));
        await using var db = PostgresServer.Context(database);
        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.CommandText = query;
        await db.Database.OpenConnectionAsync();
        await using var reader = await command.ExecuteReaderAsync();
        var found = new List<(string Name, long Count)>();
        while (await reader.ReadAsync()) found.Add((reader.GetString(0), Convert.ToInt64(reader.GetValue(1))));
        Assert.Equal([("staff", 6L)], found);

        // The guide says so wherever it describes shared names.
        Assert.InRange(Regex.Matches(Regex.Replace(guide, @"\s+", " "), "more than five active accounts").Count, 3, 10);
    }

    private static string GuidePath()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder is not null && !File.Exists(Path.Combine(folder.FullName, "docs", "access-release-notes.md")))
            folder = folder.Parent;
        Assert.NotNull(folder);
        return Path.Combine(folder.FullName, "docs", "access-release-notes.md");
    }

    // ── known browsers ──────────────────────────────────────────────────────

    [Fact]
    public void ManyKnownBrowsers_OfOneName_ShareOneLimit()
    {
        var clock = new ManualClock();
        using var throttle = Throttle(clock);

        // Each browser alone stays under its own limit of 10. Together they reach the limit of 30.
        for (var i = 0; i < 30; i++)
            Assert.Null(throttle.Begin("name", $"browser{i % 6}"));
        foreach (var browser in new[] { "browser0", "browser5", "another" })
        {
            Assert.Equal(TimeSpan.FromSeconds(15), throttle.PauseFor("name", browser));
            Assert.Equal(TimeSpan.FromSeconds(15), throttle.Begin("name", browser));
        }
        Assert.Null(throttle.PauseFor("name", null));        // a browser that is not known has its own count
        Assert.Null(throttle.PauseFor("other", "browser0")); // and so has every other name

        // The owner's right passwords are not counted, however many there are.
        using var owner = Throttle(clock);
        for (var i = 0; i < 100; i++)
        {
            Assert.Null(owner.Begin("name", "browser"));
            owner.Succeeded("name", "browser");
        }
        Assert.Null(owner.PauseFor("name", "browser"));
    }

    [Fact]
    public async Task AKnownBrowser_IsForgotten_WhenTheAccountGetsANewPassword_ButNotTheOneThatChangedIt()
    {
        var database = await server.CreateDatabaseAsync();
        var tenantId = await AddTenantAsync(database);
        var admin = await AddUserAsync(database, "the.admin", tenantId: tenantId, role: "Admin");
        var person = await AddUserAsync(database, "person", tenantId: tenantId);
        await using var app = new TestApp(database, TestApp.NewKey(), ("Auth:Throttling:FirstPauseSeconds", "600"), ("Auth:Throttling:MaxPauseSeconds", "600"));

        var signedIn = await app.LoginAsync("person", Password);
        var oldCookie = CookieOf(signedIn);
        var token = (await TestApp.JsonAsync(signedIn)).GetProperty("data").GetProperty("token").GetString();

        // The person changes the password in this browser, which stays known for the new one.
        var changed = await app.RequestAsync(token, HttpMethod.Put, "/api/user/change-password",
            new { currentPassword = Password, newPassword = "second-password" });
        var ownCookie = CookieOf(changed);
        Assert.Contains("path=/api/auth", Assert.Single(changed.Headers.GetValues("Set-Cookie")), StringComparison.OrdinalIgnoreCase);

        // Then an administrator sets another one, for example because the person has left.
        Assert.Equal(HttpStatusCode.OK, (await app.RequestAsync(app.Token(admin), HttpMethod.Put, $"/api/admin/users/{person.Id}",
            new { password = "third-password" })).StatusCode);

        for (var i = 0; i < 5; i++)
            Assert.Equal(HttpStatusCode.Unauthorized, (await app.LoginAsync("person", "a-guess")).StatusCode);

        // Neither cookie counts any more: both wait like a browser that was never known.
        foreach (var cookie in new[] { oldCookie, ownCookie })
            Assert.Equal(HttpStatusCode.TooManyRequests, (await app.LoginAsync("person", "third-password", cookie)).StatusCode);

        // A support session that changes a password with the current one gets no cookie either.
        var support = app.Token(await AddUserAsync(database, "helped", tenantId: tenantId), "operator");
        var bySupport = await app.RequestAsync(support, HttpMethod.Put, "/api/user/change-password",
            new { currentPassword = Password, newPassword = "fourth-password" });
        Assert.Equal(HttpStatusCode.OK, bySupport.StatusCode);
        Assert.False(bySupport.Headers.Contains("Set-Cookie"));
    }

    [Fact]
    public async Task AKnownBrowser_OfTheCurrentPassword_StillGetsPastOtherPeoplesGuesses()
    {
        var database = await server.CreateDatabaseAsync();
        await AddUserAsync(database, "person");
        await using var app = new TestApp(database, TestApp.NewKey(), ("Auth:Throttling:FirstPauseSeconds", "600"), ("Auth:Throttling:MaxPauseSeconds", "600"));
        var cookie = CookieOf(await app.LoginAsync("person", Password));

        for (var i = 0; i < 5; i++)
            Assert.Equal(HttpStatusCode.Unauthorized, (await app.LoginAsync("person", "a-guess")).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await app.LoginAsync("person", Password)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await app.LoginAsync("person", Password, cookie)).StatusCode);
    }

    // ── sign-up ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task ASignupThatCreatesNothing_DoesNotUseUpTheLimit()
    {
        var database = await server.CreateDatabaseAsync();
        await AddUserAsync(database, "taken.name");
        await using var app = new TestApp(database, TestApp.NewKey(), ("Auth:Throttling:SignupsPerHour", "2"));

        Task<HttpResponseMessage> Signup(string company, string username, string password = Password) =>
            app.RequestAsync(null, HttpMethod.Post, "/api/auth/signup-tenant", new { companyName = company, username, password });

        for (var i = 0; i < 4; i++)
        {
            Assert.Equal(HttpStatusCode.BadRequest, (await Signup("Shop", "ab")).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await Signup(" ", $"founder{i}")).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await Signup("Shop", $"founder{i}", "short")).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await Signup("Shop", "Taken.Name")).StatusCode);
        }

        Assert.Equal(HttpStatusCode.OK, (await Signup("Shop", "founder.one")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Signup("Shop", "founder.two")).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await Signup("Shop", "founder.three")).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await Signup("Shop", "ab")).StatusCode);
    }

    [Fact]
    public void GivingASignupBack_NeverAllowsMoreThanTheLimit()
    {
        using var throttle = Throttle(new ManualClock(), o => o.SignupsPerHour = 2);
        throttle.GiveBackSignup(); // nothing to give back
        Assert.True(throttle.TryCountSignup());
        Assert.True(throttle.TryCountSignup());
        Assert.False(throttle.TryCountSignup());
        throttle.GiveBackSignup();
        Assert.True(throttle.TryCountSignup());
        Assert.False(throttle.TryCountSignup());
    }

    [Fact]
    public async Task WithoutAPlanForSignup_ThePagesShowItAsClosed_AndTheLogSaysWhyAtStart()
    {
        var database = await server.CreateDatabaseAsync();
        var key = TestApp.NewKey();
        await using (var first = new TestApp(database, key))
        {
            var open = (await TestApp.JsonAsync(await first.RequestAsync(null, HttpMethod.Get, "/api/auth/config"))).GetProperty("data");
            Assert.True(open.GetProperty("signupEnabled").GetBoolean());
            Assert.DoesNotContain(first.Log.Entries, e => e.Text.Contains("Sign-up is open, but"));

            await using var db = PostgresServer.Context(database);
            await db.SubscriptionPlans.Where(p => p.MonthlyPrice == 0m).ExecuteUpdateAsync(s => s.SetProperty(p => p.IsActive, false));

            // It follows the plans at once, without a restart.
            var closed = (await TestApp.JsonAsync(await first.RequestAsync(null, HttpMethod.Get, "/api/auth/config"))).GetProperty("data");
            Assert.False(closed.GetProperty("signupEnabled").GetBoolean());
            Assert.False(closed.TryGetProperty("signupUrl", out _));
        }

        await using (var second = new TestApp(database, key))
        {
            await second.RequestAsync(null, HttpMethod.Get, "/api/auth/config");
            Assert.Single(second.Log.Entries, e => e.Level == LogLevel.Error && e.Text.Contains("Sign-up is open, but"));
        }

        // Closed on purpose: nothing is missing, so nothing is logged.
        await using var third = new TestApp(database, key, (SelfSignup.EnabledKey, "false"));
        await third.RequestAsync(null, HttpMethod.Get, "/api/auth/config");
        Assert.DoesNotContain(third.Log.Entries, e => e.Text.Contains("Sign-up is open, but"));
    }

    // ── reset links ─────────────────────────────────────────────────────────

    [Fact]
    public async Task AUserNameThatLooksLikeSomeonesAddress_DoesNotKeepTheirResetLinkAway()
    {
        var database = await server.CreateDatabaseAsync();
        var victim = await AddUserAsync(database, "victim", email: "victim@example.test");
        var other = await AddUserAsync(database, "Victim@Example.test", email: "other@example.test");
        await AddUserAsync(database, "self@example.test", email: "self@example.test");
        await AddUserAsync(database, "marker", email: "marker@example.test");
        await using var app = new TestApp(database, TestApp.NewKey(), ("Auth:Throttling:ResetEmailWaitSeconds", "0"));
        app.Services.GetRequiredService<IOptions<AuthThrottleOptions>>().Value.ResetEmailsPerHour = 100;

        async Task<List<string>> RequestAsync(string identifier)
        {
            var already = app.Email.Sent.Count;
            await app.RequestAsync(null, HttpMethod.Post, "/api/auth/forgot-password", new { emailOrUsername = identifier });
            // Requests are handled in order: once the marker's email has arrived, so have the others.
            await app.RequestAsync(null, HttpMethod.Post, "/api/auth/forgot-password", new { emailOrUsername = "marker" });
            for (var i = 0; i < 200 && app.Email.Sent.Skip(already).All(m => m.To != "marker@example.test"); i++) await Task.Delay(25);
            return app.Email.Sent.Skip(already).Where(m => m.To != "marker@example.test").Select(m => m.To).Order().ToList();
        }

        // Each account gets a link for itself, at its own address. Nobody gets a link for another account.
        Assert.Equal(new[] { "other@example.test", "victim@example.test" }, await RequestAsync("victim@example.test"));
        await using var db = PostgresServer.Context(database);
        var hashes = await db.AppUsers.AsNoTracking().Where(u => u.Id == victim.Id || u.Id == other.Id)
            .ToDictionaryAsync(u => u.Id, u => u.PasswordResetTokenHash);
        Assert.NotNull(hashes[victim.Id]);
        Assert.NotNull(hashes[other.Id]);
        Assert.NotEqual(hashes[victim.Id], hashes[other.Id]);
        foreach (var mail in app.Email.Sent.Where(m => m.To != "marker@example.test"))
        {
            var link = PasswordResetLinks.Hash(Uri.UnescapeDataString(Regex.Match(mail.Body, "resetToken=([^\"<&\\s]+)").Groups[1].Value));
            Assert.Equal(mail.To == "victim@example.test" ? hashes[victim.Id] : hashes[other.Id], link);
        }

        // An account that both lookups find gets one email.
        Assert.Equal(new[] { "self@example.test" }, await RequestAsync("Self@example.test"));
        Assert.Equal(new[] { "victim@example.test" }, await RequestAsync("victim"));
    }

    // ── sign-in while the stored password changes format ────────────────────

    [Fact]
    public async Task SignInsAtTheSameTime_ForAPasswordInTheOldFormat_AllSucceed()
    {
        for (var round = 0; round < 4; round++)
        {
            var database = await server.CreateDatabaseAsync();
            var user = await AddUserAsync(database, "longtime.user");
            var oldFormat = Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Password)));
            await using (var db = PostgresServer.Context(database))
                await db.AppUsers.Where(u => u.Id == user.Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.PasswordHash, oldFormat));

            var configuration = new ConfigurationBuilder().AddInMemoryCollection([new("JwtSettings:SecretKey", TestApp.NewKey())]).Build();
            using var start = new Barrier(6);
            var statuses = await Task.WhenAll(Enumerable.Range(0, 6).Select(i => Task.Factory.StartNew(async () =>
            {
                await using var db = PostgresServer.Context(database);
                await db.Database.OpenConnectionAsync();
                start.SignalAndWait(TimeSpan.FromSeconds(30));
                // The last one has the wrong password, and must still be refused.
                IConvertToActionResult result = await new AuthController(db, new JwtTokenService(configuration)).As(Guid.Empty)
                    .Login(new LoginRequest("longtime.user", i == 5 ? "wrong-password" : Password), default);
                return StatusOf(result.Convert());
            }, TaskCreationOptions.LongRunning).Unwrap()));

            Assert.Equal([200, 200, 200, 200, 200, 401], statuses.Order());
            await using var check = PostgresServer.Context(database);
            var stored = await check.AppUsers.AsNoTracking().SingleAsync(u => u.Id == user.Id);
            Assert.StartsWith("PBKDF2$", stored.PasswordHash);
            Assert.True(PasswordHasher.VerifyPassword(Password, stored.PasswordHash, out var needsUpgrade) && !needsUpgrade);
            Assert.Null(stored.SecurityStamp); // nobody was signed out by it
        }
    }

    // ── bank lines and expenses ─────────────────────────────────────────────

    private static BankReconciliationController Bank(SenicBillingDbContext db, Guid tenantId)
    {
        var accounting = new AccountingService(db, new DocumentNumberGeneratorService(db));
        return new BankReconciliationController(db, accounting).As(
            tenantId, services: new ServiceCollection().AddSingleton<IAccountingService>(accounting).BuildServiceProvider());
    }

    [Fact]
    public async Task TwoAutomaticRuns_AtTheSameTime_NeverMatchTwoBankLinesToOneExpense()
    {
        var database = await server.CreateDatabaseAsync();
        var tenantId = await AddTenantAsync(database);
        Guid first = Guid.NewGuid(), second = Guid.NewGuid(), expense = Guid.NewGuid();
        await using (var db = PostgresServer.Context(database))
        {
            db.BankStatementTransactions.AddRange(
                new BankStatementTransaction { Id = first, TenantId = tenantId, TransactionDate = DateTime.UtcNow.AddDays(-2), Description = "Transfer", WithdrawalAmount = 1000m },
                new BankStatementTransaction { Id = second, TenantId = tenantId, TransactionDate = DateTime.UtcNow.AddDays(-1), Description = "Transfer", WithdrawalAmount = 1000m });
            db.ExpenseRecords.Add(new ExpenseRecord
            {
                Id = expense, TenantId = tenantId, VoucherNumber = "PV-1", VendorName = "Vendor", Description = "Rent",
                GrandTotal = 1000m, NetPaidAmount = 1000m, Status = ExpenseStatus.Approved
            });
            await db.SaveChangesAsync();
        }

        // Both runs have chosen their matches and wait for the first bank line. Then they go on.
        await using var holder = PostgresServer.Context(database);
        await using var held = await holder.Database.BeginTransactionAsync();
        await holder.Database.ExecuteSqlAsync($"""SELECT 1 FROM "BankStatementTransactions" WHERE "Id" = {first} FOR UPDATE""");

        var runs = Enumerable.Range(0, 2).Select(_ => Task.Run(async () =>
        {
            await using var db = PostgresServer.Context(database);
            IConvertToActionResult result = await Bank(db, tenantId).AutoReconcile(default);
            return StatusOf(result.Convert());
        })).ToList();

        await using var watcher = PostgresServer.Context(database);
        var waiting = 0;
        for (var i = 0; i < 400 && waiting < 2; i++)
        {
            await Task.Delay(25);
            waiting = await watcher.Database
                .SqlQuery<int>($"""SELECT count(*)::int AS "Value" FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'""")
                .SingleAsync();
        }
        Assert.Equal(2, waiting);
        await held.CommitAsync();
        Assert.Equal(new[] { 200, 200 }, await Task.WhenAll(runs));

        await using var check = PostgresServer.Context(database);
        var lines = await check.BankStatementTransactions.AsNoTracking().OrderBy(t => t.TransactionDate).ToListAsync();
        Assert.Equal([BankMatchStatus.Matched, BankMatchStatus.Unmatched], lines.Select(l => l.MatchStatus));
        Assert.Equal((expense, null), ((Guid?)lines[0].MatchedExpenseId, lines[1].MatchedExpenseId));
        Assert.Equal(ExpenseStatus.Paid, (await check.ExpenseRecords.AsNoTracking().SingleAsync()).Status);

        // By hand, a person may still match a bank line to an expense that is already paid.
        IConvertToActionResult manual = await Bank(check, tenantId).ManualMatch(second, new MatchBankTransactionRequest(ExpenseId: expense), default);
        Assert.Equal(200, StatusOf(manual.Convert()));
    }
}
