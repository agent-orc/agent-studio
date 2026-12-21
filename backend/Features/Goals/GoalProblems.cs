using System.Globalization;
using AgentStudio.Shared;

namespace AgentStudio.Goals;

/// <summary>The kinds of goal problem of the owner's model of 21 December 2026 (AGT-5283).</summary>
public static class GoalProblemKinds
{
    public const string Escalated = "escalated";
    public const string Parked = "parked";
    public const string RedGate = "red-gate";
    public const string QuotaStop = "quota-stop";
    public const string GuardrailBreached = "guardrail-breached";
    public const string MilestoneOverdue = "milestone-overdue";
}

/// <summary>
/// One problem of a goal: <see cref="Ref"/> is a card key, a Guardrail key or a milestone id;
/// <see cref="OnIt"/> names who handles it, or is null when nobody is named.
/// </summary>
public sealed record GoalProblem(string Kind, string Ref, string Title, DateTime Since, string? OnIt);

/// <summary>The latest pre-check verdict of a card that is red, with its completion time.</summary>
public sealed record GoalRedPreCheck(string TaskKey, DateTime CompletedAtUtc);

/// <summary>
/// Everything the problem list reads: the goal, its cards (cards whose goal link names it),
/// the red pre-checks of the project, the project's Guardrails and the read time.
/// </summary>
public sealed record GoalProblemFacts(
    GoalView Goal,
    IReadOnlyList<TaskInfo> GoalCards,
    IReadOnlyList<GoalRedPreCheck> RedPreChecks,
    IReadOnlyList<GoalView> Guardrails,
    DateTime NowUtc);

/// <summary>
/// Collects the problems of a goal at read time: escalated and parked goal cards, goal cards
/// held by a red pre-check, quota stops, breached Guardrails and overdue milestones, sorted
/// by <see cref="GoalProblem.Since"/>. Pure: no I/O, no clock; quota refusals are read from
/// the card markers and never stored as events.
/// </summary>
public static class GoalProblems
{
    public static IReadOnlyList<GoalProblem> Collect(GoalProblemFacts facts)
    {
        var teamLead = string.IsNullOrWhiteSpace(facts.Goal.TeamLeadInstance) ? null : facts.Goal.TeamLeadInstance;
        var problems = new List<GoalProblem>();
        var red = facts.RedPreChecks
            .GroupBy(check => check.TaskKey, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Max(check => check.CompletedAtUtc), StringComparer.OrdinalIgnoreCase);

        foreach (var card in facts.GoalCards.Where(card => card.State is not (TaskStates.Completed or TaskStates.Archive)))
        {
            var key = Key(card);
            var title = string.IsNullOrWhiteSpace(card.Title) ? key : card.Title;
            var onIt = Running(card) ?? (string.IsNullOrWhiteSpace(card.OperatorPark?.ParkedBy) ? null : card.OperatorPark!.ParkedBy)
                ?? teamLead;

            if (card.State == TaskStates.Escalated)
                problems.Add(new(GoalProblemKinds.Escalated, key, title, Utc(card.EnteredLaneAt), onIt));

            if (Parked(card) is { } parkedSince)
                problems.Add(new(GoalProblemKinds.Parked, key, title, parkedSince, onIt));

            // A red pre-check from an earlier delivery no longer holds the card once it re-entered its lane.
            var redAt = new[] { key, card.TaskKey, card.Id }.Where(name => !string.IsNullOrWhiteSpace(name))
                .Select(name => red.TryGetValue(name!, out var at) ? at : (DateTime?)null)
                .FirstOrDefault(at => at is not null);
            if (redAt is { } completed && completed >= Utc(card.EnteredLaneAt))
                problems.Add(new(GoalProblemKinds.RedGate, key, title, card.PhaseEnteredAt is { } phase ? Utc(phase) : completed, onIt));

            if (QuotaStop(card) is { } quotaSince)
                problems.Add(new(GoalProblemKinds.QuotaStop, key, title, quotaSince, onIt));
        }

        foreach (var guardrail in facts.Guardrails.Where(goal => goal.Type == GoalContracts.Guardrail && goal.State == "breached"))
            problems.Add(new(GoalProblemKinds.GuardrailBreached, guardrail.Key, guardrail.Title, BreachedAt(guardrail),
                string.IsNullOrWhiteSpace(guardrail.Owner) ? teamLead : guardrail.Owner));

        var today = DateOnly.FromDateTime(facts.NowUtc);
        foreach (var milestone in facts.Goal.Milestones.Where(milestone => milestone.DisplayStateOn(today) == "overdue"))
            if (DateOnly.TryParseExact(milestone.Due, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var due))
                problems.Add(new(GoalProblemKinds.MilestoneOverdue, milestone.Id, milestone.Title,
                    due.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc), teamLead));

        return problems.OrderBy(problem => problem.Since)
            .ThenBy(problem => problem.Kind, StringComparer.Ordinal)
            .ThenBy(problem => problem.Ref, StringComparer.Ordinal)
            .ToArray();
    }

    private static string Key(TaskInfo card) => !string.IsNullOrWhiteSpace(card.Key) ? card.Key : card.Id;

    /// <summary>The agent of a card that is running in <c>3-progress</c>.</summary>
    private static string? Running(TaskInfo card) =>
        card.State == TaskStates.Progress && !string.IsNullOrWhiteSpace(card.Agent) ? card.Agent : null;

    /// <summary>An operator park, the <c>3b-code-not-complete</c> lane, or a parked blocker outside the escalated lane.</summary>
    private static DateTime? Parked(TaskInfo card)
    {
        if (card.OperatorPark is { } park) return Utc(park.ParkedAt);
        if (card.State == TaskStates.CodeNotComplete) return Utc(card.EnteredLaneAt);
        if (card.ParkedBlocker is { } blocker && card.State != TaskStates.Escalated) return Utc(blocker.ParkedAt);
        return null;
    }

    /// <summary>
    /// The <c>quota-waiting</c> phase from its start, the quota-reset wait marker, a quota-admission
    /// refusal of the last claim, or a quota-wait pickup hold.
    /// </summary>
    private static DateTime? QuotaStop(TaskInfo card)
    {
        if (card.Phase == LifecyclePhases.QuotaWaiting)
            return card.PhaseEnteredAt is { } phase ? Utc(phase)
                : card.QuotaWait is { } marker ? Utc(marker.StartedAt) : Utc(card.EnteredLaneAt);
        if (card.QuotaWait is { } wait) return Utc(wait.StartedAt);
        if (card.RemoteDispatchRejection is { IsQuotaWait: true } refusal) return Utc(refusal.RejectedAtUtc);
        if (card.PickupHold is { Mechanism: PickupHoldMechanisms.QuotaWait } hold) return Utc(hold.SinceUtc);
        return null;
    }

    /// <summary>The time of the last move into <c>breached</c>; the last state change when the history names none.</summary>
    private static DateTime BreachedAt(GoalView guardrail)
    {
        var entry = guardrail.History.LastOrDefault(item => item.Field is null && item.To == "breached")
            ?? guardrail.LastStateChange;
        return entry is not null && DateTimeOffset.TryParse(entry.At, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal, out var at) ? at.UtcDateTime : DateTime.MinValue;
    }

    private static DateTime Utc(DateTime at) => at.Kind switch
    {
        DateTimeKind.Utc => at,
        DateTimeKind.Local => at.ToUniversalTime(),
        _ => DateTime.SpecifyKind(at, DateTimeKind.Utc),
    };
}
