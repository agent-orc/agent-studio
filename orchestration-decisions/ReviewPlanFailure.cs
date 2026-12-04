namespace AgentStudio.OrchestrationDecisions;

/// <summary>A plan build failed before an executor could measure the delivery.</summary>
public sealed record ReviewPlanFailure(int Count, string Reason, DateTime? RetryAtUtc)
{
    public static ReviewPlanFailure Next(ReviewPlanFailure? prior, string reason, DateTime now,
        int retryBudget, IReadOnlyList<TimeSpan> backoff)
    {
        var count = (prior?.Count ?? 0) + 1;
        return new(count, reason, count > retryBudget ? null : now.Add(backoff[Math.Min(count, backoff.Count) - 1]));
    }

    public bool Waits(DateTime now) => RetryAtUtc is null || RetryAtUtc > now;
}
