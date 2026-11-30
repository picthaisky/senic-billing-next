using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using SenicBilling.Application.Interfaces;
using SenicBilling.Application.Services;

namespace SenicBilling.Infrastructure.Services;

public class OmisePaymentService : IPaymentService
{
    private static readonly TimeSpan LookupTimeout = TimeSpan.FromSeconds(15);

    private readonly ILogger<OmisePaymentService> _logger;
    private readonly string _publicKey;
    private readonly string _secretKey;
    private readonly string _defaultReturnUri;
    private readonly HttpClient _httpClient;

    public string DefaultReturnUri => _defaultReturnUri;

    public OmisePaymentService(IConfiguration configuration, ILogger<OmisePaymentService> logger)
        // A redirect is never followed: only the gateway's own address may answer.
        : this(configuration, logger, new HttpClientHandler { AllowAutoRedirect = false })
    {
    }

    /// <summary>For tests, which answer in the gateway's place.</summary>
    public OmisePaymentService(
        IConfiguration configuration, ILogger<OmisePaymentService> logger, HttpMessageHandler handler)
    {
        var frontendBaseUrl = (configuration["App:FrontendBaseUrl"] ?? "http://localhost:5173").Trim().TrimEnd('/');
        _defaultReturnUri = $"{frontendBaseUrl}/payments/callback";
        _logger = logger;
        _publicKey = configuration["Omise:PublicKey"] ?? string.Empty;
        _secretKey = configuration["Omise:SecretKey"] ?? string.Empty;
        
        _httpClient = new HttpClient(handler);
        var authBytes = Encoding.ASCII.GetBytes($"{_secretKey}:");
        _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(authBytes));
    }

    public async Task<(string ChargeId, string QrCodeUrl)> CreatePromptPayChargeAsync(decimal amount, string referenceId, string returnUrl = "")
    {
        try
        {
            var amountInSubunits = GatewayCharges.ToSatang(amount);

            // 1. Create Source via HTTP
            var sourceContent = new FormUrlEncodedContent(new[]
            {
                new KeyValuePair<string, string>("amount", amountInSubunits.ToString()),
                new KeyValuePair<string, string>("currency", "THB"),
                new KeyValuePair<string, string>("type", "promptpay")
            });

            var sourceRes = await _httpClient.PostAsync("https://api.omise.co/sources", sourceContent);
            sourceRes.EnsureSuccessStatusCode();
            var sourceJson = await sourceRes.Content.ReadAsStringAsync();
            var sourceData = JsonSerializer.Deserialize<JsonElement>(sourceJson);
            var sourceId = sourceData.GetProperty("id").GetString();

            if (string.IsNullOrEmpty(sourceId))
            {
                throw new Exception("Failed to get Source ID from Omise");
            }

            // 2. Create Charge via HTTP
            var chargeContent = new FormUrlEncodedContent(new[]
            {
                new KeyValuePair<string, string>("amount", amountInSubunits.ToString()),
                new KeyValuePair<string, string>("currency", "THB"),
                new KeyValuePair<string, string>("source", sourceId),
                new KeyValuePair<string, string>("return_uri", string.IsNullOrEmpty(returnUrl) ? _defaultReturnUri : returnUrl),
                new KeyValuePair<string, string>("metadata[DocumentId]", referenceId)
            });

            var chargeRes = await _httpClient.PostAsync("https://api.omise.co/charges", chargeContent);
            chargeRes.EnsureSuccessStatusCode();
            var chargeJson = await chargeRes.Content.ReadAsStringAsync();
            var chargeData = JsonSerializer.Deserialize<JsonElement>(chargeJson);
            var chargeId = chargeData.GetProperty("id").GetString();

            var qrCodeUrl = chargeData.GetProperty("source").GetProperty("scannable_code").GetProperty("image").GetProperty("download_uri").GetString();

            // A payment can only be matched through this id, so never show a QR code without it.
            if (!GatewayCharges.IsValidChargeId(chargeId))
                throw new InvalidOperationException("Omise returned no valid charge id");

            return (chargeId!, qrCodeUrl ?? string.Empty);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to create Omise PromptPay charge for Reference: {ReferenceId}", referenceId);
            throw;
        }
    }

    public async Task<PaymentChargeLookup> GetChargeAsync(string chargeId, CancellationToken ct = default)
    {
        // The id becomes part of the address, so anything that is not a charge id stops here.
        if (!GatewayCharges.IsValidChargeId(chargeId))
            return PaymentChargeLookup.NotFound;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(LookupTimeout);
        try
        {
            using var res = await _httpClient.GetAsync($"https://api.omise.co/charges/{chargeId}", timeout.Token);
            if (res.StatusCode == HttpStatusCode.NotFound)
                return PaymentChargeLookup.NotFound;

            // Anything else, such as a wrong key, a rate limit or an outage, can be fixed or will pass.
            if (res.StatusCode != HttpStatusCode.OK)
            {
                _logger.LogError("Omise answered {StatusCode} for charge {ChargeId}", (int)res.StatusCode, chargeId);
                return PaymentChargeLookup.Unavailable;
            }

            using var data = JsonDocument.Parse(await res.Content.ReadAsStringAsync(timeout.Token));
            var charge = ReadCharge(data.RootElement);
            if (charge is null || charge.Id != chargeId)
            {
                _logger.LogError("Omise gave an unexpected answer for charge {ChargeId}", chargeId);
                return PaymentChargeLookup.Unavailable;
            }

            return PaymentChargeLookup.Found(charge);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogError(ex, "Failed to read Omise charge: {ChargeId}", chargeId);
            return PaymentChargeLookup.Unavailable;
        }
    }

    /// <summary>Null unless every field the caller relies on is present and has the right type.</summary>
    private static PaymentCharge? ReadCharge(JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object ||
            Text(data, "id") is not { } id ||
            Text(data, "status") is not { } status ||
            Text(data, "currency") is not { } currency ||
            !data.TryGetProperty("paid", out var paid) || paid.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
            Number(data, "amount") is not { } amount)
        {
            return null;
        }

        // Newer API versions call it refunded_amount, older ones refunded.
        var refunded = Number(data, "refunded_amount") ?? Number(data, "refunded") ?? 0;
        return new PaymentCharge(id, status, paid.GetBoolean(), amount, currency, refunded);
    }

    private static string? Text(JsonElement data, string name) =>
        data.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static long? Number(JsonElement data, string name) =>
        data.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetInt64(out var number) ? number : null;
}
