using System.Text.Json.Serialization;

namespace AgentStudio.TaskServer.Contracts;

/// <summary>One exact-tip T3 check. A skipped check is evidence but does not change the verdict.</summary>
public sealed record PostMergeRunRecord(
    string Id, string Project, string Kind, string TipSha, string? WindowFromSha,
    DateTimeOffset? WindowOpenedAtUtc, DateTimeOffset? WindowClosedAtUtc, int MergeCount,
    IReadOnlyList<string> Commands, IReadOnlyList<PostMergeCommandVerdict> Verdicts,
    string Status, DateTimeOffset StartedAtUtc, DateTimeOffset? FinishedAtUtc,
    string? Reason = null,
    PostMergeFailureEvidence? Failure = null,
    double? StartLoadPerCore = null,
    int? StartOccupiedSlots = null)
{
    /// <summary>Optional test observations keyed by the exact verdict command.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, FullCheckReport>? Reports { get; init; }
    public string? ExecutionHost { get; init; }
    public string? ExecutionPlane { get; init; }
    /// <summary>
    /// RT-3 (AGT-3988): one verdict per test that failed in this run, with every
    /// attempt (initial, same-SHA repeat, last-green control, bisect points).
    /// Null on receipts of older runners.
    /// </summary>
    public IReadOnlyList<PostMergeTestVerdict>? TestVerdicts { get; init; }
    /// <summary>
    /// The evidence of every further red suite when a nightly suite failed beside another suite;
    /// <see cref="Failure"/> keeps the first. Null otherwise and on older receipts.
    /// </summary>
    public IReadOnlyList<PostMergeFailureEvidence>? FurtherFailures { get; init; }

    /// <summary>The evidence that belongs to a suite. Receipts with one failure use it for every test.</summary>
    public PostMergeFailureEvidence? FailureFor(string? suiteId)
        => FurtherFailures?.FirstOrDefault(failure => failure.SuiteId == suiteId) ?? Failure;

    /// <summary>RT-3: every focused run (repeat, control, bisect) and test-project build with its duration.</summary>
    public IReadOnlyList<PostMergeFocusedRun>? FocusedRuns { get; init; }
    /// <summary>RT-3 (RT-D10 B, fingerprint part): the test envelope the run's commands saw.</summary>
    public PostMergeEnvelopeFingerprint? Envelope { get; init; }
    public IReadOnlyList<PostMergeCommandMemory>? CommandMemory { get; init; }
    public ReviewSuiteSelectionDto? SuiteSelection { get; init; }
    /// <summary>Measured envelope checks when available. Null keeps compatibility with pre-RT-6 receipts.</summary>
    public bool? EnvelopeCanaryPassed { get; init; }

    /// <summary>Set by Studio from its registered execution host on first terminal delivery.</summary>
    public bool? HostEnvelopeUnavailable { get; init; }

    public const string MissingEnvelopeReason = "Run had no reference envelope.";

    /// <summary>
    /// The signal that proves the missing envelope: a <see cref="PostMergeEnvelopeSignals"/> value, or
    /// null when the receipt has none. The host signal wins when both are present.
    /// </summary>
    public string? MissingEnvelopeSignal()
        => HostEnvelopeUnavailable == true ? PostMergeEnvelopeSignals.HostEnvelopeUnavailable
            : EnvelopeCanaryPassed == false
            || TestEnvelope.CanaryFailed(Failure?.FailingTests ?? [])
            || TestEnvelope.CanaryFailed(Verdicts.Where(verdict => verdict.ExitCode != 0)
                .SelectMany(verdict => verdict.FailedTests ?? []))
            || TestVerdicts?.Any(test => TestEnvelope.CanaryFailed([test.Test])
                && test.Attempts.Any(attempt => attempt.Result == PostMergeTestResults.Fail)) == true
                ? PostMergeEnvelopeSignals.CanaryFailed : null;

    public bool HasMissingEnvelopeEvidence() => MissingEnvelopeSignal() is not null;
    public bool? FingerprintMatchesReference { get; init; }
    public PostMergeEnvelopeFingerprint? ReferenceEnvelope { get; init; }
    public IReadOnlyList<string> FlakyTests => Verdicts.SelectMany(verdict => verdict.FlakyTests ?? [])
        .Distinct(StringComparer.Ordinal).ToArray();
    public int FlakyCount => FlakyTests.Count;
}

public sealed record PostMergeCommandVerdict(string Command, int ExitCode, bool TimedOut,
    string? OutputTail = null, IReadOnlyList<string>? FailedTests = null,
    IReadOnlyList<string>? FlakyTests = null,
    bool Retried = false)
{
    /// <summary>Wall-clock duration of the command's first run; null on older receipts.</summary>
    public long? DurationMs { get; init; }
    public IReadOnlyDictionary<string, string>? FailureMessages { get; init; }
    /// <summary>The executed suite, including shard commands whose filter was rewritten.</summary>
    public string? SuiteId { get; init; }
}

/// <summary>Values of <see cref="PostMergeRunRecord.MissingEnvelopeSignal"/>.</summary>
public static class PostMergeEnvelopeSignals
{
    public const string HostEnvelopeUnavailable = "host-envelope-unavailable";
    public const string CanaryFailed = "canary-failed";
}

/// <summary>Values of <see cref="PostMergeTestAttempt.Phase"/> and <see cref="PostMergeFocusedRun.Phase"/>.</summary>
public static class PostMergeRunPhases
{
    public const string Initial = "initial";
    public const string Repeat = "repeat";
    public const string Reference = "reference";
    public const string Control = "control";
    public const string Bisect = "bisect";
    public const string ControlBuild = "control-build";
    public const string BisectBuild = "bisect-build";
    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.Ordinal)
        { Initial, Repeat, Reference, Control, Bisect, ControlBuild, BisectBuild };
}

/// <summary>Values of a test attempt result and of an attribution control or point run.</summary>
public static class PostMergeTestResults
{
    public const string Pass = "pass";
    public const string Fail = "fail";
    public const string Unknown = "unknown";
    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.Ordinal) { Pass, Fail, Unknown };
}

/// <summary>
/// The RT-2 classification names (<c>RedTestClassification</c>) as they appear on
/// a receipt. The runner's value is a hint: the server applies the triage policy.
/// </summary>
public static class PostMergeClassificationHints
{
    public const string Flaky = "flaky";
    public const string Environment = "environment";
    public const string Regression = "regression";
    public const string WrongAttribution = "wrong-attribution";
    public const string Ambiguous = "ambiguous";
    public const string Inconclusive = "inconclusive";
    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.Ordinal)
        { Flaky, Environment, Regression, WrongAttribution, Ambiguous, Inconclusive };
}

/// <summary>
/// RT-3: one failed test of a post-merge run. <see cref="CoveringFolders"/> are
/// the repository folders whose type names the test source file mentions (a
/// static name match, not runtime coverage); <see cref="CoveringFallback"/> is
/// true when the hold must fall back to the test project's area.
/// </summary>
public sealed record PostMergeTestVerdict(string Test, string SuiteId, string SuiteCategory,
    IReadOnlyList<PostMergeTestAttempt> Attempts, string ClassificationHint)
{
    public bool Quarantined { get; init; }
    public string? TestFile { get; init; }
    public IReadOnlyList<string>? CoveringFolders { get; init; }
    public bool? CoveringFallback { get; init; }
}

/// <summary>
/// One attempt of a test. <see cref="DurationMs"/> is the duration of the run
/// that produced it: a focused run for repeat, control and bisect attempts; null
/// for the initial attempt inside a whole suite (the suite's duration is on its verdict).
/// </summary>
public sealed record PostMergeTestAttempt(string Phase, string Result, long? DurationMs, string? Sha);

/// <summary>RT-3: one focused test run or test-project build, recorded so the protocol's cost is measured.</summary>
public sealed record PostMergeFocusedRun(string Phase, string Sha, int Tests, int ExitCode, bool TimedOut,
    long DurationMs);

/// <summary>
/// RT-3 fields shared by the RT-6 review, gate and post-merge envelopes. Digests are SHA-256 hex prefixes and
/// carry no values. <see cref="CgroupKind"/> is <c>worker</c>, <c>container</c>, <c>unavailable</c> or
/// <c>none</c>; older receipts also used <c>daemon</c> and <c>process</c>. <see cref="PeakLoadPerCore"/> is the highest of
/// the 15-second load samples taken while the commands ran.
/// </summary>
public sealed record PostMergeEnvelopeFingerprint(string AllowlistDigest, string DeclaredEnvironmentDigest,
    string CgroupKind, string? CpuMax, int ProcessorCount, string? SdkVersion, string ShardPlan,
    double? StartLoadPerCore, double? PeakLoadPerCore)
{
    // Runtime measurements must stay out of the checkpoint input hash.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public TestMemoryEvidence? Memory { get; init; }
}

public sealed record TestMemoryEvidence(long? MaxBytes, long? HighBytes, long? PeakBytes,
    long? HighEvents, long? FullStallMicroseconds)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? LowEvents { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? OomGroupKills { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? OomKills { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? MaxEvents { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? OomEvents { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? PartialStallMicroseconds { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? ContainerLifetimePeakBytes { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? SampledRunPeakBytes { get; init; }
}

public sealed record PostMergeCommandMemory(string CommandDigest, int ExitCode, bool TimedOut, TestMemoryEvidence Memory);

/// <summary>
/// RT-3 (RT-D9 B): the attribution protocol's evidence. Results are
/// <see cref="PostMergeTestResults"/> values of the focused runs of the failing
/// tests; <see cref="Classification"/> is the bisect verdict of the RT-2 policy.
/// </summary>
public sealed record PostMergeAttributionEvidence(string? LastGreenSha, IReadOnlyList<string> ControlResults,
    IReadOnlyList<PostMergeBisectPointEvidence> Points, string Classification, string? StopReason = null)
{
    /// <summary>The partial build used at the control and every point, for example <c>dotnet build x.csproj --no-restore</c>.</summary>
    public string? BuildCommand { get; init; }
}

/// <summary>One tested bisect point, in candidate order, with the verdict of its two runs.</summary>
public sealed record PostMergeBisectPointEvidence(string Sha, IReadOnlyList<string> Results, string Verdict)
{
    public IReadOnlyList<string>? ParentResults { get; init; }
}

/// <summary>Runner-collected facts from the exact fetched tip; no host chooses the repair action.</summary>
public sealed record PostMergeFailureEvidence(
    string Fingerprint,
    IReadOnlyList<string> FailingTests,
    string LogExcerpt,
    IReadOnlyList<string> FailingPaths,
    IReadOnlyList<string> SuspectMerges,
    string? AttributedMerge,
    bool RevertAppliesCleanly,
    bool LaterMergeDependsOnSuspect,
    bool AllFailuresQuarantined = false,
    string? AttributedTaskId = null,
    bool NoRelevantMerges = false)
{
    /// <summary>RT-3: control and bisect evidence; null when no protocol ran or on older receipts.</summary>
    public PostMergeAttributionEvidence? Attribution { get; init; }

    /// <summary>The red suite this evidence describes; null for a command outside the suites and on older receipts.</summary>
    public string? SuiteId { get; init; }
}

public sealed record PostMergeProjectState(
    string Project, string DevelopState, string? LastGreenSha, string? LastWindowTipSha,
    PostMergeRunRecord? ActiveRun, IReadOnlyList<PostMergeRunRecord> Runs,
    IReadOnlyList<PostMergeIncident>? Incidents = null)
{
    /// <summary>
    /// Repair card that its own run path escalated during this red develop.
    /// Evidence only: since RT-1 (AGT-3988) it no longer changes the project's
    /// test placement. Kept readable for compatibility.
    /// </summary>
    public string? AttributionEscalatedTaskId { get; init; }
    public IReadOnlyList<PostMergeFlakyOccurrence>? FlakyHistory { get; init; }
    public int FlakyCount => Runs.LastOrDefault(run => run.Status is "green" or "red")?.FlakyCount ?? 0;
    /// <summary>Post-merge window sizing derived from the project's look-ahead settings.</summary>
    public int? WindowMaxMerges { get; init; }
    public int? WindowMinutes { get; init; }
    public PostMergeWindowObservation? PendingWindow { get; init; }
    public PostMergeWindowClosure? ClosedWindow { get; init; }
    public string? GateSubjectId { get; init; }
    /// <summary>Latest tip that still requires a nightly measurement, independent of the merge window.</summary>
    public string? NightlyRequiredTipSha { get; init; }
    /// <summary>
    /// What a merge-window run selects, from the project's testing strategy
    /// (AGT-3965): <see cref="PostMergeWindowSuiteModes.Affected"/> (fast) or
    /// <see cref="PostMergeWindowSuiteModes.Routine"/> (balanced). Null keeps
    /// the affected selection.
    /// </summary>
    public string? WindowSuites { get; init; }
    public string? LineStop { get; init; }
    public RuntimeReaderCohort? RuntimeReaders { get; init; }
    public string? InconclusiveRunId { get; init; }
    public string? InconclusiveReason => InconclusiveRunId is { } id
        && Runs.LastOrDefault(run => run.Id == id) is { } receipt
            ? receipt.HasMissingEnvelopeEvidence() ? PostMergeRunRecord.MissingEnvelopeReason : receipt.Reason
            : null;
    public IReadOnlyList<ProjectTestQuarantine> Quarantines { get; init; } = [];
    public IReadOnlyList<TestQuarantineHoldFact> Holds { get; init; } = [];
    /// <summary>
    /// AGT-4760: an owner or operator asked for one more measurement of this tip. A host runs it
    /// even when the tip already has a receipt; the first terminal receipt started after the
    /// request consumes it.
    /// </summary>
    public PostMergeFreshRunRequest? FreshRun { get; init; }
    /// <summary>AGT-5683: the fresh runs Studio asked for to end held quarantines, oldest first and bounded.</summary>
    public IReadOnlyList<PostMergeQuarantineCheckRequest> QuarantineCheckRequests { get; init; } = [];
    /// <summary>AGT-5683: the check each active held quarantine waits for, as of the last maintenance pass.</summary>
    public IReadOnlyList<PostMergeQuarantineCheck> QuarantineChecks { get; init; } = [];

    /// <summary>Only the outstanding request can extend a window. Older requests stay in the audit history.</summary>
    public PostMergeQuarantineCheckRequest? PendingQuarantineRequest()
        => FreshRun is { } fresh ? QuarantineCheckRequests.LastOrDefault(item =>
            item.TipSha == fresh.TipSha && item.RequestedAtUtc == fresh.RequestedAtUtc) : null;

    /// <summary>AGT-4760: owner lifts of a develop stop caused by an environment fault, oldest first.</summary>
    public IReadOnlyList<PostMergeStopLift> StopLifts { get; init; } = [];
    public int QuarantinedCount => Quarantines.Count;
    public int HeldCount => Quarantines.Count(entry => entry.Kind == "held");
    public static PostMergeProjectState Empty(string project) => new(project, "green", null, null, null, [], []);
}

public sealed record PostMergeIncident(string Fingerprint, string RepairCardId, string Action,
    DateTimeOffset FirstRedAtUtc, DateTimeOffset? ResolvedAtUtc, string? AttributedMerge,
    IReadOnlyList<string> FailingTests, IReadOnlyList<string> FailingPaths,
    bool Escalated = false,
    bool OriginalReopened = false,
    string? OriginalTaskId = null,
    DateTimeOffset? OwnerAskedAtUtc = null,
    PostMergeOwnerQuestion? OwnerQuestion = null)
{
    public string? TestId { get; init; }
    public string? SuiteId { get; init; }
    public string? SuiteCategory { get; init; }
    public string? ModelRung { get; init; }
    public string? LineStopReason { get; init; }
    public string? LatestEvidenceRunId { get; init; }
    public IReadOnlyList<PostMergeOwnerQuestion> OwnerQuestions { get; init; } = [];
    /// <summary>AGT-5621: the review that opened this incident; null when a post-merge run opened it.</summary>
    public string? SourceReviewAttemptId { get; init; }
    /// <summary>AGT-5621: reviews that found tests of this incident red on the integration branch, oldest first.</summary>
    public IReadOnlyList<PostMergeReviewEvidence> ReviewEvidence { get; init; } = [];
    /// <summary>AGT-5584: why the causing card's tests did not find this regression. Null for any other incident.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public PostMergeMissedFault? MissedFault { get; init; }
    public double? RedMinutes => ResolvedAtUtc is { } resolved
        ? Math.Max(0, (resolved - FirstRedAtUtc).TotalMinutes) : null;
}

/// <summary>
/// AGT-5621: one settled review that measured <see cref="Tests"/> red on the integration branch at
/// <see cref="ComparedSha"/>, without the reviewed change.
/// </summary>
public sealed record PostMergeReviewEvidence(string ReviewAttemptId, string? TaskKey, string Command,
    string ComparedSha, IReadOnlyList<string> Tests, DateTimeOffset RecordedAtUtc);

/// <summary>
/// AGT-4760: one requested measurement of <see cref="TipSha"/>. <see cref="LiftedRunId"/> names the
/// red receipt an owner lift marked as an environment fault, when the lift made the request.
/// </summary>
public sealed record PostMergeFreshRunRequest(string TipSha, DateTimeOffset RequestedAtUtc, string RequestedBy,
    string Reason)
{
    public string? LiftedRunId { get; init; }
}

/// <summary>AGT-5683: one fresh run of <see cref="TipSha"/> that serves every named held quarantine.</summary>
public sealed record PostMergeQuarantineCheckRequest(string TipSha, DateTimeOffset RequestedAtUtc, string Reason,
    IReadOnlyList<string> QuarantineIds)
{
    public IReadOnlyList<string> NightlySuiteIds { get; init; } = [];
}

/// <summary>
/// AGT-5683: <see cref="AwaitedCheck"/> is 1 or 2, or null when both passed. <see cref="RepairTips"/> are the known develop tips
/// (the newest and the one a run measures) that contain the repair.
/// </summary>
public sealed record PostMergeQuarantineCheck(string QuarantineId, int? AwaitedCheck, IReadOnlyList<string> RepairTips)
{
    public string? NightlySuiteId { get; init; }
}

/// <summary>
/// AGT-4760: the audit record of "Lift develop stop: environment fault". The red receipt itself
/// stays unchanged as evidence; this record marks it as an environment fault. <see cref="LineStop"/>
/// is the stop text that was lifted, <see cref="ApprovedBy"/> the owner whose approval admitted an
/// operator request, and <see cref="ResolvedIncidents"/> the incident fingerprints the lift closed.
/// </summary>
public sealed record PostMergeStopLift(string RunId, string TipSha, string? LineStop, string Actor, string Reason,
    DateTimeOffset LiftedAtUtc)
{
    public string? ApprovedBy { get; init; }
    public string? ApprovalId { get; init; }
    public IReadOnlyList<string> ResolvedIncidents { get; init; } = [];
}

/// <summary>
/// RT-1 (AGT-3988): the one owner item of an incident that stayed red for two
/// hours. <see cref="Options"/> and <see cref="Recommended"/> are the decision
/// library's option names; <see cref="RedRunId"/> and <see cref="RedTipSha"/>
/// name the latest red receipt the question was asked on.
/// </summary>
public sealed record PostMergeOwnerQuestion(IReadOnlyList<string> Options, string Recommended,
    string RecommendationReason, string? RedRunId, string? RedTipSha)
{
    public string? Reason { get; init; }
    public DateTimeOffset? AskedAtUtc { get; init; }
}

/// <summary>Wire constants for server-granted post-merge window custody.</summary>
public static class PostMergeClaimProtocol
{
    public const string InstanceHeader = "X-Post-Merge-Instance";
    public const string GrantHeader = "X-Post-Merge-Grant";
    public const string RefusalHeader = "X-Post-Merge-Refusal";
    public const string EnvelopeUnavailable = "Worker resource envelope unavailable.";
    /// <summary>The load limit of a host that states none in <see cref="PostMergeClaimRequest.MaxLoadPerCore"/>.</summary>
    public const double MaxLoadPerCore = 0.5;
    /// <summary>AGT-5583: the bounds of a host's own load limit.</summary>
    public const double LowestLoadLimit = 0.1;
    public const double HighestLoadLimit = 4.0;
    public static readonly TimeSpan GrantDuration = TimeSpan.FromMinutes(3);

    public static bool IsValidLoadLimit(double limit) => limit is >= LowestLoadLimit and <= HighestLoadLimit;

    /// <summary>AGT-5583: the waiting reason of a window that is left to a dedicated host.</summary>
    public static string DedicatedHostWait(string host) => $"window waits for dedicated host {host}";

    /// <summary>AGT-5701: the refusal for a runner whose drain was requested in Studio.</summary>
    public const string RunnerDrained = "runner is drained";
    /// <summary>AGT-5701: the waiting reason that replaces one of a drained host.</summary>
    public const string AvailableHostWait = "window waits for an available host";
}

public sealed record PostMergeClaimRequest(string RepositoryUrl, string Branch, string ReadTip,
    int OccupiedSlots, double? LoadPerCore, string? RecoveryOwner = null)
{
    public bool PlacementOnly { get; init; }
    /// <summary>AGT-5583: the claiming host's own load limit. Older runners omit it and get the default.</summary>
    public double? MaxLoadPerCore { get; init; }
    /// <summary>AGT-5583: the operator set this host aside for the post-merge check.</summary>
    public bool Dedicated { get; init; }
}
public sealed record PostMergeGrant(string Id, DateTimeOffset ExpiresAtUtc)
{
    public bool PlacementOnly { get; init; }
}
public sealed record PostMergeRunSummary(string Id, string Kind, string Status, string TipSha,
    DateTimeOffset StartedAtUtc, string? ExecutionHost);

/// <summary>Registry-derived execution target for post-merge admission.</summary>
public sealed record PostMergeProjectTarget(string ProjectId, string Project, string RepositoryUrl, string Branch)
{
    /// <summary>Poll order hint. The host checks stored results again under the project grant.</summary>
    public bool NightlyPriority { get; init; }
}

/// <summary>Fetched branch facts, reported even when execution admission is closed.</summary>
public sealed record PostMergeWindowObservation(string TipSha, DateTimeOffset? OpenedAtUtc,
    DateTimeOffset ObservedAtUtc, int WindowMinutes, string? AdmissionReason)
{
    /// <summary>Optional checkout owner for a live progress observation.</summary>
    public string? OwnerRunId { get; init; }
    /// <summary>AGT-5583: the coding host that reported the window. Studio sets it from the window grant.</summary>
    public string? HostId { get; init; }
    public bool Starved => OpenedAtUtc is { } opened && AdmissionReason is not null
        && (ObservedAtUtc - opened).TotalMinutes > WindowMinutes;
}

/// <summary>One flaky test per run, retained independently of the bounded receipt list.</summary>
public sealed record PostMergeFlakyOccurrence(string Test, string RunId, DateTimeOffset AtUtc);
public sealed record PostMergeFlakyTest(string Test, int Runs, DateTimeOffset LastSeenAtUtc);
