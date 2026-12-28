using System.Globalization;
using AgentStudio.Goals;
using AgentStudio.Shared;

namespace AgentStudio.Operator;

/// <summary>
/// AGT-5592: a date the server knows for a waiting answer, with a short reason. Midnight UTC stands for
/// the whole day. The age of a question is never a date.
/// </summary>
internal sealed record DecisionDue(DateTime AtUtc, string Reason)
{
    internal static DecisionDue TeamPermission(DateTime endsAtUtc) => new(endsAtUtc, "Then the permission of the team ends.");

    internal static DecisionDue Approval(DateTime expiresAtUtc) => new(expiresAtUtc, "Then the request expires.");

    /// <summary>The date that the question itself carries.</summary>
    internal static DecisionDue? Requested(DateTime? due)
        => due is { } at ? new(DateTime.SpecifyKind(at, DateTimeKind.Utc), "The question asks for an answer by then.") : null;

    /// <summary>
    /// The earliest milestone that is not reached and that one of the open <paramref name="cards"/> works for.
    /// A card linked to a goal without a milestone names no date.
    /// </summary>
    internal static DecisionDue? Milestone(IEnumerable<TaskInfo> cards, IReadOnlyList<GoalView> goals)
        => cards.Where(card => card.State is not (TaskStates.Completed or TaskStates.Archive))
            .Select(card => card.Goal is not { Milestone: { } id } link ? null
                : goals.FirstOrDefault(goal => goal.Key == link.Key && goal.State is "active" or "paused")?.Milestones
                    .FirstOrDefault(milestone => milestone.Id == id && milestone.State == "planned"))
            .OfType<GoalMilestone>()
            .Select(milestone => DateTime.TryParseExact(milestone.Due, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var day)
                ? new DecisionDue(day, $"The milestone \"{milestone.Title}\" needs the answer.") : null)
            .OfType<DecisionDue>().MinBy(due => due.AtUtc);

    /// <summary>The date that comes first.</summary>
    internal static DecisionDue? Earliest(params DecisionDue?[] dates)
        => dates.OfType<DecisionDue>().MinBy(due => due.AtUtc);
}
