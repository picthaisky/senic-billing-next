using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using SenicBilling.Application.Interfaces;
using SenicBilling.Domain.Entities;
using SenicBilling.Infrastructure.Auth;
using SenicBilling.Infrastructure.Data;

namespace SenicBilling.API.Security;

/// <summary>
/// Sends a password reset link, but only to an account that clearly matches: the one active account
/// with that user name, and the one active account with that email address. When several accounts
/// have the name, or several have the address, none of those is chosen. A link always goes to the
/// address stored for its own account, so no account ever gets a link for another one.
/// </summary>
public sealed class PasswordResetLinks(
    SenicBillingDbContext db,
    IEmailService? email,
    IConfiguration? configuration,
    AuthThrottle? throttle = null,
    ILogger<PasswordResetLinks>? logger = null)
{
    /// <summary>Longer than any user name or email address that can be stored.</summary>
    public const int MaxIdentifierLength = 200;

    /// <summary>A reset token from us is 43 characters.</summary>
    public const int MaxTokenLength = 100;

    public static string Hash(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    public async Task SendAsync(string identifier, CancellationToken ct)
    {
        foreach (var user in await FindAsync(identifier, ct))
            await SendAsync(user, ct);
    }

    private async Task SendAsync(AppUser user, CancellationToken ct)
    {
        var recipient = !string.IsNullOrWhiteSpace(user.Email) ? user.Email : user.Tenant?.Email;
        if (string.IsNullOrWhiteSpace(recipient)) return;

        if (throttle?.TryCountResetEmail(user.Id) == false)
        {
            logger?.LogInformation("A password reset email was not sent: the limit was reached");
            return;
        }

        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .Replace("+", "-")
            .Replace("/", "_")
            .TrimEnd('=');

        user.PasswordResetTokenHash = Hash(token);
        user.PasswordResetTokenExpiresAt = DateTime.UtcNow.AddMinutes(30);
        await db.SaveChangesAsync(ct);

        if (email is null) return;

        var baseUrl = (configuration?["App:FrontendBaseUrl"] ?? "http://localhost:5173").Trim().TrimEnd('/');
        var resetUrl = $"{baseUrl}/login?resetToken={Uri.EscapeDataString(token)}";
        try
        {
            await email.SendEmailAsync(
                recipient,
                "คำขอตั้งรหัสผ่านใหม่ — Senic Billing Next",
                $"""
                <p>สวัสดีคุณ {System.Net.WebUtility.HtmlEncode(user.DisplayName)},</p>
                <p>คุณได้ส่งคำขอตั้งรหัสผ่านใหม่สำหรับบัญชี <strong>{System.Net.WebUtility.HtmlEncode(user.Username)}</strong></p>
                <p><a href="{resetUrl}" style="display:inline-block;padding:10px 20px;background:#f97316;color:#fff;border-radius:8px;text-decoration:none;font-weight:bold;">ตั้งรหัสผ่านใหม่</a></p>
                <p>หรือคัดลอกลิงก์: {resetUrl}</p>
                <p><small>ลิงก์นี้จะหมดอายุภายใน 30 นาที</small></p>
                """,
                ct);
        }
        catch
        {
            // Do not leak email transport status externally
        }
    }

    /// <summary>
    /// The user name and the email address are looked up separately, and neither gets in the way of
    /// the other: users can change their own email address, and a user name may look like an address.
    /// Something that is not an address is looked up as one only when no account has it as its name,
    /// as before.
    /// </summary>
    private async Task<List<AppUser>> FindAsync(string identifier, CancellationToken ct)
    {
        var wanted = Usernames.Normalize(identifier);
        var active = db.AppUsers.IgnoreQueryFilters().Include(u => u.Tenant).Where(u => u.IsActive);

        var byName = await active
            .Where(u => u.Username.Trim().ToLower() == wanted)
            .OrderBy(u => u.Id).Take(2).ToListAsync(ct);
        var byEmail = byName.Count == 0 || wanted.Contains('@')
            ? await active
                .Where(u => u.Email != null && u.Email.Trim().ToLower() == wanted)
                .OrderBy(u => u.Id).Take(2).ToListAsync(ct)
            : [];

        if (byName.Count > 1 || byEmail.Count > 1)
            logger?.LogWarning(
                "A password reset link was not sent: several active accounts share the name or email address. See the duplicate user names report.");

        var found = new List<AppUser>();
        if (byName.Count == 1) found.Add(byName[0]);
        if (byEmail.Count == 1 && found.All(u => u.Id != byEmail[0].Id)) found.Add(byEmail[0]);
        return found;
    }
}

/// <summary>
/// Reset requests wait here and are handled in the background, one after the other. The answer to
/// the visitor is then the same, and takes the same time, whether or not the account exists. The
/// queue is limited and is not stored: a request lost in a restart is simply made again.
/// </summary>
public sealed class PasswordResetQueue
{
    private readonly Channel<string> _requests = Channel.CreateBounded<string>(
        new BoundedChannelOptions(500) { FullMode = BoundedChannelFullMode.Wait, SingleReader = true });

    /// <returns>False when the queue is full.</returns>
    public bool TryAdd(string identifier) => _requests.Writer.TryWrite(identifier);

    public IAsyncEnumerable<string> ReadAllAsync(CancellationToken ct) => _requests.Reader.ReadAllAsync(ct);
}

public sealed class PasswordResetWorker(
    PasswordResetQueue queue,
    IServiceScopeFactory scopes,
    AuthThrottle throttle,
    ILoggerFactory loggers) : BackgroundService
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var logger = loggers.CreateLogger<PasswordResetWorker>();
        await foreach (var identifier in queue.ReadAllAsync(stoppingToken))
        {
            try
            {
                // A mail server that does not answer must not hold up the other requests.
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                limit.CancelAfter(Limit);

                await using var scope = scopes.CreateAsyncScope();
                await new PasswordResetLinks(
                    scope.ServiceProvider.GetRequiredService<SenicBillingDbContext>(),
                    scope.ServiceProvider.GetRequiredService<IEmailService>(),
                    scope.ServiceProvider.GetRequiredService<IConfiguration>(),
                    throttle,
                    loggers.CreateLogger<PasswordResetLinks>()).SendAsync(identifier, limit.Token);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "A password reset request could not be handled");
            }
        }
    }
}
