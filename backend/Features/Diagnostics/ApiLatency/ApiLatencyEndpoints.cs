namespace AgentStudio.Diagnostics;

internal static class ApiLatencyEndpoints
{
    internal const string Route = "/api/diagnostics/api-latency";

    internal static void MapApiLatencyEndpoints(this WebApplication app)
        => app.MapGet(Route, (HttpContext context, ApiLatencyStore store, ApiLatencyMonitor monitor, TimeProvider clock) =>
        {
            var asOfUtc = clock.GetUtcNow();
            var (lastHour, last24Hours) = store.Read(asOfUtc);
            var (checkedAtUtc, warnings) = monitor.Read();
            context.Response.Headers.CacheControl = "no-store";
            return Results.Ok(new { asOfUtc, checkedAtUtc, lastHour, last24Hours, warnings });
        });
}
