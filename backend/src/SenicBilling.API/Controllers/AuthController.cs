using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using SenicBilling.API.Extensions;
using SenicBilling.API.Security;
using SenicBilling.API.Services;
using SenicBilling.Application.DTOs;
using SenicBilling.Application.Interfaces;
using SenicBilling.Domain.Entities;
using SenicBilling.Infrastructure.Auth;
using SenicBilling.Infrastructure.Data;
using SenicBilling.Infrastructure.Entitlements;
using SenicBilling.Infrastructure.Payments;

namespace SenicBilling.API.Controllers;

[ApiController]
[Route("api/[controller]")]
public class AuthController : ControllerBase
{
    private readonly SenicBillingDbContext dbContext;
    private readonly JwtTokenService jwtTokenService;
    private readonly IEmailService? _emailService;
    private readonly IConfiguration? _configuration;
    private readonly IAccountingService? _accountingService;
    private readonly IHostEnvironment? _environment;

    public AuthController(SenicBillingDbContext dbContext, JwtTokenService jwtTokenService)
        : this(dbContext, jwtTokenService, null, null, null)
    {
    }

    [ActivatorUtilitiesConstructor]
    public AuthController(
        SenicBillingDbContext dbContext,
        JwtTokenService jwtTokenService,
        IEmailService? emailService,
        IConfiguration? configuration,
        IAccountingService? accountingService,
        IHostEnvironment? environment = null)
    {
        this.dbContext = dbContext;
        this.jwtTokenService = jwtTokenService;
        _emailService = emailService;
        _configuration = configuration;
        _accountingService = accountingService;
        _environment = environment;
    }

    // Nothing registers this service outside tests, so the running application uses the default.
    private SeededOwnerAdmin SeededAdmin =>
        HttpContext?.RequestServices?.GetService<SeededOwnerAdmin>() ?? SeededOwnerAdmin.Default;

    private IEntitlementService Entitlements =>
        EntitlementService.Resolve(HttpContext?.RequestServices, dbContext);

    private PlatformIntegrationOptions PlatformOptions =>
        Service<IOptions<PlatformIntegrationOptions>>()?.Value ?? new PlatformIntegrationOptions();

    /// <summary>Always there in the running application. Null when a test creates the controller itself.</summary>
    private T? Service<T>() where T : class => HttpContext?.RequestServices?.GetService<T>();

    /// <summary>No request to sign in, sign up or reset a password needs more.</summary>
    private const int MaxBodyBytes = 16 * 1024;

    /// <summary>
    /// How many accounts with exactly the same user name are checked at sign-in. Accounts from before
    /// user names had to be unique can share one. With more than this, nobody is signed in.
    /// </summary>
    private const int MaxSharedName = 5;

    private ObjectResult InvalidLogin() =>
        Unauthorized(new ApiResponse<LoginResponse>(false, "ชื่อผู้ใช้หรือรหัสผ่านไม่ถูกต้อง", null));

    /// <summary>The same for every name, whether or not it exists.</summary>
    /// <param name="atSignIn">Also says how someone who is kept waiting gets in: with the reset link.</param>
    private ObjectResult TooManyAttempts(TimeSpan wait, bool atSignIn = false)
    {
        var seconds = Math.Max(1, (int)Math.Ceiling(wait.TotalSeconds));
        if (HttpContext is not null)
            Response.Headers.RetryAfter = seconds.ToString(CultureInfo.InvariantCulture);
        var (hintThai, hint) = atSignIn
            ? (" หากยังเข้าไม่ได้ ให้ใช้ \"ลืมรหัสผ่าน\" เพื่อรับลิงก์ตั้งรหัสผ่านใหม่ทางอีเมล", " If this goes on, use \"Forgot password\" to get a reset link by email.")
            : (string.Empty, string.Empty);
        return StatusCode(StatusCodes.Status429TooManyRequests, new
        {
            success = false,
            code = "too_many_attempts",
            message = $"มีการลองหลายครั้งเกินไป กรุณารอ {seconds} วินาทีแล้วลองใหม่{hintThai} (Too many attempts. Please wait {seconds} seconds and try again.{hint})",
            retryAfterSeconds = seconds
        });
    }

    /// <summary>Makes this browser known for the name, but only when nobody else has the name.</summary>
    private async Task<bool> RememberBrowserAsync(AppUser user, CancellationToken ct) =>
        Service<KnownBrowser>() is { } browsers && await browsers.RememberAsync(HttpContext, dbContext, user, ct);

    /// <summary>
    /// Demo login hands out a platform-admin token without a password, so it exists only when
    /// BOTH hold: the environment is Development and Auth:DemoLoginEnabled is true (default false).
    /// No setting can switch it on outside Development.
    /// </summary>
    private bool DemoLoginAvailable =>
        _environment?.IsDevelopment() == true &&
        bool.TryParse(_configuration?["Auth:DemoLoginEnabled"], out var enabled) && enabled;

    /// <summary>What the login screens need to know before anyone has signed in.</summary>
    [HttpGet("config")]
    [AllowAnonymous]
    public async Task<ActionResult<ApiResponse<AuthClientConfig>>> GetClientConfig(CancellationToken ct)
    {
        // Open only when a sign-up would really be accepted: there must be a plan for it.
        var snapshotMode = Entitlements.SnapshotMode;
        var open = SelfSignup.IsOpen(_configuration, snapshotMode) &&
                   await SelfSignup.FindPlanAsync(dbContext, _configuration, ct) is not null;

        return Ok(new ApiResponse<AuthClientConfig>(true, "สำเร็จ", new AuthClientConfig(
            DemoLoginAvailable, open, SelfSignup.Url(_configuration, snapshotMode))));
    }

    /// <summary>
    /// Login and receive JWT token. The answer is the same for an unknown name, a wrong password and
    /// a name that cannot be told apart, and the limits treat all names alike.
    /// </summary>
    [HttpPost("login")]
    [AllowAnonymous]
    [RequestSizeLimit(MaxBodyBytes)]
    public async Task<ActionResult<ApiResponse<LoginResponse>>> Login(
        [FromBody] LoginRequest request, CancellationToken ct)
    {
        // No account can have such a name or password.
        if (Usernames.Clean(request.Username) is null || request.Username.Length > Usernames.MaxLength ||
            string.IsNullOrEmpty(request.Password) || request.Password.Length > PasswordRules.MaxSubmittedLength)
            return InvalidLogin();

        var name = Usernames.Normalize(request.Username);
        var throttle = Service<AuthThrottle>();
        var browser = Service<KnownBrowser>() is { } browsers
            ? await browsers.FindAsync(HttpContext?.Request, dbContext, name, ct)
            : null;

        if (throttle?.PauseFor(name, browser) is { } paused)
            return TooManyAttempts(paused, atSignIn: true);

        AppUser? user;
        bool needsUpgrade;
        using (var turn = throttle is null ? null : await throttle.WaitForTurnAsync(browser is not null, ct))
        {
            if (turn is { IsAcquired: false })
                return TooManyAttempts(TimeSpan.FromSeconds(5));
            if (throttle?.Begin(name, browser) is { } wait)
                return TooManyAttempts(wait, atSignIn: true);

            (user, needsUpgrade) = await FindByPasswordAsync(request.Username, request.Password, ct);
        }

        if (user is null)
            return InvalidLogin();

        // Same answer as a wrong password. Checked before anything is saved, so the stored hash
        // format makes no difference.
        if (SeededAdmin.IsRefusedPassword(user.Id, request.Password, _environment?.IsDevelopment() == true))
        {
            HttpContext?.RequestServices?.GetService<ILogger<AuthController>>()?.LogCritical(
                "The seeded administrator still has its initial password, so the sign-in was refused. Change its password (see docs/security-release-notes.md).");
            return InvalidLogin();
        }

        // A name that several accounts share keeps its count: otherwise one of them could clear it
        // and go on guessing the password of another. Only this attempt, which was right, is taken back.
        if (await RememberBrowserAsync(user, ct))
            throttle?.Succeeded(name, browser);
        else
            throttle?.TakeBack(name, browser);

        var isPlatformAdmin = ClaimsPrincipalExtensions.IsPlatformAdminUser(user.Role, user.TenantId);
        if (!isPlatformAdmin && user.Tenant is not null &&
            !(await Entitlements.GetAccessAsync(user.TenantId, ct)).MayWork)
        {
            if (Entitlements.IsManagedByPlatform(user.TenantId))
            {
                var blocked = await Entitlements.GetStateAsync(user.TenantId, ct);
                if (Service<ILogger<AuthController>>() is { } log) BlockedTenantLog.Write(log, user.TenantId, blocked, DateTime.UtcNow);
                return StatusCode(StatusCodes.Status403Forbidden, SubscriptionInactive.Body(blocked, PlatformOptions));
            }

            return StatusCode(StatusCodes.Status403Forbidden,
                new ApiResponse<LoginResponse>(false, EntitlementMessages.TenantSuspended, null));
        }

        // Read again under a lock. If the user was changed while the password was being checked, the
        // old password must not sign in, and its hash must not replace the new one.
        await using (var transaction = await SubscriptionBilling.BeginAsync(dbContext, ct))
        {
            var checkedHash = user.PasswordHash;
            await UserSessions.LockAsync(dbContext, user.Id, ct);
            await dbContext.Entry(user).ReloadAsync(ct);
            if (dbContext.Entry(user).State == EntityState.Detached || !user.IsActive)
                return InvalidLogin();

            // The stored password changed meanwhile. That can be this same password in a newer
            // format, saved by another sign-in at the same moment, so it is checked once more.
            if (user.PasswordHash != checkedHash &&
                !PasswordHasher.VerifyPassword(request.Password, user.PasswordHash, out needsUpgrade))
                return InvalidLogin();

            if (needsUpgrade)
            {
                user.PasswordHash = PasswordHasher.HashPassword(request.Password);
                user.KeepSessionsForHashUpgrade = true;
            }

            user.LastLoginAt = DateTime.UtcNow;
            await dbContext.SaveChangesAsync(ct);
            if (transaction is not null)
                await transaction.CommitAsync(ct);
        }

        var tenantName = user.Tenant?.CompanyName ?? string.Empty;
        var token = jwtTokenService.GenerateToken(user, tenantName);
        var refreshToken = jwtTokenService.GenerateRefreshToken();

        var response = new LoginResponse(
            Token: token,
            RefreshToken: refreshToken,
            ExpiresAt: DateTime.UtcNow.AddHours(8),
            User: new UserInfo(
                user.Id,
                user.Username,
                user.DisplayName,
                user.Role,
                user.TenantId,
                tenantName,
                ClaimsPrincipalExtensions.IsPlatformAdminUser(user.Role, user.TenantId))
        );

        return Ok(new ApiResponse<LoginResponse>(true, "เข้าสู่ระบบสำเร็จ", response));
    }

    /// <summary>
    /// The one active account with exactly this name and this password. Accounts from before user
    /// names had to be unique can share a name, so each of them is checked. If the password fits
    /// more than one, or too many share the name, none is chosen.
    /// </summary>
    private async Task<(AppUser? User, bool NeedsUpgrade)> FindByPasswordAsync(
        string username, string password, CancellationToken ct)
    {
        var candidates = await dbContext.AppUsers
            .Include(u => u.Tenant)
            .Where(u => u.Username == username && u.IsActive)
            .OrderBy(u => u.Id)
            .Take(MaxSharedName + 1)
            .ToListAsync(ct);

        (AppUser? User, bool NeedsUpgrade) found = (null, false);
        var matches = 0;
        if (candidates.Count is > 0 and <= MaxSharedName)
        {
            foreach (var candidate in candidates)
            {
                if (!PasswordHasher.VerifyPassword(password, candidate.PasswordHash, out var needsUpgrade)) continue;
                found = (candidate, needsUpgrade);
                matches++;
            }
        }
        else
        {
            PasswordHasher.VerifyNothing(password);
        }

        if (matches > 1 || candidates.Count > MaxSharedName)
            Service<ILogger<AuthController>>()?.LogWarning(
                "A sign-in was refused: several active accounts share the user name, and the password does not show which one is meant. See the duplicate user names report.");

        return matches == 1 ? found : (null, false);
    }

    [HttpPost("demo-login")]
    [AllowAnonymous]
    public async Task<ActionResult<ApiResponse<LoginResponse>>> DemoLogin(CancellationToken ct)
    {
        // Answer exactly like a route that does not exist.
        if (!DemoLoginAvailable)
            return NotFound();

        var user = await dbContext.AppUsers
            .Include(u => u.Tenant)
            .Where(u =>
                u.TenantId == ClaimsPrincipalExtensions.PlatformOwnerTenantId &&
                u.IsActive &&
                (u.Role == "Admin" || u.Role == "SystemAdmin" || u.Role == "SuperAdmin"))
            .OrderByDescending(u => u.Username == "admin")
            .FirstOrDefaultAsync(ct);

        if (user is null)
            return NotFound(new ApiResponse<LoginResponse>(false, "ไม่พบบัญชีตัวอย่างที่ใช้งานได้ในระบบ", null));

        if (user.Tenant is null || !(await Entitlements.GetAccessAsync(user.TenantId, ct)).MayWork)
            return StatusCode(StatusCodes.Status403Forbidden, new ApiResponse<LoginResponse>(false, "บัญชีองค์กรตัวอย่างถูกระงับการใช้งานชั่วคราว", null));

        var tenantName = user.Tenant?.CompanyName ?? string.Empty;
        var token = jwtTokenService.GenerateToken(user, tenantName);
        var refreshToken = jwtTokenService.GenerateRefreshToken();

        var response = new LoginResponse(
            Token: token,
            RefreshToken: refreshToken,
            ExpiresAt: DateTime.UtcNow.AddHours(8),
            User: new UserInfo(
                user.Id,
                user.Username,
                user.DisplayName,
                user.Role,
                user.TenantId,
                tenantName,
                ClaimsPrincipalExtensions.IsPlatformAdminUser(user.Role, user.TenantId))
        );

        return Ok(new ApiResponse<LoginResponse>(true, "เข้าสู่ระบบตัวอย่างสำเร็จ", response));
    }

    /// <summary>Return current authenticated user identity from verified JWT and database</summary>
    [HttpGet("me")]
    [Authorize]
    public async Task<ActionResult<ApiResponse<UserInfo>>> GetCurrentUser(CancellationToken ct)
    {
        var userId = User.TryGetUserId();
        if (!userId.HasValue)
            return Unauthorized(new ApiResponse<UserInfo>(false, "Token ไม่ถูกต้อง", null));

        var user = await dbContext.AppUsers
            .Include(u => u.Tenant)
            .FirstOrDefaultAsync(u => u.Id == userId.Value && u.IsActive, ct);

        if (user is null)
            return Unauthorized(new ApiResponse<UserInfo>(false, "ไม่พบผู้ใช้งาน", null));

        var info = new UserInfo(
            user.Id,
            user.Username,
            user.DisplayName,
            user.Role,
            user.TenantId,
            user.Tenant?.CompanyName ?? string.Empty,
            ClaimsPrincipalExtensions.IsPlatformAdminUser(user.Role, user.TenantId));
        return Ok(new ApiResponse<UserInfo>(true, "สำเร็จ", info));
    }

    /// <summary>
    /// Self-service tenant organization signup creating Tenant, Admin User, Default Warehouse, and
    /// COA. The plan never comes from the request (see <see cref="SelfSignup"/>).
    /// </summary>
    [HttpPost("signup-tenant")]
    [AllowAnonymous]
    [RequestSizeLimit(MaxBodyBytes)]
    public async Task<ActionResult<ApiResponse<LoginResponse>>> SignupTenant(
        [FromBody] SignupTenantRequest request, CancellationToken ct)
    {
        // Before anything is read or saved, so a direct call cannot get past a hidden form.
        var snapshotMode = Entitlements.SnapshotMode;
        if (!SelfSignup.IsOpen(_configuration, snapshotMode))
            return StatusCode(StatusCodes.Status403Forbidden, new
            {
                success = false,
                code = snapshotMode ? EntitlementMessages.ManagedByPlatformCode : SelfSignup.ClosedCode,
                message = snapshotMode ? EntitlementMessages.CreationManagedByPlatform : SelfSignup.ClosedMessage,
                signupUrl = SelfSignup.Url(_configuration, snapshotMode)
            });

        if (await SelfSignup.FindPlanAsync(dbContext, _configuration, ct) is not { } plan)
        {
            Service<ILogger<AuthController>>()?.LogError(
                "Sign-up was refused: there is no active free plan, or {Setting} does not name one", SelfSignup.PlanKey);
            return StatusCode(StatusCodes.Status503ServiceUnavailable,
                new { success = false, code = SelfSignup.NoPlanCode, message = SelfSignup.NoPlanMessage });
        }

        if (Service<AuthThrottle>()?.TryCountSignup() == false)
            return TooManyAttempts(TimeSpan.FromMinutes(1));

        var result = await TenantOnboardingHelper.ProvisionTenantAsync(
            dbContext,
            _accountingService,
            request.CompanyName,
            request.TaxId,
            request.Email,
            request.Phone,
            request.Address,
            request.BranchName,
            request.Username,
            request.Password,
            request.DisplayName,
            plan.Id,
            // The audit log's column is as long as a user name can be.
            auditActor: Usernames.Clean(request.Username) ?? string.Empty,
            auditAction: "SelfServiceSignupTenant",
            auditTenantId: null,
            ct: ct);

        if (!result.Success || result.Tenant is null || result.AdminUser is null)
        {
            Service<AuthThrottle>()?.GiveBackSignup();
            return BadRequest(new ApiResponse<LoginResponse>(false, result.Message, null));
        }

        var user = result.AdminUser;
        var tenant = result.Tenant;
        var token = jwtTokenService.GenerateToken(user, tenant.CompanyName);
        var refreshToken = jwtTokenService.GenerateRefreshToken();
        var expiresAt = DateTime.UtcNow.AddHours(8);

        var response = new LoginResponse(
            token,
            refreshToken,
            expiresAt,
            new UserInfo(
                user.Id,
                user.Username,
                user.DisplayName,
                user.Role,
                user.TenantId,
                tenant.CompanyName,
                ClaimsPrincipalExtensions.IsPlatformAdminUser(user.Role, user.TenantId)));

        return Ok(new ApiResponse<LoginResponse>(true, "สมัครเปิดใช้งานองค์กรสำเร็จ", response));
    }

    /// <summary>
    /// Request a password reset email link with 30-minute expiring single-use token. The answer is
    /// always the same. The work is done in the background, so its time shows nothing either.
    /// </summary>
    [HttpPost("forgot-password")]
    [AllowAnonymous]
    [RequestSizeLimit(MaxBodyBytes)]
    public async Task<ActionResult<ApiResponse<object>>> ForgotPassword(
        [FromBody] ForgotPasswordRequest request, CancellationToken ct)
    {
        var identifier = (request.EmailOrUsername ?? request.Email ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(identifier))
            return BadRequest(new ApiResponse<object>(false, "กรุณาระบุชื่อผู้ใช้หรืออีเมล", null));

        // No account can have a longer name or address.
        if (identifier.Length <= PasswordResetLinks.MaxIdentifierLength && !identifier.Any(char.IsControl))
        {
            if (Service<PasswordResetQueue>() is not { } queue)
                await new PasswordResetLinks(dbContext, _emailService, _configuration).SendAsync(identifier, ct);
            else if (!queue.TryAdd(identifier))
                Service<ILogger<AuthController>>()?.LogWarning("Too many password reset requests are waiting, so one was dropped");
        }

        return Ok(new ApiResponse<object>(
            true,
            "หากพบบัญชีผู้ใช้ในระบบ ระบบได้ส่งลิงก์สำหรับตั้งรหัสผ่านใหม่ไปยังอีเมลที่ลงทะเบียนไว้แล้ว",
            null));
    }

    /// <summary>
    /// Verify single-use password reset token and update password hash. Every session of the user
    /// ends. This browser becomes known for the account, so sign-in limits that others may have
    /// caused do not stop its owner here.
    /// </summary>
    [HttpPost("reset-password")]
    [AllowAnonymous]
    [RequestSizeLimit(MaxBodyBytes)]
    public async Task<ActionResult<ApiResponse<object>>> ResetPassword(
        [FromBody] ResetPasswordRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Token) || request.Token.Length > PasswordResetLinks.MaxTokenLength)
            return BadRequest(new ApiResponse<object>(false, "Token ไม่ถูกต้องหรือหมดอายุแล้ว", null));

        if (!PasswordRules.IsAcceptable(request.NewPassword))
            return BadRequest(new ApiResponse<object>(false, PasswordRules.Message, null));

        // A token cannot be guessed. The limit is on how many are looked up and hashed at once, so
        // it can never keep a real link from working for long.
        var throttle = Service<AuthThrottle>();
        using var turn = throttle is null ? null : await throttle.WaitForTurnAsync(knownBrowser: false, ct);
        if (turn is { IsAcquired: false })
            return TooManyAttempts(TimeSpan.FromSeconds(5));

        var incomingHash = PasswordResetLinks.Hash(request.Token.Trim());
        var now = DateTime.UtcNow;

        var userId = await dbContext.AppUsers
            .IgnoreQueryFilters()
            .Where(u => u.PasswordResetTokenHash == incomingHash)
            .Select(u => (Guid?)u.Id)
            .FirstOrDefaultAsync(ct);

        // Read under a lock: of two requests with the same link, only one can use it.
        await using var transaction = await SubscriptionBilling.BeginAsync(dbContext, ct);
        if (userId is { } lockId)
            await UserSessions.LockAsync(dbContext, lockId, ct);

        var user = userId is null
            ? null
            : await dbContext.AppUsers
                .IgnoreQueryFilters()
                .FirstOrDefaultAsync(
                    u => u.Id == userId &&
                         u.PasswordResetTokenHash == incomingHash &&
                         u.PasswordResetTokenExpiresAt.HasValue &&
                         u.PasswordResetTokenExpiresAt.Value > now &&
                         u.IsActive,
                    ct);

        if (user is null ||
            user.PasswordResetTokenHash is null ||
            !CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(user.PasswordResetTokenHash),
                Encoding.UTF8.GetBytes(incomingHash)))
        {
            return BadRequest(new ApiResponse<object>(false, "ลิงก์ตั้งรหัสผ่านไม่ถูกต้องหรือหมดอายุแล้ว", null));
        }

        user.PasswordHash = PasswordHasher.HashPassword(request.NewPassword);
        user.PasswordResetTokenHash = null;
        user.PasswordResetTokenExpiresAt = null;

        dbContext.AuditLogs.Add(new AuditLog
        {
            Id = Guid.NewGuid(),
            TenantId = user.TenantId,
            Username = user.Username,
            Action = "ResetPassword",
            EntityName = "AppUser",
            EntityId = user.Id.ToString(),
            Timestamp = now
        });

        await dbContext.SaveChangesAsync(ct);
        if (transaction is not null)
            await transaction.CommitAsync(ct);

        await RememberBrowserAsync(user, ct);

        return Ok(new ApiResponse<object>(true, "ตั้งรหัสผ่านใหม่สำเร็จ กรุณาเข้าสู่ระบบด้วยรหัสผ่านใหม่", null));
    }

}

/// <param name="PlanId">Accepted from older clients and never used.</param>
public record SignupTenantRequest(
    string CompanyName,
    string Username,
    string Password,
    string? DisplayName = null,
    string? TaxId = null,
    string? Email = null,
    string? Phone = null,
    string? Address = null,
    string? BranchName = null,
    Guid? PlanId = null);

/// <param name="SignupUrl">Where new customers sign up when sign-up here is closed. May be missing.</param>
public record AuthClientConfig(bool DemoLoginEnabled, bool SignupEnabled, string? SignupUrl);

public record ForgotPasswordRequest(string? EmailOrUsername = null, string? Email = null);

public record ResetPasswordRequest(string Token, string NewPassword);
