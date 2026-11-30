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

/// <summary>
/// A tenant's entitlement as it is shown to people. <see cref="Access"/> is the decision; the rest
/// explains it.
/// </summary>
/// <param name="Status">The contract's status. Null when there is no entitlement.</param>
/// <param name="BlockedReason">One of the reasons below, or null when the tenant may work.</param>
public sealed record EntitlementState(
    TenantAccess Access,
    string? Status,
    string? BlockedReason,
    DateTime? ValidUntil,
    DateTime? BlockAfter)
{
    /// <summary>The platform has not sent an entitlement for this tenant.</summary>
    public const string ReasonMissing = "no_entitlement";

    /// <summary>The status does not let the tenant work.</summary>
    public const string ReasonStatus = "status";

    /// <summary>The status would let the tenant work, but the moment in BlockAfter has passed.</summary>
    public const string ReasonEnded = "ended";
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
    /// <summary>The API's error code when the tenant's subscription does not let it work.</summary>
    public const string SubscriptionInactiveCode = "subscription_inactive";

    /// <summary>Why the tenant may not work, for people.</summary>
    public static string SubscriptionInactive(EntitlementState state) => state switch
    {
        { BlockedReason: EntitlementState.ReasonMissing } =>
            "องค์กรนี้ยังไม่มีแพ็กเกจที่ใช้งานได้ กรุณาติดต่อผู้ดูแลระบบ " +
            "(This organization has no subscription that can be used yet. Please contact support.)",
        { BlockedReason: EntitlementState.ReasonEnded } or { Status: "Expired" } =>
            "แพ็กเกจขององค์กรหมดอายุแล้ว กรุณาต่ออายุแพ็กเกจเพื่อใช้งานต่อ " +
            "(This organization's subscription has ended. Please renew it to continue.)",
        { Status: "Cancelled" } =>
            "แพ็กเกจขององค์กรถูกยกเลิกแล้ว กรุณาติดต่อผู้ดูแลระบบ " +
            "(This organization's subscription was cancelled. Please contact support.)",
        _ => TenantSuspended
    };

    /// <summary>The API's error code when a support session tries to change a tenant that may not work.</summary>
    public const string SupportReadOnlyCode = "support_read_only";

    public const string SupportReadOnly =
        "องค์กรนี้ยังใช้งานไม่ได้ ผู้ดูแลระบบดูข้อมูลได้อย่างเดียว แก้ไขไม่ได้ " +
        "(This organization cannot work now. A support session can only view it.)";

    /// <summary>The API's error code when a support session tries to change who can sign in.</summary>
    public const string SupportCannotChangeAccessCode = "support_cannot_change_access";

    public const string SupportCannotChangeAccess =
        "ผู้ดูแลระบบที่เข้าใช้งานแทนไม่สามารถเพิ่มผู้ใช้ หรือแก้ชื่อผู้ใช้ รหัสผ่าน สิทธิ์ สถานะ หรืออีเมลของผู้ใช้ได้ " +
        "(A support session cannot add users or change a user's name, password, role, status or email address.)";

    /// <summary>The API's error code for something that only the platform can do now.</summary>
    public const string ManagedByPlatformCode = "tenant_managed_by_platform";

    public const string PlanManagedByPlatform =
        "แพ็กเกจขององค์กรนี้จัดการบนระบบกลาง ไม่สามารถซื้อหรือเปลี่ยนแพ็กเกจที่นี่ได้ ยังไม่มีการเรียกเก็บเงิน " +
        "(This organization's plan is managed on the platform. It cannot be bought or changed here. Nothing was charged.)";

    public const string TenantManagedByPlatform =
        "องค์กรนี้จัดการบนระบบกลาง กรุณาทำรายการนี้บนระบบกลาง ไม่มีการเปลี่ยนแปลงที่นี่ " +
        "(This organization is managed on the platform. Do this there. Nothing was changed here.)";

    public const string CreationManagedByPlatform =
        "การเปิดองค์กรใหม่ทำบนระบบกลางเท่านั้น (New organizations are created on the platform only.)";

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
