using System.Text;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using SenicBilling.Infrastructure.Services;
using SenicBilling.Domain.Interfaces;
using SenicBilling.Infrastructure.Auth;
using SenicBilling.Infrastructure.Data;
using SenicBilling.Infrastructure.Entitlements;
using SenicBilling.Application.Interfaces;
using SenicBilling.Infrastructure.HealthChecks;
using SenicBilling.API.Extensions;
using SenicBilling.API.Hubs;
using SenicBilling.API.PlatformIntegration;
using SenicBilling.API.Security;
using SenicBilling.API.Services;
using Minio;

var builder = WebApplication.CreateBuilder(args);

// ──────────────────────────────────────────────
// senic-tenants-platform integration: options, entitlement service, internal port
// ──────────────────────────────────────────────
builder.AddPlatformIntegration();

// ──────────────────────────────────────────────
// Database (PostgreSQL via EF Core 10)
// ──────────────────────────────────────────────
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<SenicBilling.Infrastructure.Data.Interceptors.AuditInterceptor>();

builder.Services.AddDbContext<SenicBillingDbContext>((sp, options) =>
{
    options.UseNpgsql(
        DatabaseConnection.Resolve(builder.Configuration),
        npgsqlOptions => npgsqlOptions.MigrationsAssembly("SenicBilling.Infrastructure")
    );
    
    var interceptor = sp.GetRequiredService<SenicBilling.Infrastructure.Data.Interceptors.AuditInterceptor>();
    options.AddInterceptors(interceptor);
});

// ──────────────────────────────────────────────
// Authentication (JWT)
// ──────────────────────────────────────────────
var jwtSettings = builder.Configuration.GetSection("JwtSettings");
// A missing, short or publicly known key is never used: a random one takes its place for this
// process. JwtTokenService reads the same setting, so signing and validation always agree.
var jwtKeyProblem = JwtSigningKey.EnsureUsable(builder.Configuration, builder.Environment.IsDevelopment());
var secretKey = jwtSettings["SecretKey"]!;

builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidateAudience = true,
            ValidateLifetime = true,
            ValidateIssuerSigningKey = true,
            ValidIssuer = jwtSettings["Issuer"] ?? "SenicBillingNext",
            ValidAudience = jwtSettings["Audience"] ?? "SenicBillingNextClient",
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(secretKey)),
            ClockSkew = TimeSpan.Zero
        };

        // Support SignalR authentication via query string
        options.Events = new JwtBearerEvents
        {
            OnMessageReceived = context =>
            {
                var accessToken = context.Request.Query["access_token"];
                var path = context.HttpContext.Request.Path;
                if (!string.IsNullOrEmpty(accessToken) && path.StartsWithSegments("/hubs"))
                {
                    context.Token = accessToken;
                }
                return Task.CompletedTask;
            },
            // Before any policy, role attribute, hub or permission check reads the token. It also
            // ends the sessions of a user whose password, role or active flag has changed.
            OnTokenValidated = SessionValidation.ValidateAsync
        };
    });

builder.Services.AddAuthorizationBuilder()
    .AddPolicy("PlatformAdmin", policy => policy.RequireAssertion(ctx => ctx.User.IsPlatformAdmin()));
builder.Services.AddSingleton<Microsoft.AspNetCore.Authorization.IAuthorizationPolicyProvider, SenicBilling.Infrastructure.Auth.PermissionPolicyProvider>();
builder.Services.AddScoped<Microsoft.AspNetCore.Authorization.IAuthorizationHandler, SenicBilling.Infrastructure.Auth.PermissionAuthorizationHandler>();

// ──────────────────────────────────────────────
// Services (DI Registration)
// ──────────────────────────────────────────────
builder.Services.AddScoped<JwtTokenService>();
builder.Services.AddScoped<IDocumentNumberGeneratorService, DocumentNumberGeneratorService>();
builder.Services.AddScoped<IPushNotificationService, PushNotificationService>();
builder.Services.AddScoped<IPaymentService, OmisePaymentService>();
builder.Services.AddScoped<IEmailService, SmtpEmailService>();
builder.Services.AddScoped<IAIAssistantService, GeminiAIAssistantService>();
builder.Services.AddScoped<IPdfService, QuestPdfService>();
builder.Services.AddHttpClient<ILineNotifyService, LineNotifyService>();
builder.Services.AddScoped<IInventoryService, InventoryService>();
builder.Services.AddScoped<IAccountingService, AccountingService>();
builder.Services.AddScoped<DevelopmentDataSeeder>();
builder.Services.AddScoped<TenantGate>();

// Limits for sign-in, password reset and sign-up. They are kept in this process's memory.
builder.Services.Configure<AuthThrottleOptions>(builder.Configuration.GetSection(AuthThrottleOptions.SectionName));
builder.Services.AddSingleton<AuthThrottle>();
builder.Services.AddSingleton<KnownBrowser>();
builder.Services.AddSingleton<PasswordResetQueue>();

// ──────────────────────────────────────────────
// Background Jobs (Hosted Services)
// ──────────────────────────────────────────────
builder.Services.AddHostedService<SenicBilling.Infrastructure.BackgroundJobs.RecurringInvoiceWorker>();
builder.Services.AddHostedService<SenicBilling.Infrastructure.BackgroundJobs.OverdueMonitorWorker>();
builder.Services.AddHostedService<PasswordResetWorker>();

// MinIO Storage
var minioEndpoint = builder.Configuration["Minio:Endpoint"] ?? "localhost:9000";
// No built-in credentials: see StorageCredentials.
var storageCredentials = SenicBilling.Infrastructure.Storage.StorageCredentials.Resolve(builder.Configuration);

builder.Services.AddMinio(configureClient => configureClient
    .WithEndpoint(minioEndpoint)
    .WithCredentials(storageCredentials.AccessKey, storageCredentials.SecretKey)
    .Build());

builder.Services.AddScoped<SenicBilling.Application.Interfaces.IStorageService, SenicBilling.Infrastructure.Storage.MinioStorageService>();

// ──────────────────────────────────────────────
// Health Checks & Monitoring
// ──────────────────────────────────────────────
builder.Services.AddHealthChecks()
    .AddNpgSql(
        DatabaseConnection.Resolve(builder.Configuration),
        name: "Database")
    .AddCheck<MinioHealthCheck>("MinIO");

builder.Services.AddHostedService<SystemMonitorService>();

// ──────────────────────────────────────────────
// SignalR
// ──────────────────────────────────────────────
builder.Services.AddSingleton<HubSessions>();
builder.Services.AddSingleton<HubSessionFilter>();
builder.Services.AddSignalR(options => options.AddFilter<HubSessionFilter>());
builder.Services.AddHostedService<HubSessionMonitor>();

// ──────────────────────────────────────────────
// CORS (for React frontend)
// ──────────────────────────────────────────────
var configuredCorsOrigins = new[]
    {
        "http://localhost:5173",
        "http://localhost:5174",
        "http://localhost:4173",
        "http://localhost:3000",
        "http://localhost:8810",
        "http://localhost:8811",
        builder.Configuration["App:FrontendBaseUrl"],
        builder.Configuration["App:AdminBaseUrl"]
    }
    .Concat(builder.Configuration.GetSection("App:CorsOrigins").Get<string[]>() ?? [])
    .Where(origin => !string.IsNullOrWhiteSpace(origin))
    .Select(origin => origin!.Trim().TrimEnd('/'))
    .Distinct(StringComparer.OrdinalIgnoreCase)
    .ToArray();

builder.Services.AddCors(options =>
{
    options.AddPolicy("AllowFrontend", policy =>
    {
        policy.WithOrigins(configuredCorsOrigins)
            .AllowAnyHeader()
            .AllowAnyMethod()
            .AllowCredentials();
    });
});

// ──────────────────────────────────────────────
// Controllers & JSON
// ──────────────────────────────────────────────
builder.Services.AddControllers()
    .AddJsonOptions(options =>
    {
        options.JsonSerializerOptions.PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase;
        options.JsonSerializerOptions.DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull;
        options.JsonSerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter());
    });

// ──────────────────────────────────────────────
// Swagger / OpenAPI
// ──────────────────────────────────────────────
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

var app = builder.Build();

if (jwtKeyProblem != JwtKeyProblem.None)
{
    // The key itself is never logged.
    app.Logger.Log(
        app.Environment.IsDevelopment() ? LogLevel.Information : LogLevel.Critical,
        "JwtSettings:SecretKey (JWT_SECRET) is not usable: {Problem}. A random key is used until this process stops, so every restart signs all users out, and several instances cannot share sign-ins. Set a private random key of at least {MinimumBytes} bytes.",
        jwtKeyProblem, JwtSigningKey.MinimumBytes);
}

if (!storageCredentials.Configured)
{
    app.Logger.LogWarning("Minio:AccessKey and Minio:SecretKey (MINIO_ROOT_USER, MINIO_ROOT_PASSWORD) are not both set: attachments and logos in storage do not work until they are.");
}

SelfSignup.LogProblems(app.Configuration, app.Logger);
foreach (var problem in SenicBilling.API.PlatformIntegration.PlatformAccessPolicy.Problems(
             app.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<SenicBilling.Infrastructure.Entitlements.PlatformIntegrationOptions>>().Value))
{
    app.Logger.LogError("The tenants platform cannot reach this product: {Problem}", problem);
}

// ──────────────────────────────────────────────
// Middleware Pipeline
// ──────────────────────────────────────────────
using (var scope = app.Services.CreateScope())
{
    var dbContext = scope.ServiceProvider.GetRequiredService<SenicBillingDbContext>();
    dbContext.Database.Migrate();

    var seeder = scope.ServiceProvider.GetRequiredService<DevelopmentDataSeeder>();
    await seeder.EnsureSubscriptionPlansAsync();

    await SelfSignup.LogMissingPlanAsync(
        dbContext,
        app.Configuration,
        EntitlementService.Resolve(scope.ServiceProvider, dbContext).SnapshotMode,
        app.Logger);

    await SeededOwnerAdmin.Default.ApplyBootstrapAsync(
        dbContext,
        builder.Configuration[SeededOwnerAdmin.BootstrapPasswordKey],
        app.Environment.IsDevelopment(),
        app.Logger);

    if (app.Environment.IsDevelopment())
    {
        await seeder.SeedAsync();
    }
}

// Must stay first: it decides by the real TCP peer and local port, before forwarded headers
// can rewrite the remote address. Public port: /internal/* does not exist. Internal port:
// only the integration API (allow-list + service key) and /health exist.
app.UseMiddleware<PlatformAccessMiddleware>();

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

app.UseForwardedHeaders(new ForwardedHeadersOptions
{
    ForwardedHeaders = Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedFor | Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedProto
});

app.UseCors("AllowFrontend");
app.UseAuthentication();
// While entitlements are enforced: one check for every endpoint, so a new one is covered as well.
app.UseMiddleware<TenantGateMiddleware>();
app.UseAuthorization();
// The running build is in the X-App-Version header (docs/operations-release-notes.md).
app.MapHealthChecks("/health", AppVersion.HealthOptions());
app.MapHealthChecks("/api/health", AppVersion.HealthOptions());
app.MapControllers();
// While entitlements are enforced, a live connection ends when its token does.
var enforceEntitlements = app.Services
    .GetRequiredService<Microsoft.Extensions.Options.IOptions<PlatformIntegrationOptions>>().Value.EnforceEntitlements;
app.MapHub<SenicBillingHub>("/hubs/billing", o => o.CloseOnAuthenticationExpiration = enforceEntitlements);

app.Run();
