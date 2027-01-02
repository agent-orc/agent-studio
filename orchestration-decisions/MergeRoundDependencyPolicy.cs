namespace AgentStudio.OrchestrationDecisions;

/// <summary>
/// The facts of one card with dependencies. <paramref name="ConflictDeliverySha"/>
/// is the delivery its queued conflict receipt names, null without such a receipt.
/// <paramref name="ReviewedDeliverySha"/> and <paramref name="ReviewOutcome"/>
/// name the last settled review, null when it left no record.
/// </summary>
public sealed record MergeRoundDependencyFacts(
    string Lane,
    bool ConflictRoundActive,
    string? ConflictDeliverySha,
    string? ReviewedDeliverySha,
    string? ReviewOutcome,
    bool PersonContinuationQueued,
    bool ReturnedForIntegration);

/// <summary>
/// AGT-5878: a Ready card that only has to merge its reviewed delivery again does
/// not wait for its dependencies. The work that needed them is done, and the round
/// reserves files that the dependency itself may need to integrate. Missing
/// evidence keeps the dependency check, and so does every other round.
/// </summary>
public static class MergeRoundDependencyPolicy
{
    // The review passed the delivery itself; the second outcome blames only the
    // integration branch. Both hand the delivery to integration.
    private static readonly string[] PassedOutcomes = ["Pass", "IntegrationBranchDefect"];

    /// <summary>True when open dependencies do not hold the next run of this card.</summary>
    public static bool StartsWithOpenDependencies(MergeRoundDependencyFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);
        return facts.Lane == TaskStates.Ready
            && facts.ConflictRoundActive
            // A person's continuation is new work, also when it replaces the queued merge.
            && !facts.PersonContinuationQueued
            // The merge round itself reported that it needs the dependency; starting it again would loop.
            && !facts.ReturnedForIntegration
            && !string.IsNullOrWhiteSpace(facts.ConflictDeliverySha)
            && string.Equals(facts.ConflictDeliverySha, facts.ReviewedDeliverySha, StringComparison.OrdinalIgnoreCase)
            && PassedOutcomes.Contains(facts.ReviewOutcome, StringComparer.OrdinalIgnoreCase);
    }
}
