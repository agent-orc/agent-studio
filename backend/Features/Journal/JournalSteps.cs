using AgentStudio.Shared;

namespace AgentStudio.Journal;

/// <summary>
/// The furthest of the six steps (AGT-5598) an improvement has reached. The step Cause has no facts of its
/// own: the summary of a card gives cause and proposal together, so such a card stands at Proposal.
/// </summary>
internal static class JournalSteps
{
    private const string Fault = "fault";
    private const string Proposal = "proposal";
    private const string Trial = "trial";
    private const string Result = "result";
    private const string Standard = "standard";
    private static readonly string[] All = [Fault, "cause", Proposal, Trial, Result, Standard];

    /// <param name="live">A deploy that reached people shipped the card.</param>
    internal static string Of(TaskInfo card, bool live) => card switch
    {
        { Improvement.Lesson: not null } => Standard,
        { Improvement.Effect: not null } => Result,
        _ when live => Trial,
        _ => string.IsNullOrWhiteSpace(card.Summary) ? Fault : Proposal,
    };

    internal static IReadOnlyList<JournalStep> Count(IEnumerable<string> steps)
    {
        var counts = steps.CountBy(step => step).ToDictionary(StringComparer.Ordinal);
        return All.Select(step => new JournalStep(step, counts.GetValueOrDefault(step))).ToArray();
    }
}
