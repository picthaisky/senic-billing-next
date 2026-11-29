using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace SenicBilling.API.PlatformIntegration;

/// <summary>
/// Splits traffic between the public port and the internal port and applies the integration
/// API's access checks. It must be the first middleware: it reads the real TCP peer address,
/// before anything (forwarded headers) can replace it.
/// </summary>
public sealed class PlatformAccessMiddleware(
    RequestDelegate next,
    PlatformAccessPolicy policy,
    ILogger<PlatformAccessMiddleware> logger)
{
    public const string AuthorizedItemKey = "PlatformIntegration.Authorized";
    public const string ActorItemKey = "PlatformIntegration.Actor";
    public const string CorrelationItemKey = "PlatformIntegration.CorrelationId";

    public async Task InvokeAsync(HttpContext context)
    {
        var result = policy.Evaluate(
            context.Connection.LocalPort,
            context.Connection.RemoteIpAddress,
            context.Request.Path,
            context.Request.Headers[PlatformAccessPolicy.KeyHeader].ToString());

        switch (result)
        {
            case PlatformAccessResult.NotIntegration:
            case PlatformAccessResult.Health:
                await next(context);
                return;

            case PlatformAccessResult.NotFound:
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;

            case PlatformAccessResult.Unauthorized:
                logger.LogWarning(
                    "Integration API call from {RemoteAddress} rejected: missing or wrong {Header}.",
                    context.Connection.RemoteIpAddress, PlatformAccessPolicy.KeyHeader);
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                context.Response.ContentType = "application/problem+json";
                await context.Response.WriteAsync(JsonSerializer.Serialize(new
                {
                    type = "about:blank",
                    title = "Unauthorized",
                    status = 401,
                    detail = "X-Platform-Key is missing or not valid.",
                    code = "invalid_platform_key"
                }));
                return;
        }

        var actor = Clean(context.Request.Headers[PlatformAccessPolicy.ActorHeader].ToString(), 200);
        var correlationId = Clean(context.Request.Headers[PlatformAccessPolicy.CorrelationHeader].ToString(), 100);
        if (string.IsNullOrEmpty(actor)) actor = "system";
        if (string.IsNullOrEmpty(correlationId)) correlationId = context.TraceIdentifier;

        context.Items[AuthorizedItemKey] = true;
        context.Items[ActorItemKey] = actor;
        context.Items[CorrelationItemKey] = correlationId;
        context.Response.Headers[PlatformAccessPolicy.CorrelationHeader] = correlationId;

        using (logger.BeginScope(new Dictionary<string, object>
               {
                   ["CorrelationId"] = correlationId,
                   ["PlatformActor"] = actor
               }))
        {
            logger.LogInformation(
                "Integration API {Method} {Path} by {PlatformActor} ({CorrelationId})",
                context.Request.Method, context.Request.Path, actor, correlationId);
            await next(context);
        }
    }

    /// <summary>Header values end up in logs and the audit log: keep them printable and bounded.</summary>
    private static string Clean(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        var cleaned = new string(value.Where(c => !char.IsControl(c)).ToArray()).Trim();
        return cleaned.Length <= maxLength ? cleaned : cleaned[..maxLength];
    }
}

/// <summary>
/// Second lock on the integration controller: it answers only when
/// <see cref="PlatformAccessMiddleware"/> has passed the request. Without that mark it is a 404,
/// so the controller cannot be reached if the middleware is ever left out of the pipeline.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public sealed class PlatformAuthorizedAttribute : Attribute, IResourceFilter
{
    public void OnResourceExecuting(ResourceExecutingContext context)
    {
        if (context.HttpContext.Items.TryGetValue(PlatformAccessMiddleware.AuthorizedItemKey, out var mark) &&
            mark is true)
        {
            // The automatic change log (AuditInterceptor) names the current user: for an
            // integration call that is the platform actor. It carries no role and no tenant.
            var actor = context.HttpContext.Items[PlatformAccessMiddleware.ActorItemKey] as string ?? "system";
            var name = $"platform:{actor}";
            context.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.Name, name.Length <= 100 ? name : name[..100])],
                authenticationType: "PlatformKey"));
            return;
        }

        context.Result = new StatusCodeResult(StatusCodes.Status404NotFound);
    }

    public void OnResourceExecuted(ResourceExecutedContext context)
    {
    }
}
