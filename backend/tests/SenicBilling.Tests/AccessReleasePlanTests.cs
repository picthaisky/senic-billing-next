using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SenicBilling.API.Controllers;
using SenicBilling.API.Controllers.SuperAdmin;
using SenicBilling.Application.DTOs;
using SenicBilling.Application.Interfaces;
using SenicBilling.Domain.Entities;
using SenicBilling.Domain.Enums;
using SenicBilling.Infrastructure.Auth;
using SenicBilling.Infrastructure.Data;
using SenicBilling.Infrastructure.Entitlements;
using SenicBilling.Infrastructure.Payments;
using SenicBilling.Infrastructure.Services;
using SenicBilling.Tests.TestSupport;
using static SenicBilling.Tests.TestSupport.SecurityTestHelpers;

namespace SenicBilling.Tests;

/// <summary>
/// What people see and can do about plans in both modes, the old console, and manual document
/// payments next to online ones. Everything runs on real PostgreSQL.
/// </summary>
[Collection(PostgresCollection.Name)]
public class AccessReleasePlanTests(PostgresServer server)
{
    private static readonly Guid Owner = PlatformTenant.OwnerTenantId;
    private const string Enforce = "PlatformIntegration:EnforceEntitlements";
    private const string ManageUrl = "https://account.example.test/billing";

    private sealed record Shop(Guid TenantId, Guid PaidPlan, Guid FreePlan, DateTime ValidUntil);

    private static DateTime WholeSeconds(DateTime value) =>
        new(value.Ticks / TimeSpan.TicksPerSecond * TimeSpan.TicksPerSecond, DateTimeKind.Utc);

    /// <summary>The old fields say: the paid plan, Active, ten more days, 5 users and 50 documents.</summary>
    private static async Task<Shop> AddShopAsync(string database, TenantEntitlement? entitlement = null, Guid? tenantId = null)
    {
        var shop = new Shop(tenantId ?? Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), WholeSeconds(DateTime.UtcNow.AddDays(10)));
        await using var db = PostgresServer.Context(database);
        db.SubscriptionPlans.AddRange(
            new SubscriptionPlan { Id = shop.PaidPlan, Name = "Old paid plan", MonthlyPrice = 990m, MaxUsers = 5, MaxDocumentsPerMonth = 50, IsActive = true },
            new SubscriptionPlan { Id = shop.FreePlan, Name = "Old free plan", MaxUsers = 5, MaxDocumentsPerMonth = 5, IsActive = true });
        var tenant = await db.Tenants.FirstOrDefaultAsync(t => t.Id == shop.TenantId);
        if (tenant is null) db.Tenants.Add(tenant = new Tenant { Id = shop.TenantId, CompanyName = "Shop" });
        (tenant.IsActive, tenant.SubscriptionStatus, tenant.CurrentPlanId, tenant.SubscriptionValidUntil) =
            (true, "Active", shop.PaidPlan, shop.ValidUntil);
        if (entitlement is not null)
        {
            entitlement.TenantId = shop.TenantId;
            db.TenantEntitlements.Add(entitlement);
        }
        await db.SaveChangesAsync();
        return shop;
    }

    private static TenantEntitlement Entitlement(string status, string limits = "{}", DateTime? validUntil = null, DateTime? blockAfter = null) => new()
    {
        Version = 3, Status = status, PlanCode = "pro", PlanName = "Platform Pro", LimitsJson = limits, ValidUntil = validUntil, BlockAfter = blockAfter
    };

    private static async Task<Guid> AddPendingAsync(string database, Shop shop, string reference, long? satang = 99_000)
    {
        await using var db = PostgresServer.Context(database);
        var row = new TenantSubscription
        {
            Id = Guid.NewGuid(), TenantId = shop.TenantId, PlanId = shop.PaidPlan, Status = "Pending", PaymentMethod = "promptpay",
            OmiseChargeId = reference, ChargedAmountSatang = satang, StartDate = DateTime.UtcNow, EndDate = DateTime.UtcNow.AddMonths(1)
        };
        db.TenantSubscriptions.Add(row);
        await db.SaveChangesAsync();
        return row.Id;
    }

    private static async Task AssertOldFieldsUnchangedAsync(string database, Shop shop)
    {
        await using var db = PostgresServer.Context(database);
        var tenant = await db.Tenants.SingleAsync(t => t.Id == shop.TenantId);
        Assert.Equal((shop.PaidPlan, shop.ValidUntil, "Active", true),
            (tenant.CurrentPlanId!.Value, tenant.SubscriptionValidUntil!.Value, tenant.SubscriptionStatus, tenant.IsActive));
    }

    // ── what the subscription screen gets ───────────────────────────────────

    public static TheoryData<string?, string, int, bool, string?, int?, int?> States => new()
    {
        // status, limits, hours until blockAfter (0 = none), may work, reason, users, documents
        { "Trial", "{\"max_users\":3,\"max_documents_per_month\":100}", 336, true, null, 3, 100 },
        { "Active", "{}", 0, true, null, null, null },                                              // unlimited
        { "Active", "{\"max_users\":-1,\"max_documents_per_month\":0}", 24, true, null, null, 0 }, // zero is a real limit
        { "PastDue", "{\"max_users\":2}", 24, true, null, 2, null },
        { "Active", "{\"max_users\":2}", -1, false, "ended", 2, null },
        { "Trial", "{\"max_users\":2}", -1, false, "ended", 2, null },
        { "Suspended", "{\"max_users\":2}", 24, false, "status", 2, null },
        { "Cancelled", "{\"max_users\":2}", 0, false, "status", 2, null },
        { "Expired", "{\"max_users\":2}", -1, false, "status", 2, null },
        { null, "{}", 0, false, "no_entitlement", null, null }
    };

    [Theory]
    [MemberData(nameof(States))]
    public async Task WithEnforcementOn_TheScreensShowTheEntitlement_AndNothingOld(
        string? status, string limits, int blockInHours, bool mayWork, string? reason, int? users, int? documents)
    {
        var database = await server.CreateDatabaseAsync();
        var until = WholeSeconds(DateTime.UtcNow.AddDays(14));
        DateTime? blockAfter = blockInHours == 0 ? null : WholeSeconds(DateTime.UtcNow.AddHours(blockInHours));
        var shop = await AddShopAsync(database, status is null ? null : Entitlement(status, limits, until, blockAfter));
        await using var app = new TestApp(database, TestApp.NewKey(), (Enforce, "true"), ("PlatformIntegration:ManageUrl", ManageUrl));
        var token = app.Token(TestApp.NewUser(shop.TenantId, "Admin"));

        var response = await app.RequestAsync(token, HttpMethod.Get, "/api/subscriptions/current"); // also for a blocked tenant
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var text = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("Old paid plan", text);
        Assert.DoesNotContain(shop.PaidPlan.ToString(), text);
        var data = JsonDocument.Parse(text).RootElement.GetProperty("data");
        Assert.True(data.GetProperty("managedByPlatform").GetBoolean());
        Assert.Equal(ManageUrl, data.GetProperty("manageUrl").GetString());
        Assert.Equal(0, data.GetProperty("availablePlans").GetArrayLength());
        Assert.False(data.TryGetProperty("currentPlan", out _));

        var entitlement = data.GetProperty("entitlement");
        Assert.Equal((status is not null, mayWork, status is null ? null : "Platform Pro", status, reason),
            (entitlement.GetProperty("exists").GetBoolean(), entitlement.GetProperty("mayWork").GetBoolean(),
                entitlement.GetProperty("planName").GetString(), entitlement.GetProperty("status").GetString(),
                entitlement.GetProperty("blockedReason").GetString()));
        DateTime? Date(string name) => entitlement.GetProperty(name).ValueKind == JsonValueKind.Null ? null : entitlement.GetProperty(name).GetDateTime();
        Assert.Equal((status is null ? null : until, blockAfter), (Date("validUntil"), Date("blockAfter")));

        // Unlimited is a null that is really there. It is never an invented number.
        var usage = data.GetProperty("usage");
        int? Limit(string name) => usage.GetProperty(name).ValueKind == JsonValueKind.Null ? null : usage.GetProperty(name).GetInt32();
        Assert.Equal((users, documents, 1, 0),
            (Limit("maxUsers"), Limit("maxDocumentsPerMonth"), usage.GetProperty("currentUsers").GetInt32(), usage.GetProperty("currentMonthDocuments").GetInt32()));

        var plans = await TestApp.JsonAsync(await app.RequestAsync(token, HttpMethod.Get, "/api/subscriptions/plans"));
        Assert.Equal((0, true), (plans.GetProperty("data").GetArrayLength(), plans.GetProperty("managedByPlatform").GetBoolean()));

        // The old console shows the same.
        var console = app.Token(TestApp.NewUser(Owner, "Admin"));
        var listed = await TestApp.JsonAsync(await app.RequestAsync(console, HttpMethod.Get, "/api/superadmin/tenants"));
        var row = listed.GetProperty("data").EnumerateArray().Single(t => t.GetProperty("id").GetGuid() == shop.TenantId);
        Assert.Equal((true, mayWork, status is null ? "N/A" : "Platform Pro", users ?? -1, documents ?? -1),
            (row.GetProperty("managedByPlatform").GetBoolean(), row.GetProperty("isActive").GetBoolean(),
                row.GetProperty("currentPlan").GetString(), row.GetProperty("maxUsers").GetInt32(), row.GetProperty("maxDocumentsPerMonth").GetInt32()));
        Assert.Equal(status, row.TryGetProperty("subscriptionStatus", out var shown) ? shown.GetString() : null);
        var stats = (await TestApp.JsonAsync(await app.RequestAsync(console, HttpMethod.Get, "/api/superadmin/billing/stats"))).GetProperty("data");
        Assert.Equal(mayWork ? 2 : 1, stats.GetProperty("activeTenants").GetInt32()); // the owner tenant is the other one
        Assert.False(stats.TryGetProperty("mrr", out _)); // the entitlements hold no prices
    }

    [Fact]
    public async Task WithEnforcementOff_TheScreensShowTheOldFields_AndNoPlanMeansNoLimits()
    {
        var database = await server.CreateDatabaseAsync();
        var shop = await AddShopAsync(database, Entitlement("Suspended", "{\"max_users\":1}"));
        await using var app = new TestApp(database, TestApp.NewKey(), ("PlatformIntegration:ManageUrl", ManageUrl));
        var token = app.Token(TestApp.NewUser(shop.TenantId, "Admin"));

        async Task<JsonElement> CurrentAsync() =>
            (await TestApp.JsonAsync(await app.RequestAsync(token, HttpMethod.Get, "/api/subscriptions/current"))).GetProperty("data");
        var data = await CurrentAsync();
        Assert.Equal(("Old paid plan", "Active", 5, 50, 2),
            (data.GetProperty("currentPlan").GetProperty("name").GetString(), data.GetProperty("subscriptionStatus").GetString(),
                data.GetProperty("usage").GetProperty("maxUsers").GetInt32(), data.GetProperty("usage").GetProperty("maxDocumentsPerMonth").GetInt32(),
                data.GetProperty("availablePlans").GetArrayLength()));
        foreach (var name in new[] { "managedByPlatform", "manageUrl", "entitlement" })
            Assert.False(data.TryGetProperty(name, out _));

        await using (var db = PostgresServer.Context(database))
            await db.Tenants.Where(t => t.Id == shop.TenantId).ExecuteUpdateAsync(s => s.SetProperty(t => t.CurrentPlanId, (Guid?)null));
        data = await CurrentAsync();
        Assert.False(data.TryGetProperty("currentPlan", out _));
        foreach (var name in new[] { "maxUsers", "maxDocumentsPerMonth" })
            Assert.Equal(JsonValueKind.Null, data.GetProperty("usage").GetProperty(name).ValueKind);
    }

    // ── no payment for something that has no effect ─────────────────────────

    [Fact]
    public async Task WithEnforcementOn_NoCheckoutStarts_ButTheOwnerTenantStillCan()
    {
        var database = await server.CreateDatabaseAsync();
        var shop = await AddShopAsync(database, Entitlement("Active"));
        var owner = await AddShopAsync(database, tenantId: Owner);
        await using var app = new TestApp(database, TestApp.NewKey(), (Enforce, "true"), ("PlatformIntegration:ManageUrl", ManageUrl));
        string token = app.Token(TestApp.NewUser(shop.TenantId, "Admin")), ownerToken = app.Token(TestApp.NewUser(Owner, "Admin"));
        await using var db = PostgresServer.Context(database);
        var audits = await db.AuditLogs.CountAsync();

        foreach (var method in new[] { "promptpay", "bank_transfer", "card" })
        foreach (var plan in new[] { shop.PaidPlan, shop.FreePlan, Guid.NewGuid() })
        {
            var refused = await app.RequestAsync(token, HttpMethod.Post, "/api/subscriptions/checkout", new { planId = plan, paymentMethod = method });
            var body = await TestApp.JsonAsync(refused);
            Assert.Equal((HttpStatusCode.Forbidden, "tenant_managed_by_platform", ManageUrl),
                (refused.StatusCode, body.GetProperty("code").GetString(), body.GetProperty("manageUrl").GetString()));
        }
        Assert.Equal((0, 0, audits), (app.Gateway.Created, await db.TenantSubscriptions.CountAsync(), await db.AuditLogs.CountAsync()));
        await AssertOldFieldsUnchangedAsync(database, shop);

        var free = await app.RequestAsync(ownerToken, HttpMethod.Post, "/api/subscriptions/checkout", new { planId = owner.FreePlan });
        Assert.Equal(HttpStatusCode.OK, free.StatusCode);
        var current = (await TestApp.JsonAsync(await app.RequestAsync(ownerToken, HttpMethod.Get, "/api/subscriptions/current"))).GetProperty("data");
        Assert.Equal("Old free plan", current.GetProperty("currentPlan").GetProperty("name").GetString());
        Assert.False(current.TryGetProperty("entitlement", out _));
    }

    [Theory]
    [InlineData("Active", true)]
    [InlineData("Expired", true)]
    [InlineData("Active", false)]
    public async Task APaymentFromBeforeEnforcement_GoesToReview_AndChangesNoPlan(string status, bool amountKnown)
    {
        foreach (var byWebhook in new[] { true, false })
        {
            var database = await server.CreateDatabaseAsync();
            var until = WholeSeconds(DateTime.UtcNow.AddDays(3));
            var shop = await AddShopAsync(database, Entitlement(status, validUntil: until));
            var billId = await AddPendingAsync(database, shop, "chrg_before", amountKnown ? 99_000 : null);
            var transferId = await AddPendingAsync(database, shop, "BANK-1", null);
            await using var app = new TestApp(database, TestApp.NewKey(), (Enforce, "true"));
            app.Gateway.Paid("chrg_before", 99_000);
            string token = app.Token(TestApp.NewUser(shop.TenantId, "Admin")), console = app.Token(TestApp.NewUser(Owner, "Admin"));

            if (byWebhook)
                Assert.Equal(HttpStatusCode.OK, (await app.RequestAsync(null, HttpMethod.Post, "/api/subscriptions/webhook/omise",
                    ChargeComplete("chrg_before"))).StatusCode);

            // The customer is told not to pay again, also when the tenant may not work.
            var checkout = await TestApp.JsonAsync(await app.RequestAsync(token, HttpMethod.Get, $"/api/subscriptions/status/{billId}"));
            Assert.Equal((false, true, until),
                (checkout.GetProperty("isPaid").GetBoolean(), checkout.GetProperty("underReview").GetBoolean(), checkout.GetProperty("validUntil").GetDateTime()));

            var review = Assert.Single((await TestApp.JsonAsync(
                await app.RequestAsync(console, HttpMethod.Get, "/api/superadmin/billing/payments-to-review"))).GetProperty("data").EnumerateArray());
            Assert.Equal(("managed_by_platform", billId, false, 990m),
                (review.GetProperty("reason").GetString(), review.GetProperty("subscriptionId").GetGuid(),
                    review.GetProperty("canConfirm").GetBoolean(), review.GetProperty("amount").GetDecimal()));

            // No operator can use it, or a bank transfer, to change the old fields.
            foreach (var (id, body) in new (Guid, object)[]
                     { (billId, new { reviewedChargeId = "chrg_before", amountConfirmed = true }), (billId, new { }), (transferId, new { }) })
            {
                var refused = await app.RequestAsync(console, HttpMethod.Post, $"/api/superadmin/billing/invoices/{id}/mark-paid", body);
                Assert.Equal((HttpStatusCode.Conflict, "tenant_managed_by_platform"), (refused.StatusCode, await TestApp.CodeAsync(refused)));
            }
            var bills = await TestApp.JsonAsync(await app.RequestAsync(console, HttpMethod.Get, "/api/superadmin/billing/invoices"));
            Assert.All(bills.GetProperty("data").EnumerateArray(), b => Assert.True(b.GetProperty("managedByPlatform").GetBoolean()));

            await AssertOldFieldsUnchangedAsync(database, shop);
            await using (var db = PostgresServer.Context(database))
            {
                Assert.Equal(2, await db.TenantSubscriptions.CountAsync(s => s.Status == "Pending"));
                var entitlement = await db.TenantEntitlements.SingleAsync();
                Assert.Equal((3L, status, until), (entitlement.Version, entitlement.Status, entitlement.ValidUntil!.Value));
            }

            // Finance records its decision as for every other payment. A repeated event changes nothing.
            Assert.Equal(HttpStatusCode.OK, (await app.RequestAsync(console, HttpMethod.Post,
                "/api/superadmin/billing/payments-to-review/chrg_before/resolve", new { decision = "recorded_manually", reference = "PLATFORM-1" })).StatusCode);
            await app.RequestAsync(null, HttpMethod.Post, "/api/subscriptions/webhook/omise", ChargeComplete("chrg_before"));
            await AssertOldFieldsUnchangedAsync(database, shop);
        }
    }

    [Fact]
    public async Task AfterARollback_APaymentKeptDuringEnforcement_StillCannotConfirmItsBill()
    {
        var database = await server.CreateDatabaseAsync();
        var shop = await AddShopAsync(database);
        var billId = await AddPendingAsync(database, shop, "chrg_kept");
        await using var db = PostgresServer.Context(database);
        db.GatewayChargeRecords.Add(new GatewayChargeRecord
        {
            ChargeId = "chrg_kept", TenantId = shop.TenantId, TenantSubscriptionId = billId, AmountSatang = 99_000, Currency = "THB", Source = "test",
            Purpose = GatewayChargeRecord.PurposeSubscription, Outcome = GatewayChargeRecord.OutcomeNeedsReview,
            ReviewReason = ChargeSettlementService.ReasonManagedByPlatform
        });
        await db.SaveChangesAsync();

        var result = await new SaBillingController(db).As(Owner).MarkInvoicePaid(billId, default, new MarkPaidRequest("chrg_kept", true));
        Assert.Equal((409, "review_not_confirmable"), (StatusOf(result), Body(result).GetProperty("code").GetString()));
        await AssertOldFieldsUnchangedAsync(database, shop);
    }

    [Fact]
    public async Task WithEnforcementOn_UsersAreLimitedByTheEntitlement_NotByTheOldPlan()
    {
        var database = await server.CreateDatabaseAsync();
        var shop = await AddShopAsync(database, Entitlement("Active", "{\"max_users\":2}"));
        await using var app = new TestApp(database, TestApp.NewKey(), (Enforce, "true"));
        var admin = app.Token(TestApp.NewUser(shop.TenantId, "Admin"));
        async Task<HttpResponseMessage> AddAsync(string name) => await app.RequestAsync(admin, HttpMethod.Post, "/api/admin/users",
            new { username = name, password = "a-test-password", role = "User" });

        Assert.Equal(HttpStatusCode.OK, (await AddAsync("second.user")).StatusCode);
        var full = await AddAsync("third.user");
        Assert.Equal(HttpStatusCode.BadRequest, full.StatusCode);
        Assert.Contains("Platform Pro", await full.Content.ReadAsStringAsync());

        await using var db = PostgresServer.Context(database);
        await db.TenantEntitlements.ExecuteUpdateAsync(s => s.SetProperty(e => e.LimitsJson, "{}"));
        for (var i = 0; i < 5; i++) // more than the five of the old plan
            Assert.Equal(HttpStatusCode.OK, (await AddAsync($"more.user{i}")).StatusCode);
    }

    // ── the old console ─────────────────────────────────────────────────────

    [Theory]
    [InlineData("Suspended", false)]
    [InlineData("suspended", true)]
    [InlineData("Active", false)]
    public async Task AssignPlan_NeverLiftsASuspension(string status, bool isActive)
    {
        var database = await server.CreateDatabaseAsync();
        var shop = await AddShopAsync(database);
        await using var app = new TestApp(database, TestApp.NewKey());
        var console = app.Token(TestApp.NewUser(Owner, "Admin", "operator.one"));
        await using var db = PostgresServer.Context(database);
        await db.Tenants.Where(t => t.Id == shop.TenantId)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.SubscriptionStatus, status).SetProperty(t => t.IsActive, isActive));
        Task<HttpResponseMessage> AssignAsync() =>
            app.RequestAsync(console, HttpMethod.Put, $"/api/superadmin/tenants/{shop.TenantId}/plan", new { planId = shop.FreePlan });

        var refused = await AssignAsync();
        Assert.Equal((HttpStatusCode.Conflict, "tenant_blocked"), (refused.StatusCode, await TestApp.CodeAsync(refused)));
        var tenant = await db.Tenants.AsNoTracking().SingleAsync(t => t.Id == shop.TenantId);
        Assert.Equal((status, isActive, shop.PaidPlan, shop.ValidUntil),
            (tenant.SubscriptionStatus, tenant.IsActive, tenant.CurrentPlanId!.Value, tenant.SubscriptionValidUntil!.Value));
        Assert.False(await db.AuditLogs.AnyAsync(a => a.Action == "AssignTenantPlan"));

        // Activating is a step of its own. The plan change then says who made it, and what changed.
        Assert.Equal(HttpStatusCode.OK, (await app.RequestAsync(console, HttpMethod.Post, $"/api/superadmin/tenants/{shop.TenantId}/activate")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await AssignAsync()).StatusCode);
        var audit = await db.AuditLogs.AsNoTracking().SingleAsync(a => a.Action == "AssignTenantPlan");
        Assert.Equal(("operator.one", shop.TenantId, shop.TenantId.ToString()), (audit.Username, audit.TenantId, audit.EntityId));
        Assert.Equal((shop.PaidPlan, shop.FreePlan),
            (JsonDocument.Parse(audit.OldValues!).RootElement.GetProperty("PlanId").GetGuid(),
                JsonDocument.Parse(audit.NewValues!).RootElement.GetProperty("PlanId").GetGuid()));
    }

    [Fact]
    public async Task WithEnforcementOn_TheConsoleChangesNoManagedTenant()
    {
        var database = await server.CreateDatabaseAsync();
        var shop = await AddShopAsync(database, Entitlement("Active"));
        await using var app = new TestApp(database, TestApp.NewKey(), (Enforce, "true"));
        var console = app.Token(TestApp.NewUser(Owner, "Admin"));

        foreach (var (method, path) in new[] { (HttpMethod.Put, "plan"), (HttpMethod.Post, "suspend"), (HttpMethod.Post, "activate") })
        {
            var refused = await app.RequestAsync(console, method, $"/api/superadmin/tenants/{shop.TenantId}/{path}", new { planId = shop.FreePlan });
            Assert.Equal((path, HttpStatusCode.Conflict, "tenant_managed_by_platform"), (path, refused.StatusCode, await TestApp.CodeAsync(refused)));
        }
        await AssertOldFieldsUnchangedAsync(database, shop);
        await using var db = PostgresServer.Context(database);
        Assert.False(await db.AuditLogs.AnyAsync(a => a.Action == "SuspendTenant" || a.Action == "ActivateTenant" || a.Action == "AssignTenantPlan"));
    }

    private static async Task<int[]> RaceAsync(string database, params Func<SenicBillingDbContext, Task<int>>[] actions)
    {
        using var start = new Barrier(actions.Length);
        return await Task.WhenAll(actions.Select(action => Task.Factory.StartNew(async () =>
        {
            await using var db = PostgresServer.Context(database);
            await db.Database.OpenConnectionAsync();
            start.SignalAndWait(TimeSpan.FromSeconds(30));
            return await action(db);
        }, TaskCreationOptions.LongRunning).Unwrap()));
    }

    [Fact]
    public async Task AssignPlan_WaitsForASuspensionInProgress_AndDoesNotUndoIt()
    {
        var database = await server.CreateDatabaseAsync();
        var shop = await AddShopAsync(database);
        await using var suspending = PostgresServer.Context(database);
        await using var transaction = await suspending.Database.BeginTransactionAsync();
        await suspending.Tenants.Where(t => t.Id == shop.TenantId)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.SubscriptionStatus, "Suspended").SetProperty(t => t.IsActive, false));

        var assign = Task.Run(async () =>
        {
            await using var db = PostgresServer.Context(database);
            return StatusOf(await new SaTenantsController(db, new JwtTokenService(new ConfigurationBuilder().Build())).As(Owner)
                .AssignPlan(shop.TenantId, new AssignTenantPlanRequest(shop.FreePlan), default));
        });
        await Task.Delay(500);
        Assert.False(assign.IsCompleted);
        await transaction.CommitAsync();

        Assert.Equal(409, await assign);
        var tenant = await suspending.Tenants.AsNoTracking().SingleAsync(t => t.Id == shop.TenantId);
        Assert.Equal(("Suspended", false, shop.PaidPlan), (tenant.SubscriptionStatus, tenant.IsActive, tenant.CurrentPlanId!.Value));
    }

    // ── manual payments and cancellation next to an online payment ──────────

    private static async Task<(Guid DocumentId, Guid BankId, Guid ProductId)> AddDocumentAsync(
        string database, Shop shop, DocumentType type = DocumentType.TaxInvoice, string charge = "chrg_doc")
    {
        await using var db = PostgresServer.Context(database);
        var product = new Product { Id = Guid.NewGuid(), TenantId = shop.TenantId, Name = "Item", StockQuantity = 10m };
        var document = new DocumentHeader
        {
            Id = Guid.NewGuid(), TenantId = shop.TenantId, DocumentType = type, DocumentNumber = "DOC-1",
            DocumentDate = DateTime.UtcNow, Status = DocumentStatus.Issued, TotalBeforeVat = 990m, GrandTotal = 990m,
            Lines = [new DocumentLine { Id = Guid.NewGuid(), Description = "Item", ProductId = product.Id, Quantity = 2m, Unit = "ea" }]
        };
        var bank = new BankStatementTransaction
        {
            Id = Guid.NewGuid(), TenantId = shop.TenantId, TransactionDate = DateTime.UtcNow, Description = "DOC-1", DepositAmount = 990m
        };
        db.Products.Add(product);
        db.DocumentHeaders.Add(document);
        db.BankStatementTransactions.Add(bank);
        db.PaymentTransactions.Add(new PaymentTransaction
        {
            TenantId = shop.TenantId, DocumentId = document.Id, Amount = 990m, PaymentMethod = "promptpay", GatewayReference = charge
        });
        await db.SaveChangesAsync();
        return (document.Id, bank.Id, product.Id);
    }

    private static AccountingService Accounting(SenicBillingDbContext db) => new(db, new DocumentNumberGeneratorService(db));

    private static IServiceProvider Services(SenicBillingDbContext db) =>
        new ServiceCollection().AddSingleton<IAccountingService>(Accounting(db)).BuildServiceProvider();

    private static int Status(IConvertToActionResult result) => StatusOf(result.Convert());

    private static Func<SenicBillingDbContext, Task<int>> Online(IPaymentService gateway, string charge = "chrg_doc") =>
        async db => StatusOf(await new PaymentsController(db, gateway, new SilentHub(), new SilentLine(), NullLogger<PaymentsController>.Instance)
            .As(Guid.Empty, services: Services(db)).OmiseWebhook(ChargeComplete(charge)));

    private static Func<SenicBillingDbContext, Task<int>> MarkPaid(Shop shop, DocumentType type, Guid id) => async db =>
        Status(type == DocumentType.TaxInvoice
            ? await new TaxInvoiceController(db, new DocumentNumberGeneratorService(db)).As(shop.TenantId, services: Services(db)).MarkAsPaid(id, default)
            : await new DebitNoteController(db, new DocumentNumberGeneratorService(db)).As(shop.TenantId, services: Services(db)).MarkAsPaid(id, default));

    private static Func<SenicBillingDbContext, Task<int>> Cancel(Shop shop, DocumentType type, Guid id) => async db =>
        Status(type == DocumentType.TaxInvoice
            ? await new TaxInvoiceController(db, new DocumentNumberGeneratorService(db)).As(shop.TenantId, services: Services(db)).Cancel(id, new CancelDocumentRequest("x"), default)
            : await new DebitNoteController(db, new DocumentNumberGeneratorService(db)).As(shop.TenantId, services: Services(db)).Cancel(id, new CancelDocumentRequest("x"), default));

    private static BankReconciliationController Bank(SenicBillingDbContext db, Shop shop) =>
        new BankReconciliationController(db, Accounting(db)).As(shop.TenantId, services: Services(db));

    private static Func<SenicBillingDbContext, Task<int>> Match(Shop shop, Guid bankId, Guid documentId) => async db =>
        Status(await Bank(db, shop).ManualMatch(bankId, new MatchBankTransactionRequest(DocumentId: documentId), default));

    private static Func<SenicBillingDbContext, Task<int>> AutoMatch(Shop shop) => async db =>
        Status(await Bank(db, shop).AutoReconcile(default));

    [Theory]
    [InlineData(DocumentType.TaxInvoice)]
    [InlineData(DocumentType.DebitNote)]
    public async Task EveryWayToPayADocument_AtTheSameTime_PaysItOnce(DocumentType type)
    {
        for (var round = 0; round < 8; round++)
        {
            var database = await server.CreateDatabaseAsync();
            var shop = await AddShopAsync(database);
            var (documentId, bankId, _) = await AddDocumentAsync(database, shop, type);
            var gateway = new FakePaymentGateway().Paid("chrg_doc", 99_000);

            var statuses = await RaceAsync(database,
                Online(gateway), MarkPaid(shop, type, documentId), Match(shop, bankId, documentId),
                AutoMatch(shop), Online(gateway), MarkPaid(shop, type, documentId));
            Assert.All(statuses, s => Assert.True(s is 200 or 400 or 503, $"{s}"));
            await RaceAsync(database, Online(gateway)); // what Omise does after a 503

            await using var db = PostgresServer.Context(database);
            Assert.Equal(DocumentStatus.Paid, (await db.DocumentHeaders.SingleAsync(d => d.Id == documentId)).Status);
            Assert.Equal(1, await db.JournalEntries.CountAsync(j => j.SourceType == JournalSourceType.Payment && j.SourceId == documentId));

            // The online charge is recorded either as the payment or for Finance, and never both.
            var record = await db.GatewayChargeRecords.SingleAsync();
            var byBank = await db.PaymentTransactions.CountAsync(p => p.PaymentMethod == "bank_transfer");
            Assert.InRange(byBank + (record.Outcome == "Applied" ? 1 : 0), 0, 1);
            if (record.Outcome != "Applied") Assert.Equal("document_already_paid", record.ReviewReason);
            Assert.Equal(byBank == 1 ? BankMatchStatus.Matched : BankMatchStatus.Unmatched,
                (await db.BankStatementTransactions.SingleAsync()).MatchStatus);
        }
    }

    [Theory]
    [InlineData(DocumentType.TaxInvoice)]
    [InlineData(DocumentType.DebitNote)]
    public async Task CancellingADocument_AndAnOnlinePayment_NeverOverlap(DocumentType type)
    {
        for (var round = 0; round < 8; round++)
        {
            var database = await server.CreateDatabaseAsync();
            var shop = await AddShopAsync(database);
            var (documentId, _, productId) = await AddDocumentAsync(database, shop, type);
            var gateway = new FakePaymentGateway().Paid("chrg_doc", 99_000);

            var statuses = await RaceAsync(database, Online(gateway), Cancel(shop, type, documentId), Cancel(shop, type, documentId));
            await RaceAsync(database, Online(gateway));

            await using var db = PostgresServer.Context(database);
            var document = await db.DocumentHeaders.SingleAsync(d => d.Id == documentId);
            var record = await db.GatewayChargeRecords.SingleAsync();
            var payments = await db.JournalEntries.CountAsync(j => j.SourceType == JournalSourceType.Payment);
            var reversals = await db.JournalEntries.CountAsync(j => j.SourceType == JournalSourceType.Reversal);
            var stock = (await db.Products.SingleAsync(p => p.Id == productId)).StockQuantity;
            if (record.Outcome == "Applied" && document.Status == DocumentStatus.Paid)
            {
                Assert.Equal((1, 0, 10m), (payments, reversals, stock));
                Assert.DoesNotContain(200, statuses[1..]); // nobody was told that it was cancelled
            }
            else if (record.Outcome == "Applied")
            {
                // It was already paid when the cancellation started: the payment entry is reversed.
                Assert.Equal((DocumentStatus.Cancelled, 1, 1), (document.Status, payments, reversals));
                Assert.Single(statuses[1..], 200);
            }
            else
            {
                Assert.Equal((DocumentStatus.Cancelled, "document_cancelled", 0), (document.Status, record.ReviewReason!, payments));
                Assert.Single(statuses[1..], 200);
            }
            if (type == DocumentType.TaxInvoice && document.Status == DocumentStatus.Cancelled)
                Assert.Equal(12m, stock); // put back once
        }
    }

    [Theory]
    [InlineData("cancel")]
    [InlineData("mark")]
    [InlineData("match")]
    [InlineData("auto")]
    public async Task EachManualStep_WaitsForAnOnlinePaymentInProgress(string step)
    {
        var database = await server.CreateDatabaseAsync();
        var shop = await AddShopAsync(database);
        var (documentId, bankId, productId) = await AddDocumentAsync(database, shop);

        // An online payment that has the lock and has not finished yet.
        await using var paying = PostgresServer.Context(database);
        await using var transaction = await paying.Database.BeginTransactionAsync();
        await DocumentPayments.LockAsync(paying, documentId, default);
        (await paying.DocumentHeaders.SingleAsync(d => d.Id == documentId)).Status = DocumentStatus.Paid;
        await paying.SaveChangesAsync();

        var manual = Task.Run(() => RaceAsync(database, step switch
        {
            "cancel" => Cancel(shop, DocumentType.TaxInvoice, documentId),
            "mark" => MarkPaid(shop, DocumentType.TaxInvoice, documentId),
            "match" => Match(shop, bankId, documentId),
            _ => AutoMatch(shop)
        }));
        await Task.Delay(700);
        Assert.False(manual.IsCompleted);
        await transaction.CommitAsync();

        // Each one decides again after the wait, and changes nothing.
        Assert.Equal(step switch { "cancel" => 409, "match" => 400, _ => 200 }, Assert.Single(await manual));
        await using var db = PostgresServer.Context(database);
        Assert.Equal(DocumentStatus.Paid, (await db.DocumentHeaders.SingleAsync(d => d.Id == documentId)).Status);
        Assert.Equal(BankMatchStatus.Unmatched, (await db.BankStatementTransactions.SingleAsync()).MatchStatus);
        Assert.Equal((0, 0, 10m), (await db.JournalEntries.CountAsync(), await db.PaymentTransactions.CountAsync(p => p.PaymentMethod == "bank_transfer"),
            (await db.Products.SingleAsync(p => p.Id == productId)).StockQuantity));
    }

    [Fact]
    public async Task OneBankTransaction_PaysOnlyOneDocument()
    {
        for (var round = 0; round < 5; round++)
        {
            var database = await server.CreateDatabaseAsync();
            var shop = await AddShopAsync(database);
            var (first, bankId, _) = await AddDocumentAsync(database, shop);
            Guid second = Guid.NewGuid();
            await using (var db = PostgresServer.Context(database))
            {
                db.DocumentHeaders.Add(new DocumentHeader
                {
                    Id = second, TenantId = shop.TenantId, DocumentType = DocumentType.TaxInvoice, DocumentNumber = "DOC-2",
                    DocumentDate = DateTime.UtcNow, Status = DocumentStatus.Issued, GrandTotal = 990m
                });
                await db.SaveChangesAsync();
            }

            var statuses = await RaceAsync(database, Match(shop, bankId, first), Match(shop, bankId, second), Match(shop, bankId, first));
            Assert.Equal([200, 400, 400], statuses.Order());
            await using var check = PostgresServer.Context(database);
            Assert.Equal(1, await check.DocumentHeaders.CountAsync(d => d.Status == DocumentStatus.Paid));
            Assert.Equal(1, await check.JournalEntries.CountAsync());
        }
    }

    [Theory]
    [InlineData("cancel")]
    [InlineData("mark")]
    [InlineData("match")]
    public async Task WhenTodaysPeriodIsClosed_AManualStepChangesNothingAtAll(string step)
    {
        var database = await server.CreateDatabaseAsync();
        var shop = await AddShopAsync(database);
        var (documentId, bankId, productId) = await AddDocumentAsync(database, shop);
        var lastMonth = DateTime.UtcNow.AddMonths(-1);
        await using (var db = PostgresServer.Context(database))
        {
            var document = await db.DocumentHeaders.Include(d => d.Lines).SingleAsync();
            document.DocumentDate = lastMonth;
            (await db.BankStatementTransactions.SingleAsync()).TransactionDate = lastMonth;
            await db.SaveChangesAsync();
            await Accounting(db).PostSalesDocumentAsync(document);
            db.AccountingPeriodLocks.Add(new AccountingPeriodLock
            {
                Id = Guid.NewGuid(), TenantId = shop.TenantId, Year = DateTime.UtcNow.Year, Month = DateTime.UtcNow.Month, IsLocked = true
            });
            await db.SaveChangesAsync();
        }

        Assert.Equal(new[] { 400 }, await RaceAsync(database, step switch
        {
            "cancel" => Cancel(shop, DocumentType.TaxInvoice, documentId),
            "mark" => MarkPaid(shop, DocumentType.TaxInvoice, documentId),
            _ => Match(shop, bankId, documentId)
        }));
        await using var check = PostgresServer.Context(database);
        Assert.Equal(DocumentStatus.Issued, (await check.DocumentHeaders.SingleAsync()).Status);
        Assert.Equal((1, 10m, BankMatchStatus.Unmatched, 1),
            (await check.JournalEntries.CountAsync(), (await check.Products.SingleAsync(p => p.Id == productId)).StockQuantity,
                (await check.BankStatementTransactions.SingleAsync()).MatchStatus, await check.PaymentTransactions.CountAsync()));
    }

    // ── the migration ───────────────────────────────────────────────────────

    [Fact]
    public async Task TheMigration_OnlyAddsAnEmptyColumn_AndTheVersionBeforeItStillWorks()
    {
        var database = await server.CreateEmptyDatabaseAsync();
        await using var db = PostgresServer.Context(database);
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync("20261130053617_AddGatewayChargeRecords");
        var tenant = Guid.NewGuid();
        async Task InsertAsOldVersionAsync(string name) => await db.Database.ExecuteSqlAsync($"""
            INSERT INTO "AppUsers" ("Id","TenantId","Username","DisplayName","PasswordHash","Role","CreatedAt","IsActive")
            VALUES ({Guid.NewGuid()},{tenant},{name},'Person','x','User',now(),true);
            """);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO "Tenants" ("Id","CompanyName","CreatedAt","IsActive","SubscriptionStatus") VALUES ({tenant},'Old shop',now(),true,'Active');
            """);
        // Names that are shared already must not stop the update.
        await InsertAsOldVersionAsync("cashier");
        await InsertAsOldVersionAsync("Cashier");

        await migrator.MigrateAsync();

        var assembly = db.GetService<IMigrationsAssembly>();
        var migration = assembly.CreateMigration(assembly.Migrations.Single(m => m.Key.EndsWith("_AddUserSecurityStamp")).Value, db.Database.ProviderName!);
        var column = Assert.IsType<Microsoft.EntityFrameworkCore.Migrations.Operations.AddColumnOperation>(Assert.Single(migration.UpOperations));
        Assert.True(column.IsNullable);
        Assert.False(db.Database.HasPendingModelChanges());
        Assert.Equal(3, await db.AppUsers.CountAsync(u => u.SecurityStamp == null)); // the seeded administrator as well
        await InsertAsOldVersionAsync("written.by.the.old.version");
    }
}
