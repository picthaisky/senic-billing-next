using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SenicBilling.Domain.Entities;
using SenicBilling.Infrastructure.Data;
using SenicBilling.Infrastructure.Entitlements;

namespace SenicBilling.Infrastructure.Auth;

/// <summary>
/// The administrator account that the first migration creates in the platform-owner tenant.
/// Its initial password is public, so outside Development that password never signs this one
/// user in. Only a hash is kept here, never the password. No other user is affected.
/// </summary>
/// <param name="initialPasswordHash">
/// The hash of the initial password. Always <see cref="SeedPasswordHash"/> (see <see cref="Default"/>);
/// only tests use another one, so that no test needs the real password.
/// </param>
public sealed class SeededOwnerAdmin(string initialPasswordHash)
{
    public static readonly SeededOwnerAdmin Default = new(SeedPasswordHash);

    public static readonly Guid UserId = Guid.Parse("00000000-0000-0000-0000-000000000002");

    /// <summary>Optional, used once: the first private password of the seeded account.</summary>
    public const string BootstrapPasswordKey = "BOOTSTRAP_ADMIN_PASSWORD";

    public const int BootstrapMinimumLength = 12;

    /// <summary>
    /// The hash the account is seeded with (the old SHA-256 format). The same value is in the
    /// seed data and in the migration that inserts it.
    /// </summary>
    public const string SeedPasswordHash = "JAvlGPq9JyTdtvBO6x2llnRI1+gxwIyPqCKAn3THIKk=";

    /// <summary>
    /// True when this is the seeded account and the submitted password is its public one. The
    /// submitted password is compared, not the stored hash, because signing in replaces the old
    /// hash format with the new one without changing the password.
    /// </summary>
    public bool IsRefusedPassword(Guid userId, string? password, bool isDevelopment) =>
        !isDevelopment && userId == UserId && IsInitialPassword(password);

    public bool IsInitialPassword(string? password) =>
        !string.IsNullOrEmpty(password) &&
        CryptographicOperations.FixedTimeEquals(
            SHA256.HashData(Encoding.UTF8.GetBytes(password)),
            Convert.FromBase64String(initialPasswordHash));

    /// <summary>
    /// Runs at startup, after the migrations. Replaces the seeded password with the bootstrap
    /// password only while the stored hash is still exactly the seeded one. Any other hash is never
    /// touched, so a setting that was left in place cannot undo a later password change.
    /// </summary>
    /// <returns>True when the password was replaced.</returns>
    public async Task<bool> ApplyBootstrapAsync(
        SenicBillingDbContext db,
        string? bootstrapPassword,
        bool isDevelopment,
        ILogger logger,
        CancellationToken ct = default)
    {
        var stillSeeded = await db.AppUsers.IgnoreQueryFilters().AsNoTracking()
            .AnyAsync(u => u.Id == UserId && u.PasswordHash == initialPasswordHash, ct);

        if (!stillSeeded)
        {
            if (!string.IsNullOrEmpty(bootstrapPassword))
                logger.LogWarning(
                    "{Setting} is set but was not used: the seeded administrator no longer has its initial password hash. Remove the setting.",
                    BootstrapPasswordKey);
            return false;
        }

        if (string.IsNullOrEmpty(bootstrapPassword))
        {
            if (!isDevelopment)
                logger.LogCritical(
                    "The seeded administrator still has its initial password, so it cannot sign in. Change the password as another platform administrator, or set {Setting} once (see docs/security-release-notes.md).",
                    BootstrapPasswordKey);
            return false;
        }

        if (bootstrapPassword.Trim().Length < BootstrapMinimumLength || IsInitialPassword(bootstrapPassword.Trim()))
        {
            logger.LogCritical(
                "{Setting} was not used: it must have at least {Minimum} characters and must not be the initial password. The seeded administrator was not changed.",
                BootstrapPasswordKey, BootstrapMinimumLength);
            return false;
        }

        if (!await ReplaceSeedHashAsync(db, PasswordHasher.HashPassword(bootstrapPassword), ct))
            return false; // another instance did it first

        logger.LogWarning(
            "The seeded administrator's initial password was replaced from {Setting}. Remove the setting now.",
            BootstrapPasswordKey);
        return true;
    }

    private async Task<bool> ReplaceSeedHashAsync(SenicBillingDbContext db, string newHash, CancellationToken ct)
    {
        // Neither the password nor a hash goes into the audit row.
        var audit = new AuditLog
        {
            Id = Guid.NewGuid(),
            TenantId = PlatformTenant.OwnerTenantId,
            Username = "System",
            Action = "BootstrapAdminPassword",
            EntityName = nameof(AppUser),
            EntityId = UserId.ToString(),
            Timestamp = DateTime.UtcNow
        };

        if (!db.Database.IsRelational())
        {
            var user = await db.AppUsers.IgnoreQueryFilters()
                .FirstOrDefaultAsync(u => u.Id == UserId && u.PasswordHash == initialPasswordHash, ct);
            if (user is null) return false;

            user.PasswordHash = newHash;
            db.AuditLogs.Add(audit);
            await db.SaveChangesAsync(ct);
            return true;
        }

        // One conditional update: two instances starting together cannot both replace the hash.
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var changed = await db.AppUsers.IgnoreQueryFilters()
            .Where(u => u.Id == UserId && u.PasswordHash == initialPasswordHash)
            .ExecuteUpdateAsync(s => s
                .SetProperty(u => u.PasswordHash, newHash)
                // This update does not go through SaveChanges, so it ends the sessions itself.
                .SetProperty(u => u.SecurityStamp, Guid.NewGuid()), ct);
        if (changed == 0) return false;

        db.AuditLogs.Add(audit);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return true;
    }
}
