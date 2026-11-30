using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SenicBilling.API.Extensions;
using SenicBilling.Application.Services;
using SenicBilling.Domain.Entities;
using SenicBilling.Infrastructure.Data;
using SenicBilling.Infrastructure.Entitlements;
using SenicBilling.Infrastructure.Payments;
using System.Text.Json;

namespace SenicBilling.API.Controllers.SuperAdmin;

/// <param name="ReviewedChargeId">
/// The payment under review that pays this bill. Leave it out for a bank transfer or another
/// payment made outside the gateway: the bill's payments under review then stay open.
/// </param>
/// <param name="AmountConfirmed">
/// Needed when Billing does not know the original amount: Finance has checked the amount and plan.
/// </param>
public sealed record MarkPaidRequest(string? ReviewedChargeId = null, bool AmountConfirmed = false);

/// <param name="Decision">One of <see cref="SaBillingController.ReviewDecisions"/>.</param>
/// <param name="Reference">A short reference or note. Never a secret or card data.</param>
public sealed record ResolveReviewRequest(string? Decision, string? Reference);

[ApiController]
[Route("api/superadmin/billing")]
[Authorize(Policy = "PlatformAdmin")]
public class SaBillingController(SenicBillingDbContext dbContext) : ControllerBase
{
    [HttpGet("stats")]
    public async Task<IActionResult> GetPlatformStats(CancellationToken ct)
    {
        var totalTenants = await dbContext.Tenants.CountAsync(ct);
        // While entitlements are enforced, only they say who may work. They hold no prices, so the
        // monthly income is known only on the platform.
        var managedByPlatform = Entitlements.SnapshotMode;
        var activeTenants = managedByPlatform
            ? (await Entitlements.GetAccessForAllTenantsAsync(ct)).Values.Count(a => a.MayWork)
            : await dbContext.Tenants.CountAsync(t => t.IsActive && t.SubscriptionStatus == "Active", ct);
        var totalUsers = await dbContext.AppUsers.IgnoreQueryFilters().CountAsync(ct);

        decimal? mrr = managedByPlatform
            ? null
            : await dbContext.Tenants
                .Include(t => t.CurrentPlan)
                .Where(t => t.IsActive && t.SubscriptionStatus == "Active" && t.CurrentPlan != null)
                .SumAsync(t => (decimal?)t.CurrentPlan!.MonthlyPrice, ct) ?? 0m;

        var recentSubscriptions = await dbContext.TenantSubscriptions
            .Include(s => s.Tenant)
            .Include(s => s.Plan)
            .OrderByDescending(s => s.CreatedAt)
            .Take(10)
            .Select(s => new
            {
                s.Id,
                TenantName = s.Tenant != null ? s.Tenant.CompanyName : "N/A",
                PlanName = s.Plan != null ? s.Plan.Name : "N/A",
                Amount = s.Plan != null
                    ? (s.BillingCycle.ToLower() == "yearly"
                        ? s.Plan.YearlyPrice
                        : s.Plan.MonthlyPrice)
                    : 0m,
                s.BillingCycle,
                s.PaymentMethod,
                s.Status,
                s.StartDate,
                s.EndDate,
                s.CreatedAt
            })
            .ToListAsync(ct);

        return Ok(new
        {
            success = true,
            data = new
            {
                totalTenants,
                activeTenants,
                totalUsers,
                mrr,
                managedByPlatform,
                recentInvoices = recentSubscriptions
            }
        });
    }

    /// <summary>Newest first. The filters and pages cover every bill, not only the newest ones.</summary>
    [HttpGet("invoices")]
    public async Task<IActionResult> GetSaaSInvoices(
        CancellationToken ct,
        [FromQuery] string? status = null,
        [FromQuery] string? search = null,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 50)
    {
        page = Math.Max(page, 1);
        pageSize = Math.Clamp(pageSize, 1, MaxPageSize);

        var query = dbContext.TenantSubscriptions.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(status))
        {
            var wanted = status.Trim().ToLower();
            query = query.Where(s => s.Status.ToLower() == wanted);
        }
        if (!string.IsNullOrWhiteSpace(search))
        {
            var text = search.Trim().ToLower();
            query = Guid.TryParse(text, out var billId)
                ? query.Where(s => s.Id == billId)
                : query.Where(s =>
                    s.Tenant.CompanyName.ToLower().Contains(text) ||
                    s.Plan.Name.ToLower().Contains(text) ||
                    (s.OmiseChargeId != null && s.OmiseChargeId.ToLower().Contains(text)));
        }

        var snapshotMode = Entitlements.SnapshotMode;
        var total = await query.CountAsync(ct);
        var subscriptions = await query
            .OrderByDescending(s => s.CreatedAt).ThenBy(s => s.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(s => new
            {
                s.Id,
                // Its bills cannot be confirmed here.
                ManagedByPlatform = snapshotMode && s.TenantId != PlatformTenant.OwnerTenantId,
                // The charge id, the bank transfer reference or the free plan's reference.
                Reference = s.OmiseChargeId,
                HasOpenReview = dbContext.GatewayChargeRecords.Any(r =>
                    r.TenantSubscriptionId == s.Id && r.Outcome == GatewayChargeRecord.OutcomeNeedsReview),
                TenantName = s.Tenant != null ? s.Tenant.CompanyName : "N/A",
                TenantValidUntil = s.Tenant != null ? s.Tenant.SubscriptionValidUntil : null,
                PlanName = s.Plan != null ? s.Plan.Name : "N/A",
                // Today's price of the plan, which may differ from what was charged.
                Amount = s.Plan != null
                    ? (s.BillingCycle.ToLower() == "yearly"
                        ? s.Plan.YearlyPrice
                        : s.Plan.MonthlyPrice)
                    : 0m,
                s.BillingCycle,
                s.PaymentMethod,
                s.Status,
                s.StartDate,
                s.EndDate,
                s.CreatedAt
            })
            .ToListAsync(ct);

        return Ok(new { success = true, data = subscriptions, total, page, pageSize });
    }

    /// <summary>
    /// Online payments that were received but not applied, oldest first. Finance must check each
    /// one. Each payment shows the exact bill or document Billing stored its charge id for.
    /// </summary>
    [HttpGet("payments-to-review")]
    public async Task<IActionResult> GetPaymentsToReview(
        CancellationToken ct,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 50)
    {
        page = Math.Max(page, 1);
        pageSize = Math.Clamp(pageSize, 1, MaxPageSize);

        var open = dbContext.GatewayChargeRecords.AsNoTracking()
            .Where(r => r.Outcome == GatewayChargeRecord.OutcomeNeedsReview);
        var total = await open.CountAsync(ct);
        var records = await open
            .OrderBy(r => r.RecordedAt).ThenBy(r => r.ChargeId)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(ct);

        // Looked up by id, so a record stays listed when what it refers to no longer exists.
        var tenantIds = records.Select(r => r.TenantId).ToList();
        var billIds = records.Select(r => r.TenantSubscriptionId).OfType<Guid>().ToList();
        var documentIds = records.Select(r => r.DocumentId).OfType<Guid>().ToList();
        var tenants = await dbContext.Tenants.AsNoTracking()
            .Where(t => tenantIds.Contains(t.Id))
            .Select(t => new { t.Id, t.CompanyName, t.SubscriptionValidUntil })
            .ToDictionaryAsync(t => t.Id, ct);
        var bills = await dbContext.TenantSubscriptions.AsNoTracking()
            .Include(s => s.Plan)
            .Where(s => billIds.Contains(s.Id))
            .ToDictionaryAsync(s => s.Id, ct);
        var documentNumbers = await dbContext.DocumentHeaders.AsNoTracking()
            .Where(d => documentIds.Contains(d.Id))
            .Select(d => new { d.Id, d.DocumentNumber })
            .ToDictionaryAsync(d => d.Id, d => d.DocumentNumber, ct);

        var rows = new List<object>(records.Count);
        foreach (var record in records)
        {
            var tenant = tenants.GetValueOrDefault(record.TenantId);
            var bill = record.TenantSubscriptionId is { } billId ? bills.GetValueOrDefault(billId) : null;

            // What the charge was created with. Never today's price of the plan.
            var expectedSatang = bill is null || record.ReviewReason == ChargeSettlementService.ReasonAmountUnknown
                ? null
                : await SubscriptionBilling.ExpectedSatangAsync(dbContext, bill, ct);

            rows.Add(new
            {
                record.ChargeId,
                record.Purpose,
                record.TenantId,
                TenantName = tenant?.CompanyName,
                TenantValidUntil = tenant?.SubscriptionValidUntil,
                SubscriptionId = record.TenantSubscriptionId,
                PlanName = bill?.Plan?.Name,
                bill?.BillingCycle,
                BillStatus = bill?.Status,
                BillCreatedAt = bill?.CreatedAt,
                ExpectedAmount = expectedSatang / 100m,
                record.DocumentId,
                DocumentNumber = record.DocumentId is { } documentId ? documentNumbers.GetValueOrDefault(documentId) : null,
                Amount = record.AmountSatang / 100m,
                record.Currency,
                Reason = record.ReviewReason,
                CanConfirm = bill is not null && IsPending(bill) && IsConfirmable(record.ReviewReason) &&
                             !Entitlements.IsManagedByPlatform(record.TenantId),
                record.RecordedAt
            });
        }

        return Ok(new { success = true, data = rows, total, page, pageSize });
    }

    /// <summary>
    /// Records Finance's decision about one payment and takes it off the list. It never applies or
    /// refunds the payment, and changes no bill, document or tenant. Works once for each payment.
    /// </summary>
    [HttpPost("payments-to-review/{chargeId}/resolve")]
    public async Task<IActionResult> ResolvePayment(
        string chargeId, [FromBody] ResolveReviewRequest request, CancellationToken ct)
    {
        var reference = request.Reference?.Trim();
        if (!ReviewDecisions.Contains(request.Decision) ||
            string.IsNullOrEmpty(reference) || reference.Length > MaxReferenceLength)
        {
            return BadRequest(new
            {
                success = false,
                code = "invalid_decision",
                message = $"กรุณาเลือกผลการตรวจสอบ และระบุเลขอ้างอิงหรือหมายเหตุไม่เกิน {MaxReferenceLength} ตัวอักษร"
            });
        }

        if (!GatewayCharges.IsValidChargeId(chargeId))
            return NotFound(new { success = false, message = "ไม่พบรายการชำระเงินที่ระบุ" });

        dbContext.ChangeTracker.Clear();
        await using var transaction = await SubscriptionBilling.BeginAsync(dbContext, ct);
        await SubscriptionBilling.LockChargeRecordAsync(dbContext, chargeId, ct);

        var record = await dbContext.GatewayChargeRecords.FirstOrDefaultAsync(r => r.ChargeId == chargeId, ct);
        if (record is null)
            return NotFound(new { success = false, message = "ไม่พบรายการชำระเงินที่ระบุ" });

        // A repeat changes nothing, and the first decision stays.
        if (record.Outcome == GatewayChargeRecord.OutcomeResolved)
            return Ok(new { success = true, changed = false, message = "รายการนี้ถูกตรวจสอบไปแล้ว ไม่มีการเปลี่ยนแปลง" });

        if (record.Outcome != GatewayChargeRecord.OutcomeNeedsReview)
            return Conflict(new { success = false, code = "not_under_review", message = "รายการนี้ไม่ได้รอการตรวจสอบ" });

        var now = DateTime.UtcNow;
        var operatorName = Resolve(record, now);
        AddAudit(record.TenantId, operatorName, "ResolveOnlinePaymentReview", nameof(GatewayChargeRecord), record.ChargeId, now,
            new { Outcome = GatewayChargeRecord.OutcomeNeedsReview },
            new
            {
                record.Outcome,
                request.Decision,
                Reference = reference,
                record.ReviewReason,
                record.Purpose,
                record.TenantSubscriptionId,
                record.DocumentId
            });

        await dbContext.SaveChangesAsync(ct);
        if (transaction is not null)
            await transaction.CommitAsync(ct);

        return Ok(new { success = true, changed = true, message = "บันทึกผลการตรวจสอบเรียบร้อยแล้ว" });
    }

    /// <summary>
    /// Confirms a Pending bill, once, and adds one period to the time the tenant still has. The bill
    /// was paid by a bank transfer (or in another way outside the gateway), or by the one payment
    /// under review that the operator chose. It never lifts a suspension: the operator activates
    /// the tenant first.
    /// </summary>
    [HttpPost("invoices/{id:guid}/mark-paid")]
    public async Task<IActionResult> MarkInvoicePaid(
        Guid id, CancellationToken ct, [FromBody] MarkPaidRequest? request = null)
    {
        var reviewedChargeId = string.IsNullOrWhiteSpace(request?.ReviewedChargeId) ? null : request.ReviewedChargeId.Trim();

        var tenantId = await dbContext.TenantSubscriptions.AsNoTracking()
            .Where(s => s.Id == id)
            .Select(s => (Guid?)s.TenantId)
            .FirstOrDefaultAsync(ct);

        if (tenantId is null)
            return NotFound(new { success = false, message = "ไม่พบบิลค่าบริการที่ระบุ" });

        if (reviewedChargeId is not null && !GatewayCharges.IsValidChargeId(reviewedChargeId))
            return ReviewNotMatched();

        // Confirming it would change only the old plan fields, and the customer would get nothing.
        if (Entitlements.IsManagedByPlatform(tenantId.Value))
            return Conflict(new
            {
                success = false,
                code = EntitlementMessages.ManagedByPlatformCode,
                message = "แพ็กเกจขององค์กรนี้จัดการบนระบบกลาง จึงยืนยันบิลที่นี่ไม่ได้ กรุณาบันทึกการชำระเงินบนระบบกลางหรือคืนเงิน " +
                          "(The platform manages this organization's plan, so this bill cannot be confirmed here. Record the payment on the platform, or refund it.)"
            });

        // The same locks as an online payment, so the two cannot both give the plan.
        dbContext.ChangeTracker.Clear();
        await using var transaction = await SubscriptionBilling.BeginAsync(dbContext, ct);
        await SubscriptionBilling.LockTenantAsync(dbContext, tenantId.Value, ct);
        await SubscriptionBilling.LockSubscriptionAsync(dbContext, id, ct);
        if (reviewedChargeId is not null)
            await SubscriptionBilling.LockChargeRecordAsync(dbContext, reviewedChargeId, ct);

        var subscription = await dbContext.TenantSubscriptions
            .Include(s => s.Tenant)
            .Include(s => s.Plan)
            .FirstAsync(s => s.Id == id, ct);
        var tenant = subscription.Tenant;

        // A repeat changes nothing. It does not resolve a payment under review either.
        if (subscription.Status is SubscriptionBilling.Active or SubscriptionBilling.Paid)
            return Ok(MarkPaidResult(subscription, changed: false, "บิลนี้ได้รับการยืนยันไปแล้ว ไม่มีการเปลี่ยนแปลง"));

        if (!IsPending(subscription))
            return Conflict(new { success = false, code = "not_pending", message = "ยืนยันการชำระเงินได้เฉพาะบิลที่รอชำระเท่านั้น" });

        GatewayChargeRecord? reviewed = null;
        if (reviewedChargeId is not null)
        {
            reviewed = await dbContext.GatewayChargeRecords.FirstOrDefaultAsync(r =>
                r.ChargeId == reviewedChargeId &&
                r.Purpose == GatewayChargeRecord.PurposeSubscription &&
                r.Outcome == GatewayChargeRecord.OutcomeNeedsReview &&
                r.TenantSubscriptionId == id &&
                r.TenantId == subscription.TenantId, ct);

            if (reviewed is null)
                return ReviewNotMatched();
            if (!IsConfirmable(reviewed.ReviewReason))
                return Conflict(new
                {
                    success = false,
                    code = "review_not_confirmable",
                    message = "รายการชำระเงินนี้ใช้ยืนยันบิลไม่ได้ กรุณาคืนเงินหรือแก้ไขก่อน แล้วบันทึกผลการตรวจสอบ"
                });
            if (reviewed.ReviewReason == ChargeSettlementService.ReasonAmountUnknown && request?.AmountConfirmed != true)
                return Conflict(new
                {
                    success = false,
                    code = "amount_not_confirmed",
                    message = "กรุณายืนยันว่าฝ่ายการเงินตรวจสอบยอดเงินและแพ็กเกจเดิมแล้ว"
                });
        }

        if (await SubscriptionBilling.IsBlockedAsync(Entitlements, tenant, ct))
            return Conflict(new
            {
                success = false,
                code = "tenant_blocked",
                message = "องค์กรนี้ถูกระงับหรือปิดใช้งานอยู่ กรุณาเปิดใช้งานองค์กรก่อนยืนยันการชำระเงิน"
            });

        var now = DateTime.UtcNow;
        object Snapshot() => new
        {
            subscription.Status,
            subscription.StartDate,
            subscription.EndDate,
            TenantPlanId = tenant.CurrentPlanId,
            TenantValidUntil = tenant.SubscriptionValidUntil,
            ReviewedChargeId = reviewed?.Outcome == GatewayChargeRecord.OutcomeResolved ? reviewed.ChargeId : null
        };

        var before = Snapshot();
        SubscriptionBilling.ActivatePurchase(tenant, subscription, SubscriptionBilling.Paid, now);
        var operatorName = reviewed is null ? User.GetUsername() : Resolve(reviewed, now);
        AddAudit(subscription.TenantId, operatorName, "MarkSaaSInvoicePaid", nameof(TenantSubscription),
            subscription.Id.ToString(), now, before, Snapshot());

        await dbContext.SaveChangesAsync(ct);
        if (transaction is not null)
            await transaction.CommitAsync(ct);

        return Ok(MarkPaidResult(subscription, changed: true, "ยืนยันการชำระเงินและต่ออายุแพ็กเกจสำเร็จ"));
    }

    /// <summary>What Finance can decide about a payment that is not used to confirm its bill.</summary>
    public static readonly string[] ReviewDecisions =
        ["refunded", "duplicate_refunded", "recorded_manually", "no_action_needed"];

    private const int MaxReferenceLength = 200;
    private const int MaxPageSize = 100;

    private ConflictObjectResult ReviewNotMatched() => Conflict(new
    {
        success = false,
        code = "review_not_matched",
        message = "รายการชำระเงินนี้ไม่ได้รอการตรวจสอบ หรือไม่ใช่ของบิลนี้"
    });

    private IEntitlementService Entitlements =>
        EntitlementService.Resolve(HttpContext?.RequestServices, dbContext);

    private static bool IsPending(TenantSubscription subscription) =>
        string.Equals(subscription.Status, SubscriptionBilling.Pending, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The only reasons that leave a payment good enough for its bill. For every other reason,
    /// Finance refunds or corrects the payment first and then records the decision.
    /// </summary>
    private static bool IsConfirmable(string? reason) =>
        reason is ChargeSettlementService.ReasonTenantBlocked or ChargeSettlementService.ReasonAmountUnknown;

    /// <summary>Marks the record and returns the operator's name. Only a payment under review may be passed.</summary>
    private string Resolve(GatewayChargeRecord record, DateTime utcNow)
    {
        var operatorName = User.GetUsername();
        record.Outcome = GatewayChargeRecord.OutcomeResolved;
        record.ResolvedAt = utcNow;
        record.ResolvedBy = operatorName.Length <= 100 ? operatorName : operatorName[..100];
        return operatorName;
    }

    private void AddAudit(
        Guid tenantId, string username, string action, string entityName, string entityId, DateTime utcNow,
        object oldValues, object newValues) =>
        dbContext.AuditLogs.Add(new AuditLog
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            Username = username,
            Action = action,
            EntityName = entityName,
            EntityId = entityId,
            OldValues = JsonSerializer.Serialize(oldValues),
            NewValues = JsonSerializer.Serialize(newValues),
            Timestamp = utcNow
        });

    private static object MarkPaidResult(TenantSubscription subscription, bool changed, string message) => new
    {
        success = true,
        changed,
        message,
        data = new
        {
            subscription.Id,
            subscription.Status,
            subscription.EndDate,
            ValidUntil = subscription.Tenant?.SubscriptionValidUntil,
            TenantName = subscription.Tenant?.CompanyName ?? "N/A",
            PlanName = subscription.Plan?.Name ?? "N/A"
        }
    };
}
