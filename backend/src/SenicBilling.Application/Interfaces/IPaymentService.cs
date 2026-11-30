namespace SenicBilling.Application.Interfaces;

public interface IPaymentService
{
    Task<(string ChargeId, string QrCodeUrl)> CreatePromptPayChargeAsync(decimal amount, string referenceId, string returnUrl = "");

    /// <summary>
    /// Reads the charge from the gateway. Never throws for a gateway problem: the result says
    /// whether the charge was found, does not exist, or could not be read now.
    /// </summary>
    Task<PaymentChargeLookup> GetChargeAsync(string chargeId, CancellationToken ct = default);
}

public enum PaymentChargeLookupStatus
{
    Found,

    /// <summary>The gateway answered that it has no such charge.</summary>
    NotFound,

    /// <summary>The gateway gave no usable answer. The same question may work later.</summary>
    Unavailable
}

/// <summary>What the gateway itself says about a charge.</summary>
public sealed record PaymentCharge(
    string Id, string Status, bool Paid, long AmountSatang, string Currency, long RefundedSatang = 0)
{
    public bool IsPaid => Paid && Status == "successful";

    /// <summary>The customer may still pay it.</summary>
    public bool IsPending => Status == "pending";
}

public sealed record PaymentChargeLookup(PaymentChargeLookupStatus Status, PaymentCharge? Charge = null)
{
    public static PaymentChargeLookup Found(PaymentCharge charge) => new(PaymentChargeLookupStatus.Found, charge);
    public static PaymentChargeLookup NotFound { get; } = new(PaymentChargeLookupStatus.NotFound);
    public static PaymentChargeLookup Unavailable { get; } = new(PaymentChargeLookupStatus.Unavailable);
}
