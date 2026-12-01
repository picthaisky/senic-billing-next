using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SenicBilling.API.Controllers;
using SenicBilling.API.Extensions;
using SenicBilling.API.PlatformIntegration;
using SenicBilling.Application.DTOs;
using SenicBilling.Domain.Entities;
using SenicBilling.Domain.Enums;
using SenicBilling.Infrastructure.Auth;
using SenicBilling.Infrastructure.Data;
using SenicBilling.Infrastructure.Entitlements;

namespace SenicBilling.Tests;

/// <summary>
/// senic-tenants-platform integration: the access checks of docs/integration-security.md,
/// the integration API of contracts/product-integration.v1.yaml, the entitlement service in
/// legacy and snapshot mode, and the demo-login lock.
/// </summary>
public partial class PlatformIntegrationTests
{
    private const string ServiceKey = "k3y-for-tests-0123456789-abcdefghijklmnop";
    private const int InternalPort = 8081;
    private const int PublicPort = 8080;
    private static readonly IPAddress PlatformAddress = IPAddress.Parse("172.30.0.10");
    private static readonly Guid OwnerTenantId = PlatformTenant.OwnerTenantId;

    // ── helpers ─────────────────────────────────────────────────────────────

    private static string Sha256Hex(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static SenicBillingDbContext CreateDb(string? name = null) =>
        new(new DbContextOptionsBuilder<SenicBillingDbContext>()
            .UseInMemoryDatabase(name ?? Guid.NewGuid().ToString())
            .Options);

    private static IConfiguration CreateConfiguration(params (string Key, string? Value)[] extra)
    {
        var values = new Dictionary<string, string?>
        {
            ["JwtSettings:SecretKey"] = "SenicBillingNext-SuperSecret-TestKey-AtLeast32Chars!",
            ["JwtSettings:Issuer"] = "SenicBillingNext",
            ["JwtSettings:Audience"] = "SenicBillingNextClient",
            ["JwtSettings:ExpiryMinutes"] = "480",
            ["App:FrontendBaseUrl"] = "https://app.example.test/"
        };
        foreach (var (key, value) in extra) values[key] = value;
        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }

    private static PlatformIntegrationOptions ConfiguredOptions(bool enforce = false) => new()
    {
        InternalPort = InternalPort,
        AllowedNetworks = ["172.30.0.10/32"],
        KeyHashes = [Sha256Hex(ServiceKey)],
        EnforceEntitlements = enforce
    };

    private static EntitlementService Service(SenicBillingDbContext db, bool enforce, DateTime? now = null) =>
        new(db, Options.Create(new PlatformIntegrationOptions { EnforceEntitlements = enforce }),
            now is null ? null : new FixedClock(now.Value));

    private sealed class FixedClock(DateTime utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(DateTime.SpecifyKind(utcNow, DateTimeKind.Utc));
    }

    private static PlatformIntegrationController CreateController(
        SenicBillingDbContext db, string actor = "ops@senic.example", bool enforce = false)
    {
        var configuration = CreateConfiguration();
        var options = Options.Create(ConfiguredOptions(enforce));
        var controller = new PlatformIntegrationController(
            db, new JwtTokenService(configuration), new EntitlementService(db, options), options, configuration);

        var http = new DefaultHttpContext();
        http.Items[PlatformAccessMiddleware.AuthorizedItemKey] = true;
        http.Items[PlatformAccessMiddleware.ActorItemKey] = actor;
        http.Items[PlatformAccessMiddleware.CorrelationItemKey] = "corr-1";
        controller.ControllerContext = new ControllerContext { HttpContext = http };
        return controller;
    }

    private static TenantUpsertDto NewTenantBody(string username = "owner.acme", string name = "Acme Co., Ltd.") => new()
    {
        Name = name,
        TaxId = "0105561234567",
        Email = "hello@acme.example",
        Phone = "02-000-0000",
        Address = "1 Main Road",
        Owner = new TenantOwnerDto
        {
            Username = username,
            Email = "owner@acme.example",
            DisplayName = "Acme Owner",
            Password = "S3cret-pass"
        }
    };

    private static EntitlementDto EntitlementBody(
        long version,
        string status = "Active",
        Dictionary<string, long>? limits = null,
        DateTime? blockAfter = null) => new()
    {
        Version = version,
        Status = status,
        PlanCode = "pro",
        PlanName = "Pro",
        ValidUntil = new DateTime(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc),
        BlockAfter = blockAfter,
        Limits = limits ?? new Dictionary<string, long> { ["max_users"] = 5, ["max_documents_per_month"] = 300 },
        Features = [],
        IssuedAt = new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc)
    };

    private static T OkValue<T>(IActionResult result, int expectedStatus = StatusCodes.Status200OK)
    {
        var objectResult = Assert.IsAssignableFrom<ObjectResult>(result);
        Assert.Equal(expectedStatus, objectResult.StatusCode ?? StatusCodes.Status200OK);
        return Assert.IsType<T>(objectResult.Value);
    }

    private static void AssertProblem(IActionResult result, int status, string code)
    {
        var objectResult = Assert.IsType<ObjectResult>(result);
        Assert.Equal(status, objectResult.StatusCode);
        var problem = Assert.IsType<ProblemDetails>(objectResult.Value);
        Assert.Equal(status, problem.Status);
        Assert.Equal(code, problem.Extensions["code"]);
        Assert.Contains("application/problem+json", objectResult.ContentTypes);
    }

    private static async Task<Guid> SeedTenantAsync(
        SenicBillingDbContext db,
        Guid? id = null,
        bool isActive = true,
        string status = "Active",
        int? maxUsers = null,
        int? maxDocuments = null,
        string username = "boss")
    {
        var tenantId = id ?? Guid.NewGuid();
        SubscriptionPlan? plan = null;
        if (maxUsers.HasValue || maxDocuments.HasValue)
        {
            plan = new SubscriptionPlan
            {
                Id = Guid.NewGuid(),
                Name = "Legacy Plan",
                MaxUsers = maxUsers ?? -1,
                MaxDocumentsPerMonth = maxDocuments ?? -1
            };
            db.SubscriptionPlans.Add(plan);
        }

        db.Tenants.Add(new Tenant
        {
            Id = tenantId,
            CompanyName = $"Tenant {tenantId:N}"[..20],
            IsActive = isActive,
            SubscriptionStatus = status,
            CurrentPlanId = plan?.Id,
            CreatedAt = DateTime.UtcNow
        });
        db.AppUsers.Add(new AppUser
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            Username = username,
            DisplayName = "Boss",
            PasswordHash = PasswordHasher.HashPassword("pass-1234"),
            Role = "Admin",
            IsActive = true
        });
        await db.SaveChangesAsync();
        return tenantId;
    }

    private static void AddDocuments(SenicBillingDbContext db, Guid tenantId, int count, DateTime createdAt, DocumentStatus status = DocumentStatus.Draft)
    {
        for (var i = 0; i < count; i++)
        {
            db.DocumentHeaders.Add(new DocumentHeader
            {
                Id = Guid.NewGuid(),
                TenantId = tenantId,
                DocumentNumber = $"D-{Guid.NewGuid():N}"[..12],
                DocumentType = DocumentType.Quotation,
                Status = status,
                CreatedAt = createdAt
            });
        }
    }

    // ── the four access checks ──────────────────────────────────────────────

    private sealed record MiddlewareRun(int StatusCode, bool ReachedApp, HttpContext Context);

    private static async Task<MiddlewareRun> RunMiddlewareAsync(
        PlatformIntegrationOptions options,
        int localPort,
        IPAddress? remote,
        string path,
        string? key = null,
        Action<HttpContext>? configure = null)
    {
        var reached = false;
        var middleware = new PlatformAccessMiddleware(
            _ =>
            {
                reached = true;
                return Task.CompletedTask;
            },
            new PlatformAccessPolicy(options),
            NullLogger<PlatformAccessMiddleware>.Instance);

        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();
        context.Connection.LocalPort = localPort;
        context.Connection.RemoteIpAddress = remote;
        context.Request.Path = path;
        if (key is not null) context.Request.Headers[PlatformAccessPolicy.KeyHeader] = key;
        configure?.Invoke(context);

        await middleware.InvokeAsync(context);
        return new MiddlewareRun(context.Response.StatusCode, reached, context);
    }

    private const string CapabilitiesPath = "/internal/platform/v1/capabilities";

    [Fact]
    public async Task Access_Check2_IntegrationPathOnPublicPort_Is404_EvenWithValidKeyAndAddress()
    {
        var run = await RunMiddlewareAsync(ConfiguredOptions(), PublicPort, PlatformAddress, CapabilitiesPath, ServiceKey);

        Assert.Equal(404, run.StatusCode);
        Assert.False(run.ReachedApp);
        Assert.Equal(0, run.Context.Response.Body.Length); // same as a path that does not exist
    }

    [Theory]
    [InlineData("172.30.0.11")]
    [InlineData("10.0.0.5")]
    [InlineData("::1")]
    public async Task Access_Check3_AddressOutsideAllowList_Is404_EvenWithValidKey(string remote)
    {
        var run = await RunMiddlewareAsync(ConfiguredOptions(), InternalPort, IPAddress.Parse(remote), CapabilitiesPath, ServiceKey);

        Assert.Equal(404, run.StatusCode);
        Assert.False(run.ReachedApp);
    }

    [Fact]
    public async Task Access_Check3_UsesRealPeer_NeverXForwardedFor_AndEmptyListAllowsNobody()
    {
        var spoofed = await RunMiddlewareAsync(
            ConfiguredOptions(), InternalPort, IPAddress.Parse("10.9.9.9"), CapabilitiesPath, ServiceKey,
            ctx => ctx.Request.Headers["X-Forwarded-For"] = PlatformAddress.ToString());
        Assert.Equal(404, spoofed.StatusCode);

        var noList = ConfiguredOptions();
        noList.AllowedNetworks = [];
        var nobody = await RunMiddlewareAsync(noList, InternalPort, PlatformAddress, CapabilitiesPath, ServiceKey);
        Assert.Equal(404, nobody.StatusCode);

        var noPeer = await RunMiddlewareAsync(ConfiguredOptions(), InternalPort, null, CapabilitiesPath, ServiceKey);
        Assert.Equal(404, noPeer.StatusCode);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("wrong-key")]
    public async Task Access_Check4_MissingOrWrongKey_Is401(string? key)
    {
        var run = await RunMiddlewareAsync(ConfiguredOptions(), InternalPort, PlatformAddress, CapabilitiesPath, key);

        Assert.Equal(401, run.StatusCode);
        Assert.False(run.ReachedApp);
        Assert.Equal("application/problem+json", run.Context.Response.ContentType);
    }

    [Fact]
    public async Task Access_HashIsNotAcceptedAsKey()
    {
        // A leaked product configuration (the hash) must not open the API.
        var run = await RunMiddlewareAsync(ConfiguredOptions(), InternalPort, PlatformAddress, CapabilitiesPath, Sha256Hex(ServiceKey));
        Assert.Equal(401, run.StatusCode);
    }

    [Fact]
    public async Task Access_AllChecksPass_ReachesTheApi_AndRecordsActorAndCorrelation()
    {
        var run = await RunMiddlewareAsync(
            ConfiguredOptions(), InternalPort, PlatformAddress, CapabilitiesPath, ServiceKey,
            ctx =>
            {
                ctx.Request.Headers[PlatformAccessPolicy.ActorHeader] = "ops@senic.example";
                ctx.Request.Headers[PlatformAccessPolicy.CorrelationHeader] = "corr-42";
            });

        Assert.True(run.ReachedApp);
        Assert.Equal(true, run.Context.Items[PlatformAccessMiddleware.AuthorizedItemKey]);
        Assert.Equal("ops@senic.example", run.Context.Items[PlatformAccessMiddleware.ActorItemKey]);
        Assert.Equal("corr-42", run.Context.Items[PlatformAccessMiddleware.CorrelationItemKey]);
        Assert.Equal("corr-42", run.Context.Response.Headers[PlatformAccessPolicy.CorrelationHeader].ToString());

        var noActor = await RunMiddlewareAsync(ConfiguredOptions(), InternalPort, PlatformAddress, CapabilitiesPath, ServiceKey);
        Assert.Equal("system", noActor.Context.Items[PlatformAccessMiddleware.ActorItemKey]);
    }

    [Fact]
    public async Task Access_NoKeyHashConfigured_IntegrationIsOff_404()
    {
        var off = ConfiguredOptions();
        off.KeyHashes = [];
        Assert.Equal(404, (await RunMiddlewareAsync(off, InternalPort, PlatformAddress, CapabilitiesPath, ServiceKey)).StatusCode);

        // The shipped defaults: nothing configured at all.
        var defaults = new PlatformIntegrationOptions();
        Assert.False(defaults.EnforceEntitlements);
        Assert.Equal(8081, defaults.InternalPort);
        var run = await RunMiddlewareAsync(defaults, InternalPort, PlatformAddress, CapabilitiesPath, ServiceKey);
        Assert.Equal(404, run.StatusCode);

        // A hash that cannot be a SHA-256 hex digest is not a key.
        var garbage = ConfiguredOptions();
        garbage.KeyHashes = ["not-a-hash", ""];
        Assert.Equal(404, (await RunMiddlewareAsync(garbage, InternalPort, PlatformAddress, CapabilitiesPath, "not-a-hash")).StatusCode);
    }

    [Fact]
    public async Task Access_KeyRotation_BothListedHashesWork_RemovedHashStops()
    {
        const string newKey = "new-key-after-rotation-0123456789";
        var rotating = ConfiguredOptions();
        rotating.KeyHashes = [Sha256Hex(ServiceKey), Sha256Hex(newKey).ToUpperInvariant()];

        Assert.True((await RunMiddlewareAsync(rotating, InternalPort, PlatformAddress, CapabilitiesPath, ServiceKey)).ReachedApp);
        Assert.True((await RunMiddlewareAsync(rotating, InternalPort, PlatformAddress, CapabilitiesPath, newKey)).ReachedApp);

        rotating.KeyHashes = [Sha256Hex(newKey)];
        Assert.Equal(401, (await RunMiddlewareAsync(rotating, InternalPort, PlatformAddress, CapabilitiesPath, ServiceKey)).StatusCode);
    }

    [Theory]
    [InlineData("/api/auth/login")]
    [InlineData("/api/superadmin/tenants")]
    [InlineData("/api/health")]
    [InlineData("/hubs/billing")]
    [InlineData("/swagger/index.html")]
    [InlineData("/")]
    public async Task InternalPort_ServesNothingButIntegrationAndHealth(string path)
    {
        var run = await RunMiddlewareAsync(ConfiguredOptions(), InternalPort, PlatformAddress, path, ServiceKey);
        Assert.Equal(404, run.StatusCode);
        Assert.False(run.ReachedApp);
    }

    [Fact]
    public async Task InternalPort_ServesHealth_AndPublicPortServesTheNormalApi()
    {
        Assert.True((await RunMiddlewareAsync(ConfiguredOptions(), InternalPort, IPAddress.Parse("10.1.1.1"), "/health")).ReachedApp);

        var normal = await RunMiddlewareAsync(ConfiguredOptions(), PublicPort, IPAddress.Parse("203.0.113.9"), "/api/auth/login");
        Assert.True(normal.ReachedApp);
        Assert.False(normal.Context.Items.ContainsKey(PlatformAccessMiddleware.AuthorizedItemKey));

        // With the integration switched off the public API is untouched too.
        Assert.True((await RunMiddlewareAsync(new PlatformIntegrationOptions(), PublicPort, null, "/api/superadmin/tenants")).ReachedApp);
    }

    [Fact]
    public void Problems_NameWhatIsSetButUnusable_WithoutRepeatingAValue()
    {
        const string pastedKey = "a-key-pasted-where-its-hash-belongs-0123456789";
        var hash = new string('a', 64);

        Assert.Empty(PlatformAccessPolicy.Problems(new PlatformIntegrationOptions()));
        Assert.Empty(PlatformAccessPolicy.Problems(new PlatformIntegrationOptions { KeyHashes = [hash, ""], AllowedNetworks = ["172.30.0.10/32"] }));

        var key = PlatformAccessPolicy.Problems(new PlatformIntegrationOptions { KeyHashes = [pastedKey], AllowedNetworks = ["172.30.0.10/32"] });
        Assert.Contains(key, p => p.Contains("PLATFORM_KEY_HASH") && p.Contains("not the key itself"));
        Assert.DoesNotContain(key, p => p.Contains(pastedKey));

        var network = PlatformAccessPolicy.Problems(new PlatformIntegrationOptions { KeyHashes = [hash], AllowedNetworks = ["172.30.0.10/99"] });
        Assert.Contains(network, p => p.Contains("PLATFORM_ALLOWED_NETWORK") && p.Contains("CIDR"));
        Assert.Contains(network, p => p.Contains("allows no address"));

        Assert.Contains(PlatformAccessPolicy.Problems(new PlatformIntegrationOptions { KeyHashes = [hash] }), p => p.Contains("allows no address"));
        Assert.Contains(PlatformAccessPolicy.Problems(new PlatformIntegrationOptions { KeyHashes = [hash], AllowedNetworks = ["10.0.0.1"], InternalPort = 0 }),
            p => p.Contains("PLATFORM_INTERNAL_PORT"));
    }

    [Fact]
    public void AllowList_MatchesCidrSingleAddressAndIpv4MappedIpv6()
    {
        var policy = new PlatformAccessPolicy(new PlatformIntegrationOptions
        {
            AllowedNetworks = ["172.30.0.10/32", "10.20.0.0/16", "192.168.5.7", "fd00:1234::/32", "bogus", "10.0.0.0/99"]
        });

        Assert.True(policy.IsAddressAllowed(IPAddress.Parse("172.30.0.10")));
        Assert.True(policy.IsAddressAllowed(IPAddress.Parse("::ffff:172.30.0.10"))); // unwrapped
        Assert.False(policy.IsAddressAllowed(IPAddress.Parse("172.30.0.9")));
        Assert.True(policy.IsAddressAllowed(IPAddress.Parse("10.20.255.1")));
        Assert.False(policy.IsAddressAllowed(IPAddress.Parse("10.21.0.1")));
        Assert.True(policy.IsAddressAllowed(IPAddress.Parse("192.168.5.7")));
        Assert.False(policy.IsAddressAllowed(IPAddress.Parse("192.168.5.8")));
        Assert.True(policy.IsAddressAllowed(IPAddress.Parse("fd00:1234:9::1")));
        Assert.False(policy.IsAddressAllowed(IPAddress.Parse("fd00:1235::1")));
        Assert.False(policy.IsAddressAllowed(IPAddress.Parse("10.0.0.1"))); // the unreadable entries allow nobody
        Assert.False(policy.IsAddressAllowed(null));
    }

    [Fact]
    public void IntegrationController_Is404_WhenTheMiddlewareDidNotPassTheRequest()
    {
        static ResourceExecutingContext Execute(HttpContext http)
        {
            var context = new ResourceExecutingContext(
                new ActionContext(http, new RouteData(), new ActionDescriptor()), [], []);
            new PlatformAuthorizedAttribute().OnResourceExecuting(context);
            return context;
        }

        var unmarked = Execute(new DefaultHttpContext());
        Assert.Equal(404, Assert.IsType<StatusCodeResult>(unmarked.Result).StatusCode);

        var http = new DefaultHttpContext();
        http.Items[PlatformAccessMiddleware.AuthorizedItemKey] = true;
        http.Items[PlatformAccessMiddleware.ActorItemKey] = "ops@senic.example";
        var marked = Execute(http);
        Assert.Null(marked.Result);
        Assert.Equal("platform:ops@senic.example", http.User.Identity?.Name);
        Assert.False(http.User.IsPlatformAdmin()); // the actor header grants nothing

        var attributes = typeof(PlatformIntegrationController).GetCustomAttributes(inherit: true);
        Assert.Contains(attributes, a => a is PlatformAuthorizedAttribute);
    }

    [Theory]
    [InlineData(null, "8080", null, "http_ports", "8080;8081")]               // the container image
    [InlineData("http://localhost:5220", null, null, "urls", "http://localhost:5220;http://*:8081")] // dotnet run
    [InlineData("https://localhost:7011;http://localhost:5220", "8080", null, "urls", "https://localhost:7011;http://localhost:5220;http://*:8081")]
    [InlineData(null, null, "8443", "http_ports", "8081")]
    [InlineData(null, null, null, "urls", "http://localhost:5000;http://*:8081")]
    public void InternalListener_IsAddedNextToThePublicAddress(
        string? urls, string? httpPorts, string? httpsPorts, string expectedKey, string expectedValue)
    {
        var setting = PlatformIntegrationSetup.InternalListenerSetting(urls, httpPorts, httpsPorts, 8081);

        Assert.NotNull(setting);
        Assert.Equal(expectedKey, setting.Value.Key, ignoreCase: true);
        Assert.Equal(expectedValue, setting.Value.Value);
    }

    [Fact]
    public void InternalListener_NotAddedTwice_OrWhenPortIsZero()
    {
        Assert.Null(PlatformIntegrationSetup.InternalListenerSetting(null, "8080;8081", null, 8081));
        Assert.Null(PlatformIntegrationSetup.InternalListenerSetting("http://*:8080;http://*:8081", null, null, 8081));
        Assert.Null(PlatformIntegrationSetup.InternalListenerSetting(null, "8080", null, 0));
    }

    // ── integration API: capabilities ───────────────────────────────────────

    [Fact]
    public void Capabilities_DescribeBilling()
    {
        using var db = CreateDb();
        var capabilities = OkValue<CapabilitiesDto>(CreateController(db).GetCapabilities());

        Assert.Equal("billing", capabilities.Product);
        Assert.Equal("1.0", capabilities.ContractVersion);
        Assert.Equal("username", capabilities.OwnerLoginField);
        Assert.Equal(["max_users", "max_documents_per_month"], capabilities.LimitKeys.Select(k => k.Key));
        Assert.Empty(capabilities.FeatureKeys);
        Assert.True(capabilities.SupportsImpersonation);
        Assert.Equal("global", capabilities.OwnerLoginScope);
        Assert.True(capabilities.OneTenantPerTaxId);
        Assert.True(capabilities.SupportsAnnouncements);
        Assert.True(capabilities.SupportsLegacyImport);
        Assert.False(capabilities.SupportsOwnerRecovery);
    }

    // ── integration API: upsert ─────────────────────────────────────────────

    [Fact]
    public async Task UpsertTenant_Creates_WithPlatformChosenId_OwnerCanLogIn_AndAuditNamesTheActor()
    {
        await using var db = CreateDb();
        var tenantId = Guid.NewGuid();
        var controller = CreateController(db);

        var state = OkValue<TenantStateDto>(
            await controller.UpsertTenant(tenantId, NewTenantBody(), CancellationToken.None),
            StatusCodes.Status201Created);

        Assert.Equal(tenantId, state.TenantId);
        Assert.Equal("Acme Co., Ltd.", state.Name);
        Assert.Equal("0105561234567", state.TaxId);
        Assert.Null(state.Entitlement); // none until the platform pushes one

        var tenant = await db.Tenants.SingleAsync(t => t.Id == tenantId);
        Assert.Equal("hello@acme.example", tenant.Email);

        var owner = await db.AppUsers.SingleAsync(u => u.TenantId == tenantId);
        Assert.Equal("owner.acme", owner.Username);
        Assert.Equal("Admin", owner.Role);
        Assert.Equal("owner@acme.example", owner.Email);
        Assert.True(PasswordHasher.VerifyPassword("S3cret-pass", owner.PasswordHash, out _));

        // Everything a new tenant needs to work: default warehouse and chart of accounts.
        Assert.True(await db.Warehouses.AnyAsync(w => w.TenantId == tenantId && w.IsDefault));
        Assert.True(await db.ChartOfAccounts.AnyAsync(a => a.TenantId == tenantId));

        var audit = await db.AuditLogs.SingleAsync(a => a.Action == "PlatformCreateTenant");
        Assert.Equal("platform:ops@senic.example", audit.Username);
        Assert.Equal(tenantId, audit.TenantId);

        // The owner really can sign in through the normal login (legacy mode).
        var auth = new AuthController(db, new JwtTokenService(CreateConfiguration()));
        var login = await auth.Login(new LoginRequest("owner.acme", "S3cret-pass"), CancellationToken.None);
        Assert.IsType<OkObjectResult>(login.Result);
    }

    [Fact]
    public async Task UpsertTenant_Repeat_IsIdempotent_AndUpdateChangesProfileOnly()
    {
        await using var db = CreateDb();
        var tenantId = Guid.NewGuid();
        var controller = CreateController(db);
        var first = OkValue<TenantStateDto>(
            await controller.UpsertTenant(tenantId, NewTenantBody(), CancellationToken.None),
            StatusCodes.Status201Created);

        var created = await db.Tenants.AsNoTracking().SingleAsync(t => t.Id == tenantId);
        var ownerBefore = await db.AppUsers.AsNoTracking().SingleAsync(u => u.TenantId == tenantId);
        var auditCount = await db.AuditLogs.CountAsync();
        var accountCount = await db.ChartOfAccounts.CountAsync(a => a.TenantId == tenantId);

        // The same call again: same state, same answer body, nothing duplicated.
        var repeat = OkValue<TenantStateDto>(await controller.UpsertTenant(tenantId, NewTenantBody(), CancellationToken.None));
        Assert.Equal(tenantId, repeat.TenantId);
        Assert.Equal(first.CreatedAt, repeat.CreatedAt); // identical answer, down to the timestamp
        Assert.Equal(0, repeat.CreatedAt.Ticks % 10);     // microseconds, as PostgreSQL stores it
        Assert.Equal(JsonSerializer.Serialize(first), JsonSerializer.Serialize(repeat));
        Assert.Equal(1, await db.Tenants.CountAsync());
        Assert.Equal(1, await db.AppUsers.CountAsync());
        Assert.Equal(auditCount, await db.AuditLogs.CountAsync());
        Assert.Equal(accountCount, await db.ChartOfAccounts.CountAsync(a => a.TenantId == tenantId));
        Assert.Null((await db.Tenants.AsNoTracking().SingleAsync()).UpdatedAt);

        // An update: profile fields change; owner in the body is ignored; users and plan untouched.
        var update = NewTenantBody(username: "someone.else", name: "Acme Holdings");
        update.Phone = null;
        update.Owner!.Password = "Another-pass-1";
        var updated = OkValue<TenantStateDto>(await controller.UpsertTenant(tenantId, update, CancellationToken.None));

        Assert.Equal("Acme Holdings", updated.Name);
        Assert.Null(updated.Phone);

        var tenant = await db.Tenants.AsNoTracking().SingleAsync();
        Assert.Equal("Acme Holdings", tenant.CompanyName);
        Assert.Equal(created.CurrentPlanId, tenant.CurrentPlanId);
        Assert.Equal(created.SubscriptionStatus, tenant.SubscriptionStatus);
        Assert.Equal(created.IsActive, tenant.IsActive);

        var ownerAfter = await db.AppUsers.AsNoTracking().SingleAsync();
        Assert.Equal("owner.acme", ownerAfter.Username);
        Assert.Equal(ownerBefore.PasswordHash, ownerAfter.PasswordHash);

        var audit = await db.AuditLogs.SingleAsync(a => a.Action == "PlatformUpdateTenant");
        Assert.Equal("platform:ops@senic.example", audit.Username);
        Assert.Contains("Acme Co., Ltd.", audit.OldValues);
    }

    [Fact]
    public async Task UpsertTenant_OwnerLoginUsedByAnotherTenant_Is409_AndCreatesNothing()
    {
        await using var db = CreateDb();
        await SeedTenantAsync(db, username: "Owner.Acme"); // compared without regard to case
        var controller = CreateController(db);
        var tenantId = Guid.NewGuid();

        AssertProblem(await controller.UpsertTenant(tenantId, NewTenantBody(), CancellationToken.None), 409, "owner_login_taken");

        Assert.False(await db.Tenants.AnyAsync(t => t.Id == tenantId));
        Assert.Equal(1, await db.AppUsers.CountAsync());
    }

    /// <summary>
    /// Tenants.TaxId is unique (PostgreSQL index). The platform sends its customer's tax id for
    /// every tenant of that customer, so a second billing tenant for the same customer must get
    /// a clear 409, never a 500 from the index.
    /// </summary>
    [Fact]
    public async Task UpsertTenant_TaxIdHeldByAnotherTenant_Is409_OnCreateAndUpdate_AndChangesNothing()
    {
        await using var db = CreateDb();
        var holder = await SeedTenantAsync(db, username: "holder");
        (await db.Tenants.SingleAsync(t => t.Id == holder)).TaxId = "0105561234567";
        await db.SaveChangesAsync();
        var controller = CreateController(db);

        // Create: same tax id as the holder -> 409, nothing created.
        var second = Guid.NewGuid();
        AssertProblem(await controller.UpsertTenant(second, NewTenantBody(), CancellationToken.None), 409, "tax_id_taken");
        Assert.False(await db.Tenants.AnyAsync(t => t.Id == second));
        Assert.Equal(1, await db.AppUsers.CountAsync());

        // Same tax id written with dashes is the same tax id.
        var dashed = NewTenantBody();
        dashed.TaxId = "0-1055-61234-56-7";
        AssertProblem(await controller.UpsertTenant(second, dashed, CancellationToken.None), 409, "tax_id_taken");

        // Create with another tax id, then try to move it onto the holder's: 409, profile untouched.
        var own = NewTenantBody();
        own.TaxId = "0105569999999";
        OkValue<TenantStateDto>(await controller.UpsertTenant(second, own, CancellationToken.None), StatusCodes.Status201Created);

        var steal = NewTenantBody(name: "Renamed Co");
        steal.TaxId = "0105561234567";
        AssertProblem(await controller.UpsertTenant(second, steal, CancellationToken.None), 409, "tax_id_taken");
        var unchanged = await db.Tenants.AsNoTracking().SingleAsync(t => t.Id == second);
        Assert.Equal("Acme Co., Ltd.", unchanged.CompanyName);
        Assert.Equal("0105569999999", unchanged.TaxId);
        Assert.False(await db.AuditLogs.AnyAsync(a => a.Action == "PlatformUpdateTenant"));

        // Its own tax id is never a conflict with itself.
        var rename = NewTenantBody(name: "Renamed Co");
        rename.TaxId = "0105569999999";
        Assert.Equal("Renamed Co", OkValue<TenantStateDto>(await controller.UpsertTenant(second, rename, CancellationToken.None)).Name);
    }

    /// <summary>Raises the unique-index error a real database gives when another tenant took the tax id first.</summary>
    private sealed class TaxIdRaceInterceptor(string databaseName, string taxId) : SaveChangesInterceptor
    {
        private bool _fired;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            var writesTaxId = eventData.Context!.ChangeTracker.Entries<Tenant>()
                .Any(e => e.State is EntityState.Added or EntityState.Modified && e.Entity.TaxId == taxId);
            if (_fired || !writesTaxId) return result;

            _fired = true;
            await using (var other = CreateDb(databaseName))
            {
                other.Tenants.Add(new Tenant
                {
                    Id = Guid.NewGuid(), CompanyName = "Got there first", TaxId = taxId,
                    IsActive = true, SubscriptionStatus = "Active", CreatedAt = DateTime.UtcNow
                });
                await other.SaveChangesAsync(cancellationToken);
            }
            throw new DbUpdateException("23505: duplicate key value violates unique constraint \"IX_Tenants_TaxId\"");
        }
    }

    private static SenicBillingDbContext CreateDb(string name, IInterceptor interceptor) =>
        new(new DbContextOptionsBuilder<SenicBillingDbContext>()
            .UseInMemoryDatabase(name)
            .AddInterceptors(interceptor)
            .Options);

    [Fact]
    public async Task UpsertTenant_TaxIdTakenBetweenCheckAndSave_Is409_NotAnUnhandledError()
    {
        // Create path.
        var createDbName = Guid.NewGuid().ToString();
        await using (var db = CreateDb(createDbName, new TaxIdRaceInterceptor(createDbName, "0105561234567")))
        {
            var tenantId = Guid.NewGuid();
            AssertProblem(await CreateController(db).UpsertTenant(tenantId, NewTenantBody(), CancellationToken.None), 409, "tax_id_taken");
        }
        await using (var check = CreateDb(createDbName))
        {
            Assert.Equal("Got there first", (await check.Tenants.SingleAsync()).CompanyName);
            Assert.Equal(0, await check.AppUsers.CountAsync());
        }

        // Update path.
        var updateDbName = Guid.NewGuid().ToString();
        Guid existing;
        await using (var seed = CreateDb(updateDbName))
            existing = await SeedTenantAsync(seed);

        await using (var db = CreateDb(updateDbName, new TaxIdRaceInterceptor(updateDbName, "0105561234567")))
        {
            AssertProblem(await CreateController(db).UpsertTenant(existing, NewTenantBody(name: "New Name"), CancellationToken.None), 409, "tax_id_taken");
        }
        await using (var check = CreateDb(updateDbName))
        {
            var tenant = await check.Tenants.SingleAsync(t => t.Id == existing);
            Assert.Null(tenant.TaxId);
            Assert.NotEqual("New Name", tenant.CompanyName);
            Assert.False(await check.AuditLogs.AnyAsync(a => a.Action == "PlatformUpdateTenant"));
        }
    }

    [Fact]
    public async Task UpsertTenant_FormattedTaxId_IsStoredAsDigits_AndRepeatIsIdempotent()
    {
        await using var db = CreateDb();
        var controller = CreateController(db);
        var tenantId = Guid.NewGuid();
        var body = NewTenantBody();
        body.TaxId = " 0-1055-61234-56-7 "; // 17 characters as typed; 13 digits

        var created = OkValue<TenantStateDto>(await controller.UpsertTenant(tenantId, body, CancellationToken.None), StatusCodes.Status201Created);
        Assert.Equal("0105561234567", created.TaxId);

        var spaced = NewTenantBody();
        spaced.TaxId = "0 1055 61234 56 7";
        var repeat = OkValue<TenantStateDto>(await controller.UpsertTenant(tenantId, spaced, CancellationToken.None));
        Assert.Equal(JsonSerializer.Serialize(created), JsonSerializer.Serialize(repeat));
        Assert.False(await db.AuditLogs.AnyAsync(a => a.Action == "PlatformUpdateTenant"));

        var dashesOnly = NewTenantBody();
        dashesOnly.TaxId = " - - ";
        Assert.Null(OkValue<TenantStateDto>(await controller.UpsertTenant(tenantId, dashesOnly, CancellationToken.None)).TaxId);
    }

    [Fact]
    public async Task UpsertTenant_ValidatesBody()
    {
        await using var db = CreateDb();
        var controller = CreateController(db);
        var id = Guid.NewGuid();

        AssertProblem(await controller.UpsertTenant(id, null, CancellationToken.None), 400, "invalid_request");

        var noOwner = NewTenantBody();
        noOwner.Owner = null;
        AssertProblem(await controller.UpsertTenant(id, noOwner, CancellationToken.None), 400, "owner_required");

        var noName = NewTenantBody();
        noName.Name = "  ";
        AssertProblem(await controller.UpsertTenant(id, noName, CancellationToken.None), 400, "validation_failed");

        var emailOnlyOwner = NewTenantBody();
        emailOnlyOwner.Owner!.Username = null; // ownerLoginField is username
        AssertProblem(await controller.UpsertTenant(id, emailOnlyOwner, CancellationToken.None), 400, "validation_failed");

        var shortPassword = NewTenantBody();
        shortPassword.Owner!.Password = "1234567";
        AssertProblem(await controller.UpsertTenant(id, shortPassword, CancellationToken.None), 400, "validation_failed");

        var longTaxId = NewTenantBody();
        longTaxId.TaxId = "0-1055-61234-56-78"; // 14 digits once the dashes go: the column holds 13
        AssertProblem(await controller.UpsertTenant(id, longTaxId, CancellationToken.None), 400, "validation_failed");

        Assert.Equal(0, await db.Tenants.CountAsync());
    }

    // ── integration API: list / get, owner tenant hidden ────────────────────

    [Fact]
    public async Task ListTenants_ReturnsExistingTenants_WithNullEntitlement_AndPages()
    {
        await using var db = CreateDb();
        var first = await SeedTenantAsync(db, username: "u1");
        await Task.Delay(5);
        var second = await SeedTenantAsync(db, username: "u2");
        await SeedTenantAsync(db, id: OwnerTenantId, username: "admin");
        var controller = CreateController(db);
        await controller.PutEntitlement(second, EntitlementBody(3), CancellationToken.None);

        var page = OkValue<TenantPageDto>(await controller.ListTenants(1, 50, CancellationToken.None));
        Assert.Equal(2, page.Total);
        Assert.Equal([first, second], page.Items.Select(i => i.TenantId));
        Assert.Null(page.Items[0].Entitlement);
        Assert.Equal(3, page.Items[1].Entitlement!.Version);

        var paged = OkValue<TenantPageDto>(await controller.ListTenants(2, 1, CancellationToken.None));
        Assert.Equal(2, paged.Total);
        Assert.Equal(second, Assert.Single(paged.Items).TenantId);

        var clamped = OkValue<TenantPageDto>(await controller.ListTenants(0, 5000, CancellationToken.None));
        Assert.Equal(1, clamped.Page);
        Assert.Equal(200, clamped.PageSize);
    }

    [Fact]
    public void TenantState_SerialisesNullEntitlementExplicitly_InCamelCase()
    {
        // The API's JSON options (Program.cs) drop nulls; the contract's nullable fields must stay.
        var apiJson = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };
        apiJson.Converters.Add(new JsonStringEnumConverter());

        var json = JsonSerializer.Serialize(
            new TenantStateDto { TenantId = Guid.NewGuid(), Name = "Acme", CreatedAt = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc) },
            apiJson);

        Assert.Contains("\"entitlement\":null", json);
        Assert.Contains("\"taxId\":null", json);
        Assert.Contains("\"createdAt\":\"2026-01-02T03:04:05Z\"", json);

        var entitlement = JsonSerializer.Serialize(EntitlementBody(1), apiJson);
        Assert.Contains("\"blockAfter\":null", entitlement);
        Assert.Contains("\"limits\":{\"max_users\":5,\"max_documents_per_month\":300}", entitlement);
        Assert.Contains("\"status\":\"Active\"", entitlement);
    }

    [Fact]
    public async Task OwnerTenant_IsNeverVisibleOrModifiable()
    {
        await using var db = CreateDb();
        await SeedTenantAsync(db, id: OwnerTenantId, username: "admin");
        var before = await db.Tenants.AsNoTracking().SingleAsync();
        var controller = CreateController(db);

        Assert.Empty(OkValue<TenantPageDto>(await controller.ListTenants(1, 50, CancellationToken.None)).Items);
        AssertProblem(await controller.GetTenant(OwnerTenantId, CancellationToken.None), 404, "tenant_not_found");
        AssertProblem(await controller.UpsertTenant(OwnerTenantId, NewTenantBody(), CancellationToken.None), 404, "tenant_not_found");
        AssertProblem(await controller.PutEntitlement(OwnerTenantId, EntitlementBody(1, "Suspended"), CancellationToken.None), 404, "tenant_not_found");
        AssertProblem(await controller.GetUsage(OwnerTenantId, CancellationToken.None), 404, "tenant_not_found");
        AssertProblem(
            await controller.CreateImpersonation(
                OwnerTenantId, new ImpersonationRequestDto { Actor = "ops@senic.example", Reason = "x" }, CancellationToken.None),
            404, "tenant_not_found");

        var after = await db.Tenants.AsNoTracking().SingleAsync();
        Assert.Equal(before.CompanyName, after.CompanyName);
        Assert.Equal(0, await db.TenantEntitlements.CountAsync());
        Assert.Equal(1, await db.AppUsers.CountAsync());
        Assert.Equal(0, await db.AuditLogs.CountAsync());
    }

    [Fact]
    public async Task UnknownTenant_Is404()
    {
        await using var db = CreateDb();
        var controller = CreateController(db);
        var unknown = Guid.NewGuid();

        AssertProblem(await controller.GetTenant(unknown, CancellationToken.None), 404, "tenant_not_found");
        AssertProblem(await controller.PutEntitlement(unknown, EntitlementBody(1), CancellationToken.None), 404, "tenant_not_found");
        AssertProblem(await controller.GetUsage(unknown, CancellationToken.None), 404, "tenant_not_found");
    }

    // ── integration API: entitlement version rule ───────────────────────────

    [Fact]
    public async Task PutEntitlement_KeepsTheHighestVersion()
    {
        await using var db = CreateDb();
        var tenantId = await SeedTenantAsync(db);
        var controller = CreateController(db);

        var v2 = OkValue<EntitlementDto>(await controller.PutEntitlement(tenantId, EntitlementBody(2), CancellationToken.None));
        Assert.Equal(2, v2.Version);
        Assert.Equal("Active", v2.Status);
        Assert.Equal(5, v2.Limits!["max_users"]);

        // Lower version: nothing changes, the answer is the entitlement in force.
        var stale = OkValue<EntitlementDto>(
            await controller.PutEntitlement(tenantId, EntitlementBody(1, "Suspended"), CancellationToken.None));
        Assert.Equal(2, stale.Version);
        Assert.Equal("Active", stale.Status);

        // Equal version with a different body: nothing changes either.
        var same = OkValue<EntitlementDto>(
            await controller.PutEntitlement(tenantId, EntitlementBody(2, "Expired"), CancellationToken.None));
        Assert.Equal("Active", same.Status);
        Assert.Equal(1, await db.AuditLogs.CountAsync(a => a.Action == "PlatformSetEntitlement"));

        // Higher version replaces it.
        var v3 = OkValue<EntitlementDto>(await controller.PutEntitlement(
            tenantId,
            EntitlementBody(3, "PastDue", new Dictionary<string, long> { ["max_users"] = -1, ["something_else"] = 9 }),
            CancellationToken.None));
        Assert.Equal(3, v3.Version);
        Assert.Equal("PastDue", v3.Status);

        var stored = await db.TenantEntitlements.AsNoTracking().SingleAsync();
        Assert.Equal(3, stored.Version);
        Assert.Equal("PastDue", stored.Status);
        Assert.Equal(DateTimeKind.Utc, stored.IssuedAt.Kind);
        Assert.True(stored.ReceivedAt > DateTime.UtcNow.AddMinutes(-1));

        var audits = await db.AuditLogs.Where(a => a.Action == "PlatformSetEntitlement").ToListAsync();
        Assert.Equal(2, audits.Count);
        Assert.All(audits, a => Assert.Equal("platform:ops@senic.example", a.Username));

        var state = OkValue<TenantStateDto>(await controller.GetTenant(tenantId, CancellationToken.None));
        Assert.Equal(3, state.Entitlement!.Version);
        Assert.Equal(9, state.Entitlement.Limits!["something_else"]); // stored as received
    }

    [Fact]
    public async Task PutEntitlement_ValidatesBody()
    {
        await using var db = CreateDb();
        var tenantId = await SeedTenantAsync(db);
        var controller = CreateController(db);

        AssertProblem(await controller.PutEntitlement(tenantId, null, CancellationToken.None), 400, "invalid_request");
        AssertProblem(await controller.PutEntitlement(tenantId, EntitlementBody(0), CancellationToken.None), 400, "validation_failed");
        AssertProblem(await controller.PutEntitlement(tenantId, EntitlementBody(1, "Paused"), CancellationToken.None), 400, "validation_failed");
        AssertProblem(await controller.PutEntitlement(tenantId, EntitlementBody(1, "active"), CancellationToken.None), 400, "validation_failed");

        var noLimits = EntitlementBody(1);
        noLimits.Limits = null;
        AssertProblem(await controller.PutEntitlement(tenantId, noLimits, CancellationToken.None), 400, "validation_failed");

        var noIssuedAt = EntitlementBody(1);
        noIssuedAt.IssuedAt = null;
        AssertProblem(await controller.PutEntitlement(tenantId, noIssuedAt, CancellationToken.None), 400, "validation_failed");

        Assert.Equal(0, await db.TenantEntitlements.CountAsync());
    }

    // ── integration API: usage ──────────────────────────────────────────────

    [Fact]
    public async Task Usage_CountsWhatTheLimitsCount()
    {
        await using var db = CreateDb();
        var tenantId = await SeedTenantAsync(db);
        var otherTenant = await SeedTenantAsync(db, username: "other");
        var now = DateTime.UtcNow;

        db.AppUsers.Add(new AppUser { Id = Guid.NewGuid(), TenantId = tenantId, Username = "active2", DisplayName = "A", PasswordHash = "x", IsActive = true });
        db.AppUsers.Add(new AppUser { Id = Guid.NewGuid(), TenantId = tenantId, Username = "gone", DisplayName = "G", PasswordHash = "x", IsActive = false });
        AddDocuments(db, tenantId, 3, now);
        AddDocuments(db, tenantId, 1, now, DocumentStatus.Cancelled);   // cancelled does not count
        AddDocuments(db, tenantId, 2, now.AddMonths(-1));                // last month does not count
        AddDocuments(db, otherTenant, 4, now);                           // another tenant does not count
        await db.SaveChangesAsync();

        var usage = OkValue<UsageDto>(await CreateController(db).GetUsage(tenantId, CancellationToken.None));

        Assert.Equal(2, usage.Metrics["max_users"]);
        Assert.Equal(3, usage.Metrics["max_documents_per_month"]);
        Assert.True(usage.AsOf <= DateTime.UtcNow && usage.AsOf > DateTime.UtcNow.AddMinutes(-1));

        // The very same numbers decide the limits.
        var service = Service(db, enforce: false);
        Assert.Equal(2, await service.CountActiveUsersAsync(tenantId));
        Assert.Equal(3, await service.CountDocumentsThisMonthAsync(tenantId));
    }

    // ── integration API: impersonation ──────────────────────────────────────

    [Fact]
    public async Task Impersonation_IssuesShortLivedLogin_AuditedWithActorAndReason()
    {
        await using var db = CreateDb();
        var tenantId = await SeedTenantAsync(db, username: "boss");
        var controller = CreateController(db);

        var result = OkValue<ImpersonationResultDto>(await controller.CreateImpersonation(
            tenantId,
            new ImpersonationRequestDto { Actor = "support@senic.example", Reason = "Ticket 4711: cannot print" },
            CancellationToken.None));

        Assert.StartsWith("https://app.example.test/login#impersonate=", result.LoginUrl);
        Assert.InRange(result.ExpiresAt, DateTime.UtcNow.AddMinutes(55), DateTime.UtcNow.AddMinutes(61));

        var token = new JwtSecurityTokenHandler().ReadJwtToken(
            Uri.UnescapeDataString(result.LoginUrl[(result.LoginUrl.IndexOf('=') + 1)..]));
        Assert.Equal(tenantId.ToString(), token.Claims.First(c => c.Type == "tenantId").Value);
        Assert.Equal("boss", token.Claims.First(c => c.Type == "username").Value);
        Assert.Equal("platform:support@senic.example", token.Claims.First(c => c.Type == "impersonatedBy").Value);
        Assert.InRange(token.ValidTo, DateTime.UtcNow.AddMinutes(55), DateTime.UtcNow.AddMinutes(61));

        var audit = await db.AuditLogs.SingleAsync(a => a.Action == "Impersonate");
        Assert.Equal("platform:support@senic.example", audit.Username);
        Assert.Equal(tenantId, audit.TenantId);
        Assert.Contains("Ticket 4711: cannot print", audit.NewValues);
        Assert.Contains("corr-1", audit.NewValues);

        AssertProblem(
            await controller.CreateImpersonation(tenantId, new ImpersonationRequestDto { Actor = "a@b.c" }, CancellationToken.None),
            400, "validation_failed");
        AssertProblem(
            await controller.CreateImpersonation(Guid.NewGuid(), new ImpersonationRequestDto { Actor = "a@b.c", Reason = "r" }, CancellationToken.None),
            404, "tenant_not_found");
    }

    // ── entitlement service: legacy mode = the old inline behaviour ─────────

    [Theory]
    [InlineData(true, "Active", true, true)]
    [InlineData(true, "Trial", true, true)]
    [InlineData(true, "PastDue", true, true)]
    [InlineData(true, "Suspended", false, false)]
    [InlineData(true, "suspended", false, true)]   // login/workers ignored case, documents/LINE did not
    [InlineData(true, "SUSPENDED", false, true)]
    [InlineData(false, "Active", false, false)]
    [InlineData(false, "Suspended", false, false)]
    public async Task Legacy_MayWork_IsActiveAndNotSuspended(bool isActive, string status, bool loginAndWorkers, bool documentsAndLine)
    {
        await using var db = CreateDb();
        var tenantId = await SeedTenantAsync(db, isActive: isActive, status: status);

        // What the inline code did before this change: AuthController.Login and both workers ...
        var oldLoginBlocked = !isActive || string.Equals(status, "Suspended", StringComparison.OrdinalIgnoreCase);
        Assert.Equal(loginAndWorkers, !oldLoginBlocked);
        // ... and DocumentControllerBase / TaxInvoiceController / SharedDocumentController / LineWebhookController.
        var oldDocumentsBlocked = !isActive || status == "Suspended";
        Assert.Equal(documentsAndLine, !oldDocumentsBlocked);

        var service = Service(db, enforce: false);
        var access = await service.GetAccessAsync(tenantId);
        Assert.Equal(loginAndWorkers, access.MayWork);
        Assert.Equal(documentsAndLine, access.MayWorkExactStatus);
        Assert.Equal(loginAndWorkers, (await service.GetAccessForAllTenantsAsync())[tenantId].MayWork);
        Assert.Equal(
            documentsAndLine ? EntitlementDenial.None : EntitlementDenial.TenantBlocked,
            (await service.CheckCanCreateDocumentAsync(tenantId)).Denial);
        Assert.Equal(loginAndWorkers ? 200 : 403, await LoginStatusAsync(db, false, "boss"));

        // The old code never looked at the tenant's status when adding a user.
        Assert.True((await service.CheckCanAddUserAsync(tenantId)).Allowed);
    }

    [Theory]
    [InlineData(3, 2, true)]    // under the limit
    [InlineData(3, 3, false)]   // at the limit
    [InlineData(3, 4, false)]   // over it
    [InlineData(0, 50, true)]   // 0 was "no limit" in the inline code (MaxDocumentsPerMonth > 0)
    [InlineData(-1, 50, true)]  // -1 = unlimited
    public async Task Legacy_DocumentLimit_MatchesTheOldInlineCheck(int planLimit, int documents, bool allowed)
    {
        await using var db = CreateDb();
        var tenantId = await SeedTenantAsync(db, maxDocuments: planLimit);
        AddDocuments(db, tenantId, documents, DateTime.UtcNow);
        AddDocuments(db, tenantId, 5, DateTime.UtcNow, DocumentStatus.Cancelled);
        await db.SaveChangesAsync();

        var oldInlineBlocked = planLimit > 0 && documents >= planLimit;
        Assert.Equal(allowed, !oldInlineBlocked);

        var decision = await Service(db, enforce: false).CheckCanCreateDocumentAsync(tenantId);
        Assert.Equal(allowed, decision.Allowed);
        if (!allowed)
        {
            Assert.Equal(EntitlementDenial.LimitReached, decision.Denial);
            Assert.Equal(
                $"จำนวนเอกสารเดือนนี้ครบโควต้าของแพ็กเกจ Legacy Plan ({planLimit} ฉบับ/เดือน) กรุณาอัปเกรดแพ็กเกจ",
                EntitlementMessages.ForDocuments(decision));
        }
    }

    [Theory]
    [InlineData(2, 1, true)]
    [InlineData(1, 1, false)]
    [InlineData(0, 1, true)]
    [InlineData(-1, 1, true)]
    public async Task Legacy_UserLimit_MatchesTheOldInlineCheck(int planLimit, int activeUsers, bool allowed)
    {
        await using var db = CreateDb();
        var tenantId = await SeedTenantAsync(db, maxUsers: planLimit); // seeds one active user
        Assert.Equal(1, activeUsers);
        db.AppUsers.Add(new AppUser { Id = Guid.NewGuid(), TenantId = tenantId, Username = "off", DisplayName = "Off", PasswordHash = "x", IsActive = false });
        await db.SaveChangesAsync();

        var decision = await Service(db, enforce: false).CheckCanAddUserAsync(tenantId);
        Assert.Equal(allowed, decision.Allowed);
        if (!allowed)
        {
            Assert.Equal(
                $"จำนวนผู้ใช้งานครบโควต้าของแพ็กเกจ Legacy Plan ({planLimit} บัญชี) กรุณาอัปเกรดแพ็กเกจ",
                EntitlementMessages.ForUsers(decision));
        }
    }

    [Fact]
    public async Task Legacy_IgnoresSnapshots_AndUnknownTenantOrTenantWithoutPlanIsNotChecked()
    {
        await using var db = CreateDb();
        var tenantId = await SeedTenantAsync(db); // no plan
        db.TenantEntitlements.Add(new TenantEntitlement
        {
            TenantId = tenantId, Version = 1, Status = "Suspended", PlanCode = "p", PlanName = "P",
            LimitsJson = "{\"max_users\":0,\"max_documents_per_month\":0}", IssuedAt = DateTime.UtcNow, ReceivedAt = DateTime.UtcNow
        });
        await db.SaveChangesAsync();
        var service = Service(db, enforce: false);

        Assert.False(service.SnapshotMode);
        var access = await service.GetAccessAsync(tenantId);
        Assert.True(access.MayWork);
        Assert.Null(access.MaxUsers);
        Assert.Null(access.MaxDocumentsPerMonth);
        Assert.True((await service.CheckCanCreateDocumentAsync(tenantId)).Allowed);
        Assert.True((await service.CheckCanAddUserAsync(tenantId)).Allowed);

        // "if (tenant != null) { ... }" in the old code: no tenant row, no check.
        Assert.True((await service.CheckCanCreateDocumentAsync(Guid.NewGuid())).Allowed);
        Assert.True((await service.CheckCanAddUserAsync(Guid.NewGuid())).Allowed);
    }

    // ── entitlement service: snapshot mode ──────────────────────────────────

    private static async Task SetSnapshotAsync(
        SenicBillingDbContext db, Guid tenantId, string status = "Active", string limits = "{}", DateTime? blockAfter = null)
    {
        db.TenantEntitlements.Add(new TenantEntitlement
        {
            TenantId = tenantId,
            Version = 1,
            Status = status,
            PlanCode = "pro",
            PlanName = "Pro",
            BlockAfter = blockAfter,
            LimitsJson = limits,
            FeaturesJson = "[]",
            IssuedAt = DateTime.UtcNow,
            ReceivedAt = DateTime.UtcNow
        });
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task Snapshot_NoEntitlement_IsBlocked_WhateverTheLegacyFieldsSay()
    {
        await using var db = CreateDb();
        var tenantId = await SeedTenantAsync(db, isActive: true, status: "Active");
        var service = Service(db, enforce: true);

        Assert.True(service.SnapshotMode);
        Assert.False((await service.GetAccessAsync(tenantId)).MayWork);
        Assert.False((await service.GetAccessForAllTenantsAsync())[tenantId].MayWork);
        Assert.Equal(EntitlementDenial.TenantBlocked, (await service.CheckCanCreateDocumentAsync(tenantId)).Denial);
        Assert.Equal(EntitlementDenial.TenantBlocked, (await service.CheckCanAddUserAsync(tenantId)).Denial);
    }

    [Theory]
    [InlineData("Trial", true)]
    [InlineData("Active", true)]
    [InlineData("PastDue", true)]
    [InlineData("Suspended", false)]
    [InlineData("Cancelled", false)]
    [InlineData("Expired", false)]
    [InlineData("SomethingNew", false)]
    public async Task Snapshot_StatusDecides_AndLegacyFieldsAreIgnored(string status, bool expected)
    {
        await using var db = CreateDb();
        // Legacy fields say the opposite of the snapshot.
        var tenantId = await SeedTenantAsync(db, isActive: !expected, status: expected ? "Suspended" : "Active", maxUsers: 1, maxDocuments: 1);
        await SetSnapshotAsync(db, tenantId, status);
        var service = Service(db, enforce: true);

        var access = await service.GetAccessAsync(tenantId);
        Assert.Equal(expected, access.MayWork);
        Assert.Equal(expected, access.MayWorkExactStatus); // one answer in snapshot mode
        Assert.Equal("Pro", access.PlanName);
        Assert.Equal(expected, (await service.GetAccessForAllTenantsAsync())[tenantId].MayWork);
        Assert.Equal(expected, (await service.CheckCanAddUserAsync(tenantId)).Allowed); // legacy MaxUsers=1 not applied
    }

    [Fact]
    public async Task Snapshot_BlockAfterPassed_Blocks_EvenWhenStatusAllowsWork()
    {
        await using var db = CreateDb();
        var tenantId = await SeedTenantAsync(db);
        var blockAfter = new DateTime(2026, 12, 15, 0, 0, 0, DateTimeKind.Utc);
        await SetSnapshotAsync(db, tenantId, "PastDue", blockAfter: blockAfter);

        Assert.True((await Service(db, true, blockAfter.AddSeconds(-1)).GetAccessAsync(tenantId)).MayWork);
        Assert.True((await Service(db, true, blockAfter).GetAccessAsync(tenantId)).MayWork);
        Assert.False((await Service(db, true, blockAfter.AddSeconds(1)).GetAccessAsync(tenantId)).MayWork);
        Assert.Equal(
            EntitlementDenial.TenantBlocked,
            (await Service(db, true, blockAfter.AddDays(1)).CheckCanCreateDocumentAsync(tenantId)).Denial);

        // Null blockAfter never blocks on time alone.
        var other = await SeedTenantAsync(db, username: "other");
        await SetSnapshotAsync(db, other, "Active", blockAfter: null);
        Assert.True((await Service(db, true, new DateTime(2099, 1, 1)).GetAccessAsync(other)).MayWork);
    }

    [Theory]
    [InlineData("{}", null, null)]                                              // absent = unlimited
    [InlineData("{\"max_users\":-1,\"max_documents_per_month\":-1}", null, null)] // -1 = unlimited
    [InlineData("{\"max_users\":3}", 3, null)]
    [InlineData("{\"max_documents_per_month\":10,\"unknown_key\":1}", null, 10)]
    [InlineData("{\"max_users\":0,\"max_documents_per_month\":0}", 0, 0)]        // zero is a real limit here
    [InlineData("not json", null, null)]
    public async Task Snapshot_LimitsComeFromTheSnapshot(string limitsJson, int? maxUsers, int? maxDocuments)
    {
        await using var db = CreateDb();
        var tenantId = await SeedTenantAsync(db, maxUsers: 99, maxDocuments: 99);
        await SetSnapshotAsync(db, tenantId, limits: limitsJson);

        var access = await Service(db, enforce: true).GetAccessAsync(tenantId);
        Assert.True(access.MayWork);
        Assert.Equal(maxUsers, access.MaxUsers);
        Assert.Equal(maxDocuments, access.MaxDocumentsPerMonth);
    }

    [Fact]
    public async Task Snapshot_LimitsAreEnforced()
    {
        await using var db = CreateDb();
        var tenantId = await SeedTenantAsync(db); // one active user
        await SetSnapshotAsync(db, tenantId, limits: "{\"max_users\":1,\"max_documents_per_month\":2}");
        var service = Service(db, enforce: true);

        var users = await service.CheckCanAddUserAsync(tenantId);
        Assert.Equal(EntitlementDenial.LimitReached, users.Denial);
        Assert.Equal("Pro", users.PlanName);
        Assert.Equal(1, users.Limit);

        AddDocuments(db, tenantId, 1, DateTime.UtcNow);
        await db.SaveChangesAsync();
        Assert.True((await service.CheckCanCreateDocumentAsync(tenantId)).Allowed);

        AddDocuments(db, tenantId, 1, DateTime.UtcNow);
        await db.SaveChangesAsync();
        Assert.Equal(EntitlementDenial.LimitReached, (await service.CheckCanCreateDocumentAsync(tenantId)).Denial);
    }

    [Fact]
    public async Task Snapshot_OwnerTenant_StaysOnItsOwnFields()
    {
        await using var db = CreateDb();
        await SeedTenantAsync(db, id: OwnerTenantId, username: "admin"); // never has an entitlement
        var service = Service(db, enforce: true);

        Assert.True((await service.GetAccessAsync(OwnerTenantId)).MayWork);
        Assert.True((await service.GetAccessForAllTenantsAsync())[OwnerTenantId].MayWork);
        Assert.True((await service.CheckCanCreateDocumentAsync(OwnerTenantId)).Allowed);
        Assert.True((await service.CheckCanAddUserAsync(OwnerTenantId)).Allowed);
    }

    [Fact]
    public async Task RecurringWorker_SnapshotMode_SkipsTenantWithoutEntitlement_AndUsesTheSnapshotLimit()
    {
        var dbName = Guid.NewGuid().ToString();
        var services = new ServiceCollection();
        services.AddDbContext<SenicBillingDbContext>(o => o.UseInMemoryDatabase(dbName));
        services.Configure<PlatformIntegrationOptions>(o => o.EnforceEntitlements = true);
        services.AddScoped<IEntitlementService, EntitlementService>();
        using var provider = services.BuildServiceProvider();

        Guid withoutEntitlement, limited;
        using (var scope = provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SenicBillingDbContext>();
            // Legacy fields: both Active with no plan limit, so legacy mode would generate all four.
            withoutEntitlement = await SeedTenantAsync(db, username: "none");
            limited = await SeedTenantAsync(db, username: "limited");
            await SetSnapshotAsync(db, limited, "Active", "{\"max_documents_per_month\":2}");

            foreach (var tenantId in new[] { withoutEntitlement, limited })
            {
                var source = new DocumentHeader
                {
                    Id = Guid.NewGuid(),
                    TenantId = tenantId,
                    DocumentType = DocumentType.TaxInvoice,
                    DocumentNumber = $"INV-{Guid.NewGuid():N}"[..12],
                    DocumentDate = DateTime.UtcNow,
                    CreatedAt = DateTime.UtcNow,
                    Status = DocumentStatus.Issued,
                    GrandTotal = 100m
                };
                db.DocumentHeaders.Add(source);
                for (var i = 0; i < 2; i++)
                {
                    db.RecurringInvoices.Add(new RecurringInvoice
                    {
                        Id = Guid.NewGuid(),
                        TenantId = tenantId,
                        SourceDocumentId = source.Id,
                        Frequency = "Monthly",
                        NextRunDate = DateTime.UtcNow.Date.AddDays(-1),
                        IsActive = true
                    });
                }
            }

            await db.SaveChangesAsync();
        }

        var worker = new SenicBilling.Infrastructure.BackgroundJobs.RecurringInvoiceWorker(
            provider, NullLogger<SenicBilling.Infrastructure.BackgroundJobs.RecurringInvoiceWorker>.Instance);
        Assert.Equal(1, await worker.ProcessDueRecurringInvoicesAsync(CancellationToken.None));

        using var verify = provider.CreateScope();
        var verifyDb = verify.ServiceProvider.GetRequiredService<SenicBillingDbContext>();
        Assert.Equal(1, await verifyDb.DocumentHeaders.CountAsync(d => d.TenantId == withoutEntitlement)); // blocked
        Assert.Equal(2, await verifyDb.DocumentHeaders.CountAsync(d => d.TenantId == limited));            // 1 + 1 up to the limit of 2
    }

    // ── the callers ask the service: login and users in both modes ──────────

    private static void UseEntitlements(ControllerBase controller, SenicBillingDbContext db, bool enforce, Guid? tenantId = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IEntitlementService>(Service(db, enforce));
        var http = new DefaultHttpContext { RequestServices = services.BuildServiceProvider() };
        if (tenantId.HasValue)
        {
            http.User = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim("tenantId", tenantId.Value.ToString()),
                new Claim(ClaimTypes.Name, "boss"),
                new Claim(ClaimTypes.Role, "Admin")
            ], "TestAuth"));
        }

        controller.ControllerContext = new ControllerContext { HttpContext = http };
    }

    private static async Task<int> LoginStatusAsync(SenicBillingDbContext db, bool? enforce, string username)
    {
        var controller = new AuthController(db, new JwtTokenService(CreateConfiguration()));
        if (enforce.HasValue) UseEntitlements(controller, db, enforce.Value);
        var result = await controller.Login(new LoginRequest(username, "pass-1234"), CancellationToken.None);
        return Assert.IsAssignableFrom<ObjectResult>(result.Result).StatusCode ?? 200;
    }

    [Fact]
    public async Task Login_LegacyMode_BlocksOnlySuspendedOrInactiveTenants()
    {
        await using var db = CreateDb();
        await SeedTenantAsync(db, username: "ok");
        await SeedTenantAsync(db, status: "Suspended", username: "suspended");
        await SeedTenantAsync(db, isActive: false, username: "inactive");

        foreach (var enforce in new bool?[] { null, false }) // no service registered, or the switch off
        {
            Assert.Equal(200, await LoginStatusAsync(db, enforce, "ok")); // no entitlement needed
            Assert.Equal(403, await LoginStatusAsync(db, enforce, "suspended"));
            Assert.Equal(403, await LoginStatusAsync(db, enforce, "inactive"));
        }
    }

    [Fact]
    public async Task Login_SnapshotMode_NeedsAWorkingEntitlement_ExceptPlatformAdmins()
    {
        await using var db = CreateDb();
        var withoutEntitlement = await SeedTenantAsync(db, username: "none");
        var active = await SeedTenantAsync(db, status: "Suspended", isActive: false, username: "active");
        var expired = await SeedTenantAsync(db, username: "expired");
        await SeedTenantAsync(db, id: OwnerTenantId, username: "admin");
        await SetSnapshotAsync(db, active, "Active");
        await SetSnapshotAsync(db, expired, "Expired");
        db.AppUsers.AddRange(
            new AppUser
            {
                Id = Guid.NewGuid(), TenantId = withoutEntitlement, Username = "misplaced", DisplayName = "Misplaced",
                PasswordHash = PasswordHasher.HashPassword("pass-1234"), Role = "SuperAdmin", IsActive = true
            },
            new AppUser
            {
                Id = Guid.NewGuid(), TenantId = OwnerTenantId, Username = "root", DisplayName = "Root",
                PasswordHash = PasswordHasher.HashPassword("pass-1234"), Role = "SuperAdmin", IsActive = true
            });
        await db.SaveChangesAsync();

        Assert.Equal(403, await LoginStatusAsync(db, true, "none"));
        Assert.Equal(200, await LoginStatusAsync(db, true, "active"));
        Assert.Equal(403, await LoginStatusAsync(db, true, "expired"));
        Assert.Equal(200, await LoginStatusAsync(db, true, "admin")); // platform-owner tenant
        Assert.Equal(200, await LoginStatusAsync(db, true, "root"));
        Assert.Equal(403, await LoginStatusAsync(db, true, "misplaced")); // the role counts only in the owner tenant
    }

    [Fact]
    public async Task InviteUser_AsksTheService_InBothModes()
    {
        await using var db = CreateDb();
        var tenantId = await SeedTenantAsync(db, maxUsers: 1); // legacy plan: 1 user, already used
        await SetSnapshotAsync(db, tenantId, limits: "{\"max_users\":2}");
        var request = new RegisterRequest("second", "secret123", "Second", null, "User");

        var legacy = new TenantUsersController(db);
        UseEntitlements(legacy, db, enforce: false, tenantId);
        var refused = Assert.IsType<BadRequestObjectResult>(await legacy.InviteUser(request, CancellationToken.None));
        Assert.Contains("Legacy Plan (1 บัญชี)", Assert.IsType<ApiResponse<object>>(refused.Value).Message);

        var snapshot = new TenantUsersController(db);
        UseEntitlements(snapshot, db, enforce: true, tenantId);
        Assert.IsType<OkObjectResult>(await snapshot.InviteUser(request, CancellationToken.None));

        var third = new RegisterRequest("third", "secret123", "Third", null, "User");
        var full = Assert.IsType<BadRequestObjectResult>(await snapshot.InviteUser(third, CancellationToken.None));
        Assert.Contains("Pro (2 บัญชี)", Assert.IsType<ApiResponse<object>>(full.Value).Message);
    }

    // ── demo login ──────────────────────────────────────────────────────────

    private static AuthController DemoController(SenicBillingDbContext db, string? flag, string environment) =>
        new(db,
            new JwtTokenService(CreateConfiguration()),
            emailService: null,
            configuration: CreateConfiguration(("Auth:DemoLoginEnabled", flag)),
            accountingService: null,
            environment: new HostingEnvironment { EnvironmentName = environment });

    [Fact]
    public async Task DemoLogin_IsOffByDefault_AndCannotBeEnabledOutsideDevelopment()
    {
        await using var db = CreateDb();
        await SeedTenantAsync(db, id: OwnerTenantId, username: "admin");

        // No configuration at all (the constructor older code uses).
        var bare = new AuthController(db, new JwtTokenService(CreateConfiguration()));
        Assert.IsType<NotFoundResult>((await bare.DemoLogin(CancellationToken.None)).Result);

        foreach (var (flag, environment) in new[]
                 {
                     ((string?)null, "Development"),   // not enabled
                     ("false", "Development"),
                     ("true", "Production"),           // enabled, but never outside Development
                     ("true", "Staging")
                 })
        {
            var controller = DemoController(db, flag, environment);
            Assert.IsType<NotFoundResult>((await controller.DemoLogin(CancellationToken.None)).Result);

            var config = Assert.IsType<OkObjectResult>((await controller.GetClientConfig(CancellationToken.None)).Result);
            Assert.False(Assert.IsType<ApiResponse<AuthClientConfig>>(config.Value).Data!.DemoLoginEnabled);
        }
    }

    [Fact]
    public async Task DemoLogin_Works_OnlyInDevelopmentWithTheFlag()
    {
        await using var db = CreateDb();
        await SeedTenantAsync(db, id: OwnerTenantId, username: "admin");
        var controller = DemoController(db, "true", "Development");

        var config = Assert.IsType<OkObjectResult>((await controller.GetClientConfig(CancellationToken.None)).Result);
        Assert.True(Assert.IsType<ApiResponse<AuthClientConfig>>(config.Value).Data!.DemoLoginEnabled);

        var login = Assert.IsType<OkObjectResult>((await controller.DemoLogin(CancellationToken.None)).Result);
        Assert.True(Assert.IsType<ApiResponse<LoginResponse>>(login.Value).Data!.User.IsPlatformAdmin);
    }
}
