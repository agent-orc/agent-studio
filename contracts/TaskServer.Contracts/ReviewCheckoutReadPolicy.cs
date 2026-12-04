namespace AgentStudio.TaskServer.Contracts;

public static class ReviewCheckoutReadPolicy
{
    public const string FailureClassification = "ReviewerCheckoutReadUnavailable";

    public static bool IsFailure(ReviewReportRequest report)
        => report.Outcome == "ReviewInfra" && report.FailureClassification == FailureClassification;

    // The executor adds checkout instructions to legacy concept-fit prompts,
    // so those plans need proof even without an explicit declaration.
    // Visual review opens the delivered screenshot files from the checkout
    // with the image tool. On hosts whose sandbox cannot start, every Codex
    // visual review ended as ReviewerCheckoutReadUnavailable (AGT-4652).
    public static bool NeedsSandbox(ReviewCommandDto command, string? provider)
        => ReviewCommandKinds.IsAgent(command.ExecutionKind)
            && (command.RequiresCheckoutReads == true
                || ReadsCheckoutFiles(command.Aspect))
            && string.Equals(provider, "codex", StringComparison.OrdinalIgnoreCase);

    private static bool ReadsCheckoutFiles(string? aspect)
        => string.Equals(aspect, "concept-fit", StringComparison.OrdinalIgnoreCase)
            || string.Equals(aspect, "visual-review", StringComparison.OrdinalIgnoreCase);

    public static bool Allows(ReviewCommandDto command, string? provider, IReadOnlySet<string> capabilities)
        => !NeedsSandbox(command, provider) || capabilities.Contains(ReviewCapabilities.CodexCheckoutRead);
}
