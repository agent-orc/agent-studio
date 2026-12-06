namespace AgentStudio.OrchestrationDecisions;

/// <summary>
/// A plan build failed before an executor could measure the delivery.
/// <see cref="Stage"/> names where it failed: while the Studio prepared the
/// plan before any claim, or while it handed a granted claim out to the
/// executor (AGT-4655). Records written before the stage existed read as null.
/// </summary>
public sealed record ReviewPlanFailure(int Count, string Reason, DateTime? RetryAtUtc, string? Stage = null)
{
    /// <summary>The plan could not be prepared before a claim was granted.</summary>
    public const string PreparationStage = "review-plan-preparation-failed";

    /// <summary>A claim was granted, but its subject could not be handed out.</summary>
    public const string HandOutStage = "review-handout-failed";

    public static ReviewPlanFailure Next(ReviewPlanFailure? prior, string reason, DateTime now,
        int retryBudget, IReadOnlyList<TimeSpan> backoff, string? stage = null)
    {
        var count = prior is not null && prior.Stage == stage ? prior.Count + 1 : 1;
        return new(count, reason, count > retryBudget ? null : now.Add(backoff[Math.Min(count, backoff.Count) - 1]),
            stage);
    }

    public bool Waits(DateTime now) => RetryAtUtc is null || RetryAtUtc > now;
}
