using System.Net;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.EntityFrameworkCore;
using SenicBilling.API.PlatformIntegration;
using SenicBilling.API.Services;
using SenicBilling.Domain.Entities;
using SenicBilling.Infrastructure.Auth;
using SenicBilling.Infrastructure.Data;
using SenicBilling.Infrastructure.Entitlements;

namespace SenicBilling.Tests;

/// <summary>
/// The legacy import of contracts/product-integration.v1.yaml: listLegacyPlans and
/// TenantState.legacy. The platform creates its plans from /legacy/plans and pushes each imported
/// tenant an entitlement made of its legacy block; once EnforceEntitlements is on, every tenant
/// must be able to do exactly what legacy mode lets it do today.
/// </summary>
public partial class PlatformIntegrationTests
{
    private const string LegacyPlansPath = "/internal/platform/v1/legacy/plans";
    private static readonly Regex LegacyCodePattern = new("^[a-z0-9][a-z0-9_-]*$");
    // Far ahead: a date that has passed is reported differently (no end), so the default must never pass.
    private static readonly DateTime LegacyValidUntil = new(2099, 3, 31, 17, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime LongLapsed = new(2025, 1, 31, 17, 0, 0, DateTimeKind.Utc);

    /// <summary>The platform's default grace period (senic-tenants-platform appsettings, GraceDays).</summary>
    private const int PlatformGraceDays = 7;
    private static readonly Lazy<string> LegacyPasswordHash = new(() => PasswordHasher.HashPassword("pass-1234"));

    private static SubscriptionPlan LegacyPlan(
        string name, int maxUsers, int maxDocuments, decimal monthly = 390m, decimal yearly = 3900m,
        bool isActive = true, Guid? id = null) => new()
    {
        Id = id ?? Guid.NewGuid(),
        Name = name,
        MonthlyPrice = monthly,
        YearlyPrice = yearly,
        MaxUsers = maxUsers,
        MaxDocumentsPerMonth = maxDocuments,
        Features = "[\"ส่งออก PDF\", \"PromptPay QR รับชำระเงิน\"]", // text for the pricing cards only
        IsActive = isActive,
        CreatedAt = DateTime.UtcNow
    };

    /// <summary>A tenant as Billing holds it before the platform: its own plan, status and dates.</summary>
    private static async Task<Guid> SeedLegacyTenantAsync(
        SenicBillingDbContext db,
        string username,
        Guid? planId,
        string status = "Active",
        bool isActive = true,
        DateTime? validUntil = null,
        Guid? id = null,
        bool withoutValidUntil = false)
    {
        var tenantId = id ?? Guid.NewGuid();
        db.Tenants.Add(new Tenant
        {
            Id = tenantId,
            CompanyName = $"Legacy {username}",
            IsActive = isActive,
            SubscriptionStatus = status,
            SubscriptionValidUntil = withoutValidUntil ? null : validUntil ?? LegacyValidUntil,
            CurrentPlanId = planId,
            CreatedAt = DateTime.UtcNow
        });
        db.AppUsers.Add(new AppUser
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            Username = username,
            DisplayName = username,
            PasswordHash = LegacyPasswordHash.Value,
            Role = "Admin",
            IsActive = true
        });
        await db.SaveChangesAsync();
        return tenantId;
    }

    private static TenantSubscription Subscription(
        Guid tenantId, Guid planId, string cycle, string status, DateTime endDate) => new()
    {
        Id = Guid.NewGuid(),
        TenantId = tenantId,
        PlanId = planId,
        BillingCycle = cycle,
        Status = status,
        StartDate = endDate.AddMonths(cycle == "Yearly" ? -12 : -1),
        EndDate = endDate,
        PaymentMethod = "card",
        CreatedAt = endDate.AddMonths(cycle == "Yearly" ? -12 : -1)
    };

    private static async Task<LegacySubscriptionDto> LegacyOfAsync(PlatformIntegrationController controller, Guid tenantId) =>
        OkValue<TenantStateDto>(await controller.GetTenant(tenantId, CancellationToken.None)).Legacy!;

    private static async Task<List<LegacyPlanDto>> LegacyPlansAsync(PlatformIntegrationController controller) =>
        OkValue<LegacyPlanListDto>(await controller.ListLegacyPlans(CancellationToken.None)).Items.ToList();

    private static string CodeOf(SubscriptionPlan plan) => "plan-" + plan.Id.ToString("N");

    /// <summary>
    /// The entitlement the platform pushes for a tenant it imported from a legacy block, by its own
    /// rules (senic-tenants-platform SubscriptionRules and SubscriptionService.ApplyClockAsync):
    /// the subscription's EndDate is validUntil, or one billing cycle from the import when there is
    /// none (EndDate cannot be empty; null means the product puts no end on the tenant today);
    /// blockAfter is always sent, EndDate for a trial and EndDate + grace otherwise; and the clock
    /// moves a Trial or Active subscription whose end has passed, or a PastDue one past its
    /// blockAfter, to StatusByDates (PastDue, then Expired) at or before the first push.
    /// </summary>
    private static EntitlementDto PlatformImport(LegacySubscriptionDto legacy, LegacyPlanDto plan, DateTime now)
    {
        var isTrial = legacy.Status == "Trial";
        var end = legacy.ValidUntil ?? (legacy.BillingCycle == "Yearly" ? now.AddYears(1) : now.AddMonths(1));
        var blockAfter = isTrial ? end : end.AddDays(PlatformGraceDays);

        var status = legacy.Status;
        var clockMovesIt = status is "Trial" or "Active" ? end <= now : status == "PastDue" && blockAfter <= now;
        if (clockMovesIt) // StatusByDates once the end has passed; a trial has no grace
            status = now < blockAfter ? "PastDue" : "Expired";

        return new EntitlementDto
        {
            Version = 1,
            Status = status,
            PlanCode = plan.Code,
            PlanName = plan.Name,
            ValidUntil = end,
            BlockAfter = blockAfter,
            Limits = plan.Limits,
            Features = plan.Features,
            IssuedAt = now
        };
    }

    // ── the gate ────────────────────────────────────────────────────────────

    [Fact]
    public async Task LegacyPlans_PassTheSameFourChecksAsEveryIntegrationEndpoint()
    {
        var publicPort = await RunMiddlewareAsync(ConfiguredOptions(), PublicPort, PlatformAddress, LegacyPlansPath, ServiceKey);
        Assert.Equal(404, publicPort.StatusCode);
        Assert.False(publicPort.ReachedApp);

        var stranger = await RunMiddlewareAsync(ConfiguredOptions(), InternalPort, IPAddress.Parse("172.30.0.99"), LegacyPlansPath, ServiceKey);
        Assert.Equal(404, stranger.StatusCode);
        Assert.False(stranger.ReachedApp);

        var noKey = await RunMiddlewareAsync(ConfiguredOptions(), InternalPort, PlatformAddress, LegacyPlansPath);
        Assert.Equal(401, noKey.StatusCode);
        Assert.False(noKey.ReachedApp);

        var off = ConfiguredOptions();
        off.KeyHashes = [];
        Assert.Equal(404, (await RunMiddlewareAsync(off, InternalPort, PlatformAddress, LegacyPlansPath, ServiceKey)).StatusCode);

        var allowed = await RunMiddlewareAsync(ConfiguredOptions(), InternalPort, PlatformAddress, LegacyPlansPath, ServiceKey);
        Assert.True(allowed.ReachedApp);
    }

    [Fact]
    public void LegacyPlans_IsAnActionOfTheIntegrationController_BehindItsSecondLock()
    {
        var controller = typeof(PlatformIntegrationController);
        Assert.Contains(controller.GetCustomAttributes(inherit: true), a => a is PlatformAuthorizedAttribute);

        var method = controller.GetMethod(nameof(PlatformIntegrationController.ListLegacyPlans), BindingFlags.Public | BindingFlags.Instance)!;
        Assert.Equal(controller, method.DeclaringType);
        var http = Assert.Single(method.GetCustomAttributes<HttpMethodAttribute>());
        Assert.IsType<HttpGetAttribute>(http);
        Assert.Equal("legacy/plans", http.Template);
        Assert.Empty(method.GetCustomAttributes<AllowAnonymousAttribute>()); // nothing reopens the gate per action
    }

    // ── listLegacyPlans ─────────────────────────────────────────────────────

    [Fact]
    public async Task ListLegacyPlans_ListsEveryPlan_InTheProductsLimitKeys_WithCodesThatNeverChange()
    {
        await using var db = CreateDb();
        // The ids the seeder gives its plans: they share their first eight hex digits.
        var free = LegacyPlan("Free (ทดลองใช้งาน)", 2, 30, 0m, 0m, id: Guid.Parse("30000000-0000-0000-0000-000000000001"));
        var starter = LegacyPlan("Starter SME", 5, 300, 390m, 3900m, id: Guid.Parse("30000000-0000-0000-0000-000000000002"));
        var zero = LegacyPlan("Zero is no limit", 0, 0, 890m, 0m, id: Guid.Parse("30000000-0000-0000-0000-000000000003"));
        var retired = LegacyPlan("Old Unlimited", -1, -5, 100m, 1000m, isActive: false);
        db.SubscriptionPlans.AddRange(free, starter, zero, retired);
        await db.SaveChangesAsync();
        var controller = CreateController(db);
        var limitKeys = OkValue<CapabilitiesDto>(controller.GetCapabilities()).LimitKeys.Select(k => k.Key).ToList();

        var plans = await LegacyPlansAsync(controller);

        Assert.Equal(5, plans.Count); // the four plans, retired ones included, and "no-plan"
        Assert.Equal(plans.Count, plans.Select(p => p.Code).Distinct(StringComparer.Ordinal).Count());
        Assert.All(plans, p =>
        {
            Assert.Matches(LegacyCodePattern, p.Code);
            Assert.InRange(p.Code.Length, 1, 50);
            Assert.InRange(p.Name.Length, 1, 200);
            Assert.Equal(limitKeys, p.Limits.Keys);          // exactly the capabilities' keys
            Assert.All(p.Limits.Values, v => Assert.True(v >= -1));
            Assert.Empty(p.Features);                       // Billing declares no feature keys
            Assert.True(p.MonthlyPrice >= 0m);
            Assert.True(p.YearlyPrice is null or >= 0m);
        });

        var byCode = plans.ToDictionary(p => p.Code);
        var freeItem = byCode["plan-30000000000000000000000000000001"];
        Assert.Equal("Free (ทดลองใช้งาน)", freeItem.Name);
        Assert.Equal(0m, freeItem.MonthlyPrice);
        Assert.Equal(0m, freeItem.YearlyPrice);
        Assert.Equal(2, freeItem.Limits["max_users"]);
        Assert.Equal(30, freeItem.Limits["max_documents_per_month"]);
        Assert.True(freeItem.IsActive);

        var starterItem = byCode[CodeOf(starter)];
        Assert.Equal(390m, starterItem.MonthlyPrice);
        Assert.Equal(3900m, starterItem.YearlyPrice);
        Assert.Equal(5, starterItem.Limits["max_users"]);
        Assert.Equal(300, starterItem.Limits["max_documents_per_month"]);

        // 0 never limited anything in legacy mode (MaxUsers > 0): it is unlimited, -1.
        var zeroItem = byCode[CodeOf(zero)];
        Assert.Equal(-1, zeroItem.Limits["max_users"]);
        Assert.Equal(-1, zeroItem.Limits["max_documents_per_month"]);
        Assert.Null(zeroItem.YearlyPrice); // a paid plan without a yearly price has none

        var retiredItem = byCode[CodeOf(retired)];
        Assert.False(retiredItem.IsActive);
        Assert.Equal(-1, retiredItem.Limits["max_users"]);
        Assert.Equal(-1, retiredItem.Limits["max_documents_per_month"]); // -5 is unlimited too

        var noPlan = byCode["no-plan"];
        Assert.Equal(PlatformIntegrationController.NoPlanName, noPlan.Name);
        Assert.Equal(0m, noPlan.MonthlyPrice);
        Assert.Null(noPlan.YearlyPrice);
        Assert.Equal(-1, noPlan.Limits["max_users"]);
        Assert.Equal(-1, noPlan.Limits["max_documents_per_month"]);
        Assert.False(noPlan.IsActive);

        // Operators rename and reprice plans: the codes stay, and so does the order of the answer.
        starter.Name = "Starter SME 2027";
        starter.MonthlyPrice = 490m;
        await db.SaveChangesAsync();
        var again = await LegacyPlansAsync(controller);
        Assert.Equal(plans.Select(p => p.Code).Order(StringComparer.Ordinal), again.Select(p => p.Code).Order(StringComparer.Ordinal));
        Assert.Equal("Starter SME 2027", again.Single(p => p.Code == CodeOf(starter)).Name);
        Assert.Equal(JsonSerializer.Serialize(again), JsonSerializer.Serialize(await LegacyPlansAsync(controller)));

        // Read-only.
        Assert.Equal(0, await db.AuditLogs.CountAsync());
    }

    [Fact]
    public async Task ListLegacyPlans_WithNoPlansAtAll_StillListsNoPlan()
    {
        await using var db = CreateDb();
        var plan = Assert.Single(await LegacyPlansAsync(CreateController(db)));
        Assert.Equal("no-plan", plan.Code);
    }

    // ── TenantState.legacy: each kind of tenant ─────────────────────────────

    [Theory]
    [InlineData(true, "Active", "Active")]
    [InlineData(true, "Trial", "Trial")]
    [InlineData(true, "PastDue", "PastDue")]
    [InlineData(true, "pastdue", "PastDue")]
    [InlineData(true, "Expired", "Active")]       // never written by the code; legacy mode lets it work like Active
    [InlineData(true, "", "Active")]
    [InlineData(true, "Suspended", "Suspended")]
    [InlineData(true, "suspended", "Suspended")]  // refused at login and by the workers in any casing
    [InlineData(true, "SUSPENDED", "Suspended")]
    [InlineData(false, "Active", "Suspended")]    // inactive: refused everywhere
    [InlineData(false, "Trial", "Suspended")]
    public async Task Legacy_Status_IsWorkingExactlyWhenLegacyModeLetsTheTenantWork(bool isActive, string status, string expected)
    {
        await using var db = CreateDb();
        var plan = LegacyPlan("Starter SME", 5, 300);
        db.SubscriptionPlans.Add(plan);
        await db.SaveChangesAsync();
        var tenantId = await SeedLegacyTenantAsync(db, "boss", plan.Id, status, isActive);

        var legacy = await LegacyOfAsync(CreateController(db), tenantId);

        Assert.Equal(expected, legacy.Status);
        Assert.Equal(CodeOf(plan), legacy.PlanCode);
        Assert.Equal(LegacyValidUntil, legacy.ValidUntil);

        // The truth today: legacy mode's answer, which login and the workers use.
        var today = await Service(db, enforce: false).GetAccessAsync(tenantId);
        Assert.Equal(today.MayWork, expected is "Trial" or "Active" or "PastDue");
        Assert.Equal(today.MayWork ? 200 : 403, await LoginStatusAsync(db, false, "boss"));
    }

    [Fact]
    public async Task Legacy_ValidUntil_OfAWorkingTenantWhoseDateHasPassed_IsNull_BecauseLegacyModePutsNoEndOnIt()
    {
        // Legacy mode never looks at SubscriptionValidUntil and nothing moves the status when it
        // passes, so every one of these tenants works today. Reported as it is, the date would
        // become the end of the platform's subscription and block the tenant at enforcement.
        await using var db = CreateDb();
        var plan = LegacyPlan("Starter SME", 5, 300);
        db.SubscriptionPlans.Add(plan);
        await db.SaveChangesAsync();
        var now = DateTime.UtcNow;
        var ahead = now.AddDays(12);

        var lapsedButWorking = new Dictionary<string, Guid>
        {
            ["active"] = await SeedLegacyTenantAsync(db, "lapsed-active", plan.Id, "Active", validUntil: LongLapsed),
            ["trial"] = await SeedLegacyTenantAsync(db, "lapsed-trial", plan.Id, "Trial", validUntil: LongLapsed),
            ["pastdue"] = await SeedLegacyTenantAsync(db, "lapsed-pastdue", plan.Id, "PastDue", validUntil: LongLapsed),
            ["within-grace"] = await SeedLegacyTenantAsync(db, "days-ago", plan.Id, "Active", validUntil: now.AddDays(-3)),
            ["odd-status"] = await SeedLegacyTenantAsync(db, "lapsed-expired", plan.Id, "Expired", validUntil: LongLapsed),
            ["no-plan"] = await SeedLegacyTenantAsync(db, "lapsed-no-plan", planId: null, validUntil: LongLapsed),
            ["no-date"] = await SeedLegacyTenantAsync(db, "no-date", plan.Id, withoutValidUntil: true)
        };
        var future = await SeedLegacyTenantAsync(db, "future", plan.Id, "Trial", validUntil: ahead);
        var suspended = await SeedLegacyTenantAsync(db, "stopped", plan.Id, "Suspended", isActive: false, validUntil: LongLapsed);
        var suspendedFlag = await SeedLegacyTenantAsync(db, "stopped-flag", plan.Id, "suspended", validUntil: LongLapsed);
        var controller = CreateController(db);
        var legacyMode = Service(db, enforce: false);

        foreach (var (kind, tenantId) in lapsedButWorking)
        {
            Assert.True((await legacyMode.GetAccessAsync(tenantId)).MayWork, $"{kind} works today");
            var legacy = await LegacyOfAsync(controller, tenantId);
            Assert.NotEqual("Suspended", legacy.Status);
            Assert.True(legacy.ValidUntil is null, $"{kind}: validUntil {legacy.ValidUntil:O}");
        }
        Assert.Equal("Trial", (await LegacyOfAsync(controller, lapsedButWorking["trial"])).Status);
        Assert.Equal("PastDue", (await LegacyOfAsync(controller, lapsedButWorking["pastdue"])).Status);

        // A date still ahead is the renewal the platform bills from: kept, cut to the microsecond.
        var futureLegacy = await LegacyOfAsync(controller, future);
        Assert.Equal("Trial", futureLegacy.Status);
        Assert.Equal(new DateTime(ahead.Ticks - ahead.Ticks % 10, DateTimeKind.Utc), futureLegacy.ValidUntil);

        // A blocked tenant keeps its true date: its status already stops it.
        foreach (var tenantId in new[] { suspended, suspendedFlag })
        {
            Assert.False((await legacyMode.GetAccessAsync(tenantId)).MayWork);
            var legacy = await LegacyOfAsync(controller, tenantId);
            Assert.Equal("Suspended", legacy.Status);
            Assert.Equal(LongLapsed, legacy.ValidUntil);
        }

        // In the list too, and whatever a working tenant reports, the blockAfter the platform makes
        // of it lies ahead and the clock leaves its status alone.
        var plans = (await LegacyPlansAsync(controller)).ToDictionary(p => p.Code);
        var page = OkValue<TenantPageDto>(await controller.ListTenants(1, 200, CancellationToken.None));
        Assert.Equal(lapsedButWorking.Count + 3, page.Items.Count);
        foreach (var item in page.Items)
        {
            var legacy = item.Legacy!;
            Assert.Equal(JsonSerializer.Serialize(await LegacyOfAsync(controller, item.TenantId)), JsonSerializer.Serialize(legacy));
            if (legacy.Status == "Suspended") continue;

            var pushed = PlatformImport(legacy, plans[legacy.PlanCode], DateTime.UtcNow);
            Assert.True(pushed.BlockAfter > DateTime.UtcNow, $"{item.Name}: blockAfter {pushed.BlockAfter:O}");
            Assert.Equal(legacy.Status, pushed.Status);
        }
    }

    [Fact]
    public async Task Legacy_ATenantOnboardedMoreThan30DaysAgo_ReportsNoEnd_InTheUpsertGetAndListAnswers()
    {
        // The normal case: sign-up and the old console make a tenant Active until now + 30 days and
        // nothing ever acts on that date, so a month later it still works with its date passed.
        await using var db = CreateDb();
        var cheapest = LegacyPlan("Free (ทดลองใช้งาน)", 2, 30, 0m, 0m);
        db.SubscriptionPlans.AddRange(cheapest, LegacyPlan("Starter SME", 5, 300));
        await db.SaveChangesAsync();
        var controller = CreateController(db);
        var onboarded = await TenantOnboardingHelper.ProvisionTenantAsync(
            db, null, "Acme Co., Ltd.", null, null, null, null, null, "acme.owner", "secret-123", null, planId: null,
            "test", "Test", null);
        var tenantId = onboarded.Tenant!.Id;
        var created = OkValue<TenantStateDto>(await controller.GetTenant(tenantId, CancellationToken.None));
        Assert.Equal(CodeOf(cheapest), created.Legacy!.PlanCode); // unchanged: the cheapest active plan
        Assert.InRange(created.Legacy.ValidUntil!.Value, DateTime.UtcNow.AddDays(29), DateTime.UtcNow.AddDays(31));
        Assert.Equal(0, created.Legacy.ValidUntil.Value.Ticks % 10); // microseconds, as PostgreSQL stores it
        Assert.Equal(DateTimeKind.Utc, created.Legacy.ValidUntil.Value.Kind);

        // 31 days later.
        var tenant = await db.Tenants.SingleAsync(t => t.Id == tenantId);
        tenant.SubscriptionValidUntil = DateTime.UtcNow.AddDays(-1);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        Assert.True((await Service(db, enforce: false).GetAccessAsync(tenantId)).MayWork);

        var upserted = OkValue<TenantStateDto>(await controller.UpsertTenant(tenantId, NewTenantBody(), CancellationToken.None));
        var fetched = OkValue<TenantStateDto>(await controller.GetTenant(tenantId, CancellationToken.None));
        var listed = Assert.Single(OkValue<TenantPageDto>(await controller.ListTenants(1, 50, CancellationToken.None)).Items);
        foreach (var legacy in new[] { upserted.Legacy, fetched.Legacy, listed.Legacy })
        {
            Assert.NotNull(legacy);
            Assert.Equal("Active", legacy.Status);
            Assert.Equal(created.Legacy.PlanCode, legacy.PlanCode);
            Assert.Null(legacy.ValidUntil);
        }
    }

    [Fact]
    public async Task Legacy_TenantWithoutPlan_IsOnNoPlan_WhichLimitsNothing_LikeLegacyMode()
    {
        await using var db = CreateDb();
        var working = await SeedLegacyTenantAsync(db, "free-rider", planId: null);
        var suspended = await SeedLegacyTenantAsync(db, "stopped", planId: null, status: "Suspended", isActive: false);
        var dangling = await SeedLegacyTenantAsync(db, "dangling", planId: Guid.NewGuid()); // a plan id that resolves to nothing
        var controller = CreateController(db);
        var legacyMode = Service(db, enforce: false);

        foreach (var (tenantId, status) in new[] { (working, "Active"), (suspended, "Suspended"), (dangling, "Active") })
        {
            var legacy = await LegacyOfAsync(controller, tenantId);
            Assert.Equal("no-plan", legacy.PlanCode);
            Assert.Equal(status, legacy.Status);
            Assert.Null(legacy.BillingCycle);
            Assert.Null(legacy.Price);

            var today = await legacyMode.GetAccessAsync(tenantId);
            Assert.Null(today.MaxUsers);
            Assert.Null(today.MaxDocumentsPerMonth);
        }

        var noPlan = (await LegacyPlansAsync(controller)).Single(p => p.Code == "no-plan");
        Assert.All(noPlan.Limits.Values, v => Assert.Equal(-1, v));
    }

    [Fact]
    public async Task Legacy_BillingCycleAndPrice_ComeFromTheCurrentPaidSubscriptionOfTheCurrentPlan()
    {
        await using var db = CreateDb();
        var pro = LegacyPlan("Pro Business", 20, 2000, 890m, 8900m);
        var old = LegacyPlan("Old Plan", 2, 30, 100m, 1000m);
        var monthlyOnly = LegacyPlan("Monthly only", 5, 300, 390m, 0m);
        db.SubscriptionPlans.AddRange(pro, old, monthlyOnly);
        await db.SaveChangesAsync();
        var end = new DateTime(2027, 1, 15, 0, 0, 0, DateTimeKind.Utc);

        var monthly = await SeedLegacyTenantAsync(db, "monthly", pro.Id);
        var yearly = await SeedLegacyTenantAsync(db, "yearly", pro.Id);
        var yearlyAtMonthlyPrice = await SeedLegacyTenantAsync(db, "yearly-cheap", monthlyOnly.Id);
        var moved = await SeedLegacyTenantAsync(db, "moved", pro.Id);   // an operator assigned Pro; it paid for Old
        var neverPaid = await SeedLegacyTenantAsync(db, "never-paid", pro.Id);
        var latestWins = await SeedLegacyTenantAsync(db, "latest", pro.Id);

        db.TenantSubscriptions.AddRange(
            Subscription(monthly, pro.Id, "Monthly", "Active", end),
            Subscription(yearly, pro.Id, "Yearly", "Paid", end),                      // marked paid by a Super Admin
            Subscription(yearly, pro.Id, "Monthly", "Pending", end.AddMonths(13)),    // not in force yet
            Subscription(yearlyAtMonthlyPrice, monthlyOnly.Id, "Yearly", "Active", end),
            Subscription(moved, old.Id, "Yearly", "Active", end),
            Subscription(neverPaid, pro.Id, "Monthly", "Pending", end),
            Subscription(latestWins, pro.Id, "Monthly", "Active", end.AddMonths(-11)),
            Subscription(latestWins, pro.Id, "Yearly", "Active", end));
        await db.SaveChangesAsync();
        var controller = CreateController(db);

        async Task Expect(Guid tenantId, string? cycle, decimal? price)
        {
            var legacy = await LegacyOfAsync(controller, tenantId);
            Assert.Equal(cycle, legacy.BillingCycle);
            Assert.Equal(price, legacy.Price);
        }

        await Expect(monthly, "Monthly", 890m);
        await Expect(yearly, "Yearly", 8900m);
        await Expect(yearlyAtMonthlyPrice, "Yearly", 390m); // checkout charges the monthly price when there is no yearly one
        await Expect(moved, null, null);
        await Expect(neverPaid, null, null);
        await Expect(latestWins, "Yearly", 8900m);
    }

    // ── TenantState.legacy: in every answer ─────────────────────────────────

    [Fact]
    public async Task Legacy_IsInTheUpsertGetAndListAnswers_AndDoesNotDependOnTheEntitlement()
    {
        await using var db = CreateDb();
        var cheapest = LegacyPlan("Free (ทดลองใช้งาน)", 2, 30, 0m, 0m);
        db.SubscriptionPlans.AddRange(cheapest, LegacyPlan("Starter SME", 5, 300));
        await db.SaveChangesAsync();
        var controller = CreateController(db);
        var tenantId = Guid.NewGuid();

        // Created by the platform: Active, with no plan, no end date and no price of its own.
        var created = OkValue<TenantStateDto>(
            await controller.UpsertTenant(tenantId, NewTenantBody(), CancellationToken.None), StatusCodes.Status201Created);
        var legacy = Assert.IsType<LegacySubscriptionDto>(created.Legacy);
        Assert.Equal("no-plan", legacy.PlanCode);
        Assert.Equal("Active", legacy.Status);
        Assert.Null(legacy.ValidUntil);
        Assert.Null(legacy.BillingCycle);
        Assert.Null(legacy.Price);

        var legacyJson = JsonSerializer.Serialize(created.Legacy);
        var repeat = OkValue<TenantStateDto>(await controller.UpsertTenant(tenantId, NewTenantBody(), CancellationToken.None));
        Assert.Equal(JsonSerializer.Serialize(created), JsonSerializer.Serialize(repeat)); // the same body, legacy included

        var renamed = OkValue<TenantStateDto>(
            await controller.UpsertTenant(tenantId, NewTenantBody(name: "Acme Holdings"), CancellationToken.None));
        Assert.Equal(legacyJson, JsonSerializer.Serialize(renamed.Legacy));

        Assert.Equal(legacyJson, JsonSerializer.Serialize((await LegacyOfAsync(controller, tenantId))));
        var listed = Assert.Single(OkValue<TenantPageDto>(await controller.ListTenants(1, 50, CancellationToken.None)).Items);
        Assert.Equal(legacyJson, JsonSerializer.Serialize(listed.Legacy));

        // An entitlement from the platform does not change the legacy block.
        await controller.PutEntitlement(tenantId, EntitlementBody(1, "Suspended"), CancellationToken.None);
        var withEntitlement = OkValue<TenantStateDto>(await controller.GetTenant(tenantId, CancellationToken.None));
        Assert.Equal("Suspended", withEntitlement.Entitlement!.Status);
        Assert.Equal(legacyJson, JsonSerializer.Serialize(withEntitlement.Legacy));
    }

    [Fact]
    public void Legacy_SerialisesItsNullableFieldsExplicitly_InCamelCase()
    {
        var state = new TenantStateDto
        {
            TenantId = Guid.NewGuid(),
            Name = "Acme",
            CreatedAt = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc),
            Legacy = new LegacySubscriptionDto { PlanCode = "no-plan", Status = "Active" }
        };
        Assert.Contains(
            "\"legacy\":{\"planCode\":\"no-plan\",\"status\":\"Active\",\"validUntil\":null,\"billingCycle\":null,\"price\":null}",
            JsonSerializer.Serialize(state, ApiJson()));

        state.Legacy = null;
        Assert.Contains("\"legacy\":null", JsonSerializer.Serialize(state, ApiJson()));

        var plans = JsonSerializer.Serialize(new LegacyPlanListDto(
        [
            new LegacyPlanDto
            {
                Code = "no-plan", Name = "No plan (no limits)", MonthlyPrice = 0m,
                Limits = new Dictionary<string, long> { ["max_users"] = -1, ["max_documents_per_month"] = -1 }
            }
        ]), ApiJson());
        Assert.Equal(
            "{\"items\":[{\"code\":\"no-plan\",\"name\":\"No plan (no limits)\",\"monthlyPrice\":0,\"yearlyPrice\":null," +
            "\"limits\":{\"max_users\":-1,\"max_documents_per_month\":-1},\"features\":[],\"isActive\":false}]}",
            plans);
    }

    // ── the import changes nothing ──────────────────────────────────────────

    /// <summary>
    /// Every kind of tenant, imported the way the platform does it (one plan per /legacy/plans item,
    /// one subscription per tenant from its legacy block, and the entitlement the platform's rules
    /// make of it, blockAfter and clock included: <see cref="PlatformImport"/>), then enforced: each
    /// one may sign in, make documents and add users exactly as it may today, with the same limits
    /// and the same messages. The owner tenant is never listed.
    /// </summary>
    [Fact]
    public async Task Legacy_ImportedAsDescribed_ThenEnforced_ChangesNothingForAnyTenant()
    {
        await using var db = CreateDb();
        var tight = LegacyPlan("Tight", 1, 2);
        var zero = LegacyPlan("Zero is no limit", 0, 0);
        var unlimited = LegacyPlan("Unlimited", -1, -1);
        var retired = LegacyPlan("Retired", 3, 10, isActive: false);
        db.SubscriptionPlans.AddRange(tight, zero, unlimited, retired);
        await db.SaveChangesAsync();
        var lapsed = new DateTime(2025, 6, 30, 0, 0, 0, DateTimeKind.Utc);
        var now = DateTime.UtcNow;

        var tenants = new Dictionary<string, Guid>
        {
            ["active-full"] = await SeedLegacyTenantAsync(db, "active-full", tight.Id),
            ["trial"] = await SeedLegacyTenantAsync(db, "trial", tight.Id, "Trial"),
            ["pastdue"] = await SeedLegacyTenantAsync(db, "pastdue", zero.Id, "PastDue"),
            ["lapsed"] = await SeedLegacyTenantAsync(db, "lapsed", unlimited.Id, "Active", validUntil: lapsed),
            // A trial has no grace: the platform blocks it at its end date.
            ["lapsed-trial"] = await SeedLegacyTenantAsync(db, "lapsed-trial", tight.Id, "Trial", validUntil: lapsed),
            ["lapsed-pastdue"] = await SeedLegacyTenantAsync(db, "lapsed-pastdue", zero.Id, "PastDue", validUntil: lapsed),
            // Still inside the platform's grace, but its clock would make it PastDue and then Expired.
            ["lapsed-days-ago"] = await SeedLegacyTenantAsync(db, "lapsed-days-ago", tight.Id, "Active", validUntil: now.AddDays(-3)),
            // Onboarded 30 days ago and never checked out: lapses in a few hours.
            ["ends-soon"] = await SeedLegacyTenantAsync(db, "ends-soon", tight.Id, "Active", validUntil: now.AddHours(6)),
            ["no-date"] = await SeedLegacyTenantAsync(db, "no-date", unlimited.Id, "Active", withoutValidUntil: true),
            ["suspended-lapsed"] = await SeedLegacyTenantAsync(db, "suspended-lapsed", tight.Id, "Suspended", isActive: false, validUntil: lapsed),
            ["odd-status"] = await SeedLegacyTenantAsync(db, "odd-status", retired.Id, "Expired"),
            ["suspended"] = await SeedLegacyTenantAsync(db, "suspended", tight.Id, "Suspended", isActive: false),
            ["suspended-flag-only"] = await SeedLegacyTenantAsync(db, "suspended-flag-only", tight.Id, "Suspended"),
            ["suspended-lowercase"] = await SeedLegacyTenantAsync(db, "suspended-lowercase", tight.Id, "suspended"),
            ["inactive"] = await SeedLegacyTenantAsync(db, "inactive", unlimited.Id, "Active", isActive: false),
            ["no-plan"] = await SeedLegacyTenantAsync(db, "no-plan", planId: null),
            ["no-plan-suspended"] = await SeedLegacyTenantAsync(db, "no-plan-suspended", planId: null, "Suspended", isActive: false)
        };
        await SeedLegacyTenantAsync(db, "admin", unlimited.Id, id: OwnerTenantId);
        AddDocuments(db, tenants["active-full"], 2, DateTime.UtcNow); // at its document limit, and its one user is its limit
        AddDocuments(db, tenants["trial"], 1, DateTime.UtcNow);
        AddDocuments(db, tenants["pastdue"], 40, DateTime.UtcNow);
        await db.SaveChangesAsync();

        var legacyMode = Service(db, enforce: false);
        var today = new Dictionary<Guid, (TenantAccess Access, EntitlementDecision Document, EntitlementDecision User, int Login)>();
        foreach (var (username, tenantId) in tenants)
        {
            today[tenantId] = (
                await legacyMode.GetAccessAsync(tenantId),
                await legacyMode.CheckCanCreateDocumentAsync(tenantId),
                await legacyMode.CheckCanAddUserAsync(tenantId),
                await LoginStatusAsync(db, false, username));
        }

        // The platform's import.
        var controller = CreateController(db);
        var plans = (await LegacyPlansAsync(controller)).ToDictionary(p => p.Code);
        var page = OkValue<TenantPageDto>(await controller.ListTenants(1, 200, CancellationToken.None));
        Assert.Equal(tenants.Values.Order(), page.Items.Select(i => i.TenantId).Order());
        Assert.DoesNotContain(page.Items, i => i.TenantId == OwnerTenantId);

        var importedAt = DateTime.UtcNow;
        foreach (var item in page.Items)
        {
            var legacy = Assert.IsType<LegacySubscriptionDto>(item.Legacy);
            Assert.True(plans.TryGetValue(legacy.PlanCode, out var plan), $"{legacy.PlanCode} is not in /legacy/plans");
            var pushed = PlatformImport(legacy, plan, importedAt);
            Assert.NotNull(pushed.BlockAfter); // the platform always sends one
            OkValue<EntitlementDto>(await controller.PutEntitlement(item.TenantId, pushed, CancellationToken.None));
        }

        // Enforced.
        var enforced = Service(db, enforce: true);
        foreach (var (username, tenantId) in tenants)
        {
            var before = today[tenantId];
            var after = await enforced.GetAccessAsync(tenantId);

            Assert.True(before.Access.MayWork == after.MayWork, $"{username}: may work {before.Access.MayWork} -> {after.MayWork}");
            Assert.Equal(before.Access.MaxUsers, after.MaxUsers);
            Assert.Equal(before.Access.MaxDocumentsPerMonth, after.MaxDocumentsPerMonth);
            Assert.Equal(before.Login, await LoginStatusAsync(db, true, username));

            var document = await enforced.CheckCanCreateDocumentAsync(tenantId);
            if (username == "suspended-lowercase")
            {
                // The one documented difference: nobody can sign in to this tenant today, but the
                // LINE webhook still makes its documents (exact-case check). Imported as Suspended,
                // that stops too.
                Assert.True(before.Document.Allowed);
                Assert.Equal(EntitlementDenial.TenantBlocked, document.Denial);
            }
            else
            {
                Assert.Equal(before.Document.Allowed, document.Allowed);
                Assert.Equal(EntitlementMessages.ForDocuments(before.Document), EntitlementMessages.ForDocuments(document));
            }

            // Legacy mode never refused a user for the tenant's status (and a blocked tenant cannot
            // sign in to add one); for every working tenant the user limit answers the same.
            if (before.Access.MayWork)
            {
                var user = await enforced.CheckCanAddUserAsync(tenantId);
                Assert.Equal(before.User.Allowed, user.Allowed);
                Assert.Equal(EntitlementMessages.ForUsers(before.User), EntitlementMessages.ForUsers(user));
            }
        }

        // The limits really were reached for the tenants that are full today.
        Assert.Equal(EntitlementDenial.LimitReached, today[tenants["active-full"]].Document.Denial);
        Assert.Equal(EntitlementDenial.LimitReached, today[tenants["active-full"]].User.Denial);
        Assert.True(today[tenants["pastdue"]].Document.Allowed); // 0 = no limit
    }
}
