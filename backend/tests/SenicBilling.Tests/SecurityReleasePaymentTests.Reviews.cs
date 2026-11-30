using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SenicBilling.API.Controllers;
using SenicBilling.API.Controllers.SuperAdmin;
using SenicBilling.Application.DTOs;
using SenicBilling.Application.Interfaces;
using SenicBilling.Domain.Entities;
using SenicBilling.Domain.Enums;
using SenicBilling.Infrastructure.BackgroundJobs;
using SenicBilling.Infrastructure.Data;
using SenicBilling.Infrastructure.Entitlements;
using SenicBilling.Infrastructure.Services;
using SenicBilling.Tests.TestSupport;
using static SenicBilling.Tests.TestSupport.SecurityTestHelpers;

namespace SenicBilling.Tests;

/// <summary>Payments under review: what customers see, what Finance can do, and the reminders.</summary>
public partial class SecurityReleasePaymentTests
{
    private static SaBillingController Console(SenicBillingDbContext db) =>
        new SaBillingController(db).As(PlatformTenant.OwnerTenantId, "SuperAdmin");

    /// <summary>Someone who opened the document's link, without signing in.</summary>
    private static PaymentsController Customer(SenicBillingDbContext db, IPaymentService gateway)
    {
        var controller = Payments(db, gateway);
        controller.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity());
        return controller;
    }

    private static SharedDocumentController Documents(
        SenicBillingDbContext db, Guid tenantId, IServiceProvider? services = null) =>
        new SharedDocumentController(db, new DocumentNumberGeneratorService(db), new QuestPdfService())
            .As(tenantId, services: services);

    private static GatewayChargeRecord Review(
        Shop shop, string reason, string chargeId = Charge, Guid? subscriptionId = null, Guid? documentId = null,
        string outcome = GatewayChargeRecord.OutcomeNeedsReview, DateTime? recordedAt = null) => new()
    {
        ChargeId = chargeId, TenantId = shop.TenantId, TenantSubscriptionId = subscriptionId, DocumentId = documentId,
        Purpose = subscriptionId is null ? GatewayChargeRecord.PurposeDocument : GatewayChargeRecord.PurposeSubscription,
        AmountSatang = ProSatang, Currency = "THB", Outcome = outcome, Source = "test",
        ReviewReason = outcome == GatewayChargeRecord.OutcomeApplied ? null : reason,
        RecordedAt = recordedAt ?? DateTime.UtcNow
    };

    private static string CodeOf(IActionResult result) => Body(result).GetProperty("code").GetString()!;

    private static async Task<List<JsonElement>> OpenReviewsAsync(SenicBillingDbContext db) =>
        [.. Body(await Console(db).GetPaymentsToReview(default)).GetProperty("data").EnumerateArray()];

    // ── a document with a payment under review ──────────────────────────────

    private static async Task<JsonElement> PublicViewAsync(SenicBillingDbContext db, Guid documentId)
    {
        var result = await Documents(db, Guid.Empty).GetPublicById(documentId, default);
        return JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(result.Result).Value);
    }

    [Fact]
    public async Task WhileAPaymentIsUnderReview_TheDocumentCannotBePaidAgain_UntilEveryReviewIsResolved()
    {
        await using var db = InMemory();
        var shop = await SeedShopAsync(db);
        var id = await AddDocumentAsync(db, shop, Charge);
        var other = await AddDocumentAsync(db, shop, "chrg_test_other");
        (await db.DocumentHeaders.SingleAsync(d => d.Id == id)).GrandTotal = 1200m; // changed after the QR code was made
        db.GatewayChargeRecords.Add(Review(shop, "amount_mismatch", "chrg_test_second", documentId: id));
        var elsewhere = Review(shop, "amount_mismatch", "chrg_test_elsewhere", documentId: other);
        elsewhere.TenantId = Guid.NewGuid(); // a record of another tenant does not count
        db.GatewayChargeRecords.Add(elsewhere);
        await db.SaveChangesAsync();

        var gateway = new FakePaymentGateway().Paid(Charge, ProSatang);
        Assert.Equal(200, StatusOf(await Payments(db, gateway).OmiseWebhook(ChargeComplete(Charge))));
        Assert.Equal("document_changed", (await db.GatewayChargeRecords.SingleAsync(r => r.ChargeId == Charge)).ReviewReason);

        async Task AssertBlockedAsync()
        {
            var refused = await Customer(db, gateway).CreatePromptPayCharge(id);
            Assert.Equal((409, "payment_under_review"), (StatusOf(refused), CodeOf(refused)));
            Assert.Contains("do not pay again", Body(refused).GetProperty("message").GetString());
            Assert.Equal(0, gateway.Created);

            var shown = Body(await Customer(db, gateway).GetCallbackStatus(documentId: id));
            Assert.True(shown.GetProperty("underReview").GetBoolean());
            Assert.False(shown.GetProperty("isPaid").GetBoolean());
            Assert.Equal("review", shown.GetProperty("paymentStatus").GetString());

            // Anyone with the link can read this: yes or no, and nothing about the payment.
            var page = await PublicViewAsync(db, id);
            Assert.True(page.GetProperty("Data").GetProperty("UnderReview").GetBoolean());
            Assert.DoesNotContain("chrg_", page.GetRawText());
            Assert.DoesNotContain("document_changed", page.GetRawText());
        }

        await AssertBlockedAsync();
        var resolve = new ResolveReviewRequest("refunded", " RF-1 ");
        Assert.Equal(200, StatusOf(await Console(db).ResolvePayment(Charge, resolve, default)));
        await AssertBlockedAsync(); // one more is still open
        Assert.Equal(200, StatusOf(await Console(db).ResolvePayment("chrg_test_second", resolve, default)));

        Assert.False(Body(await Customer(db, gateway).GetCallbackStatus(documentId: id)).GetProperty("underReview").GetBoolean());
        Assert.Equal("pending", Body(await Customer(db, gateway).GetCallbackStatus(documentId: id)).GetProperty("paymentStatus").GetString());
        Assert.False((await PublicViewAsync(db, id)).GetProperty("Data").GetProperty("UnderReview").GetBoolean());
        Assert.Equal("review", (await db.PaymentTransactions.AsNoTracking().SingleAsync(t => t.DocumentId == id)).Status); // history

        // A replay still changes nothing, and the document can be paid again.
        Assert.Equal(200, StatusOf(await Payments(db, gateway).OmiseWebhook(ChargeComplete(Charge))));
        Assert.Equal("Resolved", (await db.GatewayChargeRecords.AsNoTracking().SingleAsync(r => r.ChargeId == Charge)).Outcome);
        Assert.Equal(200, StatusOf(await Customer(db, gateway).CreatePromptPayCharge(id)));
        Assert.Equal(200, StatusOf(await Customer(db, gateway).CreatePromptPayCharge(other)));
        Assert.Equal(2, gateway.Created);
    }

    [Theory]
    [InlineData("a record", "review")]     // the customer has paid: do not pay again
    [InlineData("an old payment", "review")]
    [InlineData("a bank transfer", null)]  // typed or imported by the tenant, so it proves nothing
    [InlineData("another tenant", null)]
    public async Task AnUnpaidDocument_WithAnAppliedOnlinePayment_IsNeverPaidOnlineAgain(string kind, string? shown)
    {
        await using var db = InMemory();
        var shop = await SeedShopAsync(db);
        var id = await AddDocumentAsync(db, shop, Charge, status: DocumentStatus.Overdue);
        if (kind is "a record" or "another tenant")
        {
            var applied = Review(shop, "", "chrg_test_first", documentId: id, outcome: GatewayChargeRecord.OutcomeApplied);
            if (kind == "another tenant") applied.TenantId = Guid.NewGuid();
            db.GatewayChargeRecords.Add(applied);
        }
        else
        {
            db.PaymentTransactions.Add(new PaymentTransaction
            {
                TenantId = shop.TenantId, DocumentId = id, Amount = 990m, GatewayReference = "chrg_test_first", Status = "successful",
                PaymentMethod = kind == "an old payment" ? "promptpay" : "bank_transfer"
            });
        }
        await db.SaveChangesAsync();
        var gateway = new FakePaymentGateway().Paid(Charge, ProSatang);

        Assert.Equal(shown is null ? 200 : 409, StatusOf(await Customer(db, gateway).CreatePromptPayCharge(id)));
        Assert.Equal(shown is null ? 1 : 0, gateway.Created);
        Assert.Equal(shown is not null,
            Body(await Customer(db, gateway).GetCallbackStatus(documentId: id)).GetProperty("underReview").GetBoolean());

        // A QR code made earlier may still be paid. That money is kept, but not applied.
        Assert.Equal(200, StatusOf(await Payments(db, gateway).OmiseWebhook(ChargeComplete(Charge))));
        var record = await db.GatewayChargeRecords.AsNoTracking().SingleAsync(r => r.ChargeId == Charge);
        Assert.Equal(shown is null ? ("Applied", null) : ("NeedsReview", "document_already_paid"), (record.Outcome, record.ReviewReason));
        Assert.Equal(shown is null ? DocumentStatus.Paid : DocumentStatus.Overdue,
            (await db.DocumentHeaders.AsNoTracking().SingleAsync()).Status);
    }

    [Fact]
    public async Task AReview_CountsEvenWhenItsPaymentRowStaysSuccessful()
    {
        await using var db = InMemory();
        var shop = await SeedShopAsync(db);
        var id = await AddDocumentAsync(db, shop, Charge, paymentStatus: "successful");
        await Task.Delay(20);
        await AddDocumentAsync(db, shop, Charge); // the same charge id on another payment
        var gateway = new FakePaymentGateway().Paid(Charge, ProSatang);
        await Payments(db, gateway).OmiseWebhook(ChargeComplete(Charge));
        Assert.Equal(("charge_id_not_unique", (Guid?)id),
            await db.GatewayChargeRecords.Select(r => ValueTuple.Create(r.ReviewReason, r.DocumentId)).SingleAsync());

        var shown = Body(await Customer(db, gateway).GetCallbackStatus(documentId: id));
        Assert.Equal((false, true), (shown.GetProperty("isPaid").GetBoolean(), shown.GetProperty("underReview").GetBoolean()));
        Assert.Equal(409, StatusOf(await Customer(db, gateway).CreatePromptPayCharge(id)));
        Assert.Equal(0, gateway.Created);
    }

    // ── Finance's decision ──────────────────────────────────────────────────

    [Fact]
    public async Task Resolving_RecordsTheDecisionOnce_AndChangesNothingElse()
    {
        await using var db = InMemory();
        var shop = await SeedShopAsync(db, "Suspended", false);
        var paid = await AddPendingAsync(db, shop, status: "Paid");
        var document = await AddDocumentAsync(db, shop, "chrg_test_doc", status: DocumentStatus.Cancelled);
        db.GatewayChargeRecords.AddRange(
            Review(shop, "not_pending", subscriptionId: paid.Id),
            Review(shop, "document_cancelled", "chrg_test_doc", documentId: document),
            Review(shop, "", "chrg_test_applied", documentId: document, outcome: GatewayChargeRecord.OutcomeApplied));
        await db.SaveChangesAsync();

        foreach (var (decision, reference) in new (string?, string?)[]
                 { (null, "RF-1"), ("", "RF-1"), ("apply", "RF-1"), ("refunded", null), ("refunded", "  "), ("refunded", new string('x', 201)) })
        {
            var invalid = await Console(db).ResolvePayment(Charge, new ResolveReviewRequest(decision, reference), default);
            Assert.Equal((400, "invalid_decision"), (StatusOf(invalid), CodeOf(invalid)));
        }
        Assert.Equal(2, (await OpenReviewsAsync(db)).Count);

        var ok = new ResolveReviewRequest("duplicate_refunded", "  RF-77  ");
        foreach (var unknown in new[] { "chrg_test_none", "not a charge" })
            Assert.Equal(404, StatusOf(await Console(db).ResolvePayment(unknown, ok, default)));
        var applied = await Console(db).ResolvePayment("chrg_test_applied", ok, default);
        Assert.Equal((409, "not_under_review"), (StatusOf(applied), CodeOf(applied)));

        foreach (var chargeId in new[] { Charge, "chrg_test_doc" })
        {
            Assert.True(Body(await Console(db).ResolvePayment(chargeId, ok, default)).GetProperty("changed").GetBoolean());
            var repeat = await Console(db).ResolvePayment(chargeId, new ResolveReviewRequest("no_action_needed", "other"), default);
            Assert.False(Body(repeat).GetProperty("changed").GetBoolean());

            var record = await db.GatewayChargeRecords.AsNoTracking().SingleAsync(r => r.ChargeId == chargeId);
            Assert.Equal(("Resolved", "tester"), (record.Outcome, record.ResolvedBy));
            Assert.NotNull(record.ResolvedAt);
            var audit = await db.AuditLogs.SingleAsync(a => a.Action == "ResolveOnlinePaymentReview" && a.EntityId == chargeId);
            Assert.Equal((shop.TenantId, "tester"), (audit.TenantId, audit.Username));
            var saved = JsonDocument.Parse(audit.NewValues!).RootElement;
            Assert.Equal(("duplicate_refunded", "RF-77", "Resolved"),
                (saved.GetProperty("Decision").GetString(), saved.GetProperty("Reference").GetString(), saved.GetProperty("Outcome").GetString()));
            Assert.Contains("NeedsReview", audit.OldValues);
        }

        Assert.Empty(await OpenReviewsAsync(db));
        await AssertNothingChangedAsync(db, shop, "Paid");
        var tenant = await db.Tenants.AsNoTracking().SingleAsync();
        Assert.Equal(("Suspended", false), (tenant.SubscriptionStatus, tenant.IsActive));
        Assert.Equal(DocumentStatus.Cancelled, (await db.DocumentHeaders.AsNoTracking().SingleAsync()).Status);
        Assert.Equal("pending", (await db.PaymentTransactions.AsNoTracking().SingleAsync()).Status);
        Assert.Equal(3, await db.GatewayChargeRecords.CountAsync());
    }

    [Fact]
    public async Task AReviewedPayment_ConfirmsOnlyItsOwnBill()
    {
        await using var db = InMemory();
        var shop = await SeedShopAsync(db);
        var bill = await AddPendingAsync(db, shop, satang: null);
        var similar = await AddPendingAsync(db, shop, "chrg_test_similar", satang: null);
        var foreignTenant = Review(shop, "amount_unknown", "chrg_test_tenant", subscriptionId: bill.Id);
        foreignTenant.TenantId = Guid.NewGuid();
        db.GatewayChargeRecords.AddRange(
            Review(shop, "amount_unknown", subscriptionId: bill.Id),
            Review(shop, "amount_unknown", "chrg_test_similar", subscriptionId: similar.Id),
            Review(shop, "amount_unknown", "chrg_test_done", subscriptionId: bill.Id, outcome: GatewayChargeRecord.OutcomeResolved),
            Review(shop, "", "chrg_test_used", subscriptionId: bill.Id, outcome: GatewayChargeRecord.OutcomeApplied),
            foreignTenant);
        await db.SaveChangesAsync();

        foreach (var wrong in new[] { "chrg_test_similar", "chrg_test_done", "chrg_test_used", "chrg_test_tenant", "chrg_test_none", "BANK-1" })
        {
            var refused = await Console(db).MarkInvoicePaid(bill.Id, default, new MarkPaidRequest(wrong, AmountConfirmed: true));
            Assert.Equal((wrong, 409, "review_not_matched"), (wrong, StatusOf(refused), CodeOf(refused)));
        }
        var unconfirmed = await Console(db).MarkInvoicePaid(bill.Id, default, new MarkPaidRequest(Charge));
        Assert.Equal((409, "amount_not_confirmed"), (StatusOf(unconfirmed), CodeOf(unconfirmed)));
        await AssertNothingChangedAsync(db, shop);
        Assert.Empty(db.AuditLogs);

        var confirmed = Body(await Console(db).MarkInvoicePaid(bill.Id, default, new MarkPaidRequest(Charge, AmountConfirmed: true)));
        Assert.True(confirmed.GetProperty("changed").GetBoolean());
        Assert.Equal(shop.ValidUntil.AddMonths(1), confirmed.GetProperty("data").GetProperty("ValidUntil").GetDateTime());

        Assert.Equal("Paid", (await db.TenantSubscriptions.AsNoTracking().SingleAsync(s => s.Id == bill.Id)).Status);
        Assert.Equal("Pending", (await db.TenantSubscriptions.AsNoTracking().SingleAsync(s => s.Id == similar.Id)).Status);
        Assert.Equal("Resolved", (await db.GatewayChargeRecords.AsNoTracking().SingleAsync(r => r.ChargeId == Charge)).Outcome);
        Assert.Equal("NeedsReview", (await db.GatewayChargeRecords.AsNoTracking().SingleAsync(r => r.ChargeId == "chrg_test_similar")).Outcome);

        var audit = await db.AuditLogs.SingleAsync(a => a.Action == "MarkSaaSInvoicePaid");
        JsonElement before = JsonDocument.Parse(audit.OldValues!).RootElement, after = JsonDocument.Parse(audit.NewValues!).RootElement;
        Assert.Equal(("Pending", shop.ValidUntil, shop.FreePlan, (string?)null),
            (before.GetProperty("Status").GetString(), before.GetProperty("TenantValidUntil").GetDateTime(),
                before.GetProperty("TenantPlanId").GetGuid(), before.GetProperty("ReviewedChargeId").GetString()));
        Assert.Equal(("Paid", shop.ValidUntil.AddMonths(1), shop.ProPlan, Charge),
            (after.GetProperty("Status").GetString(), after.GetProperty("TenantValidUntil").GetDateTime(),
                after.GetProperty("TenantPlanId").GetGuid(), after.GetProperty("ReviewedChargeId").GetString()!));

        // A second click on the bill that is now paid resolves nothing.
        var repeat = await Console(db).MarkInvoicePaid(bill.Id, default, new MarkPaidRequest("chrg_test_similar", true));
        Assert.False(Body(repeat).GetProperty("changed").GetBoolean());
        Assert.Equal("NeedsReview", (await db.GatewayChargeRecords.AsNoTracking().SingleAsync(r => r.ChargeId == "chrg_test_similar")).Outcome);
        Assert.Equal(shop.ValidUntil.AddMonths(1), (await db.Tenants.AsNoTracking().SingleAsync()).SubscriptionValidUntil);
    }

    [Theory]
    [InlineData("not_pending")]
    [InlineData("amount_mismatch")]
    [InlineData("refunded")]
    [InlineData("charge_id_not_unique")]
    public async Task APaymentThatNeedsARefundOrACorrection_CannotConfirmABill(string reason)
    {
        await using var db = InMemory();
        var shop = await SeedShopAsync(db);
        var bill = await AddPendingAsync(db, shop);
        db.GatewayChargeRecords.Add(Review(shop, reason, subscriptionId: bill.Id));
        await db.SaveChangesAsync();

        Assert.False((await OpenReviewsAsync(db)).Single().GetProperty("CanConfirm").GetBoolean());
        var refused = await Console(db).MarkInvoicePaid(bill.Id, default, new MarkPaidRequest(Charge, true));
        Assert.Equal((409, "review_not_confirmable"), (StatusOf(refused), CodeOf(refused)));
        await AssertNothingChangedAsync(db, shop);
        Assert.Equal("NeedsReview", (await db.GatewayChargeRecords.AsNoTracking().SingleAsync()).Outcome);
        Assert.Empty(db.AuditLogs);
    }

    [Fact]
    public async Task ABankTransfer_LeavesTheBillsOnlinePaymentOpen()
    {
        await using var db = InMemory();
        var shop = await SeedShopAsync(db);
        var bill = await AddPendingAsync(db, shop);
        db.GatewayChargeRecords.Add(Review(shop, "amount_mismatch", subscriptionId: bill.Id));
        await db.SaveChangesAsync();

        var listed = Assert.Single(Body(await Console(db).GetSaaSInvoices(default)).GetProperty("data").EnumerateArray().ToList());
        Assert.Equal((Charge, true), (listed.GetProperty("Reference").GetString(), listed.GetProperty("HasOpenReview").GetBoolean()));

        Assert.Equal(200, StatusOf(await Console(db).MarkInvoicePaid(bill.Id, default)));
        Assert.Equal("Paid", (await db.TenantSubscriptions.AsNoTracking().SingleAsync()).Status);
        // Confirming again does not resolve it either.
        Assert.Equal(200, StatusOf(await Console(db).MarkInvoicePaid(bill.Id, default, new MarkPaidRequest(Charge, true))));
        Assert.Equal("NeedsReview", (await db.GatewayChargeRecords.AsNoTracking().SingleAsync()).Outcome);
    }

    [Fact]
    public async Task EveryOpenReview_AndItsExactBill_CanBeReached_HoweverManyThereAre()
    {
        await using var db = InMemory();
        var shop = await SeedShopAsync(db);
        var start = DateTime.UtcNow.AddDays(-1);

        // The oldest bill, behind more than 50 newer and similar ones, at a price that has changed since.
        var bill = await AddPendingAsync(db, shop, satang: 79_000);
        bill.CreatedAt = start.AddDays(-30);
        db.TenantSubscriptions.AddRange(Enumerable.Range(0, 60).Select(i => new TenantSubscription
        {
            TenantId = shop.TenantId, PlanId = shop.ProPlan, Status = "Pending", PaymentMethod = "promptpay",
            OmiseChargeId = $"chrg_new_{i}", CreatedAt = start.AddMinutes(i)
        }));
        var document = await AddDocumentAsync(db, shop, "chrg_test_doc");
        db.GatewayChargeRecords.AddRange(
            Review(shop, "tenant_blocked", subscriptionId: bill.Id, recordedAt: start),
            Review(shop, "document_changed", "chrg_test_doc", documentId: document, recordedAt: start.AddSeconds(1)),
            Review(shop, "tenant_blocked", "chrg_test_gone", subscriptionId: Guid.NewGuid(), recordedAt: start.AddSeconds(2)));
        // All at the same moment, so the order must not depend on the time alone.
        db.GatewayChargeRecords.AddRange(Enumerable.Range(0, 220).Select(i =>
            Review(shop, "document_missing", $"chrg_many_{i:000}", documentId: Guid.NewGuid(), recordedAt: start.AddHours(1))));
        await db.SaveChangesAsync();

        var ids = new List<string>();
        for (var page = 1; page <= 3; page++)
        {
            var body = Body(await Console(db).GetPaymentsToReview(default, page, 100));
            Assert.Equal((223, page, 100),
                (body.GetProperty("total").GetInt32(), body.GetProperty("page").GetInt32(), body.GetProperty("pageSize").GetInt32()));
            ids.AddRange(body.GetProperty("data").EnumerateArray().Select(r => r.GetProperty("ChargeId").GetString()!));
        }
        Assert.Equal([Charge, "chrg_test_doc", "chrg_test_gone", .. Enumerable.Range(0, 220).Select(i => $"chrg_many_{i:000}")], ids);

        var oldest = (await OpenReviewsAsync(db)).Take(3).ToList();
        Assert.Equal((bill.Id, "Pro", "Monthly", "Pending", 790m, true),
            (oldest[0].GetProperty("SubscriptionId").GetGuid(), oldest[0].GetProperty("PlanName").GetString()!,
                oldest[0].GetProperty("BillingCycle").GetString()!, oldest[0].GetProperty("BillStatus").GetString()!,
                oldest[0].GetProperty("ExpectedAmount").GetDecimal(), oldest[0].GetProperty("CanConfirm").GetBoolean()));
        Assert.Equal((document, JsonValueKind.String, false),
            (oldest[1].GetProperty("DocumentId").GetGuid(), oldest[1].GetProperty("DocumentNumber").ValueKind,
                oldest[1].GetProperty("CanConfirm").GetBoolean()));
        Assert.Equal((JsonValueKind.Null, JsonValueKind.Null, false), // its bill no longer exists
            (oldest[2].GetProperty("BillStatus").ValueKind, oldest[2].GetProperty("ExpectedAmount").ValueKind,
                oldest[2].GetProperty("CanConfirm").GetBoolean()));

        async Task<(int Total, List<Guid> Ids)> BillsAsync(string? status, string? search = null, int page = 1)
        {
            var body = Body(await Console(db).GetSaaSInvoices(default, status, search, page));
            return (body.GetProperty("total").GetInt32(),
                [.. body.GetProperty("data").EnumerateArray().Select(b => b.GetProperty("Id").GetGuid())]);
        }
        Assert.DoesNotContain(bill.Id, (await BillsAsync(null)).Ids);
        Assert.Equal((61, bill.Id), ((await BillsAsync("pending", page: 2)).Total, (await BillsAsync("pending", page: 2)).Ids.Last()));
        Assert.Equal([bill.Id], (await BillsAsync("Pending", bill.Id.ToString())).Ids);
        Assert.Equal([bill.Id], (await BillsAsync(null, Charge)).Ids);
        Assert.Equal((61, 0), ((await BillsAsync(null, "SHOP")).Total, (await BillsAsync("Paid")).Total));

        Assert.Equal(200, StatusOf(await Console(db).MarkInvoicePaid(
            oldest[0].GetProperty("SubscriptionId").GetGuid(), default, new MarkPaidRequest(Charge))));
        Assert.Equal([bill.Id], await db.TenantSubscriptions.Where(s => s.Status == "Paid").Select(s => s.Id).ToListAsync());
        Assert.Equal(222, Body(await Console(db).GetPaymentsToReview(default)).GetProperty("total").GetInt32());
    }

    // ── reminders ───────────────────────────────────────────────────────────

    private sealed class FakeEnvironment(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "Tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed record Reminders(ServiceProvider Services, FakeEmail Email, SilentLine Line, LogRecorder Log, Guid DocumentId, Shop Shop)
        : IAsyncDisposable
    {
        public OverdueMonitorWorker Worker =>
            new(Services, LoggerFactory.Create(b => b.AddProvider(Log)).CreateLogger<OverdueMonitorWorker>());

        public SenicBillingDbContext Db() => Services.CreateScope().ServiceProvider.GetRequiredService<SenicBillingDbContext>();

        public async Task<IActionResult> SendByHandAsync()
        {
            using var scope = Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<SenicBillingDbContext>();
            return (await Documents(db, Shop.TenantId, scope.ServiceProvider).SendPaymentReminder(DocumentId, default)).Result!;
        }

        public async Task ResetAsync()
        {
            await using var db = Db();
            (await db.DocumentHeaders.SingleAsync()).LastReminderSentAt = null;
            await db.SaveChangesAsync();
        }

        public ValueTask DisposeAsync() => Services.DisposeAsync();
    }

    private static async Task<Reminders> RemindersAsync(string? frontendBaseUrl, string environment = "Production")
    {
        var name = Guid.NewGuid().ToString();
        FakeEmail email = new();
        SilentLine line = new();
        LogRecorder log = new();
        var services = new ServiceCollection()
            .AddDbContext<SenicBillingDbContext>(o => o.UseInMemoryDatabase(name))
            .AddSingleton<IEmailService>(email)
            .AddSingleton<ILineNotifyService>(line)
            .AddSingleton<IHostEnvironment>(new FakeEnvironment(environment))
            .AddSingleton<IConfiguration>(new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["App:FrontendBaseUrl"] = frontendBaseUrl }).Build())
            .AddLogging(b => b.AddProvider(log))
            .BuildServiceProvider();

        await using var db = services.CreateScope().ServiceProvider.GetRequiredService<SenicBillingDbContext>();
        var shop = await SeedShopAsync(db);
        (await db.Tenants.SingleAsync()).LineNotifyToken = "line";
        var id = await AddDocumentAsync(db, shop, Charge);
        var customer = new Customer { Id = Guid.NewGuid(), TenantId = shop.TenantId, Name = "Customer", Email = "customer@example.test" };
        db.Customers.Add(customer);
        var document = await db.DocumentHeaders.SingleAsync();
        (document.CustomerId, document.DueDate) = (customer.Id, DateTime.UtcNow.AddDays(-2));
        await db.SaveChangesAsync();
        return new Reminders(services, email, line, log, id, shop);
    }

    [Theory]
    [InlineData(null, "Production")]
    [InlineData("", "Production")]
    [InlineData("not a url", "Production")]
    [InlineData("ftp://billing.example.test", "Production")]
    [InlineData("http://localhost:8081", "Production")]
    [InlineData("https://localhost", "Staging")]
    [InlineData("http://127.0.0.1:8081/", "Production")]
    [InlineData("http://[::1]:8081", "Production")]
    public async Task WithoutAPublicAddress_RemindersGoOutWithoutALink_AndTheOperatorIsTold(string? url, string environment)
    {
        await using var reminders = await RemindersAsync(url, environment);
        int Errors() => reminders.Log.Entries.Count(e => e.Level == LogLevel.Error && e.Text.Contains("APP_FRONTEND_BASE_URL"));

        Assert.Equal(1, await reminders.Worker.RunOverdueCheckAsync());
        Assert.Equal([""], reminders.Email.Links);
        Assert.Equal((1, 1), (reminders.Line.Sent, Errors()));

        // A reminder was sent, so the 24 hours still apply: no second e-mail or LINE message.
        Assert.Equal(0, await reminders.Worker.RunOverdueCheckAsync());
        Assert.Equal((1, 1, 2), (reminders.Email.Links.Count, reminders.Line.Sent, Errors())); // one error for each run

        Assert.Equal(200, StatusOf(await reminders.SendByHandAsync()));
        Assert.Equal((2, "", 3), (reminders.Email.Links.Count, reminders.Email.Links[1], Errors()));
        if (!string.IsNullOrEmpty(url))
            Assert.DoesNotContain(reminders.Log.Entries, e => e.Text.Contains(url));
    }

    [Theory]
    [InlineData(" https://billing.example.test/ ", "Production", "https://billing.example.test")]
    [InlineData("https://example.test/billing/", "Production", "https://example.test/billing")]
    [InlineData(null, "Development", "http://localhost:5173")]
    [InlineData("http://localhost:8081", "Development", "http://localhost:8081")]
    public async Task WithAUsableAddress_BothKindsOfReminderLinkToTheDocumentPage(string? url, string environment, string expected)
    {
        await using var reminders = await RemindersAsync(url, environment);
        var link = $"{expected}/print/{reminders.DocumentId}";

        Assert.Equal(1, await reminders.Worker.RunOverdueCheckAsync());
        Assert.Equal(200, StatusOf(await reminders.SendByHandAsync()));

        Assert.Equal([link, link], reminders.Email.Links);
        Assert.DoesNotContain(reminders.Log.Entries, e => e.Level == LogLevel.Error);
    }

    [Fact]
    public void AReminderWithoutALink_HasNoEmptySentence()
    {
        string Body(string link) => SmtpEmailService.PaymentReminderBody("A", "INV-1", 990m, new DateTime(2026, 11, 30), link);

        Assert.Contains("สามารถชำระผ่านลิงก์นี้: https://billing.example.test/print/1", Body("https://billing.example.test/print/1"));
        Assert.DoesNotContain("ติดต่อผู้ออกเอกสาร", Body("https://billing.example.test/print/1"));
        Assert.DoesNotContain("ลิงก์", Body(""));
        Assert.Contains("กรุณาติดต่อผู้ออกเอกสารเพื่อชำระเงิน", Body(""));
        foreach (var part in new[] { "INV-1", "990.00", "30/11/" })
            Assert.Contains(part, Body(""));
    }

    [Theory]
    [InlineData(GatewayChargeRecord.OutcomeNeedsReview)]
    [InlineData(GatewayChargeRecord.OutcomeApplied)] // a payment was applied, but the document does not show it
    public async Task NoReminderIsSent_WhileAPaymentIsUnderReview(string outcome)
    {
        await using var reminders = await RemindersAsync("https://billing.example.test");
        await using (var db = reminders.Db())
        {
            db.GatewayChargeRecords.Add(Review(
                reminders.Shop, "accounting_period_locked", "chrg_test_first", documentId: reminders.DocumentId, outcome: outcome));
            await db.SaveChangesAsync();
        }

        // By hand: refused, and nothing changes.
        var refused = await reminders.SendByHandAsync();
        Assert.Equal((409, "payment_under_review"), (StatusOf(refused), CodeOf(refused)));
        await using (var db = reminders.Db())
        {
            var document = await db.DocumentHeaders.SingleAsync();
            Assert.Equal((DocumentStatus.Issued, (DateTime?)null, (DateTime?)null), (document.Status, document.SentAt, document.LastReminderSentAt));
        }

        // Automatic: the document still becomes overdue, but nothing is sent.
        Assert.Equal(0, await reminders.Worker.RunOverdueCheckAsync());
        await using (var db = reminders.Db())
        {
            var document = await db.DocumentHeaders.SingleAsync();
            Assert.Equal((DocumentStatus.Overdue, (DateTime?)null), (document.Status, document.LastReminderSentAt));
        }
        Assert.Equal((0, 0), (reminders.Email.Links.Count, reminders.Line.Sent));

        if (outcome != GatewayChargeRecord.OutcomeNeedsReview) return;
        await using (var db = reminders.Db())
            Assert.Equal(200, StatusOf(await Console(db).ResolvePayment("chrg_test_first", new ResolveReviewRequest("refunded", "RF-1"), default)));
        Assert.Equal(1, await reminders.Worker.RunOverdueCheckAsync());
        Assert.Equal((1, 1), (reminders.Email.Links.Count, reminders.Line.Sent));
    }
}
