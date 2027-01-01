namespace AgentStudio.Projects;

/// <summary>
/// The step-route writer (AGT-4746) shared by <c>POST /api/projects/{project}/step-routes</c>,
/// its undo and the time-boxed review step moves of quota distribution (AGT-5244). Each write
/// re-plans the project's queued review attempts so they pick up the route.
/// </summary>
public sealed class StepRouteWriter(ProjectSettingsService settings, Action<string> replanQueuedReviews)
{
    internal StepRouteChange Apply(string project, IReadOnlyList<(string Type, string Step)> steps, ScopedRoute route,
        string actor, string? reason, DateTimeOffset now)
    {
        var change = settings.ApplyStepRoutes(project, steps, route, actor, reason, now);
        replanQueuedReviews(project);
        return change;
    }

    internal StepRouteUndo Undo(string project, string id, string actor, DateTimeOffset now)
    {
        var undo = settings.UndoStepRoutes(project, id, actor, now);
        if (undo.Status == StepRouteUndoStatus.Undone) replanQueuedReviews(project);
        return undo;
    }
}
