namespace AgentStudio.Shared;

/// <summary>Which review plane produced a <see cref="ReviewAttempt"/>.</summary>
public enum ReviewPlane
{
    /// <summary>The user-triggered / automatic local quality-grade step (<c>code-review-grade-*.md</c>).</summary>
    Local,

    /// <summary>The fenced Remote Review pipeline (<c>remote-review-grade-*.md</c>).</summary>
    Remote,
}

/// <summary>One row of a Remote Review attempt's aspect verdict table.</summary>
public sealed record ReviewAspectVerdict
{
    public required string Aspect { get; init; }
    public required string Status { get; init; }
    public string Classification { get; init; } = "";
    public string Summary { get; init; } = "";
    public string? Reviewer { get; init; }
}

public sealed record ReviewRecheckView(string Id, string Disposition, string? Subject, string? Reason);

/// <summary>
/// One review round, from either plane, normalized to a single shape (AGT-2717).
/// Every review surface (escalation banner, Evidence tab, Result header, board
/// chip) renders off <see cref="ReviewProjectionView"/> instead of parsing its
/// own subset of Markdown, so the four surfaces cannot disagree.
/// </summary>
public sealed record ReviewAttempt
{
    public required ReviewPlane Plane { get; init; }
    public required string AttemptId { get; init; }
    public DateTime? ReceivedAt { get; init; }

    /// <summary>
    /// Remote plane: the report's <c>outcome</c> frontmatter field (e.g.
    /// <c>Pass</c>, <c>ProductFailure</c>). Local plane: the grade step's
    /// <c>verdict</c> field (<c>pass</c>/<c>concerns</c>/<c>block</c>).
    /// </summary>
    public string? Outcome { get; init; }

    public string? FailureClassification { get; init; }

    /// <summary>Settled detail for remote infrastructure or pre-verification plan skew.</summary>
    public string? Summary { get; init; }

    /// <summary>Quality grade A-D for a local grade attempt; null otherwise.</summary>
    public string? Grade { get; init; }

    /// <summary>One of <c>passed</c>/<c>failed</c>/<c>not-proven</c>, same vocabulary as <see cref="AgentStudio.Shared.TaskTestEvidenceSource.Result"/>.</summary>
    public required string BuildTestsResult { get; init; }
    public string? BuildTestsReason { get; init; }

    /// <summary>Empty for a local attempt; the local grade step carries no per-aspect breakdown.</summary>
    public IReadOnlyList<ReviewAspectVerdict> Aspects { get; init; } = [];

    public IReadOnlyList<ReviewRecheckView>? FindingRechecks { get; init; }

    public string? SubjectSha { get; init; }
    public required string ReportRef { get; init; }

    /// <summary>
    /// True when this attempt classified a candidate verify failure against a
    /// cached baseline result instead of re-running the baseline (AGT-2843).
    /// </summary>
    public bool BaselineReused { get; init; }

    /// <summary>
    /// The grade's citation for that reuse, e.g.
    /// <c>baseline result reused from attempt r-17 (2h 5m)</c>; null when every
    /// baseline of this attempt was executed by the attempt itself.
    /// </summary>
    public string? BaselineReuse { get; init; }

    /// <summary>
    /// True when this ReviewInfra successor carried passed verify results over
    /// from the failed attempt instead of executing them (AGT-2841).
    /// </summary>
    public bool VerifyReused { get; init; }

    /// <summary>
    /// The grade's citation for that reuse, per step, e.g.
    /// <c>verify-1: verify result reused from attempt r-17 (4m)</c>; null when
    /// every verify command of this attempt ran in it.
    /// </summary>
    public string? VerifyReuse { get; init; }

    /// <summary>
    /// The agent-host release of the detached worker that produced this verdict,
    /// and the release of the daemon that reported it (AGT-2863). Null on a local
    /// attempt and on a remote report written before this provenance existed.
    /// </summary>
    public string? WorkerReleaseId { get; init; }

    public string? DaemonReleaseId { get; init; }

    /// <summary>
    /// <c>graded by release &lt;old&gt;, current &lt;new&gt;</c> when a
    /// review-daemon restart let a worker of a superseded release finish this
    /// attempt; null when the verdict came from the reporting daemon's own
    /// release or the releases cannot be compared. The verdict itself stands:
    /// an adopted worker is never killed for a release mismatch.
    /// </summary>
    public string? WorkerReleaseSuperseded { get; init; }

    /// <summary>
    /// <c>graded by release &lt;id&gt; (commit &lt;sha&gt;), which differs from
    /// Stable &lt;version&gt; (&lt;sha&gt;)</c> when the grading host did not run
    /// the Stable build at the time the report arrived (AGT-3689); null when it
    /// did or nothing comparable was recorded. Reporting only.
    /// </summary>
    public string? WorkerReleaseStable { get; init; }
}

/// <summary>A blocking aspect on the latest review attempt, with its quoted reason.</summary>
public sealed record ReviewProjectionBlockingAspect
{
    public required string Aspect { get; init; }
    public required string Reason { get; init; }
}

/// <summary>Closed vocabulary for <see cref="ReviewDeliveryState.Status"/>.</summary>
public static class ReviewDeliveryStates
{
    public const string Integrated = "integrated";
    public const string GateFailed = "gate-failed";
    public const string NotAttempted = "not-attempted";
}

/// <summary>Is this task's reviewed work actually in develop/main, derived from the integration timeline.</summary>
public sealed record ReviewDeliveryState
{
    public required string Status { get; init; }
    public string? Reason { get; init; }
}

/// <summary>Whether a human decision is pending on this card, and where that fact came from.</summary>
public sealed record ReviewDecisionRequired
{
    public required bool Required { get; init; }

    /// <summary>One of <c>parked-blocker</c>, <c>escalation-event</c>, <c>lane-change</c>, or null.</summary>
    public string? Source { get; init; }
    public string? Reason { get; init; }
}

/// <summary>
/// Canonical, task-scoped projection of every review attempt across both
/// planes (AGT-2717). Computed at read time from the artifacts each plane
/// already writes; nothing here is persisted separately.
/// </summary>
public sealed record ReviewProjectionView
{
    /// <summary>Newest first.</summary>
    public IReadOnlyList<ReviewAttempt> Attempts { get; init; } = [];

    public int Rounds { get; init; }
    public ReviewRoundBudgetView? RoundBudget { get; init; }
    public string? LatestPlane { get; init; }
    public string? LatestOutcome { get; init; }
    public DateTime? LatestReceivedAt { get; init; }

    /// <summary>Non-build-tests aspects blocking the latest attempt, empty when the latest attempt passed clean.</summary>
    public IReadOnlyList<ReviewProjectionBlockingAspect> BlockingAspects { get; init; } = [];

    public ReviewDeliveryState Delivery { get; init; } = new() { Status = ReviewDeliveryStates.NotAttempted };
    public ReviewDecisionRequired DecisionRequired { get; init; } = new() { Required = false };

    /// <summary>
    /// AGT-5228: acceptance evidence of a Human Review card that stands in for
    /// build and test evidence, such as class <c>docs-only</c>. Only
    /// <c>GET /api/tasks/{id}/review-projection</c> reads it; the projection
    /// folded onto the task leaves it null.
    /// </summary>
    public ReviewAcceptanceEvidenceView? AcceptanceEvidence { get; init; }

    /// <summary>
    /// AGT-5490: whether a Human Review card can be accepted without the Owner,
    /// and if not, why. Filled where <see cref="AcceptanceEvidence"/> is; null on
    /// a card outside Human Review and on the projection folded onto the task.
    /// </summary>
    public ReviewAcceptanceHint? AcceptanceHint { get; init; }

    public static ReviewProjectionView Empty { get; } = new();
}

public sealed record ReviewRoundBudgetView(int Delivered, int Maximum, string? SpentBy);

/// <summary>An acceptance evidence class; <see cref="EvidenceClass"/> is null when it is not satisfied.</summary>
public sealed record ReviewAcceptanceEvidenceView(
    string? EvidenceClass, bool Satisfied, string Reason, string? ReviewId, string? IntegrationSha);

/// <summary>
/// AGT-5490: the answer of the one acceptance rule for operators (OA-D5).
/// <see cref="Acceptable"/> is true exactly when <see cref="Reasons"/> is empty.
/// A hint admits nothing: every acceptance route keeps its own checks.
/// </summary>
public sealed record ReviewAcceptanceHint(
    bool Acceptable, IReadOnlyList<AcceptanceHintReason> Reasons, AcceptanceHintEvidence? Evidence);

/// <param name="Code">One of <see cref="AcceptanceHintCodes"/>.</param>
/// <param name="Detail">The details of all <paramref name="Facts"/>, joined with a space.</param>
public sealed record AcceptanceHintReason(string Code, string Detail, IReadOnlyList<AcceptanceHintFact> Facts);

/// <summary>One recorded fact behind a reason code.</summary>
/// <param name="Source">One of <see cref="AcceptanceHintSources"/>.</param>
/// <param name="Finding">The words of the review or gate, without the sentence around them.</param>
public sealed record AcceptanceHintFact(string Source, string Detail, string? Finding = null);

/// <summary>The review attempt the hint was read from.</summary>
public sealed record AcceptanceHintEvidence(string AttemptId, ReviewPlane Plane, string? Outcome, string? BuildTests,
    string? EvidenceClass, string? SubjectSha, string? ReportRef);

/// <summary>The refusal codes of <c>studio-op accept</c>.</summary>
public static class AcceptanceHintCodes
{
    public const string NotInHumanReview = "not-in-human-review";
    public const string DecisionCard = "decision-card";
    public const string DecisionOpen = "decision-open";
    public const string EvidenceDisputed = "evidence-disputed";
    public const string EvidenceRed = "evidence-red";
    public const string EvidenceMissing = "evidence-missing";
}

public static class AcceptanceHintSources
{
    public const string Card = "card";
    public const string ReviewOutcome = "review-outcome";
    public const string BuildTests = "build-tests";
    public const string ReviewAspect = "review-aspect";
    public const string DeliveryGate = "delivery-gate";
    public const string OrchestratorVerdict = "orchestrator-verdict";
}
