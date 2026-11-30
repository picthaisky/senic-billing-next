using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using SenicBilling.Application.Interfaces;
using SenicBilling.Domain.Entities;
using SenicBilling.Domain.Enums;
using SenicBilling.Infrastructure.Data;

namespace SenicBilling.Infrastructure.Payments;

/// <summary>
/// What every path that asks for, records or shows a document's payment has in common, and the
/// only way an automatic step (viewed, sent, overdue) may change a document's status.
/// </summary>
public static class DocumentPayments
{
    /// <summary>The API's error code when a document must not be paid (or reminded about) now.</summary>
    public const string UnderReviewCode = "payment_under_review";

    public const string UnderReviewMessage =
        "ได้รับเงินของเอกสารนี้แล้ว อยู่ระหว่างตรวจสอบ กรุณาอย่าชำระซ้ำ " +
        "(A payment for this document was received and is being checked. Please do not pay again.)";

    /// <summary>
    /// Whether the customer has already paid this unpaid document online. Either Finance has not
    /// decided about a payment yet, or a payment was applied but the document does not show it.
    /// It must not be paid again, and no reminder may ask for it. The charge records decide, not
    /// a payment row marked for review: that row keeps its history after Finance has decided.
    /// </summary>
    public static async Task<bool> IsUnderReviewAsync(
        SenicBillingDbContext db, DocumentHeader document, CancellationToken ct) =>
        document.Status != DocumentStatus.Paid &&
        (await db.GatewayChargeRecords.AsNoTracking().AnyAsync(r =>
             r.DocumentId == document.Id && r.TenantId == document.TenantId &&
             r.Purpose == GatewayChargeRecord.PurposeDocument &&
             r.Outcome == GatewayChargeRecord.OutcomeNeedsReview, ct) ||
         await HasAppliedPaymentAsync(db, document, exceptPayment: null, ct));

    /// <summary>
    /// Whether an online payment, other than <paramref name="exceptPayment"/>, was already applied
    /// to the document. A payment from before the charge records existed counts too. Bank transfers
    /// do not: a tenant types or imports those.
    /// </summary>
    public static async Task<bool> HasAppliedPaymentAsync(
        SenicBillingDbContext db, DocumentHeader document, PaymentTransaction? exceptPayment, CancellationToken ct)
    {
        var exceptId = exceptPayment?.Id;
        var exceptCharge = exceptPayment?.GatewayReference;
        return await db.GatewayChargeRecords.AsNoTracking().AnyAsync(r =>
                   r.DocumentId == document.Id && r.TenantId == document.TenantId &&
                   r.Purpose == GatewayChargeRecord.PurposeDocument &&
                   r.Outcome == GatewayChargeRecord.OutcomeApplied &&
                   (exceptCharge == null || r.ChargeId != exceptCharge), ct) ||
               await db.PaymentTransactions.AsNoTracking().AnyAsync(t =>
                   t.DocumentId == document.Id && t.TenantId == document.TenantId &&
                   t.PaymentMethod == ChargeSettlementService.PromptPayMethod &&
                   t.Status == ChargeSettlementService.TransactionSuccessful &&
                   (exceptId == null || t.Id != exceptId), ct);
    }

    /// <summary>Holds the document row until the transaction ends.</summary>
    public static async Task LockAsync(SenicBillingDbContext db, Guid documentId, CancellationToken ct)
    {
        if (db.Database.IsNpgsql())
            await db.Database.ExecuteSqlAsync(
                $"""SELECT 1 FROM "DocumentHeaders" WHERE "Id" = {documentId} FOR NO KEY UPDATE""", ct);
    }

    /// <summary>
    /// Locks the document, reads it again and saves what <paramref name="change"/> does to that
    /// fresh row, in one short transaction. This keeps a status read earlier from replacing a newer
    /// one, such as Paid. Saves nothing, and returns null, when the document does not exist or
    /// <paramref name="change"/> returns false (it must then leave the document as it is). Earlier
    /// unsaved changes to the document are dropped. Never send e-mail or LINE inside.
    /// </summary>
    public static async Task<DocumentHeader?> ChangeAsync(
        SenicBillingDbContext db, Guid documentId, Func<DocumentHeader, bool> change, CancellationToken ct)
    {
        await using var transaction = await SubscriptionBilling.BeginAsync(db, ct);
        await LockAsync(db, documentId, ct);

        var document = await db.DocumentHeaders.FirstOrDefaultAsync(d => d.Id == documentId, ct);
        if (document is null) return null;

        // If the document was already loaded, the query kept its old values: read them again.
        await db.Entry(document).ReloadAsync(ct);
        if (!change(document)) return null;

        await db.SaveChangesAsync(ct);
        if (transaction is not null)
            await transaction.CommitAsync(ct);
        return document;
    }

    /// <param name="Save">False rolls back everything that was done under the lock.</param>
    public readonly record struct Outcome<T>(bool Save, T Value);

    public static Outcome<T> Save<T>(T value) => new(true, value);
    public static Outcome<T> Refuse<T>(T value) => new(false, value);

    private const int MaxAttempts = 3;

    /// <summary>
    /// Runs a manual payment or cancellation under the same lock as an online payment, in one
    /// transaction: the document, its stock and its journal entries change together or not at all.
    /// <paramref name="work"/> must read the document itself, after the lock, and decide again. It
    /// can run more than once, so it must not send messages or keep anything it has read before.
    /// </summary>
    public static async Task<T> InLockAsync<T>(
        SenicBillingDbContext db, Guid documentId, Func<Task<Outcome<T>>> work, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await using var transaction = await SubscriptionBilling.BeginAsync(db, ct);
                await LockAsync(db, documentId, ct);

                var outcome = await work();
                if (!outcome.Save)
                    db.ChangeTracker.Clear(); // what it loaded or changed is not saved by a later step
                else if (transaction is not null)
                    await transaction.CommitAsync(ct);
                return outcome.Value;
            }
            catch (Exception ex) when (attempt < MaxAttempts && ex is DbUpdateException or DbException)
            {
                // Another request took the same number or row. Everything was rolled back.
                db.ChangeTracker.Clear();
            }
        }
    }

    /// <summary>
    /// Posts journal entries that are dated today. Returns a message when they cannot be posted
    /// because today's accounting period is closed; the caller then saves nothing at all.
    /// </summary>
    public static async Task<string?> PostTodayAsync(
        IAccountingService? accounting, Guid tenantId, Func<IAccountingService, Task> post, CancellationToken ct)
    {
        if (accounting is null) return null;
        try
        {
            await post(accounting);
            return null;
        }
        catch (InvalidOperationException)
        {
            var today = DateTime.UtcNow;
            if (!await accounting.IsPeriodLockedAsync(tenantId, today, ct)) throw;
            return $"งวดบัญชี {today.Month:D2}/{today.Year} ถูกปิดงวดแล้ว ไม่สามารถบันทึกบัญชีของรายการนี้ได้ ไม่มีการเปลี่ยนแปลง";
        }
    }

    /// <summary>
    /// For an answer of 409: the document was paid online while this cancellation was being made.
    /// The user decided about an unpaid document, so they look at it again first.
    /// </summary>
    public const string PaidMeanwhileMessage =
        "เอกสารนี้เพิ่งได้รับชำระเงิน จึงยังไม่ได้ยกเลิก กรุณาเปิดเอกสารอีกครั้งก่อนตัดสินใจ " +
        "(This document has just been paid, so it was not cancelled. Open it again before you decide.)";

    /// <summary>The customer has opened the document. A later status, such as Paid, stays.</summary>
    public static void SetViewed(DocumentHeader document, DateTime utcNow)
    {
        document.ViewedAt ??= utcNow;
        if (document.Status is DocumentStatus.Issued or DocumentStatus.Sent)
            document.Status = DocumentStatus.Viewed;
    }
}
