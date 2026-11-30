using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using SenicBilling.API.Extensions;
using SenicBilling.Application.Interfaces;
using SenicBilling.Application.Services;
using SenicBilling.Domain.Entities;
using SenicBilling.Domain.Enums;
using SenicBilling.Infrastructure.Data;
using SenicBilling.Infrastructure.Entitlements;
using SenicBilling.Infrastructure.Payments;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SenicBilling.API.Controllers;

/// <summary>A null limit means unlimited. It is always in the answer, so it cannot be mistaken for "not known".</summary>
public sealed record SubscriptionUsageDto(
    int CurrentMonthDocuments,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] int? MaxDocumentsPerMonth,
    int CurrentUsers,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] int? MaxUsers);

/// <summary>The platform's entitlement, as the tenant's users see it.</summary>
/// <param name="Exists">False when the platform has not sent one. The tenant may not work then.</param>
/// <param name="Status">Trial, Active, PastDue, Suspended, Cancelled or Expired; null without an entitlement.</param>
/// <param name="BlockedReason">Why the tenant may not work (see <see cref="EntitlementState"/>); null when it may.</param>
/// <param name="ValidUntil">The end of the paid or trial period.</param>
/// <param name="BlockAfter">The tenant stops working after this moment, whatever the status says.</param>
public sealed record SubscriptionEntitlementDto(
    bool Exists,
    bool MayWork,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? PlanName,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Status,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? BlockedReason,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] DateTime? ValidUntil,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] DateTime? BlockAfter)
{
    public static SubscriptionEntitlementDto From(EntitlementState state) => new(
        state.BlockedReason != EntitlementState.ReasonMissing,
        state.Access.MayWork,
        string.IsNullOrWhiteSpace(state.Access.PlanName) ? null : state.Access.PlanName,
        state.Status,
        state.BlockedReason,
        state.ValidUntil,
        state.BlockAfter);
}

public class CheckoutRequest
{
    public Guid PlanId { get; set; }
    public string BillingCycle { get; set; } = "Monthly";

    /// <summary>
    /// promptpay or bank_transfer for a paid plan. A free plan takes no payment and accepts any of
    /// the known values. "card" is also what clients send for free plans, so it stays the default.
    /// </summary>
    public string PaymentMethod { get; set; } = "card";
}

[ApiController]
[Route("api/subscriptions")]
public class TenantSubscriptionController : ControllerBase
{
    private readonly SenicBillingDbContext _dbContext;
    private readonly IPaymentService _paymentService;
    private readonly ILogger<TenantSubscriptionController> _logger;

    private IEntitlementService Entitlements =>
        EntitlementService.Resolve(HttpContext?.RequestServices, _dbContext);

    private ChargeSettlementService Settlement =>
        new(_dbContext, _paymentService, Entitlements, _logger);

    public TenantSubscriptionController(
        SenicBillingDbContext dbContext,
        IPaymentService paymentService,
        ILogger<TenantSubscriptionController> logger)
    {
        _dbContext = dbContext;
        _paymentService = paymentService;
        _logger = logger;
    }

    [HttpGet("plans")]
    [Authorize]
    public async Task<IActionResult> GetAvailablePlans(CancellationToken ct)
    {
        // These plans and prices are not what the tenant has or can buy any more.
        if (User.TryGetTenantId(out var tenantId) && Entitlements.IsManagedByPlatform(tenantId))
            return Ok(new
            {
                success = true,
                managedByPlatform = true,
                manageUrl = PlatformOptions.ManageLink,
                data = Array.Empty<SubscriptionPlan>()
            });

        var plans = await _dbContext.SubscriptionPlans
            .Where(p => p.IsActive)
            .OrderBy(p => p.MonthlyPrice)
            .ToListAsync(ct);

        return Ok(new { success = true, data = plans });
    }

    [HttpGet("current")]
    [Authorize]
    public async Task<IActionResult> GetCurrentSubscription(CancellationToken ct)
    {
        if (!User.TryGetTenantId(out var tenantId))
            return Unauthorized();

        var tenant = await _dbContext.Tenants
            .Include(t => t.CurrentPlan)
            .FirstOrDefaultAsync(t => t.Id == tenantId, ct);

        if (tenant == null) return NotFound("Tenant not found");

        // Counted exactly as the limits count them.
        var currentMonthDocuments = await Entitlements.CountDocumentsThisMonthAsync(tenantId, ct);
        var currentUsers = await Entitlements.CountActiveUsersAsync(tenantId, ct);

        if (Entitlements.IsManagedByPlatform(tenantId))
        {
            // Only the entitlement counts. Nothing here comes from the tenant's own plan fields.
            var state = await Entitlements.GetStateAsync(tenantId, ct);
            return Ok(new
            {
                success = true,
                data = new
                {
                    tenantId = tenant.Id,
                    companyName = tenant.CompanyName,
                    managedByPlatform = true,
                    manageUrl = PlatformOptions.ManageLink,
                    entitlement = SubscriptionEntitlementDto.From(state),
                    subscriptionStatus = state.Status,
                    subscriptionValidUntil = state.ValidUntil,
                    usage = new SubscriptionUsageDto(
                        currentMonthDocuments, state.Access.MaxDocumentsPerMonth, currentUsers, state.Access.MaxUsers),
                    availablePlans = Array.Empty<SubscriptionPlan>()
                }
            });
        }

        var availablePlans = await _dbContext.SubscriptionPlans
            .Where(p => p.IsActive)
            .OrderBy(p => p.MonthlyPrice)
            .ToListAsync(ct);

        return Ok(new
        {
            success = true,
            data = new
            {
                tenantId = tenant.Id,
                companyName = tenant.CompanyName,
                subscriptionStatus = tenant.SubscriptionStatus,
                subscriptionValidUntil = tenant.SubscriptionValidUntil,
                currentPlan = tenant.CurrentPlan != null
                    ? new
                    {
                        tenant.CurrentPlan.Id,
                        tenant.CurrentPlan.Name,
                        tenant.CurrentPlan.MonthlyPrice,
                        tenant.CurrentPlan.YearlyPrice,
                        tenant.CurrentPlan.MaxUsers,
                        tenant.CurrentPlan.MaxDocumentsPerMonth,
                        tenant.CurrentPlan.Features
                    }
                    : null,
                // A tenant without a plan has no limits.
                usage = new SubscriptionUsageDto(
                    currentMonthDocuments, tenant.CurrentPlan?.MaxDocumentsPerMonth,
                    currentUsers, tenant.CurrentPlan?.MaxUsers),
                availablePlans
            }
        });
    }

    [HttpPost("checkout")]
    [Authorize(Roles = "Admin,SystemAdmin,SuperAdmin")]
    public async Task<IActionResult> Checkout([FromBody] CheckoutRequest req, CancellationToken ct)
    {
        if (!User.TryGetTenantId(out var tenantId))
            return Unauthorized();

        // A plan bought here would change nothing for this tenant. Refused before anything is
        // charged or saved, whatever the plan costs and however it would be paid.
        if (Entitlements.IsManagedByPlatform(tenantId))
            return StatusCode(StatusCodes.Status403Forbidden, new
            {
                success = false,
                code = EntitlementMessages.ManagedByPlatformCode,
                message = EntitlementMessages.PlanManagedByPlatform,
                manageUrl = PlatformOptions.ManageLink
            });

        var tenant = await _dbContext.Tenants.FirstOrDefaultAsync(t => t.Id == tenantId, ct);
        if (tenant == null) return NotFound("Tenant not found");

        // No checkout, not even for a free plan, may start for (or lift) a suspended or inactive tenant.
        if (await SubscriptionBilling.IsBlockedAsync(Entitlements, tenant, ct))
            return TenantBlocked();

        var plan = await _dbContext.SubscriptionPlans.FirstOrDefaultAsync(p => p.Id == req.PlanId, ct);
        if (plan == null) return NotFound("Plan not found");
        if (!plan.IsActive)
        {
            return BadRequest(new { success = false, message = "แพ็กเกจนี้ไม่เปิดใช้งานแล้ว" });
        }

        if (plan.MaxUsers > 0)
        {
            var activeUsers = await _dbContext.AppUsers.CountAsync(u => u.TenantId == tenantId && u.IsActive, ct);
            if (activeUsers > plan.MaxUsers)
            {
                return BadRequest(new
                {
                    success = false,
                    message = $"ไม่สามารถเปลี่ยนเป็นแพ็กเกจ {plan.Name} ได้เนื่องจากมีผู้ใช้งานที่เปิดอยู่ ({activeUsers} บัญชี) เกินโควต้าของแพ็กเกจ ({plan.MaxUsers} บัญชี)"
                });
            }
        }

        try
        {
            var now = DateTime.UtcNow;
            var isYearly = string.Equals(req.BillingCycle, "Yearly", StringComparison.OrdinalIgnoreCase);
            var billingCycle = isYearly ? "Yearly" : "Monthly";
            var extensionMonths = isYearly ? 12 : 1;
            var chargeAmount = isYearly && plan.YearlyPrice > 0m ? plan.YearlyPrice : plan.MonthlyPrice;
            var paymentMethod = string.IsNullOrWhiteSpace(req.PaymentMethod)
                ? "card"
                : req.PaymentMethod.Trim().ToLowerInvariant();

            if (paymentMethod is not ("card" or "promptpay" or "bank_transfer"))
            {
                return BadRequest(new { success = false, message = "ช่องทางชำระเงินไม่ถูกต้อง (รองรับ promptpay, bank_transfer)" });
            }

            var startDate = now;
            var endDate = now.AddMonths(extensionMonths);
            var username = User.FindFirst(ClaimTypes.Name)?.Value ?? User.Identity?.Name ?? "Admin";

            // 1) Free plans (amount <= 0) activate immediately without payment gateway
            if (chargeAmount <= 0m)
            {
                var freeChargeId = "FREE_" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
                var subscription = new TenantSubscription
                {
                    Id = Guid.NewGuid(),
                    TenantId = tenant.Id,
                    PlanId = plan.Id,
                    BillingCycle = billingCycle,
                    StartDate = startDate,
                    EndDate = endDate,
                    Status = "Active",
                    PaymentMethod = "free",
                    OmiseChargeId = freeChargeId,
                    CreatedAt = now
                };

                // Lock and read the tenant again: it may have been suspended since the check above.
                _dbContext.ChangeTracker.Clear();
                await using var transaction = await SubscriptionBilling.BeginAsync(_dbContext, ct);
                await SubscriptionBilling.LockTenantAsync(_dbContext, tenantId, ct);
                tenant = await _dbContext.Tenants.FirstAsync(t => t.Id == tenantId, ct);
                if (await SubscriptionBilling.IsBlockedAsync(Entitlements, tenant, ct))
                    return TenantBlocked();

                _dbContext.TenantSubscriptions.Add(subscription);
                var oldPlanId = tenant.CurrentPlanId;
                SubscriptionBilling.ApplyPlan(tenant, subscription, SubscriptionBilling.Active, now);

                _dbContext.AuditLogs.Add(new AuditLog
                {
                    Id = Guid.NewGuid(),
                    TenantId = tenant.Id,
                    Username = username,
                    Action = "CheckoutSubscriptionPlan",
                    EntityName = "TenantSubscription",
                    EntityId = subscription.Id.ToString(),
                    OldValues = JsonSerializer.Serialize(new { PlanId = oldPlanId }),
                    NewValues = JsonSerializer.Serialize(new { PlanId = plan.Id, PlanName = plan.Name, BillingCycle = billingCycle, ChargeId = freeChargeId }),
                    Timestamp = now
                });

                await _dbContext.SaveChangesAsync(ct);
                if (transaction is not null)
                    await transaction.CommitAsync(ct);

                return Ok(new
                {
                    success = true,
                    requiresPayment = false,
                    status = "Active",
                    subscriptionId = subscription.Id,
                    chargeId = freeChargeId,
                    planName = plan.Name,
                    billingCycle,
                    amount = 0m,
                    validUntil = tenant.SubscriptionValidUntil
                });
            }

            // Card payment is switched off until it can be confirmed safely. This is before any
            // call to the payment gateway, so no card is ever charged.
            if (paymentMethod == "card")
            {
                return BadRequest(new
                {
                    success = false,
                    code = "card_payment_unavailable",
                    message = "ขณะนี้ยังไม่รองรับการชำระด้วยบัตร กรุณาเลือก PromptPay หรือโอนเงิน " +
                              "(Card payment is not available. Please use PromptPay or bank transfer.)"
                });
            }

            // 2) Paid plans: PromptPay QR checkout (Pending until Omise webhook / verification)
            if (paymentMethod == "promptpay")
            {
                var subscriptionId = Guid.NewGuid();
                var (chargeId, qrCodeUrl) = await _paymentService.CreatePromptPayChargeAsync(
                    chargeAmount,
                    $"SUB:{tenant.Id}:{subscriptionId}");

                var subscription = new TenantSubscription
                {
                    Id = subscriptionId,
                    TenantId = tenant.Id,
                    PlanId = plan.Id,
                    BillingCycle = billingCycle,
                    StartDate = startDate,
                    EndDate = endDate,
                    Status = "Pending",
                    PaymentMethod = "promptpay",
                    OmiseChargeId = chargeId,
                    ChargedAmountSatang = GatewayCharges.ToSatang(chargeAmount),
                    CreatedAt = now
                };

                _dbContext.TenantSubscriptions.Add(subscription);
                _dbContext.AuditLogs.Add(new AuditLog
                {
                    Id = Guid.NewGuid(),
                    TenantId = tenant.Id,
                    Username = username,
                    Action = "InitiateSubscriptionPromptPay",
                    EntityName = "TenantSubscription",
                    EntityId = subscription.Id.ToString(),
                    NewValues = JsonSerializer.Serialize(new { PlanId = plan.Id, PlanName = plan.Name, BillingCycle = billingCycle, Amount = chargeAmount, ChargeId = chargeId }),
                    Timestamp = now
                });

                await _dbContext.SaveChangesAsync(ct);

                return Ok(new
                {
                    success = true,
                    requiresPayment = true,
                    paymentMethod = "promptpay",
                    status = "Pending",
                    subscriptionId = subscription.Id,
                    chargeId,
                    qrCodeUrl,
                    amount = chargeAmount,
                    billingCycle,
                    planName = plan.Name
                });
            }

            // 3) Paid plans: Bank transfer invoice request (Pending until Super Admin marks paid)
            {
                var subscriptionId = Guid.NewGuid();
                var bankRef = "BANK-" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();

                var subscription = new TenantSubscription
                {
                    Id = subscriptionId,
                    TenantId = tenant.Id,
                    PlanId = plan.Id,
                    BillingCycle = billingCycle,
                    StartDate = startDate,
                    EndDate = endDate,
                    Status = "Pending",
                    PaymentMethod = "bank_transfer",
                    OmiseChargeId = bankRef,
                    CreatedAt = now
                };

                _dbContext.TenantSubscriptions.Add(subscription);
                _dbContext.AuditLogs.Add(new AuditLog
                {
                    Id = Guid.NewGuid(),
                    TenantId = tenant.Id,
                    Username = username,
                    Action = "RequestSubscriptionBankTransfer",
                    EntityName = "TenantSubscription",
                    EntityId = subscription.Id.ToString(),
                    NewValues = JsonSerializer.Serialize(new { PlanId = plan.Id, PlanName = plan.Name, BillingCycle = billingCycle, Amount = chargeAmount, Reference = bankRef }),
                    Timestamp = now
                });

                await _dbContext.SaveChangesAsync(ct);

                return Ok(new
                {
                    success = true,
                    requiresPayment = true,
                    paymentMethod = "bank_transfer",
                    status = "Pending",
                    subscriptionId = subscription.Id,
                    chargeId = bankRef,
                    amount = chargeAmount,
                    billingCycle,
                    planName = plan.Name
                });
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to process checkout for Tenant {TenantId}", tenantId);
            return StatusCode(500, new { success = false, message = "Payment processing failed" });
        }
    }

    private ObjectResult TenantBlocked() =>
        StatusCode(StatusCodes.Status403Forbidden,
            new { success = false, code = "tenant_blocked", message = EntitlementMessages.TenantSuspended });

    [HttpGet("status/{subscriptionId:guid}")]
    public async Task<IActionResult> GetCheckoutStatus(Guid subscriptionId, CancellationToken ct)
    {
        if (!User.TryGetTenantId(out var tenantId))
            return Unauthorized();

        var sub = await FindSubscriptionAsync(subscriptionId, tenantId, ct);
        if (sub is null)
            return NotFound(new { success = false, message = "ไม่พบรายการสมัครแพ็กเกจ" });

        if (string.Equals(sub.Status, SubscriptionBilling.Pending, StringComparison.OrdinalIgnoreCase) &&
            GatewayCharges.IsValidChargeId(sub.OmiseChargeId))
        {
            // Same code as the webhook, so both together still apply the charge once.
            await Settlement.SettleSubscriptionAsync(sub.OmiseChargeId, "OmiseStatusPoll", ct);
            sub = await FindSubscriptionAsync(subscriptionId, tenantId, ct) ?? sub;
        }

        var isCompleted = sub.Status is SubscriptionBilling.Active or SubscriptionBilling.Paid;
        var underReview = !isCompleted && sub.OmiseChargeId is not null &&
            await _dbContext.GatewayChargeRecords.AsNoTracking().AnyAsync(
                r => r.ChargeId == sub.OmiseChargeId && r.Outcome == GatewayChargeRecord.OutcomeNeedsReview, ct);

        return Ok(new
        {
            success = true,
            status = sub.Status,
            isPaid = isCompleted,
            // The payment was received but Finance must check it: the customer must not pay again.
            underReview,
            subscriptionId = sub.Id,
            planId = sub.PlanId,
            planName = sub.Plan?.Name,
            billingCycle = sub.BillingCycle,
            validUntil = Entitlements.IsManagedByPlatform(tenantId)
                ? (await Entitlements.GetStateAsync(tenantId, ct)).ValidUntil
                : sub.Tenant?.SubscriptionValidUntil
        });
    }

    private PlatformIntegrationOptions PlatformOptions =>
        HttpContext?.RequestServices?.GetService<IOptions<PlatformIntegrationOptions>>()?.Value ?? new PlatformIntegrationOptions();

    private Task<TenantSubscription?> FindSubscriptionAsync(Guid subscriptionId, Guid tenantId, CancellationToken ct) =>
        _dbContext.TenantSubscriptions
            .AsNoTracking()
            .Include(s => s.Tenant)
            .Include(s => s.Plan)
            .FirstOrDefaultAsync(s => s.Id == subscriptionId && s.TenantId == tenantId, ct);

    /// <summary>
    /// Called by Omise without a login. The body only says that a charge may have changed: the
    /// charge is read from Omise, and the subscription is the one Billing created that charge for.
    /// </summary>
    [HttpPost("webhook/omise")]
    [AllowAnonymous]
    public async Task<IActionResult> OmiseWebhook([FromBody] JsonElement payload, CancellationToken ct = default)
    {
        var chargeId = GatewayCharges.CompletedChargeId(payload);
        if (chargeId is null)
            return Ok(new { received = true }); // another event, or no usable charge id: nothing to do

        try
        {
            var result = await Settlement.SettleSubscriptionAsync(chargeId, "OmiseWebhook", ct);
            _logger.LogInformation(
                "Omise subscription webhook for charge {ChargeId}: {Outcome}", chargeId, result.Outcome);

            return result.Outcome == ChargeSettlement.RetryLater
                ? StatusCode(StatusCodes.Status503ServiceUnavailable, new { received = false })
                : Ok(new { received = true });
        }
        catch (Exception ex)
        {
            // Nothing was saved, so it is safe for Omise to send the event again.
            _logger.LogError(ex, "Error processing Omise subscription webhook for charge {ChargeId}", chargeId);
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { received = false });
        }
    }
}
