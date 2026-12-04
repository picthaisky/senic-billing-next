using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Logging;
using SenicBilling.API.Controllers;
using SenicBilling.API.Controllers.SuperAdmin;
using SenicBilling.API.Services;
using SenicBilling.Application.DTOs;
using SenicBilling.Domain.Entities;
using SenicBilling.Infrastructure.Auth;
using SenicBilling.Infrastructure.Data;
using SenicBilling.Infrastructure.Entitlements;
using SenicBilling.Tests.TestSupport;
using static SenicBilling.Tests.TestSupport.SecurityTestHelpers;

namespace SenicBilling.Tests;

/// <summary>Roles, impersonation, the JWT key and the seeded administrator.</summary>
public class SecurityReleaseAccessTests
{
    private static readonly Guid Owner = PlatformTenant.OwnerTenantId;

    private static IConfigurationRoot Config(string? key = null) =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["JwtSettings:SecretKey"] = key ?? Convert.ToBase64String(RandomNumberGenerator.GetBytes(48)),
            ["JwtSettings:ExpiryMinutes"] = "480"
        }).Build();

    private static AppUser NewUser(Guid tenantId, string username, string role, string password = "a-test-password") => new()
    {
        Id = Guid.NewGuid(),
        TenantId = tenantId,
        Username = username,
        DisplayName = username,
        PasswordHash = PasswordHasher.HashPassword(password),
        Role = role,
        IsActive = true
    };

    // ── the role rule ───────────────────────────────────────────────────────

    [Theory]
    [InlineData("SuperAdmin")]
    [InlineData("SystemAdmin")]
    [InlineData(" superadmin ")]
    [InlineData("SYSTEMADMIN\t")]
    public void ReservedRoles_MayOnlyBeAssigned_InTheOwnerTenant_ByAPlatformAdmin(string role)
    {
        var tenant = Guid.NewGuid();
        Assert.True(PlatformRoles.IsReserved(role));
        Assert.False(PlatformRoles.MayAssign(Principal(tenant, "Admin"), tenant, role));
        Assert.False(PlatformRoles.MayAssign(Principal(tenant, "SuperAdmin"), tenant, role));
        Assert.False(PlatformRoles.MayAssign(Principal(Owner, "SuperAdmin"), tenant, role)); // not even by a platform admin
        Assert.False(PlatformRoles.MayAssign(Principal(Owner, "Manager"), Owner, role));
        Assert.False(PlatformRoles.MayAssign(Principal(Owner, "Admin", impersonated: true), Owner, role));
        Assert.True(PlatformRoles.MayAssign(Principal(Owner, "Admin"), Owner, role));
        Assert.False(PlatformRoles.MayHold(role, tenant));
        Assert.True(PlatformRoles.MayHold(role, Owner));
    }

    [Fact]
    public void PlatformAdmin_NeedsTheRoleAndTheOwnerTenant()
    {
        var tenant = Guid.NewGuid();
        foreach (var role in new[] { "Admin", "SystemAdmin", "SuperAdmin" })
        {
            Assert.True(PlatformRoles.IsPlatformAdmin(Principal(Owner, role)));
            Assert.True(PlatformRoles.GrantsPlatformAdmin(role, Owner));
            Assert.False(PlatformRoles.IsPlatformAdmin(Principal(tenant, role)));
            Assert.False(PlatformRoles.GrantsPlatformAdmin(role, tenant));
            Assert.False(PlatformRoles.IsPlatformAdmin(Principal(Owner, role, impersonated: true)));
        }
        Assert.False(PlatformRoles.IsPlatformAdmin(Principal(Owner, "Manager")));
        Assert.False(PlatformRoles.IsPlatformAdmin(new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Role, "SuperAdmin")], "Test"))));
    }

    [Fact]
    public void ValidatedToken_LosesReservedRoles_OutsideTheOwnerTenant()
    {
        foreach (var role in new[] { "SuperAdmin", "SystemAdmin" })
        {
            var misplaced = Principal(Guid.NewGuid(), role);
            Assert.Null(PlatformRoles.EffectiveRole(misplaced));
            Assert.True(PlatformRoles.ApplyToValidatedToken(misplaced));
            Assert.False(misplaced.IsInRole(role));
            Assert.Null(misplaced.FindFirst(ClaimTypes.Role));

            var owner = Principal(Owner, role);
            Assert.True(PlatformRoles.ApplyToValidatedToken(owner));
            Assert.True(owner.IsInRole(role));
            Assert.Equal(role, PlatformRoles.EffectiveRole(owner));
        }

        var tenantAdmin = Principal(Guid.NewGuid(), "Admin", impersonated: true);
        Assert.True(PlatformRoles.ApplyToValidatedToken(tenantAdmin));
        Assert.True(tenantAdmin.IsInRole("Admin"));

        Assert.False(PlatformRoles.ApplyToValidatedToken(Principal(Owner, "Admin", impersonated: true)));
    }

    [Fact]
    public async Task PermissionHandler_TreatsAReservedRoleAsAllPowerful_OnlyInTheOwnerTenant()
    {
        var tenant = Guid.NewGuid();
        var databaseName = Guid.NewGuid().ToString();
        await using var services = new ServiceCollection()
            .AddDbContext<SenicBillingDbContext>(o => o.UseInMemoryDatabase(databaseName))
            .BuildServiceProvider();
        using (var scope = services.CreateScope())
        {
            // Even stored permissions for the reserved name give nothing.
            var db = scope.ServiceProvider.GetRequiredService<SenicBillingDbContext>();
            var permission = new Permission { Id = Guid.NewGuid(), Name = "documents.delete", Description = "x", Category = "x" };
            db.Add(permission);
            db.Add(new RolePermission { Id = Guid.NewGuid(), TenantId = tenant, RoleName = "SuperAdmin", PermissionId = permission.Id });
            await db.SaveChangesAsync();
        }

        async Task<bool> Allowed(ClaimsPrincipal user)
        {
            var requirement = new PermissionRequirement("documents.delete");
            var context = new AuthorizationHandlerContext([requirement], user, null);
            await new PermissionAuthorizationHandler(services).HandleAsync(context);
            return context.HasSucceeded;
        }

        Assert.False(await Allowed(Principal(tenant, "SuperAdmin")));
        Assert.False(await Allowed(Principal(tenant, "SystemAdmin")));
        Assert.True(await Allowed(Principal(tenant, "Admin")));
        Assert.True(await Allowed(Principal(Owner, "SuperAdmin")));
    }

    [Fact]
    public void RegisterEndpoint_IsGone()
    {
        var routes = typeof(AuthController).GetMethods()
            .SelectMany(m => m.GetCustomAttributes(typeof(HttpPostAttribute), false).Cast<HttpPostAttribute>())
            .Select(a => a.Template);
        Assert.DoesNotContain("register", routes);
    }

    [Theory]
    [InlineData("SuperAdmin")]
    [InlineData(" systemadmin ")]
    public async Task EveryUserAndRoleEndpoint_RefusesAReservedRole_OutsideTheOwnerTenant(string role)
    {
        // Reserved roles may be assigned only in the platform-owner tenant.
        await using var db = InMemory();
        var tenant = Guid.NewGuid();
        db.Tenants.Add(new Tenant { Id = tenant, CompanyName = "Shop" });
        var staff = NewUser(tenant, "staff", "User");
        db.AppUsers.Add(staff);
        await db.SaveChangesAsync();

        foreach (var callerRole in new[] { "Admin", "SuperAdmin" })
        {
            var admin = new AdminUsersController(db).As(tenant, callerRole);
            var users = new TenantUsersController(db).As(tenant, callerRole);
            var roles = new AdminRolesController(db).As(tenant, callerRole);

            Assert.IsType<ForbidResult>((await admin.CreateUser(new CreateUserRequest("new1", null, null, "secret-123", role), default)).Result);
            Assert.IsType<ForbidResult>((await admin.UpdateUser(staff.Id, new UpdateUserRequest(null, null, null, role), default)).Result);
            Assert.IsType<ForbidResult>(await users.InviteUser(new RegisterRequest("new2", "secret-123", "New", null, role), default));
            Assert.IsType<ForbidResult>(await users.UpdateRole(staff.Id, new UpdateRoleRequest { Role = role }, default));
            Assert.IsType<ForbidResult>((await roles.SaveRolePermissions(new SaveRolePermissionsRequest(role, [Guid.NewGuid()]), default)).Result);
        }

        Assert.Equal("User", (await db.AppUsers.AsNoTracking().SingleAsync()).Role);
        Assert.Empty(db.RolePermissions);
    }

    [Fact]
    public async Task OwnerTenantAdmin_CanStillAssignAReservedRole_AndItIsStoredTrimmed()
    {
        await using var db = InMemory();
        db.Tenants.Add(new Tenant { Id = Owner, CompanyName = "Owner" });
        var staff = NewUser(Owner, "staff", "User");
        db.AppUsers.Add(staff);
        await db.SaveChangesAsync();

        Assert.IsType<OkObjectResult>(
            await new TenantUsersController(db).As(Owner).UpdateRole(staff.Id, new UpdateRoleRequest { Role = " SystemAdmin " }, default));
        Assert.Equal("SystemAdmin", (await db.AppUsers.AsNoTracking().SingleAsync()).Role);
    }

    [Fact]
    public async Task Onboarding_NeverCreatesOrJoinsTheOwnerTenant()
    {
        await using var db = InMemory();
        var result = await TenantOnboardingHelper.ProvisionTenantAsync(
            db, null, "Shop", null, null, null, null, null, "new.owner", "secret-123", null, null,
            "test", "Test", null, tenantId: Owner);

        Assert.False(result.Success);
        Assert.Empty(db.Tenants);
        Assert.Empty(db.AppUsers);
    }

    [Fact]
    public void EveryFileThatWritesAUserOrARole_UsesTheSharedRule()
    {
        // Seeders included. A new write path must go through PlatformRoles as well.
        var source = Path.Combine(RepositoryRoot(), "backend", "src");
        var writers = Directory.EnumerateFiles(source, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Split(Path.DirectorySeparatorChar).Any(p => p is "bin" or "obj" or "Migrations"))
            .Select(f => (File: Path.GetFileName(f), Text: File.ReadAllText(f)))
            .Where(f => f.Text.Contains("new AppUser") || f.Text.Contains("new RolePermission") || f.Text.Contains("user.Role ="))
            .ToList();

        Assert.Equal(
            ["AdminRolesController.cs", "AdminUsersController.cs", "SenicBillingDbContext.cs", "TenantOnboardingHelper.cs", "TenantUsersController.cs"],
            writers.Select(w => w.File).Order(StringComparer.Ordinal));
        Assert.All(
            writers.Where(w => w.File != "SenicBillingDbContext.cs"),
            w => Assert.Contains("PlatformRoles.", w.Text));

        // The seed data in the model: checked by value.
        using var db = PostgresServer.Context("Host=unused");
        var model = ((Microsoft.EntityFrameworkCore.Infrastructure.IInfrastructure<IServiceProvider>)db).Instance
            .GetRequiredService<Microsoft.EntityFrameworkCore.Metadata.IDesignTimeModel>().Model;
        var seededUser = Assert.Single(model.FindEntityType(typeof(AppUser))!.GetSeedData());
        Assert.True(PlatformRoles.MayHold((string)seededUser["Role"]!, (Guid)seededUser["TenantId"]!));
        Assert.All(model.FindEntityType(typeof(RolePermission))!.GetSeedData(),
            r => Assert.True(PlatformRoles.MayHold((string)r["RoleName"]!, (Guid)r["TenantId"]!)));

        // The login rule recognises exactly the account and the hash that the seed data contains.
        Assert.Equal(SeededOwnerAdmin.UserId, seededUser["Id"]);
        Assert.DoesNotContain("AddSingleton(new SeededOwnerAdmin", File.ReadAllText(Path.Combine(source, "SenicBilling.API", "Program.cs")));
        Assert.Equal(SeededOwnerAdmin.SeedPasswordHash, seededUser["PasswordHash"]);
    }

    // ── login and impersonation ─────────────────────────────────────────────

    [Fact]
    public async Task Login_SkipsTheSuspensionCheck_OnlyForAdminsOfTheOwnerTenant()
    {
        await using var db = InMemory();
        var tenant = Guid.NewGuid();
        db.Tenants.AddRange(
            new Tenant { Id = Owner, CompanyName = "Owner", IsActive = false, SubscriptionStatus = "Suspended" },
            new Tenant { Id = tenant, CompanyName = "Shop", IsActive = false, SubscriptionStatus = "Suspended" });
        db.AppUsers.AddRange(
            NewUser(Owner, "owner.admin", "Admin"), NewUser(Owner, "owner.super", "SuperAdmin"), NewUser(Owner, "owner.staff", "User"),
            NewUser(tenant, "shop.super", "SuperAdmin"), NewUser(tenant, "shop.system", "SystemAdmin"));
        await db.SaveChangesAsync();

        async Task<int> Login(string username) => StatusOf(
            (await new AuthController(db, new JwtTokenService(Config())).Login(new LoginRequest(username, "a-test-password"), default)).Result!);

        Assert.Equal(200, await Login("owner.admin"));
        Assert.Equal(200, await Login("owner.super"));
        Assert.Equal(403, await Login("owner.staff"));
        Assert.Equal(403, await Login("shop.super"));
        Assert.Equal(403, await Login("shop.system"));
    }

    [Fact]
    public async Task Impersonation_RefusesTheOwnerTenant_AndRecordsTheAttempt()
    {
        await using var db = InMemory();
        db.Tenants.Add(new Tenant { Id = Owner, CompanyName = "Owner", IsActive = true, SubscriptionStatus = "Active" });
        db.AppUsers.Add(NewUser(Owner, "owner.admin", "Admin"));
        await db.SaveChangesAsync();
        var jwt = new JwtTokenService(Config());

        var refused = await new SaTenantsController(db, jwt).As(Owner, "SuperAdmin").ImpersonateTenant(Owner, default);
        Assert.Equal(403, StatusOf(refused));
        Assert.DoesNotContain("Token", Body(refused).ToString(), StringComparison.OrdinalIgnoreCase);

        var audit = await db.AuditLogs.SingleAsync();
        Assert.Equal(("ImpersonateRefused", "tester", Owner), (audit.Action, audit.Username, audit.TenantId));

        // The shared helper refuses as well, whoever calls it.
        Assert.Null(await TenantImpersonationHelper.IssueAsync(db, jwt, await db.Tenants.SingleAsync(), "operator"));
    }

    [Fact]
    public async Task Impersonation_IsRecorded_AndNeverPicksAReservedRole()
    {
        await using var db = InMemory();
        var mixed = new Tenant { Id = Guid.NewGuid(), CompanyName = "Mixed" };
        var reservedOnly = new Tenant { Id = Guid.NewGuid(), CompanyName = "Reserved only" };
        db.Tenants.AddRange(mixed, reservedOnly);
        db.AppUsers.AddRange(
            NewUser(mixed.Id, "mixed.super", "SuperAdmin"), NewUser(mixed.Id, "mixed.staff", "User"),
            NewUser(reservedOnly.Id, "only.system", " systemadmin "));
        await db.SaveChangesAsync();
        var controller = new SaTenantsController(db, new JwtTokenService(Config())).As(Owner, "SuperAdmin");

        var issued = Body(await controller.ImpersonateTenant(mixed.Id, default));
        Assert.Equal("mixed.staff", issued.GetProperty("data").GetProperty("Username").GetString());
        Assert.Equal(404, StatusOf(await controller.ImpersonateTenant(reservedOnly.Id, default)));

        var audit = await db.AuditLogs.SingleAsync();
        Assert.Equal(("Impersonate", mixed.Id), (audit.Action, audit.TenantId));
    }

    // ── the JWT key ─────────────────────────────────────────────────────────

    private const string PublishedTestKey = "a-key-that-this-test-treats-as-published-0123456789";

    private static bool IsPublishedTestHash(string hash) =>
        hash == Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(PublishedTestKey)));

    [Theory]
    [InlineData(null, JwtKeyProblem.Missing)]
    [InlineData("", JwtKeyProblem.Missing)]
    [InlineData("   ", JwtKeyProblem.Missing)]
    [InlineData("only-31-bytes-long-0123456789ab", JwtKeyProblem.TooShort)]
    [InlineData(PublishedTestKey, JwtKeyProblem.Published)]
    [InlineData(" \"" + PublishedTestKey + "\"\r\n", JwtKeyProblem.Published)]
    [InlineData("exactly-32-bytes-long-0123456789", JwtKeyProblem.None)]
    public void JwtKey_OutsideDevelopment_IsReplaced_UnlessItIsUsable(string? key, JwtKeyProblem expected)
    {
        var configuration = new ConfigurationManager();
        configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["JwtSettings:SecretKey"] = key });

        Assert.Equal(expected, JwtSigningKey.EnsureUsable(configuration, isDevelopment: false, IsPublishedTestHash));

        var used = configuration["JwtSettings:SecretKey"];
        if (expected == JwtKeyProblem.None)
        {
            Assert.Equal(key, used);
            return;
        }

        Assert.NotEqual(key, used);
        Assert.Equal(JwtKeyProblem.None, JwtSigningKey.Check(used, IsPublishedTestHash));
        // Signing reads the same setting, so a token can be made with the replacement.
        Assert.NotEmpty(new JwtTokenService(configuration).GenerateToken(NewUser(Guid.NewGuid(), "u", "User"), "T"));

        var second = new ConfigurationManager();
        second.AddInMemoryCollection(new Dictionary<string, string?> { ["JwtSettings:SecretKey"] = key });
        JwtSigningKey.EnsureUsable(second, isDevelopment: false, IsPublishedTestHash);
        Assert.NotEqual(used, second["JwtSettings:SecretKey"]); // random for each process
    }

    [Fact]
    public void JwtKey_InDevelopment_NeedsNoSetting_AndKeepsALongEnoughOne()
    {
        foreach (var (key, kept) in new[] { (PublishedTestKey, true), ("short", false), ("", false) })
        {
            var configuration = new ConfigurationManager();
            configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["JwtSettings:SecretKey"] = key });
            JwtSigningKey.EnsureUsable(configuration, isDevelopment: true, IsPublishedTestHash);
            Assert.Equal(kept, configuration["JwtSettings:SecretKey"] == key);
            Assert.True(Encoding.UTF8.GetByteCount(configuration["JwtSettings:SecretKey"]!) >= JwtSigningKey.MinimumBytes);
        }
    }

    [Fact]
    public void JwtKey_IsInNoSettingsFile_AndTheTemplatePlaceholderIsRefused()
    {
        var root = RepositoryRoot();
        var api = Path.Combine(root, "backend", "src", "SenicBilling.API");
        foreach (var file in new[] { "appsettings.json", "appsettings.Production.json", "appsettings.Development.json" })
        {
            using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(api, file)));
            Assert.Equal(string.Empty, json.RootElement.GetProperty("JwtSettings").GetProperty("SecretKey").GetString());
        }
        Assert.Contains("var secretKey = jwtSettings[\"SecretKey\"]!;", File.ReadAllText(Path.Combine(api, "Program.cs")));

        var placeholder = File.ReadLines(Path.Combine(root, "deploy", "stack.env.example"))
            .Single(l => l.StartsWith("JWT_SECRET=", StringComparison.Ordinal))["JWT_SECRET=".Length..];
        Assert.NotEqual(JwtKeyProblem.None, JwtSigningKey.Check(placeholder));
    }

    // ── the seeded administrator ────────────────────────────────────────────

    private const string PrivatePassword = "a-private-password-1";

    /// <summary>
    /// The tests never contain the real initial password: they make their own one and use its
    /// hash. That the real rule uses the real hash is checked against the seed data above.
    /// </summary>
    private static readonly string Initial = "initial-" + Guid.NewGuid().ToString("N");
    private static readonly string InitialHash = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(Initial)));
    private static readonly SeededOwnerAdmin Rule = new(InitialHash);

    [Fact]
    public void SeededAdmin_OnlyTheInitialPassword_OnlyThatUser_OnlyOutsideDevelopment()
    {
        foreach (var rule in new[] { Rule, SeededOwnerAdmin.Default })
        {
            Assert.False(rule.IsInitialPassword(null));
            Assert.False(rule.IsInitialPassword(string.Empty));
            Assert.False(rule.IsInitialPassword(PrivatePassword));
            Assert.False(rule.IsInitialPassword(SeededOwnerAdmin.SeedPasswordHash)); // the hash is not a password
            Assert.False(rule.IsRefusedPassword(SeededOwnerAdmin.UserId, PrivatePassword, isDevelopment: false));
        }

        Assert.True(Rule.IsInitialPassword(Initial));
        Assert.True(Rule.IsRefusedPassword(SeededOwnerAdmin.UserId, Initial, isDevelopment: false));
        Assert.False(Rule.IsRefusedPassword(SeededOwnerAdmin.UserId, Initial, isDevelopment: true));
        Assert.False(Rule.IsRefusedPassword(Guid.NewGuid(), Initial, isDevelopment: false));
    }

    [Theory]
    [InlineData(true)]  // the stored hash still has the old format
    [InlineData(false)] // a sign-in upgraded the stored hash; the password is the same
    public async Task Login_RefusesTheInitialPassword_InBothStoredFormats_ForThatUserOnly(bool oldFormat)
    {
        var initial = Initial;
        await using var db = InMemory();
        var tenant = Guid.NewGuid();
        db.Tenants.AddRange(
            new Tenant { Id = Owner, CompanyName = "Owner", IsActive = true, SubscriptionStatus = "Active" },
            new Tenant { Id = tenant, CompanyName = "Shop", IsActive = true, SubscriptionStatus = "Active" });
        var seeded = NewUser(Owner, "admin", "Admin");
        seeded.Id = SeededOwnerAdmin.UserId;
        seeded.PasswordHash = oldFormat ? InitialHash : PasswordHasher.HashPassword(initial);
        db.AppUsers.AddRange(seeded, NewUser(Owner, "second", "Admin", initial), NewUser(tenant, "shop", "Admin", initial));
        await db.SaveChangesAsync();
        var storedHash = seeded.PasswordHash;

        async Task<IActionResult> Login(string username, string password, string? environment = "Production") =>
            (await new AuthController(db, new JwtTokenService(Config()), null, null, null,
                    environment is null ? null : new HostingEnvironment { EnvironmentName = environment })
                .As(tenant, services: WithTestRule())
                .Login(new LoginRequest(username, password), default)).Result!;

        var refused = await Login("admin", initial);
        var wrong = await Login("admin", "definitely-not-it");
        Assert.Equal(401, StatusOf(refused));
        Assert.Equal(Body(wrong).ToString(), Body(refused).ToString()); // the same answer as a wrong password
        Assert.Equal(401, StatusOf(await Login("admin", initial, "Staging")));
        Assert.Equal(401, StatusOf(await Login("admin", initial, environment: null)));

        var after = await db.AppUsers.AsNoTracking().SingleAsync(u => u.Id == SeededOwnerAdmin.UserId);
        Assert.Equal(storedHash, after.PasswordHash); // a refused sign-in does not upgrade the hash
        Assert.Null(after.LastLoginAt);

        // Nobody else is affected, and a changed password works.
        Assert.Equal(200, StatusOf(await Login("second", initial)));
        Assert.Equal(200, StatusOf(await Login("shop", initial)));
        (await db.AppUsers.SingleAsync(u => u.Id == SeededOwnerAdmin.UserId)).PasswordHash = PasswordHasher.HashPassword(PrivatePassword);
        await db.SaveChangesAsync();
        Assert.Equal(200, StatusOf(await Login("admin", PrivatePassword)));
        Assert.Equal(401, StatusOf(await Login("admin", initial)));
    }

    [Fact]
    public async Task Login_InDevelopment_StillAcceptsTheInitialPassword()
    {
        await using var db = InMemory();
        db.Tenants.Add(new Tenant { Id = Owner, CompanyName = "Owner", IsActive = true, SubscriptionStatus = "Active" });
        var seeded = NewUser(Owner, "admin", "Admin");
        seeded.Id = SeededOwnerAdmin.UserId;
        seeded.PasswordHash = InitialHash;
        db.AppUsers.Add(seeded);
        await db.SaveChangesAsync();

        var result = await new AuthController(db, new JwtTokenService(Config()), null, null, null,
                new HostingEnvironment { EnvironmentName = "Development" })
            .As(Owner, services: WithTestRule())
            .Login(new LoginRequest("admin", Initial), default);
        Assert.Equal(200, StatusOf(result.Result!));
    }

    [Fact]
    public async Task Bootstrap_RefusesABadValue_AndLogsNoValue()
    {
        await using var db = InMemory();
        var seeded = NewUser(Owner, "admin", "Admin");
        seeded.Id = SeededOwnerAdmin.UserId;
        seeded.PasswordHash = InitialHash;
        db.AppUsers.Add(seeded);
        await db.SaveChangesAsync();

        foreach (var value in new[] { null, "", "only-11-chr", "           x", Initial, " " + Initial + "      " })
        {
            var log = new LogRecorder();
            Assert.False(await Rule.ApplyBootstrapAsync(db, value, isDevelopment: false, log));
            Assert.Contains(log.Entries, e => e.Level == LogLevel.Critical);
            if (!string.IsNullOrWhiteSpace(value))
                Assert.DoesNotContain(log.Entries, e => e.Text.Contains(value.Trim()));
            Assert.Equal(InitialHash, (await db.AppUsers.AsNoTracking().SingleAsync()).PasswordHash);
        }
        Assert.Empty(db.AuditLogs);
    }

    private static IServiceProvider WithTestRule() =>
        new ServiceCollection().AddSingleton(Rule).BuildServiceProvider();

    internal static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "deploy", "stack.env.example")))
            directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("The repository root was not found.");
    }
}
