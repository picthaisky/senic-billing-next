namespace SenicBilling.Infrastructure.Entitlements;

/// <summary>
/// The answer to "may this tenant work, and what are its limits and features".
/// A null limit means unlimited.
/// </summary>
public sealed record TenantAccess(
    bool MayWork,
    string PlanName,
    int? MaxUsers,
    int? MaxDocumentsPerMonth,
    IReadOnlySet<string> Features)
{
    /// <summary>
    /// Legacy mode only. The old inline checks did not agree on case: login and the background
    /// workers refused any casing of "Suspended", while document creation and the LINE webhook
    /// refused only the exact word. Document creation and the LINE webhook read this value so
    /// legacy behaviour stays exactly as it was. In snapshot mode it always equals <see cref="MayWork"/>.
    /// </summary>
    public bool MayWorkExactStatus { get; init; } = MayWork;

    private static readonly IReadOnlySet<string> NoFeatures = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>Legacy mode, tenant row not found: no check applies (as the inline code did).</summary>
    public static TenantAccess Unrestricted { get; } = new(true, string.Empty, null, null, NoFeatures);

    public static TenantAccess Blocked(string planName = "") => new(false, planName, null, null, NoFeatures);

    public bool HasFeature(string key) => Features.Contains(key);
}

public enum EntitlementDenial
{
    None,
    TenantBlocked,
    LimitReached
}

/// <summary>Result of a "may the tenant add one more of these" question.</summary>
public sealed record EntitlementDecision(EntitlementDenial Denial, string PlanName = "", int Limit = 0, int Current = 0)
{
    public static EntitlementDecision Allow { get; } = new(EntitlementDenial.None);
    public bool Allowed => Denial == EntitlementDenial.None;
}

/// <summary>The user-facing texts the inline checks used, kept in one place.</summary>
public static class EntitlementMessages
{
    public const string TenantSuspended = "บัญชีองค์กรถูกระงับการใช้งานชั่วคราว กรุณาติดต่อผู้ดูแลระบบ";

    public static string ForDocuments(EntitlementDecision decision) => decision.Denial switch
    {
        EntitlementDenial.TenantBlocked => TenantSuspended,
        EntitlementDenial.LimitReached =>
            $"จำนวนเอกสารเดือนนี้ครบโควต้าของแพ็กเกจ {decision.PlanName} ({decision.Limit} ฉบับ/เดือน) กรุณาอัปเกรดแพ็กเกจ",
        _ => string.Empty
    };

    public static string ForUsers(EntitlementDecision decision) => decision.Denial switch
    {
        EntitlementDenial.TenantBlocked => TenantSuspended,
        EntitlementDenial.LimitReached =>
            $"จำนวนผู้ใช้งานครบโควต้าของแพ็กเกจ {decision.PlanName} ({decision.Limit} บัญชี) กรุณาอัปเกรดแพ็กเกจ",
        _ => string.Empty
    };
}
