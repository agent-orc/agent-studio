using System.Security.Cryptography;
using System.Text;

namespace AgentStudio.TaskServer.Contracts;

/// <summary>Names the short, fenced temporary directory used by a review candidate.</summary>
public static class ReviewTemporaryDirectory
{
    public const string Prefix = "rv-";
    public const string Candidate = "c";

    public static string Name(string workspace, string prefix = Prefix)
        => prefix + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(workspace)))[..12].ToLowerInvariant();
}

public static class ReviewCapabilities
{
    public const string CodingExecutor = "coding-executor";
    public const string ReviewExecutor = "review-executor";
    public const string GitMaterialization = "review:git";
    public const string SourceBundleMaterialization = "review:source-bundle";
    public const string SemanticReview = "review:semantic";
    public const string VisionReview = "review:vision";
    public const string BaselineComparison = "review:baseline-comparison";
    public const string DependencyPreparation = "review:dependency-preparation";
    public const string CodexCheckoutRead = "review:codex-checkout-read";
    public const string LibraryStepV1 = "review:library-step:v1";
    /// <summary>
    /// AGT-4654: the executor reads <see cref="ReviewCommandDto.DependsOn"/>.
    /// A sealed step that carries the mark requires it, so an executor that
    /// would drop the field and recompute a different digest is never handed
    /// the plan.
    /// </summary>
    public const string ToolStepDependencies = "review:tool-step-dependencies";
}

/// <summary>A resolved, immutable shared-library invocation for one review subject.</summary>
public sealed record ReviewLibraryStepDto(
    string Id,
    int Version,
    string Digest,
    string InputSubjectSha,
    IReadOnlyList<string> RequiredCapabilities,
    int TimeoutSeconds,
    string Slot = "review",
    int MaxDotNetCpuCount = ReviewPlanResourcePolicy.DefaultDotNetMaxCpuCount);

public static class ReviewCommandKinds
{
    public const string Tool = "tool";
    public const string AgentAspect = "agent-aspect";

    public static bool IsAgent(string? value)
        => string.Equals(value, AgentAspect, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// How a baseline-compared review command is compared against the merge base
/// (AGT-2819). Frozen into the review plan so the executor's comparison is
/// immutable for the attempt.
/// </summary>
public static class ReviewBaselineModes
{
    /// <summary>
    /// Diff parsed test-failure names. A suite that is already red over there
    /// still blocks the card for any failure name the merge base did not have.
    /// </summary>
    public const string TestFailures = "test-failures";

    /// <summary>
    /// Compare only the command's exit status. For a lint or build command
    /// there are no failure names to diff, and synthesising one made an
    /// already-red gate look like a new product failure on every card.
    /// </summary>
    public const string ExitStatus = "exit-status";

    public static bool IsExitStatus(string? value)
        => string.Equals(value, ExitStatus, StringComparison.OrdinalIgnoreCase);
}

public sealed record ReviewDependencyScopeDto(
    string WorkingSubdir,
    IReadOnlyList<string> Lockfiles);

public sealed record ReviewPreparationSkipDto(string WorkingSubdir, string Reason);

/// <param name="CoveredByDependencyScopes">
/// True only when the scopes' lockfiles cover everything the command prepares,
/// so a dependency-cache hit on every scope may skip it. A plan without the
/// field runs the command (<see cref="DependencyPreparationSkipPolicy"/>).
/// </param>
public sealed record ReviewPreparationCommandDto(
    string StepId,
    string FileName,
    IReadOnlyList<string> Arguments,
    string WorkingSubdir = "",
    int TimeoutSeconds = 1800,
    IReadOnlyList<ReviewDependencyScopeDto>? DependencyScopes = null,
    ReviewLibraryStepDto? LibraryStep = null,
    bool CoveredByDependencyScopes = false);

public sealed record ScopedReviewPlanDto(
    bool Enabled,
    string FromAttemptId,
    string PreviousResultSha,
    string PreviousIntegrationTipSha,
    int MaximumDeltaFiles,
    IReadOnlyList<string> FindingAspects,
    IReadOnlyList<ReviewVerdictDto> PreviousVerdicts);

public sealed record ReviewCommandDto(
    string StepId,
    string Aspect,
    string FileName,
    IReadOnlyList<string> Arguments,
    bool Required = true,
    int TimeoutSeconds = 1800,
    bool CompareToBaseline = false,
    string ExecutionKind = ReviewCommandKinds.Tool,
    string? Prompt = null,
    string? CliType = null,
    string? Model = null,
    string? ThinkingLevel = null,
    string BaselineMode = ReviewBaselineModes.TestFailures,
    string WorkingSubdir = "",
    ReviewLibraryStepDto? LibraryStep = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    SelectionResult? ModelSelection = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    bool? RequiresCheckoutReads = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    ReviewTestSelectionDto? RequiredTests = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    Guid? RouteCanaryOccurrence = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string? RouteCanaryPin = null,
    /// <summary>
    /// AGT-4654: the earlier tool steps this tool step reads the output of.
    /// Null keeps the serial order: the step waits for every earlier tool
    /// step. An empty list lets it start as soon as the attempt's resource
    /// envelope has room. Omitted from JSON when null, so a plan written
    /// before this field keeps its library digest.
    /// See <see cref="ReviewToolStepDependencies"/>.
    /// </summary>
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<string>? DependsOn = null)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? VerifyKind { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ReviewCommandDto? NonBlockingReviewer { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? SkillOmission { get; init; }
    /// <summary>Length of the complete skill block at the end of Prompt, reserved by the executor.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public int ImplementationSkillBlockLength { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ReviewFindingVerifierRoute? FindingVerifier { get; init; }

    /// <summary>
    /// AGT-4990: the memory the command's execution stage declares in
    /// <c>.agent-studio/project.yml</c>. The review executor admits the command
    /// with it; null keeps the executor's host envelope. Omitted from JSON when
    /// null, so a plan written before this field reads and digests unchanged.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ReviewStageMemoryDto? StageMemory { get; init; }

    /// <summary>
    /// AGT-4990: the environment the command's execution stage declares. The
    /// review executor layers it over the tree-level <c>environment</c> of the
    /// project definition, as the Integration check does
    /// (<see cref="ProjectExecutionStagePolicy"/>).
    /// Null or empty keeps the tree-level environment alone. Omitted from JSON
    /// when null.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, string>? StageEnvironment { get; init; }
}

/// <summary>
/// AGT-4990: the memory values of one execution stage declaration
/// (<see cref="ProjectStageResources"/>) carried into a review command.
/// <paramref name="MemoryBytes"/> is the startup reservation; the measurement
/// fields describe how the Integration check refines it from recorded peaks.
/// </summary>
public sealed record ReviewStageMemoryDto(
    long MemoryBytes,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    long? MeasuredFloorBytes = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    int? PeakMarginPercent = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string? MeasurementGroup = null)
{
    /// <summary>The stage's declared memory, or null when the stage declares none.</summary>
    public static ReviewStageMemoryDto? From(ProjectStageResources? resources)
        => resources is { MemoryBytes: > 0 }
            ? new(resources.MemoryBytes, resources.MeasuredFloorBytes, resources.PeakMarginPercent, resources.MeasurementGroup)
            : null;
}

public sealed record ReviewPlanDto(
    IReadOnlyList<ReviewCommandDto> Commands,
    IReadOnlyList<string> RequiredAspects,
    bool RequiresVisualReview = false,
    bool RequireDifferentHostFailureDomain = false,
    string? IntegrationRef = null,
    IReadOnlyList<ReviewPreparationCommandDto>? Preparation = null,
    IReadOnlyList<string>? PreserveGlobs = null,
    string? BuildProfileFingerprint = null,
    int LibraryVersion = 0,
    string? CarriedOverFrom = null,
    IReadOnlyList<ReviewVerdictDto>? CarriedVerdicts = null,
    ScopedReviewPlanDto? ScopedReview = null,
    string? BriefSha256 = null,
    IReadOnlyList<ReviewSkippedAspectDto>? SkippedAspects = null,
    bool BuildTestDeferredToBatch = false,
    string? TaskMode = null,
    string? TestLevel = null,
    string? TestSelectionDigest = null,
    /// <summary>
    /// Terminal ReviewInfra attempts of the same ReviewSubject (AGT-2841). Kept
    /// for wire compatibility: since AGT-4099 no result of that chain is
    /// reused through this list, and since AGT-4753 candidate results are
    /// reused only from Task Server verification receipts keyed by tree.
    /// </summary>
    IReadOnlyList<string>? VerifyReuseFromAttemptIds = null,
    // AGT-3077: sealed from the project's repository visibility. A private
    // repository is claimable only by an executor that registered the
    // repository-read capability for exactly this repository.
    bool PrivateRepository = false,
    DeepReviewDecisionDto? DeepReviewDecision = null,
    // AGT-3428: set when the repository defines no verify commands and nothing
    // is derivable. Carries the message naming the missing file with a minimal
    // example. The delivery is not integrated while it is set.
    string? VerifyDefinitionMissing = null,
    /// <summary>Rule that required a per-card verify gate instead of batch deferral.</summary>
    string? BuildTestDeferralDisabledReason = null,
    IReadOnlyList<ReviewPreparationSkipDto>? PreparationSkips = null,
    /// <summary>Exact target-branch commit from which the command plan was read.</summary>
    string? PlanCommitSha = null,
    ReviewSuiteSelectionDto? SuiteSelection = null)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public CardDesignReference? DesignReference { get; init; }

    public IReadOnlyList<ProjectTestQuarantine> Quarantines { get; init; } = [];
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? PublishedPlanWaitReason { get; init; }
}

public sealed record ReviewSuiteSelectionDto(IReadOnlyList<string> SelectedSuites,
    IReadOnlyList<string> OmittedSuites, IReadOnlyList<string> Reasons)
{
    public IReadOnlyDictionary<string, string> SuiteCommands { get; init; } = new Dictionary<string, string>();
    public IReadOnlyList<string> AttemptedSuites { get; init; } = [];
    public IReadOnlyDictionary<string, string> SuiteSteps { get; init; } = new Dictionary<string, string>();

    /// <summary>Declared build commands this review leaves out. Null when it keeps them all.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ReviewOmittedBuildDto>? OmittedBuilds { get; init; }

    /// <summary>
    /// AGT-5785: the closest-first .NET file selection behind this review's
    /// "fast .NET review" reasons, as typed rows for the Impacted tests tab.
    /// Null for a review predating this field, a non-.NET change, or one with
    /// no matching .NET test file.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ImpactedTestSelectionAudit? ImpactedTests { get; init; }
}

/// <summary>
/// A build command left out of a review plan. <paramref name="RunsAtIntegration"/>
/// marks a check the delivery still owes: the integration step has to run it.
/// </summary>
public sealed record ReviewOmittedBuildDto(string Command, string Reason, bool RunsAtIntegration = false);

/// <summary>Frozen engine decision visible with the review subject before any review command runs.</summary>
public sealed record DeepReviewDecisionDto(string ReceiptId, string Mode, bool Selected,
    bool Dispatched, string Model, string ThinkingLevel, IReadOnlyList<string> Grounds,
    string? RuleVersionId = null);

public sealed record ReviewSkippedAspectDto(string Aspect, string Reason);

public sealed record CreateReviewSubjectRequest(
    string TaskId,
    string SourceRunId,
    string RepositoryId,
    string? RepositoryUrl,
    string ExpectedResultSha,
    string? ResultRef,
    string? SourceBundleArtifactId,
    string? SourceBundleSha256,
    string? CodingHostId,
    string ReviewPolicyHash,
    ReviewPlanDto Plan,
    string IdempotencyKey);

public sealed record ReviewSubjectDto(
    string SubjectId,
    string TaskId,
    string SourceRunId,
    string RepositoryId,
    string? RepositoryUrl,
    string ExpectedResultSha,
    string? ResultRef,
    string? SourceBundleArtifactId,
    string? SourceBundleSha256,
    string? CodingHostId,
    string ReviewPolicyHash,
    ReviewPlanDto Plan,
    DateTime CreatedAt)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ReviewFindingClaim>? OpenFindings { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ReviewDeliveryRange? DeliveryRange { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ModelCallProjectId { get; init; }
}

/// <summary>The delivery base attested by a fenced handoff or an accepted review of this subject.</summary>
public sealed record ReviewDeliveryRange(string BaseSha, string? ReviewAttemptId = null, string? ReviewedTargetTipSha = null)
{
    public const string Unavailable = "DeliveryRangeUnavailable";

    public static bool MissingFromContainedReview(ReviewReportRequest report)
        => report.Outcome == "ReviewInfra" && report.FailureClassification == Unavailable
           && report.Workspace.MergeBaseSha is { Length: 40 or 64 } sha
           && string.Equals(sha, report.Workspace.ExpectedResultSha, StringComparison.OrdinalIgnoreCase);

    public static ReviewDeliveryRange? FromHandoff(ReviewSubjectDto subject, ImmutableResultEnvelope? envelope)
        => envelope is not null && envelope.SourceRunAttemptId == subject.SourceRunId
           && envelope.RepositoryId == subject.RepositoryId
           && string.Equals(envelope.ResultSha, subject.ExpectedResultSha, StringComparison.OrdinalIgnoreCase)
           && envelope.ImmutableRemoteRef == subject.ResultRef
           && string.Equals(envelope.SourceBundleDigest, subject.SourceBundleSha256, StringComparison.OrdinalIgnoreCase)
            ? new(envelope.BaseSha) : null;

    public static ReviewDeliveryRange? FromReviewedWorkspace(
        ReviewSubjectDto subject, string attemptId, ReviewWorkspaceProofDto workspace)
        => workspace.RepositoryId == subject.RepositoryId && workspace.IntegrationRef == subject.Plan.IntegrationRef
           && !workspace.DirtyBefore && !workspace.DirtyAfter
           && string.Equals(workspace.ExpectedResultSha, subject.ExpectedResultSha, StringComparison.OrdinalIgnoreCase)
           && string.Equals(workspace.ActualHead, subject.ExpectedResultSha, StringComparison.OrdinalIgnoreCase)
           && workspace.IntegrationTipSha is { Length: 40 or 64 } tip && tip.All(Uri.IsHexDigit)
           && workspace.MergeBaseSha is { Length: 40 or 64 } sha && sha.All(Uri.IsHexDigit)
           && !string.Equals(sha, workspace.ActualHead, StringComparison.OrdinalIgnoreCase)
            ? new(sha, attemptId, tip) : null;
}

public sealed record ReviewAttemptDto(
    string AttemptId,
    string SubjectId,
    string TaskId,
    int AttemptNumber,
    string Status,
    string? ExecutorId,
    string? HostId,
    long Fence,
    DateTime CreatedAt,
    DateTime? ReportedAt,
    DateTime? CleanedAt,
    string? Outcome,
    string? FailureClassification,
    // AGT-5038: executor and capability choice recorded before launch; absent on older attempts.
    AttemptExecutionRecord? Execution = null);

public sealed record ReviewLeaseDto(
    string LeaseId,
    string AttemptId,
    string SubjectId,
    string ExecutorId,
    string InstanceId,
    string HostId,
    long Fence,
    DateTime AcquiredAt,
    DateTime ExpiresAt,
    string Status,
    string ResourceNamespace,
    int PortBase,
    long AuthorityEpoch = 0);

public sealed record ReviewClaimRequest(
    string ExecutorId,
    string InstanceId,
    int RequestedTtlSeconds = 120,
    int AvailableSlots = 1,
    IReadOnlyList<string>? RequiredCapabilities = null,
    long? RuntimeCapacityAppliedVersion = null,
    bool PhysicalLaunchReady = false);

/// <summary>
/// An empty review claim always carries <see cref="Reason"/> (AGT-2987). When
/// pending attempts exist that this executor cannot claim, the reason is
/// <see cref="ReviewClaimEmptyReasons.UnclaimablePlanRequirements"/> and the
/// missing capability keys are named, so an empty answer can never be silent.
/// </summary>
public sealed record ReviewClaimResponse(
    string Status,
    ReviewAttemptDto? Attempt = null,
    ReviewSubjectDto? Subject = null,
    ReviewLeaseDto? Lease = null,
    string? Message = null,
    IReadOnlyList<string>? RequiredCapabilities = null,
    IReadOnlyList<string>? CanaryCapabilities = null,
    string? Reason = null,
    IReadOnlyList<string>? MissingCapabilities = null,
    IReadOnlyList<ReviewUnclaimableAttemptDto>? UnclaimableAttempts = null,
    string? AdmissionReason = null,
    // AGT-3840: capability keys the operator asked this executor to re-probe.
    IReadOnlyList<string>? ReprobeCapabilities = null,
    PhysicalHostGrant? PhysicalGrant = null,
    RuntimeCapacitySettingsDto? RuntimeCapacity = null,
    // AGT-4803: why a review was given to, or held from, its own coding host.
    ReviewHostPlacementDto? Placement = null);

/// <summary>
/// AGT-4803: the host placement verdict for one review on its coding host.
/// <see cref="Reason"/> is one of <see cref="ReviewHostPlacementReasons"/>;
/// <see cref="Detail"/> names the other hosts and the load facts behind it.
/// </summary>
public sealed record ReviewHostPlacementDto(
    string Decision,
    string Reason,
    string Detail,
    string CodingHostId,
    DateTime? YieldingSince = null);

/// <summary>AGT-4803: reason codes of a review host placement.</summary>
public static class ReviewHostPlacementReasons
{
    /// <summary>The project requires another host; the coding host never reviews it.</summary>
    public const string DifferentHostRequired = ReviewClaimEmptyReasons.DifferentHostRequired;
    /// <summary>Another host can start it now: free slot, open admission, load below target.</summary>
    public const string DifferentHostPreferred = ReviewClaimEmptyReasons.DifferentHostPreferred;
    /// <summary>No other review host is fresh, open and has a free slot.</summary>
    public const string NoOtherHost = "review-host-no-other-host";
    /// <summary>Other hosts have a free slot, but every one is above its load target.</summary>
    public const string OtherHostsLoaded = "review-host-other-hosts-loaded";
    /// <summary>An idle other host did not claim the review within the preference wait.</summary>
    public const string PreferenceExpired = "review-host-preference-expired";
}

/// <summary>Typed cause of an empty review claim (AGT-2987).</summary>
public static class ReviewClaimEmptyReasons
{
    public const string QueueEmpty = "queue-empty";
    public const string NoAvailableSlot = "no-available-slot";
    public const string ExecutorPaused = "executor-paused";
    public const string QuotaDeferred = "quota-deferred";
    /// <summary>AGT-5225: the Claude sign-in already carries its limit of heavy attempts across all hosts.</summary>
    public const string ClaudeParallelCap = "claude-parallel-cap";
    public const string HostCapabilityMissing = "host-capability-missing";
    public const string HostModelUnavailable = "host-model-unavailable";
    public const string CapabilityAdmission = "capability-admission";
    public const string UnclaimablePlanRequirements = "unclaimable-plan-requirements";
    public const string PlanReaderIncompatible = "plan-reader-incompatible";
    public const string CheckoutRetryDifferentHostRequired = "checkout-retry-different-host-required";
    public const string DifferentHostRequired = "different-review-host-required";
    public const string DifferentHostPreferred = "different-review-host-preferred";
    public const string PublishedPlanUnavailable = "review-published-plan-unavailable";
    /// <summary>SM-11: every queued subject was coded by the claiming principal.</summary>
    public const string CodingPrincipalExcluded = "coding-principal-excluded";
    /// <summary>AGT-3647: the executor is drained for a deploy and admits no new review.</summary>
    public const string ExecutorDraining = "executor-draining";
    /// <summary>AGT-5431: runs the machine just received reserve the memory the next review needs.</summary>
    public const string HostStartMemory = "host-start-memory";
}

public enum ReviewHostPlacementDecision
{
    Admit,
    WaitForRequiredHost,
    YieldToOtherHost,
}

public static class ReviewHostPlacementPolicy
{
    /// <summary>
    /// AGT-4803: how long a preferred review waits for an idle other host
    /// before its coding host takes it. An idle host claims on its next poll,
    /// seconds after the review is queued, and a host that stops polling
    /// leaves the alternatives after the two-minute heartbeat window. Five
    /// minutes covers both with margin and bounds the cost of a wrong guess;
    /// on 7 December 2026 the preference held reviews for three hours.
    /// </summary>
    public static readonly TimeSpan PreferenceWait = TimeSpan.FromMinutes(5);

    /// <param name="hasIdleEligibleDifferentHost">
    /// Another host can start the review now. AGT-4803: a host above its load
    /// target does not count, even with a free slot.
    /// </param>
    /// <param name="preferenceExpired">
    /// The review has yielded for longer than <see cref="PreferenceWait"/>
    /// without the other host claiming it. Never lifts a required separation.
    /// </param>
    public static ReviewHostPlacementDecision Decide(
        string? codingHostId,
        string reviewHostId,
        bool requireDifferentHost,
        bool hasIdleEligibleDifferentHost,
        bool preferenceExpired = false)
    {
        if (string.IsNullOrWhiteSpace(codingHostId)
            || !string.Equals(codingHostId, reviewHostId, StringComparison.Ordinal))
            return ReviewHostPlacementDecision.Admit;
        if (requireDifferentHost) return ReviewHostPlacementDecision.WaitForRequiredHost;
        return hasIdleEligibleDifferentHost && !preferenceExpired
            ? ReviewHostPlacementDecision.YieldToOtherHost
            : ReviewHostPlacementDecision.Admit;
    }

    /// <summary>Whether a review that first yielded at <paramref name="yieldingSince"/> may now stay on its coding host.</summary>
    public static bool PreferenceExpired(DateTime? yieldingSince, DateTime nowUtc)
        => yieldingSince is { } since && nowUtc - since >= PreferenceWait;
}

/// <summary>A pending attempt the claiming executor cannot take, and the keys it lacks.</summary>
public sealed record ReviewUnclaimableAttemptDto(
    string AttemptId,
    string TaskKey,
    DateTime CreatedAt,
    IReadOnlyList<string> MissingCapabilities);

/// <summary>
/// Builds the empty claim answer both Task Server implementations return, so
/// the unclaimable case reads the same on either side of the wire.
/// </summary>
public static class ReviewClaimEmptyResponses
{
    /// <summary>Upper bound of attempts named in one response; the count stays exact in the message.</summary>
    public const int MaxNamedAttempts = 20;

    public static ReviewClaimResponse Empty(string reason, string message)
        => new("empty", Message: message, Reason: reason);

    /// <summary>
    /// The unclaimable answer when <paramref name="unclaimable"/> is not empty;
    /// otherwise the fallback reason and message.
    /// </summary>
    public static ReviewClaimResponse ForQueue(
        IReadOnlyList<ReviewUnclaimableAttemptDto> unclaimable,
        string fallbackReason,
        string fallbackMessage)
    {
        if (unclaimable.Count == 0) return Empty(fallbackReason, fallbackMessage);
        var ordered = unclaimable
            .OrderBy(item => item.CreatedAt)
            .ThenBy(item => item.AttemptId, StringComparer.Ordinal)
            .ToArray();
        var missing = ordered
            .SelectMany(item => item.MissingCapabilities)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();
        var oldest = ordered[0];
        // AGT-3077: a missing repository-read key is an operator setup step,
        // not a toolchain gap; say which credential the host lacks.
        var repositoryAccess = missing.FirstOrDefault(key =>
            key.StartsWith(ReviewRepositoryAccessPolicy.ReadCapabilityPrefix, StringComparison.Ordinal));
        return new ReviewClaimResponse(
            "empty",
            Message: $"{ordered.Length} pending ReviewAttempt(s) require capabilities this review executor did not "
                     + $"register: {string.Join(", ", missing)}. Oldest: {oldest.AttemptId} ({oldest.TaskKey})."
                     + (repositoryAccess is null
                         ? string.Empty
                         : " " + ReviewRepositoryAccessPolicy.RefusalMessage(repositoryAccess)),
            Reason: ReviewClaimEmptyReasons.UnclaimablePlanRequirements,
            MissingCapabilities: missing,
            UnclaimableAttempts: ordered.Take(MaxNamedAttempts).ToArray());
    }
}

public sealed record ReviewLeaseRenewRequest(
    string ExecutorId,
    string InstanceId,
    string LeaseId,
    long Fence,
    string IdempotencyKey,
    int RequestedTtlSeconds = 120,
    long AuthorityEpoch = 0,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    int? CodexSteps = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    int? CodexWaitingSteps = null)
{
    public bool HasValidCodexCounts() => CodexSteps is not < 0
        && (CodexWaitingSteps is null || CodexWaitingSteps >= 0 && CodexWaitingSteps <= CodexSteps);
}

/// <summary>
/// Takeover of one specific ReviewAttempt by the executor that still owns its
/// running detached worker. A replacement daemon sends this after a planned
/// restart when it has proven the worker alive but the Task Server refused the
/// handed-off lease. The previous lease identity is the continuity proof: only
/// an attempt whose recorded authority is exactly that handed-off lease, and
/// whose lease is no longer live, may be re-fenced this way. Everything else
/// stays a fresh claim.
/// </summary>
public sealed record ReviewReClaimRequest(
    string ExecutorId,
    string InstanceId,
    string PreviousLeaseId,
    long PreviousFence,
    string IdempotencyKey,
    int RequestedTtlSeconds = 120);

/// <summary>
/// One provider-reported model's usage. A null model with requested-fallback
/// provenance retains the request without claiming the provider echoed it.
/// </summary>
public sealed record ReviewModelUsageDto(
    string? Model,
    long InputTokens,
    long OutputTokens,
    long CacheReadTokens,
    long CacheCreationTokens,
    bool? InputIncludesCached,
    string? PinnedModel = null,
    bool ModelMismatch = false,
    string ModelSource = "observed");

public sealed record ReviewCommandEvidenceDto(
    string StepId,
    string Aspect,
    string FileName,
    IReadOnlyList<string> Arguments,
    string ExpectedResultSha,
    string HeadBefore,
    string TreeBefore,
    DateTime StartedAt,
    DateTime FinishedAt,
    int? ExitCode,
    string? Signal,
    string StdoutSha256,
    string StderrSha256,
    string? BaselineSha = null,
    IReadOnlyList<string>? NewFailures = null,
    IReadOnlyList<string>? PreExistingFailures = null,
    bool BaselineCacheHit = false,
    bool RetryPerformed = false,
    IReadOnlyList<string>? FlakyQuarantinedFailures = null,
    string Phase = "verification",
    string WorkspaceRole = "candidate",
    ReviewCommandBudgetEvidenceDto? Budget = null,
    bool DependencyCacheHit = false,
    IReadOnlyList<ReviewDependencyCacheEvidenceDto>? DependencyCache = null,
    string ExecutionKind = ReviewCommandKinds.Tool,
    string ExecutionLocation = "remote",
    string? ExecutorId = null,
    string? HostId = null,
    string? AttemptId = null,
    string? Model = null,
    string? ThinkingLevel = null,
    long InputTokens = 0,
    long OutputTokens = 0,
    long CacheReadTokens = 0,
    long CacheCreationTokens = 0,
    bool? InputIncludesCached = null,
    string? BaselineReusedFromAttemptId = null,
    long BaselineReusedAgeSeconds = 0,
    /// <summary>
    /// Exit code the same command produced on the merge base, when the frozen
    /// plan asked for a baseline comparison (AGT-2819). Null means no baseline
    /// run happened, which attributes any failure to the delivery.
    /// </summary>
    int? BaselineExitCode = null,
    ReviewLibraryStepDto? LibraryStep = null,
    DeliveryFailureDiagnosisResult? Diagnosis = null,
    /// <summary>Additional class or exact-test filter; Arguments retain the frozen plan.</summary>
    string? RepeatFilter = null,
    /// <summary>Failed test names observed passing in a narrowed repeat or base control.</summary>
    IReadOnlyList<string>? RepeatObservedTests = null,
    /// <summary>Original candidate failures, retained after a repeat clears comparison failures.</summary>
    IReadOnlyList<string>? InitialFailures = null,
    /// <summary>
    /// The earlier attempt whose passed result this candidate verify command
    /// carries instead of executing again (AGT-2841; since AGT-4753 from a
    /// verification receipt). Null means the command ran in this attempt.
    /// </summary>
    string? VerifyReusedFromAttemptId = null,
    long VerifyReusedAgeSeconds = 0,
    /// <summary>
    /// Bounded, secret-scrubbed end of both streams of a failed command
    /// (AGT-3430). The full logs are deleted with the attempt; this tail is
    /// what survives in the settled report. Null for a passed command.
    /// </summary>
    ReviewCommandOutputTailDto? OutputTail = null,
    /// <summary>
    /// How a clean repeat that exited zero showed it ran the previously failed
    /// tests (AGT-3650), one of <see cref="ReviewRepeatObservation"/>. Null when
    /// the failure names had no shape the repeat output could be checked for.
    /// </summary>
    string? RepeatObservation = null,
    IReadOnlyDictionary<string, string>? FailureMessages = null,
    string? CliType = null,
    SelectionResult? ModelSelection = null)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ObservedCliType { get; init; }
    /// <summary>
    /// How the provider call of an agent command ended, one of <see cref="ProviderCallCauses"/>.
    /// Null for tool commands and for runners that do not send it.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ProviderCause { get; init; }
    public string? PinnedModel { get; init; }
    public bool ModelMismatch { get; init; }
    public string? ModelSource { get; init; }
    /// <summary>Authoritative per-model rows; aggregate counters are for display only.</summary>
    public IReadOnlyList<ReviewModelUsageDto>? ModelUsage { get; init; }
    public PostMergeEnvelopeFingerprint? Envelope { get; init; }
    public IReadOnlyList<TestQuarantineHit> QuarantinedFailures { get; init; } = [];
    /// <summary>Bounded exact-test controls for candidate-only assertions in a mixed failing run.</summary>
    public IReadOnlyList<ReviewAssertionEvidenceDto> AssertionEvidence { get; init; } = [];
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ReviewTestRunEvidenceDto? TestRun { get; init; }
    /// <summary>
    /// AGT-4654: set when this step's result came from one <c>dotnet test</c>
    /// run that combined the filters of several planned steps of the same test
    /// project. Only a clean pass of the combined run is attributed this way;
    /// any other result runs every step on its own.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ReviewMergedTestRunDto? MergedTestRun { get; init; }
    /// <summary>
    /// AGT-4753: the verification receipt key of a candidate tool command, and
    /// for a command taken from a receipt, its source and original duration.
    /// Null for commands outside receipt reuse.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ReviewCommandVerifyReceiptDto? VerifyReceipt { get; init; }
}

/// <summary>The planned steps one combined test run covered, and the filter it ran with.</summary>
public sealed record ReviewMergedTestRunDto(IReadOnlyList<string> StepIds, string Filter);

public sealed record ReviewTestSelectionDto(string Filter, IReadOnlyList<string> Classes);

public sealed record ReviewTestCaseEvidenceDto(string Class, string Name, string Outcome)
{
    // Runner-local evidence from the TRX test definition, independent of the display name.
    [System.Text.Json.Serialization.JsonIgnore]
    public string? FilterFullyQualifiedName { get; init; }
}

public sealed record ReviewTestRunEvidenceDto(
    string Filter, string Head, string Tree, string? TrxSha256,
    IReadOnlyList<ReviewTestCaseEvidenceDto> Cases, string? IncompleteReason);

/// <summary>
/// Evidence levels for a passing clean repeat (AGT-3650). A test-name proof
/// saw each previously failed test reported as passed. A test-file proof saw
/// only the test files that held them reported as passed, which is what a
/// reporter that names failing tests alone (Vitest's default) leaves.
/// </summary>
public static class ReviewRepeatObservation
{
    public const string TestNames = "test-names";
    public const string TestFiles = "test-files";

    public static bool IsKnown(string? value) => value is TestNames or TestFiles;
}

/// <summary>
/// The last <see cref="MaximumCharacters"/> characters of one failed
/// command's stdout and stderr, with secret-shaped values redacted. A
/// truncated stream says so, so a reader knows the tail is not the whole log.
/// </summary>
public sealed record ReviewCommandOutputTailDto(
    string Stdout,
    string Stderr,
    bool StdoutTruncated,
    bool StderrTruncated)
{
    /// <summary>Upper bound per stream, in characters.</summary>
    public const int MaximumCharacters = 4096;
}

/// <summary>
/// The one word every surface uses for a test failure that a targeted re-run
/// cleared: the remote review executor's baseline comparison and, since
/// AGT-2853, the Windows build/test integration gate. Both write the same
/// evidence fields (<c>RetryPerformed</c> plus the quarantined test names) and
/// the same classification, so an operator reading a gate log and an operator
/// reading a review verdict see the same fact under the same name.
/// </summary>
public static class ReviewFlakyQuarantine
{
    /// <summary>Verdict/evidence classification for a re-run-cleared failure.</summary>
    public const string Classification = "FlakyQuarantine";
}

/// <summary>
/// One sentence for a baseline verify result that was reused from an earlier
/// attempt instead of re-executed. The executor's verdict summary, the
/// Markdown grade, and the card review projection all read this, so the three
/// surfaces cannot word the same fact differently.
/// </summary>
public static class ReviewBaselineReuse
{
    public const string ExecutedInThisAttempt = "baseline executed in this attempt";

    public static string Citation(string attemptId, long ageSeconds)
        => $"baseline result reused from attempt {attemptId} ({DescribeAge(ageSeconds)})";

    public static string DescribeAge(long ageSeconds)
    {
        var age = TimeSpan.FromSeconds(Math.Max(0, ageSeconds));
        if (age.TotalMinutes < 1) return $"{age.Seconds}s";
        if (age.TotalHours < 1) return $"{(int)age.TotalMinutes}m";
        return $"{(int)age.TotalHours}h {age.Minutes}m";
    }
}

/// <summary>
/// One sentence for a passed candidate verify result that a review took from
/// a verification receipt of an earlier review attempt of the same tree
/// instead of executing it again (AGT-2841, AGT-4753). The executor's verdict
/// summary, the Markdown grade, and the card review projection all read this,
/// as they do for <see cref="ReviewBaselineReuse"/>.
/// </summary>
public static class ReviewVerifyReuse
{
    public const string ExecutedInThisAttempt = "executed in this attempt";

    public static string Citation(string attemptId, long ageSeconds)
        => $"verify result reused from attempt {attemptId} ({ReviewBaselineReuse.DescribeAge(ageSeconds)})";
}

public sealed record ReviewCommandBudgetEvidenceDto(
    string Name,
    long LimitMs,
    long ConsumedMs,
    bool Violated);

public sealed record ReviewDependencyCacheEvidenceDto(
    string Scope,
    string State,
    string Reason,
    string LockHash,
    IReadOnlyList<string> Lockfiles,
    bool InstallRan);

/// <param name="IntegrationRef">
/// Integration line the executor resolved its review baseline against, from the
/// immutable plan. Null when the plan carried none.
/// </param>
/// <param name="MergeBaseSha">
/// Merge base between <paramref name="ExpectedResultSha"/> and a freshly fetched
/// <paramref name="IntegrationRef"/> - the exact base this review verified the
/// delivery on top of. Null when the executor could not resolve one; a consumer
/// must then treat the reviewed base as unknown (AGT-2839).
/// </param>
/// <param name="IntegrationTipSha">
/// Exact integration tip captured before verification commands. Null for legacy
/// or resumed attempts without that provenance. TreeHash identifies the tested
/// tree; merge-base equality alone never proves that an integration tip matches.
/// </param>
public sealed record ReviewWorkspaceProofDto(
    string RepositoryId,
    string ExpectedResultSha,
    string ActualHead,
    string TreeHash,
    bool DirtyBefore,
    bool DirtyAfter,
    string WorkspaceIdentity,
    string ResourceNamespace,
    string? IntegrationRef = null,
    string? MergeBaseSha = null,
    string? IntegrationTipSha = null,
    IReadOnlyList<string>? ChangedPaths = null)
{
    // ChangedPaths retains the target-baseline scope for deterministic diagnosis.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? DeliveryChangedPaths { get; init; }

    // Settlement journal compaction metadata. Defaults preserve older report hashes.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool ChangedPathsSameAsDelivery { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? OriginalChangedPathCount { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? OriginalDeliveryChangedPathCount { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    public bool PathsShortened => OriginalChangedPathCount.HasValue || OriginalDeliveryChangedPathCount.HasValue;

    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<string>? ReviewedPaths => DeliveryChangedPaths ?? ChangedPaths;

    [System.Text.Json.Serialization.JsonIgnore]
    public int? ReviewedPathCount => DeliveryChangedPaths is not null
        ? OriginalDeliveryChangedPathCount ?? DeliveryChangedPaths.Count
        : OriginalChangedPathCount ?? ChangedPaths?.Count;
}

public sealed record ReviewEnvironmentDto(
    string HostId,
    string ExecutorId,
    string InstanceId,
    string OsDescription,
    string Architecture,
    string RuntimeVersion,
    IReadOnlyDictionary<string, string> Toolchain,
    IReadOnlyDictionary<string, string> Isolation,
    ReviewWorkerProvenanceDto? Worker = null)
{
    public PostMergeEnvelopeFingerprint? Envelope { get; init; }
}

/// <summary>
/// Which agent-host build actually produced a verdict. The detached review
/// worker survives a daemon restart on purpose (AGT-2753), so a replacement
/// daemon can report an attempt that an older release graded. A report that
/// names only the executor and the fence cannot tell those two cases apart
/// (AGT-2863), so the worker's release id and resolved binary path travel with
/// the evidence next to the daemon release that submitted it.
/// </summary>
public sealed record ReviewWorkerProvenanceDto(
    string WorkerReleaseId,
    string WorkerBinaryPath,
    string DaemonReleaseId);

/// <summary>
/// Pure reading of <see cref="ReviewWorkerProvenanceDto"/>. A worker can only
/// have been launched by an earlier daemon generation on the same host, so a
/// release that differs from the reporting daemon's is by construction the
/// superseded one.
/// </summary>
public static class ReviewWorkerProvenancePolicy
{
    /// <summary>Recorded when a pre-AGT-2863 worker or slot record is adopted.</summary>
    public const string Unknown = "unknown";

    public static bool IsKnown(string? releaseId)
        => !string.IsNullOrWhiteSpace(releaseId)
           && !string.Equals(releaseId.Trim(), Unknown, StringComparison.OrdinalIgnoreCase);

    public static bool ReleasesDiffer(string? workerReleaseId, string? daemonReleaseId)
        => IsKnown(workerReleaseId)
           && IsKnown(daemonReleaseId)
           && !string.Equals(workerReleaseId, daemonReleaseId, StringComparison.Ordinal);

    public static bool ReleasesDiffer(ReviewWorkerProvenanceDto? provenance)
        => provenance is not null
           && ReleasesDiffer(provenance.WorkerReleaseId, provenance.DaemonReleaseId);

    /// <summary>
    /// The one operator-facing sentence about a superseded grading build. Kept
    /// here so the runner log, the grade file, and the card cannot drift.
    /// </summary>
    public static string? SupersededNotice(string? workerReleaseId, string? daemonReleaseId)
        => ReleasesDiffer(workerReleaseId, daemonReleaseId)
            ? $"graded by release {workerReleaseId}, current {daemonReleaseId}"
            : null;

    public static string? SupersededNotice(ReviewWorkerProvenanceDto? provenance)
        => provenance is null
            ? null
            : SupersededNotice(provenance.WorkerReleaseId, provenance.DaemonReleaseId);
}

public sealed record ReviewVerdictDto(
    string Aspect,
    string Status,
    string Classification,
    string Summary,
    string? EvidenceChecked = null,
    string? Missing = null,
    DeliveryFailureDiagnosisResult? Diagnosis = null,
    string? CarriedOverFrom = null)
{
    /// <summary>Display evidence only. The parent verdict has sole grading authority.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public NonBlockingReviewResult? NonBlockingReview { get; init; }

    /// <summary>AGT-5869: the delivered pictures this verdict judged, by delivered name. Null: the reviewer did not record them.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Pictures { get; init; }

    /// <summary>On a settled block, null permits aspect-level fallback and an empty list records that no structured claim qualified.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ReviewFindingClaim>? FindingClaims { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ReviewFindingRecheck>? FindingRechecks { get; init; }

    /// <summary>Derived from the authoritative earlier round at report admission, never from wire data.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    internal ReviewFindingClaim? CitedPriorFinding { get; init; }

    /// <summary>AGT-5267: findings that name a delivered skill, for its owner role. Not part of grading.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ReviewFindingClaim>? SkillFindings { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ReviewFindingVerification? FindingVerification { get; init; }

    /// <summary>The executor supplied checkout access instructions, including when running an older frozen plan.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool UsesDossierCheckout { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? PreviousEvidenceChecked { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? PreviousRecheck { get; init; }

    /// <summary>
    /// Exact texts of the brief that a content block claims are missing from <see cref="ExpectedIn"/>.
    /// Null from an executor that does not know the field; see <see cref="ReviewContentClaimPolicy"/>.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Expected { get; init; }

    /// <summary>Repository path of the delivered file that should contain <see cref="Expected"/>.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ExpectedIn { get; init; }

    /// <summary>
    /// One answer per acceptance condition of the brief, from the requirement-fit aspect (AGT-5870).
    /// Null from an executor that does not know the list; empty when its reviewer listed nothing.
    /// See <see cref="ReviewConditionPolicy"/>.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ReviewConditionDto>? Conditions { get; init; }
}

public sealed record NonBlockingReviewResult(
    string Model, string Status, string Classification, string Summary,
    string? EvidenceChecked, string? Missing, ReviewCommandEvidenceDto? Command);

/// <summary>
/// Enforces the citation contract for semantic review blocks. A model may
/// refuse a delivery only after naming both the material it checked and the
/// exact missing file, section, or contract. An uncited refusal remains useful
/// reviewer feedback, but it is downgraded to a concern and cannot drive the
/// acceptance rail.
/// </summary>
public static class ReviewVerdictCitationPolicy
{
    public const string BlockWithoutCitation = "block-without-citation";

    public static ReviewReportRequest NormalizeReport(
        ReviewReportRequest request,
        IEnumerable<string> semanticAspects,
        ReviewPlanDto? plan = null,
        IReadOnlyList<ReviewFindingClaim>? previous = null)
    {
        var aspects = semanticAspects.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var qualityCommand = plan?.Commands.FirstOrDefault(command =>
            ReviewCommandKinds.IsAgent(command.ExecutionKind)
            && CodeQualityReviewPolicy.IsCodeQuality(command.Aspect));
        var verdicts = request.Verdicts.Select(verdict =>
        {
            if (!aspects.Contains(verdict.Aspect)) return verdict;
            var checkedVerdict = qualityCommand?.FindingVerifier is not null && CodeQualityReviewPolicy.IsCodeQuality(verdict.Aspect)
                ? ReviewFindingVerificationPolicy.Settle(verdict, request.Workspace.ReviewedPaths ?? [],
                    qualityCommand.FindingVerifier.Enabled, previous)
                : CodeQualityReviewPolicy.Normalize(verdict, qualityCommand?.Prompt);
            return Normalize(ReviewFindingIdentity.BindPriorCitation(checkedVerdict, previous), semanticAspect: true);
        }).ToArray();
        var downgrade = verdicts.FirstOrDefault(verdict => verdict.Classification == BlockWithoutCitation)
            ?? verdicts.Where((verdict, index) =>
                CodeQualityReviewPolicy.IsCodeQuality(verdict.Aspect)
                && CodeQualityReviewPolicy.IsHumanFeedback(verdict.Classification)
                && ReviewGradingPolicy.IsBlockingToken(request.Verdicts[index].Status)
                && ReviewGradingPolicy.IsConcernToken(verdict.Status)).FirstOrDefault();
        return SettleDowngrade(request, verdicts, downgrade);
    }

    /// <summary>
    /// Stores checked verdicts. When a block was downgraded and no other verdict
    /// blocks, the refusal it caused no longer stands and the report passes.
    /// </summary>
    internal static ReviewReportRequest SettleDowngrade(
        ReviewReportRequest request, IReadOnlyList<ReviewVerdictDto> verdicts, ReviewVerdictDto? downgrade)
    {
        var downgraded = downgrade is not null;
        var stillBlocked = verdicts.Any(verdict => ReviewGradingPolicy.IsBlockingToken(verdict.Status));
        return request with
        {
            Verdicts = verdicts,
            Outcome = downgraded && !stillBlocked
                && string.Equals(request.Outcome, "ProductFailure", StringComparison.OrdinalIgnoreCase)
                    ? "Pass"
                    : request.Outcome,
            FailureClassification = downgraded && !stillBlocked && !ReviewCheckoutReadPolicy.IsFailure(request)
                ? downgrade!.Classification
                : request.FailureClassification,
        };
    }

    public static ReviewVerdictDto Normalize(ReviewVerdictDto verdict, bool semanticAspect)
    {
        if (!semanticAspect
            || !ReviewGradingPolicy.IsBlockingToken(verdict.Status)
            || HasCitation(verdict))
            return verdict;

        return verdict with
        {
            Status = "concerns",
            Classification = BlockWithoutCitation,
            Summary = string.IsNullOrWhiteSpace(verdict.Summary)
                ? "The reviewer requested a block without citing the checked evidence and exact missing gap."
                : verdict.Summary.Trim() + " (Block downgraded because no review-material citation and exact missing gap were supplied.)",
        };
    }

    public static bool HasCitation(ReviewVerdictDto verdict)
        => Meaningful(verdict.EvidenceChecked)
           && Meaningful(verdict.Missing);

    internal static bool Meaningful(string? value)
        => !string.IsNullOrWhiteSpace(value)
           && !string.Equals(value.Trim(), "none", StringComparison.OrdinalIgnoreCase)
           && !string.Equals(value.Trim(), "n/a", StringComparison.OrdinalIgnoreCase);
}

public sealed record ReviewArtifactEvidenceDto(
    string Name,
    string MediaType,
    string Sha256,
    long SizeBytes,
    string? ContentBase64 = null);

public static class ReviewArtifactNames
{
    /// <summary>AGT-5623: one line per raise of the review worker's memory limit and per command stopped at it.</summary>
    public const string WorkerMemory = "worker-memory.log";
}

public static class ReviewToolchainFailurePolicy
{
    public static bool IsUnavailable(
        IReadOnlyList<ReviewCommandEvidenceDto> commands,
        IReadOnlyList<ReviewArtifactEvidenceDto> artifacts)
        => commands.Any(command =>
            command.Phase == "verification"
            && (command.ExitCode == 127
                || ArtifactsContainMissingAngularToolchain(artifacts, command)));

    private static bool ArtifactsContainMissingAngularToolchain(
        IReadOnlyList<ReviewArtifactEvidenceDto> artifacts,
        ReviewCommandEvidenceDto command)
        => artifacts.Any(artifact =>
        {
            if (artifact.ContentBase64 is null
                || (!string.Equals(artifact.Sha256, command.StdoutSha256, StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(artifact.Sha256, command.StderrSha256, StringComparison.OrdinalIgnoreCase)))
                return false;
            try
            {
                var text = System.Text.Encoding.UTF8.GetString(
                    Convert.FromBase64String(artifact.ContentBase64));
                return text.Replace('\\', '/').Contains(
                    "node_modules/@angular/cli/bin/ng.js",
                    StringComparison.OrdinalIgnoreCase);
            }
            catch (FormatException)
            {
                return false;
            }
        });
}

public sealed record WorkerResourceMeasurement(double? CpuSeconds, long? MemoryPeakBytes, string Method);

public sealed record ReviewReportRequest(
    string ExecutorId,
    string InstanceId,
    string LeaseId,
    long Fence,
    string IdempotencyKey,
    string Outcome,
    string? FailureClassification,
    string? Summary,
    ReviewWorkspaceProofDto Workspace,
    ReviewEnvironmentDto Environment,
    IReadOnlyList<ReviewCommandEvidenceDto> Commands,
    IReadOnlyList<ReviewArtifactEvidenceDto> Artifacts,
    IReadOnlyList<ReviewVerdictDto> Verdicts,
    long AuthorityEpoch = 0,
    string? BriefSha256 = null,
    IReadOnlyList<ReviewSkippedAspectDto>? SkippedAspects = null,
    bool ArtifactsReduced = false,
    string? QualityStudioCodeQualityMode = null,
    ReviewSuiteSelectionDto? SuiteSelection = null)
{
    public IReadOnlyList<ProjectTestQuarantine> Quarantines { get; init; } = [];
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ReviewFindingRound? FindingRound { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ReviewTargetMergeConflictDto? TargetMergeConflict { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ReviewCostDto? Cost { get; init; }
    /// <summary>AGT-4753: commands taken from verification receipts, minutes saved, and receipt conflicts.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ReviewVerifyReuseSummaryDto? VerifyReuse { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public WorkerResourceMeasurement? WorkerResources { get; init; }
}

public sealed record ReviewTargetMergeConflictDto(string IntegrationTipSha, IReadOnlyList<string> Files)
{
    public string Summary() => $"The delivery conflicts with the integration branch in these files: {string.Join(", ", Files)}. Integration tip {IntegrationTipSha}.";

    public static bool IsValid(ReviewReportRequest report, ReviewPlanDto? plan)
        => !string.IsNullOrWhiteSpace(plan?.IntegrationRef)
           && string.Equals(plan.IntegrationRef, report.Workspace.IntegrationRef, StringComparison.Ordinal)
           && report.TargetMergeConflict is { IntegrationTipSha: { Length: 40 or 64 } tip, Files.Count: > 0 } conflict
           && tip.All(Uri.IsHexDigit)
           && string.Equals(tip, report.Workspace.IntegrationTipSha, StringComparison.OrdinalIgnoreCase)
           && conflict.Files.All(file => !string.IsNullOrEmpty(file) && !file.Contains('\0'))
           && report.Commands.Count == 0 && report.Verdicts.Count == 0;
}

/// <summary>
/// State of the task-folder evidence write (grade markdown, aspect files,
/// timeline entries) behind a settled report. The settlement itself is
/// synchronous and durable; evidence projection runs afterwards on a
/// background queue (AGT-2762) so a slow host cannot hold the report request
/// open.
/// </summary>
public static class ReviewEvidenceProjectionStatus
{
    /// <summary>Evidence projection was handed to the background queue.</summary>
    public const string Queued = "queued";

    /// <summary>
    /// This report replayed an idempotency key that was already settled;
    /// evidence projection from the original delivery is unaffected and was
    /// not re-run.
    /// </summary>
    public const string Duplicate = "duplicate";
}

public sealed record ReviewReportDto(
    string ReportId,
    string AttemptId,
    string SubjectId,
    string Outcome,
    string? FailureClassification,
    string? Summary,
    string ReportSha256,
    DateTime ReceivedAt,
    bool RetryScheduled,
    string TaskState,
    string EvidenceProjection = ReviewEvidenceProjectionStatus.Queued);

public sealed record ReviewCleanupRequest(
    string ExecutorId,
    string InstanceId,
    string LeaseId,
    long Fence,
    string IdempotencyKey,
    bool WorkspaceRemoved,
    string? FailureClassification = null,
    long AuthorityEpoch = 0);

public sealed record ReviewCleanupResponse(
    string Status,
    string AttemptId,
    DateTime CleanedAt,
    bool RetryScheduled);

/// <summary>Original assertion identity and isolated measurements, retained through report grading.</summary>
public sealed record ReviewAssertionEvidenceDto(
    string Test, string? Filter, string? Fingerprint, string? RepeatFingerprint,
    ReviewCommandEvidenceDto? Repeat, ReviewCommandEvidenceDto? Control, string? IncompleteReason);
