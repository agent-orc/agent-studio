namespace AgentStudio.Diagnostics;

/// <summary>
/// Read route of the memory monitor (AGT-4744). Mapped in every security
/// profile like <see cref="ApiStallEndpoints"/>, because Operations on a
/// networked host is where an operator has to see the warning.
/// </summary>
public static class ApiMemoryEndpoints
{
    public const string Route = "/api/diagnostics/api-memory";

    public static void MapApiMemoryEndpoints(this WebApplication app)
        => app.MapGet(Route, (ApiMemoryMonitor monitor) => Results.Ok(monitor.Snapshot()));
}
