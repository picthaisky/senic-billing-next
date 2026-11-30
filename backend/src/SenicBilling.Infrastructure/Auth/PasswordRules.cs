namespace SenicBilling.Infrastructure.Auth;

/// <summary>The one rule for a new or changed password. Existing passwords are never checked against it.</summary>
public static class PasswordRules
{
    public const int MinLength = 6;
    public const int MaxLength = 200;

    /// <summary>At sign-in, anything longer is refused without checking it.</summary>
    public const int MaxSubmittedLength = 1024;

    public const string Message =
        "รหัสผ่านต้องมี 6 ถึง 200 ตัวอักษร (The password must have 6 to 200 characters.)";

    public static bool IsAcceptable(string? password) =>
        !string.IsNullOrWhiteSpace(password) && password.Length is >= MinLength and <= MaxLength;
}
