using Microsoft.EntityFrameworkCore;
using SenicBilling.Infrastructure.Data;

namespace SenicBilling.Infrastructure.Auth;

/// <summary>
/// The one rule for user names. People sign in with a user name alone, so a name may be used only
/// once in the whole product: in every tenant, also by an inactive user, whatever its letter case
/// and the spaces around it. Every path that adds or renames a user calls <see cref="TryReserveAsync"/>.
/// Accounts that already share a name keep it. Sign-in and password reset handle them safely.
/// </summary>
public static class Usernames
{
    public const int MaxLength = 100;

    /// <summary>Never says who has the name.</summary>
    public const string TakenMessage =
        "ชื่อผู้ใช้นี้ถูกใช้งานแล้ว กรุณาใช้ชื่ออื่น (This user name is already in use. Please choose another one.)";

    public const string InvalidMessage =
        "กรุณาระบุชื่อผู้ใช้ไม่เกิน 100 ตัวอักษร (Please enter a user name of at most 100 characters.)";

    /// <summary>The name as a new user stores it, with its letter case. Null when it cannot be used.</summary>
    public static string? Clean(string? username)
    {
        var cleaned = username?.Trim();
        return string.IsNullOrEmpty(cleaned) || cleaned.Length > MaxLength || cleaned.Any(char.IsControl) ? null : cleaned;
    }

    /// <summary>Two names are the same name when this is equal.</summary>
    public static string Normalize(string username) => username.Trim().ToLowerInvariant();

    /// <summary>
    /// Takes the name's lock until the caller's transaction ends, then checks the name. A second
    /// request for the same name, through any path and in any tenant, waits until the first one has
    /// saved its user or given up. So the caller must add the user in the same transaction.
    /// </summary>
    /// <returns>False when the name is already used.</returns>
    /// <param name="exceptUserId">The user who is being renamed, whose own row does not count.</param>
    public static async Task<bool> TryReserveAsync(
        SenicBillingDbContext db, string username, CancellationToken ct, Guid? exceptUserId = null)
    {
        if (db.Database.IsRelational() && db.Database.CurrentTransaction is null)
            throw new InvalidOperationException("A user name is reserved inside the transaction that adds the user.");

        var normalized = Normalize(username);
        if (db.Database.IsNpgsql())
        {
            var key = "senic-billing:username:" + normalized;
            await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtextextended({key}, 0))", ct);
        }

        // A statement of its own after the lock, so it sees what an earlier request has saved.
        return !await IsUsedAsync(db, normalized, exceptUserId, ct);
    }

    /// <summary>Whether a user other than the given one, active or not and in any tenant, has this name.</summary>
    public static Task<bool> IsUsedAsync(
        SenicBillingDbContext db, string normalized, Guid? exceptUserId, CancellationToken ct) =>
        db.AppUsers.IgnoreQueryFilters().AsNoTracking()
            .AnyAsync(u => u.Username.Trim().ToLower() == normalized && (exceptUserId == null || u.Id != exceptUserId), ct);

    public sealed record SharedName(
        string NormalizedName, Guid UserId, Guid TenantId, string TenantName, string Username, bool IsActive, DateTime? LastLoginAt);

    /// <summary>Every user whose name another user has too. It only reads.</summary>
    public static async Task<List<SharedName>> FindDuplicatesAsync(
        SenicBillingDbContext db, int limit, CancellationToken ct)
    {
        var shared = db.AppUsers.IgnoreQueryFilters()
            .GroupBy(u => u.Username.Trim().ToLower())
            .Where(g => g.Count() > 1)
            .Select(g => g.Key);

        var rows = await db.AppUsers.IgnoreQueryFilters().AsNoTracking()
            .Where(u => shared.Contains(u.Username.Trim().ToLower()))
            .OrderBy(u => u.Username.Trim().ToLower()).ThenBy(u => u.CreatedAt).ThenBy(u => u.Id)
            .Take(limit)
            .Select(u => new
            {
                Normalized = u.Username.Trim().ToLower(),
                u.Id,
                u.TenantId,
                TenantName = u.Tenant.CompanyName,
                u.Username,
                u.IsActive,
                u.LastLoginAt
            })
            .ToListAsync(ct);

        return rows
            .Select(u => new SharedName(u.Normalized, u.Id, u.TenantId, u.TenantName, u.Username, u.IsActive, u.LastLoginAt))
            .ToList();
    }
}
