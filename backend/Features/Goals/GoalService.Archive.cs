using System.Text.Json.Nodes;
using AgentStudio.Docs;

namespace AgentStudio.Goals;

/// <summary>
/// AGT-5558: an Outcome with all milestones reached achieves itself, and the document of the
/// kind <c>goal</c> follows its Outcome into the archive and back.
/// </summary>
public sealed partial class GoalService
{
    internal const string StudioActor = "Studio";
    internal const string AllMilestonesReached = "All milestones reached";

    /// <summary>One page move at a time, so the last one always acts on the newest state of the goal.</summary>
    private readonly Lock _pageGate = new();

    /// <summary>
    /// Moves an active Outcome to achieved when no milestone is planned or missed any more.
    /// It runs inside the write that reached a milestone, so both land in one data commit.
    /// </summary>
    private bool AchieveWhenAllReached(JsonObject goal)
    {
        if (Text(goal["state"]) != "active"
            || !goal["milestones"]!.AsArray().All(milestone => Text(milestone!["state"]) == "reached")) return false;
        goal["state"] = "achieved";
        goal.Remove("health");
        AppendHistory(goal, StudioActor, AllMilestonesReached, "active", "achieved", field: null);
        return true;
    }

    /// <summary>
    /// Moves the page after a successful state change and answers with the goal as it then reads.
    /// The goal stays moved when its page cannot follow; <see cref="ReconcilePages"/> repeats that move.
    /// </summary>
    private GoalWriteResult FollowPage(string projectName, GoalWriteResult result) =>
        result is { Success: true, Goal: { } goal } && MovePage(projectName, goal.Key, onlyMissed: false)
            ? result with { Goal = Get(projectName, goal.Key) ?? goal }
            : result;

    /// <summary>Repeats the page moves of a project that failed or were interrupted after the goal commit.</summary>
    internal void ReconcilePages(string projectName)
    {
        foreach (var goal in ListForOrdering(projectName)?.Items ?? [])
            if (goal.Page is not null) MovePage(projectName, goal.Key, onlyMissed: true);
    }

    private bool MovePage(string projectName, string key, bool onlyMissed)
    {
        if (_pages is null) return false;
        lock (_pageGate)
        {
            try
            {
                if (ListForOrdering(projectName)?.Items.FirstOrDefault(item => item.Key == key) is not { LastStateChange: { } change } goal
                    || GoalDocumentPolicy.PageOf(key, _docs.GetWikiWorkbenchCatalogue(projectName, includeHistory: true)?.Items ?? []) is not { } page
                    || GoalDocumentPolicy.FollowingState(goal, page, onlyMissed) is not { } state) return false;
                var moved = _pages.Move(projectName, page.Id,
                    new MoveDocumentStateRequest { State = state, Reason = change.Reason, Actor = change.Actor });
                if (moved.Success)
                {
                    _docs.InvalidateWikiContent(projectName);
                    return true;
                }
                _logger?.LogWarning("goal-page-move-failed project={Project} goal={Goal} page={Page} state={State} error={Error} message={Message}",
                    projectName, key, page.Id, state, moved.ErrorCode, moved.Error);
            }
            // The goal commit stands already, so no failure of the page may turn its answer into an error.
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger?.LogWarning(ex, "goal-page-move-failed project={Project} goal={Goal}", projectName, key);
            }
            return false;
        }
    }
}
