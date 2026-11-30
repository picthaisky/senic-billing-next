using Microsoft.Extensions.Configuration;
using Npgsql;

namespace SenicBilling.Infrastructure.Data;

/// <summary>
/// The one PostgreSQL connection string that EF Core and the health check both use.
/// <para>
/// When <c>Database:Host</c> is set (docker-compose.yml sets the parts as separate variables), the
/// string is built from the parts, so a password may contain any character, including
/// <c>;</c>, <c>=</c>, quotes and spaces. Otherwise <c>ConnectionStrings:DefaultConnection</c> is used
/// as it is written, which is what a local run and the tests do.
/// </para>
/// </summary>
public static class DatabaseConnection
{
    public const string Section = "Database";

    /// <summary>Used only when nothing is configured: a local database, and no password in source.</summary>
    private const string LocalDefault = "Host=localhost;Port=5432;Database=senic_billing;Username=postgres";

    public static string Resolve(IConfiguration configuration)
    {
        var parts = configuration.GetSection(Section);
        var host = parts["Host"];
        if (!string.IsNullOrWhiteSpace(host))
        {
            var builder = new NpgsqlConnectionStringBuilder
            {
                Host = host.Trim(),
                Port = int.TryParse(parts["Port"], out var port) && port is > 0 and <= 65535 ? port : 5432,
                Database = NonEmpty(parts["Name"]) ?? "senic_billing",
                Username = NonEmpty(parts["Username"]) ?? "postgres",
            };
            // Not trimmed: a password is used exactly as it was given.
            if (!string.IsNullOrEmpty(parts["Password"])) builder.Password = parts["Password"];
            return builder.ConnectionString;
        }

        return NonEmpty(configuration.GetConnectionString("DefaultConnection")) ?? LocalDefault;
    }

    private static string? NonEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
