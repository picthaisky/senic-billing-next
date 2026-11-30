using Microsoft.EntityFrameworkCore;
using SenicBilling.Domain.Entities;
using SenicBilling.Infrastructure.Auth;
using SenicBilling.Infrastructure.Data;

namespace SenicBilling.API.Security;

/// <summary>
/// The rules for anonymous sign-up. The visitor never chooses the plan. While entitlements are
/// enforced, sign-up here is always closed, because the platform would not know the new organization.
/// </summary>
public static class SelfSignup
{
    /// <summary>Open unless it is set to something other than true.</summary>
    public const string EnabledKey = "Auth:SelfSignupEnabled";

    /// <summary>Optional https page where new customers sign up when sign-up here is closed.</summary>
    public const string UrlKey = "Auth:SelfSignupUrl";

    /// <summary>Optional id of the plan for new organizations. It must be active and free of charge.</summary>
    public const string PlanKey = "Auth:SelfSignupPlanId";

    public const string ClosedCode = "signup_closed";
    public const string NoPlanCode = "signup_unavailable";

    public const string ClosedMessage =
        "ขณะนี้ปิดรับสมัครผ่านหน้านี้ กรุณาติดต่อผู้ดูแลระบบ (Sign-up on this page is closed. Please contact support.)";

    public const string NoPlanMessage =
        "ขณะนี้ยังไม่สามารถสมัครใช้งานได้ กรุณาติดต่อผู้ดูแลระบบ (Sign-up is not available right now. Please contact support.)";

    public static bool IsOpen(IConfiguration? configuration, bool snapshotMode)
    {
        var setting = configuration?[EnabledKey];
        return !snapshotMode &&
               (string.IsNullOrWhiteSpace(setting) || (bool.TryParse(setting.Trim(), out var enabled) && enabled));
    }

    /// <summary>Where to send new customers instead. Null while sign-up here is open.</summary>
    public static string? Url(IConfiguration? configuration, bool snapshotMode) =>
        IsOpen(configuration, snapshotMode) ? null : HttpsLink.Parse(configuration?[UrlKey]);

    /// <summary>
    /// The plan for a new organization: the configured one, or a public plan that costs nothing. It
    /// is never a paid plan. With several free plans, the one that allows the least is used.
    /// </summary>
    public static async Task<SubscriptionPlan?> FindPlanAsync(
        SenicBillingDbContext db, IConfiguration? configuration, CancellationToken ct)
    {
        var free = db.SubscriptionPlans.AsNoTracking()
            .Where(p => p.IsActive && p.MonthlyPrice <= 0m && p.YearlyPrice <= 0m);

        var configured = configuration?[PlanKey];
        if (!string.IsNullOrWhiteSpace(configured))
            return Guid.TryParse(configured.Trim(), out var planId)
                ? await free.FirstOrDefaultAsync(p => p.Id == planId, ct)
                : null;

        // In a plan, zero or less means unlimited.
        return (await free.ToListAsync(ct))
            .OrderBy(p => p.MaxUsers > 0 ? p.MaxUsers : int.MaxValue)
            .ThenBy(p => p.MaxDocumentsPerMonth > 0 ? p.MaxDocumentsPerMonth : int.MaxValue)
            .ThenBy(p => p.Id)
            .FirstOrDefault();
    }

    /// <summary>
    /// At startup, once the database is ready: says so when sign-up is open but every sign-up would
    /// be refused, because there is no plan for it.
    /// </summary>
    public static async Task LogMissingPlanAsync(
        SenicBillingDbContext db, IConfiguration configuration, bool snapshotMode, ILogger logger, CancellationToken ct = default)
    {
        if (IsOpen(configuration, snapshotMode) && await FindPlanAsync(db, configuration, ct) is null)
            logger.LogError(
                "Sign-up is open, but there is no active plan that costs nothing, or {Setting} does not name one. Every sign-up is refused, and the login page shows sign-up as closed, until such a plan exists or {Enabled} is false.",
                PlanKey, EnabledKey);
    }

    /// <summary>At startup: says which settings are ignored, without their values.</summary>
    public static void LogProblems(IConfiguration configuration, ILogger logger)
    {
        foreach (var key in new[] { UrlKey, "PlatformIntegration:ManageUrl" })
        {
            if (!string.IsNullOrWhiteSpace(configuration[key]) && HttpsLink.Parse(configuration[key]) is null)
                logger.LogError("{Setting} is not an https address, so it is not used", key);
        }

        if (!string.IsNullOrWhiteSpace(configuration[EnabledKey]) && !bool.TryParse(configuration[EnabledKey]!.Trim(), out _))
            logger.LogError("{Setting} is neither true nor false, so sign-up is closed", EnabledKey);
    }
}
