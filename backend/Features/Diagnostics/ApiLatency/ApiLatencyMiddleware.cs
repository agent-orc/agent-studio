using AgentStudio.Git;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.SignalR;

namespace AgentStudio.Diagnostics;

public sealed class ApiLatencyMiddleware(
    RequestDelegate next, ApiLatencyStore store, TimeProvider clock, ILogger<ApiLatencyMiddleware> logger)
{
    public async Task InvokeAsync(HttpContext context)
    {
        var started = clock.GetTimestamp();
        try
        {
            await next(context);
        }
        finally
        {
            var elapsed = clock.GetElapsedTime(started);
            try
            {
                // The exception handler clears the selected endpoint before writing its error body.
                var endpoint = context.GetEndpoint() ?? context.Features.Get<IExceptionHandlerFeature>()?.Endpoint;
                if (!IsStreaming(context, endpoint))
                {
                    var route = endpoint is RouteEndpoint matched && matched.RoutePattern.RawText is not null
                        ? new RouteDefinition(context.Request.Method.ToUpperInvariant(), GitReadRouteKey.Template(matched))
                        : ApiLatencyStore.Unmatched;
                    store.Record(route, elapsed.TotalMilliseconds);
                }
            }
            catch (Exception error)
            {
                logger.LogWarning(error, "api-latency-record-failed");
            }
        }
    }

    private static bool IsStreaming(HttpContext context, Endpoint? endpoint)
        => context.Response.ContentType?.StartsWith("text/event-stream", StringComparison.OrdinalIgnoreCase) == true
           || context.Response.StatusCode == StatusCodes.Status101SwitchingProtocols
           // SignalR GETs include long polls that intentionally wait for an update.
           || (context.Response.StatusCode is >= 200 and < 300
               && endpoint?.Metadata.GetMetadata<HubMetadata>() is not null
               && (HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsConnect(context.Request.Method)));
}
