namespace AgentStudio.Improvements;

/// <summary>
/// <c>PUT</c> and <c>DELETE /api/tasks/{jobId}/improvement</c> (AGT-5422): the
/// loss a card should reduce and its target, and <c>PUT .../improvement/lesson</c>
/// (AGT-5598): the decision after its check. The rights are those of the tags.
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

        group.MapPut("/{jobId}/improvement/lesson", (string jobId, string? project, string? watchPath, SetImprovementLessonRequest? request,
            HttpContext context, TaskScannerService scanner, ProjectRegistry projects, ImprovementLessonService lessons) =>
            scanner.FindJob(jobId, TaskEndpointHelpers.ResolveWatchPath(projects, project, watchPath)) is { } card
                ? Answer(lessons.Save(card, request, TaskCrudEndpoints.OperatorActor(context), replace: true))
                : Results.NotFound());
    }

    private static IResult Answer(ImprovementLessonOutcome outcome) => outcome.Status switch
    {
        ImprovementLessonStatus.Saved => Results.Ok(new { lesson = outcome.Lesson }),
        ImprovementLessonStatus.Refused => Results.BadRequest(new { error = outcome.Error }),
        ImprovementLessonStatus.NotClosed => Results.Conflict(new
        {
            error = "improvement-not-closed",
            message = "The check of this card is not closed, so it has no result to decide about.",
        }),
        _ => TaskCrudEndpoints.TaskWriteError(outcome.Write),
    };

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
