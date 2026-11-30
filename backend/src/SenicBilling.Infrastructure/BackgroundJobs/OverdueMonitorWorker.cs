using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SenicBilling.Application.Interfaces;
using SenicBilling.Domain.Enums;
using SenicBilling.Infrastructure.Data;
using SenicBilling.Infrastructure.Entitlements;
using SenicBilling.Infrastructure.Payments;
using SenicBilling.Infrastructure.Services;

namespace SenicBilling.Infrastructure.BackgroundJobs;

public class OverdueMonitorWorker : BackgroundService
{
    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<OverdueMonitorWorker> _logger;

    public OverdueMonitorWorker(IServiceProvider serviceProvider, ILogger<OverdueMonitorWorker> logger)
    {
        _serviceProvider = serviceProvider;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("OverdueMonitorWorker started.");

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunOverdueCheckAsync(stoppingToken);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error checking overdue documents");
            }

            // Run once every 12 hours
            await Task.Delay(TimeSpan.FromHours(12), stoppingToken);
        }
    }

    public async Task<int> RunOverdueCheckAsync(CancellationToken stoppingToken = default)
    {
        using var scope = _serviceProvider.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<SenicBillingDbContext>();
        var emailService = scope.ServiceProvider.GetRequiredService<IEmailService>();
        var lineNotify = scope.ServiceProvider.GetService<ILineNotifyService>();
        var reminderLink = new PaymentReminderLink(scope.ServiceProvider);
        if (!reminderLink.IsUsable)
            PaymentReminderLink.LogUnusable(_logger);

        var now = DateTime.UtcNow;
        var today = now.Date;
        var upcomingWindow = today.AddDays(3);
        var cooldownCutoff = now.AddHours(-24);

        var tenantLookup = await dbContext.Tenants
            .AsNoTracking()
            .ToDictionaryAsync(t => t.Id, stoppingToken);

        var tenantAccess = await EntitlementService.Resolve(scope.ServiceProvider, dbContext)
            .GetAccessForAllTenantsAsync(stoppingToken);

        // Every document is read again when its turn comes: sending takes time, and a document may
        // be paid, cancelled or changed while the ones before it are sent.
        var due = dbContext.DocumentHeaders
            .AsNoTracking()
            .Where(d =>
                (d.Status == DocumentStatus.Issued || d.Status == DocumentStatus.Sent || d.Status == DocumentStatus.Viewed || d.Status == DocumentStatus.Overdue) &&
                d.DueDate.HasValue &&
                d.DueDate.Value.Date <= upcomingWindow &&
                d.DocumentType != DocumentType.Quotation &&
                d.DocumentType != DocumentType.DeliveryNote &&
                d.DocumentType != DocumentType.Receipt &&
                d.DocumentType != DocumentType.CreditNote);

        var candidates = await due
            .Select(d => new { d.Id, d.TenantId, d.Status, d.DueDate })
            .ToListAsync(stoppingToken);

        var processedCount = 0;
        foreach (var candidate in candidates)
        {
            if (tenantAccess.TryGetValue(candidate.TenantId, out var docAccess) && !docAccess.MayWork)
            {
                continue;
            }

            dbContext.ChangeTracker.Clear();
            if (MayBecomeOverdue(candidate.Status, candidate.DueDate, today))
            {
                var overdue = await DocumentPayments.ChangeAsync(
                    dbContext,
                    candidate.Id,
                    d =>
                    {
                        if (!MayBecomeOverdue(d.Status, d.DueDate, today)) return false;
                        d.Status = DocumentStatus.Overdue;
                        d.UpdatedAt = now;
                        return true;
                    },
                    stoppingToken);
                if (overdue is not null)
                {
                    _logger.LogInformation("Document {DocNumber} marked as Overdue.", overdue.DocumentNumber);
                }
            }

            var doc = await due
                .Include(d => d.Customer)
                .FirstOrDefaultAsync(d => d.Id == candidate.Id, stoppingToken);
            if (doc is null ||
                (doc.LastReminderSentAt.HasValue && doc.LastReminderSentAt.Value > cooldownCutoff))
            {
                continue;
            }

            // The customer has paid: do not ask again. The reminder date stays as it is, so
            // reminders continue if the payment turns out not to count.
            if (await DocumentPayments.IsUnderReviewAsync(dbContext, doc, stoppingToken))
            {
                continue;
            }

            var isPastDue = doc.DueDate!.Value.Date < today;

            var customerEmail = doc.Customer?.Email;
            if (!string.IsNullOrEmpty(customerEmail))
            {
                await emailService.SendPaymentReminderAsync(
                    customerEmail,
                    doc.CustomerName ?? "Customer",
                    doc.DocumentNumber,
                    doc.GrandTotal,
                    doc.DueDate!.Value,
                    reminderLink.For(doc.Id),
                    stoppingToken);
            }

            if (lineNotify is not null &&
                tenantLookup.TryGetValue(doc.TenantId, out var tenant) &&
                tenant.HasAnyLineChannel())
            {
                var statusLabel = isPastDue ? "เกินกำหนดชำระแล้ว" : $"ครบกำหนดวันที่ {doc.DueDate:dd/MM/yyyy}";
                await lineNotify.NotifyTenantAsync(
                    tenant,
                    $"\nแจ้งเตือนวางบิล/ตามหนี้ ({statusLabel})\nเลขที่เอกสาร: {doc.DocumentNumber}\nลูกค้า: {doc.CustomerName ?? "-"}\nยอดรวม: {doc.GrandTotal:N2} บาท",
                    stoppingToken);
            }

            // Saved for each document, and nothing else is saved with it.
            await DocumentPayments.ChangeAsync(
                dbContext,
                doc.Id,
                d =>
                {
                    d.LastReminderSentAt = now;
                    return true;
                },
                stoppingToken);
            processedCount++;
        }

        return processedCount;
    }

    private static bool MayBecomeOverdue(DocumentStatus status, DateTime? dueDate, DateTime today) =>
        status is DocumentStatus.Issued or DocumentStatus.Sent or DocumentStatus.Viewed && dueDate?.Date < today;
}
