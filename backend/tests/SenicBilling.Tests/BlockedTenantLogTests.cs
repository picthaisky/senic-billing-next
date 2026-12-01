using Microsoft.Extensions.Logging;
using SenicBilling.API.Security;
using SenicBilling.Infrastructure.Entitlements;
using Xunit;

namespace SenicBilling.Tests;

/// <summary>The log line that names a tenant the entitlement stopped (TenantGate.cs).</summary>
public class BlockedTenantLogTests
{
    private sealed class Lines : ILogger
    {
        public List<(LogLevel Level, string Text)> Written { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Written.Add((level, formatter(state, exception)));
    }

    [Fact]
    public void A_blocked_tenant_is_named_with_the_reason_once_in_ten_minutes()
    {
        BlockedTenantLog.Forget();
        var log = new Lines();
        var (first, second) = (Guid.NewGuid(), Guid.NewGuid());
        var noEntitlement = EntitlementService.StateFromSnapshot(null, DateTime.UtcNow);
        var start = new DateTime(2026, 12, 1, 3, 0, 0, DateTimeKind.Utc);

        Assert.True(BlockedTenantLog.Write(log, first, noEntitlement, start));
        // Its open pages keep asking: not a line for each request.
        Assert.False(BlockedTenantLog.Write(log, first, noEntitlement, start.AddMinutes(9)));
        // Another tenant is its own line.
        Assert.True(BlockedTenantLog.Write(log, second, noEntitlement, start.AddMinutes(1)));
        // Still blocked later: said again, so a log read for the last hour has it.
        Assert.True(BlockedTenantLog.Write(log, first, noEntitlement, start.AddMinutes(10)));

        Assert.Equal(3, log.Written.Count);
        Assert.All(log.Written, line => Assert.Equal(LogLevel.Warning, line.Level));
        Assert.StartsWith($"Blocked tenant {first}: {EntitlementState.ReasonMissing}", log.Written[0].Text);
        Assert.Contains(second.ToString(), log.Written[1].Text);
    }
}
