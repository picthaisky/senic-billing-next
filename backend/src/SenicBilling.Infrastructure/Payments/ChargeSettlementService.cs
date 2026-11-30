using System.Data.Common;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SenicBilling.Application.Interfaces;
using SenicBilling.Application.Services;
using SenicBilling.Domain.Entities;
using SenicBilling.Domain.Enums;
using SenicBilling.Infrastructure.Data;
using SenicBilling.Infrastructure.Entitlements;

namespace SenicBilling.Infrastructure.Payments;

public enum ChargeSettlement
{
    /// <summary>Not a charge Billing created for this purpose. Nothing changed.</summary>
    Ignored,

    /// <summary>The gateway says it is final and not paid. Nothing changed.</summary>
    NotPaid,

    /// <summary>It was handled before. Nothing changed.</summary>
    AlreadyHandled,

    Applied,

    /// <summary>Paid but not applied. A record was kept for Finance.</summary>
    NeedsReview,

    /// <summary>No final answer yet. Nothing changed; the caller should try again later.</summary>
    RetryLater
}

/// <param name="DocumentId">The document that was paid, when one was.</param>
public sealed record ChargeSettlementResult(ChargeSettlement Outcome, Guid? DocumentId = null);

/// <summary>
/// Settles a gateway charge exactly once. A charge is matched only through the charge id Billing
/// stored when it created the charge, and only the gateway's own answer says whether it was paid,
/// how much and in which currency. See <see cref="GatewayChargeRecord"/>.
/// </summary>
public sealed class ChargeSettlementService(
    SenicBillingDbContext db,
    IPaymentService payments,
    IEntitlementService entitlements,
    ILogger logger,
    IAccountingService? accounting = null)
{
    // Why a paid charge was not applied (GatewayChargeRecord.ReviewReason).
    public const string ReasonNotPending = "not_pending";
    public const string ReasonAmountUnknown = "amount_unknown";
    public const string ReasonAmountMismatch = "amount_mismatch";
    public const string ReasonRefunded = "refunded";
    public const string ReasonTenantBlocked = "tenant_blocked";
    /// <summary>The platform decides this tenant's plan now, so the payment must not change it here.</summary>
    public const string ReasonManagedByPlatform = "managed_by_platform";
    public const string ReasonAmbiguous = "charge_id_not_unique";
    public const string ReasonDocumentMissing = "document_missing";
    public const string ReasonDocumentPaid = "document_already_paid";
    public const string ReasonDocumentCancelled = "document_cancelled";
    public const string ReasonDocumentChanged = "document_changed";
    public const string ReasonPeriodLocked = "accounting_period_locked";

    /// <summary>PaymentTransaction.Status of a paid charge that Finance must check.</summary>
    public const string TransactionUnderReview = "review";
    public const string TransactionSuccessful = "successful";

    /// <summary>The only document payments whose GatewayReference is a charge id set by Billing.</summary>
    public const string PromptPayMethod = "promptpay";

    private const int MaxAttempts = 3;

    public Task<ChargeSettlementResult> SettleSubscriptionAsync(string? chargeId, string source, CancellationToken ct) =>
        SettleAsync(
            chargeId,
            // Active = the plan was already given for this charge, with or without a record.
            id => db.TenantSubscriptions.AsNoTracking().AnyAsync(s => s.OmiseChargeId == id && s.Status != SubscriptionBilling.Active, ct),
            charge => ApplyToSubscriptionAsync(charge, source),
            ct);

    public Task<ChargeSettlementResult> SettleDocumentAsync(string? chargeId, string source, CancellationToken ct) =>
        SettleAsync(
            chargeId,
            id => db.PaymentTransactions.AsNoTracking().AnyAsync(
                t => t.GatewayReference == id && t.PaymentMethod == PromptPayMethod && t.Status != TransactionSuccessful, ct),
            charge => ApplyToDocumentAsync(charge, source),
            ct);

    private async Task<ChargeSettlementResult> SettleAsync(
        string? chargeId,
        Func<string, Task<bool>> isOpenChargeOfOurs,
        Func<PaymentCharge, Task<ChargeSettlementResult>> apply,
        CancellationToken ct)
    {
        if (!GatewayCharges.IsValidChargeId(chargeId))
            return new(ChargeSettlement.Ignored);

        // Both checks come before the gateway is called: an unknown id costs one query.
        if (await HasRecordAsync(chargeId!, ct))
            return new(ChargeSettlement.AlreadyHandled);
        if (!await isOpenChargeOfOurs(chargeId!))
            return new(ChargeSettlement.Ignored);

        var lookup = await payments.GetChargeAsync(chargeId!, ct);
        if (lookup.Status == PaymentChargeLookupStatus.NotFound)
        {
            logger.LogWarning("The payment gateway does not know charge {ChargeId}", chargeId);
            return new(ChargeSettlement.NotPaid);
        }

        if (lookup.Charge is not { } charge || lookup.Status != PaymentChargeLookupStatus.Found ||
            !string.Equals(charge.Id, chargeId, StringComparison.Ordinal))
        {
            logger.LogWarning("Charge {ChargeId} could not be read from the payment gateway", chargeId);
            return new(ChargeSettlement.RetryLater);
        }

        if (!charge.IsPaid)
            return new(charge.IsPending ? ChargeSettlement.RetryLater : ChargeSettlement.NotPaid);

        // The money was received: from here on, a caller that hangs up does not stop the work.
        for (var attempt = 1; ; attempt++)
        {
            // Nothing read before the locks may be used after them.
            db.ChangeTracker.Clear();
            try
            {
                await using var transaction = await SubscriptionBilling.BeginAsync(db, CancellationToken.None);
                var result = await apply(charge);
                if (transaction is not null)
                    await transaction.CommitAsync(CancellationToken.None);
                return result;
            }
            catch (Exception ex) when (attempt < MaxAttempts && ex is DbUpdateException or DbException)
            {
                // Another request saved the same record or row first. The transaction was rolled
                // back, so the next attempt sees what the other request did.
                logger.LogInformation(ex, "Settling charge {ChargeId} is tried again", charge.Id);
            }
            catch
            {
                db.ChangeTracker.Clear();
                throw;
            }
        }
    }

    private async Task<ChargeSettlementResult> ApplyToSubscriptionAsync(PaymentCharge charge, string source)
    {
        var ct = CancellationToken.None;
        var matches = await db.TenantSubscriptions.AsNoTracking()
            .Where(s => s.OmiseChargeId == charge.Id)
            .OrderBy(s => s.CreatedAt).ThenBy(s => s.Id)
            .Select(s => new { s.Id, s.TenantId })
            .Take(2)
            .ToListAsync(ct);
        if (matches.Count == 0)
            return new(ChargeSettlement.Ignored);

        await SubscriptionBilling.LockTenantAsync(db, matches[0].TenantId, ct);
        await SubscriptionBilling.LockSubscriptionAsync(db, matches[0].Id, ct);

        if (await HasRecordAsync(charge.Id, ct))
            return new(ChargeSettlement.AlreadyHandled);

        var subscription = await db.TenantSubscriptions
            .Include(s => s.Tenant)
            .FirstAsync(s => s.Id == matches[0].Id, ct);
        var tenant = subscription.Tenant;

        if (matches.Count == 1 && subscription.Status == SubscriptionBilling.Active)
            return new(ChargeSettlement.AlreadyHandled);

        var expected = await SubscriptionBilling.ExpectedSatangAsync(db, subscription, ct);
        var reason =
            matches.Count > 1 ? ReasonAmbiguous
            : !string.Equals(subscription.Status, SubscriptionBilling.Pending, StringComparison.OrdinalIgnoreCase) ? ReasonNotPending
            : charge.RefundedSatang != 0 ? ReasonRefunded
            // Before the reasons that let an operator confirm the bill with this payment.
            : entitlements.IsManagedByPlatform(subscription.TenantId) ? ReasonManagedByPlatform
            : expected is null ? ReasonAmountUnknown
            : !IsExactAmount(charge, expected.Value) ? ReasonAmountMismatch
            : await SubscriptionBilling.IsBlockedAsync(entitlements, tenant, ct) ? ReasonTenantBlocked
            : null;

        var record = NewRecord(charge, GatewayChargeRecord.PurposeSubscription, subscription.TenantId, source, reason);
        record.TenantSubscriptionId = subscription.Id;

        if (reason is null)
        {
            var now = DateTime.UtcNow;
            var before = new { PlanId = tenant.CurrentPlanId, tenant.SubscriptionValidUntil };
            SubscriptionBilling.ActivatePurchase(tenant, subscription, SubscriptionBilling.Active, now);

            AddAudit(tenant.Id, source, "RenewSubscriptionWebhook", nameof(Tenant), tenant.Id,
                before,
                new
                {
                    PlanId = tenant.CurrentPlanId,
                    tenant.SubscriptionValidUntil,
                    Status = SubscriptionBilling.Active,
                    ChargeId = charge.Id,
                    SubscriptionId = subscription.Id
                });
        }
        else
        {
            // The subscription and the tenant stay exactly as they are.
            AddReviewAudit(record, source);
        }

        await db.SaveChangesAsync(ct);
        return new(reason is null ? ChargeSettlement.Applied : ChargeSettlement.NeedsReview);
    }

    private async Task<ChargeSettlementResult> ApplyToDocumentAsync(PaymentCharge charge, string source)
    {
        var ct = CancellationToken.None;
        var matches = await db.PaymentTransactions.AsNoTracking()
            .Where(t => t.GatewayReference == charge.Id && t.PaymentMethod == PromptPayMethod)
            .OrderBy(t => t.CreatedAt).ThenBy(t => t.Id)
            .Select(t => new { t.Id, t.DocumentId })
            .Take(2)
            .ToListAsync(ct);
        if (matches.Count == 0)
            return new(ChargeSettlement.Ignored);

        // The payment first, then its document.
        if (db.Database.IsNpgsql())
        {
            await db.Database.ExecuteSqlAsync(
                $"""SELECT 1 FROM "PaymentTransactions" WHERE "Id" = {matches[0].Id} FOR NO KEY UPDATE""", ct);
        }
        await DocumentPayments.LockAsync(db, matches[0].DocumentId, ct);

        if (await HasRecordAsync(charge.Id, ct))
            return new(ChargeSettlement.AlreadyHandled);

        var payment = await db.PaymentTransactions.FirstOrDefaultAsync(t => t.Id == matches[0].Id, ct);
        if (payment is null)
            return new(ChargeSettlement.Ignored);
        if (matches.Count == 1 && payment.Status == TransactionSuccessful)
            return new(ChargeSettlement.AlreadyHandled);

        var document = await db.DocumentHeaders
            .FirstOrDefaultAsync(d => d.Id == payment.DocumentId && d.TenantId == payment.TenantId, ct);

        var expected = GatewayCharges.ToSatang(payment.Amount);
        var reason =
            matches.Count > 1 ? ReasonAmbiguous
            : charge.RefundedSatang != 0 ? ReasonRefunded
            : !IsExactAmount(charge, expected) || payment.Currency != GatewayCharges.Currency ? ReasonAmountMismatch
            : document is null ? ReasonDocumentMissing
            : document.Status == DocumentStatus.Paid ? ReasonDocumentPaid
            // Whatever the status says: one document never takes a second online payment.
            : await DocumentPayments.HasAppliedPaymentAsync(db, document, payment, ct) ? ReasonDocumentPaid
            : document.Status is DocumentStatus.Cancelled or DocumentStatus.Draft ? ReasonDocumentCancelled
            : GatewayCharges.ToSatang(document.GrandTotal) != expected ? ReasonDocumentChanged
            : accounting is not null && await accounting.IsPeriodLockedAsync(document.TenantId, DateTime.UtcNow, ct) ? ReasonPeriodLocked
            : null;

        var record = NewRecord(charge, GatewayChargeRecord.PurposeDocument, payment.TenantId, source, reason);
        record.PaymentTransactionId = payment.Id;
        record.DocumentId = payment.DocumentId;

        var now = DateTime.UtcNow;

        if (reason is not null)
        {
            // A payment that was already completed (its charge id is on another row too) stays so.
            if (payment.Status != TransactionSuccessful)
            {
                payment.Status = TransactionUnderReview;
                payment.PaidAt = now;
            }
            AddReviewAudit(record, source);
            await db.SaveChangesAsync(ct);
            return new(ChargeSettlement.NeedsReview);
        }

        payment.Status = TransactionSuccessful;
        payment.PaidAt = now;
        document!.Status = DocumentStatus.Paid;
        document.UpdatedAt = now;
        await db.SaveChangesAsync(ct);

        // In the same transaction: the document is never paid without its journal entry. If this
        // fails, everything is rolled back and the charge can be settled again.
        if (accounting is not null)
            await accounting.PostPaymentAsync(document, document.GrandTotal, source, ct);

        return new(ChargeSettlement.Applied, document.Id);
    }

    private Task<bool> HasRecordAsync(string chargeId, CancellationToken ct) =>
        db.GatewayChargeRecords.AsNoTracking().AnyAsync(r => r.ChargeId == chargeId, ct);

    private static bool IsExactAmount(PaymentCharge charge, long expectedSatang) =>
        charge.AmountSatang == expectedSatang &&
        string.Equals(charge.Currency, GatewayCharges.Currency, StringComparison.OrdinalIgnoreCase);

    private GatewayChargeRecord NewRecord(
        PaymentCharge charge, string purpose, Guid tenantId, string source, string? reviewReason)
    {
        var record = new GatewayChargeRecord
        {
            ChargeId = charge.Id,
            Purpose = purpose,
            TenantId = tenantId,
            AmountSatang = charge.AmountSatang,
            Currency = charge.Currency.Length <= 10 ? charge.Currency : charge.Currency[..10],
            Outcome = reviewReason is null ? GatewayChargeRecord.OutcomeApplied : GatewayChargeRecord.OutcomeNeedsReview,
            ReviewReason = reviewReason,
            Source = source,
            RecordedAt = DateTime.UtcNow
        };
        db.GatewayChargeRecords.Add(record);
        return record;
    }

    private void AddReviewAudit(GatewayChargeRecord record, string source)
    {
        logger.LogWarning(
            "Charge {ChargeId} was paid but not applied ({Reason}); it is kept for review", record.ChargeId, record.ReviewReason);
        AddAudit(record.TenantId, source, "OnlinePaymentNeedsReview", nameof(GatewayChargeRecord), record.ChargeId, null,
            new
            {
                record.Purpose,
                record.TenantSubscriptionId,
                record.DocumentId,
                record.AmountSatang,
                record.Currency,
                record.ReviewReason
            });
    }

    private void AddAudit(
        Guid tenantId, string actor, string action, string entityName, object entityId, object? oldValues, object newValues) =>
        db.AuditLogs.Add(new AuditLog
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            Username = actor,
            Action = action,
            EntityName = entityName,
            EntityId = entityId.ToString()!,
            OldValues = oldValues is null ? null : JsonSerializer.Serialize(oldValues),
            NewValues = JsonSerializer.Serialize(newValues),
            Timestamp = DateTime.UtcNow
        });
}
