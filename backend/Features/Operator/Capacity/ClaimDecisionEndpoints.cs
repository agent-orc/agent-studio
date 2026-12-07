using AgentStudio.Registry;
using AgentStudio.Runner;
using AgentStudio.Security;

namespace AgentStudio.Operator;

/// <summary>
/// AGT-4780: recent claim decisions per runner from <see cref="RemoteClaimDecisionLog"/>,
/// filtered to the caller's readable projects. Read only.
/// </summary>
public static class ClaimDecisionEndpoints
{
    public const int DefaultLimit = 200;
    public const int MaxLimit = 2000;

    public static void MapClaimDecisionEndpoints(this WebApplication app)
    {
        app.MapGet("/api/operator/claim-decisions", (HttpContext context, RemoteClaimDecisionLog decisions,
            ProjectRegistry registry, TimeProvider clock, string? runner, string? card, int? sinceSeconds, int? limit) =>
        {
            if (sinceSeconds is <= 0 || limit is <= 0 or > MaxLimit)
                return Results.BadRequest(new { error = "invalid-query",
                    message = $"sinceSeconds must be positive and limit from 1 to {MaxLimit}." });
            var now = clock.GetUtcNow().UtcDateTime;
            var entries = decisions.Read(runner, sinceSeconds is { } seconds ? now.AddSeconds(-seconds) : null, card,
                project => ProjectAccessAuthorization.AllowsTasks(context, [project], IamPermissions.ProjectRead, registry));
            var take = limit ?? DefaultLimit;
            return Results.Ok(new
            {
                observedAtUtc = now,
                retentionMinutes = (int)RemoteClaimDecisionLog.Retention.TotalMinutes,
                capacityPerRunner = RemoteClaimDecisionLog.CapacityPerRunner,
                truncated = entries.Count > take,
                decisions = entries.Skip(Math.Max(0, entries.Count - take)).ToArray(),
            });
        });
    }
}
