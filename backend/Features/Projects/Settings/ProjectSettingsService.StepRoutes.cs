using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Projects;

public enum StepRouteUndoStatus { Undone, AlreadyUndone, NotFound, TargetChanged }

/// <summary>The outcome of one step route undo; <c>Changed</c> names the steps edited since the change.</summary>
public sealed record StepRouteUndo(StepRouteUndoStatus Status, StepRouteChange? Change = null,
    IReadOnlyList<string>? Changed = null);

/// <summary>
/// AGT-4746: an operator sets the route of several review steps of one project
/// at once and can undo it. Each change keeps the values it replaced in
/// <see cref="ProjectSettings.StepRouteChanges"/>; undo restores them while no
/// later write touched the steps.
/// </summary>
public partial class ProjectSettingsService
{
    /// <summary>How many step route changes a project keeps for undo.</summary>
    internal const int StepRouteChangeLimit = 50;

    /// <summary>The current step route of each step; the endpoint shows it before a change.</summary>
    internal IReadOnlyList<StepRouteSnapshot> PreviewStepRoutes(string project, IReadOnlyList<(string Type, string Step)> steps)
    {
        var settings = Get(project);
        return steps.Select(step => ReadStepRoute(settings, step.Type, step.Step)).ToArray();
    }

    /// <summary>
    /// True when the step setting, the step selection, its pipeline type or its consumer
    /// carries a hard pin; quota distribution never moves such a step (AGT-5244).
    /// </summary>
    internal bool StepRouteHardPinned(string project, string type, string step)
    {
        var settings = Get(project);
        var snapshot = ReadStepRoute(settings, type, step);
        var consumer = settings.ModelSelectionOverrides?.GetValueOrDefault(ModelConsumerForStep(step));
        return new[] { snapshot.Setting?.PinMode, snapshot.Selection?.PinMode,
                consumer?.ByPipelineType?.GetValueOrDefault(type)?.PinMode, consumer?.PinMode }
            .Any(pin => string.Equals(pin, "hard", StringComparison.OrdinalIgnoreCase));
    }

    internal StepRouteChange ApplyStepRoutes(string project, IReadOnlyList<(string Type, string Step)> steps,
        ScopedRoute route, string actor, string? reason, DateTimeOffset now)
    {
        EnsureLoaded();
        lock (_lock)
        {
            var key = ResolveAliasLocked(project);
            var current = _cache.GetValueOrDefault(key) ?? new();
            var updated = current;
            var items = new List<StepRouteChangeItem>();
            foreach (var (type, step) in steps)
            {
                var before = ReadStepRoute(updated, type, step);
                updated = WithTypedPipelineStep(updated, type, step, NormalizePipelineStepSetting(
                    (before.Setting ?? new PipelineStepSetting()) with
                    {
                        CliType = route.Cli, Model = route.Model, ThinkingLevel = route.Thinking, PinMode = route.Pin,
                    }));
                updated = WithModelSelectionStepOverride(updated, type, step, (before.Selection ?? new ModelSelectionOverride()) with
                {
                    Primary = new SelectionRoute(route.Cli, route.Model, route.Thinking),
                    PinMode = route.Pin,
                });
                var token = updated.ReviewRouteRevisions?.TryGetValue(RouteKey(type, step), out var value) == true ? value : (Guid?)null;
                updated = WithReviewRouteRevision(updated, type, step);
                items.Add(new(type, step, before.Setting, before.Selection, ReadStepRoute(updated, type, step).Revision, token));
            }
            var change = new StepRouteChange("sr-" + Guid.NewGuid().ToString("N")[..12], now, actor, route, items, reason);
            var ledger = (current.StepRouteChanges ?? []).Append(change).TakeLast(StepRouteChangeLimit).ToList();
            PersistScopedRoute(key, current, updated with { StepRouteChanges = ledger });
            return change;
        }
    }

    /// <summary>
    /// Restores every step of one change, or none: a step a later write
    /// changed refuses the whole undo. Undoing changes newest first restores
    /// each step's revision too, so an earlier change stays undoable.
    /// </summary>
    internal StepRouteUndo UndoStepRoutes(string project, string id, string actor, DateTimeOffset now)
    {
        EnsureLoaded();
        lock (_lock)
        {
            var key = ResolveAliasLocked(project);
            var current = _cache.GetValueOrDefault(key) ?? new();
            var ledger = current.StepRouteChanges ?? [];
            var index = ledger.FindIndex(change => string.Equals(change.Id, id, StringComparison.OrdinalIgnoreCase));
            if (index < 0) return new(StepRouteUndoStatus.NotFound);
            var change = ledger[index];
            if (change.UndoneAt is not null) return new(StepRouteUndoStatus.AlreadyUndone, change);
            var changed = change.Steps
                .Where(item => ReadStepRoute(current, item.PipelineType, item.StepId).Revision != item.AppliedRevision)
                .Select(item => $"{item.PipelineType}:{item.StepId}").ToArray();
            if (changed.Length > 0) return new(StepRouteUndoStatus.TargetChanged, change, changed);

            var updated = current;
            foreach (var item in change.Steps.Reverse())
            {
                updated = WithTypedPipelineStep(updated, item.PipelineType, item.StepId, item.BeforeSetting);
                updated = WithModelSelectionStepOverride(updated, item.PipelineType, item.StepId, item.BeforeSelection);
                var revisions = new Dictionary<string, Guid>(updated.ReviewRouteRevisions ?? [], StringComparer.OrdinalIgnoreCase);
                if (item.BeforeToken is { } token) revisions[RouteKey(item.PipelineType, item.StepId)] = token;
                else revisions.Remove(RouteKey(item.PipelineType, item.StepId));
                updated = updated with { ReviewRouteRevisions = revisions.Count == 0 ? null : revisions };
            }
            var undone = change with { UndoneAt = now, UndoneBy = actor };
            var next = new List<StepRouteChange>(ledger) { [index] = undone };
            PersistScopedRoute(key, current, updated with { StepRouteChanges = next });
            return new(StepRouteUndoStatus.Undone, undone);
        }
    }
}
