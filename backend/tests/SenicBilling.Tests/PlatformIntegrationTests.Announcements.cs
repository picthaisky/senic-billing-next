using System.Net;
using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.Extensions.DependencyInjection;
using SenicBilling.API.Controllers;
using SenicBilling.API.Controllers.SuperAdmin;
using SenicBilling.API.PlatformIntegration;
using SenicBilling.Application.DTOs;
using SenicBilling.Domain.Entities;
using SenicBilling.Infrastructure.Data;
using SenicBilling.Infrastructure.Migrations;

namespace SenicBilling.Tests;

/// <summary>
/// Platform announcements: listAnnouncements / putAnnouncement / deleteAnnouncement of
/// contracts/product-integration.v1.yaml, what tenant users get from GET /api/announcements/active,
/// and the separation from the announcements this product's own Super Admins make.
/// </summary>
public partial class PlatformIntegrationTests
{
    private static readonly DateTime AnnouncementStart = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);

    private static AnnouncementDto AnnouncementBody(
        Guid id,
        long version = 1,
        string title = "Maintenance tonight",
        string message = "02:00-02:30 ICT\nSigning in is paused.",
        string severity = "Warning",
        DateTime? startsAt = null,
        DateTime? endsAt = null,
        IEnumerable<string>? planCodes = null,
        IEnumerable<Guid>? tenantIds = null) => new()
    {
        Id = id,
        Version = version,
        Title = title,
        Message = message,
        Severity = severity,
        StartsAt = startsAt ?? AnnouncementStart,
        EndsAt = endsAt,
        Audience = new AnnouncementAudienceBodyDto
        {
            PlanCodes = (planCodes ?? []).Select(c => (string?)c).ToList(),
            TenantIds = (tenantIds ?? []).Select(t => (string?)t.ToString()).ToList()
        }
    };

    /// <summary>An announcement as this product's Super Admin console makes it (and as every row was before).</summary>
    private static PlatformAnnouncement LocalAnnouncement(Guid? id = null, string title = "Local notice", DateTime? endsAt = null) => new()
    {
        Id = id ?? Guid.NewGuid(),
        Title = title,
        Message = "From the Super Admin console",
        Severity = "Info",
        IsActive = true,
        EndsAt = endsAt,
        CreatedBy = "superadmin",
        CreatedAt = DateTime.UtcNow
    };

    private static JsonSerializerOptions ApiJson()
    {
        // The API's JSON options (Program.cs).
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };
        options.Converters.Add(new JsonStringEnumConverter());
        return options;
    }

    private static async Task SetPlanAsync(SenicBillingDbContext db, Guid tenantId, string planCode)
    {
        db.TenantEntitlements.Add(new TenantEntitlement
        {
            TenantId = tenantId, Version = 1, Status = "Active", PlanCode = planCode, PlanName = planCode,
            LimitsJson = "{}", FeaturesJson = "[]", IssuedAt = DateTime.UtcNow, ReceivedAt = DateTime.UtcNow
        });
        await db.SaveChangesAsync();
    }

    private static AnnouncementsController TenantAnnouncements(
        SenicBillingDbContext db, Guid? tenantId, DateTime now, string? queryString = null)
    {
        var claims = new List<Claim> { new(ClaimTypes.Name, "boss"), new(ClaimTypes.Role, "User") };
        if (tenantId.HasValue) claims.Add(new Claim("tenantId", tenantId.Value.ToString()));

        var http = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims, "TestAuth")) };
        if (queryString is not null) http.Request.QueryString = new QueryString(queryString);

        return new AnnouncementsController(db, new FixedClock(now))
        {
            ControllerContext = new ControllerContext { HttpContext = http }
        };
    }

    private static async Task<List<PlatformAnnouncementDto>> ActiveForAsync(
        SenicBillingDbContext db, Guid? tenantId, DateTime now, string? queryString = null)
    {
        var result = await TenantAnnouncements(db, tenantId, now, queryString).GetActive(CancellationToken.None);
        var ok = Assert.IsType<OkObjectResult>(result.Result);
        return Assert.IsType<ApiResponse<List<PlatformAnnouncementDto>>>(ok.Value).Data!;
    }

    private static async Task<List<string>> ActiveTitlesAsync(SenicBillingDbContext db, Guid? tenantId, DateTime now) =>
        (await ActiveForAsync(db, tenantId, now)).Select(a => a.Title).Order(StringComparer.Ordinal).ToList();

    private static async Task<AnnouncementDto> PutAsync(PlatformIntegrationController controller, AnnouncementDto body) =>
        OkValue<AnnouncementDto>(await controller.PutAnnouncement(body.Id!.Value, body, CancellationToken.None));

    // ── the gate ────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("/internal/platform/v1/announcements")]
    [InlineData("/internal/platform/v1/announcements/7f0c1a52-3c1e-4c7a-9d0e-5b8a2f8e9a11")]
    public async Task Announcements_PassTheSameFourChecksAsEveryIntegrationEndpoint(string path)
    {
        var publicPort = await RunMiddlewareAsync(ConfiguredOptions(), PublicPort, PlatformAddress, path, ServiceKey);
        Assert.Equal(404, publicPort.StatusCode);
        Assert.False(publicPort.ReachedApp);

        var stranger = await RunMiddlewareAsync(ConfiguredOptions(), InternalPort, IPAddress.Parse("172.30.0.99"), path, ServiceKey);
        Assert.Equal(404, stranger.StatusCode);
        Assert.False(stranger.ReachedApp);

        var noKey = await RunMiddlewareAsync(ConfiguredOptions(), InternalPort, PlatformAddress, path);
        Assert.Equal(401, noKey.StatusCode);
        Assert.False(noKey.ReachedApp);

        var off = ConfiguredOptions();
        off.KeyHashes = [];
        Assert.Equal(404, (await RunMiddlewareAsync(off, InternalPort, PlatformAddress, path, ServiceKey)).StatusCode);

        var allowed = await RunMiddlewareAsync(
            ConfiguredOptions(), InternalPort, PlatformAddress, path, ServiceKey,
            ctx => ctx.Request.Headers[PlatformAccessPolicy.ActorHeader] = "anna@senic.example");
        Assert.True(allowed.ReachedApp);
        Assert.Equal("anna@senic.example", allowed.Context.Items[PlatformAccessMiddleware.ActorItemKey]);
    }

    [Fact]
    public void Announcements_AreActionsOfTheIntegrationController_BehindItsSecondLock()
    {
        var controller = typeof(PlatformIntegrationController);
        Assert.Contains(controller.GetCustomAttributes(inherit: true), a => a is PlatformAuthorizedAttribute);
        Assert.Contains(controller.GetCustomAttributes(inherit: true), a => a is RouteAttribute { Template: "internal/platform/v1" });

        var actions = new Dictionary<string, (Type Verb, string Template)>
        {
            [nameof(PlatformIntegrationController.ListAnnouncements)] = (typeof(HttpGetAttribute), "announcements"),
            [nameof(PlatformIntegrationController.PutAnnouncement)] = (typeof(HttpPutAttribute), "announcements/{announcementId:guid}"),
            [nameof(PlatformIntegrationController.DeleteAnnouncement)] = (typeof(HttpDeleteAttribute), "announcements/{announcementId:guid}")
        };
        foreach (var (name, (verb, template)) in actions)
        {
            var method = controller.GetMethod(name, BindingFlags.Public | BindingFlags.Instance)!;
            Assert.Equal(controller, method.DeclaringType);
            var http = Assert.Single(method.GetCustomAttributes<HttpMethodAttribute>());
            Assert.IsType(verb, http);
            Assert.Equal(template, http.Template);
            Assert.Empty(method.GetCustomAttributes<AllowAnonymousAttribute>()); // nothing reopens the gate per action
        }
    }

    // ── putAnnouncement ─────────────────────────────────────────────────────

    [Fact]
    public async Task PutAnnouncement_Creates_AnswersWhatItHolds_AndTheAuditNamesTheActor()
    {
        await using var db = CreateDb();
        var controller = CreateController(db, actor: "anna@senic.example");
        var id = Guid.NewGuid();
        var tenant = Guid.NewGuid();
        var body = AnnouncementBody(
            id,
            message: "<script>alert('x')</script>\nline two",
            startsAt: AnnouncementStart.AddTicks(1234567), // finer than PostgreSQL keeps
            endsAt: AnnouncementStart.AddDays(2),
            planCodes: ["pro"],
            tenantIds: [tenant]);

        var held = await PutAsync(controller, body);

        Assert.Equal(id, held.Id);
        Assert.Equal(1, held.Version);
        Assert.Equal("Maintenance tonight", held.Title);
        Assert.Equal("<script>alert('x')</script>\nline two", held.Message); // stored as sent: plain text
        Assert.Equal("Warning", held.Severity);
        Assert.Equal(AnnouncementStart.AddTicks(1234560), held.StartsAt); // microseconds
        Assert.Equal(DateTimeKind.Utc, held.StartsAt!.Value.Kind);
        Assert.Equal(AnnouncementStart.AddDays(2), held.EndsAt);
        Assert.Equal(["pro"], held.Audience!.PlanCodes!);
        Assert.Equal([tenant.ToString()], held.Audience.TenantIds!);

        var row = await db.PlatformAnnouncements.AsNoTracking().SingleAsync();
        Assert.Equal(AnnouncementSource.Platform, row.Source);
        Assert.Equal(1, row.PlatformVersion);
        Assert.True(row.IsActive);
        Assert.Equal("platform:anna@senic.example", row.CreatedBy);

        var audit = await db.AuditLogs.SingleAsync(a => a.Action == "PlatformPutAnnouncement");
        Assert.Equal("platform:anna@senic.example", audit.Username);
        Assert.Equal(nameof(PlatformAnnouncement), audit.EntityName);
        Assert.Equal(id.ToString(), audit.EntityId);
        Assert.Equal(OwnerTenantId, audit.TenantId); // platform-wide, so filed under the platform-owner tenant
        Assert.Null(audit.OldValues);
        Assert.Contains("corr-1", audit.NewValues);

        // The same call again: the same answer, byte for byte, and nothing written.
        var repeat = await PutAsync(controller, body);
        Assert.Equal(JsonSerializer.Serialize(held, ApiJson()), JsonSerializer.Serialize(repeat, ApiJson()));
        Assert.Equal(1, await db.AuditLogs.CountAsync());

        // endsAt is written as an explicit null when the announcement is open-ended.
        var openEnded = await PutAsync(controller, AnnouncementBody(Guid.NewGuid()));
        Assert.Contains("\"endsAt\":null", JsonSerializer.Serialize(openEnded, ApiJson()));
    }

    [Fact]
    public async Task PutAnnouncement_KeepsTheHighestVersion()
    {
        await using var db = CreateDb();
        var controller = CreateController(db);
        var id = Guid.NewGuid();

        var v2 = await PutAsync(controller, AnnouncementBody(id, 2, title: "Second"));
        Assert.Equal(2, v2.Version);

        // Lower version: nothing changes, the answer is what is held.
        var stale = await PutAsync(controller, AnnouncementBody(id, 1, title: "First", severity: "Critical"));
        Assert.Equal(2, stale.Version);
        Assert.Equal("Second", stale.Title);
        Assert.Equal("Warning", stale.Severity);

        // Equal version with a different body: nothing changes either.
        var same = await PutAsync(controller, AnnouncementBody(id, 2, title: "Second, edited", planCodes: ["basic"]));
        Assert.Equal("Second", same.Title);
        Assert.Empty(same.Audience!.PlanCodes!);
        Assert.Equal(1, await db.AuditLogs.CountAsync(a => a.Action == "PlatformPutAnnouncement"));

        // A higher version replaces everything.
        var tenant = Guid.NewGuid();
        var v3 = await PutAsync(controller, AnnouncementBody(
            id, 3, title: "Third", message: "Done", severity: "Info",
            startsAt: AnnouncementStart.AddHours(1), endsAt: AnnouncementStart.AddHours(5), planCodes: ["basic"], tenantIds: [tenant]));
        Assert.Equal(3, v3.Version);
        Assert.Equal("Third", v3.Title);

        var row = await db.PlatformAnnouncements.AsNoTracking().SingleAsync();
        Assert.Equal(3, row.PlatformVersion);
        Assert.Equal("Done", row.Message);
        Assert.Equal("Info", row.Severity);
        Assert.Equal(AnnouncementStart.AddHours(5), row.EndsAt);
        Assert.Equal(["basic"], row.AudiencePlanCodes);
        Assert.Equal([tenant], row.AudienceTenantIds);
        Assert.NotNull(row.UpdatedAt);

        var audits = await db.AuditLogs.Where(a => a.Action == "PlatformPutAnnouncement").OrderBy(a => a.Timestamp).ToListAsync();
        Assert.Equal(2, audits.Count);
        Assert.Contains("Second", audits[1].OldValues);
        Assert.All(audits, a => Assert.Equal("platform:ops@senic.example", a.Username));

        var listed = OkValue<AnnouncementListDto>(await controller.ListAnnouncements(CancellationToken.None));
        Assert.Equal(3, Assert.Single(listed.Items).Version);
    }

    [Fact]
    public async Task PutAnnouncement_ValidatesTheBodyAgainstTheSchema()
    {
        await using var db = CreateDb();
        var controller = CreateController(db);
        var id = Guid.NewGuid();

        async Task Rejected(AnnouncementDto? body, string code = "validation_failed", Guid? path = null) =>
            AssertProblem(await controller.PutAnnouncement(path ?? id, body, CancellationToken.None), 400, code);

        AnnouncementDto With(Action<AnnouncementDto> change)
        {
            var body = AnnouncementBody(id);
            change(body);
            return body;
        }

        await Rejected(null, "invalid_request");
        await Rejected(AnnouncementBody(Guid.Empty), path: Guid.Empty);
        await Rejected(With(b => b.Id = null));
        await Rejected(With(b => b.Id = Guid.NewGuid()));           // not the id of the path
        await Rejected(With(b => b.Version = null));
        await Rejected(With(b => b.Version = 0));                   // minimum 1
        await Rejected(With(b => b.Title = null));
        await Rejected(With(b => b.Title = ""));                    // minLength 1
        await Rejected(With(b => b.Title = new string('t', 201)));  // maxLength 200
        await Rejected(With(b => b.Title = "a\0b"));
        await Rejected(With(b => b.Message = ""));
        await Rejected(With(b => b.Message = new string('m', 2001))); // maxLength 2000
        await Rejected(With(b => b.Severity = null));
        await Rejected(With(b => b.Severity = "info"));              // the enum is case-sensitive
        await Rejected(With(b => b.Severity = "Urgent"));
        await Rejected(With(b => b.StartsAt = null));
        await Rejected(With(b => b.Audience = null));
        await Rejected(With(b => b.Audience!.PlanCodes = null));
        await Rejected(With(b => b.Audience!.TenantIds = null));
        await Rejected(With(b => b.Audience!.PlanCodes = Enumerable.Range(0, 101).Select(i => (string?)$"p{i}").ToList())); // maxItems 100
        await Rejected(With(b => b.Audience!.PlanCodes = [new string('p', 51)]));            // maxLength 50
        await Rejected(With(b => b.Audience!.PlanCodes = [null]));
        await Rejected(With(b => b.Audience!.TenantIds = ["not-a-uuid"]));
        await Rejected(With(b => b.Audience!.TenantIds = [null]));
        await Rejected(With(b => b.Audience!.TenantIds =
            Enumerable.Range(0, 1001).Select(_ => (string?)Guid.NewGuid().ToString()).ToList())); // maxItems 1000

        Assert.Equal(0, await db.PlatformAnnouncements.CountAsync());
        Assert.Equal(0, await db.AuditLogs.CountAsync());

        // The limits themselves are allowed, counted in characters (code points) as the schema counts them.
        var atLimits = With(b =>
        {
            b.Title = string.Concat(Enumerable.Repeat("📢", 200)); // 400 UTF-16 units, 200 characters
            b.Message = new string('m', 2000);
            b.Severity = "Critical";
            b.Audience!.PlanCodes = Enumerable.Range(0, 100).Select(_ => (string?)new string('p', 50)).ToList();
            b.Audience!.TenantIds = Enumerable.Range(0, 1000).Select(_ => (string?)Guid.NewGuid().ToString()).ToList();
        });
        Assert.Equal(1, (await PutAsync(controller, atLimits)).Version);
    }

    [Fact]
    public async Task PutAnnouncement_AcceptsTextMadeOnlyOfSpacesOrLineBreaks_AsTheSchemaDoes()
    {
        // The schema asks only for minLength 1 (and maxLength): "   " and "\n" are valid bodies, so a
        // product that refused them would answer 400 to every retry of a body other products accept.
        await using var db = CreateDb();
        var controller = CreateController(db);
        var id = Guid.NewGuid();

        var answer = await PutAsync(controller, AnnouncementBody(id, title: "   ", message: "\n"));
        Assert.Equal("   ", answer.Title);
        Assert.Equal("\n", answer.Message);

        var stored = await db.PlatformAnnouncements.AsNoTracking().SingleAsync(a => a.Id == id);
        Assert.Equal(AnnouncementSource.Platform, stored.Source);
        Assert.Equal("   ", stored.Title);
        Assert.Equal("\n", stored.Message);

        // A repeat is answered with what is held, not refused.
        var repeated = await PutAsync(controller, AnnouncementBody(id, title: "   ", message: "\n"));
        Assert.Equal(1, repeated.Version);
        Assert.Equal("   ", repeated.Title);
    }

    // ── deleteAnnouncement / listAnnouncements ──────────────────────────────

    [Fact]
    public async Task DeleteAnnouncement_IsIdempotent_AndAnUnknownIdIs204()
    {
        await using var db = CreateDb();
        var controller = CreateController(db);
        var id = Guid.NewGuid();
        await PutAsync(controller, AnnouncementBody(id, 4));

        Assert.IsType<NoContentResult>(await controller.DeleteAnnouncement(id, CancellationToken.None));
        Assert.False(await db.PlatformAnnouncements.AnyAsync());
        Assert.Empty(OkValue<AnnouncementListDto>(await controller.ListAnnouncements(CancellationToken.None)).Items);

        Assert.IsType<NoContentResult>(await controller.DeleteAnnouncement(id, CancellationToken.None));
        Assert.IsType<NoContentResult>(await controller.DeleteAnnouncement(Guid.NewGuid(), CancellationToken.None));

        var audit = await db.AuditLogs.SingleAsync(a => a.Action == "PlatformDeleteAnnouncement");
        Assert.Equal("platform:ops@senic.example", audit.Username);
        Assert.Equal(id.ToString(), audit.EntityId);
        Assert.Contains("Maintenance tonight", audit.OldValues);

        // Create or replace: the id can be put again after it was withdrawn.
        Assert.Equal(1, (await PutAsync(controller, AnnouncementBody(id, 1))).Version);
    }

    [Fact]
    public async Task PlatformCalls_NeverListChangeOrDeleteTheProductsOwnAnnouncements()
    {
        await using var db = CreateDb();
        var localId = Guid.NewGuid();
        db.PlatformAnnouncements.AddRange(LocalAnnouncement(localId, "Ours"), LocalAnnouncement(title: "Also ours"));
        await db.SaveChangesAsync();
        var controller = CreateController(db);

        Assert.Empty(OkValue<AnnouncementListDto>(await controller.ListAnnouncements(CancellationToken.None)).Items);

        // Same id as a local announcement: refused, the local row stays exactly as it was.
        AssertProblem(await controller.PutAnnouncement(localId, AnnouncementBody(localId, 9, title: "Taken over"), CancellationToken.None),
            400, "validation_failed");
        Assert.IsType<NoContentResult>(await controller.DeleteAnnouncement(localId, CancellationToken.None));

        var local = await db.PlatformAnnouncements.AsNoTracking().SingleAsync(a => a.Id == localId);
        Assert.Equal("Ours", local.Title);
        Assert.Equal(AnnouncementSource.Local, local.Source);
        Assert.Null(local.PlatformVersion);
        Assert.False(await db.AuditLogs.AnyAsync(a => a.EntityId == localId.ToString()));

        // The platform's own announcement sits next to them; the list shows only that one.
        var platformId = Guid.NewGuid();
        await PutAsync(controller, AnnouncementBody(platformId));
        var listed = OkValue<AnnouncementListDto>(await controller.ListAnnouncements(CancellationToken.None));
        Assert.Equal(platformId, Assert.Single(listed.Items).Id);
        Assert.Equal(2, await db.PlatformAnnouncements.CountAsync(a => a.Source == AnnouncementSource.Local));
    }

    [Fact]
    public async Task ListAnnouncements_ReturnsEveryPlatformAnnouncement_WhateverItsWindow()
    {
        await using var db = CreateDb();
        var controller = CreateController(db);
        var past = AnnouncementBody(Guid.NewGuid(), startsAt: AnnouncementStart.AddYears(-1), endsAt: AnnouncementStart.AddYears(-1).AddDays(1));
        var future = AnnouncementBody(Guid.NewGuid(), startsAt: AnnouncementStart.AddYears(1));
        await PutAsync(controller, future);
        await PutAsync(controller, past);

        var listed = OkValue<AnnouncementListDto>(await controller.ListAnnouncements(CancellationToken.None));
        Assert.Equal([past.Id, future.Id], listed.Items.Select(i => i.Id));
        Assert.Contains("\"items\":[", JsonSerializer.Serialize(listed, ApiJson()));
    }

    // ── races ───────────────────────────────────────────────────────────────

    /// <summary>Lets another caller write the same announcement just before this save goes through.</summary>
    private sealed class AnnouncementRaceInterceptor(string databaseName, Guid id, Func<SenicBillingDbContext, Task> otherCaller, bool insertRace)
        : SaveChangesInterceptor
    {
        private bool _fired;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            var writes = eventData.Context!.ChangeTracker.Entries<PlatformAnnouncement>()
                .Any(e => e.Entity.Id == id && e.State is EntityState.Added or EntityState.Modified);
            if (_fired || !writes) return result;

            _fired = true;
            await using (var other = CreateDb(databaseName))
                await otherCaller(other);

            // A real database refuses the second insert of the same key; the in-memory one needs telling.
            if (insertRace)
                throw new DbUpdateException("23505: duplicate key value violates unique constraint \"PK_PlatformAnnouncements\"");
            return result;
        }
    }

    [Theory]
    [InlineData(5, 3, 5, "Got there first")] // the other push was newer: it stays
    [InlineData(2, 3, 3, "Mine")]            // the other push was older: this one replaces it
    public async Task PutAnnouncement_TwoPushesCreateTheSameId_TheVersionRuleStillDecides(
        long otherVersion, long myVersion, long expectedVersion, string expectedTitle)
    {
        var dbName = Guid.NewGuid().ToString();
        var id = Guid.NewGuid();
        var interceptor = new AnnouncementRaceInterceptor(dbName, id, async other =>
        {
            other.PlatformAnnouncements.Add(new PlatformAnnouncement
            {
                Id = id, Source = AnnouncementSource.Platform, PlatformVersion = otherVersion,
                Title = "Got there first", Message = "m", Severity = "Info", StartsAt = AnnouncementStart
            });
            await other.SaveChangesAsync();
        }, insertRace: true);

        await using (var db = CreateDb(dbName, interceptor))
        {
            var held = await PutAsync(CreateController(db), AnnouncementBody(id, myVersion, title: "Mine"));
            Assert.Equal(expectedVersion, held.Version);
            Assert.Equal(expectedTitle, held.Title);
        }

        await using var check = CreateDb(dbName);
        var row = await check.PlatformAnnouncements.SingleAsync();
        Assert.Equal(expectedVersion, row.PlatformVersion);
        Assert.Equal(expectedTitle, row.Title);
    }

    [Fact]
    public async Task PutAnnouncement_ANewerEditSavedMeanwhile_IsNeverOverwrittenByAnOlderOne()
    {
        var dbName = Guid.NewGuid().ToString();
        var id = Guid.NewGuid();
        await using (var seed = CreateDb(dbName))
            await PutAsync(CreateController(seed), AnnouncementBody(id, 1, title: "v1"));

        // This call read v1 and is about to write v2 when another call saves v3.
        var interceptor = new AnnouncementRaceInterceptor(dbName, id, async other =>
        {
            var row = await other.PlatformAnnouncements.SingleAsync(a => a.Id == id);
            row.PlatformVersion = 3;
            row.Title = "v3";
            await other.SaveChangesAsync();
        }, insertRace: false);

        await using (var db = CreateDb(dbName, interceptor))
        {
            var held = await PutAsync(CreateController(db), AnnouncementBody(id, 2, title: "v2"));
            Assert.Equal(3, held.Version);
            Assert.Equal("v3", held.Title);
        }

        await using var check = CreateDb(dbName);
        Assert.Equal("v3", (await check.PlatformAnnouncements.SingleAsync()).Title);
    }

    // ── what tenant users see: GET /api/announcements/active ────────────────

    [Fact]
    public async Task Active_Audience_Everyone_Plan_Tenant_AndNoEntitlementMatchesOnlyTheTenantId()
    {
        await using var db = CreateDb();
        var proTenant = await SeedTenantAsync(db, username: "pro");
        var basicTenant = await SeedTenantAsync(db, username: "basic");
        var noEntitlement = await SeedTenantAsync(db, username: "none");
        await SetPlanAsync(db, proTenant, "pro");
        await SetPlanAsync(db, basicTenant, "basic");
        db.PlatformAnnouncements.Add(LocalAnnouncement(title: "local"));
        await db.SaveChangesAsync();

        var controller = CreateController(db);
        await PutAsync(controller, AnnouncementBody(Guid.NewGuid(), title: "everyone"));
        await PutAsync(controller, AnnouncementBody(Guid.NewGuid(), title: "pro plan", planCodes: ["pro"]));
        await PutAsync(controller, AnnouncementBody(Guid.NewGuid(), title: "basic plan or the pro tenant", planCodes: ["basic"], tenantIds: [proTenant]));
        await PutAsync(controller, AnnouncementBody(Guid.NewGuid(), title: "the tenant without entitlement", tenantIds: [noEntitlement]));
        await PutAsync(controller, AnnouncementBody(Guid.NewGuid(), title: "a plan nobody has", planCodes: ["enterprise"]));

        var now = AnnouncementStart.AddHours(1);
        Assert.Equal(["basic plan or the pro tenant", "everyone", "local", "pro plan"], await ActiveTitlesAsync(db, proTenant, now));
        Assert.Equal(["basic plan or the pro tenant", "everyone", "local"], await ActiveTitlesAsync(db, basicTenant, now));
        Assert.Equal(["everyone", "local", "the tenant without entitlement"], await ActiveTitlesAsync(db, noEntitlement, now));

        // The plan of the CURRENT entitlement decides: the pro tenant moves to basic.
        var basicEntitlement = EntitlementBody(2);
        basicEntitlement.PlanCode = "basic";
        await controller.PutEntitlement(proTenant, basicEntitlement, CancellationToken.None);
        Assert.Equal(["basic plan or the pro tenant", "everyone", "local"], await ActiveTitlesAsync(db, proTenant, now));
    }

    [Fact]
    public async Task Active_TimeWindow_StartsAtIncluded_EndsAtExcluded_NullEndsAtOpenEnded()
    {
        await using var db = CreateDb();
        var tenant = await SeedTenantAsync(db);
        var end = AnnouncementStart.AddHours(1);
        var controller = CreateController(db);
        await PutAsync(controller, AnnouncementBody(Guid.NewGuid(), title: "window", endsAt: end));
        await PutAsync(controller, AnnouncementBody(Guid.NewGuid(), title: "open-ended"));

        Assert.Empty(await ActiveTitlesAsync(db, tenant, AnnouncementStart.AddTicks(-10)));
        Assert.Equal(["open-ended", "window"], await ActiveTitlesAsync(db, tenant, AnnouncementStart));
        Assert.Equal(["open-ended", "window"], await ActiveTitlesAsync(db, tenant, end.AddTicks(-10)));
        Assert.Equal(["open-ended"], await ActiveTitlesAsync(db, tenant, end));
        Assert.Equal(["open-ended"], await ActiveTitlesAsync(db, tenant, AnnouncementStart.AddYears(10)));

        // Withdrawn: gone at once.
        var withdrawn = Guid.NewGuid();
        await PutAsync(controller, AnnouncementBody(withdrawn, title: "withdrawn"));
        await controller.DeleteAnnouncement(withdrawn, CancellationToken.None);
        Assert.Equal(["open-ended"], await ActiveTitlesAsync(db, tenant, end));
    }

    [Fact]
    public async Task Active_NeverShowsAnotherTenantsOrAnOutOfWindowAnnouncement_AndTheTenantComesFromTheToken()
    {
        await using var db = CreateDb();
        var mine = await SeedTenantAsync(db, username: "mine");
        var other = await SeedTenantAsync(db, username: "other");
        await SetPlanAsync(db, other, "pro");
        var controller = CreateController(db);
        await PutAsync(controller, AnnouncementBody(Guid.NewGuid(), title: "for the other tenant", tenantIds: [other]));
        await PutAsync(controller, AnnouncementBody(Guid.NewGuid(), title: "for the other tenant's plan", planCodes: ["pro"]));
        await PutAsync(controller, AnnouncementBody(Guid.NewGuid(), title: "ended", endsAt: AnnouncementStart.AddMinutes(30)));
        await PutAsync(controller, AnnouncementBody(Guid.NewGuid(), title: "not yet", startsAt: AnnouncementStart.AddDays(1)));
        var now = AnnouncementStart.AddHours(1);

        Assert.Empty(await ActiveForAsync(db, mine, now));
        // Naming another tenant in the request changes nothing: only the token counts.
        Assert.Empty(await ActiveForAsync(db, mine, now, $"?tenantId={other}"));
        Assert.Equal(["for the other tenant", "for the other tenant's plan"], await ActiveTitlesAsync(db, other, now));
        // A token without a tenant gets no platform announcement at all.
        await PutAsync(controller, AnnouncementBody(Guid.NewGuid(), title: "everyone"));
        Assert.Empty(await ActiveForAsync(db, null, now));
        Assert.Equal(["everyone"], await ActiveTitlesAsync(db, mine, now));

        var parameters = typeof(AnnouncementsController).GetMethod(nameof(AnnouncementsController.GetActive))!.GetParameters();
        Assert.Equal([typeof(CancellationToken)], parameters.Select(p => p.ParameterType));
    }

    [Fact]
    public async Task Active_PlatformAnnouncement_ShowsSourceAndVersion_ButNeverTheAudienceOrWhoSentIt()
    {
        await using var db = CreateDb();
        var mine = await SeedTenantAsync(db, username: "mine");
        var other = await SeedTenantAsync(db, username: "other");
        var id = Guid.NewGuid();
        var controller = CreateController(db, actor: "anna@senic.example");
        await PutAsync(controller, AnnouncementBody(id, 7, title: "two tenants", tenantIds: [mine, other], planCodes: ["secret-plan"]));

        var item = Assert.Single(await ActiveForAsync(db, mine, AnnouncementStart));
        Assert.Equal(id, item.Id);
        Assert.Equal("Platform", item.Source);
        Assert.Equal(7, item.Version);
        Assert.Null(item.Audience);
        Assert.Null(item.CreatedBy);

        var json = JsonSerializer.Serialize(item, ApiJson());
        Assert.DoesNotContain(other.ToString(), json);
        Assert.DoesNotContain("secret-plan", json);
        Assert.DoesNotContain("anna@senic.example", json);
        Assert.Contains("\"source\":\"Platform\"", json);
        Assert.Contains("\"version\":7", json);
    }

    [Fact]
    public async Task Active_TheProductsOwnAnnouncements_BehaveExactlyAsBefore()
    {
        await using var db = CreateDb();
        var tenant = await SeedTenantAsync(db);
        var noEntitlement = await SeedTenantAsync(db, username: "plain");
        var now = AnnouncementStart;
        var inactive = LocalAnnouncement(title: "inactive");
        inactive.IsActive = false;
        db.PlatformAnnouncements.AddRange(
            LocalAnnouncement(title: "open"),
            LocalAnnouncement(title: "ends now", endsAt: now), // the local window has always included its end
            LocalAnnouncement(title: "ended", endsAt: now.AddTicks(-10)),
            inactive);
        await db.SaveChangesAsync();
        await SetPlanAsync(db, tenant, "pro");

        foreach (var tenantId in new[] { tenant, noEntitlement })
        {
            var items = await ActiveForAsync(db, tenantId, now);
            Assert.Equal(["ends now", "open"], items.Select(i => i.Title).Order(StringComparer.Ordinal));
            Assert.All(items, i =>
            {
                Assert.Equal("Local", i.Source);
                Assert.Null(i.Version);
                Assert.Equal("superadmin", i.CreatedBy);
            });
        }

        // A user without a tenant in the token still sees them, as before.
        Assert.Equal(2, (await ActiveForAsync(db, null, now)).Count);
    }

    [Fact]
    public void AnnouncementsController_IsCreatedTheWayMvcCreatesControllers_WithNoClockRegistered()
    {
        // MVC's DefaultControllerActivator builds controllers with ActivatorUtilities.CreateFactory.
        var services = new ServiceCollection();
        services.AddDbContext<SenicBillingDbContext>(o => o.UseInMemoryDatabase(Guid.NewGuid().ToString()));
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        var factory = ActivatorUtilities.CreateFactory(typeof(AnnouncementsController), Type.EmptyTypes);
        Assert.IsType<AnnouncementsController>(factory(scope.ServiceProvider, null));
    }

    // ── the Super Admin console ─────────────────────────────────────────────

    private static SaAnnouncementsController SuperAdminAnnouncements(SenicBillingDbContext db) => new(db)
    {
        ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(
                    [new Claim(ClaimTypes.Name, "superadmin"), new Claim(ClaimTypes.Role, "SuperAdmin")], "TestAuth"))
            }
        }
    };

    private static List<PlatformAnnouncementDto> SuperAdminList(IActionResult result)
    {
        var ok = Assert.IsType<OkObjectResult>(result);
        var data = ok.Value!.GetType().GetProperty("data")!.GetValue(ok.Value);
        return Assert.IsType<List<PlatformAnnouncementDto>>(data);
    }

    [Fact]
    public async Task SuperAdmin_SeesPlatformAnnouncementsReadOnly_AndKeepsFullControlOfItsOwn()
    {
        await using var db = CreateDb();
        var platformId = Guid.NewGuid();
        var tenant = Guid.NewGuid();
        await PutAsync(CreateController(db), AnnouncementBody(platformId, 2, title: "From the platform", planCodes: ["pro"], tenantIds: [tenant]));
        var sa = SuperAdminAnnouncements(db);
        await sa.Create(new UpsertAnnouncementRequest("Ours", "Hello"), CancellationToken.None);
        var localId = (await db.PlatformAnnouncements.SingleAsync(a => a.Title == "Ours")).Id;
        Assert.Equal(AnnouncementSource.Local, (await db.PlatformAnnouncements.FindAsync(localId))!.Source);

        var list = SuperAdminList(await sa.GetAll(CancellationToken.None));
        var fromPlatform = list.Single(a => a.Id == platformId);
        Assert.Equal("Platform", fromPlatform.Source);
        Assert.Equal(2, fromPlatform.Version);
        Assert.Equal(["pro"], fromPlatform.Audience!.PlanCodes);
        Assert.Equal([tenant], fromPlatform.Audience.TenantIds);
        var ours = list.Single(a => a.Id == localId);
        Assert.Equal("Local", ours.Source);
        Assert.Null(ours.Version);
        Assert.Null(ours.Audience);

        // The platform's announcement cannot be edited or deleted here.
        var edit = await sa.Update(platformId, new UpsertAnnouncementRequest("Edited", "x", IsActive: false), CancellationToken.None);
        Assert.Equal(409, Assert.IsType<ConflictObjectResult>(edit).StatusCode);
        Assert.IsType<ConflictObjectResult>(await sa.Delete(platformId, CancellationToken.None));
        var untouched = await db.PlatformAnnouncements.AsNoTracking().SingleAsync(a => a.Id == platformId);
        Assert.Equal("From the platform", untouched.Title);
        Assert.True(untouched.IsActive);
        Assert.Equal(2, untouched.PlatformVersion);

        // Its own announcements work as before.
        Assert.IsType<OkObjectResult>(await sa.Update(localId, new UpsertAnnouncementRequest("Ours, edited", "Hello"), CancellationToken.None));
        Assert.Equal("Ours, edited", (await db.PlatformAnnouncements.AsNoTracking().SingleAsync(a => a.Id == localId)).Title);
        Assert.IsType<OkObjectResult>(await sa.Delete(localId, CancellationToken.None));
        Assert.Equal(platformId, (await db.PlatformAnnouncements.SingleAsync()).Id);
    }

    // ── the migration ───────────────────────────────────────────────────────

    [Fact]
    public void Migration_LeavesExistingAnnouncementsLocal_AndVisibleToEveryone()
    {
        var migration = new AddPlatformAnnouncementSourceAndAudience();
        var columns = migration.UpOperations.OfType<AddColumnOperation>().ToDictionary(c => c.Name);

        Assert.All(columns.Values, c => Assert.Equal("PlatformAnnouncements", c.Table));
        Assert.Equal(AnnouncementSource.Local, columns["Source"].DefaultValue);
        Assert.False(columns["Source"].IsNullable);
        Assert.Equal("'{}'", columns["AudiencePlanCodes"].DefaultValueSql);   // empty audience: everyone
        Assert.False(columns["AudiencePlanCodes"].IsNullable);
        Assert.Equal("'{}'", columns["AudienceTenantIds"].DefaultValueSql);
        Assert.False(columns["AudienceTenantIds"].IsNullable);
        Assert.True(columns["PlatformVersion"].IsNullable);                     // null: not from the platform
        Assert.Equal(4, columns.Count);

        // Only columns and an index are added: no existing row is rewritten or removed.
        Assert.All(migration.UpOperations, op => Assert.True(op is AddColumnOperation or CreateIndexOperation, op.GetType().Name));
        Assert.Equal(AnnouncementSource.Local, new PlatformAnnouncement().Source);
    }
}
