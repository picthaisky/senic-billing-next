using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using SenicBilling.API.Controllers;
using SenicBilling.API.Controllers.SuperAdmin;
using SenicBilling.Application.DTOs;
using SenicBilling.Application.Interfaces;
using SenicBilling.Domain.Entities;
using SenicBilling.Domain.Enums;
using SenicBilling.Infrastructure.BackgroundJobs;
using SenicBilling.Infrastructure.Data;
using SenicBilling.Infrastructure.Data.Interceptors;
using SenicBilling.Infrastructure.Entitlements;
using SenicBilling.Infrastructure.Payments;
using SenicBilling.Infrastructure.Services;
using SenicBilling.Tests.TestSupport;
using static SenicBilling.Tests.TestSupport.SecurityTestHelpers;

namespace SenicBilling.Tests;

/// <summary>Status changes, reviews and periods that happen at the same time as a payment.</summary>
public partial class SecurityReleasePostgresTests
{
    // ── a status that was read before the payment never replaces it ─────────

    private static async Task AssertPaidOnceAsync(string database, Guid documentId)
    {
        await using var db = PostgresServer.Context(database);
        Assert.Equal(DocumentStatus.Paid, (await db.DocumentHeaders.SingleAsync(d => d.Id == documentId)).Status);
        Assert.Equal(1, await db.JournalEntries.CountAsync(j => j.SourceId == documentId && j.SourceType == JournalSourceType.Payment));
        Assert.Equal(1, await db.GatewayChargeRecords.CountAsync(r => r.Outcome == "Applied"));
    }

    private static ServiceProvider ReminderServices(string database, FakeEmail email) =>
        new ServiceCollection()
            .AddScoped(_ => PostgresServer.Context(database))
            .AddSingleton<IEmailService>(email)
            .BuildServiceProvider();

    private static async Task MakeDueAsync(string database, Guid documentId, int days)
    {
        await using var db = PostgresServer.Context(database);
        var document = await db.DocumentHeaders.SingleAsync(d => d.Id == documentId);
        var customer = new Customer { Id = Guid.NewGuid(), TenantId = document.TenantId, Name = "Customer", Email = "customer@example.test" };
        db.Customers.Add(customer);
        (document.CustomerId, document.DueDate) = (customer.Id, DateTime.UtcNow.AddDays(days));
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task ADocumentPaidWhileItsReminderIsSent_StaysPaid_AndASecondPaymentIsKeptForReview()
    {
        foreach (var byHand in new[] { false, true })
        {
            var database = await server.CreateDatabaseAsync();
            var shop = await SeedShopAsync(database);
            var documentId = await AddDocumentAsync(database, shop, "chrg_first", "chrg_second");
            await MakeDueAsync(database, documentId, -5);
            var gateway = new FakePaymentGateway().Paid("chrg_first", ProSatang).Paid("chrg_second", ProSatang);
            var email = new FakeEmail
            {
                WhileSending = async () => Assert.Equal(new[] { 200 }, await RaceAsync(database, DocumentWebhook(gateway, "chrg_first")))
            };
            await using var services = ReminderServices(database, email);

            if (byHand)
            {
                await using var db = PostgresServer.Context(database);
                var result = await new SharedDocumentController(db, new DocumentNumberGeneratorService(db), new QuestPdfService())
                    .As(shop.TenantId, services: services).SendPaymentReminder(documentId, default);
                Assert.Equal(200, StatusOf(result.Result!));
            }
            else
            {
                Assert.Equal(1, await new OverdueMonitorWorker(services, NullLogger<OverdueMonitorWorker>.Instance).RunOverdueCheckAsync());
            }

            Assert.Single(email.Links);
            await AssertPaidOnceAsync(database, documentId);
            await using (var db = PostgresServer.Context(database))
                Assert.NotNull((await db.DocumentHeaders.SingleAsync(d => d.Id == documentId)).LastReminderSentAt);

            Assert.Equal(new[] { 200 }, await RaceAsync(database, DocumentWebhook(gateway, "chrg_second")));
            await AssertPaidOnceAsync(database, documentId);
            await using (var db = PostgresServer.Context(database))
                Assert.Equal("document_already_paid", (await db.GatewayChargeRecords.SingleAsync(r => r.ChargeId == "chrg_second")).ReviewReason);
        }
    }

    [Fact]
    public async Task TheWorker_ReadsEachDocumentAgain_BeforeItsReminder()
    {
        var database = await server.CreateDatabaseAsync();
        var shop = await SeedShopAsync(database);
        var ids = new List<Guid>();
        await using (var db = PostgresServer.Context(database))
        {
            var customer = new Customer { Id = Guid.NewGuid(), TenantId = shop.TenantId, Name = "Customer", Email = "customer@example.test" };
            db.Customers.Add(customer);
            for (var i = 0; i < 4; i++)
            {
                var document = new DocumentHeader
                {
                    Id = Guid.NewGuid(), TenantId = shop.TenantId, CustomerId = customer.Id, DocumentType = DocumentType.TaxInvoice,
                    DocumentNumber = $"INV-{i}", DocumentDate = DateTime.UtcNow, DueDate = DateTime.UtcNow.AddDays(-5),
                    Status = DocumentStatus.Issued, GrandTotal = 990m
                };
                db.DocumentHeaders.Add(document);
                ids.Add(document.Id);
            }
            await db.SaveChangesAsync();
        }

        // While the first reminder is sent, the other documents are paid, cancelled or go to review.
        var email = new FakeEmail();
        Guid? first = null;
        email.WhileSending = async () =>
        {
            if (first is not null) return;
            await using var db = PostgresServer.Context(database);
            first = (await db.DocumentHeaders.SingleAsync(d => d.Status == DocumentStatus.Overdue)).Id;
            var others = await db.DocumentHeaders.Where(d => d.Id != first).OrderBy(d => d.DocumentNumber).ToListAsync();
            others[0].Status = DocumentStatus.Paid;
            others[1].Status = DocumentStatus.Cancelled;
            db.GatewayChargeRecords.Add(new GatewayChargeRecord
            {
                ChargeId = "chrg_review", TenantId = shop.TenantId, DocumentId = others[2].Id, AmountSatang = 1, Currency = "THB",
                Purpose = "Document", Outcome = "NeedsReview", ReviewReason = "document_changed", Source = "test"
            });
            await db.SaveChangesAsync();
        };
        await using var services = ReminderServices(database, email);

        Assert.Equal(1, await new OverdueMonitorWorker(services, NullLogger<OverdueMonitorWorker>.Instance).RunOverdueCheckAsync());

        Assert.Single(email.Links);
        await using var check = PostgresServer.Context(database);
        Assert.Equal(
            [DocumentStatus.Cancelled, DocumentStatus.Overdue, DocumentStatus.Overdue, DocumentStatus.Paid],
            (await check.DocumentHeaders.ToListAsync()).Select(d => d.Status).OrderBy(s => s.ToString()));
        Assert.Equal(first, (await check.DocumentHeaders.SingleAsync(d => d.LastReminderSentAt != null)).Id);
    }

    [Theory]
    [InlineData("public page", DocumentStatus.Paid)]
    [InlineData("read receipt", DocumentStatus.Paid)]
    [InlineData("read receipt of one type", DocumentStatus.Paid)]
    [InlineData("approval", DocumentStatus.Paid)]
    [InlineData("approval", DocumentStatus.Cancelled)]
    public async Task AStatusThatIsBeingSaved_IsNotReplaced_WhenTheCustomerOpensOrApprovesTheDocument(string action, DocumentStatus newStatus)
    {
        var database = await server.CreateDatabaseAsync();
        var shop = await SeedShopAsync(database);
        var documentId = await AddDocumentAsync(database, shop);

        // The new status is written but not committed while the customer's request starts.
        await using var other = PostgresServer.Context(database);
        await using var saving = await other.Database.BeginTransactionAsync();
        await other.DocumentHeaders.Where(d => d.Id == documentId)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, newStatus));

        var request = RaceAsync(database, async db =>
        {
            var numbers = new DocumentNumberGeneratorService(db);
            var shared = new SharedDocumentController(db, numbers, new QuestPdfService()).As(Guid.Empty);
            return action switch
            {
                "public page" => (await shared.GetPublicById(documentId, default)).Result!,
                "read receipt" => (await shared.MarkAsViewed(documentId, default)).Result!,
                "approval" => (await shared.PublicApprove(documentId, new CustomerApproveDocumentRequest("Customer", null, null), default)).Result!,
                _ => (await new QuotationController(db, numbers).As(Guid.Empty).MarkAsViewed(documentId, default)).Result!
            };
        });
        await WaitForBlockedSessionsAsync(database, 1);
        await saving.CommitAsync();

        var cancelled = newStatus == DocumentStatus.Cancelled;
        Assert.Equal([cancelled ? 400 : 200], await request);
        await using var check = PostgresServer.Context(database);
        var document = await check.DocumentHeaders.SingleAsync(d => d.Id == documentId);
        Assert.Equal((newStatus, !cancelled), (document.Status, document.ViewedAt is not null));
        Assert.Equal(action == "approval" && !cancelled, document.CustomerApprovalStatus == CustomerApprovalStatus.Approved);
        Assert.Equal(action == "approval" && !cancelled ? 1 : 0, await check.AuditLogs.CountAsync(a => a.Action == "CustomerApprove"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)] // a payment from before the charge records existed
    public async Task AnAppliedPayment_KeepsTheNextOneForReview_WhateverTheStatusSays(bool withRecord)
    {
        var database = await server.CreateDatabaseAsync();
        var shop = await SeedShopAsync(database);
        var documentId = await AddDocumentAsync(database, shop, "chrg_first", "chrg_second", "chrg_third");
        var gateway = new FakePaymentGateway()
            .Paid("chrg_first", ProSatang).Paid("chrg_second", ProSatang).Paid("chrg_third", ProSatang);
        Assert.Equal(new[] { 200 }, await RaceAsync(database, DocumentWebhook(gateway, "chrg_first")));
        await using (var db = PostgresServer.Context(database))
        {
            await db.DocumentHeaders.ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, DocumentStatus.Overdue));
            if (withRecord) // only the record is left to show it
                await db.PaymentTransactions.Where(t => t.GatewayReference == "chrg_first")
                    .ExecuteUpdateAsync(s => s.SetProperty(t => t.Status, "pending"));
            else
                await db.GatewayChargeRecords.ExecuteDeleteAsync();
        }

        Assert.Equal(new[] { 200, 200 }, await RaceAsync(database, DocumentWebhook(gateway, "chrg_second"), DocumentWebhook(gateway, "chrg_third")));

        await using var check = PostgresServer.Context(database);
        Assert.Equal(DocumentStatus.Overdue, (await check.DocumentHeaders.SingleAsync()).Status); // nothing is changed by itself
        Assert.Equal(1, await check.JournalEntries.CountAsync(j => j.SourceType == JournalSourceType.Payment));
        Assert.Equal(2, await check.GatewayChargeRecords.CountAsync(r =>
            r.ChargeId != "chrg_first" && r.Outcome == "NeedsReview" && r.ReviewReason == "document_already_paid"));
    }

    // ── one rule for the period ─────────────────────────────────────────────

    private static async Task<DateTime> ValidUntilAsync(string database, Shop shop)
    {
        await using var db = PostgresServer.Context(database);
        return (await db.Tenants.SingleAsync(t => t.Id == shop.TenantId)).SubscriptionValidUntil!.Value;
    }

    [Fact]
    public async Task AnOperatorsConfirmation_GivesTheSamePeriodAsAnAutomaticPayment()
    {
        var database = await server.CreateDatabaseAsync();
        var now = DateTime.UtcNow;
        var number = 0;

        foreach (var cycle in new[] { "Monthly", "Yearly" })
        foreach (var remaining in new DateTime?[] { now.AddDays(20), now.AddMonths(11), now.AddDays(-40), null })
        foreach (var kind in new[] { "automatic", "bank transfer", "tenant_blocked", "amount_unknown" })
        {
            var shop = await SeedShopAsync(database);
            var chargeId = kind == "bank transfer" ? $"BANK-{++number}" : $"chrg_period_{++number}";
            var billId = await AddPendingAsync(database, shop, chargeId);
            await using (var db = PostgresServer.Context(database))
            {
                var tenant = await db.Tenants.SingleAsync(t => t.Id == shop.TenantId);
                tenant.SubscriptionValidUntil = remaining;
                if (kind == "tenant_blocked") tenant.SubscriptionStatus = "Suspended";
                var bill = await db.TenantSubscriptions.SingleAsync(s => s.Id == billId);
                bill.BillingCycle = cycle;
                bill.EndDate = number % 2 == 0 ? now.AddDays(-1) : now.AddMonths(1); // what checkout wrote is never used
                if (kind == "amount_unknown") bill.ChargedAmountSatang = null;
                await db.SaveChangesAsync();
            }

            if (kind != "bank transfer")
                Assert.Equal(new[] { 200 }, await RaceAsync(database,
                    SubscriptionWebhook(new FakePaymentGateway().Paid(chargeId, ProSatang), chargeId)));
            if (kind != "automatic")
            {
                await using var db = PostgresServer.Context(database);
                if (kind == "tenant_blocked")
                    await db.Tenants.Where(t => t.Id == shop.TenantId).ExecuteUpdateAsync(s => s.SetProperty(t => t.SubscriptionStatus, "Active"));
                var request = kind == "bank transfer" ? null : new MarkPaidRequest(chargeId, AmountConfirmed: true);
                for (var click = 0; click < 2; click++) // the second click adds nothing
                    Assert.Equal((kind, 200), (kind, StatusOf(await new SaBillingController(db)
                        .As(PlatformTenant.OwnerTenantId, "SuperAdmin").MarkInvoicePaid(billId, default, request))));
            }

            var expected = (remaining > now ? remaining.Value : now).AddMonths(cycle == "Yearly" ? 12 : 1);
            var actual = await ValidUntilAsync(database, shop);
            Assert.True((actual - expected).Duration() < TimeSpan.FromMinutes(5), $"{cycle} {remaining:s} {kind}: {actual:s}, not {expected:s}");
        }
    }

    [Fact]
    public async Task ConfirmingAnOlderBill_NeverShortensANewerPayment_InEitherOrder()
    {
        for (var round = 0; round < 6; round++)
        {
            var database = await server.CreateDatabaseAsync();
            var shop = await SeedShopAsync(database);
            var older = await AddPendingAsync(database, shop, "BANK-OLD");
            var newer = await AddPendingAsync(database, shop, "chrg_newer");
            await using (var db = PostgresServer.Context(database))
                await db.TenantSubscriptions.Where(s => s.Id == newer).ExecuteUpdateAsync(s => s.SetProperty(x => x.BillingCycle, "Yearly"));
            var gateway = new FakePaymentGateway().Paid("chrg_newer", ProSatang);

            if (round == 0) // one after the other: the yearly payment first
                Assert.Equal(new[] { 200 }, await RaceAsync(database, SubscriptionWebhook(gateway, "chrg_newer")));
            var statuses = await RaceAsync(database, Mix(6, MarkPaid(older), SubscriptionWebhook(gateway, "chrg_newer")));
            Assert.All(statuses, s => Assert.Equal(200, s));

            Assert.Equal(shop.ValidUntil.AddMonths(13), await ValidUntilAsync(database, shop));
            await using var check = PostgresServer.Context(database);
            Assert.Equal(2, await check.AuditLogs.CountAsync(a => a.Action == "RenewSubscriptionWebhook" || a.Action == "MarkSaaSInvoicePaid"));
            Assert.Contains("SubscriptionValidUntil", (await check.AuditLogs.SingleAsync(a => a.Action == "RenewSubscriptionWebhook")).OldValues);
        }
    }

    [Fact]
    public async Task ManyOperatorsAtOnce_DecideAboutAPaymentOnce()
    {
        var database = await server.CreateDatabaseAsync();
        var shop = await SeedShopAsync(database);
        var billId = await AddPendingAsync(database, shop, "chrg_decide");
        await using (var db = PostgresServer.Context(database))
        {
            db.GatewayChargeRecords.Add(new GatewayChargeRecord
            {
                ChargeId = "chrg_decide", TenantId = shop.TenantId, TenantSubscriptionId = billId, AmountSatang = ProSatang, Currency = "THB",
                Purpose = "Subscription", Outcome = "NeedsReview", ReviewReason = "tenant_blocked", Source = "test"
            });
            await db.SaveChangesAsync();
        }
        Func<SenicBillingDbContext, Task<IActionResult>> resolve = db => new SaBillingController(db)
            .As(PlatformTenant.OwnerTenantId, "SuperAdmin")
            .ResolvePayment("chrg_decide", new ResolveReviewRequest("refunded", "RF-1"), default);
        Func<SenicBillingDbContext, Task<IActionResult>> confirm = db => new SaBillingController(db)
            .As(PlatformTenant.OwnerTenantId, "SuperAdmin")
            .MarkInvoicePaid(billId, default, new MarkPaidRequest("chrg_decide"));

        var statuses = await RaceAsync(database, Mix(12, resolve, confirm));

        // Either it was refunded or it paid the bill, never both.
        await using var check = PostgresServer.Context(database);
        var decisions = await check.AuditLogs
            .Where(a => a.Action == "ResolveOnlinePaymentReview" || a.Action == "MarkSaaSInvoicePaid").Select(a => a.Action).ToListAsync();
        var paid = Assert.Single(decisions) == "MarkSaaSInvoicePaid";
        Assert.Equal(paid ? 0 : 6, statuses.Count(s => s == 409));
        Assert.Equal(paid ? "Paid" : "Pending", (await check.TenantSubscriptions.SingleAsync()).Status);
        Assert.Equal(paid ? shop.ValidUntil.AddMonths(1) : shop.ValidUntil, await ValidUntilAsync(database, shop));
        Assert.Equal("Resolved", (await check.GatewayChargeRecords.SingleAsync()).Outcome);
    }

    // ── the operator guide ──────────────────────────────────────────────────

    private static string ReadGuide()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder is not null && !File.Exists(Path.Combine(folder.FullName, "docs", "security-release-notes.md")))
            folder = folder.Parent;
        Assert.NotNull(folder);
        return File.ReadAllText(Path.Combine(folder.FullName, "docs", "security-release-notes.md")).Replace("\r\n", "\n");
    }

    private static async Task<(List<string> Columns, List<object?[]> Rows)> QueryAsync(string database, string sql)
    {
        await using var connection = new NpgsqlConnection(database);
        await connection.OpenAsync();
        await using (var readOnly = new NpgsqlCommand("SET default_transaction_read_only = on", connection))
            await readOnly.ExecuteNonQueryAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<object?[]>();
        var columns = Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToList();
        while (await reader.ReadAsync())
            rows.Add([.. Enumerable.Range(0, reader.FieldCount).Select(i => reader.IsDBNull(i) ? null : reader.GetValue(i))]);
        return (columns, rows);
    }

    [Fact]
    public async Task EveryQueryInTheOperatorGuide_Runs_AndFindsWhatTheGuideSays()
    {
        var database = await server.CreateDatabaseAsync();
        var shop = await SeedShopAsync(database);
        var queries = Regex.Matches(ReadGuide(), "^ *```sql\n(.*?)^ *```", RegexOptions.Singleline | RegexOptions.Multiline)
            .Select(m => m.Groups[1].Value)
            .Select(sql => Regex.Replace(sql, "<UTC start[^>]*>", DateTime.UtcNow.AddHours(-1).ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture) + "Z"))
            .Select(sql => Regex.Replace(sql, "^ *--.*\n", "", RegexOptions.Multiline))
            .SelectMany(block => block.Split(";\n", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .ToList();
        Assert.True(queries.Count >= 6, $"{queries.Count} queries");

        // The real audit rows, written by the code that writes them in production.
        var userId = Guid.NewGuid();
        await using (var db = new SenicBillingDbContext(new DbContextOptionsBuilder<SenicBillingDbContext>()
                         .UseNpgsql(database).AddInterceptors(new AuditInterceptor(new HttpContextAccessor())).Options))
        {
            db.AppUsers.Add(new AppUser
            {
                Id = userId, TenantId = PlatformTenant.OwnerTenantId, Username = "operator1", DisplayName = "Operator",
                Role = "Admin", IsActive = true, Email = "old@example.test", PasswordHash = "x"
            });
            await db.SaveChangesAsync();
            await db.AuditLogs.ExecuteDeleteAsync();

            var user = await db.AppUsers.SingleAsync(u => u.Id == userId);
            user.Email = "new@example.test";
            await db.SaveChangesAsync();
            user.PasswordHash = "y";
            await db.SaveChangesAsync();
            (await db.Tenants.SingleAsync(t => t.Id == shop.TenantId)).Email = "shop@example.test";
            await db.SaveChangesAsync();
        }

        // Two documents that an earlier version may have left: paid online, but not shown as paid.
        var unpaid = await AddDocumentAsync(database, shop, "chrg_left");
        await using (var db = PostgresServer.Context(database))
            await db.PaymentTransactions.ExecuteUpdateAsync(s => s.SetProperty(t => t.Status, "successful"));

        var results = new List<(List<string> Columns, List<object?[]> Rows)>();
        foreach (var query in queries)
            results.Add(await QueryAsync(database, query));

        var (columns, rows) = results.First(r => r.Columns.Contains("TenantEmail"));
        var row = Assert.Single(rows, r => userId.Equals(r[columns.IndexOf("Id")]));
        Assert.Equal("new@example.test", row[columns.IndexOf("Email")]);

        (columns, rows) = results.Single(r => r.Columns.Contains("email_changed"));
        Assert.DoesNotContain("OldValues", columns);
        Assert.DoesNotContain("NewValues", columns);
        Assert.Equal(
            [("AppUser", true, false), ("AppUser", false, true), ("Tenant", true, false)],
            rows.Select(r => ((string)r[columns.IndexOf("EntityName")]!, (bool)r[columns.IndexOf("email_changed")]!,
                (bool)r[columns.IndexOf("password_changed")]!)));

        Assert.Single(results.Single(r => r.Columns.Contains("DocumentNumber")).Rows, r => r.Contains(unpaid));
        Assert.Contains(results.Single(r => r.Columns.Contains("MigrationId")).Rows,
            r => "20261130053617_AddGatewayChargeRecords".Equals(r[0]));

        // The one statement that changes data changes only the listed accounts, and is not committed by itself.
        var write = Assert.Single(Regex.Matches(ReadGuide(), "^ *```postgresql\n(.*?)^ *```", RegexOptions.Singleline | RegexOptions.Multiline))
            .Groups[1].Value;
        Assert.DoesNotContain("COMMIT", write);
        await using var connection = new NpgsqlConnection(database);
        await connection.OpenAsync();
        await using var update = new NpgsqlCommand(write.Replace("<user id>", userId.ToString()), connection);
        Assert.Equal(1, await update.ExecuteNonQueryAsync());
    }
}
