namespace AgentStudio.TaskServer.Contracts;

public static class ReviewCheckoutReadPolicy
{
    public const string FailureClassification = "ReviewerCheckoutReadUnavailable";

    public static bool IsFailure(ReviewReportRequest report)
        => report.Outcome == "ReviewInfra" && report.FailureClassification == FailureClassification;

    // The executor adds checkout instructions to legacy concept-fit prompts,
    // so those plans need proof even without an explicit declaration.
    public static bool NeedsSandbox(ReviewCommandDto command, string? provider)
        => ReviewCommandKinds.IsAgent(command.ExecutionKind)
            && (command.RequiresCheckoutReads == true
                || string.Equals(command.Aspect, "concept-fit", StringComparison.OrdinalIgnoreCase))
            && string.Equals(provider, "codex", StringComparison.OrdinalIgnoreCase);

    public static bool Allows(ReviewCommandDto command, string? provider, IReadOnlySet<string> capabilities)
        => !NeedsSandbox(command, provider) || capabilities.Contains(ReviewCapabilities.CodexCheckoutRead);
}
