using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using SenicBilling.API.Controllers;
using SenicBilling.API.Controllers.SuperAdmin;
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
/// Races, locks, constraints and the migration, on real PostgreSQL: the in-memory provider has
/// none of them. Needs Docker (the CI runner has it).
/// </summary>
[Collection(PostgresCollection.Name)]
public partial class SecurityReleasePostgresTests(PostgresServer server)
{
    private const long ProSatang = 99_000;

    /// <summary>The migration before this release.</summary>
    private const string PreviousMigration = "20261129120511_AddPlatformAnnouncementSourceAndAudience";

    private sealed record Shop(Guid TenantId, Guid PlanId, DateTime ValidUntil);

    private static async Task<Shop> SeedShopAsync(string database)
    {
        // Whole seconds: PostgreSQL keeps fewer digits than .NET.
        var until = new DateTime(DateTime.UtcNow.AddDays(10).Ticks / TimeSpan.TicksPerSecond * TimeSpan.TicksPerSecond, DateTimeKind.Utc);
        var shop = new Shop(Guid.NewGuid(), Guid.NewGuid(), until);
        await using var db = PostgresServer.Context(database);
        db.SubscriptionPlans.Add(new SubscriptionPlan { Id = shop.PlanId, Name = "Pro", MonthlyPrice = 990m, IsActive = true });
        db.Tenants.Add(new Tenant
        {
            Id = shop.TenantId, CompanyName = "Shop", IsActive = true, SubscriptionStatus = "Trial", SubscriptionValidUntil = until
        });
        await db.SaveChangesAsync();
        return shop;
    }

    private static async Task<Guid> AddPendingAsync(string database, Shop shop, string chargeId)
    {
        await using var db = PostgresServer.Context(database);
        var row = new TenantSubscription
        {
            TenantId = shop.TenantId, PlanId = shop.PlanId, Status = "Pending", PaymentMethod = "promptpay",
            OmiseChargeId = chargeId, ChargedAmountSatang = ProSatang,
            StartDate = DateTime.UtcNow, EndDate = DateTime.UtcNow.AddMonths(1)
        };
        db.TenantSubscriptions.Add(row);
        await db.SaveChangesAsync();
        return row.Id;
    }

    private static async Task<Guid> AddDocumentAsync(string database, Shop shop, params string[] chargeIds)
    {
        await using var db = PostgresServer.Context(database);
        var document = new DocumentHeader
        {
            Id = Guid.NewGuid(), TenantId = shop.TenantId, DocumentType = DocumentType.TaxInvoice, DocumentNumber = "INV-1",
            DocumentDate = DateTime.UtcNow, Status = DocumentStatus.Issued, GrandTotal = 990.0049m
        };
        db.DocumentHeaders.Add(document);
        db.PaymentTransactions.AddRange(chargeIds.Select(id => new PaymentTransaction
        {
            TenantId = shop.TenantId, DocumentId = document.Id, Amount = document.GrandTotal, PaymentMethod = "promptpay", GatewayReference = id
        }));
        await db.SaveChangesAsync();
        return document.Id;
    }

    /// <summary>Runs every action at once, each with its own connection and context, as requests are.</summary>
    private static async Task<int[]> RaceAsync(string database, params Func<SenicBillingDbContext, Task<IActionResult>>[] actions)
    {
        using var start = new Barrier(actions.Length);
        return await Task.WhenAll(actions.Select(action => Task.Factory.StartNew(async () =>
        {
            await using var db = PostgresServer.Context(database);
            await db.Database.OpenConnectionAsync();
            start.SignalAndWait(TimeSpan.FromSeconds(30));
            return StatusOf(await action(db));
        }, TaskCreationOptions.LongRunning).Unwrap()));
    }

    private static Func<SenicBillingDbContext, Task<IActionResult>> SubscriptionWebhook(IPaymentService gateway, string chargeId) =>
        db => new TenantSubscriptionController(db, gateway, NullLogger<TenantSubscriptionController>.Instance)
            .As(Guid.Empty).OmiseWebhook(ChargeComplete(chargeId));

    private static Func<SenicBillingDbContext, Task<IActionResult>> Poll(IPaymentService gateway, Shop shop, Guid id) =>
        db => new TenantSubscriptionController(db, gateway, NullLogger<TenantSubscriptionController>.Instance)
            .As(shop.TenantId).GetCheckoutStatus(id, default);

    private static Func<SenicBillingDbContext, Task<IActionResult>> MarkPaid(Guid id) =>
        db => new SaBillingController(db).As(PlatformTenant.OwnerTenantId, "SuperAdmin").MarkInvoicePaid(id, default);

    private static Func<SenicBillingDbContext, Task<IActionResult>> DocumentWebhook(
        IPaymentService gateway, string chargeId, Func<SenicBillingDbContext, IAccountingService>? accounting = null) =>
        db => new PaymentsController(db, gateway, new SilentHub(), new SilentLine(), NullLogger<PaymentsController>.Instance)
            .As(Guid.Empty, services: new ServiceCollection()
                .AddSingleton(accounting?.Invoke(db) ?? new AccountingService(db, new DocumentNumberGeneratorService(db)))
                .BuildServiceProvider())
            .OmiseWebhook(ChargeComplete(chargeId));

    private static Func<SenicBillingDbContext, Task<IActionResult>>[] Mix(
        int count, params Func<SenicBillingDbContext, Task<IActionResult>>[] actions) =>
        Enumerable.Range(0, count).Select(i => actions[i % actions.Length]).ToArray();

    // ── races ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task WebhookPollAndReplay_AtTheSameTime_AddOnePeriod()
    {
        for (var round = 0; round < 5; round++)
        {
            var database = await server.CreateDatabaseAsync();
            var shop = await SeedShopAsync(database);
            var id = await AddPendingAsync(database, shop, "chrg_race");
            var gateway = new FakePaymentGateway().Paid("chrg_race", ProSatang);

            var statuses = await RaceAsync(database,
                Mix(12, SubscriptionWebhook(gateway, "chrg_race"), Poll(gateway, shop, id)));
            Assert.All(statuses, s => Assert.Equal(200, s));
            Assert.Equal(new[] { 200 }, await RaceAsync(database, SubscriptionWebhook(gateway, "chrg_race")));

            await using var db = PostgresServer.Context(database);
            var tenant = await db.Tenants.SingleAsync(t => t.Id == shop.TenantId);
            Assert.Equal((shop.PlanId, shop.ValidUntil.AddMonths(1)), (tenant.CurrentPlanId!.Value, tenant.SubscriptionValidUntil!.Value));
            Assert.Equal("Applied", (await db.GatewayChargeRecords.SingleAsync()).Outcome);
            Assert.Equal(1, await db.AuditLogs.CountAsync(a => a.Action == "RenewSubscriptionWebhook"));
        }
    }

    [Fact]
    public async Task TwoPurchases_AtTheSameTime_AddTwoPeriods()
    {
        for (var round = 0; round < 5; round++)
        {
            var database = await server.CreateDatabaseAsync();
            var shop = await SeedShopAsync(database);
            await AddPendingAsync(database, shop, "chrg_one");
            await AddPendingAsync(database, shop, "chrg_two");
            var gateway = new FakePaymentGateway().Paid("chrg_one", ProSatang).Paid("chrg_two", ProSatang);

            var statuses = await RaceAsync(database,
                Mix(8, SubscriptionWebhook(gateway, "chrg_one"), SubscriptionWebhook(gateway, "chrg_two")));
            Assert.All(statuses, s => Assert.Equal(200, s));

            await using var db = PostgresServer.Context(database);
            Assert.Equal(shop.ValidUntil.AddMonths(1).AddMonths(1),
                (await db.Tenants.SingleAsync(t => t.Id == shop.TenantId)).SubscriptionValidUntil);
            Assert.Equal(2, await db.GatewayChargeRecords.CountAsync(r => r.Outcome == "Applied"));
        }
    }

    [Fact]
    public async Task MarkPaidAndAnOnlinePayment_AtTheSameTime_GiveThePlanOnce()
    {
        for (var round = 0; round < 8; round++)
        {
            var database = await server.CreateDatabaseAsync();
            var shop = await SeedShopAsync(database);
            var id = await AddPendingAsync(database, shop, "chrg_mark");
            var gateway = new FakePaymentGateway().Paid("chrg_mark", ProSatang);

            var statuses = await RaceAsync(database,
                Mix(9, SubscriptionWebhook(gateway, "chrg_mark"), MarkPaid(id), Poll(gateway, shop, id)));
            Assert.All(statuses, s => Assert.Equal(200, s));

            await using var db = PostgresServer.Context(database);
            Assert.Equal(1, await db.AuditLogs.CountAsync(a => a.Action == "RenewSubscriptionWebhook" || a.Action == "MarkSaaSInvoicePaid"));

            // If the operator was first, a later webhook keeps the online payment for Finance.
            await RaceAsync(database, SubscriptionWebhook(gateway, "chrg_mark"));
            var status = (await db.TenantSubscriptions.AsNoTracking().SingleAsync(s => s.Id == id)).Status;
            var record = await db.GatewayChargeRecords.AsNoTracking().SingleAsync();
            Assert.Equal(status == "Paid" ? ("NeedsReview", "not_pending") : ("Applied", (string?)null), (record.Outcome, record.ReviewReason));
        }
    }

    [Fact]
    public async Task OneDocument_ReportedManyTimes_OrPaidTwice_IsPaidOnce_WithOneJournalEntry()
    {
        for (var round = 0; round < 5; round++)
        {
            var database = await server.CreateDatabaseAsync();
            var shop = await SeedShopAsync(database);
            var documentId = await AddDocumentAsync(database, shop, "chrg_doc1", "chrg_doc2");
            var gateway = new FakePaymentGateway().Paid("chrg_doc1", ProSatang).Paid("chrg_doc2", ProSatang);

            var statuses = await RaceAsync(database,
                Mix(10, DocumentWebhook(gateway, "chrg_doc1"), DocumentWebhook(gateway, "chrg_doc2")));
            Assert.All(statuses, s => Assert.Equal(200, s));

            await using var db = PostgresServer.Context(database);
            Assert.Equal(DocumentStatus.Paid, (await db.DocumentHeaders.SingleAsync(d => d.Id == documentId)).Status);
            Assert.Equal(1, await db.JournalEntries.CountAsync(j => j.SourceId == documentId && j.SourceType == JournalSourceType.Payment));
            Assert.Equal(
                [("Applied", null), ("NeedsReview", "document_already_paid")],
                (await db.GatewayChargeRecords.OrderBy(r => r.Outcome).ToListAsync()).Select(r => (r.Outcome, r.ReviewReason)));
            Assert.Equal(["review", "successful"], await db.PaymentTransactions.Select(t => t.Status).OrderBy(s => s).ToListAsync());
        }
    }

    [Fact]
    public async Task ASuspensionThatIsBeingSaved_IsSeen_ByAPaymentAndByAFreeCheckout()
    {
        var database = await server.CreateDatabaseAsync();
        var shop = await SeedShopAsync(database);
        var freePlan = Guid.NewGuid();
        await AddPendingAsync(database, shop, "chrg_susp");
        await using (var seed = PostgresServer.Context(database))
        {
            seed.SubscriptionPlans.Add(new SubscriptionPlan { Id = freePlan, Name = "Free", IsActive = true });
            await seed.SaveChangesAsync();
        }
        var gateway = new FakePaymentGateway().Paid("chrg_susp", ProSatang);

        // The operator's change is written but not committed while the two requests start.
        await using var console = PostgresServer.Context(database);
        await using var suspending = await console.Database.BeginTransactionAsync();
        await console.Tenants.Where(t => t.Id == shop.TenantId).ExecuteUpdateAsync(s => s
            .SetProperty(t => t.SubscriptionStatus, "Suspended").SetProperty(t => t.IsActive, false));

        var requests = RaceAsync(database,
            SubscriptionWebhook(gateway, "chrg_susp"),
            db => new TenantSubscriptionController(db, gateway, NullLogger<TenantSubscriptionController>.Instance)
                .As(shop.TenantId).Checkout(new CheckoutRequest { PlanId = freePlan }, default));
        await WaitForBlockedSessionsAsync(database, 2);
        Assert.False(requests.IsCompleted); // both wait for the tenant row
        await suspending.CommitAsync();

        Assert.Equal(new[] { 200, 403 }, await requests);
        await using var db = PostgresServer.Context(database);
        var tenant = await db.Tenants.SingleAsync(t => t.Id == shop.TenantId);
        Assert.Equal(("Suspended", false, (Guid?)null, shop.ValidUntil),
            (tenant.SubscriptionStatus, tenant.IsActive, tenant.CurrentPlanId, tenant.SubscriptionValidUntil!.Value));
        Assert.Equal("tenant_blocked", (await db.GatewayChargeRecords.SingleAsync()).ReviewReason);
        Assert.Equal("Pending", (await db.TenantSubscriptions.SingleAsync()).Status);
    }

    private static async Task WaitForBlockedSessionsAsync(string database, int count)
    {
        await using var connection = new NpgsqlConnection(database);
        await connection.OpenAsync();
        for (var i = 0; i < 300; i++)
        {
            await using var command = new NpgsqlCommand(
                "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'", connection);
            if ((long)(await command.ExecuteScalarAsync())! >= count) return;
            await Task.Delay(50);
        }
        Assert.Fail("The requests did not wait for the tenant row.");
    }

    // ── atomicity and the constraint ────────────────────────────────────────

    private sealed class FailingAccounting(IAccountingService inner) : IAccountingService
    {
        public Task EnsureDefaultChartOfAccountsAsync(Guid tenantId, CancellationToken ct = default) => inner.EnsureDefaultChartOfAccountsAsync(tenantId, ct);
        public Task<JournalEntry?> PostSalesDocumentAsync(DocumentHeader document, string? createdBy = null, CancellationToken ct = default) => inner.PostSalesDocumentAsync(document, createdBy, ct);
        public Task<JournalEntry?> PostPaymentAsync(DocumentHeader document, decimal amountPaid, string? createdBy = null, CancellationToken ct = default) =>
            throw new InvalidOperationException("the journal could not be written");
        public Task<JournalEntry?> PostExpenseAsync(ExpenseRecord expense, string? createdBy = null, CancellationToken ct = default) => inner.PostExpenseAsync(expense, createdBy, ct);
        public Task<JournalEntry?> ReverseSourceEntriesAsync(Guid tenantId, JournalSourceType sourceType, Guid sourceId, string? reason = null, string? createdBy = null, CancellationToken ct = default) =>
            inner.ReverseSourceEntriesAsync(tenantId, sourceType, sourceId, reason, createdBy, ct);
        public Task<bool> IsPeriodLockedAsync(Guid tenantId, DateTime date, CancellationToken ct = default) => inner.IsPeriodLockedAsync(tenantId, date, ct);
        public Task EnsurePeriodUnlockedAsync(Guid tenantId, DateTime date, CancellationToken ct = default) => inner.EnsurePeriodUnlockedAsync(tenantId, date, ct);
    }

    [Fact]
    public async Task IfTheJournalFails_NothingIsSaved_AndTheRetryDoesEverything()
    {
        var database = await server.CreateDatabaseAsync();
        var shop = await SeedShopAsync(database);
        var documentId = await AddDocumentAsync(database, shop, "chrg_journal");
        var gateway = new FakePaymentGateway().Paid("chrg_journal", ProSatang);

        Assert.Equal(new[] { 503 }, await RaceAsync(database, DocumentWebhook(gateway, "chrg_journal",
            db => new FailingAccounting(new AccountingService(db, new DocumentNumberGeneratorService(db))))));
        await using (var db = PostgresServer.Context(database))
        {
            Assert.Equal(DocumentStatus.Issued, (await db.DocumentHeaders.SingleAsync(d => d.Id == documentId)).Status);
            Assert.Equal("pending", (await db.PaymentTransactions.SingleAsync()).Status);
            Assert.Empty(db.GatewayChargeRecords);
        }

        Assert.Equal(new[] { 200 }, await RaceAsync(database, DocumentWebhook(gateway, "chrg_journal")));
        await using (var db = PostgresServer.Context(database))
        {
            Assert.Equal(DocumentStatus.Paid, (await db.DocumentHeaders.SingleAsync(d => d.Id == documentId)).Status);
            Assert.Equal(1, await db.JournalEntries.CountAsync(j => j.SourceId == documentId));
            Assert.Equal("Applied", (await db.GatewayChargeRecords.SingleAsync()).Outcome);
        }
    }

    [Fact]
    public async Task TheDatabaseItself_AcceptsAChargeOnlyOnce()
    {
        var database = await server.CreateDatabaseAsync();
        GatewayChargeRecord Record(string purpose) => new()
        {
            ChargeId = "chrg_once", Purpose = purpose, TenantId = Guid.NewGuid(), AmountSatang = 1, Currency = "THB",
            Outcome = GatewayChargeRecord.OutcomeApplied, Source = "test"
        };

        await using var first = PostgresServer.Context(database);
        first.GatewayChargeRecords.Add(Record(GatewayChargeRecord.PurposeSubscription));
        await first.SaveChangesAsync();

        await using var second = PostgresServer.Context(database);
        second.GatewayChargeRecords.Add(Record(GatewayChargeRecord.PurposeDocument));
        var error = await Assert.ThrowsAsync<DbUpdateException>(() => second.SaveChangesAsync());
        Assert.Equal(PostgresErrorCodes.UniqueViolation, Assert.IsType<PostgresException>(error.InnerException).SqlState);
    }

    // ── the migration ───────────────────────────────────────────────────────

    [Fact]
    public async Task TheMigration_OnlyAdds_AndARowFromBeforeItCompletes()
    {
        var database = await server.CreateEmptyDatabaseAsync();
        await using var db = PostgresServer.Context(database);
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(PreviousMigration);

        Guid tenant = Guid.NewGuid(), plan = Guid.NewGuid(), known = Guid.NewGuid(), unknown = Guid.NewGuid();
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO "SubscriptionPlans" ("Id","Name","MonthlyPrice","YearlyPrice","MaxUsers","MaxDocumentsPerMonth","IsActive","CreatedAt")
            VALUES ({plan},'Pro',1290,0,5,5,true,now());
            """);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO "Tenants" ("Id","CompanyName","CreatedAt","IsActive","SubscriptionStatus")
            VALUES ({tenant},'Old shop',now(),true,'Active');
            """);
        foreach (var (id, charge) in new[] { (known, "chrg_known"), (unknown, "chrg_unknown") })
        {
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO "TenantSubscriptions" ("Id","TenantId","PlanId","BillingCycle","StartDate","EndDate","Status","PaymentMethod","OmiseChargeId","CreatedAt")
                VALUES ({id},{tenant},{plan},'Monthly',now(),now(),'Pending','promptpay',{charge},now());
                """);
        }
        // Exactly what the previous release wrote when it created the charge.
        var details = JsonSerializer.Serialize(new { PlanId = plan, PlanName = "Pro", BillingCycle = "Monthly", Amount = 990.0000m, ChargeId = "chrg_known" });
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO "AuditLogs" ("Id","TenantId","Username","Action","EntityName","EntityId","NewValues","Timestamp")
            VALUES ({Guid.NewGuid()},{tenant},'admin','InitiateSubscriptionPromptPay','TenantSubscription',{known.ToString()},{details},now());
            """);

        await migrator.MigrateAsync();

        Assert.False(db.Database.HasPendingModelChanges());
        var added = db.GetService<IMigrationsAssembly>();
        var migration = added.CreateMigration(added.Migrations.Single(m => m.Key.EndsWith("_AddGatewayChargeRecords")).Value, db.Database.ProviderName!);
        Assert.Equal(
            ["AddColumnOperation", "CreateIndexOperation", "CreateIndexOperation", "CreateIndexOperation", "CreateTableOperation"],
            migration.UpOperations.Select(o => o.GetType().Name).Order());
        Assert.Equal(2, await db.TenantSubscriptions.CountAsync(s => s.Status == "Pending" && s.ChargedAmountSatang == null));

        var gateway = new FakePaymentGateway().Paid("chrg_known", ProSatang).Paid("chrg_unknown", ProSatang);
        Assert.Equal(new[] { 200, 200 }, await RaceAsync(database,
            SubscriptionWebhook(gateway, "chrg_known"), SubscriptionWebhook(gateway, "chrg_unknown")));

        await using var after = PostgresServer.Context(database);
        Assert.Equal("Active", (await after.TenantSubscriptions.SingleAsync(s => s.Id == known)).Status);
        Assert.Equal("Pending", (await after.TenantSubscriptions.SingleAsync(s => s.Id == unknown)).Status);
        Assert.Equal("amount_unknown", (await after.GatewayChargeRecords.SingleAsync(r => r.ChargeId == "chrg_unknown")).ReviewReason);
    }

    // ── the seeded administrator ────────────────────────────────────────────

    [Fact]
    public async Task Bootstrap_ReplacesTheRealSeededHash_Once_EvenWhenTwoInstancesStart()
    {
        var database = await server.CreateDatabaseAsync();
        var passwords = Enumerable.Range(0, 6).Select(i => $"bootstrap-password-{i}").ToArray();
        using var start = new Barrier(passwords.Length);
        var logs = passwords.Select(_ => new LogRecorder()).ToArray();

        var replaced = await Task.WhenAll(passwords.Select((password, i) => Task.Factory.StartNew(async () =>
        {
            await using var db = PostgresServer.Context(database);
            await db.Database.OpenConnectionAsync();
            start.SignalAndWait(TimeSpan.FromSeconds(30));
            return await SeededOwnerAdmin.Default.ApplyBootstrapAsync(db, password, isDevelopment: false, logs[i]);
        }, TaskCreationOptions.LongRunning).Unwrap()));

        var winner = Assert.Single(passwords.Where((_, i) => replaced[i]));
        await using var check = PostgresServer.Context(database);
        var stored = (await check.AppUsers.AsNoTracking().SingleAsync(u => u.Id == SeededOwnerAdmin.UserId)).PasswordHash;
        Assert.True(PasswordHasher.VerifyPassword(winner, stored, out _));
        Assert.Equal(1, await check.AuditLogs.CountAsync(a => a.Action == "BootstrapAdminPassword"));
        Assert.False(await check.AuditLogs.AnyAsync(a => a.NewValues != null && a.NewValues.Contains("PBKDF2")));
        Assert.DoesNotContain(logs.SelectMany(l => l.Entries), e => e.Text.Contains("bootstrap-password"));

        // Left in place by mistake, the setting does nothing more, and says so.
        var later = new LogRecorder();
        Assert.False(await SeededOwnerAdmin.Default.ApplyBootstrapAsync(check, "another-password-9", false, later));
        Assert.Equal(stored, (await check.AppUsers.AsNoTracking().SingleAsync(u => u.Id == SeededOwnerAdmin.UserId)).PasswordHash);
        Assert.Equal([LogLevel.Warning], later.Entries.Select(e => e.Level));
    }
}
