using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using SenicBilling.API.Hubs;
using SenicBilling.Application.DTOs;
using SenicBilling.Application.Interfaces;
using SenicBilling.Application.Services;
using SenicBilling.Domain.Entities;
using SenicBilling.Domain.Enums;
using SenicBilling.Infrastructure.Data;
using SenicBilling.Infrastructure.Entitlements;
using SenicBilling.Infrastructure.Payments;
using System.Text.Json;

namespace SenicBilling.API.Controllers;

[ApiController]
[Route("api/[controller]")]
public class PaymentsController : ControllerBase
{
    private readonly SenicBillingDbContext _dbContext;
    private readonly IPaymentService _paymentService;
    private readonly IHubContext<SenicBillingHub> _hubContext;
    private readonly ILineNotifyService _lineNotifyService;
    private readonly ILogger<PaymentsController> _logger;

    public PaymentsController(
        SenicBillingDbContext dbContext,
        IPaymentService paymentService,
        IHubContext<SenicBillingHub> hubContext,
        ILineNotifyService lineNotifyService,
        ILogger<PaymentsController> logger)
    {
        _dbContext = dbContext;
        _paymentService = paymentService;
        _hubContext = hubContext;
        _lineNotifyService = lineNotifyService;
        _logger = logger;
    }

    [HttpPost("{documentId}/promptpay")]
    [AllowAnonymous]
    public async Task<IActionResult> CreatePromptPayCharge(Guid documentId)
    {
        var hasTenantClaim = Guid.TryParse(User.FindFirst("tenantId")?.Value, out var callerTenantId);

        var query = _dbContext.DocumentHeaders.AsQueryable();
        if (hasTenantClaim)
        {
            query = query.Where(d => d.TenantId == callerTenantId);
        }

        var document = await query.FirstOrDefaultAsync(d => d.Id == documentId);

        if (document == null)
            return NotFound("Document not found");

        var tenantId = document.TenantId;

        if (document.Status == DocumentStatus.Paid)
            return BadRequest("Document is already paid");

        if (document.Status == DocumentStatus.Cancelled)
            return BadRequest("Document is cancelled");

        if (document.Status == DocumentStatus.Draft)
            return BadRequest("Document is in draft status");

        if (document.DocumentType is DocumentType.Quotation or DocumentType.DeliveryNote or DocumentType.CreditNote)
            return BadRequest("Document type does not support online payment");

        // Before the gateway is called: the customer has already paid, so no new charge is created.
        if (await DocumentPayments.IsUnderReviewAsync(_dbContext, document, HttpContext?.RequestAborted ?? CancellationToken.None))
            return Conflict(new
            {
                success = false,
                code = DocumentPayments.UnderReviewCode,
                message = DocumentPayments.UnderReviewMessage
            });

        try
        {
            // Amount is GrandTotal
            var amount = document.GrandTotal;
            var reference = document.Id.ToString();

            var (chargeId, qrCodeUrl) = await _paymentService.CreatePromptPayChargeAsync(amount, reference);

            var transaction = new PaymentTransaction
            {
                TenantId = tenantId,
                DocumentId = documentId,
                Amount = amount,
                PaymentMethod = ChargeSettlementService.PromptPayMethod,
                GatewayReference = chargeId,
                QrCodeUrl = qrCodeUrl,
                Status = "pending"
            };

            _dbContext.PaymentTransactions.Add(transaction);
            await _dbContext.SaveChangesAsync();

            return Ok(new { chargeId, qrCodeUrl, amount });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error creating PromptPay charge for Document {DocumentId}", documentId);
            return StatusCode(500, "Payment gateway error");
        }
    }

    /// <summary>
    /// Switched off. The gateway does not say which document a payment link paid, so such a payment
    /// cannot be matched safely. Customers pay with PromptPay on the document's own page instead.
    /// </summary>
    [HttpPost("{documentId}/payment-link")]
    [AllowAnonymous]
    public IActionResult CreatePaymentLink(Guid documentId) =>
        StatusCode(StatusCodes.Status410Gone, new
        {
            success = false,
            code = "payment_link_unavailable",
            message = "ปิดการสร้างลิงก์ชำระเงินแล้ว กรุณาส่งหน้าเอกสารให้ลูกค้าชำระผ่าน PromptPay " +
                      "(Payment links are no longer available. Send the document page so the customer can pay with PromptPay.)"
        });

    [HttpGet("callback-status")]
    [AllowAnonymous]
    public async Task<IActionResult> GetCallbackStatus(
        [FromQuery] Guid? documentId = null,
        [FromQuery] string? reference = null,
        [FromQuery] string? chargeId = null)
    {
        Guid? targetDocId = documentId;
        if (!targetDocId.HasValue && Guid.TryParse(reference, out var parsedRef))
        {
            targetDocId = parsedRef;
        }

        if (!targetDocId.HasValue && !string.IsNullOrWhiteSpace(chargeId))
        {
            targetDocId = await _dbContext.PaymentTransactions
                .AsNoTracking()
                .Where(t => t.GatewayReference == chargeId)
                .OrderByDescending(t => t.CreatedAt)
                .Select(t => (Guid?)t.DocumentId)
                .FirstOrDefaultAsync();
        }

        if (!targetDocId.HasValue)
        {
            return NotFound(new { success = false, message = "Payment document reference not found" });
        }

        var hasTenantClaim = Guid.TryParse(User.FindFirst("tenantId")?.Value, out var callerTenantId);
        var query = _dbContext.DocumentHeaders.AsNoTracking().Where(d => d.Id == targetDocId.Value);
        if (hasTenantClaim)
        {
            query = query.Where(d => d.TenantId == callerTenantId);
        }

        var document = await query.FirstOrDefaultAsync();
        if (document == null)
        {
            return NotFound(new { success = false, message = "Document not found" });
        }

        var latestTx = await _dbContext.PaymentTransactions
            .AsNoTracking()
            .Where(t => t.DocumentId == document.Id && t.TenantId == document.TenantId)
            .OrderByDescending(t => t.CreatedAt)
            .FirstOrDefaultAsync();

        // The customer has paid, but the payment is being checked: say so, or they may pay again.
        var underReview = await DocumentPayments.IsUnderReviewAsync(
            _dbContext, document, HttpContext?.RequestAborted ?? CancellationToken.None);

        var isPaid = document.Status == DocumentStatus.Paid ||
                     (!underReview && string.Equals(latestTx?.Status, "successful", StringComparison.OrdinalIgnoreCase));

        // After Finance has decided, a payment row keeps the status "review" as its history.
        var paymentStatus = underReview
            ? ChargeSettlementService.TransactionUnderReview
            : latestTx is null || latestTx.Status == ChargeSettlementService.TransactionUnderReview
                ? isPaid ? ChargeSettlementService.TransactionSuccessful : "pending"
                : latestTx.Status;

        return Ok(new
        {
            success = true,
            documentId = document.Id,
            documentNumber = document.DocumentNumber,
            documentType = document.DocumentType.ToString(),
            status = document.Status.ToString(),
            isPaid,
            underReview,
            grandTotal = document.GrandTotal,
            paymentStatus,
            paidAt = latestTx?.PaidAt
        });
    }

    /// <summary>
    /// Called by Omise without a login. The body only says that a charge may have changed: the
    /// charge is read from Omise, and the document comes from the payment Billing stored when it
    /// created that charge.
    /// </summary>
    [HttpPost("webhook")]
    [AllowAnonymous]
    public async Task<IActionResult> OmiseWebhook([FromBody] JsonElement payload)
    {
        var chargeId = GatewayCharges.CompletedChargeId(payload);
        if (chargeId is null)
            return Ok(); // another event, or no usable charge id: nothing to do

        ChargeSettlementResult result;
        try
        {
            var settlement = new ChargeSettlementService(
                _dbContext,
                _paymentService,
                EntitlementService.Resolve(HttpContext?.RequestServices, _dbContext),
                _logger,
                HttpContext?.RequestServices?.GetService<IAccountingService>());
            result = await settlement.SettleDocumentAsync(
                chargeId, "OmiseWebhook", HttpContext?.RequestAborted ?? CancellationToken.None);
        }
        catch (Exception ex)
        {
            // Nothing was saved, so it is safe for Omise to send the event again.
            _logger.LogError(ex, "Error processing Omise webhook for charge {ChargeId}", chargeId);
            return StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        if (result.Outcome == ChargeSettlement.RetryLater)
            return StatusCode(StatusCodes.Status503ServiceUnavailable);

        if (result.Outcome == ChargeSettlement.Applied && result.DocumentId is { } documentId)
        {
            try
            {
                await NotifyPaidAsync(documentId);
            }
            catch (Exception ex)
            {
                // The payment is already saved. A failed notification must not undo that answer.
                _logger.LogError(ex, "Error sending the payment notification for document {DocumentId}", documentId);
            }
        }

        return Ok();
    }

    private async Task NotifyPaidAsync(Guid documentId)
    {
        var document = await _dbContext.DocumentHeaders.AsNoTracking().FirstAsync(d => d.Id == documentId);

        // Notify Frontend Real-time via SignalR
        await _hubContext.Clients.Group($"Tenant_{document.TenantId}")
            .SendAsync("PaymentReceived", new { documentId = document.Id, amount = document.GrandTotal });

        await _hubContext.Clients.Group($"Tenant_{document.TenantId}")
            .SendAsync("NotificationReceived", new NotificationFeedItemDto(
                Id: $"paid-{document.Id}",
                Title: $"รับชำระเงินสำเร็จ {document.DocumentNumber}",
                Detail: $"{document.CustomerName ?? "ลูกค้าทั่วไป"} • ฿{document.GrandTotal:N2}",
                TimeLabel: "เมื่อสักครู่",
                OccurredAt: DateTime.UtcNow,
                Tone: "success",
                Route: $"/documents/{document.DocumentType.ToString().ToLowerInvariant()}"
            ));

        // Notify via LINE (Messaging API or Notify) if configured for this Tenant
        var tenant = await _dbContext.Tenants
            .AsNoTracking()
            .FirstOrDefaultAsync(t => t.Id == document.TenantId);
        if (tenant != null && tenant.HasAnyLineChannel())
        {
            _ = _lineNotifyService.NotifyTenantAsync(
                tenant,
                $"\nรับชำระเงินสำเร็จ!\nเลขที่เอกสาร: {document.DocumentNumber}\nลูกค้า: {document.CustomerName}\nยอดชำระ: {document.GrandTotal:N2} บาท");
        }
    }
}
