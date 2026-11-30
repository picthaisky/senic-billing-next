using System.Text.Json;
using System.Text.RegularExpressions;

namespace SenicBilling.Application.Services;

/// <summary>Rules about payment-gateway charges that creating and confirming a charge must share.</summary>
public static partial class GatewayCharges
{
    public const string Currency = "THB";
    public const int MaxChargeIdLength = 100;

    /// <summary>
    /// The amount a charge is created with. A confirmed amount is compared with this exact value,
    /// so both sides must use this method (totals have four decimals; fractions of a satang are dropped).
    /// </summary>
    public static long ToSatang(decimal amount) => (long)(amount * 100);

    public static bool IsValidChargeId(string? chargeId) =>
        chargeId is { Length: <= MaxChargeIdLength } && ChargeIdPattern().IsMatch(chargeId);

    /// <summary>
    /// Reads a webhook body. Only the event type and the charge id are used; everything else in it
    /// is ignored. Returns null unless it is a completed charge with a well-formed id.
    /// </summary>
    public static string? CompletedChargeId(JsonElement payload) =>
        payload.ValueKind == JsonValueKind.Object &&
        payload.TryGetProperty("key", out var key) &&
        key.ValueKind == JsonValueKind.String &&
        key.GetString() == "charge.complete" &&
        payload.TryGetProperty("data", out var data) &&
        data.ValueKind == JsonValueKind.Object &&
        data.TryGetProperty("id", out var id) &&
        id.ValueKind == JsonValueKind.String &&
        IsValidChargeId(id.GetString())
            ? id.GetString()
            : null;

    [GeneratedRegex(@"\Achrg_[A-Za-z0-9_]+\z", RegexOptions.CultureInvariant)]
    private static partial Regex ChargeIdPattern();
}
