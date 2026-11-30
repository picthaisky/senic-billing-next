using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using SenicBilling.API.Services;
using SenicBilling.Application.Interfaces;
using SenicBilling.Domain.Entities;
using SenicBilling.Infrastructure.Auth;
using SenicBilling.Infrastructure.Data;
using SenicBilling.Infrastructure.Entitlements;

namespace SenicBilling.API.PlatformIntegration;

/// <summary>
/// The integration API senic-tenants-platform calls (contracts/product-integration.v1.yaml).
/// Access is decided by <see cref="PlatformAccessMiddleware"/> (internal port, address
/// allow-list, service key), not by a user login, hence [AllowAnonymous].
/// The platform-owner tenant is never visible here.
/// The announcement operations are in PlatformIntegrationController.Announcements.cs, the
/// legacy import (listLegacyPlans, TenantState.legacy) in PlatformIntegrationController.Legacy.cs.
/// </summary>
[Route("internal/platform/v1")]
[AllowAnonymous]
[PlatformAuthorized]
[ApiExplorerSettings(IgnoreApi = true)]
public partial class PlatformIntegrationController(
    SenicBillingDbContext dbContext,
    JwtTokenService jwtTokenService,
    IEntitlementService entitlements,
    IOptions<PlatformIntegrationOptions> options,
    IConfiguration configuration,
    IAccountingService? accountingService = null) : ControllerBase
{
    public const string ProductCode = "billing";
    public const string ContractVersion = "1.0";

    private const int TaxIdMaxLength = 13; // Tenant.TaxId column (Thai tax id); the contract allows 20.

    // ── capabilities ────────────────────────────────────────────────────────

    [HttpGet("capabilities")]
    public IActionResult GetCapabilities() => Ok(new CapabilitiesDto(
        Product: ProductCode,
        ContractVersion: ContractVersion,
        OwnerLoginField: "username",
        LimitKeys:
        [
            new KeyLabelDto(EntitlementService.LimitMaxUsers, "Users"),
            new KeyLabelDto(EntitlementService.LimitMaxDocumentsPerMonth, "Documents per month")
        ],
        // SubscriptionPlan.Features is only shown as text on the pricing cards; no code path
        // gates on it, so there is nothing this product could enforce.
        FeatureKeys: [],
        SupportsImpersonation: true,
        // Usernames are unique across the whole product and sign in on their own.
        OwnerLoginScope: "global",
        // Tenants.TaxId is unique: the tax id is printed as the seller's on tax documents.
        OneTenantPerTaxId: true,
        // Shown as banners to tenant users; the product's own announcements are kept apart.
        SupportsAnnouncements: true,
        // GET /legacy/plans and TenantState.legacy (PlatformIntegrationController.Legacy.cs).
        SupportsLegacyImport: true,
        // An owner who forgot the password uses the reset link by e-mail, as every user does.
        SupportsOwnerRecovery: false));

    // ── tenants ─────────────────────────────────────────────────────────────

    [HttpGet("tenants")]
    public async Task<IActionResult> ListTenants(
        [FromQuery] int page = 1, [FromQuery] int pageSize = 50, CancellationToken ct = default)
    {
        if (page < 1) page = 1;
        pageSize = Math.Clamp(pageSize, 1, 200);

        var query = dbContext.Tenants.AsNoTracking().Where(t => t.Id != PlatformTenant.OwnerTenantId);
        var total = await query.CountAsync(ct);
        var tenants = await query
            .OrderBy(t => t.CreatedAt).ThenBy(t => t.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(ct);

        var ids = tenants.Select(t => t.Id).ToList();
        var snapshots = await dbContext.TenantEntitlements.AsNoTracking()
            .Where(e => ids.Contains(e.TenantId))
            .ToDictionaryAsync(e => e.TenantId, ct);
        var legacy = await LegacySubscriptionsAsync(tenants, ct);

        var items = tenants.Select(t => ToState(t, snapshots.GetValueOrDefault(t.Id), legacy[t.Id])).ToList();
        return Ok(new TenantPageDto(items, total, page, pageSize));
    }

    [HttpGet("tenants/{tenantId:guid}")]
    public async Task<IActionResult> GetTenant([FromRoute] Guid tenantId, CancellationToken ct)
    {
        var tenant = await FindTenantAsync(tenantId, tracking: false, ct);
        if (tenant is null) return TenantNotFound();

        return Ok(await ToStateAsync(tenant, ct));
    }

    [HttpPut("tenants/{tenantId:guid}")]
    public async Task<IActionResult> UpsertTenant(
        [FromRoute] Guid tenantId, [FromBody] TenantUpsertDto? body, CancellationToken ct)
    {
        if (tenantId == PlatformTenant.OwnerTenantId) return TenantNotFound();
        if (body is null || !ModelState.IsValid) return InvalidBody();
        if (tenantId == Guid.Empty) return Invalid("tenantId must not be the empty UUID.");

        var name = Clean(body.Name);
        var taxId = NormalizeTaxId(body.TaxId);
        var email = Clean(body.Email);
        var phone = Clean(body.Phone);
        var address = Clean(body.Address);

        if (name is null) return Invalid("name is required.");
        if (name.Length > 200) return Invalid("name must be at most 200 characters.");
        if (taxId?.Length > TaxIdMaxLength)
            return Invalid($"taxId must be at most {TaxIdMaxLength} characters in this product (spaces and dashes are not counted).");
        if (email?.Length > 200) return Invalid("email must be at most 200 characters.");
        if (phone?.Length > 50) return Invalid("phone must be at most 50 characters.");
        if (address?.Length > 500) return Invalid("address must be at most 500 characters.");

        var existing = await dbContext.Tenants.FirstOrDefaultAsync(t => t.Id == tenantId, ct);
        if (existing is not null)
            return await UpdateProfileAsync(existing, name, taxId, email, phone, address, ct);

        // ── creation: owner is required ──
        var owner = body.Owner;
        if (owner is null)
            return ProblemResult(400, "owner_required", "owner is required when the tenant does not exist yet.");

        var username = Clean(owner.Username);
        var displayName = Clean(owner.DisplayName);
        var ownerEmail = Clean(owner.Email);
        var password = owner.Password ?? string.Empty;

        if (username is null) return Invalid("owner.username is required: this product's users log in with a username.");
        if (username.Length is < 3 or > 100) return Invalid("owner.username must be 3 to 100 characters.");
        if (displayName is null) return Invalid("owner.displayName is required.");
        if (displayName.Length > 200) return Invalid("owner.displayName must be at most 200 characters.");
        if (ownerEmail?.Length > 200) return Invalid("owner.email must be at most 200 characters.");
        if (password.Length is < 8 or > 200) return Invalid("owner.password must be 8 to 200 characters.");

        // Tenants.TaxId is unique in this product: answer the conflict instead of failing on the index.
        if (await TaxIdTakenAsync(taxId, tenantId, ct)) return TaxIdTaken();

        TenantOnboardingHelper.ProvisionResult result;
        try
        {
            // One transaction for the tenant, its defaults, its owner and its chart of accounts. It
            // also holds the owner's user name until the owner is saved, as every other route does.
            await using var transaction = dbContext.Database.IsRelational()
                ? await dbContext.Database.BeginTransactionAsync(ct)
                : null;

            result = await TenantOnboardingHelper.ProvisionTenantAsync(
                dbContext,
                accountingService,
                name,
                taxId,
                email,
                phone,
                address,
                branchName: null,
                adminUsername: username,
                adminPassword: password,
                adminDisplayName: displayName,
                planId: null,
                auditActor: AuditUsername,
                auditAction: "PlatformCreateTenant",
                auditTenantId: null,
                ct: ct,
                tenantId: tenantId,
                adminEmail: ownerEmail,
                // Its plan is the platform's entitlement. The legacy block then says "no-plan".
                assignDefaultPlan: false);

            if (result.Success && transaction is not null)
                await transaction.CommitAsync(ct);
        }
        catch (DbUpdateException)
        {
            // Two identical calls raced and the other one created the tenant: answer as the repeat.
            dbContext.ChangeTracker.Clear();
            var created = await dbContext.Tenants.FirstOrDefaultAsync(t => t.Id == tenantId, ct);
            if (created is not null)
                return await UpdateProfileAsync(created, name, taxId, email, phone, address, ct);

            // Another tenant took the same tax id between the check and the insert.
            if (await TaxIdTakenAsync(taxId, tenantId, ct)) return TaxIdTaken();
            throw;
        }

        if (!result.Success || result.Tenant is null)
        {
            dbContext.ChangeTracker.Clear();

            // Two identical calls raced: this one waited for the user name that the other one has
            // just given to this tenant's owner. Answer as the repeat.
            var created = await dbContext.Tenants.FirstOrDefaultAsync(t => t.Id == tenantId, ct);
            if (created is not null)
                return await UpdateProfileAsync(created, name, taxId, email, phone, address, ct);

            return result.ErrorCode == TenantOnboardingHelper.ErrorUsernameTaken
                ? ProblemResult(409, "owner_login_taken", $"The owner login \"{username}\" is already used by another tenant.")
                : Invalid(result.Message);
        }

        var legacy = (await LegacySubscriptionsAsync([result.Tenant], ct))[result.Tenant.Id];
        return StatusCode(StatusCodes.Status201Created, ToState(result.Tenant, null, legacy));
    }

    // ── entitlement ─────────────────────────────────────────────────────────

    [HttpPut("tenants/{tenantId:guid}/entitlement")]
    public async Task<IActionResult> PutEntitlement(
        [FromRoute] Guid tenantId, [FromBody] EntitlementDto? body, CancellationToken ct)
    {
        if (body is null || !ModelState.IsValid) return InvalidBody();

        if (body.Version is not >= 1) return Invalid("version is required and must be at least 1.");
        if (!EntitlementService.IsKnownStatus(body.Status))
            return Invalid("status must be one of Trial, Active, PastDue, Suspended, Cancelled, Expired.");
        if (string.IsNullOrWhiteSpace(body.PlanCode) || body.PlanCode.Length > 50)
            return Invalid("planCode is required and must be at most 50 characters.");
        if (string.IsNullOrWhiteSpace(body.PlanName) || body.PlanName.Length > 200)
            return Invalid("planName is required and must be at most 200 characters.");
        if (body.Limits is null) return Invalid("limits is required (use {} for none).");
        if (body.Features is null || body.Features.Any(f => f is null)) return Invalid("features is required (use [] for none).");
        if (body.IssuedAt is null) return Invalid("issuedAt is required.");

        if (await FindTenantAsync(tenantId, tracking: false, ct) is null) return TenantNotFound();

        for (var attempt = 1; ; attempt++)
        {
            var stored = await dbContext.TenantEntitlements.FirstOrDefaultAsync(e => e.TenantId == tenantId, ct);

            // The highest version wins: an older or repeated version changes nothing.
            if (stored is not null && body.Version.Value <= stored.Version)
                return Ok(ToDto(stored));

            var before = stored is null
                ? null
                : JsonSerializer.Serialize(new { version = stored.Version, status = stored.Status, planCode = stored.PlanCode });

            if (stored is null)
            {
                stored = new TenantEntitlement { TenantId = tenantId };
                dbContext.TenantEntitlements.Add(stored);
            }

            stored.Version = body.Version.Value;
            stored.Status = body.Status!;
            stored.PlanCode = body.PlanCode;
            stored.PlanName = body.PlanName;
            stored.ValidUntil = ToUtc(body.ValidUntil);
            stored.BlockAfter = ToUtc(body.BlockAfter);
            stored.LimitsJson = JsonSerializer.Serialize(body.Limits);
            stored.FeaturesJson = JsonSerializer.Serialize(body.Features);
            stored.IssuedAt = ToUtc(body.IssuedAt)!.Value;
            stored.ReceivedAt = DateTime.UtcNow;

            AddAudit(tenantId, "PlatformSetEntitlement", "TenantEntitlement", before, new
            {
                version = stored.Version,
                status = stored.Status,
                planCode = stored.PlanCode,
                validUntil = stored.ValidUntil,
                blockAfter = stored.BlockAfter,
                limits = body.Limits,
                features = body.Features,
                correlationId = CorrelationId
            });

            try
            {
                await dbContext.SaveChangesAsync(ct);
                return Ok(ToDto(stored));
            }
            catch (DbUpdateException) when (attempt < 3)
            {
                // Another push for the same tenant got in first: look again and re-apply the version rule.
                dbContext.ChangeTracker.Clear();
            }
        }
    }

    // ── usage ───────────────────────────────────────────────────────────────

    [HttpGet("tenants/{tenantId:guid}/usage")]
    public async Task<IActionResult> GetUsage([FromRoute] Guid tenantId, CancellationToken ct)
    {
        if (await FindTenantAsync(tenantId, tracking: false, ct) is null) return TenantNotFound();

        var metrics = new Dictionary<string, long>
        {
            [EntitlementService.LimitMaxUsers] = await entitlements.CountActiveUsersAsync(tenantId, ct),
            [EntitlementService.LimitMaxDocumentsPerMonth] = await entitlements.CountDocumentsThisMonthAsync(tenantId, ct)
        };

        return Ok(new UsageDto(DateTime.UtcNow, metrics));
    }

    // ── impersonation ───────────────────────────────────────────────────────

    [HttpPost("tenants/{tenantId:guid}/impersonation")]
    public async Task<IActionResult> CreateImpersonation(
        [FromRoute] Guid tenantId, [FromBody] ImpersonationRequestDto? body, CancellationToken ct)
    {
        if (body is null || !ModelState.IsValid) return InvalidBody();

        var actor = Clean(body.Actor);
        var reason = Clean(body.Reason);
        if (actor is null || actor.Length > 200) return Invalid("actor is required and must be at most 200 characters.");
        if (reason is null || reason.Length > 500) return Invalid("reason is required and must be at most 500 characters.");

        var tenant = await FindTenantAsync(tenantId, tracking: false, ct);
        if (tenant is null) return TenantNotFound();

        var lifetime = UserSessions.ShortSupportLifetime(options.Value);
        var issued = await TenantImpersonationHelper.IssueAsync(
            dbContext,
            jwtTokenService,
            tenant,
            operatorName: Truncate($"platform:{actor}", 100),
            reason: reason,
            lifetime: lifetime,
            correlationId: CorrelationId,
            ct: ct);

        if (issued is null)
            return ProblemResult(404, "no_active_user", "The tenant has no active user to sign in as.");

        var frontendUrl = (configuration["App:FrontendBaseUrl"] ?? "http://localhost:5173").Trim().TrimEnd('/');
        var loginUrl = $"{frontendUrl}/login#impersonate={Uri.EscapeDataString(issued.Token)}";
        return Ok(new ImpersonationResultDto(loginUrl, issued.ExpiresAt));
    }

    // ── helpers ─────────────────────────────────────────────────────────────

    private string Actor =>
        HttpContext?.Items[PlatformAccessMiddleware.ActorItemKey] as string ?? "system";

    private string? CorrelationId =>
        HttpContext?.Items[PlatformAccessMiddleware.CorrelationItemKey] as string;

    /// <summary>AuditLog.Username is 100 characters; the prefix tells these rows from a real user's.</summary>
    private string AuditUsername => Truncate($"platform:{Actor}", 100);

    private async Task<Tenant?> FindTenantAsync(Guid tenantId, bool tracking, CancellationToken ct)
    {
        if (tenantId == PlatformTenant.OwnerTenantId) return null;
        var query = tracking ? dbContext.Tenants : dbContext.Tenants.AsNoTracking();
        return await query.FirstOrDefaultAsync(t => t.Id == tenantId, ct);
    }

    private async Task<IActionResult> UpdateProfileAsync(
        Tenant tenant, string name, string? taxId, string? email, string? phone, string? address, CancellationToken ct)
    {
        var changed =
            tenant.CompanyName != name || tenant.TaxId != taxId || tenant.Email != email ||
            tenant.Phone != phone || tenant.Address != address;

        if (changed)
        {
            // A new tax id held by another tenant would break the unique index: change nothing.
            if (tenant.TaxId != taxId && await TaxIdTakenAsync(taxId, tenant.Id, ct)) return TaxIdTaken();

            var before = new { name = tenant.CompanyName, taxId = tenant.TaxId, email = tenant.Email, phone = tenant.Phone, address = tenant.Address };

            // Profile fields only: users, plan and subscription fields are never touched here.
            tenant.CompanyName = name;
            tenant.TaxId = taxId;
            tenant.Email = email;
            tenant.Phone = phone;
            tenant.Address = address;
            tenant.UpdatedAt = DateTime.UtcNow;

            AddAudit(tenant.Id, "PlatformUpdateTenant", "Tenant", JsonSerializer.Serialize(before),
                new { name, taxId, email, phone, address, correlationId = CorrelationId });
            try
            {
                await dbContext.SaveChangesAsync(ct);
            }
            catch (DbUpdateException)
            {
                // Another tenant took the same tax id between the check and the save.
                dbContext.ChangeTracker.Clear();
                if (await TaxIdTakenAsync(taxId, tenant.Id, ct)) return TaxIdTaken();
                throw;
            }
        }

        return Ok(await ToStateAsync(tenant, ct));
    }

    /// <summary>True when a tenant other than <paramref name="tenantId"/> already holds this tax id.</summary>
    private async Task<bool> TaxIdTakenAsync(string? taxId, Guid tenantId, CancellationToken ct) =>
        taxId is not null &&
        await dbContext.Tenants.IgnoreQueryFilters().AsNoTracking()
            .AnyAsync(t => t.TaxId == taxId && t.Id != tenantId, ct);

    /// <summary>
    /// The platform sends a Thai tax id as 13 digits; a formatted one ("0-1055-61234-56-7")
    /// is stored without its spaces and dashes, the same normalisation the platform applies.
    /// </summary>
    private static string? NormalizeTaxId(string? value)
    {
        var cleaned = Clean(value);
        if (cleaned is null) return null;
        var normalized = new string(cleaned.Where(c => c != '-' && !char.IsWhiteSpace(c)).ToArray());
        return normalized.Length == 0 ? null : normalized;
    }

    private ObjectResult TaxIdTaken() =>
        ProblemResult(409, "tax_id_taken", "The tax id is already used by another tenant in this product.");

    private void AddAudit(
        Guid tenantId, string action, string entityName, string? oldValues, object newValues, string? entityId = null) =>
        dbContext.AuditLogs.Add(new AuditLog
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            Username = AuditUsername,
            Action = action,
            EntityName = entityName,
            EntityId = entityId ?? tenantId.ToString(),
            OldValues = oldValues,
            NewValues = JsonSerializer.Serialize(newValues),
            Timestamp = DateTime.UtcNow
        });

    private async Task<TenantStateDto> ToStateAsync(Tenant tenant, CancellationToken ct)
    {
        var snapshot = await dbContext.TenantEntitlements.AsNoTracking()
            .FirstOrDefaultAsync(e => e.TenantId == tenant.Id, ct);
        var legacy = await LegacySubscriptionsAsync([tenant], ct);
        return ToState(tenant, snapshot, legacy[tenant.Id]);
    }

    private static TenantStateDto ToState(Tenant tenant, TenantEntitlement? snapshot, LegacySubscriptionDto? legacy) => new()
    {
        TenantId = tenant.Id,
        Name = tenant.CompanyName,
        TaxId = tenant.TaxId,
        Email = tenant.Email,
        Phone = tenant.Phone,
        Address = tenant.Address,
        // PostgreSQL keeps microseconds: cut the value the same way before it is first returned,
        // so the answer to a repeated call is identical to the first one.
        CreatedAt = ToUtc(new DateTime(tenant.CreatedAt.Ticks - tenant.CreatedAt.Ticks % 10, tenant.CreatedAt.Kind))!.Value,
        Legacy = legacy,
        Entitlement = snapshot is null ? null : ToDto(snapshot)
    };

    private static EntitlementDto ToDto(TenantEntitlement e) => new()
    {
        Version = e.Version,
        Status = e.Status,
        PlanCode = e.PlanCode,
        PlanName = e.PlanName,
        ValidUntil = ToUtc(e.ValidUntil),
        BlockAfter = ToUtc(e.BlockAfter),
        Limits = EntitlementService.ParseLimits(e.LimitsJson).ToDictionary(p => p.Key, p => p.Value),
        Features = EntitlementService.ParseFeatures(e.FeaturesJson).OrderBy(f => f, StringComparer.Ordinal).ToList(),
        IssuedAt = ToUtc(e.IssuedAt)
    };

    /// <summary>Everything is stored and returned as UTC; a value with an offset is converted.</summary>
    private static DateTime? ToUtc(DateTime? value) => value switch
    {
        null => null,
        { Kind: DateTimeKind.Utc } utc => utc,
        { Kind: DateTimeKind.Local } local => local.ToUniversalTime(),
        var unspecified => DateTime.SpecifyKind(unspecified.Value, DateTimeKind.Utc)
    };

    private static string? Clean(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength];

    private ObjectResult TenantNotFound() => ProblemResult(404, "tenant_not_found", "No such tenant.");

    private ObjectResult Invalid(string detail) => ProblemResult(400, "validation_failed", detail);

    private ObjectResult InvalidBody() => ProblemResult(400, "invalid_request", "The request body is missing or is not valid JSON for this operation.");

    /// <summary>RFC 7807 problem details with the contract's extra <c>code</c>.</summary>
    private static ObjectResult ProblemResult(int status, string code, string detail)
    {
        var problem = new ProblemDetails
        {
            Type = "about:blank",
            Title = status switch
            {
                400 => "Bad Request",
                404 => "Not Found",
                409 => "Conflict",
                _ => "Error"
            },
            Status = status,
            Detail = detail
        };
        problem.Extensions["code"] = code;

        return new ObjectResult(problem)
        {
            StatusCode = status,
            ContentTypes = { "application/problem+json" }
        };
    }
}
