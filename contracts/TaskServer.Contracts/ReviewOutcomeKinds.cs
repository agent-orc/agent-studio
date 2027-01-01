using AgentStudio.Shared;

namespace AgentStudio.TaskServer.Contracts;

/// <summary>Outcome tokens persisted in review reports and completion receipts.</summary>
public static class ReviewOutcomeKinds
{
    public const string Pass = nameof(ReviewTerminalOutcome.Pass);
    public const string ProductFailure = nameof(ReviewTerminalOutcome.ProductFailure);
    public const string IntegrationBranchDefect = nameof(ReviewTerminalOutcome.IntegrationBranchDefect);
    public const string DeliveryPredatesReviewPlan = nameof(ReviewTerminalOutcome.DeliveryPredatesReviewPlan);
    public const string DeliveryMergeConflict = nameof(ReviewTerminalOutcome.DeliveryMergeConflict);
    public const string ReviewInfra = "ReviewInfra";

    /// <summary>A host-owned review finding that an active Design decision requires the delivery to fix.</summary>
    public const string DesignChangesRequired = "DesignChangesRequired";

    /// <summary>The worker found an input missing from the delivery before executing the frozen plan.</summary>
    public static bool IsPlanSkewReport(ReviewReportRequest report, ReviewPlanDto? plan)
        => report is { Outcome: DeliveryPredatesReviewPlan, Commands.Count: 0, Verdicts.Count: 0 }
           && !string.IsNullOrWhiteSpace(plan?.IntegrationRef)
           && !string.IsNullOrWhiteSpace(report.Summary);

    /// <summary>The worker stopped the plan on a conflict between the delivery and the integration tip.</summary>
    public static bool IsTargetMergeConflictReport(ReviewReportRequest report, ReviewPlanDto? plan)
        => report.Outcome == DeliveryMergeConflict && ReviewTargetMergeConflictDto.IsValid(report, plan);
}

public static class CompletionOutcomeKinds
{
    public const string Done = "done";
    public const string NoOp = "noop";
    public const string Blocked = "blocked";
    public const string NeedsInput = "needsinput";
    public const string Unknown = "unknown";
    public const string EnvironmentFailure = "environmentfailure";
    public const string Stopped = "stopped";
    public const string MechanicalFallback = "mechanicalfallback";
    public const string TransientFailure = "transientfailure";
}
