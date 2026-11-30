using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using SenicBilling.API.Hubs;
using SenicBilling.Application.Interfaces;
using SenicBilling.Domain.Entities;
using SenicBilling.Infrastructure.Auth;
using SenicBilling.Infrastructure.Data;
using Testcontainers.PostgreSql;

namespace SenicBilling.Tests.TestSupport;

/// <summary>Answers in the payment gateway's place. A charge that was not set up is unknown to it.</summary>
public sealed class FakePaymentGateway : IPaymentService
{
    private readonly Dictionary<string, PaymentChargeLookup> _charges = [];
    private int _lookups;
    private int _created;

    public int Lookups => _lookups;
    public int Created => _created;
    public string NextChargeId { get; set; } = "chrg_test_next";

    public FakePaymentGateway Paid(string id, long satang, string currency = "THB", long refunded = 0) =>
        Set(id, PaymentChargeLookup.Found(new PaymentCharge(id, "successful", true, satang, currency, refunded)));

    public FakePaymentGateway Set(string id, PaymentChargeLookup lookup)
    {
        _charges[id] = lookup;
        return this;
    }

    public Task<(string ChargeId, string QrCodeUrl)> CreatePromptPayChargeAsync(decimal amount, string referenceId, string returnUrl = "")
    {
        Interlocked.Increment(ref _created);
        return Task.FromResult((NextChargeId, "https://example.test/qr.png"));
    }

    public Task<PaymentChargeLookup> GetChargeAsync(string chargeId, CancellationToken ct = default)
    {
        Interlocked.Increment(ref _lookups);
        return Task.FromResult(_charges.GetValueOrDefault(chargeId, PaymentChargeLookup.NotFound));
    }
}

public sealed class SilentHub : IHubContext<SenicBillingHub>, IHubClients, IClientProxy
{
    IHubClients IHubContext<SenicBillingHub>.Clients => this;
    IGroupManager IHubContext<SenicBillingHub>.Groups => throw new NotSupportedException();
    public IClientProxy All => this;
    public IClientProxy AllExcept(IReadOnlyList<string> excludedConnectionIds) => this;
    public IClientProxy Client(string connectionId) => this;
    public IClientProxy Clients(IReadOnlyList<string> connectionIds) => this;
    public IClientProxy Group(string groupName) => this;
    public IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => this;
    public IClientProxy Groups(IReadOnlyList<string> groupNames) => this;
    public IClientProxy User(string userId) => this;
    public IClientProxy Users(IReadOnlyList<string> userIds) => this;
    public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default) => Task.CompletedTask;
}

public sealed class SilentLine : ILineNotifyService
{
    public Task<bool> SendNotificationAsync(string accessToken, string message, CancellationToken ct = default) => Task.FromResult(true);
    public Task<bool> PushMessageAsync(string channelAccessToken, string to, string message, CancellationToken ct = default) => Task.FromResult(true);
    public Task<bool> ReplyMessageAsync(string channelAccessToken, string replyToken, string message, CancellationToken ct = default) => Task.FromResult(true);

    /// <summary>How many messages a tenant would have received.</summary>
    public int Sent { get; private set; }

    public Task<bool> NotifyTenantAsync(Tenant tenant, string message, CancellationToken ct = default)
    {
        Sent++;
        return Task.FromResult(true);
    }
}

/// <summary>Keeps the link of every payment reminder. A test can do something while one is sent.</summary>
public sealed class FakeEmail : IEmailService
{
    public List<string> Links { get; } = [];
    public Func<Task>? WhileSending { get; set; }

    private readonly List<(string To, string Body)> _sent = [];

    /// <summary>Other mail, such as password reset links.</summary>
    public IReadOnlyList<(string To, string Body)> Sent
    {
        get { lock (_sent) return [.. _sent]; }
    }

    public Task SendEmailAsync(string to, string subject, string body, CancellationToken ct = default)
    {
        lock (_sent) _sent.Add((to, body));
        return Task.CompletedTask;
    }
    public Task SendDocumentLinkAsync(string to, string customerName, string documentNumber, string link, CancellationToken ct = default) => Task.CompletedTask;

    public async Task SendPaymentReminderAsync(
        string to, string customerName, string documentNumber, decimal amount, DateTime dueDate, string paymentLink, CancellationToken ct = default)
    {
        Links.Add(paymentLink);
        if (WhileSending is not null) await WhileSending();
    }
}

/// <summary>Keeps every log line, so a test can check both the warning and that no secret is in it.</summary>
public sealed class LogRecorder : ILogger, ILoggerProvider
{
    private readonly List<(LogLevel Level, string Text)> _entries = [];

    public IReadOnlyList<(LogLevel Level, string Text)> Entries
    {
        get { lock (_entries) return [.. _entries]; }
    }

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        lock (_entries) _entries.Add((logLevel, formatter(state, exception) + exception));
    }

    public ILogger CreateLogger(string categoryName) => this;
    public void Dispose() { }
}

public static class SecurityTestHelpers
{
    public static SenicBillingDbContext InMemory() =>
        new(new DbContextOptionsBuilder<SenicBillingDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    public static ClaimsPrincipal Principal(Guid tenantId, string? role, bool impersonated = false)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.Name, "tester"),
            new("id", Guid.NewGuid().ToString()),
            new(PlatformRoles.TenantIdClaim, tenantId.ToString())
        };
        if (role is not null) claims.Add(new Claim(ClaimTypes.Role, role));
        if (impersonated) claims.Add(new Claim(PlatformRoles.ImpersonatedByClaim, "operator"));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "Test"));
    }

    public static T As<T>(this T controller, Guid tenantId, string role = "Admin", IServiceProvider? services = null)
        where T : ControllerBase
    {
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = Principal(tenantId, role),
                RequestServices = services ?? new ServiceCollection().BuildServiceProvider()
            }
        };
        return controller;
    }

    /// <summary>What Omise sends. The status is there to show that it is ignored.</summary>
    public static JsonElement ChargeComplete(object? id, object? extra = null) =>
        JsonSerializer.SerializeToElement(new
        {
            key = "charge.complete",
            data = new { id, status = "successful", paid = true, amount = 1, metadata = extra, description = extra?.ToString() }
        });

    public static int StatusOf(IActionResult result) => result switch
    {
        ObjectResult o => o.StatusCode ?? 200,
        StatusCodeResult s => s.StatusCode,
        ForbidResult => 403,
        _ => throw new InvalidOperationException(result.GetType().Name)
    };

    public static JsonElement Body(IActionResult result) =>
        JsonSerializer.SerializeToElement(((ObjectResult)result).Value);
}

/// <summary>
/// One real PostgreSQL server (the version production uses) for all tests of the collection, and
/// for each test its own copy of a database on which every migration ran.
/// </summary>
public sealed class PostgresServer : IAsyncLifetime
{
    private readonly PostgreSqlContainer _container =
        new PostgreSqlBuilder("postgres:16-alpine").WithCommand("-c", "max_connections=300").Build();

    private const string Template = "migrated_template";

    public async Task InitializeAsync()
    {
        await _container.StartAsync();
        await ExecuteAsync("postgres", $"CREATE DATABASE {Template}");
        await using (var db = Context(ConnectionString(Template)))
            await db.Database.MigrateAsync();
        NpgsqlConnection.ClearAllPools(); // a template must have no open connection
    }

    public Task DisposeAsync() => _container.DisposeAsync().AsTask();

    /// <summary>A database with every migration applied.</summary>
    public async Task<string> CreateDatabaseAsync() => await CreateAsync($" TEMPLATE {Template}");

    public async Task<string> CreateEmptyDatabaseAsync() => await CreateAsync(string.Empty);

    public static SenicBillingDbContext Context(string connectionString) =>
        new(new DbContextOptionsBuilder<SenicBillingDbContext>()
            .UseNpgsql(connectionString, o => o.MigrationsAssembly("SenicBilling.Infrastructure"))
            .Options);

    private async Task<string> CreateAsync(string options)
    {
        // Every database has its own pool. Idle connections to the earlier ones would fill the server.
        NpgsqlConnection.ClearAllPools();
        var name = "test_" + Guid.NewGuid().ToString("N");
        await ExecuteAsync("postgres", $"CREATE DATABASE {name}{options}");
        return ConnectionString(name);
    }

    private string ConnectionString(string database) =>
        new NpgsqlConnectionStringBuilder(_container.GetConnectionString())
        {
            Database = database,
            MaxPoolSize = 30
        }.ConnectionString;

    private async Task ExecuteAsync(string database, string sql)
    {
        await using var connection = new NpgsqlConnection(ConnectionString(database));
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}

[CollectionDefinition(Name)]
public sealed class PostgresCollection : ICollectionFixture<PostgresServer>
{
    public const string Name = "PostgreSQL";
}
