using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SenicBilling.API.Controllers;
using SenicBilling.API.Controllers.SuperAdmin;
using SenicBilling.Application.Interfaces;
using SenicBilling.Application.Services;
using SenicBilling.Domain.Entities;
using SenicBilling.Domain.Enums;
using SenicBilling.Infrastructure.Data;
using SenicBilling.Infrastructure.Entitlements;
using SenicBilling.Infrastructure.Services;
using SenicBilling.Tests.TestSupport;
using static SenicBilling.Tests.TestSupport.SecurityTestHelpers;

namespace SenicBilling.Tests;

/// <summary>The rules for online payments. The races are in SecurityReleasePostgresTests.</summary>
public partial class SecurityReleasePaymentTests
{
    private const string Charge = "chrg_test_0001";
    private const long ProSatang = 99_000;

    private sealed record Shop(Guid TenantId, Guid FreePlan, Guid ProPlan, DateTime ValidUntil);

    private static async Task<Shop> SeedShopAsync(
        SenicBillingDbContext db, string status = "Active", bool isActive = true)
    {
        var shop = new Shop(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), DateTime.UtcNow.AddDays(10));
        db.SubscriptionPlans.AddRange(
            new SubscriptionPlan { Id = shop.FreePlan, Name = "Free", IsActive = true },
            new SubscriptionPlan { Id = shop.ProPlan, Name = "Pro", MonthlyPrice = 990m, YearlyPrice = 9900m, IsActive = true });
        db.Tenants.Add(new Tenant
        {
            Id = shop.TenantId, CompanyName = "Shop", IsActive = isActive, SubscriptionStatus = status,
            CurrentPlanId = shop.FreePlan, SubscriptionValidUntil = shop.ValidUntil
        });
        await db.SaveChangesAsync();
        return shop;
    }

    private static async Task<TenantSubscription> AddPendingAsync(
        SenicBillingDbContext db, Shop shop, string chargeId = Charge, long? satang = ProSatang, string status = "Pending")
    {
        var row = new TenantSubscription
        {
            TenantId = shop.TenantId, PlanId = shop.ProPlan, Status = status, PaymentMethod = "promptpay",
            OmiseChargeId = chargeId, ChargedAmountSatang = satang,
            StartDate = DateTime.UtcNow, EndDate = DateTime.UtcNow.AddMonths(1)
        };
        db.TenantSubscriptions.Add(row);
        await db.SaveChangesAsync();
        return row;
    }

    private static TenantSubscriptionController Subscriptions(
        SenicBillingDbContext db, IPaymentService gateway, Guid tenantId, bool enforce = false)
    {
        var services = new ServiceCollection()
            .AddSingleton<IEntitlementService>(new EntitlementService(
                db, Options.Create(new PlatformIntegrationOptions { EnforceEntitlements = enforce })))
            .BuildServiceProvider();
        return new TenantSubscriptionController(db, gateway, NullLogger<TenantSubscriptionController>.Instance)
            .As(tenantId, services: services);
    }

    private static PaymentsController Payments(SenicBillingDbContext db, IPaymentService gateway, IServiceProvider? services = null) =>
        new PaymentsController(db, gateway, new SilentHub(), new SilentLine(), NullLogger<PaymentsController>.Instance)
            .As(Guid.Empty, services: services);

    private static async Task AssertNothingChangedAsync(SenicBillingDbContext db, Shop shop, string subscriptionStatus = "Pending")
    {
        var tenant = await db.Tenants.AsNoTracking().SingleAsync(t => t.Id == shop.TenantId);
        Assert.Equal((shop.FreePlan, shop.ValidUntil), (tenant.CurrentPlanId!.Value, tenant.SubscriptionValidUntil!.Value));
        Assert.All(await db.TenantSubscriptions.AsNoTracking().ToListAsync(), s => Assert.Equal(subscriptionStatus, s.Status));
    }

    // ── the lookup ──────────────────────────────────────────────────────────

    private sealed class FakeHttp(HttpStatusCode status, string body, Exception? error = null) : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!.AbsoluteUri);
            return error is not null
                ? throw error
                : Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
        }
    }

    private static OmisePaymentService Omise(HttpMessageHandler handler) =>
        new(new ConfigurationBuilder().Build(), NullLogger<OmisePaymentService>.Instance, handler);

    private static string ChargeJson(
        string id = Charge, string status = "successful", string paid = "true", string amount = "99000", string extra = "") =>
        $$"""{"object":"charge","id":"{{id}}","status":"{{status}}","paid":{{paid}},"amount":{{amount}},"currency":"THB"{{extra}}}""";

    [Fact]
    public async Task Lookup_ReturnsWhatOmiseSays()
    {
        var http = new FakeHttp(HttpStatusCode.OK, ChargeJson());
        var lookup = await Omise(http).GetChargeAsync(Charge);
        Assert.Equal(PaymentChargeLookupStatus.Found, lookup.Status);
        Assert.Equal(new PaymentCharge(Charge, "successful", true, 99_000, "THB"), lookup.Charge);
        Assert.True(lookup.Charge!.IsPaid);
        Assert.Equal([$"https://api.omise.co/charges/{Charge}"], http.Requests);

        async Task<PaymentCharge> Read(string json) => (await Omise(new FakeHttp(HttpStatusCode.OK, json)).GetChargeAsync(Charge)).Charge!;
        Assert.False((await Read(ChargeJson(status: "failed", paid: "false"))).IsPaid);
        Assert.False((await Read(ChargeJson(status: "successful", paid: "false"))).IsPaid);
        Assert.False((await Read(ChargeJson(status: "reversed"))).IsPaid);
        Assert.True((await Read(ChargeJson(status: "pending", paid: "false"))).IsPending);
        Assert.Equal(5, (await Read(ChargeJson(extra: ",\"refunded_amount\":5"))).RefundedSatang);
        Assert.Equal(6, (await Read(ChargeJson(extra: ",\"refunded\":6"))).RefundedSatang);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, "{}", PaymentChargeLookupStatus.NotFound)]
    [InlineData(HttpStatusCode.Unauthorized, "{}", PaymentChargeLookupStatus.Unavailable)]
    [InlineData(HttpStatusCode.TooManyRequests, "{}", PaymentChargeLookupStatus.Unavailable)]
    [InlineData(HttpStatusCode.Found, "{}", PaymentChargeLookupStatus.Unavailable)]
    [InlineData(HttpStatusCode.InternalServerError, "", PaymentChargeLookupStatus.Unavailable)]
    [InlineData(HttpStatusCode.OK, "not json", PaymentChargeLookupStatus.Unavailable)]
    [InlineData(HttpStatusCode.OK, "[]", PaymentChargeLookupStatus.Unavailable)]
    [InlineData(HttpStatusCode.OK, """{"id":"chrg_test_0001","status":"successful"}""", PaymentChargeLookupStatus.Unavailable)]
    public async Task Lookup_TellsAFinalAnswerFromATemporaryOne(HttpStatusCode status, string body, PaymentChargeLookupStatus expected) =>
        Assert.Equal(expected, (await Omise(new FakeHttp(status, body)).GetChargeAsync(Charge)).Status);

    [Fact]
    public async Task Lookup_RefusesAnotherChargesAnswer_AndSurvivesANetworkError()
    {
        Assert.Equal(PaymentChargeLookupStatus.Unavailable,
            (await Omise(new FakeHttp(HttpStatusCode.OK, ChargeJson(id: "chrg_test_9999"))).GetChargeAsync(Charge)).Status);
        Assert.Equal(PaymentChargeLookupStatus.Unavailable,
            (await Omise(new FakeHttp(HttpStatusCode.OK, "", new HttpRequestException("down"))).GetChargeAsync(Charge)).Status);
        Assert.Equal(PaymentChargeLookupStatus.Unavailable,
            (await Omise(new FakeHttp(HttpStatusCode.OK, "", new TaskCanceledException("slow"))).GetChargeAsync(Charge)).Status);
    }

    public static TheoryData<string?> BadChargeIds => new()
    {
        null, "", " ", "chrg_", "x", "FREE_1234", "BANK-1234", "chrg_a/../customers", "chrg_a?b=c", "chrg_a#b", "chrg_a b",
        "chrg_a\n", " chrg_a", "CHRG_A", "chrg_" + new string('a', 100)
    };

    [Theory]
    [MemberData(nameof(BadChargeIds))]
    public async Task AMissingOrInvalidChargeId_ChangesNothing_AndNeverReachesOmise(string? id)
    {
        var http = new FakeHttp(HttpStatusCode.OK, ChargeJson());
        Assert.Equal(PaymentChargeLookupStatus.NotFound, (await Omise(http).GetChargeAsync(id!)).Status);
        Assert.Empty(http.Requests);

        await using var db = InMemory();
        var shop = await SeedShopAsync(db);
        var row = await AddPendingAsync(db, shop, id ?? "");
        var document = await AddDocumentAsync(db, shop, id ?? "");
        var gateway = new FakePaymentGateway().Paid(id ?? "", ProSatang);

        foreach (var extra in new object?[] { null, $"SUB:{shop.TenantId}:{row.Id}", shop.TenantId, new { tenantId = shop.TenantId, subscriptionId = row.Id }, new { DocumentId = document } })
        {
            Assert.Equal(200, StatusOf(await Subscriptions(db, gateway, shop.TenantId).OmiseWebhook(ChargeComplete(id, extra))));
            Assert.Equal(200, StatusOf(await Payments(db, gateway).OmiseWebhook(ChargeComplete(id, extra))));
        }

        Assert.Equal(0, gateway.Lookups);
        await AssertNothingChangedAsync(db, shop);
        Assert.Equal(DocumentStatus.Issued, (await db.DocumentHeaders.AsNoTracking().SingleAsync()).Status);
        Assert.Empty(db.GatewayChargeRecords);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("\"charge.complete\"")]
    [InlineData("""{"key":5,"data":{"id":"chrg_test_0001"}}""")]
    [InlineData("""{"key":"charge.create","data":{"id":"chrg_test_0001"}}""")]
    [InlineData("""{"key":"charge.complete"}""")]
    [InlineData("""{"key":"charge.complete","data":"chrg_test_0001"}""")]
    [InlineData("""{"key":"charge.complete","data":{"id":5}}""")]
    [InlineData("""{"key":"charge.complete","data":{"status":"successful"}}""")]
    public void OnlyACompletedChargeWithAnId_IsReadFromAWebhookBody(string json) =>
        Assert.Null(GatewayCharges.CompletedChargeId(JsonDocument.Parse(json).RootElement));

    // ── subscriptions ───────────────────────────────────────────────────────

    [Fact]
    public async Task APaidCharge_AppliesOnce_HoweverOftenItIsReported()
    {
        await using var db = InMemory();
        var shop = await SeedShopAsync(db);
        var row = await AddPendingAsync(db, shop);
        var gateway = new FakePaymentGateway().Paid(Charge, ProSatang);
        var controller = Subscriptions(db, gateway, shop.TenantId);

        Assert.True(Body(await controller.GetCheckoutStatus(row.Id, default)).GetProperty("isPaid").GetBoolean());
        for (var i = 0; i < 3; i++)
            Assert.Equal(200, StatusOf(await controller.OmiseWebhook(ChargeComplete(Charge))));
        Assert.True(Body(await controller.GetCheckoutStatus(row.Id, default)).GetProperty("isPaid").GetBoolean());

        var tenant = await db.Tenants.AsNoTracking().SingleAsync();
        Assert.Equal(shop.ProPlan, tenant.CurrentPlanId);
        Assert.Equal(shop.ValidUntil.AddMonths(1), tenant.SubscriptionValidUntil);
        var record = await db.GatewayChargeRecords.SingleAsync();
        Assert.Equal(
            (Charge, "Applied", (string?)null, ProSatang, "THB", "OmiseStatusPoll", (Guid?)row.Id),
            (record.ChargeId, record.Outcome, record.ReviewReason, record.AmountSatang, record.Currency, record.Source, record.TenantSubscriptionId));
        Assert.Equal(1, gateway.Lookups); // a repeat is answered from the record
    }

    [Fact]
    public async Task AnotherPaidCharge_NeverPaysForASubscriptionOrDocumentNamedInTheBody()
    {
        await using var db = InMemory();
        var shop = await SeedShopAsync(db);
        var row = await AddPendingAsync(db, shop);
        var document = await AddDocumentAsync(db, shop, "chrg_test_doc");
        var gateway = new FakePaymentGateway().Paid("chrg_test_other", ProSatang);

        foreach (var extra in new object[] { $"SUB:{shop.TenantId}:{row.Id}", shop.TenantId, new { tenantId = shop.TenantId, subscriptionId = row.Id }, new { DocumentId = document } })
        {
            Assert.Equal(200, StatusOf(await Subscriptions(db, gateway, shop.TenantId).OmiseWebhook(ChargeComplete("chrg_test_other", extra))));
            Assert.Equal(200, StatusOf(await Payments(db, gateway).OmiseWebhook(ChargeComplete("chrg_test_other", extra))));
        }

        await AssertNothingChangedAsync(db, shop);
        Assert.Equal(DocumentStatus.Issued, (await db.DocumentHeaders.AsNoTracking().SingleAsync()).Status);
        Assert.Empty(db.GatewayChargeRecords);
        Assert.Equal(0, gateway.Lookups);
    }

    [Theory]
    [InlineData(ProSatang - 1, "THB", 0L, "amount_mismatch")]
    [InlineData(ProSatang + 1, "THB", 0L, "amount_mismatch")]
    [InlineData(2_000L, "THB", 0L, "amount_mismatch")]
    [InlineData(ProSatang, "USD", 0L, "amount_mismatch")]
    [InlineData(ProSatang, "THB", ProSatang, "refunded")]
    public async Task AChargeWithTheWrongMoney_IsKeptForReview_NotApplied(long satang, string currency, long refunded, string reason)
    {
        await using var db = InMemory();
        var shop = await SeedShopAsync(db);
        var row = await AddPendingAsync(db, shop);
        await AddDocumentAsync(db, shop, "chrg_test_doc");
        var gateway = new FakePaymentGateway().Paid(Charge, satang, currency, refunded).Paid("chrg_test_doc", satang, currency, refunded);

        Assert.Equal(200, StatusOf(await Subscriptions(db, gateway, shop.TenantId).OmiseWebhook(ChargeComplete(Charge))));
        Assert.Equal(200, StatusOf(await Payments(db, gateway).OmiseWebhook(ChargeComplete("chrg_test_doc"))));

        await AssertNothingChangedAsync(db, shop);
        Assert.Equal(DocumentStatus.Issued, (await db.DocumentHeaders.AsNoTracking().SingleAsync()).Status);
        Assert.Equal(2, await db.GatewayChargeRecords.CountAsync(r =>
            r.Outcome == "NeedsReview" && r.ReviewReason == reason && r.AmountSatang == satang));

        var status = Body(await Subscriptions(db, gateway, shop.TenantId).GetCheckoutStatus(row.Id, default));
        Assert.False(status.GetProperty("isPaid").GetBoolean());
        Assert.True(status.GetProperty("underReview").GetBoolean()); // the customer is told not to pay again
    }

    [Theory]
    [InlineData("failed", 200)]
    [InlineData("expired", 200)]
    [InlineData("reversed", 200)]
    [InlineData("pending", 503)] // not final yet
    public async Task AnUnpaidCharge_ChangesNothing(string omiseStatus, int expected)
    {
        await using var db = InMemory();
        var shop = await SeedShopAsync(db);
        var row = await AddPendingAsync(db, shop);
        await AddDocumentAsync(db, shop, "chrg_test_doc");
        var gateway = new FakePaymentGateway();
        foreach (var id in new[] { Charge, "chrg_test_doc" })
            gateway.Set(id, PaymentChargeLookup.Found(new PaymentCharge(id, omiseStatus, omiseStatus == "reversed", ProSatang, "THB")));

        Assert.Equal(expected, StatusOf(await Subscriptions(db, gateway, shop.TenantId).OmiseWebhook(ChargeComplete(Charge))));
        Assert.Equal(expected, StatusOf(await Payments(db, gateway).OmiseWebhook(ChargeComplete("chrg_test_doc"))));
        Assert.Equal("Pending", Body(await Subscriptions(db, gateway, shop.TenantId).GetCheckoutStatus(row.Id, default)).GetProperty("status").GetString());

        await AssertNothingChangedAsync(db, shop);
        Assert.Empty(db.GatewayChargeRecords);
    }

    [Fact]
    public async Task ATemporaryGatewayFailure_IsRetryable_AndTheRetryApplies()
    {
        await using var db = InMemory();
        var shop = await SeedShopAsync(db);
        await AddPendingAsync(db, shop);
        await AddDocumentAsync(db, shop, "chrg_test_doc");
        var wrongAnswer = PaymentChargeLookup.Found(new PaymentCharge("chrg_test_else", "successful", true, ProSatang, "THB"));
        var gateway = new FakePaymentGateway();

        foreach (var answer in new[] { PaymentChargeLookup.Unavailable, wrongAnswer })
        {
            gateway.Set(Charge, answer).Set("chrg_test_doc", answer);
            Assert.Equal(503, StatusOf(await Subscriptions(db, gateway, shop.TenantId).OmiseWebhook(ChargeComplete(Charge))));
            Assert.Equal(503, StatusOf(await Payments(db, gateway).OmiseWebhook(ChargeComplete("chrg_test_doc"))));
            await AssertNothingChangedAsync(db, shop);
            Assert.Empty(db.GatewayChargeRecords);
        }

        gateway.Paid(Charge, ProSatang).Paid("chrg_test_doc", ProSatang);
        Assert.Equal(200, StatusOf(await Subscriptions(db, gateway, shop.TenantId).OmiseWebhook(ChargeComplete(Charge))));
        Assert.Equal(200, StatusOf(await Payments(db, gateway).OmiseWebhook(ChargeComplete("chrg_test_doc"))));
        Assert.Equal(2, await db.GatewayChargeRecords.CountAsync(r => r.Outcome == "Applied"));
    }

    [Theory]
    [InlineData("Suspended", true)]
    [InlineData("suspended", true)]
    [InlineData("Active", false)]
    public async Task ABlockedTenant_StaysBlocked_AndItsPaymentIsKept(string status, bool isActive)
    {
        foreach (var byWebhook in new[] { true, false })
        {
            await using var db = InMemory();
            var shop = await SeedShopAsync(db, status, isActive);
            var row = await AddPendingAsync(db, shop);
            var gateway = new FakePaymentGateway().Paid(Charge, ProSatang);
            var controller = Subscriptions(db, gateway, shop.TenantId);

            var result = byWebhook
                ? await controller.OmiseWebhook(ChargeComplete(Charge))
                : await controller.GetCheckoutStatus(row.Id, default);
            Assert.Equal(200, StatusOf(result));

            await AssertNothingChangedAsync(db, shop); // Pending: the import does not treat it as paid
            var tenant = await db.Tenants.AsNoTracking().SingleAsync();
            Assert.Equal((status, isActive), (tenant.SubscriptionStatus, tenant.IsActive));
            var record = await db.GatewayChargeRecords.SingleAsync();
            Assert.Equal(("NeedsReview", "tenant_blocked"), (record.Outcome, record.ReviewReason));
            Assert.True(await db.AuditLogs.AnyAsync(a => a.Action == "OnlinePaymentNeedsReview" && a.TenantId == shop.TenantId));
        }
    }

    [Fact]
    public async Task WithEnforcementOn_TheEntitlementBlocksCheckoutAndActivationToo()
    {
        await using var db = InMemory();
        var shop = await SeedShopAsync(db);
        await AddPendingAsync(db, shop);
        db.TenantEntitlements.Add(new TenantEntitlement
        {
            TenantId = shop.TenantId, Version = 1, Status = "Suspended", PlanCode = "pro", PlanName = "Pro",
            LimitsJson = "{}", FeaturesJson = "[]"
        });
        await db.SaveChangesAsync();
        var gateway = new FakePaymentGateway().Paid(Charge, ProSatang);
        var controller = Subscriptions(db, gateway, shop.TenantId, enforce: true);

        Assert.Equal(403, StatusOf(await controller.Checkout(new CheckoutRequest { PlanId = shop.FreePlan }, default)));
        Assert.Equal(200, StatusOf(await controller.OmiseWebhook(ChargeComplete(Charge))));
        await AssertNothingChangedAsync(db, shop);
        // Not "tenant_blocked": a payment with that reason could still be used to confirm the bill,
        // which would change the old plan fields.
        Assert.Equal("managed_by_platform", (await db.GatewayChargeRecords.SingleAsync()).ReviewReason);

        // With enforcement off the entitlement has no effect, as before.
        Assert.Equal(200, StatusOf(await Subscriptions(db, gateway, shop.TenantId).Checkout(new CheckoutRequest { PlanId = shop.FreePlan }, default)));
    }

    [Theory]
    [InlineData("Paid", "not_pending")]     // an operator already confirmed it
    [InlineData("Canceled", "not_pending")]
    public async Task ASubscriptionThatIsNoLongerPending_IsNotActivated_AndThePaymentIsKept(string status, string reason)
    {
        await using var db = InMemory();
        var shop = await SeedShopAsync(db);
        await AddPendingAsync(db, shop, status: status);
        var gateway = new FakePaymentGateway().Paid(Charge, ProSatang);

        Assert.Equal(200, StatusOf(await Subscriptions(db, gateway, shop.TenantId).OmiseWebhook(ChargeComplete(Charge))));
        await AssertNothingChangedAsync(db, shop, status);
        Assert.Equal(reason, (await db.GatewayChargeRecords.SingleAsync()).ReviewReason);
    }

    [Fact]
    public async Task ASubscriptionActivatedBeforeThisRelease_IsNeverExtendedAgain()
    {
        await using var db = InMemory();
        var shop = await SeedShopAsync(db);
        await AddPendingAsync(db, shop, satang: null, status: "Active"); // a card or PromptPay row: Active, no record
        var gateway = new FakePaymentGateway().Paid(Charge, ProSatang);

        Assert.Equal(200, StatusOf(await Subscriptions(db, gateway, shop.TenantId).OmiseWebhook(ChargeComplete(Charge))));
        await AssertNothingChangedAsync(db, shop, "Active");
        Assert.Empty(db.GatewayChargeRecords);
    }

    private static AuditLog InitiatedAudit(Shop shop, TenantSubscription row, decimal amount, string chargeId = Charge) => new()
    {
        Id = Guid.NewGuid(), TenantId = shop.TenantId, Username = "admin", Action = "InitiateSubscriptionPromptPay",
        EntityName = "TenantSubscription", EntityId = row.Id.ToString(), Timestamp = DateTime.UtcNow,
        NewValues = JsonSerializer.Serialize(new { PlanId = row.PlanId, PlanName = "Pro", BillingCycle = "Monthly", Amount = amount, ChargeId = chargeId })
    };

    [Fact]
    public async Task APendingRowFromBeforeThisRelease_CompletesFromItsAuditRecord_NotFromTodaysPrice()
    {
        await using var db = InMemory();
        var shop = await SeedShopAsync(db);
        var row = await AddPendingAsync(db, shop, satang: null);
        db.AuditLogs.Add(InitiatedAudit(shop, row, 790.0000m)); // the price when the charge was created
        await db.SaveChangesAsync();

        Assert.Equal(200, StatusOf(await Subscriptions(db, new FakePaymentGateway().Paid(Charge, 79_000), shop.TenantId)
            .OmiseWebhook(ChargeComplete(Charge))));
        Assert.Equal(shop.ProPlan, (await db.Tenants.AsNoTracking().SingleAsync()).CurrentPlanId);
        Assert.Equal("Applied", (await db.GatewayChargeRecords.SingleAsync()).Outcome);
    }

    [Theory]
    [InlineData("none")]
    [InlineData("other charge")]
    [InlineData("other tenant")]
    [InlineData("two amounts")]
    [InlineData("damaged")]
    public async Task APendingRowFromBeforeThisRelease_ThatCannotBeVerified_IsLeftForReview(string problem)
    {
        await using var db = InMemory();
        var shop = await SeedShopAsync(db);
        var row = await AddPendingAsync(db, shop, satang: null);
        var audit = InitiatedAudit(shop, row, 990m, problem == "other charge" ? "chrg_test_0002" : Charge);
        if (problem == "other tenant") audit.TenantId = Guid.NewGuid();
        if (problem == "damaged") audit.NewValues = "{\"Amount\":990,\"ChargeId\":";
        if (problem != "none") db.AuditLogs.Add(audit);
        if (problem == "two amounts") db.AuditLogs.Add(InitiatedAudit(shop, row, 1m));
        await db.SaveChangesAsync();

        Assert.Equal(200, StatusOf(await Subscriptions(db, new FakePaymentGateway().Paid(Charge, ProSatang), shop.TenantId)
            .OmiseWebhook(ChargeComplete(Charge))));
        await AssertNothingChangedAsync(db, shop);
        Assert.Equal("amount_unknown", (await db.GatewayChargeRecords.SingleAsync()).ReviewReason);
    }

    [Fact]
    public async Task AChargeIdOnTwoSubscriptions_IsLeftForReview()
    {
        await using var db = InMemory();
        var shop = await SeedShopAsync(db);
        await AddPendingAsync(db, shop);
        await AddPendingAsync(db, shop);

        Assert.Equal(200, StatusOf(await Subscriptions(db, new FakePaymentGateway().Paid(Charge, ProSatang), shop.TenantId)
            .OmiseWebhook(ChargeComplete(Charge))));
        await AssertNothingChangedAsync(db, shop);
        Assert.Equal("charge_id_not_unique", (await db.GatewayChargeRecords.SingleAsync()).ReviewReason);
    }

    // ── checkout ────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("card")]
    [InlineData(" CARD ")]
    [InlineData("")]
    [InlineData(null)]
    public async Task PaidCardCheckout_IsRefused_BeforeAnyCharge(string? method)
    {
        await using var db = InMemory();
        var shop = await SeedShopAsync(db);
        var gateway = new FakePaymentGateway();

        foreach (var cycle in new[] { "Monthly", "Yearly" })
        {
            var result = await Subscriptions(db, gateway, shop.TenantId)
                .Checkout(new CheckoutRequest { PlanId = shop.ProPlan, PaymentMethod = method!, BillingCycle = cycle }, default);
            Assert.Equal(400, StatusOf(result));
            Assert.Equal("card_payment_unavailable", Body(result).GetProperty("code").GetString());
        }

        Assert.Equal((0, 0), (gateway.Created, gateway.Lookups));
        await AssertNothingChangedAsync(db, shop);
        Assert.Empty(db.TenantSubscriptions);
        Assert.DoesNotContain(typeof(IPaymentService).GetMethods(), m => m.Name.Contains("Card")); // nothing can charge one
    }

    [Fact]
    public async Task FreePlans_PromptPay_AndBankTransfer_KeepWorking()
    {
        await using var db = InMemory();
        var shop = await SeedShopAsync(db, status: "Trial");
        var gateway = new FakePaymentGateway { NextChargeId = Charge };
        var controller = Subscriptions(db, gateway, shop.TenantId);

        // The web page sends "card" for a free plan.
        var free = Body(await controller.Checkout(new CheckoutRequest { PlanId = shop.FreePlan, PaymentMethod = "card" }, default));
        Assert.Equal("Active", free.GetProperty("status").GetString());
        Assert.Equal("Active", (await db.Tenants.AsNoTracking().SingleAsync()).SubscriptionStatus);
        Assert.Equal(0, gateway.Created);

        var promptPay = Body(await controller.Checkout(
            new CheckoutRequest { PlanId = shop.ProPlan, PaymentMethod = "promptpay", BillingCycle = "Yearly" }, default));
        Assert.Equal("Pending", promptPay.GetProperty("status").GetString());
        Assert.Equal(990_000, (await db.TenantSubscriptions.AsNoTracking().SingleAsync(s => s.OmiseChargeId == Charge)).ChargedAmountSatang);

        var bank = Body(await controller.Checkout(new CheckoutRequest { PlanId = shop.ProPlan, PaymentMethod = "bank_transfer" }, default));
        Assert.Equal("Pending", bank.GetProperty("status").GetString());
        Assert.Equal(1, gateway.Created);
        Assert.Equal(shop.FreePlan, (await db.Tenants.AsNoTracking().SingleAsync()).CurrentPlanId);
    }

    [Theory]
    [InlineData("Suspended", true)]
    [InlineData("SUSPENDED", true)]
    [InlineData("Active", false)]
    public async Task NoCheckout_WorksForABlockedTenant(string status, bool isActive)
    {
        await using var db = InMemory();
        var shop = await SeedShopAsync(db, status, isActive);
        var gateway = new FakePaymentGateway();

        foreach (var (plan, method) in new[]
                 { (shop.FreePlan, "card"), (shop.FreePlan, "promptpay"), (shop.ProPlan, "card"), (shop.ProPlan, "promptpay"), (shop.ProPlan, "bank_transfer") })
        {
            Assert.Equal(403, StatusOf(await Subscriptions(db, gateway, shop.TenantId)
                .Checkout(new CheckoutRequest { PlanId = plan, PaymentMethod = method }, default)));
        }

        var tenant = await db.Tenants.AsNoTracking().SingleAsync();
        Assert.Equal((status, isActive, shop.ValidUntil), (tenant.SubscriptionStatus, tenant.IsActive, tenant.SubscriptionValidUntil!.Value));
        Assert.Empty(db.TenantSubscriptions);
        Assert.Equal(0, gateway.Created);
    }

    // ── mark-paid (bank transfer) ───────────────────────────────────────────

    [Fact]
    public async Task MarkPaid_WorksOnce_OnAPendingBill()
    {
        await using var db = InMemory();
        var shop = await SeedShopAsync(db);
        var row = await AddPendingAsync(db, shop, "BANK-1234", satang: null);
        var console = new SaBillingController(db).As(PlatformTenant.OwnerTenantId, "SuperAdmin");

        Assert.Equal(200, StatusOf(await console.MarkInvoicePaid(row.Id, default)));
        var first = await db.Tenants.AsNoTracking().SingleAsync();
        // One period after the time the tenant still had, not the end date written at checkout.
        Assert.Equal((shop.ProPlan, (DateTime?)shop.ValidUntil.AddMonths(1)), (first.CurrentPlanId!.Value, first.SubscriptionValidUntil));

        // A repeat changes nothing, even after the period has ended.
        (await db.TenantSubscriptions.SingleAsync()).EndDate = DateTime.UtcNow.AddDays(-1);
        await db.SaveChangesAsync();
        Assert.Equal(200, StatusOf(await console.MarkInvoicePaid(row.Id, default)));
        Assert.Equal(first.SubscriptionValidUntil, (await db.Tenants.AsNoTracking().SingleAsync()).SubscriptionValidUntil);
        Assert.Equal(1, await db.AuditLogs.CountAsync(a => a.Action == "MarkSaaSInvoicePaid"));

        var cancelled = await AddPendingAsync(db, shop, "BANK-5678", status: "Canceled");
        Assert.Equal(409, StatusOf(await console.MarkInvoicePaid(cancelled.Id, default)));
    }

    [Theory]
    [InlineData("Suspended", true)]
    [InlineData("Active", false)]
    public async Task MarkPaid_NeverLiftsABlock_AndUsesTheReviewedPaymentAfterTheOperatorDoes(string status, bool isActive)
    {
        await using var db = InMemory();
        var shop = await SeedShopAsync(db, status, isActive);
        var row = await AddPendingAsync(db, shop);
        var gateway = new FakePaymentGateway().Paid(Charge, ProSatang);
        await Subscriptions(db, gateway, shop.TenantId).OmiseWebhook(ChargeComplete(Charge));

        var console = new SaBillingController(db).As(PlatformTenant.OwnerTenantId, "SuperAdmin");
        var toReview = Assert.Single(Body(await console.GetPaymentsToReview(default)).GetProperty("data").EnumerateArray());
        Assert.Equal((Charge, "tenant_blocked", 990m, "Shop"),
            (toReview.GetProperty("ChargeId").GetString(), toReview.GetProperty("Reason").GetString(),
                toReview.GetProperty("Amount").GetDecimal(), toReview.GetProperty("TenantName").GetString()));

        foreach (var request in new[] { null, new MarkPaidRequest(Charge) })
        {
            var refused = await console.MarkInvoicePaid(row.Id, default, request);
            Assert.Equal(409, StatusOf(refused));
            Assert.Equal("tenant_blocked", Body(refused).GetProperty("code").GetString());
            await AssertNothingChangedAsync(db, shop);
        }

        // The operator lifts the block. The kept payment still does not apply itself.
        db.ChangeTracker.Clear();
        var tenant = await db.Tenants.SingleAsync();
        (tenant.SubscriptionStatus, tenant.IsActive) = ("Active", true);
        await db.SaveChangesAsync();
        await Subscriptions(db, gateway, shop.TenantId).OmiseWebhook(ChargeComplete(Charge));
        await AssertNothingChangedAsync(db, shop);

        Assert.Equal(200, StatusOf(await console.MarkInvoicePaid(row.Id, default, new MarkPaidRequest(Charge))));
        var record = await db.GatewayChargeRecords.AsNoTracking().SingleAsync();
        Assert.Equal(("Resolved", "tester"), (record.Outcome, record.ResolvedBy));
        Assert.NotNull(record.ResolvedAt);
        Assert.Equal((shop.ProPlan, (DateTime?)shop.ValidUntil.AddMonths(1)),
            await db.Tenants.Select(t => ValueTuple.Create(t.CurrentPlanId!.Value, t.SubscriptionValidUntil)).SingleAsync());
        Assert.Empty(Body(await console.GetPaymentsToReview(default)).GetProperty("data").EnumerateArray());

        await Subscriptions(db, gateway, shop.TenantId).OmiseWebhook(ChargeComplete(Charge));
        Assert.Equal("Resolved", (await db.GatewayChargeRecords.AsNoTracking().SingleAsync()).Outcome);
    }

    // ── documents ───────────────────────────────────────────────────────────

    private static async Task<Guid> AddDocumentAsync(
        SenicBillingDbContext db, Shop shop, string chargeId, decimal total = 990m,
        DocumentStatus status = DocumentStatus.Issued, string method = "promptpay", string paymentStatus = "pending")
    {
        var document = new DocumentHeader
        {
            Id = Guid.NewGuid(), TenantId = shop.TenantId, DocumentType = DocumentType.TaxInvoice,
            DocumentNumber = "INV-" + Guid.NewGuid().ToString("N")[..6], Status = status, GrandTotal = total
        };
        db.DocumentHeaders.Add(document);
        db.PaymentTransactions.Add(new PaymentTransaction
        {
            TenantId = shop.TenantId, DocumentId = document.Id, Amount = total, PaymentMethod = method,
            GatewayReference = chargeId, Status = paymentStatus
        });
        await db.SaveChangesAsync();
        return document.Id;
    }

    [Theory]
    [InlineData("990", 99_000)]
    [InlineData("100.0075", 10_000)] // four decimals: the fraction of a satang was never charged
    [InlineData("1070.4567", 107_045)]
    public async Task ADocument_IsPaidByItsOwnCharge_ForTheExactAmountThatWasCharged(string total, long satang)
    {
        await using var db = InMemory();
        var shop = await SeedShopAsync(db, "Suspended", false); // a customer's payment does not depend on the shop's plan
        var id = await AddDocumentAsync(db, shop, Charge, decimal.Parse(total, System.Globalization.CultureInfo.InvariantCulture));
        var controller = Payments(db, new FakePaymentGateway().Paid(Charge, satang));

        Assert.Equal(200, StatusOf(await controller.OmiseWebhook(ChargeComplete(Charge))));
        Assert.Equal(200, StatusOf(await controller.OmiseWebhook(ChargeComplete(Charge))));

        Assert.Equal(DocumentStatus.Paid, (await db.DocumentHeaders.AsNoTracking().SingleAsync(d => d.Id == id)).Status);
        Assert.Equal("successful", (await db.PaymentTransactions.AsNoTracking().SingleAsync()).Status);
        var record = await db.GatewayChargeRecords.SingleAsync();
        Assert.Equal(("Applied", "Document", (Guid?)id), (record.Outcome, record.Purpose, record.DocumentId));
        var tenant = await db.Tenants.AsNoTracking().SingleAsync();
        Assert.Equal(("Suspended", false), (tenant.SubscriptionStatus, tenant.IsActive));
    }

    [Theory]
    [InlineData(DocumentStatus.Cancelled, 990, "document_cancelled")]
    [InlineData(DocumentStatus.Draft, 990, "document_cancelled")]
    [InlineData(DocumentStatus.Paid, 990, "document_already_paid")]
    [InlineData(DocumentStatus.Issued, 1990, "document_changed")]
    public async Task ADocumentThatCannotBePaidAnyMore_DoesNotChange_AndThePaymentIsKept(
        DocumentStatus status, int totalNow, string reason)
    {
        await using var db = InMemory();
        var shop = await SeedShopAsync(db);
        var id = await AddDocumentAsync(db, shop, Charge);
        var document = await db.DocumentHeaders.SingleAsync();
        (document.Status, document.GrandTotal) = (status, totalNow);
        await db.SaveChangesAsync();
        var controller = Payments(db, new FakePaymentGateway().Paid(Charge, ProSatang));

        Assert.Equal(200, StatusOf(await controller.OmiseWebhook(ChargeComplete(Charge))));

        Assert.Equal(status, (await db.DocumentHeaders.AsNoTracking().SingleAsync()).Status);
        var record = await db.GatewayChargeRecords.SingleAsync();
        Assert.Equal(("NeedsReview", reason, (Guid?)id), (record.Outcome, record.ReviewReason, record.DocumentId));
        Assert.Equal("review", (await db.PaymentTransactions.AsNoTracking().SingleAsync()).Status);

        var shown = Body(await controller.As(shop.TenantId).GetCallbackStatus(documentId: id));
        var isPaid = status == DocumentStatus.Paid;
        Assert.Equal((isPaid, !isPaid), (shown.GetProperty("isPaid").GetBoolean(), shown.GetProperty("underReview").GetBoolean()));
        Assert.Equal(isPaid ? "successful" : "review", shown.GetProperty("paymentStatus").GetString());
    }

    [Fact]
    public async Task ABankReferenceThatLooksLikeACharge_OrAnOldPaidRow_IsNotMatched()
    {
        // Bank references are typed or imported by a tenant, so they never count as a charge id.
        await using var db = InMemory();
        var shop = await SeedShopAsync(db);
        await AddDocumentAsync(db, shop, Charge, method: "bank_transfer");
        await AddDocumentAsync(db, shop, "chrg_test_old", paymentStatus: "successful");
        var gateway = new FakePaymentGateway().Paid(Charge, ProSatang).Paid("chrg_test_old", ProSatang);

        Assert.Equal(200, StatusOf(await Payments(db, gateway).OmiseWebhook(ChargeComplete(Charge))));
        Assert.Equal(200, StatusOf(await Payments(db, gateway).OmiseWebhook(ChargeComplete("chrg_test_old"))));

        Assert.All(await db.DocumentHeaders.AsNoTracking().ToListAsync(), d => Assert.Equal(DocumentStatus.Issued, d.Status));
        Assert.Empty(db.GatewayChargeRecords);
    }

    [Fact]
    public async Task AChargeIdOnTwoPayments_IsLeftForReview_AndACompletedOneStaysCompleted()
    {
        await using var db = InMemory();
        var shop = await SeedShopAsync(db);
        await AddDocumentAsync(db, shop, Charge, status: DocumentStatus.Paid, paymentStatus: "successful");
        await Task.Delay(20); // the completed payment is the older one
        await AddDocumentAsync(db, shop, Charge);

        Assert.Equal(200, StatusOf(await Payments(db, new FakePaymentGateway().Paid(Charge, ProSatang)).OmiseWebhook(ChargeComplete(Charge))));

        Assert.Equal("charge_id_not_unique", (await db.GatewayChargeRecords.SingleAsync()).ReviewReason);
        Assert.Equal(["pending", "successful"], await db.PaymentTransactions.Select(t => t.Status).OrderBy(s => s).ToListAsync());
        Assert.Equal(1, await db.DocumentHeaders.CountAsync(d => d.Status == DocumentStatus.Issued));
    }

    [Fact]
    public async Task PaymentLinks_AreOff()
    {
        await using var db = InMemory();
        var shop = await SeedShopAsync(db);
        var id = await AddDocumentAsync(db, shop, Charge);

        var result = Payments(db, new FakePaymentGateway()).CreatePaymentLink(id);
        Assert.Equal(410, StatusOf(result));
        Assert.Equal("payment_link_unavailable", Body(result).GetProperty("code").GetString());
        Assert.Equal(1, await db.PaymentTransactions.CountAsync());
        Assert.DoesNotContain(typeof(IPaymentService).GetMethods(), m => m.Name.Contains("Link")); // nothing can create one
    }

    [Fact]
    public async Task ALockedAccountingPeriod_KeepsThePaymentForReview()
    {
        await using var db = InMemory();
        var shop = await SeedShopAsync(db);
        await AddDocumentAsync(db, shop, Charge);
        var now = DateTime.UtcNow;
        db.AccountingPeriodLocks.Add(new AccountingPeriodLock { Id = Guid.NewGuid(), TenantId = shop.TenantId, Year = now.Year, Month = now.Month, IsLocked = true });
        await db.SaveChangesAsync();
        var services = new ServiceCollection()
            .AddSingleton<IAccountingService>(new AccountingService(db, new DocumentNumberGeneratorService(db)))
            .BuildServiceProvider();

        Assert.Equal(200, StatusOf(await Payments(db, new FakePaymentGateway().Paid(Charge, ProSatang), services)
            .OmiseWebhook(ChargeComplete(Charge))));

        Assert.Equal(DocumentStatus.Issued, (await db.DocumentHeaders.AsNoTracking().SingleAsync()).Status);
        Assert.Equal("accounting_period_locked", (await db.GatewayChargeRecords.SingleAsync()).ReviewReason);
        Assert.Empty(db.JournalEntries);
    }
}
