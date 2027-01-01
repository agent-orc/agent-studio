namespace AgentStudio.Projects;

/// <summary>Shared ledger rule for a first completion and a completion after coding rework.</summary>
public static class CompletionAnchors
{
    public sealed record Anchor(DateTime At, string Kind);

    public sealed record Result(IReadOnlyList<Anchor> Real, IReadOnlyList<DateTime> Artefacts)
    {
        public Anchor? LastReal => Real.Count == 0 ? null : Real[^1];
    }

    /// <summary>The anchors of one card, kept while its timeline is unchanged.</summary>
    internal static readonly LogDerivation<TimelineEvent, Result> PerCard =
        new("completion-anchors", Find, result => 120 + 56 * result.Real.Count + 8 * result.Artefacts.Count);

    public static Result Find(IEnumerable<TimelineEvent> events)
    {
        var real = new List<Anchor>();
        var artefacts = new List<DateTime>();
        var sawProgressSinceCompletion = false;
        var sawCompletion = false;
        foreach (var row in events.Where(row => row.Kind == TimelineEventKinds.LaneChanged)
                     .OrderBy(row => row.Ts))
        {
            var to = row.Details is not null && row.Details.TryGetValue("to", out var target)
                ? target : null;
            if (to == TaskStates.Progress && sawCompletion) sawProgressSinceCompletion = true;
            if (to != TaskStates.Completed) continue;
            if (!sawCompletion || sawProgressSinceCompletion)
                real.Add(new Anchor(Utc(row.Ts), sawCompletion ? "after-rework" : "first"));
            else
                artefacts.Add(Utc(row.Ts));
            sawCompletion = true;
            sawProgressSinceCompletion = false;
        }
        return new Result(real, artefacts);
    }

    /// <summary>
    /// When an accepted or archived card was finished: its last real completion
    /// anchor, or for a card without one its entry into the completed lane while
    /// it still sits there. Null for every other card.
    /// </summary>
    public static DateTime? CompletedAt(TaskInfo task, Result anchors)
    {
        if (RetiredContainerTask.IsRetired(task)) return null;
        var completed = string.Equals(task.State, TaskStates.Completed, StringComparison.OrdinalIgnoreCase);
        if (!completed && !string.Equals(task.State, TaskStates.Archive, StringComparison.OrdinalIgnoreCase)) return null;
        return anchors.LastReal?.At
            ?? (completed && task.EnteredLaneAt != default ? task.EnteredLaneAt.ToUniversalTime() : null);
    }

    private static DateTime Utc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
    };
}
