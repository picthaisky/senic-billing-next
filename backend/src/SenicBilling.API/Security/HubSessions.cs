using System.Collections.Concurrent;
using System.Security.Claims;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;
using SenicBilling.Infrastructure.Auth;
using SenicBilling.Infrastructure.Data;
using SenicBilling.Infrastructure.Entitlements;

namespace SenicBilling.API.Security;

/// <summary>
/// A live connection can stay open for hours after its token was checked. So every open connection
/// is kept here and checked again: when it opens, before each call, and every few seconds
/// (<see cref="HubSessionMonitor"/>). One whose user has changed, or whose tenant may no longer
/// work, is closed. The client's next attempt to connect is then refused like any other request.
/// </summary>
public sealed class HubSessions(IServiceScopeFactory scopes, ILogger<HubSessions> logger)
{
    private sealed record Connection(ClaimsPrincipal User, UserSessions.Claimed? Claimed, Action Abort);

    private readonly ConcurrentDictionary<string, Connection> _connections = new();

    public int Count => _connections.Count;

    /// <returns>False when the connection must not be used. It has then been closed.</returns>
    public async Task<bool> AddAsync(HubCallerContext context)
    {
        // Added before it is checked: a change after the check is found by the next round.
        var user = context.User ?? new ClaimsPrincipal();
        _connections[context.ConnectionId] = new Connection(user, UserSessions.Read(user), context.Abort);
        return await CheckAsync(context);
    }

    public void Remove(HubCallerContext context) => _connections.TryRemove(context.ConnectionId, out _);

    /// <returns>False when the connection must not be used. It has then been closed.</returns>
    public async Task<bool> CheckAsync(HubCallerContext context)
    {
        if (_connections.TryGetValue(context.ConnectionId, out var connection) &&
            (await FindEndedAsync([connection], context.ConnectionAborted)).Count == 0)
            return true;

        context.Abort();
        return false;
    }

    /// <summary>Checks every open connection and closes those that must end.</summary>
    public async Task CloseEndedAsync(CancellationToken ct)
    {
        var connections = _connections.Values.ToList();
        if (connections.Count == 0) return;

        foreach (var ended in await FindEndedAsync(connections, ct))
            ended.Abort();
    }

    public void CloseAll()
    {
        foreach (var connection in _connections.Values)
            connection.Abort();
    }

    private async Task<List<Connection>> FindEndedAsync(List<Connection> connections, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<SenicBillingDbContext>();
        var gate = scope.ServiceProvider.GetRequiredService<TenantGate>();
        var options = scope.ServiceProvider.GetRequiredService<IOptions<PlatformIntegrationOptions>>().Value;

        // One query for all users, and one for each tenant, however many connections they have.
        var stored = await UserSessions.LoadAsync(
            db, connections.Select(c => c.Claimed?.UserId).OfType<Guid>().Distinct().ToList(), ct);
        var blocked = new Dictionary<(Guid? Tenant, bool PlatformAdmin), bool>();

        var ended = new List<Connection>();
        foreach (var connection in connections)
        {
            if (connection.Claimed is not { } claimed ||
                !UserSessions.IsCurrent(claimed, stored.GetValueOrDefault(claimed.UserId)) ||
                UserSessions.IsSupportSessionTooOld(connection.User, options, DateTimeOffset.UtcNow))
            {
                ended.Add(connection);
                continue;
            }

            var key = (claimed.TenantId, PlatformRoles.IsPlatformAdmin(connection.User));
            if (!blocked.TryGetValue(key, out var isBlocked))
                blocked[key] = isBlocked = await gate.FindBlockAsync(connection.User, ct) is not null;
            if (isBlocked) ended.Add(connection);
        }

        if (ended.Count > 0)
            logger.LogInformation("Closing {Count} live connections whose session or subscription has ended", ended.Count);
        return ended;
    }
}

/// <summary>Applies <see cref="HubSessions"/> to every hub.</summary>
public sealed class HubSessionFilter(HubSessions sessions) : IHubFilter
{
    public async Task OnConnectedAsync(HubLifetimeContext context, Func<HubLifetimeContext, Task> next)
    {
        try
        {
            if (!await sessions.AddAsync(context.Context)) return;
            context.Context.Items[Accepted] = true;
            await next(context);
        }
        catch
        {
            sessions.Remove(context.Context); // after an error here, OnDisconnectedAsync is not called
            throw;
        }
    }

    private const string Accepted = "session.accepted";

    public async ValueTask<object?> InvokeMethodAsync(
        HubInvocationContext invocationContext, Func<HubInvocationContext, ValueTask<object?>> next)
    {
        if (!await sessions.CheckAsync(invocationContext.Context))
            throw new HubException("This session has ended.");
        return await next(invocationContext);
    }

    public async Task OnDisconnectedAsync(
        HubLifetimeContext context, Exception? exception, Func<HubLifetimeContext, Exception?, Task> next)
    {
        sessions.Remove(context.Context);
        if (context.Context.Items.ContainsKey(Accepted)) // otherwise the hub never saw it connect
            await next(context, exception);
    }
}

/// <summary>Closes live connections that must end, within a few seconds of the change.</summary>
public sealed class HubSessionMonitor(
    HubSessions sessions,
    IOptions<PlatformIntegrationOptions> options,
    ILogger<HubSessionMonitor> logger) : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(Interval, stoppingToken);
                await sessions.CloseEndedAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                // While entitlements are enforced, a connection that cannot be checked must not stay
                // open. The web application connects again by itself when the check works again.
                logger.LogError(ex, "Open live connections could not be checked");
                if (options.Value.EnforceEntitlements) sessions.CloseAll();
            }
        }
    }
}
