using Microsoft.EntityFrameworkCore;
using SenicBilling.Application.Interfaces;
using SenicBilling.Domain.Entities;
using SenicBilling.Infrastructure.Auth;
using SenicBilling.Infrastructure.Data;
using SenicBilling.Infrastructure.Entitlements;
using SenicBilling.Infrastructure.Payments;
using SenicBilling.Infrastructure.Services;

namespace SenicBilling.API.Services;

public static class TenantOnboardingHelper
{
    public const string ErrorValidation = "validation";
    public const string ErrorUsernameTaken = "username_taken";

    public record ProvisionResult(
        bool Success,
        string Message,
        Tenant? Tenant = null,
        AppUser? AdminUser = null,
        string? ErrorCode = null);

    /// <summary>
    /// Creates a tenant, its defaults and its first user, all or nothing. It uses the caller's
    /// transaction when there is one, and otherwise its own.
    /// </summary>
    /// <param name="planId">
    /// The plan, which must exist and be active. Null means the cheapest active plan, unless
    /// <paramref name="assignDefaultPlan"/> is false. Anonymous sign-up always passes the plan that
    /// <see cref="Security.SelfSignup"/> chose, never one from the visitor.
    /// </param>
    /// <param name="assignDefaultPlan">
    /// False only for a tenant that the platform creates. The platform decides its plan, so this
    /// product's own fields hold no plan and no end date. Until entitlements are enforced (or if
    /// that is switched off again) the tenant works without plan limits.
    /// </param>
    public static async Task<ProvisionResult> ProvisionTenantAsync(
        SenicBillingDbContext dbContext,
        IAccountingService? accountingService,
        string companyName,
        string? taxId,
        string? email,
        string? phone,
        string? address,
        string? branchName,
        string adminUsername,
        string adminPassword,
        string? adminDisplayName,
        Guid? planId,
        string auditActor,
        string auditAction,
        Guid? auditTenantId,
        CancellationToken ct = default,
        Guid? tenantId = null,
        string? adminEmail = null,
        bool assignDefaultPlan = true)
    {
        var trimmedCompany = companyName?.Trim() ?? string.Empty;
        var trimmedUsername = adminUsername?.Trim() ?? string.Empty;

        if (string.IsNullOrWhiteSpace(trimmedCompany))
            return new ProvisionResult(false, "กรุณาระบุชื่อบริษัท / องค์กร", ErrorCode: ErrorValidation);

        if (string.IsNullOrWhiteSpace(trimmedUsername) || trimmedUsername.Length < 3)
            return new ProvisionResult(false, "ชื่อผู้ใช้ต้องมีอย่างน้อย 3 ตัวอักษร", ErrorCode: ErrorValidation);

        if (Usernames.Clean(trimmedUsername) is null)
            return new ProvisionResult(false, Usernames.InvalidMessage, ErrorCode: ErrorValidation);

        if (!PasswordRules.IsAcceptable(adminPassword))
            return new ProvisionResult(false, PasswordRules.Message, ErrorCode: ErrorValidation);

        // The sizes of the database columns.
        if (IsLongerThan(trimmedCompany, 200) || IsLongerThan(taxId, 13) || IsLongerThan(email, 200) ||
            IsLongerThan(phone, 50) || IsLongerThan(address, 500) || IsLongerThan(branchName, 100) ||
            IsLongerThan(adminDisplayName, 200) || IsLongerThan(adminEmail, 200))
            return new ProvisionResult(false, "ข้อมูลบางช่องยาวเกินกำหนด (Some of the information is too long.)", ErrorCode: ErrorValidation);

        // Signup, the console and the integration API all create tenants here. A new tenant is
        // never the platform-owner tenant, and its first user is only its own administrator.
        const string ownerRole = PlatformRoles.TenantAdmin;
        if (tenantId == PlatformTenant.OwnerTenantId || !PlatformRoles.MayHold(ownerRole, tenantId ?? Guid.Empty))
            return new ProvisionResult(false, "ไม่สามารถสร้างองค์กรนี้ได้", ErrorCode: ErrorValidation);

        await using var transaction = dbContext.Database.CurrentTransaction is null
            ? await SubscriptionBilling.BeginAsync(dbContext, ct)
            : null;

        if (!await Usernames.TryReserveAsync(dbContext, trimmedUsername, ct))
            return new ProvisionResult(false, Usernames.TakenMessage, ErrorCode: ErrorUsernameTaken);

        SubscriptionPlan? plan = null;
        if (planId.HasValue && planId.Value != Guid.Empty)
        {
            plan = await dbContext.SubscriptionPlans.FirstOrDefaultAsync(p => p.Id == planId.Value && p.IsActive, ct);
            if (plan is null)
                return new ProvisionResult(
                    false, "ไม่พบแพ็กเกจที่เลือก หรือแพ็กเกจนี้ปิดใช้งานแล้ว (This plan does not exist or is not active.)",
                    ErrorCode: ErrorValidation);
        }
        else if (assignDefaultPlan)
        {
            plan = await dbContext.SubscriptionPlans
                .Where(p => p.IsActive)
                .OrderBy(p => p.MonthlyPrice)
                .FirstOrDefaultAsync(ct);
        }

        var now = DateTime.UtcNow;
        var tenant = new Tenant
        {
            // The external platform chooses the id; every other caller gets a new one.
            Id = tenantId is { } chosenId && chosenId != Guid.Empty ? chosenId : Guid.NewGuid(),
            CompanyName = trimmedCompany,
            TaxId = string.IsNullOrWhiteSpace(taxId) ? null : taxId.Trim(),
            Email = string.IsNullOrWhiteSpace(email) ? null : email.Trim(),
            Phone = string.IsNullOrWhiteSpace(phone) ? null : phone.Trim(),
            Address = string.IsNullOrWhiteSpace(address) ? null : address.Trim(),
            BranchName = string.IsNullOrWhiteSpace(branchName) ? "สำนักงานใหญ่" : branchName.Trim(),
            CurrentPlanId = plan?.Id,
            SubscriptionStatus = "Active",
            SubscriptionValidUntil = assignDefaultPlan ? now.AddDays(30) : null,
            IsActive = true,
            CreatedAt = now
        };

        dbContext.Tenants.Add(tenant);

        var warehouse = new Warehouse
        {
            Id = Guid.NewGuid(),
            TenantId = tenant.Id,
            Code = "WH-MAIN",
            Name = "คลังสินค้าหลัก",
            Address = tenant.Address,
            IsDefault = true,
            IsActive = true,
            CreatedAt = now
        };
        dbContext.Warehouses.Add(warehouse);

        var adminUser = new AppUser
        {
            Id = Guid.NewGuid(),
            TenantId = tenant.Id,
            Username = trimmedUsername,
            DisplayName = string.IsNullOrWhiteSpace(adminDisplayName) ? trimmedCompany : adminDisplayName.Trim(),
            Email = string.IsNullOrWhiteSpace(adminEmail) ? tenant.Email : adminEmail.Trim(),
            PasswordHash = PasswordHasher.HashPassword(adminPassword),
            Role = ownerRole,
            IsActive = true,
            CreatedAt = now
        };
        dbContext.AppUsers.Add(adminUser);

        dbContext.AuditLogs.Add(new AuditLog
        {
            Id = Guid.NewGuid(),
            TenantId = auditTenantId ?? tenant.Id,
            Username = auditActor,
            Action = auditAction,
            EntityName = "Tenant",
            EntityId = tenant.Id.ToString(),
            NewValues = System.Text.Json.JsonSerializer.Serialize(new
            {
                tenant.CompanyName,
                AdminUsername = adminUser.Username,
                PlanId = tenant.CurrentPlanId
            }),
            Timestamp = now
        });

        await dbContext.SaveChangesAsync(ct);

        var effectiveAccounting = accountingService
            ?? new AccountingService(dbContext, new DocumentNumberGeneratorService(dbContext));
        await effectiveAccounting.EnsureDefaultChartOfAccountsAsync(tenant.Id, ct);

        if (transaction is not null)
            await transaction.CommitAsync(ct);

        return new ProvisionResult(true, "สร้างองค์กรสำเร็จ", tenant, adminUser);
    }

    private static bool IsLongerThan(string? value, int length) => value?.Trim().Length > length;
}
