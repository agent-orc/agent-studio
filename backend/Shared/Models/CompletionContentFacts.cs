namespace AgentStudio.Shared;

/// <summary>Brief and content evidence for the delivery being accepted.</summary>
public sealed record CompletionContentFacts(
    string? Mode,
    string CurrentBriefVersion,
    string? DeliveryBriefVersion,
    string? ReviewBriefVersion,
    string RequiredAspect,
    string? ContentStatus,
    IReadOnlyList<string> RanAspects,
    IReadOnlyList<string> SkippedAspects,
    bool OperatorOverride = false,
    string? OverrideReason = null,
    string? ContentSummary = null,
    string? EvidenceChecked = null,
    string? Missing = null,
    CompletionSettlementProblem? Settlement = null,
    string? MissingReport = null,
    string? RunAttemptId = null,
    string? ReviewAttemptId = null,
    DateTime? ReviewedAtUtc = null,
    string? ReportRef = null,
    string? AdmissionProblem = null);

/// <summary>
/// Why no settled remote review report backs the content check (AGT-3467):
/// no review, a review for another run, an unsettled review, or a settlement
/// journal that is missing or reads as repair.
/// </summary>
public sealed record CompletionSettlementProblem(string? ReviewAttemptId, string Kind, string? Reason)
{
    public const string NoReview = "no-review";
    public const string ReviewForOtherRun = "review-for-other-run";
    public const string ReviewNotSettled = "review-not-settled";
    public const string JournalMissing = "settlement-missing";
    public const string JournalRepair = "settlement-repair";
    /// <summary>A report card whose current run has no report review yet (AGT-3565).</summary>
    public const string NoReportReview = "no-report-review";

    public string Describe() => Kind switch
    {
        NoReview => "the current run has no review",
        NoReportReview => "the report of the current run has not been reviewed; run Review results",
        ReviewForOtherRun => $"the current review {ReviewAttemptId} belongs to another run",
        ReviewNotSettled => $"the current review {ReviewAttemptId} has not settled",
        JournalMissing => $"the settlement of review {ReviewAttemptId} is missing",
        _ => $"the settlement of review {ReviewAttemptId} needs repair ({Reason ?? "no reason recorded"})",
    };
}
