namespace AgentStudio.OrchestrationDecisions;

public static class CodingPreparationFailure
{
    public const int CodingPreparationRetryBudget = 2;
    public static IReadOnlyList<TimeSpan> CodingPreparationRetryBackoff { get; } =
        Array.AsReadOnly(new[] { TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5) });

    public const string ReleaseOutcome = "runner-environment-preparation-failed";
    public const string DiagnosticPrefix = "Repository preparation failed";

    public static bool IsPreparationFailure(string? detail)
        => detail?.TrimStart().StartsWith(DiagnosticPrefix, StringComparison.OrdinalIgnoreCase) == true;

    public static ReviewPlanFailure Next(ReviewPlanFailure? prior, string reason, DateTime now)
        => ReviewPlanFailure.Next(prior, reason, now, CodingPreparationRetryBudget, CodingPreparationRetryBackoff);
}
