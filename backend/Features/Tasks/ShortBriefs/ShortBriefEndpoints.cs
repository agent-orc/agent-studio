using static AgentStudio.Tasks.TaskEndpointHelpers;

namespace AgentStudio.Tasks;

/// <summary>
/// What the Brief tab shows in Short. <c>Brief</c> is null while there is none for the current brief.
/// <c>Changed</c>: the stored one describes an earlier brief. <c>Waiting</c>: a requested one is being written.
/// <c>CanRequest</c>: a finished card without one; a POST writes it. <c>GaveUp</c>: no try left a stored answer.
/// </summary>
public sealed record ShortBriefResponse(ShortBrief? Brief, bool Changed, bool Waiting, bool CanRequest, bool GaveUp);

public static class ShortBriefEndpoints
{
    public static void MapShortBriefEndpoints(this RouteGroupBuilder group)
    {
        group.MapGet("/{jobId}/short-brief", (string jobId, string? project, string? watchPath,
            TaskScannerService scanner, AgentStudio.Registry.ProjectRegistry projects, ShortBriefRequests requests) =>
            scanner.FindJob(jobId, ResolveWatchPath(projects, project, watchPath)) is { } card
                ? Results.Ok(Respond(card, requests)) : Results.NotFound(new { error = "Job not found" }));

        // Opening the tab of a finished card asks for the missing short brief. Repeating it is safe.
        group.MapPost("/{jobId}/short-brief", (string jobId, string? project, string? watchPath,
            TaskScannerService scanner, AgentStudio.Registry.ProjectRegistry projects, ShortBriefRequests requests) =>
        {
            if (scanner.FindJob(jobId, ResolveWatchPath(projects, project, watchPath)) is not { } card)
                return Results.NotFound(new { error = "Job not found" });
            var response = Respond(card, requests);
            if (!response.CanRequest) return Results.Ok(response);
            requests.Add(card);
            return Results.Ok(response with { Waiting = true, CanRequest = false });
        });
    }

    internal static ShortBriefResponse Respond(TaskInfo card, ShortBriefRequests requests)
    {
        if (ShortBrief.ReadBrief(card) is not { } brief) return new(null, false, false, false, false);
        var hash = ShortBrief.Hash(brief);
        return ShortBriefPolicy.Respond(ShortBrief.Read(card.FolderPath), hash, ShortBriefPolicy.IsFinished(card.State),
            card.Fixture, requests.Served, requests.IsWaiting(card.TaskKey), requests.GaveUp(card, hash));
    }
}
