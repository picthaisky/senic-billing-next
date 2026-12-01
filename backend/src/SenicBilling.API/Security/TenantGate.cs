using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Options;
using SenicBilling.Infrastructure.Auth;
using SenicBilling.Infrastructure.Entitlements;

namespace SenicBilling.API.Security;

/// <summary>
/// While entitlements are enforced, the one place that decides whether a signed-in user's tenant may
/// work. Every HTTP request and every live connection goes through it (<see cref="TenantGateMiddleware"/>,
/// <see cref="HubSessions"/>). Nothing is kept between requests, so a new entitlement counts at once.
/// With enforcement off it lets everything through.
/// </summary>
public sealed class TenantGate(IEntitlementService entitlements)
{
    /// <summary>
    /// The only things a signed-in user of a blocked tenant can still do: see who they are, why the
    /// tenant is blocked, how a payment that is already in progress ends, and announcements. Any
    /// other endpoint is refused, including every new one, unless it allows anonymous callers
    /// (sign-in, password reset, provider webhooks, a customer's document and payment pages).
    /// Those work without a token and have their own rules.
    /// </summary>
    public static readonly (string Method, string Route)[] AllowedWhenBlocked =
    [
        ("GET", "api/auth/me"),
        ("GET", "api/subscriptions/current"),
        ("GET", "api/subscriptions/plans"),
        ("GET", "api/subscriptions/status/{subscriptionId:guid}"),
        ("GET", "api/announcements/active"),
        ("GET", "health"),
        ("GET", "api/health")
    ];

    public static bool IsAllowedWhenBlocked(Endpoint endpoint, string method) =>
        endpoint.Metadata.GetMetadata<IAllowAnonymous>() is not null ||
        (endpoint is RouteEndpoint { RoutePattern.RawText: { } route } &&
         AllowedWhenBlocked.Any(a =>
             string.Equals(a.Method, method, StringComparison.OrdinalIgnoreCase) &&
             string.Equals(a.Route, route.Trim('/'), StringComparison.OrdinalIgnoreCase)));

    /// <summary>Why the user's tenant may not work, or null when it may. An error reaches the caller, so it never lets anyone in.</summary>
    public async Task<EntitlementState?> FindBlockAsync(ClaimsPrincipal user, CancellationToken ct)
    {
        // Platform administrators are never stopped, as at sign-in: they must be able to help.
        if (!entitlements.SnapshotMode || PlatformRoles.IsPlatformAdmin(user))
            return null;

        // A token always names a tenant. One that does not gets no access.
        if (!Guid.TryParse(user.FindFirst(PlatformRoles.TenantIdClaim)?.Value, out var tenantId))
            return EntitlementService.StateFromSnapshot(null, DateTime.UtcNow);

        var state = await entitlements.GetStateAsync(tenantId, ct);
        return state.Access.MayWork ? null : state;
    }
}

/// <summary>
/// What the API tells a user whose tenant may not work. The web application shows it on its own page
/// and does not sign the user out, so signing in again cannot become a loop.
/// </summary>
public static class SubscriptionInactive
{
    public static object Body(EntitlementState state, PlatformIntegrationOptions options, bool supportSession = false) => new
    {
        success = false,
        code = supportSession ? EntitlementMessages.SupportReadOnlyCode : EntitlementMessages.SubscriptionInactiveCode,
        message = supportSession ? EntitlementMessages.SupportReadOnly : EntitlementMessages.SubscriptionInactive(state),
        status = state.Status,
        reason = state.BlockedReason,
        validUntil = state.ValidUntil,
        manageUrl = options.ManageLink
    };
}

/// <summary>
/// Says in the log which tenant was stopped and why, so that after enforcement is switched on an
/// operator can list the tenants that were blocked. Once per tenant in ten minutes: a blocked
/// tenant's open pages keep asking.
/// </summary>
public static class BlockedTenantLog
{
    public static readonly TimeSpan Every = TimeSpan.FromMinutes(10);
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, DateTime> Last = new();

    /// <summary>True when the line was written; false when this tenant was reported a moment ago.</summary>
    public static bool Write(ILogger log, Guid tenantId, EntitlementState state, DateTime utcNow)
    {
        if (Last.TryGetValue(tenantId, out var before) && utcNow - before < Every) return false;
        Last[tenantId] = utcNow;
        log.LogWarning("Blocked tenant {TenantId}: {Reason} (status {Status}, valid until {ValidUntil:o}, block after {BlockAfter:o})",
            tenantId, state.BlockedReason ?? "unknown", state.Status ?? "none", state.ValidUntil, state.BlockAfter);
        return true;
    }

    /// <summary>For tests: as if nothing was reported yet.</summary>
    public static void Forget() => Last.Clear();
}

/// <summary>Runs after authentication and before authorization, for every endpoint.</summary>
public sealed class TenantGateMiddleware(RequestDelegate next, ILogger<TenantGateMiddleware> log)
{
    public async Task InvokeAsync(
        HttpContext context, TenantGate gate, IEntitlementService entitlements, IOptions<PlatformIntegrationOptions> options)
    {
        if (entitlements.SnapshotMode &&
            context.User.Identity?.IsAuthenticated == true &&
            context.GetEndpoint() is { } endpoint &&
            !TenantGate.IsAllowedWhenBlocked(endpoint, context.Request.Method) &&
            await gate.FindBlockAsync(context.User, context.RequestAborted) is { } block)
        {
            // Support may look at a blocked tenant, but not change it or stay connected to it.
            var support = PlatformRoles.IsImpersonation(context.User);
            var onlyReads = HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method);
            if (!(support && onlyReads && !context.Request.Path.StartsWithSegments("/hubs")))
            {
                // Not for support looking in: the tenant's own people are the ones who were stopped.
                if (!support && Guid.TryParse(context.User.FindFirst(PlatformRoles.TenantIdClaim)?.Value, out var blockedTenant))
                    BlockedTenantLog.Write(log, blockedTenant, block, DateTime.UtcNow);
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                await context.Response.WriteAsJsonAsync(
                    SubscriptionInactive.Body(block, options.Value, support), context.RequestAborted);
                return;
            }
        }

        await next(context);
    }
}
