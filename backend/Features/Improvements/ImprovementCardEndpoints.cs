namespace AgentStudio.Improvements;

/// <summary>
/// <c>PUT</c> and <c>DELETE /api/tasks/{jobId}/improvement</c> (AGT-5422): the
/// loss a card should reduce and its target. The rights are those of the tags.
/// </summary>
internal static class ImprovementCardEndpoints
{
    internal static void MapCardImprovement(RouteGroupBuilder group)
    {
        group.MapPut("/{jobId}/improvement", (string jobId, string? project, string? watchPath, SetImprovementRequest? request,
            TaskScannerService scanner, ProjectRegistry projects, ImprovementEffectService improvements) =>
            scanner.FindJob(jobId, TaskEndpointHelpers.ResolveWatchPath(projects, project, watchPath)) is { } card
                ? Answer(improvements.Save(card, projects.FindByStorageLocation(card.WatchPath)?.Id, request))
                : Results.NotFound());

        group.MapDelete("/{jobId}/improvement", (string jobId, string? project, string? watchPath,
            TaskScannerService scanner, ProjectRegistry projects, ImprovementEffectService improvements) =>
            scanner.FindJob(jobId, TaskEndpointHelpers.ResolveWatchPath(projects, project, watchPath)) is { } card
                ? Answer(improvements.Clear(card))
                : Results.NotFound());
    }

    private static IResult Answer(ImprovementSaveOutcome outcome) => outcome.Status switch
    {
        ImprovementSaveStatus.Saved => Results.Ok(new { improvement = outcome.Improvement }),
        ImprovementSaveStatus.Refused => Results.BadRequest(outcome.Refusal),
        ImprovementSaveStatus.Fixed => Results.Conflict(new
        {
            error = "improvement-fixed",
            message = "The card is live, so its improvement can no longer change.",
        }),
        _ => TaskCrudEndpoints.TaskWriteError(outcome.Write),
    };
}
