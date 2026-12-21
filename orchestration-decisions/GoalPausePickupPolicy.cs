namespace AgentStudio.OrchestrationDecisions;

/// <summary>AGT-5281: an Outcome its owner has paused. <paramref name="PausedAt"/> is null when the goal history names no pause.</summary>
public sealed record GoalPaused(string GoalKey, DateTimeOffset? PausedAt, DateOnly? PausedUntil = null);

/// <summary>
/// The pickup facts of one card: its <c>goal.key</c>, whether it sits in a pickup
/// lane, and the paused Outcomes of its project.
/// </summary>
public sealed record GoalPickupFacts(string CardKey, string? GoalKey, bool InPickupLane,
    IReadOnlyList<GoalPaused> PausedGoals);

/// <summary><paramref name="Goal"/> names the paused Outcome when the card is held.</summary>
public sealed record GoalPickupDecision(bool Admit, string Reason, GoalPaused? Goal = null);

/// <summary>
/// Pausing an Outcome holds its Ready cards; running cards finish. The hold lasts
/// until the goal leaves the paused state. <c>pausedUntil</c> is the owner's
/// planned resume date and does not release the hold by itself.
/// </summary>
public static class GoalPausePickupPolicy
{
    public const string GoalPausedReason = "goal-paused";
    public const string NotInPickupLaneReason = "not-in-pickup-lane";
    public const string NoGoalReason = "no-goal-link";
    public const string GoalNotPausedReason = "goal-not-paused";

    public static GoalPickupDecision Decide(GoalPickupFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);
        if (!facts.InPickupLane) return new(true, NotInPickupLaneReason);
        var key = facts.GoalKey?.Trim();
        if (string.IsNullOrEmpty(key)) return new(true, NoGoalReason);
        var paused = facts.PausedGoals.FirstOrDefault(goal =>
            string.Equals(goal.GoalKey?.Trim(), key, StringComparison.OrdinalIgnoreCase));
        return paused is null ? new(true, GoalNotPausedReason) : new(false, GoalPausedReason, paused);
    }
}
