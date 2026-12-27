namespace AgentStudio.Tasks;

/// <summary>
/// AGT-5469: the latest <c>task_released</c> entry of a card.
/// <paramref name="Delivery"/> is null on entries from before the field existed;
/// <paramref name="CompletedAgain"/> then tells whether the card finished once more since.
/// </summary>
internal sealed record ReleaseDecision(DateTime At, bool Released, string? Delivery, bool CompletedAgain)
{
    public static ReleaseDecision? Last(TimelineLog timeline, string taskFolder)
    {
        ReleaseDecision? last = null;
        foreach (var row in timeline.ReadHistory(taskFolder, row => row.Kind is TimelineEventKinds.TaskReleased
            or TimelineEventKinds.LaneChanged))
        {
            if (row.Kind == TimelineEventKinds.TaskReleased)
                last = new(row.Ts, row.Details?.GetValueOrDefault("released") == "true",
                    row.Details?.GetValueOrDefault("delivery"), CompletedAgain: false);
            else if (last is not null && row.Details?.GetValueOrDefault("to") == TaskStates.Completed)
                last = last with { CompletedAgain = true };
        }
        return last;
    }

    /// <summary>What the entry says about the release of <paramref name="delivery"/>.</summary>
    public EarlierRelease About(string delivery)
    {
        if (Delivery is null) return Released || CompletedAgain ? EarlierRelease.None : EarlierRelease.TakenBack;
        if (!string.Equals(Delivery, delivery, StringComparison.OrdinalIgnoreCase)) return EarlierRelease.None;
        return Released ? EarlierRelease.Released : EarlierRelease.TakenBack;
    }
}

/// <summary>
/// The evidence a release by the policy carries into the shared release write.
/// <paramref name="LastDecisionAt"/> is the release entry the policy decided on;
/// a newer one means that a person decided in the meantime.
/// </summary>
public sealed record PolicyRelease(string Delivery, string Commit, string Check, string Reason, DateTime? LastDecisionAt);
