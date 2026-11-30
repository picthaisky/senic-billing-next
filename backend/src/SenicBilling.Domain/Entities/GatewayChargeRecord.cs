namespace SenicBilling.Domain.Entities;

/// <summary>
/// One row for each payment-gateway charge that was confirmed as paid. The charge id is the
/// primary key and the row is saved in the same transaction as the change it causes, so the
/// database lets each charge be handled only once. A paid charge that could not be applied is
/// kept here for Finance. There are no foreign keys: a record outlives what it refers to.
/// </summary>
public class GatewayChargeRecord
{
    public const string PurposeSubscription = "Subscription";
    public const string PurposeDocument = "Document";

    /// <summary>The charge was applied to its subscription or document.</summary>
    public const string OutcomeApplied = "Applied";

    /// <summary>The charge was paid but changed nothing. Finance must check it.</summary>
    public const string OutcomeNeedsReview = "NeedsReview";

    /// <summary>
    /// It was under review, and an operator has decided about it. The audit log says how. Resolving
    /// never applies or refunds the payment by itself.
    /// </summary>
    public const string OutcomeResolved = "Resolved";

    /// <summary>The gateway's charge id.</summary>
    public string ChargeId { get; set; } = string.Empty;

    public string Purpose { get; set; } = string.Empty;

    public Guid TenantId { get; set; }

    public Guid? TenantSubscriptionId { get; set; }
    public Guid? PaymentTransactionId { get; set; }
    public Guid? DocumentId { get; set; }

    /// <summary>The amount the gateway confirmed, in satang (1/100 baht).</summary>
    public long AmountSatang { get; set; }

    public string Currency { get; set; } = string.Empty;

    public string Outcome { get; set; } = string.Empty;

    /// <summary>Why the charge was not applied; null when it was.</summary>
    public string? ReviewReason { get; set; }

    /// <summary>What confirmed the charge: the webhook or the status check.</summary>
    public string Source { get; set; } = string.Empty;

    public DateTime RecordedAt { get; set; } = DateTime.UtcNow;

    public DateTime? ResolvedAt { get; set; }
    public string? ResolvedBy { get; set; }
}
