namespace AgentStudio.Deploy;

/// <param name="ReleaseId">The version the person saw, so a Beta that changed meanwhile is not released.</param>
public sealed record BetaReleaseRequest(string? ReleaseId);

internal static class BetaReleaseEndpoints
{
    internal static void MapBetaReleaseEndpoints(this RouteGroupBuilder project)
    {
        // 204 when the project has no Beta and Master.
        project.MapGet("/beta-release", (HttpContext context, string projectName, BetaReleaseService releases) =>
            releases.Find(projectName) is not { } record ? DeployEndpoints.UnknownProject(projectName)
                : releases.View(record, DeployEndpoints.Actor(context, record.DisplayName)) is { } view
                    ? Results.Ok(view) : Results.NoContent());

        project.MapPost("/beta-release", async (HttpContext context, string projectName, BetaReleaseRequest request,
            BetaReleaseService releases, CancellationToken ct) =>
        {
            if (releases.Find(projectName) is not { } record) return DeployEndpoints.UnknownProject(projectName);
            if (string.IsNullOrWhiteSpace(request.ReleaseId))
                return Results.BadRequest(new { error = "releaseId is required." });
            try
            {
                var outcome = await releases.ReleaseAsync(record, request.ReleaseId,
                    DeployEndpoints.Actor(context, record.DisplayName), ct);
                return DeployEndpoints.RespondApproval(context, outcome);
            }
            catch (DeployQuotaRefusedException exception)
            {
                return Results.Conflict(new { error = exception.Message, reason = "quota" });
            }
        })
            .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Start);
    }
}
