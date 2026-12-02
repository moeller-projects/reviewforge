using Microsoft.AspNetCore.Antiforgery;
using Microsoft.Extensions.Options;

namespace ReviewForge.Service;

/// <summary>
/// Authoritative API-key enforcement for the /reviews route group. Lives on endpoint
/// metadata so auth matching cannot diverge from routing (route matching is
/// case-insensitive; the former middleware's ordinal path check was bypassable).
/// Fails closed: no configured keys and no explicit development opt-out → 503.
/// </summary>
public sealed class ApiKeyEndpointFilter(
    IOptions<ApiKeyOptions> options,
    IHostEnvironment environment,
    ILogger<ApiKeyEndpointFilter> logger) : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        if (!http.Request.Headers.ContainsKey(ApiKeyOptions.HeaderName)
            && http.GetEndpoint()?.Metadata.GetMetadata<DashboardSessionAccess>() is not null
            && http.User.Identity?.IsAuthenticated == true
            && http.RequestServices.GetRequiredService<DashboardSessions>().IsValid(http.User))
        {
            if (HttpMethods.IsPost(http.Request.Method)
                && !await DashboardHosting.ValidCsrf(http, http.RequestServices.GetRequiredService<IAntiforgery>()))
                return Results.BadRequest();
            return await next(context);
        }

        if (ApiKeyGate.Evaluate(options.Value, environment, http.Request) is { } rejection)
        {
            if (rejection.Status == StatusCodes.Status503ServiceUnavailable)
            {
                logger.LogError("no API keys configured; refusing /reviews request (fail closed)");
            }
            else
            {
                logger.LogWarning("rejected {Method} {Path}: missing or invalid API key",
                    context.HttpContext.Request.Method, context.HttpContext.Request.Path);
                context.HttpContext.Response.Headers.WWWAuthenticate = "ApiKey";
            }

            return Results.Json(new {error = rejection.Error}, statusCode: rejection.Status);
        }

        return await next(context);
    }
}