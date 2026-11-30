using System.Text.Json;
using System.Text.Json.Nodes;

namespace SenicBilling.Infrastructure.Data.Interceptors;

/// <summary>
/// The fields whose values never go into the audit log, where a tenant's administrators can read
/// them. The log keeps the field's name, so it still shows that a password was changed, and when.
/// Rows saved before this rule are not changed: their values are hidden when they are read.
/// </summary>
public static class AuditSecrets
{
    /// <summary>Stands in for any value that is not empty.</summary>
    public const string Hidden = "[hidden]";

    private static readonly HashSet<string> Fields = new(StringComparer.OrdinalIgnoreCase)
    {
        // AppUser
        "PasswordHash", "PasswordResetTokenHash", "SecurityStamp",
        // Tenant
        "LineNotifyToken", "LineChannelAccessToken", "LineChannelSecret",
        // PushSubscription: with these, anyone can send messages to the user's browser
        "Endpoint", "P256dh", "Auth"
    };

    /// <summary>The records with such fields, as <c>AuditLog.EntityName</c> names them.</summary>
    public static readonly string[] Entities = ["AppUser", "Tenant", "PushSubscription"];

    /// <summary>The actions of the rows that <see cref="AuditInterceptor"/> writes.</summary>
    public static readonly string[] AutomaticActions = ["Added", "Modified", "Deleted"];

    public static bool IsSecret(string field) => Fields.Contains(field);

    public static object? Value(string field, object? value) =>
        value is null || !IsSecret(field) ? value : Hidden;

    /// <summary>Saved values that are safe to show. Nothing is changed in the database.</summary>
    public static string? ForReading(string? json)
    {
        // Most rows hold no such field: leave those exactly as they were saved.
        if (string.IsNullOrEmpty(json) || !Fields.Any(f => json.Contains($"\"{f}\"", StringComparison.OrdinalIgnoreCase)))
            return json;

        try
        {
            if (JsonNode.Parse(json) is not JsonObject values) return Hidden;

            foreach (var field in values.Select(v => v.Key).Where(IsSecret).ToList())
            {
                if (values[field] is not null) values[field] = Hidden;
            }

            return values.ToJsonString();
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
        {
            return Hidden; // it names such a field but cannot be read: show none of it
        }
    }
}
