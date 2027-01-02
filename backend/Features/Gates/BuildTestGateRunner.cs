using System.Diagnostics;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentStudio.Git;
using AgentStudio.Host;
using AgentStudio.Runner;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Gates;

public enum BuildTestGateVerdict
{
    Skipped,
    Ok,
    Warn,
    Fail,
    NotApplicable,
}

public enum BuildTestGateFailureKind
{
    None,
    Code,
    Lock,
    Timeout,
    OutOfMemory,
    ProcessLaunch,
    Cancellation,
    MissingSource,
    ReviewModel,
    /// <summary>
    /// A verify command's own toolchain/bundler crashed before it reached test
    /// discovery (e.g. vite's case-insensitive-filesystem probe throwing while
    /// loading its config, or a relative worker missing from a package under
    /// node_modules), or its gate-run budget expired without a red test.
    /// Never a product failure; see CAC-18, WEB-19, and AGT-2872.
    /// </summary>
    Environment,
    DiskFull,
    InvalidStageDeclaration,
    StageCapacity,
}

public sealed record BuildTestGateRequest(
    string RepositoryPath,
    string? ExpectedSha,
    string Executor,
    bool RequireExactSubject = true)
{
    public bool DisableVerdictCache { get; init; }
    public IReadOnlyList<ProjectTestQuarantine> Quarantines { get; init; } = [];
    /// <summary>True when the exact delivery was integrated before this gate began.</summary>
    public bool DeliveryIntegratedAtStart { get; init; }
    public string GateId { get; init; } = PipelineCatalogue.BuildTestGateStepId;
    public string? Project { get; init; }
    public string? ResourceProject { get; init; }
    public string? WatchPath { get; init; }
    public string? JobId { get; init; }
    public IReadOnlyList<string>? LedgerCards { get; init; }
    public string? LedgerBatchId { get; init; }
    public string? LedgerTriggerEvent { get; init; }
    public string? LedgerType { get; init; }
    public string? LedgerRunId { get; init; }
    public string? LedgerProfile { get; init; }
    public DateTimeOffset? LedgerRequestedAtUtc { get; init; }
    public DateTimeOffset? LedgerLeaseAcquiredAtUtc { get; init; }
    public string? AttemptChainId { get; init; }
    public string? SubjectRef { get; init; }
    /// <summary>Explicit project directories from a frozen test plan; null checks out the complete tree.</summary>
    public IReadOnlyList<string>? SourcePaths { get; init; }
    public string? IntegrationRef { get; init; }
    /// <summary>Immutable old side of the delivery diff when it differs from IntegrationRef.</summary>
    public string? DiffBaseSha { get; init; }
    public string Lane { get; init; } = TaskStates.AutoReview;
    public string? RequiredTestLevel { get; init; }
    public TestExecutionPolicy? TestExecution { get; init; }
    public IReadOnlyDictionary<string, string>? ChangedFileStatuses { get; init; }
    public string? JobFolderPath { get; init; }
    /// <summary>Version of the pipeline definition that selected this gate.</summary>
    public int PipelineDefinitionVersion { get; init; } = PipelineCatalogue.Standard.Version;
    /// <summary>Optional executor-supplied identity; otherwise the local binaries are fingerprinted.</summary>
    public string? ToolchainIdentity { get; init; }

    /// <summary>
    /// AGT-2843: where the caller's resolved <c>timeout</c> (the gate-run
    /// budget passed to <see cref="IBuildTestGateRunner.RunAsync"/>) came from
    /// - e.g. an explicit override, a configured key, a project override, or
    /// the <see cref="GateRunBudgetPolicy"/> default - surfaced on
    /// <c>build_test_gate_requested</c> so an operator can see why a gate has
    /// the budget it has. Purely diagnostic.
    /// </summary>
    public string? TimeoutBudgetSource { get; init; }
    /// <summary>Recent median slot-hold duration from the dispatcher, for preflight reporting.</summary>
    public double? EstimatedDurationSeconds { get; init; }

    /// <summary>
    /// AGT-5420: recent gate failures of the installation, set by a dispatcher
    /// without a standalone Task Server. That dispatcher also records the
    /// result, because the worker process cannot reach its store.
    /// </summary>
    public IReadOnlyList<FailureFingerprintHistoryDto>? FailureHistory { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    public Action? OnMachineGateWaiting { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public Action<int, int>? OnMachineGateSlotWaiting { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public Action? OnMachineGateAcquired { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public Action? OnSourceReady { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public Action<int, int>? OnMachineGateSlotAcquired { get; init; }
    /// <summary>AGT-3856: the full suite waits for the batch lane, with the refusal reason.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public Action<string>? OnBatchLaneWaiting { get; init; }
    public int GateSlots { get; init; } = 1;
    /// <summary>Opportunistic work may use only slots after the first regular gate slot.</summary>
    public bool ReserveBatchSlot { get; init; }
    /// <summary>Integration compile checks use the reserved cross-process merge slot.</summary>
    public bool IntegrationPriority { get; init; }
    public bool ReplayAfterOomKill { get; init; }
    /// <summary>Stacked candidates use ordinary host slots and isolated workspaces.</summary>
    public bool StackedIntegration { get; init; }

    internal DetachedGateBinding? DetachedRun { get; init; }

    /// <summary>AGT-5566: <see cref="QuickCheckRuns.Kind"/> for the short check of a quick change; null for every other gate.</summary>
    public string? RunKind { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsQuickCheck => RunKind == QuickCheckRuns.Kind;

    /// <summary>Receives the folder with the output files of a finished short check before its result is accepted.</summary>
    internal Action<string>? OnArtifacts { get; init; }

    /// <summary>Worker-owned persistent repository, serialized by its integration workspace lease.</summary>
    public bool WarmIntegrationWorkspace { get; init; }
    public string? BackendGuardTree { get; init; }
    public bool CaptureBackendGuardBuild { get; init; }
    public bool UseBackendGuardBuild { get; init; }

    /// <summary>
    /// AGT-3423: the expected slot hold from the project's recent gate history,
    /// set by the dispatcher. <see cref="GateSlotFairnessPolicy"/> reads it to
    /// choose the slots this gate may take; Unknown keeps plain arrival order.
    /// </summary>
    public GateDurationClass DurationClass { get; init; }

    /// <summary>
    /// AGT-3232: the host part and timing snapshot for sharded suites. Null
    /// runs the whole gate on this host and plans by class-name hashing.
    /// </summary>
    public GateShardRequest? Sharding { get; init; }

    /// <summary>
    /// AGT-3433: run only this part of the resolved plan (see
    /// <see cref="GateNarrowCheckPlan"/>). A narrowed run never reads or
    /// writes the verdict cache, because its green is not a full-suite green.
    /// </summary>
    public GateNarrowCheck? NarrowCheck { get; init; }

    internal bool IsFullCheckSource => NarrowCheck is null && (GateId is "batch-gate" or "batch-base"
        || GateId == "merge-into-main" || Executor == "merge-into-main");

    /// <summary>
    /// Host requirements (capability keys) whose gate steps the reused Remote
    /// Review verdict already ran on a host that has them (AGT-2981). Only
    /// the pre-develop gate sets this, and only when the reuse policy granted
    /// the verdict. A step listed here is not repeated on this host.
    /// </summary>
    public IReadOnlyList<string> CoveredRequirements { get; init; } = [];

    /// <summary>
    /// Budget for infrastructure operations separate from the verify run:
    /// materializing the exact-subject worktree (fetch + <c>worktree add</c>),
    /// reading HEAD, and tearing the worktree down. Remote transport may raise
    /// this budget for a large source payload.
    /// </summary>
    public TimeSpan InfrastructureTimeout { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Budget for WAITING in the machine-gate queue for the one running gate ahead
    /// to finish. This is deliberately separate from <see cref="InfrastructureTimeout"/>:
    /// the machine lock is held for a gate's entire build+test run (15-25 min in
    /// production), so a queued card must be willing to wait roughly one full run,
    /// not the short infra-op budget. Budgeting the queue wait against the infra SLA
    /// made every card queued behind a running gate escalate with a spurious
    /// "Timeout persisted" after 120 s (AGT-2182, 21.07.). When unset the runner
    /// derives run-timeout + infra-timeout.
    /// </summary>
    public TimeSpan? QueueWaitTimeout { get; init; }
}

public sealed record BuildTestGateProcessEvidence
{
    public PostMergeEnvelopeFingerprint? Envelope { get; init; }
    public string? Host { get; init; }
    public GateResourceEvidence? Resources { get; init; }
    public GateStageEvidence? Stage { get; init; }
    public string? AdmissionError { get; init; }
    public GateBudgetExtensionEvidence? BudgetExtension { get; init; }
    public bool FailedTestsObserved { get; init; }
    public IReadOnlyList<GateSlowTest> SlowTests { get; init; } = [];

    /// <summary>Compressed cases in transit from a full check worker to its ledger.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public FullCheckReport? CaseReport { get; init; }
    /// <summary>Counts and failed names from the process's TRX report; null without a report.</summary>
    public GateTestReport? TestReport { get; init; }
    public IReadOnlyDictionary<string, string> FailureMessages { get; init; } = new Dictionary<string, string>();
    public string? FirstError { get; init; }
    public GateShardHangEvidence? ShardHang { get; init; }
    /// <summary>AGT-4696: the stage was stopped because it made no progress; an environment failure.</summary>
    public GateStageStallEvidence? StageStall { get; init; }
    public long OriginalBudgetMs { get; init; }

    /// <summary>
    /// <c>preparation</c>, <c>verification</c>, or (AGT-2853)
    /// <c>flaky-rerun</c> for the one targeted re-run of a red test step. The
    /// re-run is deliberately its own phase: it repeats a command the plan
    /// already contains, so the positional coverage audit must not count it as
    /// another planned command.
    /// </summary>
    public string Phase { get; init; } = "verification";
    public VerifyCommandKind? CommandKind { get; init; }
    public VerifyEcosystem? CommandEcosystem { get; init; }
    public string Command { get; init; } = "";
    public string FileName { get; init; } = "";
    public IReadOnlyList<string> Arguments { get; init; } = [];
    public string WorkingDirectory { get; init; } = "";
    public DateTimeOffset StartedAtUtc { get; init; }
    public DateTimeOffset CompletedAtUtc { get; init; }
    public int? ExitCode { get; init; }
    public string? TerminationSignal { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public bool OomKilled => TerminationSignal == GateEnvironmentKinds.OomKilled;
    public bool TimedOut { get; init; }
    public bool Cancelled { get; init; }
    public string? LaunchError { get; init; }
    public string StandardOutput { get; init; } = "";
    public string StandardError { get; init; } = "";
    public BuildTestGateBudgetEvidence? ViolatedBudget { get; init; }
}

public sealed record BuildTestGateBudgetEvidence(
    string Name,
    long LimitMs,
    long ConsumedMs,
    string Phase);

public sealed record BuildTestGateDependencyCacheEvidence(
    string WorkingSubdir,
    string State,
    string Reason,
    string LockHash,
    IReadOnlyList<string> Lockfiles,
    bool InstallRan);

public sealed record BuildTestGateDependencyCacheDecision(
    string RepositoryKey,
    bool Restored,
    long? AgeSeconds,
    long SizeBytes,
    bool Evicted,
    string? EvictionReason,
    bool ReranFromScratch,
    bool SavedVerified);

public sealed record BuildTestGateFinding(
    string Kind,
    string Scope,
    string Command,
    string Reason,
    int? ExitCode,
    string Evidence);

public sealed record BuildTestGateResult(
    BuildTestGateVerdict Verdict,
    int? ExitCode,
    long DurationMs,
    string Output,
    string Reason,
    bool RanBackendBuild,
    bool RanFrontendBuild)
{
    /// <summary>Executor core allocation for quota metering. Null means one legacy core.</summary>
    public int? GrantedCores { get; init; }
    public GateVerdictSource VerdictSource { get; init; } = GateVerdictSource.Executed;
    public string? GateProfileDigest { get; init; }
    public int? PipelineDefinitionVersion { get; init; }
    public string? ToolchainIdentity { get; init; }
    public IntegrationBackendGuardEvidence? BackendGuards { get; init; }
    public string? IntegrationGateOwner { get; init; }
    /// <summary>Evidence created by the original execution, also on a cache hit.</summary>
    public string? OriginEvidencePath { get; init; }
    public string? GateRunId { get; init; }

    internal BuildTestGateResult WithoutCaseReports() => Processes.Any(item => item.CaseReport is not null)
        ? this with { Processes = Processes.Select(item => item with { CaseReport = null }).ToArray() }
        : this;

    public string? ServerArtifactRunId { get; init; }
    public DateTimeOffset? GateStartedAtUtc { get; init; }
    public DateTimeOffset? GateCompletedAtUtc { get; init; }
    public double? GateHostLoadAtStart { get; init; }
    public double? GateHostLoadAtEnd { get; init; }
    public long GateQueueWaitMs { get; init; }
    public IReadOnlyDictionary<string, long> StageDurationsMs { get; init; } = new Dictionary<string, long>();
    public int GateAttempts { get; init; } = 1;
    public int StageTimingsVersion { get; init; }
    public IReadOnlyList<string> GateRetryReasons { get; init; } = [];
    public bool StageTimingsIncomplete { get; init; }
    /// <summary>AGT-5317: set when the run used up its one deadline; names the phase and the finished stages.</summary>
    public GateRunDeadlineEvidence? RunDeadline { get; init; }
    public bool GateCollisionDetected { get; init; }
    public bool SelfHealed { get; init; }
    public string GateId { get; init; } = PipelineCatalogue.BuildTestGateStepId;
    public string? Repository { get; init; }
    public string? ExpectedSha { get; init; }
    /// <summary>Whether the delivery was integrated before this gate started.</summary>
    public bool DeliveryIntegratedAtStart { get; init; }
    public string? TestedSha { get; init; }
    public string? AttemptChainId { get; init; }
    public string? Executor { get; init; }
    public string? Workspace { get; init; }
    public string? TerminationSignal { get; init; }
    public BuildTestGateFailureKind FailureKind { get; init; }
    public string? FailureFingerprint { get; init; }
    public DeliveryFailureDiagnosisResult? Diagnosis { get; init; }
    public IReadOnlyList<BuildTestGateProcessEvidence> Processes { get; init; } = [];
    /// <summary>Failure names retained when process output is compacted for durable evidence.</summary>
    public IReadOnlyList<string> RecordedFailedTests { get; init; } = [];
    public IReadOnlyList<BuildTestGateDependencyCacheEvidence> DependencyCache { get; init; } = [];
    public BuildTestGateDependencyCacheDecision? DependencyCacheDecision { get; init; }
    public BuildTestGateBudgetEvidence? ViolatedBudget { get; init; }
    public TestSelectionAudit? TestSelection { get; init; }
    public string? TestSelectionAuditDigest { get; init; }
    public IReadOnlyList<BuildTestGateFinding> Findings { get; init; } = [];
    /// <summary>AGT-3866: the critical file system measured when this gate failed, if any.</summary>
    public GateDiskPressureEvidence? DiskPressure { get; init; }

    /// <summary>
    /// AGT-2853: a red test step spent its one targeted re-run
    /// (<see cref="GateFlakyRerunPolicy"/>). Same field name and meaning as the
    /// remote review executor's <c>ReviewCommandEvidenceDto.RetryPerformed</c>.
    /// </summary>
    public bool RetryPerformed { get; init; }

    /// <summary>
    /// The integration gate's first preparation ended in a cache-class failure,
    /// its source entries were quarantined when present, and the gate spent its
    /// one immediate clean retry. This is separate from <see cref="RetryPerformed"/>, which is
    /// reserved for a targeted flaky-test re-run.
    /// </summary>
    public bool PreparationCacheRetryPerformed { get; init; }

    /// <summary>
    /// AGT-2853: the exact test names that failed in the full run and passed on
    /// the targeted re-run. The gate is green with these recorded rather than
    /// silently absorbing them. Same field name as the remote review executor's
    /// <c>ReviewCommandEvidenceDto.FlakyQuarantinedFailures</c>.
    /// </summary>
    public IReadOnlyList<string> FlakyQuarantinedFailures { get; init; } = [];

    /// <summary>
    /// The shared classification both surfaces write for a re-run-cleared
    /// failure, or null when this gate quarantined nothing.
    /// </summary>
    public string? FlakyClassification => FlakyQuarantinedFailures.Count > 0
        ? ReviewFlakyQuarantine.Classification
        : null;

    /// <summary>
    /// AGT-W57 D4: failures of tests on the project's active quarantine list.
    /// They did not count against the verdict and stay in the run report.
    /// </summary>
    public IReadOnlyList<TestQuarantineHit> QuarantinedFailures { get; init; } = [];

    /// <summary>Entries of the quarantine file that were rejected and therefore quarantine nothing.</summary>
    public IReadOnlyList<string> QuarantineIssues { get; init; } = [];

    /// <summary>
    /// AGT-W57 section 4: the guard-first step went red, so the full suite never
    /// ran and the verdict came back after the guard step alone.
    /// </summary>
    public bool GuardViolation { get; init; }

    /// <summary>Kind of the verify command that turned the gate red; null for a preparation or infrastructure stop.</summary>
    public VerifyCommandKind? FailedStepKind { get; init; }

    public ProjectPreparationManifest? PreparationManifest { get; init; }
    public IReadOnlyList<ProjectDefinitionIssue> ProjectDefinitionIssues { get; init; } = [];

    /// <summary>
    /// Host requirements (capability keys) the planned gate steps carry, e.g.
    /// <see cref="CapabilityProtocol.ComposeRender"/> for a Compose-render
    /// step (AGT-2981). Empty when every step runs on any gate host.
    /// </summary>
    public IReadOnlyList<string> Requirements { get; init; } = [];

    /// <summary>
    /// Requirements this gate host lacks. Non-empty only on a routing
    /// verdict: the gate failed closed because it must run on another host,
    /// so repeating it here cannot change the outcome.
    /// </summary>
    public IReadOnlyList<string> UnmetRequirements { get; init; } = [];

    /// <summary>Lifecycle classification supplied by the cancellation owner.</summary>
    public string? CancellationReason { get; init; }

    /// <summary>AGT-3232: every suite this gate ran in shards, with shards, hosts, durations and test counts.</summary>
    public IReadOnlyList<GateShardSuiteEvidence> TestShards { get; init; } = [];

    public bool ProjectDefinitionIncompatible => ProjectDefinitionIssues.Any(ProjectDefinitionIssueText.IsCompatibilityIssue);

    public bool IsInfrastructureFailure => !ProjectDefinitionIncompatible && FailureKind is not BuildTestGateFailureKind.None
        and not BuildTestGateFailureKind.Code;
}

public interface IBuildTestGateRunner
{
    Task<BuildTestGateResult> RunAsync(
        BuildTestGateRequest request,
        IReadOnlyList<string>? changedFiles,
        BuildProfile? profile,
        PostStepMode mode,
        TimeSpan timeout,
        CancellationToken ct);
}

internal enum BuildTestMachineGateMode
{
    Shared,
    BypassForHermeticTest,
}

/// <summary>
/// Runs deterministic verification against one exact Git subject. Real command
/// loops use bounded machine slots without reducing coding slots.
/// The Task Server checkout only supplies Git objects and is never a command
/// workspace.
/// </summary>
public sealed partial class BuildTestGateRunner : IBuildTestGateRunner
{
    public const int MaxOutputLines = 300;

    /// <summary>Phase stamped on the AGT-2853 targeted re-run of a red test step.</summary>
    internal const string FlakyRerunPhase = "flaky-rerun";
    public const int MaxFailureExcerptChars = 2_000;
    internal const string DependencyCacheDirectoryName = ".dependency-cache";

    internal static readonly string MachineGateLockPath = Path.Combine(
        Path.GetTempPath(), "agentstudio-build-test-gate");
    internal static readonly string ReviewWorkspaceRoot = Path.Combine(
        Path.GetTempPath(), "agentstudio-review-gates");
    internal static readonly string NpmCachePath = Path.Combine(
        Path.GetTempPath(), "agentstudio-dependency-cache", "npm");
    private static string ActiveNpmCachePath => ActiveSlot.Value is { } slot
        ? Path.Combine(NpmCachePath, "slot-" + slot) : NpmCachePath;
    internal static readonly string PreparationCacheRoot = Path.Combine(
        Path.GetTempPath(), "agentstudio-preparation-cache");

    /// <summary>
    /// Product cache root for this runner. Only a hermetic test overrides it, so
    /// its published entries and per-run folders stay inside the test's own
    /// temporary directory.
    /// </summary>
    private readonly string _preparationCacheRoot = PreparationCacheRoot;
    private readonly GateResultCache _verdictCache;

    private static readonly Regex SafeSha = new(
        "^[0-9a-fA-F]{40,64}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex VolatileHex = new(
        "\\b[0-9a-fA-F]{7,64}\\b", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex VolatileNumber = new(
        "\\b\\d+\\b", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex Whitespace = new(
        "\\s+", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex BuildDiagnostic = new(
        @"^(?:[^\r\n]{1,512}:[ \t]+)?error(?:[ \t]+[A-Z]{1,4}\d{3,6}|[ \t]+):[ \t]*\S",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase,
        TimeSpan.FromMilliseconds(100));
    private static readonly Regex PlainErrorLine = new(
        @"^(?:[^\r\n]{1,512}:[ \t]+)?error:[ \t]*\S",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase,
        TimeSpan.FromMilliseconds(100));
    private static readonly Regex MissingRelativeModuleFromNodeModules = new(
        "cannot find module\\s+['\"]\\.{1,2}[\\\\/][^'\"]+['\"][\\s\\S]{0,8192}" +
        "require stack:[\\s\\S]{0,8192}node_modules[\\\\/]",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly Regex PreparationRunNuGetPath = new(
        "agentstudio-preparation-cache[\\\\/]\\.runs[\\\\/][^\\s'\"\\\\/]+" +
        "[\\\\/]nuget[\\\\/]",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static readonly string[] CodeExtensions =
    [
        ".cs", ".csproj", ".sln", ".slnx", ".props", ".targets",
        ".ts", ".html", ".scss", ".css", ".json", ".mjs", ".js",
    ];

    private readonly ILogger<BuildTestGateRunner> _logger;
    private readonly ILoadThrottleGate? _loadThrottle;
    private readonly IPipelineHealthSensor? _health;
    private readonly IHttpClientFactory? _failureHistoryClients;
    private readonly GitStaleLockGuard _staleLocks;
    private readonly BuildTestMachineGateMode _machineGateMode;
    internal GateHostMemory? HostMemory { get; set; }
    internal Func<ProcessStartInfo, Process?> StartStage { get; init; } = Process.Start;

    private readonly MachineGateSlots _machineSlots = new(MachineGateLockPath);
    private readonly int _localGateSlots;
    private static readonly AsyncLocal<int?> ActiveSlot = new();
    private static readonly AsyncLocal<int?> ActiveProcessors = new();

    /// <summary>Recorded suite wall times on this host that order the full check's lanes (AGT-5342).</summary>
    private GateSuiteDurationHistory _suiteDurations = new();

    /// <summary>One command of a full-check phase, with its lane and wall clock for the check report.</summary>
    private sealed record ScheduledStep(int Index, BuildTestGateResult Step, int Lane, int? Processors,
        DateTimeOffset StartedAt, DateTimeOffset CompletedAt);

    private static readonly AsyncLocal<TestEnvelopeWorkspace?> ActiveTestWorkspace = new();
    private readonly Func<int, IGateProcessResources> _resourceFactory = pid => new GateProcessResources(pid);
    private readonly Func<CancellationToken, Task<bool>> _composeRenderHost = ComposeRenderHostProbe.IsAvailableAsync;
    internal TimeProvider DeadlineClock { get; set; } = TimeProvider.System;
    internal TimeSpan? ShardIdleBoundForTesting { get; set; }
    internal TimeSpan? ShardCompletedGraceForTesting { get; set; }
    /// <summary>AGT-4696: the stage stall window; <see cref="GateStageStallWatch.DefaultWindow"/> when unset.</summary>
    internal TimeSpan? StageStallWindowForTesting { get; set; }

    public BuildTestGateRunner(
        ILogger<BuildTestGateRunner> logger,
        ILoadThrottleGate? loadThrottle = null,
        IPipelineHealthSensor? health = null,
        IHttpClientFactory? failureHistoryClients = null,
        GitStaleLockGuard? staleLocks = null,
        IConfiguration? configuration = null)
    {
        _logger = logger;
        _loadThrottle = loadThrottle;
        _health = health;
        _failureHistoryClients = failureHistoryClients;
        _staleLocks = staleLocks ?? new GitStaleLockGuard();
        _machineGateMode = BuildTestMachineGateMode.Shared;
        _localGateSlots = configuration?.GetValue("LocalGate:GateSlots", 1) ?? 1;
        if (_localGateSlots is < 1 or > 64)
            throw new ArgumentOutOfRangeException(nameof(configuration), "LocalGate:GateSlots must be between 1 and 64.");
        _verdictCache = new GateResultCache();
    }

    internal BuildTestGateRunner(
        ILogger<BuildTestGateRunner> logger,
        BuildTestMachineGateMode machineGateMode,
        string? preparationCacheRoot = null,
        Func<int, IGateProcessResources>? resourceFactory = null,
        Func<CancellationToken, Task<bool>>? composeRenderHost = null,
        int shardLanes = 1)
        : this(logger)
    {
        _machineGateMode = machineGateMode;
        _hermeticShardLanes = shardLanes;
        if (resourceFactory is not null) _resourceFactory = resourceFactory;
        if (composeRenderHost is not null) _composeRenderHost = composeRenderHost;
        if (!string.IsNullOrWhiteSpace(preparationCacheRoot))
            _preparationCacheRoot = preparationCacheRoot;
        if (!string.IsNullOrWhiteSpace(preparationCacheRoot))
        {
            _verdictCache = new GateResultCache(Path.Combine(preparationCacheRoot, "gate-results"));
            _suiteDurations = new GateSuiteDurationHistory(Path.Combine(preparationCacheRoot, "suite-durations"));
        }
    }

    internal BuildTestGateRunner(
        ILogger<BuildTestGateRunner> logger,
        BuildTestMachineGateMode machineGateMode,
        string preparationCacheRoot,
        IHttpClientFactory failureHistoryClients)
        : this(logger, failureHistoryClients: failureHistoryClients)
    {
        _machineGateMode = machineGateMode;
        _preparationCacheRoot = preparationCacheRoot;
    }

    public async Task<BuildTestGateResult> RunAsync(
        BuildTestGateRequest request,
        IReadOnlyList<string>? changedFiles,
        BuildProfile? profile,
        PostStepMode mode,
        TimeSpan timeout,
        CancellationToken ct)
    {
        // AGT-5317: one deadline covers the whole run from slot acquisition:
        // checkout, preparation, verification, baseline run and clean repeat.
        using var deadline = new GateRunDeadline(ct, (phase, elapsedMs) => _logger.LogInformation(
            "build_test_gate_phase gate_id={GateId} expected_sha={ExpectedSha} phase={Phase} elapsed_ms={ElapsedMs}",
            request.GateId, request.ExpectedSha ?? "missing", phase, elapsedMs), DeadlineClock);
        GateRunDeadline.Current = deadline;
        BuildTestGateResult result;
        try
        {
            result = await RunWithinDeadlineAsync(request, changedFiles, profile, mode, timeout, deadline, deadline.Token)
                .ConfigureAwait(false);
            if (!deadline.BackstopReached) return result;
        }
        catch (OperationCanceledException) when (deadline.BackstopReached)
        {
            result = null!;
        }
        var evidence = deadline.Evidence();
        _logger.LogWarning(
            "build_test_gate_deadline_reached gate_id={GateId} expected_sha={ExpectedSha} limit_ms={LimitMs} elapsed_ms={ElapsedMs} phase={Phase} running={Running} finished={Finished}",
            request.GateId, request.ExpectedSha ?? "missing", evidence.LimitMs, evidence.ElapsedMs, evidence.Phase,
            evidence.RunningStage ?? "none", evidence.FinishedSuites.Count);
        return GateRunDeadlinePolicy.AtBackstop(result, evidence) with
        {
            GateId = request.GateId,
            Repository = Path.GetFullPath(request.RepositoryPath),
            ExpectedSha = request.ExpectedSha,
            AttemptChainId = request.AttemptChainId,
            Executor = request.Executor,
        };
    }

    private async Task<BuildTestGateResult> RunWithinDeadlineAsync(
        BuildTestGateRequest request,
        IReadOnlyList<string>? changedFiles,
        BuildProfile? profile,
        PostStepMode mode,
        TimeSpan timeout,
        GateRunDeadline deadline,
        CancellationToken ct)
    {
        using var testWorkspace = new TestEnvelopeWorkspace();
        ActiveTestWorkspace.Value = testWorkspace;
        if (mode == PostStepMode.Off) return Skipped("mode=off");
        // A narrowed green is not a full-suite green; it never meets the cache.
        if (request.NarrowCheck is not null || request.Quarantines.Count > 0
            || TestQuarantineFile.Read(request.RepositoryPath).Entries.Count > 0)
            request = request with { DisableVerdictCache = true };

        var repositoryPath = Path.GetFullPath(request.RepositoryPath);
        var cacheProject = request.Project ?? repositoryPath;
        // A project-wide cache lease cannot span gate execution: it would
        // serialize independent subjects even when machine slots are free.
        // Entry writes are atomic; only brief cache reads and writes need a lease.
        string? toolchainIdentity = request.ToolchainIdentity;
        string? profileDigest = null;
        var gateRunId = Guid.NewGuid().ToString("N");
        var startedAt = DateTimeOffset.UtcNow;
        var hostLoadAtStart = GateRunLedger.HostLoad();
        var infrastructureTimeout = request.InfrastructureTimeout > TimeSpan.Zero
            ? request.InfrastructureTimeout
            : TimeSpan.FromMinutes(2);
        var queueWaitTimeout = ResolveQueueWaitTimeout(
            request.QueueWaitTimeout, timeout, infrastructureTimeout);
        _logger.LogInformation(
            "build_test_gate_requested request_id={GateRunId} gate_id={GateId} requested_at_utc={StartedAtUtc:o} repository={Repository} expected_sha={ExpectedSha} attempt_chain_id={AttemptChainId} executor={Executor} budget_limit_ms={BudgetLimitMs} budget_source={BudgetSource}",
            gateRunId, request.GateId, startedAt, repositoryPath,
            request.ExpectedSha ?? "missing", request.AttemptChainId ?? "missing", request.Executor,
            (long)timeout.TotalMilliseconds, request.TimeoutBudgetSource ?? "unspecified");

        MachineGateSlots.Lease? machineLease = null;
        long? checkoutMs = null;
        var checkoutWatch = new Stopwatch();
        ExactWorkspaceLease? workspaceLease = null;
        IDisposable? cacheExecutionLease = null;
        ProjectPreparationResult? projectPreparation = null;
        BuildTestGateResult? completed = null;
        string? workspace = null;
        string? testedSha = null;
        var cacheSubject = request.BackendGuardTree;
        string? guardTree = null;
        var guardArtifact = "cold";
        var useTrainArtifact = false;
        var warmWorkspace = request.WarmIntegrationWorkspace;
        IntegrationBackendGuardCheck.BuildArtifact? priorBuild = null;
        var selfHealed = false;
        var preparationCacheRetryPerformed = false;
        long fallbackQueueWaitMs = 0;
        var fallbackCollision = false;
        DateTime? acquiredAtUtc = null;
        try
        {
            if (_loadThrottle is not null)
            {
                await _loadThrottle.WaitUntilReadyAsync(
                    $"build-test-gate:{Path.GetFileName(repositoryPath)}", ct).ConfigureAwait(false);
            }

            if (completed is null)
            {
                if (_machineGateMode == BuildTestMachineGateMode.BypassForHermeticTest)
                {
                    request.OnMachineGateAcquired?.Invoke();
                    acquiredAtUtc = DateTime.UtcNow;
                    hostLoadAtStart = GateRunLedger.HostLoad();
                    deadline.Arm(timeout);
                }
                else
                {
                    var slots = request.GateSlots == 1 ? _localGateSlots : request.GateSlots;
                    var queueWatch = Stopwatch.StartNew();
                    var lease = await _machineSlots.AcquireAsync(slots, queueWaitTimeout,
                        (busy, total) =>
                        {
                            fallbackCollision = true;
                            request.OnMachineGateWaiting?.Invoke();
                            request.OnMachineGateSlotWaiting?.Invoke(busy, total);
                        }, ct, request.DurationClass, request.ReserveBatchSlot,
                        request.IntegrationPriority && !request.StackedIntegration).ConfigureAwait(false);
                    fallbackQueueWaitMs = queueWatch.ElapsedMilliseconds;
                    if (lease is null)
                    {
                        var budget = NewBudgetEvidence(
                            QueueBudget, queueWaitTimeout, queueWatch.Elapsed, "queue");
                        var reason = BudgetFailureReason("machine build/test gate queue wait", budget);
                        completed = InfrastructureFailure(
                            BuildTestGateFailureKind.Timeout,
                            reason, reason, budget);
                    }
                    else
                    {
                        machineLease = lease;
                        deadline.Arm(timeout);
                        ActiveSlot.Value = lease.Slot;
                        fallbackQueueWaitMs = lease.QueueWaitMs;
                        fallbackCollision = lease.CollisionDetected;
                        request.OnMachineGateAcquired?.Invoke();
                        request.OnMachineGateSlotAcquired?.Invoke(lease.Slot, lease.Count);
                        acquiredAtUtc = DateTime.UtcNow;
                        hostLoadAtStart = GateRunLedger.HostLoad();
                        _logger.LogInformation(
                            "build_test_gate_acquired gate_run_id={GateRunId} repository={Repository} slot={Slot} gate_slots={GateSlots} collision={CollisionDetected} queue_wait_ms={QueueWaitMs}",
                            gateRunId, repositoryPath, lease.Slot, lease.Count, lease.CollisionDetected, lease.QueueWaitMs);
                        if (HasHealthContext(request))
                        {
                            ReportGateAcquired(new PipelineGateContext(
                                gateRunId,
                                request.Project!,
                                request.WatchPath!,
                                request.JobId!,
                                acquiredAtUtc.Value));
                        }
                    }
                }
            }
            // A run without a machine slot (hermetic or cached paths) starts its deadline here.
            if (completed is null) deadline.Arm(timeout);
            if (completed is null && request.RequireExactSubject)
            {
                deadline.Enter(GateRunPhases.Checkout);
                checkoutWatch.Restart();
                if (warmWorkspace)
                {
                    try
                    {
                        priorBuild = IntegrationBackendGuardCheck.TakeArtifact(WarmWorkspacePath(repositoryPath),
                            allowReuse: request.BackendGuardTree is not null && request.UseBackendGuardBuild);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        // An ordinary build could change the assembly while leaving
                        // the old proof in place. Use a separate checkout this time.
                        warmWorkspace = false;
                        _logger.LogWarning(ex, "Warm integration build marker could not be removed. Using an isolated checkout.");
                    }
                }
                var prepared = await PrepareExactWorkspaceAsync(
                    repositoryPath, request.ExpectedSha, request.SubjectRef, gateRunId,
                    infrastructureTimeout, ct, request.SourcePaths, warmWorkspace).ConfigureAwait(false);
                checkoutMs = checkoutWatch.ElapsedMilliseconds;
                if (prepared.Lease is null)
                {
                    completed = InfrastructureFailure(
                        prepared.FailureKind,
                        prepared.Reason,
                        prepared.Output,
                        prepared.ViolatedBudget);
                }
                else
                {
                    workspaceLease = prepared.Lease;
                    workspace = workspaceLease.Path;
                    testedSha = workspaceLease.TestedSha;
                    selfHealed = prepared.SelfHealed;
                    request.OnSourceReady?.Invoke();
                }
            }
            else if (completed is null && !Directory.Exists(repositoryPath))
            {
                completed = InfrastructureFailure(
                    BuildTestGateFailureKind.MissingSource,
                    $"repository not found: {repositoryPath}", string.Empty);
            }
            else if (completed is null)
            {
                workspace = repositoryPath;
                testedSha = await ReadHeadShaAsync(repositoryPath, infrastructureTimeout, ct).ConfigureAwait(false);
            }

            if (completed is null)
            {
                var definition = ProjectDefinitionReader.ReadWorkspace(workspace!, strict: true);
                if (definition.Issues.Any(ProjectDefinitionIssueText.IsCompatibilityIssue))
                    completed = WithFailure(new BuildTestGateResult(BuildTestGateVerdict.Fail, null, 0,
                        string.Empty, ProjectDefinitionIssueText.RefusalReason(definition.Issues), false, false)
                    {
                        ProjectDefinitionIssues = definition.Issues,
                    }, BuildTestGateFailureKind.Code);
            }

            var resolvedPlan = completed is not null ? null : request.RequireExactSubject && testedSha is { } revision
                ? VerifyCommandPlanner.PlanAtRevision(workspace!, profile, revision)
                : VerifyCommandPlanner.Plan(workspace!, profile) with { Revision = testedSha };
            if (resolvedPlan is { StageIssues.Count: > 0 })
                completed = InfrastructureFailure(BuildTestGateFailureKind.InvalidStageDeclaration,
                    "Invalid stage declaration: " + string.Join(" | ", resolvedPlan.StageIssues.Select(issue => issue.Message)),
                    string.Empty) with { ProjectDefinitionIssues = resolvedPlan.StageIssues };

            // AGT-2981: a diff that can change the Compose stack owes a render
            // step. A delivery without an owed render script, or a host that
            // cannot render, fails closed before any preparation is spent; the
            // step never skips.
            var composeRender = ComposeRenderScope.None;
            if (completed is null)
            {
                composeRender = ComposeRenderGate.Plan(
                    workspace!, changedFiles, request.CoveredRequirements, repositoryPath);
                if (composeRender.MissingScripts.Count > 0)
                {
                    completed = ComposeRenderGate.MissingScriptVerdict(composeRender);
                    _logger.LogWarning(
                        "build_test_gate_compose_render_script_missing gate_run_id={GateRunId} repository={Repository} missing={Missing} triggers={Triggers}",
                        gateRunId, repositoryPath, string.Join(",", composeRender.MissingScripts),
                        string.Join(",", composeRender.Triggers));
                }
                else if (composeRender.Required && !await _composeRenderHost(ct).ConfigureAwait(false))
                {
                    completed = ComposeRenderGate.HostVerdict(composeRender);
                    _logger.LogWarning(
                        "build_test_gate_host_requirement_unmet gate_run_id={GateRunId} repository={Repository} requirement={Requirement} triggers={Triggers}",
                        gateRunId, repositoryPath, ComposeRenderGatePolicy.Requirement,
                        string.Join(",", composeRender.Triggers));
                }
            }

            if (workspace is not null && TestQuarantineFile.Read(workspace).Entries.Count > 0)
                request = request with { DisableVerdictCache = true };

            if (completed is null && (request.BackendGuardTree is not null || request.CaptureBackendGuardBuild))
            {
                var tree = await RunGitAsync(workspace!, ["rev-parse", "HEAD^{tree}"], infrastructureTimeout, ct)
                    .ConfigureAwait(false);
                guardTree = tree.ExitCode == 0 && SafeSha.IsMatch(tree.StandardOutput.Trim())
                    ? tree.StandardOutput.Trim() : null;
                if (request.BackendGuardTree is not null && guardTree != request.BackendGuardTree)
                    completed = InfrastructureFailure(BuildTestGateFailureKind.MissingSource,
                        "The backend scanner gate could not confirm the exact integration tree.", tree.StandardError);
            }
            cacheSubject ??= testedSha;
            var packageChanges = completed is null && request.Executor != IntegrationCompilePlan.TrainExecutor
                && TestSelectionPlanner.ResolveLevel(request.TestExecution, request.Lane, request.RequiredTestLevel)
                    is not (TestExecutionLevels.BatchPreCheck or TestExecutionLevels.Continuous)
                ? PackageVersionChanges.Read(repositoryPath, request.DiffBaseSha ?? request.IntegrationRef,
                    testedSha, changedFiles)
                : PackageVersionChanges.None;
            var checkPackages = packageChanges.RequiresVerification;
            if (checkPackages)
                request = request with { DisableVerdictCache = true, UseBackendGuardBuild = false };

            // A hit must bypass project preparation as well as verification.
            // The SHA fixes repository-owned command definitions. Resolve the
            // same deterministic scope used after preparation before lookup.
            if (completed is null && request.BackendGuardTree is null && !request.CaptureBackendGuardBuild
                && !request.DisableVerdictCache && request.RequireExactSubject
                && SafeSha.IsMatch(testedSha ?? "")
                && string.Equals(request.ExpectedSha, testedSha, StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    var preflightPlan = resolvedPlan!;
                    if (!preflightPlan.IsEmpty || composeRender.Required)
                    {
                        var preflight = DeterministicTestScope.Plan(
                            workspace!, preflightPlan, changedFiles,
                            request.ChangedFileStatuses, request.TestExecution,
                            request.Lane, request.RequiredTestLevel);
                        var preflightCommands = ComposeRenderGate.Append(preflight.Commands
                            .Where(command => ShouldRunForChange(command, changedFiles)).ToList(), composeRender);
                        // A stale folder-to-test map for THIS diff fails the
                        // gate below; a verdict cached for another diff must
                        // not hide it (AGT-3103 keys the cache on the plan).
                        if (preflightCommands.Count > 0
                            && preflight.Audit.UnmappedSourceDirectories.Count == 0)
                        {
                            toolchainIdentity ??= GateResultCache.LocalToolchainIdentity(preflightCommands, workspace!);
                            profileDigest = GateResultCache.ProfileDigest(
                                request, profile, mode, preflightCommands, toolchainIdentity);
                            cacheExecutionLease ??= await _verdictCache.AcquireExecutionAsync(
                                cacheProject, testedSha!, profileDigest, ct).ConfigureAwait(false);
                            BuildTestGateResult? cached;
                            using (await _verdictCache.AcquireAsync(cacheProject, ct).ConfigureAwait(false))
                                cached = _verdictCache.TryRead(cacheProject, testedSha!, profileDigest);
                            if (cached is not null)
                                completed = cached with
                                {
                                    VerdictSource = GateVerdictSource.CacheHit,
                                    GateProfileDigest = profileDigest,
                                    ToolchainIdentity = toolchainIdentity,
                                };
                        }
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogDebug(ex, "Gate cache preflight unavailable for {Repository}; running gate", repositoryPath);
                }
                if (completed is null)
                {
                    toolchainIdentity = request.ToolchainIdentity;
                    profileDigest = null;
                }
            }

            var preparationPlan = completed is null ? resolvedPlan : null;
            var integrationPlan = preparationPlan is not null && !checkPackages ? IntegrationCompilePlan.TryPlan(workspace!, request,
                preparationPlan, changedFiles) : null;
            var affectedPreparation = completed is null && !checkPackages
                ? ProjectAffectedVerifyPlanner.TryPlan(workspace!, preparationPlan!,
                    changedFiles, request.Lane,
                    TestSelectionPlanner.ResolveLevel(request.TestExecution, request.Lane, request.RequiredTestLevel))
                : null;
            if (completed is null && request.EstimatedDurationSeconds is { } estimate
                && estimate > timeout.TotalSeconds)
            {
                var estimatePlan = integrationPlan ?? DeterministicTestScope.Plan(
                    workspace!, resolvedPlan!, changedFiles, request.ChangedFileStatuses,
                    request.TestExecution, request.Lane, request.RequiredTestLevel, packageChanges: packageChanges);
                _logger.LogWarning(
                    "build_test_gate_budget_estimate_exceeded gate_run_id={GateRunId} estimate_seconds={EstimateSeconds} budget_seconds={BudgetSeconds} suites={Suites} commands={Commands}",
                    gateRunId, estimate, timeout.TotalSeconds, string.Join(",", estimatePlan.Audit.SelectedSuites),
                    string.Join(" | ", estimatePlan.Audit.SelectedCommands));
            }
            StagedVerifyPlan? scannerPlan = null;
            IReadOnlyList<VerifyCommand>? scannerCommands = null;
            if (completed is null && request.BackendGuardTree is not null)
            {
                scannerPlan = ComposeRenderGate.Annotate(integrationPlan ?? DeterministicTestScope.Plan(
                    workspace!, preparationPlan!, changedFiles, request.ChangedFileStatuses,
                    request.TestExecution, request.Lane, request.RequiredTestLevel,
                    packageChanges: packageChanges), composeRender);
                scannerPlan = scannerPlan with
                {
                    Audit = scannerPlan.Audit with
                    {
                        SelectedCommands = [.. scannerPlan.Audit.SelectedCommands,
                            TestSelectionPlanner.Describe(IntegrationBackendGuardCheck.Command)],
                        SelectedTestClasses = [.. scannerPlan.Audit.SelectedTestClasses,
                            .. IntegrationBackendGuardCheck.TestClasses],
                    },
                };
                var owedCommands = ComposeRenderGate.Append(
                    scannerPlan.Commands.Where(command => ShouldRunForChange(command, changedFiles)).ToList(), composeRender);
                var buildsTestAssembly = owedCommands.Any(command => command.Command == IntegrationBackendGuardCheck.SolutionBuild
                    && command.WorkingSubdir.Length == 0);
                scannerCommands = buildsTestAssembly
                    ? [.. owedCommands, IntegrationBackendGuardCheck.Command]
                    : [.. owedCommands, IntegrationBackendGuardCheck.TestProjectBuild, IntegrationBackendGuardCheck.Command];
                toolchainIdentity = ProbeBackendGuardToolchain(scannerCommands, workspace!, toolchainIdentity);
                useTrainArtifact = request.UseBackendGuardBuild && toolchainIdentity is not null
                    && priorBuild is { Commands: { } builtCommands } && priorBuild.Tree == guardTree
                    && priorBuild.ToolchainIdentity == toolchainIdentity
                    && owedCommands.All(command => command.WorkingSubdir.Length == 0 && builtCommands.Contains(command.Command));
                guardArtifact = useTrainArtifact ? "train"
                    : workspaceLease?.ReusedWarmWorkspace != true ? "cold"
                    : request.UseBackendGuardBuild ? "rebuilt" : "warm";
            }
            if (completed is null && !useTrainArtifact && integrationPlan is null && (affectedPreparation?.PreparationCommands is null
                || affectedPreparation.Audit.FullSuiteRequired))
            {
                var preparationManifestPath = PreparationManifestPath(
                    repositoryPath, _preparationCacheRoot);
                deadline.Enter(GateRunPhases.Preparation);
                projectPreparation = await ProjectPreparationExecutor.RunAsync(
                    workspace!,
                    _preparationCacheRoot,
                    preparationManifestPath,
                    testedSha,
                    message => _logger.LogInformation("{ProjectPreparationMessage}", message),
                    GateRunDeadlinePolicy.StageBudget(timeout, deadline.Remaining),
                    ct).ConfigureAwait(false);
                if (projectPreparation.Configured
                    && !projectPreparation.Succeeded
                    && projectPreparation.FailureKind == PreparationFailureKind.Cache)
                {
                    preparationCacheRetryPerformed = true;
                    _logger.LogWarning(
                        "project preparation cache failure; affected entries were quarantined when present and the gate is retrying once gate_run_id={GateRunId} signature={FailureSignature}",
                        gateRunId,
                        projectPreparation.FailureSignature ?? "cache:unknown");
                    ProjectPreparationExecutor.ReleaseRunRoot(projectPreparation);
                    projectPreparation = await ProjectPreparationExecutor.RunAsync(
                        workspace!,
                        _preparationCacheRoot,
                        preparationManifestPath,
                        testedSha,
                        message => _logger.LogInformation("{ProjectPreparationMessage}", message),
                        GateRunDeadlinePolicy.StageBudget(timeout, deadline.Remaining),
                        ct).ConfigureAwait(false);
                }
                if (projectPreparation.Configured && !projectPreparation.Succeeded)
                {
                    var gateFailure = projectPreparation.FailureKind is PreparationFailureKind.Command
                        or PreparationFailureKind.Definition
                        ? BuildTestGateFailureKind.Code
                        : BuildTestGateFailureKind.Environment;
                    completed = WithFailure(new BuildTestGateResult(
                        BuildTestGateVerdict.Fail,
                        projectPreparation.ExitCode,
                        projectPreparation.Manifest?.DurationMs ?? 0,
                        projectPreparation.Output,
                        projectPreparation.FailureReason ?? "project preparation failed",
                        false,
                        false)
                    {
                        PreparationManifest = projectPreparation.Manifest,
                        ProjectDefinitionIssues = projectPreparation.DefinitionIssues,
                    }, gateFailure);
                }
            }

            if (completed is null)
            {
                var plan = resolvedPlan!;
                if (plan.IsEmpty && !composeRender.Required && request.BackendGuardTree is null)
                {
                    _logger.LogInformation(
                        "BuildTestGateRunner: no verify commands derivable for {Repo}; gate runs without a build check",
                        workspace);
                    var emptySelection = DeterministicTestScope.Plan(
                        workspace!, plan, changedFiles, request.ChangedFileStatuses,
                        request.TestExecution, request.Lane, request.RequiredTestLevel, packageChanges: packageChanges);
                    // AGT-3428: the reason tells a deliberate empty definition
                    // apart from a missing one; only the first admits a merge.
                    completed = NotApplicable(VerifyDefinitionPolicy.NotApplicableReason(plan)) with
                    {
                        TestSelection = emptySelection.Audit,
                        TestSelectionAuditDigest = emptySelection.Audit.Digest,
                    };
                }
                else
                {
                    var staged = scannerPlan ?? ComposeRenderGate.Annotate(integrationPlan ?? DeterministicTestScope.Plan(
                        workspace!, plan, changedFiles, request.ChangedFileStatuses,
                        request.TestExecution, request.Lane, request.RequiredTestLevel,
                        packageChanges: packageChanges), composeRender);
                    var commands = scannerCommands ?? ComposeRenderGate.Append(
                        staged.Commands.Where(c => ShouldRunForChange(c, changedFiles)).ToList(),
                        composeRender);
                    if (request.CaptureBackendGuardBuild && warmWorkspace)
                        toolchainIdentity = ProbeBackendGuardToolchain([.. commands, IntegrationBackendGuardCheck.Command],
                            workspace!, toolchainIdentity);
                    if (request.NarrowCheck is { } narrow)
                        commands = GateNarrowCheckPlan.Apply(commands, narrow) ?? [];
                    // The digest covers the resolved command plan as well as the
                    // inputs that selected it. A different selection never borrows
                    // a verdict merely because the tree SHA is unchanged.
                    if (!request.DisableVerdictCache && request.RequireExactSubject && SafeSha.IsMatch(testedSha ?? "")
                        && string.Equals(request.ExpectedSha, testedSha, StringComparison.OrdinalIgnoreCase)
                        && commands.Count > 0 && (request.BackendGuardTree is null || toolchainIdentity is not null))
                    {
                        try
                        {
                            toolchainIdentity ??= GateResultCache.LocalToolchainIdentity(commands, workspace!);
                            profileDigest = GateResultCache.ProfileDigest(
                                request, profile, mode, commands, toolchainIdentity);
                            cacheExecutionLease ??= await _verdictCache.AcquireExecutionAsync(
                                cacheProject, cacheSubject!, profileDigest, ct).ConfigureAwait(false);
                            BuildTestGateResult? cached = null;
                            if (staged.Audit.UnmappedSourceDirectories.Count == 0)
                            {
                                using (await _verdictCache.AcquireAsync(cacheProject, ct).ConfigureAwait(false))
                                    cached = _verdictCache.TryRead(cacheProject, cacheSubject!, profileDigest);
                            }
                            if (request.BackendGuardTree is { } requiredTree && cached?.Verdict == BuildTestGateVerdict.Ok
                                && !IntegrationBackendGuardCheck.HasProof(cached, requiredTree, toolchainIdentity))
                                cached = null;
                            if (cached is not null)
                            {
                                completed = cached with
                                {
                                    VerdictSource = GateVerdictSource.CacheHit,
                                    GateProfileDigest = profileDigest,
                                    ToolchainIdentity = toolchainIdentity,
                                };
                            }
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            profileDigest = null;
                            _logger.LogWarning(ex,
                                "Gate cache identity unavailable for {Repository}; running verification",
                                repositoryPath);
                        }
                    }
                    IReadOnlyList<GatePreparationCommand> preparation = useTrainArtifact || projectPreparation?.Configured == true
                        ? []
                        : staged.PreparationCommands is { } selectedPreparation
                            ? selectedPreparation.Select(command => new GatePreparationCommand(
                                VerifyEcosystem.Custom, "", command, VerifyCommandShell.Bash, [])).ToArray()
                            : GatePreparationPlanner.Plan(workspace!, profile, commands);
                    IReadOnlyList<VerifyCommand> executionCommands = useTrainArtifact ? [IntegrationBackendGuardCheck.Command] : commands;
                    var phaseRules = GateFullSuiteSchedule.PhaseRules(staged.Audit.Level,
                        narrowCheck: request.NarrowCheck is not null,
                        hostPart: request.Sharding?.Part is not null, executionCommands);
                    if (completed is null && executionCommands.Count > 0) deadline.Enter(GateRunPhases.Verification);
                    completed ??= executionCommands.Count == 0
                        ? Skipped(request.NarrowCheck is { } empty
                            ? $"narrow check {empty.Kind} matched no verify command ({plan.Source})"
                            : $"no verify commands apply to the changed files ({plan.Source}); level={staged.Audit.Level}")
                            with
                        {
                            TestSelection = staged.Audit,
                        }
                        : await RunCommandsAsync(
                            workspace!, preparation, executionCommands,
                            plan.Source, mode, timeout,
                            [], projectPreparation, ct, ShardContext(request),
                            guardFirst: request.NarrowCheck is null, serverQuarantines: request.Quarantines,
                            stageContext: StageContext(request, plan),
                            parallelPhases: phaseRules.ParallelGroups,
                            fullSuiteRules: phaseRules.FullSuiteRules)
                            .ConfigureAwait(false);
                    if (completed.VerdictSource != GateVerdictSource.CacheHit)
                    {
                        if (completed.FailureKind == BuildTestGateFailureKind.Environment
                            && IsPreparationCacheNuGetFailure(completed.Output + "\n" + completed.Reason))
                        {
                            foreach (var message in ProjectPreparationExecutor.EvictPublishedBlocks(
                                         projectPreparation,
                                         "nuget",
                                         "gate-environment-failure",
                                         item => _logger.LogWarning("{ProjectPreparationMessage}", item)))
                            {
                                completed = completed with
                                {
                                    Output = AppendOutput(completed.Output, "# " + message),
                                };
                            }
                        }
                        var completedAudit = DeterministicTestScope.WithDigest(staged with
                        {
                            Audit = CompleteAudit(staged.Audit, executionCommands, completed.Processes),
                        }, request.ChangedFileStatuses).Audit;
                        completed = completed with
                        {
                            TestSelection = completedAudit,
                            TestSelectionAuditDigest = completedAudit.Digest,
                            Reason = CoverageReason(completed.Reason, completedAudit),
                            PreparationManifest = projectPreparation?.Manifest,
                            ProjectDefinitionIssues = projectPreparation?.DefinitionIssues ?? [],
                        };
                    }
                }
            }

            if (completed?.TestSelection is { UnmappedSourceDirectories.Count: > 0 } selection
                && completed.Verdict is (BuildTestGateVerdict.Ok
                    or BuildTestGateVerdict.Warn or BuildTestGateVerdict.NotApplicable))
            {
                var reason = "folder-to-test-project map is stale; unmapped source directories: "
                    + string.Join(", ", selection.UnmappedSourceDirectories);
                completed = WithFailure(completed with
                {
                    Verdict = BuildTestGateVerdict.Fail,
                    Reason = reason,
                }, BuildTestGateFailureKind.Code);
            }

            if (request.BackendGuardTree is { } requiredGuardTree)
            {
                if (completed!.VerdictSource != GateVerdictSource.CacheHit)
                    completed = completed with
                    {
                        BackendGuards = IntegrationBackendGuardCheck.Evidence(requiredGuardTree, toolchainIdentity, guardArtifact,
                            completed.Processes.FirstOrDefault(process => process.Command == IntegrationBackendGuardCheck.Command.Command)),
                    };
                completed = IntegrationBackendGuardCheck.RequireEvidence(
                    completed with { TestedSha = testedSha, ToolchainIdentity = toolchainIdentity },
                    request.ExpectedSha!, requiredGuardTree);
            }

            // An invalid definition is a fact of the delivery's own tree, not an
            // experiment outcome. The diagnosis would compare it against a
            // baseline and history and, on a first occurrence, retype it as an
            // environment failure that asks for a host repair (AOW-15).
            if (completed is { Verdict: BuildTestGateVerdict.Fail }
                && completed.TerminationSignal != GateEnvironmentKinds.OomKilled
                && !string.IsNullOrWhiteSpace(request.JobId)
                && completed.FailureKind is not (BuildTestGateFailureKind.InvalidStageDeclaration or BuildTestGateFailureKind.StageCapacity)
                && completed.ProjectDefinitionIssues.Count == 0 && completed.BackendGuards?.TestMs is null
                && (request.BackendGuardTree is null || completed.FailedStepKind == VerifyCommandKind.Build))
            {
                completed = await DiagnoseGateFailureAsync(
                    request, repositoryPath, workspace, completed, profile, changedFiles,
                    timeout, infrastructureTimeout, deadline, ct).ConfigureAwait(false);
            }
            else if (completed is { Verdict: BuildTestGateVerdict.Fail } && deadline.Armed
                && deadline.Remaining <= TimeSpan.Zero)
            {
                var evidence = deadline.Evidence();
                completed = completed with
                {
                    Reason = completed.Reason + "; " + GateRunDeadlinePolicy.Describe(evidence),
                    RunDeadline = evidence,
                };
            }
            deadline.Enter(GateRunPhases.Finishing);

            if (workspaceLease is not null)
            {
                if (completed?.Verdict == BuildTestGateVerdict.Ok && warmWorkspace)
                {
                    var clean = await RunGitAsync(workspace!, ["diff", "--quiet", "HEAD", "--"],
                        infrastructureTimeout, ct).ConfigureAwait(false);
                    var finalSha = await ReadHeadShaAsync(workspace!, infrastructureTimeout, ct).ConfigureAwait(false);
                    if (clean.ExitCode == 0 && string.Equals(finalSha, testedSha, StringComparison.OrdinalIgnoreCase))
                    {
                        workspaceLease.KeepWarm = true;
                        if (request.CaptureBackendGuardBuild && guardTree is not null && toolchainIdentity is not null
                            && completed.VerdictSource == GateVerdictSource.Executed
                            && completed.Processes.Any(process => process.Command == IntegrationBackendGuardCheck.SolutionBuild
                                && process.CommandKind == VerifyCommandKind.Build && CompletedNormally(process) && process.ExitCode == 0))
                        {
                            try
                            {
                                IntegrationBackendGuardCheck.RecordArtifact(workspace!, guardTree, toolchainIdentity,
                                    completed.Processes.Where(process => process.Phase == "verification"
                                        && process.WorkingDirectory == workspace && CompletedNormally(process) && process.ExitCode == 0)
                                        .Select(process => process.Command).ToArray());
                            }
                            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                            {
                                _logger.LogWarning(ex, "Backend scanner build artifact could not be retained");
                            }
                        }
                    }
                    else completed = completed with { Verdict = BuildTestGateVerdict.Fail,
                        FailureKind = BuildTestGateFailureKind.MissingSource,
                        Reason = "Warm integration commands changed the tested tree or HEAD; publication refused." };
                }
                var cleanupError = await workspaceLease.RemoveAsync(
                    infrastructureTimeout, CancellationToken.None).ConfigureAwait(false);
                workspaceLease = null;
                if (cleanupError is not null && completed.TerminationSignal == GateEnvironmentKinds.OomKilled)
                {
                    completed = completed with { Output = AppendOutput(completed.Output, cleanupError.Evidence) };
                }
                else if (cleanupError is not null)
                {
                    var cleanupReason = BudgetFailureReason(
                        "exact review workspace cleanup",
                        cleanupError.ViolatedBudget,
                        cleanupError.Evidence);
                    completed = WithFailure(completed with
                    {
                        Verdict = BuildTestGateVerdict.Fail,
                        ExitCode = null,
                        DurationMs = Math.Max(
                            completed.DurationMs,
                            (long)(DateTimeOffset.UtcNow - startedAt).TotalMilliseconds),
                        Output = AppendOutput(completed.Output, cleanupError.Evidence),
                        Reason = completed.FailureKind == BuildTestGateFailureKind.Code
                            ? completed.Reason + "; " + cleanupReason : cleanupReason,
                        ViolatedBudget = completed.ViolatedBudget ?? cleanupError.ViolatedBudget,
                    }, completed.FailureKind == BuildTestGateFailureKind.Code
                        ? BuildTestGateFailureKind.Code : cleanupError.FailureKind);
                }
            }

            completed = completed with
            {
                GateRunId = completed.VerdictSource == GateVerdictSource.CacheHit ? completed.GateRunId : gateRunId,
                GateId = request.GateId,
                GateStartedAtUtc = completed.VerdictSource == GateVerdictSource.CacheHit ? completed.GateStartedAtUtc : startedAt,
                GateCompletedAtUtc = completed.VerdictSource == GateVerdictSource.CacheHit ? completed.GateCompletedAtUtc : DateTimeOffset.UtcNow,
                GateHostLoadAtStart = completed.VerdictSource == GateVerdictSource.CacheHit
                    ? completed.GateHostLoadAtStart : hostLoadAtStart,
                GateHostLoadAtEnd = completed.VerdictSource == GateVerdictSource.CacheHit
                    ? completed.GateHostLoadAtEnd : GateRunLedger.HostLoad(),
                GateQueueWaitMs = machineLease?.QueueWaitMs ?? fallbackQueueWaitMs,
                GateCollisionDetected = machineLease?.CollisionDetected ?? fallbackCollision,
                SelfHealed = selfHealed,
                Repository = repositoryPath,
                ExpectedSha = request.ExpectedSha,
                TestedSha = testedSha,
                AttemptChainId = completed.VerdictSource == GateVerdictSource.CacheHit ? completed.AttemptChainId : request.AttemptChainId,
                Executor = completed.VerdictSource == GateVerdictSource.CacheHit ? completed.Executor : request.Executor,
                Workspace = completed.VerdictSource == GateVerdictSource.CacheHit ? completed.Workspace : workspace,
                GateProfileDigest = profileDigest,
                PipelineDefinitionVersion = request.PipelineDefinitionVersion,
                ToolchainIdentity = toolchainIdentity,
                PreparationManifest = completed.PreparationManifest ?? projectPreparation?.Manifest,
                PreparationCacheRetryPerformed = completed.PreparationCacheRetryPerformed
                                                 || preparationCacheRetryPerformed,
                Reason = preparationCacheRetryPerformed
                    ? "Preparation cache recovery ran after a cache failure, quarantining affected entries when present, and the integration gate retried once. "
                      + completed.Reason
                    : completed.Reason,
                ProjectDefinitionIssues = completed.ProjectDefinitionIssues.Count > 0
                    ? completed.ProjectDefinitionIssues
                    : projectPreparation?.DefinitionIssues ?? [],
                Requirements = composeRender.Required
                    ? completed.Requirements.Append(ComposeRenderGatePolicy.Requirement)
                        .Distinct(StringComparer.Ordinal).ToArray()
                    : completed.Requirements,
            };
            if (!request.DisableVerdictCache && profileDigest is not null
                && completed.TerminationSignal != GateEnvironmentKinds.OomKilled
                && completed.VerdictSource == GateVerdictSource.Executed)
            {
                using (await _verdictCache.AcquireAsync(cacheProject, ct).ConfigureAwait(false))
                    completed = _verdictCache.Record(cacheProject, cacheSubject!, profileDigest, completed);
            }
            completed = completed with { StageDurationsMs = GateStageTimings.Measure(completed, checkoutMs), StageTimingsVersion = 1 };
            return completed;
        }
        finally
        {
            cacheExecutionLease?.Dispose();
            if (workspaceLease is not null)
            {
                await workspaceLease.RemoveBestEffortAsync(infrastructureTimeout).ConfigureAwait(false);
            }
            // The gate owns the preparation's per-run cache folder for exactly as
            // long as its verify commands need it. Releasing it here - after the
            // last command, on every exit path - keeps the published immutable
            // entries as the only long-lived cache state.
            ProjectPreparationExecutor.ReleaseRunRoot(projectPreparation);
            var resolvedAt = DateTimeOffset.UtcNow;
            if (completed?.VerdictSource == GateVerdictSource.CacheHit)
                _logger.LogInformation(
                    "build_test_gate_cache_hit request_id={RequestId} original_run_id={OriginalRunId} resolved_at_utc={ResolvedAtUtc:o} original_completed_at_utc={OriginalCompletedAtUtc:o} repository={Repository} tested_sha={TestedSha} profile_digest={ProfileDigest} original_evidence_path={OriginalEvidencePath} verdict={Verdict}",
                    gateRunId, completed.GateRunId, resolvedAt, completed.GateCompletedAtUtc,
                    repositoryPath, completed.TestedSha, completed.GateProfileDigest,
                    completed.OriginEvidencePath, completed.Verdict);
            else _logger.LogInformation(
                "build_test_gate_completed gate_run_id={GateRunId} gate_id={GateId} completed_at_utc={CompletedAtUtc:o} repository={Repository} expected_sha={ExpectedSha} tested_sha={TestedSha} attempt_chain_id={AttemptChainId} executor={Executor} workspace={Workspace} verdict={Verdict} verdict_source={VerdictSource} exit={ExitCode} signal={Signal} failure_kind={FailureKind} failure_fingerprint={FailureFingerprint} violated_budget={ViolatedBudget} budget_limit_ms={BudgetLimitMs} budget_consumed_ms={BudgetConsumedMs} collision={CollisionDetected} queue_wait_ms={QueueWaitMs} self_healed={SelfHealed} dependency_cache={DependencyCacheDecision}",
                gateRunId, request.GateId, completed?.GateCompletedAtUtc ?? resolvedAt, repositoryPath,
                request.ExpectedSha ?? "missing", completed?.TestedSha ?? testedSha ?? "missing",
                request.AttemptChainId ?? "missing", request.Executor,
                completed?.Workspace ?? workspace ?? "missing", completed?.Verdict.ToString() ?? "interrupted",
                completed?.VerdictSource.ToString() ?? "interrupted",
                completed?.ExitCode?.ToString() ?? "n/a", completed?.TerminationSignal ?? "n/a",
                completed?.FailureKind.ToString() ?? BuildTestGateFailureKind.Cancellation.ToString(),
                completed?.FailureFingerprint ?? "none",
                completed?.ViolatedBudget?.Name ?? "none",
                completed?.ViolatedBudget?.LimitMs ?? 0,
                completed?.ViolatedBudget?.ConsumedMs ?? 0,
                machineLease?.CollisionDetected ?? false, machineLease?.QueueWaitMs ?? 0,
                completed?.SelfHealed ?? selfHealed,
                DependencyCacheDecisionSummary(completed?.DependencyCacheDecision));
            machineLease?.Dispose();
            machineLease = null;
            ActiveSlot.Value = null;
            if (acquiredAtUtc.HasValue && HasHealthContext(request))
            {
                ReportGateCompleted(new PipelineGateCompletion(
                    gateRunId,
                    request.Project!,
                    request.WatchPath!,
                    request.JobId!,
                    resolvedAt.UtcDateTime,
                    completed?.FailureFingerprint));
            }
        }
    }

    private string? ProbeBackendGuardToolchain(IReadOnlyList<VerifyCommand> commands, string workspace, string? identity)
    {
        try
        {
            return identity ?? GateResultCache.LocalToolchainIdentity(commands, workspace);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Backend scanner toolchain identity unavailable for {Workspace}", workspace);
            return null;
        }
    }

    internal static string PreparationManifestPath(string repositoryPath)
        => PreparationManifestPath(repositoryPath, PreparationCacheRoot);

    private static string PreparationManifestPath(string repositoryPath, string cacheRoot)
    {
        var key = Convert.ToHexString(SHA256.HashData(
            Encoding.UTF8.GetBytes(Path.GetFullPath(repositoryPath).ToUpperInvariant())))
            .ToLowerInvariant()[..24];
        return Path.Combine(cacheRoot, "manifests", key, "latest.json");
    }

    private static bool HasHealthContext(BuildTestGateRequest request)
        => !string.IsNullOrWhiteSpace(request.Project)
           && !string.IsNullOrWhiteSpace(request.WatchPath)
           && !string.IsNullOrWhiteSpace(request.JobId);

    private async Task<BuildTestGateResult> DiagnoseGateFailureAsync(
        BuildTestGateRequest request,
        string repositoryPath,
        string? workspaceRoot,
        BuildTestGateResult original,
        BuildProfile? profile,
        IReadOnlyList<string>? changedFiles,
        TimeSpan timeout,
        TimeSpan infrastructureTimeout,
        GateRunDeadline deadline,
        CancellationToken ct)
    {
        if (original.VerdictSource == GateVerdictSource.CacheHit)
        {
            // Cached red command evidence belongs to the original workspace.
            // Compare it with the current baseline and replace its old diagnosis
            // suffix so receipt readers see the newly measured attribution.
            workspaceRoot = original.Workspace ?? workspaceRoot;
            original = original with { Reason = original.Reason.Split("; diagnosis=", 2, StringSplitOptions.None)[0] };
        }
        var fingerprint = DiagnosticFingerprint(original, workspaceRoot, _preparationCacheRoot);
        var confirmedChecks = ConfirmedTargetedChecks(original);
        var confirmed = confirmedChecks.Count > 0;
        var failedCommand = DiagnosticRedCommand(original, workspaceRoot);
        var baselineSha = await ResolveDiagnosticBaselineAsync(
            repositoryPath, request.ExpectedSha, request.DiffBaseSha ?? request.IntegrationRef,
            infrastructureTimeout, ct).ConfigureAwait(false);
        // AGT-5317: both diagnosis sides share the run deadline. A side that
        // cannot start or finish before it is cut; the run's own verdict stands
        // and the diagnosis is reported as not measured.
        async Task<(BuildTestGateResult? Result, string? Cut)> WithinDeadline(string role, string phase,
            Func<CancellationToken, Task<BuildTestGateResult?>> run)
        {
            deadline.Enter(phase);
            var remaining = deadline.Remaining;
            if (!GateRunDeadlinePolicy.MayStartDiagnosis(remaining))
                return (null, $"diagnosis {role} skipped: run deadline reached");
            using var cut = CancellationTokenSource.CreateLinkedTokenSource(ct);
            if (deadline.Armed) cut.CancelAfter(remaining);
            try
            {
                var side = await run(cut.Token).ConfigureAwait(false);
                return cut.IsCancellationRequested && !ct.IsCancellationRequested
                    ? (null, $"diagnosis {role} cut at run deadline") : (side, null);
            }
            catch (OperationCanceledException) when (cut.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                return (null, $"diagnosis {role} cut at run deadline");
            }
        }
        BuildTestGateResult DiagnosisCut(string cut)
        {
            var evidence = deadline.Evidence(cut);
            _logger.LogWarning(
                "build_test_gate_diagnosis_cut job_id={JobId} gate_id={GateId} cut={Cut} limit_ms={LimitMs} elapsed_ms={ElapsedMs}",
                request.JobId, request.GateId, cut, evidence.LimitMs, evidence.ElapsedMs);
            return GateRunDeadlinePolicy.DiagnosisCut(original, evidence);
        }
        BuildTestGateResult? baseline = null;
        if (baselineSha is not null)
        {
            var side = await WithinDeadline("baseline", GateRunPhases.DiagnosisBaseline, token => confirmed
                ? RunDiagnosticSideAsync(repositoryPath, baselineSha, profile, changedFiles, request,
                    timeout, infrastructureTimeout, "baseline", token, confirmedChecks)
                : ReadOrRunDiagnosticBaselineAsync(
                    repositoryPath, baselineSha, profile, changedFiles, request, failedCommand,
                    timeout, infrastructureTimeout, token)).ConfigureAwait(false);
            if (side.Cut is { } baselineCut) return DiagnosisCut(baselineCut);
            baseline = side.Result;
        }
        var baselineOom = baseline?.TerminationSignal == GateEnvironmentKinds.OomKilled;
        BuildTestGateResult? clean = null;
        if (!(confirmed || baselineOom || string.IsNullOrWhiteSpace(request.ExpectedSha)))
        {
            var side = await WithinDeadline("clean-repeat", GateRunPhases.DiagnosisCleanRepeat,
                token => RunDiagnosticSideAsync(repositoryPath, request.ExpectedSha!, profile, changedFiles, request,
                    timeout, infrastructureTimeout, "clean-repeat", token)).ConfigureAwait(false);
            if (side.Cut is { } cleanCut) return DiagnosisCut(cleanCut);
            clean = side.Result;
        }

        var oom = baselineOom ? baseline : clean;
        if (!confirmed && oom?.TerminationSignal == GateEnvironmentKinds.OomKilled)
            return WithFailure(original with
            {
                Reason = oom.Reason,
                Output = AppendOutput(original.Output, oom.Output),
                ExitCode = oom.ExitCode,
                TerminationSignal = oom.TerminationSignal,
                ViolatedBudget = null,
            }, BuildTestGateFailureKind.Environment);

        var historyAvailable = false;
        var prior = 0;
        var otherCards = 0;
        HttpClient? client = null;
        void UseHistory(IEnumerable<FailureFingerprintHistoryDto> entries)
        {
            var history = entries.FirstOrDefault(entry =>
                string.Equals(entry.Fingerprint, fingerprint, StringComparison.Ordinal));
            prior = history?.Count ?? 0;
            otherCards = history?.CardKeys.Count(card =>
                !string.Equals(card, request.JobId, StringComparison.Ordinal)) ?? 0;
            historyAvailable = true;
        }
        try
        {
            if (request.FailureHistory is { } supplied)
                UseHistory(supplied);
            else if ((client = _failureHistoryClients?.CreateClient(TaskServerPlaneProxy.ClientName)) is not null)
            {
                var path = "/api/v1/failure-fingerprints?fingerprint=" +
                           Uri.EscapeDataString(fingerprint) + "&sinceUtc=" +
                           Uri.EscapeDataString(DateTime.UtcNow.AddHours(-24).ToString("O"));
                UseHistory(await client.GetFromJsonAsync<FailureFingerprintHistoryDto[]>(path, ct)
                    .ConfigureAwait(false) ?? []);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogWarning(exception, "build_test_gate_fingerprint_history_unavailable job_id={JobId}", request.JobId);
        }

        var originalCrash = DiagnosticCrashKind(original);
        var crash = originalCrash ?? DiagnosticCrashKind(clean);
        var repeated = !confirmed && crash is null && failedCommand is not null
            && failedCommand == DiagnosticRedCommand(clean, clean?.Workspace);
        var sameBaselineFailure = baseline is { Verdict: BuildTestGateVerdict.Fail }
            && DiagnosticCrashKind(baseline) is null
            && DiagnosticRedCommand(baseline, baseline.Workspace) is not null
            && string.Equals(fingerprint, DiagnosticFingerprint(baseline, baseline.Workspace, _preparationCacheRoot),
                StringComparison.Ordinal);
        var baselinePassed = repeated ? DiagnosticCommandPassed(baseline, failedCommand!)
            : baseline is null ? (bool?)null : baseline.Verdict == BuildTestGateVerdict.Ok;
        if (repeated && baselinePassed == false && !sameBaselineFailure) baselinePassed = null;
        var changedFileError = GateFailureTriagePolicy.HasChangedFileError(original.Output, changedFiles);
        var parsedRepeat = !confirmed && BatchGateProbeClassifier.RepeatedCardTestRed(original, baseline, clean);
        var cleanPassed = clean?.Verdict == BuildTestGateVerdict.Ok ? true
            : repeated || parsedRepeat || (crash is not null && clean?.Verdict == BuildTestGateVerdict.Fail) ? false : (bool?)null;

        var diagnosis = confirmed
            ? DiagnoseConfirmedTests(confirmedChecks, baselineSha, baseline)
            : DeliveryFailureDiagnosis.Classify(new(
            historyAvailable ? fingerprint : null,
            baselinePassed,
            baseline is { Verdict: BuildTestGateVerdict.Fail }
                ? DiagnosticFingerprint(baseline, null, _preparationCacheRoot) : null,
            cleanPassed,
            clean is { Verdict: BuildTestGateVerdict.Fail }
                ? DiagnosticFingerprint(clean, null, _preparationCacheRoot) : null,
            otherCards,
            prior));
        // A completed, parsed test failure repeated on a clean candidate while
        // the integration baseline passes is direct card evidence. History may
        // be unavailable, leaving the generic fingerprint decision unclassified.
        if (!confirmed) diagnosis = ConfirmParsedTestDiagnosis(diagnosis, original, baseline, clean);
        if (repeated)
            diagnosis = new(baselinePassed switch
            {
                true => DeliveryFailureDiagnosis.Product,
                false => GateFailureClasses.IntegrationBranch,
                null => GateFailureClasses.Undecidable,
            }, 1, diagnosis.Evidence.Concat(["completed command failed again on clean candidate"]).ToArray());
        if (!confirmed && !sameBaselineFailure && changedFileError && crash is null)
            diagnosis = new(DeliveryFailureDiagnosis.Product, 1,
                diagnosis.Evidence.Concat(["delivery-file-error=true"]).ToArray());
        if (crash is not null)
            diagnosis = new(DeliveryFailureDiagnosis.Environment, 1,
                diagnosis.Evidence.Concat([$"diagnostic-crash={crash}"]).ToArray());
        if (originalCrash is null && crash is not null && clean is not null)
            diagnosis = diagnosis with { Evidence = diagnosis.Evidence.Append($"clean-repeat-crash-reason={clean.Reason}").ToArray() };
        if (!confirmed) diagnosis = diagnosis with
        {
            Evidence = diagnosis.Evidence.Concat(
            [
                $"baseline-sha={baselineSha ?? "unavailable"}",
                $"baseline-same-failure={sameBaselineFailure.ToString().ToLowerInvariant()}",
                $"baseline-source={(baseline is null ? "unavailable" : baseline.Output == "# baseline cache hit" ? "cache" : "fresh")}",
                "clean-repeat-workspace=fresh; restored-dependency-cache=false",
            ]).ToArray(),
        };

        if (client is not null)
        {
            try
            {
                using var response = await client.PostAsJsonAsync("/api/v1/failure-fingerprints",
                    new RecordFailureFingerprintRequest(
                        fingerprint, request.JobId!, request.Executor, "gate",
                        FailureReportKey(request, original)), ct)
                    .ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                _logger.LogWarning(exception, "build_test_gate_fingerprint_report_failed job_id={JobId}", request.JobId);
            }
        }

        if (baseline is not null && (baseline.Verdict == BuildTestGateVerdict.Fail
            || diagnosis.Evidence.Contains("baseline=red", StringComparer.Ordinal)))
            _logger.LogWarning(
                "build_test_gate_baseline_red job_id={JobId} baseline_sha={BaselineSha} fingerprint={Fingerprint}",
                request.JobId, baselineSha, DiagnosticFingerprint(baseline, null, _preparationCacheRoot));
        if (!confirmed && diagnosis.Classification == DeliveryFailureDiagnosis.Environment)
            EvacuateGateFailureState(original, request);

        return original with
        {
            Diagnosis = diagnosis,
            FailureKind = diagnosis.ChargesCard || repeated
                ? BuildTestGateFailureKind.Code : BuildTestGateFailureKind.Environment,
            FailureFingerprint = fingerprint,
            Reason = (confirmed ? "targeted test repeat failed" : original.Reason) + "; diagnosis=" + diagnosis.Classification +
                     $" confidence={diagnosis.Confidence:0.00}; " + string.Join("; ", diagnosis.Evidence),
        };
    }

    internal static string FailureReportKey(BuildTestGateRequest request, BuildTestGateResult result)
        => $"gate:{request.GateId}:{request.JobId}:{result.GateRunId ?? Guid.NewGuid().ToString("N")}";

    internal static bool ConfirmedTargetedFailure(BuildTestGateResult result)
        => ConfirmedTargetedChecks(result).Count > 0;

    private static IReadOnlyList<GateNarrowCheck> ConfirmedTargetedChecks(BuildTestGateResult result)
    {
        if (result.FailureKind != BuildTestGateFailureKind.Code || !result.RetryPerformed) return [];

        var checks = new List<GateNarrowCheck>();
        // Both normal and sharded execution append each targeted repeat directly
        // after its original process, before any synthetic suite record.
        for (var index = 1; index < result.Processes.Count; index++)
        {
            var repeat = result.Processes[index];
            var original = result.Processes[index - 1];
            if (repeat.Phase != FlakyRerunPhase || original.Phase is not ("verification" or TestShardPhase))
                continue;
            if (!CompletedRed(original) || !CompletedRed(repeat)) continue;
            var repeatedNames = FailedNames(original).Intersect(FailedNames(repeat), StringComparer.Ordinal)
                .Except(result.QuarantinedFailures.Select(hit => hit.Test), StringComparer.Ordinal).ToArray();
            if (repeatedNames.Length == 0) continue;
            // The synthetic verification record holds the suite command without
            // the temporary shard runsettings path.
            var command = original.Phase == TestShardPhase
                ? result.Processes.Skip(index + 1).FirstOrDefault(process => process.Phase == "verification")?.Command
                : original.Command;
            checks.Add(new GateNarrowCheck(GateNarrowCheckKinds.FailedTests, repeatedNames, command));
        }
        return checks.GroupBy(check => check.Command is null ? null : GateFlakyRerunPolicy.TargetCommand(check.Command, []), StringComparer.Ordinal)
            .Select(group => new GateNarrowCheck(GateNarrowCheckKinds.FailedTests,
                group.SelectMany(check => check.Tests).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(),
                group.First().Command)).ToArray();
    }

    private static bool CompletedRed(BuildTestGateProcessEvidence process) =>
        CompletedNormally(process) && process.ExitCode != 0
        && ClassifyFailure(process) == BuildTestGateFailureKind.Code
        && GateShardRunChecks.Abort(process.TestReport, process.StandardOutput + "\n" + process.StandardError) is null;

    private static IReadOnlyList<string> FailedNames(BuildTestGateProcessEvidence process) =>
        process.TestReport?.FailedTests is { Count: > 0 } names
            ? names
            : GateFlakyRerunPolicy.ParseFailedTests(process.StandardOutput + "\n" + process.StandardError);

    private static DeliveryFailureDiagnosisResult DiagnoseConfirmedTests(
        IReadOnlyList<GateNarrowCheck> checks, string? baselineSha, BuildTestGateResult? baseline)
    {
        var names = checks.SelectMany(check => check.Tests).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var evidence = new List<string>
        {
            "targeted repeat confirmed the same failed test",
            "clean-repeat=unnecessary",
            $"baseline-sha={baselineSha ?? "unavailable"}",
        };
        if (baseline is null || baseline.FailureKind != BuildTestGateFailureKind.None)
        {
            evidence.Add("baseline=unavailable; cause=" + (baselineSha is null ? "merge base could not be resolved"
                : baseline?.Reason ?? "narrow baseline could not be prepared or matched to a test command"));
        }
        else
        {
            var cardNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (var check in checks)
            {
                var target = GateFlakyRerunPolicy.TargetCommand(check.Command!, check.Tests);
                var process = baseline.Processes.FirstOrDefault(process => process.Command == target
                    && process.CommandKind == VerifyCommandKind.Test);
                if (process is null || (process.ExitCode != 0
                    && FailedNames(process).Except(check.Tests, StringComparer.Ordinal).Any()))
                {
                    evidence.Add("baseline=unavailable; cause=narrow run did not return the requested test results");
                    evidence.Add("diagnosed-failed-tests=" + string.Join(",", names));
                    return new(DeliveryFailureDiagnosis.Product, 1, evidence);
                }
                cardNames.UnionWith(check.Tests.Except(
                    CompletedRed(process) ? FailedNames(process) : [], StringComparer.Ordinal));
            }
            names = cardNames.Order(StringComparer.Ordinal).ToArray();
            if (names.Length == 0)
            {
                evidence.Add("baseline=red");
                evidence.Add("baseline-same-failure=true");
                evidence.Add("diagnosed-failed-tests=" + string.Join(",", checks.SelectMany(check => check.Tests)
                    .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)));
                return new(DeliveryFailureDiagnosis.Environment, 1, evidence);
            }
            evidence.Add("baseline=green");
        }
        evidence.Add("diagnosed-failed-tests=" + string.Join(",", names));
        return new(DeliveryFailureDiagnosis.Product, 1, evidence);
    }

    internal static DeliveryFailureDiagnosisResult ConfirmParsedTestDiagnosis(
        DeliveryFailureDiagnosisResult diagnosis, BuildTestGateResult candidate,
        BuildTestGateResult? baseline, BuildTestGateResult? cleanRepeat)
        => BatchGateProbeClassifier.RepeatedCardTestRed(candidate, baseline, cleanRepeat)
            ? new DeliveryFailureDiagnosisResult(DeliveryFailureDiagnosis.Product, 1,
                diagnosis.Evidence.Concat(["completed parsed test failures repeated on clean candidate"]).ToArray())
            : diagnosis;

    private sealed record DiagnosticCommand(string Phase, string Command, string WorkingSubdir);

    private static DiagnosticCommand CommandIdentity(BuildTestGateProcessEvidence process, string? workspace)
        => new(process.Phase, process.Command, workspace is null || string.IsNullOrEmpty(process.WorkingDirectory)
            ? "" : Path.GetRelativePath(workspace, process.WorkingDirectory));

    private static DiagnosticCommand? DiagnosticRedCommand(BuildTestGateResult? result, string? workspace)
    {
        if (result?.Verdict != BuildTestGateVerdict.Fail
            || DiagnosticCrashKind(result) is not null) return null;
        var command = result.Processes.LastOrDefault(process => process.Phase == "verification");
        return command is not null && CompletedDiagnosticRed(command) ? CommandIdentity(command, workspace) : null;
    }

    private static bool CompletedDiagnosticRed(BuildTestGateProcessEvidence process)
        => CompletedNormally(process) && process.ExitCode != 0 && process.AdmissionError is null
           && process.StageStall is null && process.ShardHang is null
           && GateShardRunChecks.Abort(process.TestReport, process.StandardOutput + "\n" + process.StandardError) is null;

    private static string? DiagnosticCrashKind(BuildTestGateResult? result)
    {
        if (result?.Verdict != BuildTestGateVerdict.Fail) return null;
        var failed = result.Processes.LastOrDefault(process => process.ExitCode != 0 || process.TimedOut || process.LaunchError is not null);
        if (failed?.OomKilled == true) return GateEnvironmentKinds.OomKilled;
        if (failed?.StageStall is not null) return GateEnvironmentKinds.StageStalled;
        var output = failed is null ? result.Output : failed.StandardOutput + "\n" + failed.StandardError;
        var exitCode = result.ExitCode == 137 && (result.ViolatedBudget is not null || failed?.TimedOut == true || failed?.Cancelled == true)
            ? null : result.ExitCode;
        var failedTestsObserved = failed?.FailedTestsObserved == true
            || failed?.TestReport?.FailedTests.Count > 0
            || GateFailureTriagePolicy.HasFailedTests(output);
        return GateFailureTriagePolicy.CrashKind(exitCode, result.Reason, output,
            result.FailureKind == BuildTestGateFailureKind.Environment, failedTestsObserved);
    }

    private static bool? DiagnosticCommandPassed(BuildTestGateResult? baseline, DiagnosticCommand command)
    {
        if (baseline is null || DiagnosticCrashKind(baseline) is not null) return null;
        // The cache key includes the command, and only a baseline that ran it
        // successfully can populate that cache entry.
        if (baseline.Output == "# baseline cache hit") return true;
        var process = baseline.Processes.LastOrDefault(process => CommandIdentity(process, baseline.Workspace) == command);
        if (process is null || !CompletedNormally(process)) return null;
        if (process.ExitCode == 0) return true;
        return CompletedDiagnosticRed(process) ? false : null;
    }

    private sealed record GateBaselineCacheEntry(string Key, DateTimeOffset RecordedAtUtc);

    private async Task<BuildTestGateResult?> ReadOrRunDiagnosticBaselineAsync(
        string repositoryPath, string sha, BuildProfile? profile,
        IReadOnlyList<string>? changedFiles, BuildTestGateRequest request, DiagnosticCommand? requiredCommand,
        TimeSpan timeout, TimeSpan infrastructureTimeout, CancellationToken ct)
    {
        var identity = JsonSerializer.Serialize(new
        {
            Repository = repositoryPath,
            BaselineSha = sha,
            profile,
            changedFiles,
            request.TestExecution,
            request.RequiredTestLevel,
            request.Lane,
            request.Executor,
            requiredCommand,
        });
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity))).ToLowerInvariant();
        var path = Path.Combine(_preparationCacheRoot, "baseline-results", key + ".json");
        try
        {
            if (File.Exists(path))
            {
                var cached = JsonSerializer.Deserialize<GateBaselineCacheEntry>(
                    await File.ReadAllTextAsync(path, ct).ConfigureAwait(false));
                if (cached?.Key == key && DateTimeOffset.UtcNow - cached.RecordedAtUtc < TimeSpan.FromMinutes(15))
                    return new BuildTestGateResult(
                        BuildTestGateVerdict.Ok, 0, 0, "# baseline cache hit",
                        $"baseline {sha} green from cache", false, false);
            }
        }
        catch (Exception exception) when (exception is IOException or JsonException)
        {
            _logger.LogWarning(exception, "build_test_gate_baseline_cache_read_failed path={Path}", path);
        }
        var result = await RunDiagnosticSideAsync(
            repositoryPath, sha, profile, changedFiles, request,
            timeout, infrastructureTimeout, "baseline", ct).ConfigureAwait(false);
        if (result?.Verdict == BuildTestGateVerdict.Ok
            && (requiredCommand is null || DiagnosticCommandPassed(result, requiredCommand) == true))
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var temporary = path + ".tmp-" + Guid.NewGuid().ToString("N");
                await File.WriteAllTextAsync(temporary,
                    JsonSerializer.Serialize(new GateBaselineCacheEntry(key, DateTimeOffset.UtcNow)), ct)
                    .ConfigureAwait(false);
                File.Move(temporary, path, overwrite: true);
            }
            catch (IOException exception)
            {
                _logger.LogWarning(exception, "build_test_gate_baseline_cache_write_failed path={Path}", path);
            }
        }
        return result;
    }

    private async Task<string?> ResolveDiagnosticBaselineAsync(
        string repositoryPath, string? subjectSha, string? integrationRef,
        TimeSpan timeout, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(subjectSha) || string.IsNullOrWhiteSpace(integrationRef))
            return null;
        try
        {
            var result = await RunGitAsync(repositoryPath,
                ["merge-base", subjectSha, integrationRef], timeout, ct).ConfigureAwait(false);
            return result.ExitCode == 0 && SafeSha.IsMatch(result.StandardOutput.Trim())
                && !string.Equals(result.StandardOutput.Trim(), subjectSha, StringComparison.OrdinalIgnoreCase)
                ? result.StandardOutput.Trim() : null;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogWarning(exception, "build_test_gate_baseline_resolution_failed ref={Ref}", integrationRef);
            return null;
        }
    }

    private async Task<BuildTestGateResult?> RunDiagnosticSideAsync(
        string repositoryPath, string sha, BuildProfile? profile,
        IReadOnlyList<string>? changedFiles, BuildTestGateRequest request,
        TimeSpan timeout, TimeSpan infrastructureTimeout, string role, CancellationToken ct,
        IReadOnlyList<GateNarrowCheck>? confirmedChecks = null)
    {
        ExactWorkspaceLease? lease = null;
        string? clonePath = null;
        ProjectPreparationResult? preparation = null;
        var cacheRoot = Path.Combine(_preparationCacheRoot, "diagnostics", Guid.NewGuid().ToString("N"));
        try
        {
            string workspacePath;
            if (role == "clean-repeat")
            {
                Directory.CreateDirectory(ReviewWorkspaceRoot);
                clonePath = Path.Combine(ReviewWorkspaceRoot, "clean-diagnostic-" + Guid.NewGuid().ToString("N"));
                var cloned = await RunGitAsync(repositoryPath,
                    ["clone", "--shared", "--no-checkout", repositoryPath, clonePath],
                    infrastructureTimeout, ct).ConfigureAwait(false);
                if (cloned.ExitCode != 0) return null;
                await EnsureGateWorkspaceWritableAsync(clonePath, ct).ConfigureAwait(false);
                var checkedOut = await RunGitAsync(clonePath,
                    ["checkout", "--detach", sha], infrastructureTimeout, ct).ConfigureAwait(false);
                if (checkedOut.ExitCode != 0) return null;
                workspacePath = clonePath;
            }
            else
            {
                var materialized = await PrepareExactWorkspaceAsync(
                    repositoryPath, sha, null, Guid.NewGuid().ToString("N"),
                    infrastructureTimeout, ct).ConfigureAwait(false);
                lease = materialized.Lease;
                if (lease is null) return null;
                workspacePath = lease.Path;
            }
            var plan = VerifyCommandPlanner.PlanAtRevision(workspacePath, profile, sha);
            if (plan.StageIssues.Count > 0) return null;
            var selected = DeterministicTestScope.Plan(
                workspacePath, plan, changedFiles, request.ChangedFileStatuses, request.TestExecution,
                request.Lane, request.RequiredTestLevel, packageChanges: PackageVersionChanges.Read(
                    repositoryPath, request.DiffBaseSha ?? request.IntegrationRef, request.ExpectedSha, changedFiles));
            if (selected.PreparationCommands is null || selected.Audit.FullSuiteRequired)
            {
                preparation = await ProjectPreparationExecutor.RunAsync(
                    workspacePath, cacheRoot, Path.Combine(cacheRoot, "manifest.json"), sha,
                    message => _logger.LogInformation("{DiagnosticPreparation}", message),
                    timeout, ct).ConfigureAwait(false);
                if (preparation.Configured && !preparation.Succeeded)
                    return WithFailure(new BuildTestGateResult(
                        BuildTestGateVerdict.Fail, preparation.ExitCode, 0, preparation.Output,
                        preparation.FailureReason ?? "diagnostic preparation failed", false, false),
                        BuildTestGateFailureKind.Environment);
            }
            var commands = selected.Commands.Where(command => ShouldRunForChange(command, changedFiles)).ToArray();
            if (confirmedChecks is not null)
            {
                var narrowed = new List<VerifyCommand>();
                foreach (var check in confirmedChecks)
                {
                    if (check.Command is null || !check.Tests.All(GateFlakyRerunPolicy.IsFilterable)) return null;
                    var target = GateFlakyRerunPolicy.TargetCommand(check.Command, check.Tests);
                    var matches = commands.Where(command => command.Kind == VerifyCommandKind.Test
                        && !GuardFirstGatePlan.IsGuardStep(command)
                        && GateFlakyRerunPolicy.IsTargetableDotNetTest(command.Command)
                        && GateFlakyRerunPolicy.TargetCommand(command.Command, check.Tests) == target).ToArray();
                    if (matches.Length == 0 || matches.Select(command => command.WorkingSubdir)
                        .Distinct(StringComparer.Ordinal).Count() != 1) return null;
                    // Base and routine scopes may target the same project with
                    // different filters. Prefer the original command's stage.
                    var match = matches.FirstOrDefault(command => command.Command == check.Command) ?? matches[0];
                    var narrowedPlan = GateNarrowCheckPlan.Apply(
                        [.. commands.Where(command => command.Kind == VerifyCommandKind.Build), match],
                        check with { Command = match.Command });
                    if (narrowedPlan is null) return null;
                    narrowed.AddRange(narrowedPlan);
                }
                commands = narrowed.Distinct().OrderBy(command => command.Kind == VerifyCommandKind.Build ? 0 : 1).ToArray();
            }
            if (commands.Length == 0) return null;
            IReadOnlyList<GatePreparationCommand> prepCommands = preparation?.Configured == true
                ? [] : selected.PreparationCommands is { } selectedPreparation
                    ? selectedPreparation.Select(command => new GatePreparationCommand(
                        VerifyEcosystem.Custom, "", command, VerifyCommandShell.Bash, [])).ToArray()
                    : GatePreparationPlanner.Plan(workspacePath, profile, commands);
            var result = await RunCommandsAsync(
                workspacePath, prepCommands, commands, $"diagnostic-{role}",
                PostStepMode.Fail, timeout, [], preparation, ct,
                confirmedChecks is null ? ShardContext(request) : null,
                guardFirst: confirmedChecks is null, serverQuarantines: request.Quarantines,
                stageContext: StageContext(request, plan), compareFailedTests: confirmedChecks is not null,
                diagnostic: true).ConfigureAwait(false);
            return result with { Workspace = workspacePath };
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogWarning(exception, "build_test_gate_diagnostic_failed role={Role} sha={Sha}", role, sha);
            return null;
        }
        finally
        {
            ProjectPreparationExecutor.ReleaseRunRoot(preparation);
            if (lease is not null) await lease.RemoveBestEffortAsync(infrastructureTimeout)
                .ConfigureAwait(false);
            try { if (clonePath is not null && Directory.Exists(clonePath)) Directory.Delete(clonePath, recursive: true); }
            catch (IOException exception)
            {
                _logger.LogWarning(exception, "build_test_gate_diagnostic_clone_cleanup_failed path={Path}", clonePath);
            }
            try { if (Directory.Exists(cacheRoot)) Directory.Delete(cacheRoot, recursive: true); }
            catch (IOException exception)
            {
                _logger.LogWarning(exception, "build_test_gate_diagnostic_cache_cleanup_failed path={Path}", cacheRoot);
            }
        }
    }

    /// <summary>
    /// Identity of a red gate run for the diagnosis contract (AGT-2916). Parsed
    /// test names identify the failure on their own; a build, lint or
    /// preparation failure is identified by its diagnostic lines through the
    /// same <see cref="FailureOutputNormalizer"/> the review executor uses,
    /// after the gate's per-run workspace, dependency-cache and temp paths are
    /// collapsed. The first run and the clean repeat of one failure therefore
    /// share a fingerprint.
    /// </summary>
    internal static string DiagnosticFingerprint(
        BuildTestGateResult result, string? workspaceRoot = null, string? preparationCacheRoot = null)
    {
        var failed = result.Processes.LastOrDefault(process =>
            process.ExitCode != 0 || process.TimedOut || process.LaunchError is not null);
        if (failed is null) return Fingerprint(BuildTestGateFailureKind.Code, result.Reason);
        var output = failed.StandardOutput + "\n" + failed.StandardError;
        var tests = GateFlakyRerunPolicy.ParseFailedTests(output);
        var roots = DiagnosticPathRoots(failed, workspaceRoot, preparationCacheRoot ?? PreparationCacheRoot);
        var normalized = tests.Count > 0
            ? string.Join("\n", tests.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
            : FailureOutputNormalizer.Identity(FailureOutputNormalizer.ReplaceRoots(output, roots), failed.ExitCode);
        return Fingerprint(BuildTestGateFailureKind.Code,
            $"{failed.Phase}\n{FailureOutputNormalizer.ReplaceRoots(failed.Command, roots)}\nexit={failed.ExitCode}\n{normalized}");
    }

    /// <summary>What every <see cref="DiagnosticFingerprint"/> starts with.</summary>
    internal const string DiagnosticFingerprintPrefix = "code:";

    /// <summary>
    /// The exact-subject lease and the clean-repeat clone are one directory
    /// below <see cref="ReviewWorkspaceRoot"/>; a diagnostic side restores into
    /// its own <c>diagnostics/&lt;guid&gt;</c> preparation cache.
    /// </summary>
    private static FailureOutputNormalizer.PathRoot[] DiagnosticPathRoots(
        BuildTestGateProcessEvidence failed, string? workspaceRoot, string preparationCacheRoot)
        =>
        [
            new(Path.Combine(preparationCacheRoot, "diagnostics"), "<dependency-cache>", WithRunSegment: true),
            new(preparationCacheRoot, "<dependency-cache>"),
            new(NpmCachePath, "<npm-cache>"),
            new(ReviewWorkspaceRoot, "<workspace>", WithRunSegment: true),
            new(workspaceRoot ?? string.Empty, "<workspace>"),
            new(failed.WorkingDirectory, "<working-directory>"),
            new(Path.GetTempPath(), "<tmp>"),
        ];

    private void EvacuateGateFailureState(BuildTestGateResult result, BuildTestGateRequest request)
    {
        var root = Path.GetFullPath(_preparationCacheRoot) + Path.DirectorySeparatorChar;
        foreach (var entry in result.PreparationManifest?.Caches ?? [])
        {
            var path = Path.GetFullPath(entry.EntryPath);
            if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase)) continue;
            try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
            catch (IOException exception)
            {
                _logger.LogWarning(exception, "build_test_gate_cache_evacuation_failed path={Path}", path);
            }
        }
        if (!string.IsNullOrWhiteSpace(request.JobFolderPath))
        {
            try { ReviewSubjectStore.InvalidateForNewAttempt(request.JobFolderPath); }
            catch (IOException exception)
            {
                _logger.LogWarning(exception, "build_test_gate_review_plan_evacuation_failed job_id={JobId}", request.JobId);
            }
        }
    }

    private void ReportGateAcquired(PipelineGateContext gate)
    {
        try
        {
            _health?.GateAcquired(gate);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "build_test_gate_health_observer_failed phase=acquired gate_run_id={GateRunId} project={Project} job_id={JobId}",
                gate.GateRunId,
                gate.Project,
                gate.JobId);
        }
    }

    private void ReportGateCompleted(PipelineGateCompletion completion)
    {
        try
        {
            _health?.GateCompleted(completion);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "build_test_gate_health_observer_failed phase=completed gate_run_id={GateRunId} project={Project} job_id={JobId}",
                completion.GateRunId,
                completion.Project,
                completion.JobId);
        }
    }

    private GateStageContext StageContext(BuildTestGateRequest request, VerifyPlan plan)
        => new(GateStageContext.ProjectKey(request), plan,
            HostMemory ?? (_machineGateMode == BuildTestMachineGateMode.Shared && plan.HasStageDeclarations
                ? GateHostMemory.ForWorker(request.ReplayAfterOomKill) : null))
        {
            CaptureFullCheck = request.IsFullCheckSource,
        };

    private async Task<BuildTestGateResult> RunCommandsAsync(
        string repositoryPath,
        IReadOnlyList<GatePreparationCommand> preparation,
        IReadOnlyList<VerifyCommand> commands,
        string planSource,
        PostStepMode mode,
        TimeSpan timeout,
        IReadOnlyList<string> cacheRestoreMessages,
        ProjectPreparationResult? projectPreparation,
        CancellationToken ct,
        GateShardContext? sharding = null,
        bool guardFirst = true,
        IReadOnlyList<ProjectTestQuarantine>? serverQuarantines = null,
        GateStageContext? stageContext = null,
        bool parallelPhases = false,
        bool fullSuiteRules = false,
        bool compareFailedTests = false,
        bool diagnostic = false)
    {
        var sw = Stopwatch.StartNew();
        // AGT-5317: the run's one contention extension moves its deadline; a
        // diagnosis side never extends the run.
        var runDeadline = diagnostic ? null : GateRunDeadline.Current;
        var budget = new GateContentionBudget(timeout, runDeadline)
        {
            Stages = stageContext,
            AllowExtension = !fullSuiteRules && !diagnostic,
            Extended = runDeadline is null ? null : runDeadline.Extend,
        };
        var output = new RingOutput(MaxOutputLines);
        var evidence = new List<BuildTestGateProcessEvidence>();
        var findings = new List<BuildTestGateFinding>();
        var dependencyCache = new List<BuildTestGateDependencyCacheEvidence>();
        output.AppendLine($"# verify plan: {planSource} ({commands.Count} command(s))");
        foreach (var message in cacheRestoreMessages) output.AppendLine($"# {message}");
        var ranBackend = false;
        var ranFrontend = false;
        var flakyQuarantined = new List<string>();
        var retryPerformed = false;
        var quarantine = TestQuarantinePolicy.ReadUnion(repositoryPath, serverQuarantines ?? [], DateTimeOffset.UtcNow);
        var quarantineDay = DateOnly.FromDateTime(DateTime.UtcNow);
        var quarantined = new List<TestQuarantineHit>();
        foreach (var issue in quarantine.Issues) output.AppendLine($"# test quarantine issue: {issue}");
        // A narrow check is already exactly the steps it repeats.
        if (guardFirst) commands = GuardFirstGatePlan.Apply(commands, omitCoveredGuards: fullSuiteRules);
        var shardSuites = sharding is null ? [] : stageContext?.Plan.Definition?.TestSuites ?? [];
        var testShards = new List<GateShardSuiteEvidence>();
        int? grantedProcessors = null;
        var suiteHistory = fullSuiteRules && stageContext is not null
            ? _suiteDurations.Read(stageContext.Project)
            : null;

        foreach (var command in preparation)
        {
            var workingDirectory = ResolveWorkingDirectory(repositoryPath, command.WorkingSubdir);
            if (!Directory.Exists(workingDirectory))
            {
                return WithFailure(new BuildTestGateResult(
                    BuildTestGateVerdict.Fail, null, (long)budget.Consumed(sw.Elapsed).TotalMilliseconds, output.Text,
                    $"dependency preparation directory is missing: {workingDirectory}",
                    ranBackend, ranFrontend)
                {
                    Processes = evidence,
                    DependencyCache = dependencyCache,
                }, BuildTestGateFailureKind.MissingSource);
            }

            output.AppendLine($"# dependency preparation: {workingDirectory}");
            var decisions = command.DependencyScopes
                .Select(scope =>
                {
                    var installRoot = ResolveWorkingDirectory(repositoryPath, scope.WorkingSubdir);
                    return new DependencyPreparationDecision(
                        scope,
                        installRoot,
                        DependencyPreparationState.Evaluate(
                            installRoot,
                            new ReviewDependencyScopeDto(
                                scope.WorkingSubdir,
                                scope.Lockfiles)));
                })
                .ToArray();
            var installNeeded = !DependencyPreparationSkipPolicy.MaySkip(
                command.CoveredByDependencyScopes,
                decisions.Select(item => item.Decision).ToArray());
            if (!installNeeded)
            {
                foreach (var item in decisions)
                {
                    dependencyCache.Add(ToCacheEvidence(item, installRan: false));
                    output.AppendLine(
                        $"# dependency-cache hit scope={DisplayScope(item.Scope.WorkingSubdir)} " +
                        $"reason={item.Decision.Reason} lockHash={item.Decision.LockHash}");
                }
                continue;
            }

            var elapsedBefore = sw.Elapsed;
            var process = await RunShellAsync(
                workingDirectory,
                command.Command,
                command.Shell,
                budget,
                elapsedBefore,
                output,
                ct,
                phase: "preparation",
                projectPreparation).ConfigureAwait(false);
            evidence.Add(process);
            if (process.OomKilled || process.ExitCode != 0 || process.TimedOut || process.Cancelled || process.LaunchError is not null)
            {
                sw.Stop();
                var kind = ClassifyFailure(process);
                var verdict = kind == BuildTestGateFailureKind.Code && mode != PostStepMode.Fail
                    ? BuildTestGateVerdict.Warn
                    : BuildTestGateVerdict.Fail;
                var reason = FailureReason($"dependency preparation `{command.Command}`", process);
                return WithFailure(new BuildTestGateResult(
                    verdict, process.ExitCode, (long)budget.Consumed(sw.Elapsed).TotalMilliseconds, output.Text,
                    reason, ranBackend, ranFrontend)
                {
                    Processes = evidence,
                    Findings = findings,
                    DependencyCache = decisions
                        .Select(item => ToCacheEvidence(item, installRan: true))
                        .Concat(dependencyCache)
                        .ToArray(),
                    TerminationSignal = process.TerminationSignal,
                    ViolatedBudget = process.ViolatedBudget,
                }, kind);
            }
            foreach (var item in decisions)
            {
                if (!string.IsNullOrWhiteSpace(item.Decision.LockHash))
                    DependencyPreparationState.Stamp(item.InstallRoot, item.Decision.LockHash);
                dependencyCache.Add(ToCacheEvidence(item, installRan: true));
                output.AppendLine(
                    $"# dependency-cache miss scope={DisplayScope(item.Scope.WorkingSubdir)} " +
                    $"reason={item.Decision.Reason} installRan=true lockHash={item.Decision.LockHash}");
            }
        }

        foreach (var group in GateFullSuiteSchedule.Groups(commands, parallelPhases, buildsOnly: !fullSuiteRules))
        {
            // Outside the full level only build phases take the host share;
            // lint and tests keep the processors they had.
            using var capacity = parallelPhases && sharding is not null
                && (fullSuiteRules || group[0].Kind == VerifyCommandKind.Build)
                ? await sharding.AcquireFullGateCapacity(ct).ConfigureAwait(false)
                : null;
            if (capacity?.Processors is { } granted)
                grantedProcessors = Math.Max(grantedProcessors ?? 0, granted);
            // AGT-5342: the share sets the lane count, at least three lanes
            // once each gets three processors. Remaining processors go beside
            // the longest lane. Shorter lanes start their next independent
            // command as soon as the preceding command settles.
            var concurrency = capacity?.Share?.Lanes ?? capacity?.Count ?? 1;
            var estimates = group.Select(Estimate).ToArray();
            var weights = estimates.Select(estimate => estimate.Seconds).ToArray();
            var lanes = GateFullSuiteSchedule.Lanes(weights, Math.Min(group.Count, concurrency));
            var allocations = capacity?.Share is { } share
                ? GateFullSuiteSchedule.Allocate(share.Processors,
                    lanes.Select(lane => lane.Sum(index => weights[index])).ToArray(), share.LaneMinimum)
                : null;
            var priorFindings = findings.Count > 0;
            var blocked = 0;
            var runs = await Task.WhenAll(lanes.Select((lane, index) => RunLaneAsync(lane, index, allocations?[index])))
                .ConfigureAwait(false);
            var timeline = runs.SelectMany(run => run).OrderBy(item => item.Index).ToArray();
            var steps = timeline.Select(item => item.Step).ToArray();
            if (fullSuiteRules && sharding?.Part is null && suiteHistory is not null)
            {
                var green = timeline
                    .Where(item => item.Step.FailureKind == BuildTestGateFailureKind.None && item.Step.Findings.Count == 0)
                    .Select(item => (Suite: SuiteFor(group[item.Index]), Seconds: (item.CompletedAt - item.StartedAt).TotalSeconds))
                    .Where(item => item.Suite is not null)
                    .GroupBy(item => item.Suite!.Id, StringComparer.Ordinal)
                    .ToDictionary(item => item.Key, item => item.Sum(run => run.Seconds), StringComparer.Ordinal);
                await _suiteDurations.RecordAsync(stageContext!.Project, green, ct).ConfigureAwait(false);
            }
            foreach (var step in steps)
            {
                if (step.Output.Length > 0)
                    foreach (var line in step.Output.Split('\n')) output.AppendLine(line.TrimEnd('\r'));
                evidence.AddRange(step.Processes);
                findings.AddRange(step.Findings);
                testShards.AddRange(step.TestShards);
                flakyQuarantined.AddRange(step.FlakyQuarantinedFailures);
                quarantined.AddRange(step.QuarantinedFailures);
                retryPerformed |= step.RetryPerformed;
                ranBackend |= step.RanBackendBuild;
                ranFrontend |= step.RanFrontendBuild;
            }
            // The plan and timeline follow the commands' own output so the
            // bounded output ring keeps them.
            if (group.Count > 1)
            {
                output.AppendLine($"# full-check plan: group={group[0].Stage?.ParallelGroup ?? "none"} " +
                    $"{capacity?.Share?.Describe() ?? $"lanes={lanes.Count} processors=n/a"} " +
                    $"modelled-ms={GateFullSuiteSchedule.ModelledMs(lanes, weights)}");
                foreach (var item in timeline.OrderBy(item => item.StartedAt))
                    output.AppendLine($"# full-check suite: {Label(group[item.Index])} lane={item.Lane + 1} " +
                        $"processors={item.Processors?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "n/a"} " +
                        $"estimate={estimates[item.Index].Seconds}s source={estimates[item.Index].Source} " +
                        $"start={item.StartedAt:HH:mm:ss} end={item.CompletedAt:HH:mm:ss} " +
                        $"durationMs={(long)(item.CompletedAt - item.StartedAt).TotalMilliseconds} " +
                        $"result={(item.Step.FailureKind == BuildTestGateFailureKind.None ? "passed" : item.Step.FailureKind.ToString())}");
                foreach (var index in Enumerable.Range(0, group.Count).Except(timeline.Select(item => item.Index)))
                    output.AppendLine($"# full-check suite: {Label(group[index])} not started after a red lane");
            }

            // All started commands are awaited and their evidence retained.
            // Preserve plan order when choosing the blocking result, giving
            // confirmed OOM evidence precedence over a sibling process error.
            var failed = steps.FirstOrDefault(step => step.TerminationSignal == GateEnvironmentKinds.OomKilled)
                ?? steps.FirstOrDefault(ConfirmedTargetedFailure)
                ?? steps.FirstOrDefault(step => step.FailureKind != BuildTestGateFailureKind.None);
            if (failed is not null)
            {
                sw.Stop();
                // Preserve the blocking command's red tail even if later
                // independent commands filled the shared ring.
                if (steps.Length > 1)
                    foreach (var line in failed.Output.Split('\n')) output.AppendLine(line.TrimEnd('\r'));
                return WithFailure(failed with
                {
                    DurationMs = (long)budget.Consumed(sw.Elapsed).TotalMilliseconds,
                    GrantedCores = grantedProcessors,
                    Output = output.Text,
                    Reason = QuarantineReason(failed.Reason, quarantined),
                    Processes = evidence,
                    Findings = findings,
                    TestShards = testShards,
                    FlakyQuarantinedFailures = flakyQuarantined,
                    QuarantinedFailures = quarantined,
                    RetryPerformed = retryPerformed,
                    RanBackendBuild = ranBackend,
                    RanFrontendBuild = ranFrontend,
                    DependencyCache = dependencyCache,
                    QuarantineIssues = quarantine.Issues,
                }, failed.FailureKind);
            }

            async Task<IReadOnlyList<ScheduledStep>> RunLaneAsync(
                IReadOnlyList<int> lane, int laneIndex, int? processorCount)
            {
                var results = new List<ScheduledStep>();
                foreach (var index in lane)
                {
                    if (Volatile.Read(ref blocked) != 0) break;
                    var startedAt = DateTimeOffset.UtcNow;
                    var step = await RunScheduledStepAsync(group[index], processorCount, priorFindings).ConfigureAwait(false);
                    results.Add(new(index, step, laneIndex, processorCount, startedAt, DateTimeOffset.UtcNow));
                    if (step.FailureKind != BuildTestGateFailureKind.None)
                        Interlocked.Exchange(ref blocked, 1);
                }
                return results;
            }
        }

        ProjectTestSuite? SuiteFor(VerifyCommand command) => shardSuites.FirstOrDefault(suite =>
            string.Equals(suite.Command.Trim(), command.Command.Trim(), StringComparison.Ordinal));

        // AGT-5342: the recorded median of a suite outranks its declared time.
        GateSuiteEstimate Estimate(VerifyCommand command)
        {
            var suite = SuiteFor(command);
            return GateFullSuiteSchedule.Estimate(suite?.ExpectedDurationSeconds,
                suite is not null && suiteHistory?.TryGetValue(suite.Id, out var recorded) == true ? recorded : null);
        }

        static string Label(VerifyCommand command) => command.Stage?.Id ?? command.Command;

        async Task<BuildTestGateResult> RunScheduledStepAsync(VerifyCommand command, int? processors, bool priorFindings)
        {
            var previous = ActiveProcessors.Value;
            ActiveProcessors.Value = processors;
            try
            {
                return await RunVerificationStepAsync(repositoryPath, command, mode, budget, sw,
                    projectPreparation, ct, sharding, shardSuites, quarantine, quarantineDay,
                    stageContext, priorFindings, compareFailedTests).ConfigureAwait(false);
            }
            finally
            {
                ActiveProcessors.Value = previous;
            }
        }

        sw.Stop();
        var passedReason = compareFailedTests
            ? "narrow baseline test comparison completed"
            : findings.Count == 0
                ? $"verify gate passed ({planSource})"
                : $"work-package gate passed with {findings.Count} separate non-blocking finding(s)";
        return new BuildTestGateResult(
            findings.Count == 0 ? BuildTestGateVerdict.Ok : BuildTestGateVerdict.Warn,
            0, (long)budget.Consumed(sw.Elapsed).TotalMilliseconds, output.Text,
            QuarantineReason(FlakyReason(passedReason, flakyQuarantined), quarantined),
            ranBackend, ranFrontend)
        {
            GrantedCores = grantedProcessors,
            Processes = evidence,
            Findings = findings,
            DependencyCache = dependencyCache,
            RetryPerformed = retryPerformed,
            FlakyQuarantinedFailures = flakyQuarantined,
            QuarantinedFailures = quarantined,
            QuarantineIssues = quarantine.Issues,
            TestShards = testShards,
        };
    }

    private async Task<BuildTestGateResult> RunVerificationStepAsync(
        string repositoryPath, VerifyCommand command, PostStepMode mode,
        GateContentionBudget budget, Stopwatch sw, ProjectPreparationResult? projectPreparation,
        CancellationToken ct, GateShardContext? sharding, IReadOnlyList<ProjectTestSuite> shardSuites,
        TestQuarantineReadResult quarantine, DateOnly quarantineDay, GateStageContext? stageContext,
        bool priorFindings, bool compareFailedTests = false)
    {
        var output = new RingOutput(MaxOutputLines);
        var evidence = new List<BuildTestGateProcessEvidence>();
        var findings = new List<BuildTestGateFinding>();
        var testShards = new List<GateShardSuiteEvidence>();
        var flakyQuarantined = new List<string>();
        var quarantined = new List<TestQuarantineHit>();
        var retryPerformed = false;
        var ranBackend = false;
        var ranFrontend = false;
        var workingDirectory = ResolveWorkingDirectory(repositoryPath, command);
        if (!Directory.Exists(workingDirectory))
        {
            return WithFailure(new BuildTestGateResult(
                BuildTestGateVerdict.Fail, null, (long)budget.Consumed(sw.Elapsed).TotalMilliseconds, output.Text,
                $"verify command directory is missing: {workingDirectory}", ranBackend, ranFrontend)
            {
                Processes = evidence,
            }, BuildTestGateFailureKind.MissingSource);
        }

        // AGT-3232: a declared suite that plans to several shards runs them
        // in parallel lanes. A secondary host part runs only builds and its
        // own shards; the primary part runs every other command.
        var shardPlan = sharding is null
            ? null
            : PlanShardedSuite(shardSuites, workingDirectory, command, sharding.Timings);
        if (sharding is { IsSecondary: true } && shardPlan is null && command.Kind != VerifyCommandKind.Build)
        {
            output.AppendLine($"# host part {sharding.Part}: {Describe(command)} runs on the primary gate host");
            return PassedStep();
        }

        if (command.Ecosystem == VerifyEcosystem.Node) ranFrontend = true;
        else ranBackend = true;
        output.AppendLine($"# working directory: {workingDirectory}");
        var guardStep = GuardFirstGatePlan.IsGuardStep(command);
        var backendGuardStep = command == IntegrationBackendGuardCheck.Command;
        if (guardStep) output.AppendLine("# guard-first step: architecture and guard tests before the full suite");

        BuildTestGateProcessEvidence process;
        BuildTestGateFailureKind? shardedKind = null;
        if (shardPlan is not null)
        {
            var sharded = await RunShardedSuiteAsync(
                shardPlan, command, workingDirectory, sharding!, budget, sw, output,
                projectPreparation, quarantine, quarantineDay, ct).ConfigureAwait(false);
            evidence.AddRange(sharded.Processes);
            testShards.Add(sharded.Evidence);
            flakyQuarantined.AddRange(sharded.FlakyTests);
            quarantined.AddRange(sharded.QuarantineHits);
            retryPerformed |= sharded.RetryPerformed;
            process = sharded.Verification;
            shardedKind = sharded.Kind;
        }
        else
        {
            process = await RunShellAsync(
                workingDirectory,
                command.Command,
                command.Shell,
                budget,
                sw.Elapsed,
                output,
                ct,
                phase: "verification",
                projectPreparation,
                verification: backendGuardStep ? IntegrationBackendGuardCheck.Bound(stageContext?.Plan) : command)
                .ConfigureAwait(false);
        }
        process = process with { CommandKind = command.Kind, CommandEcosystem = command.Ecosystem };
        evidence.Add(process);
        // A diagnostic comparison observes the named tests once. Completed
        // red tests are findings so other named test commands can still run.
        if (compareFailedTests && command.Kind == VerifyCommandKind.Test)
        {
            var testOutput = GateTestTiming.StripAnsi(process.StandardOutput + "\n" + process.StandardError);
            if (CompletedNormally(process) && process.ExitCode == 0 && FailedNames(process).Count == 0
                && !process.FailedTestsObserved
                && GateShardRunChecks.Abort(process.TestReport, testOutput) is null
                && (process.TestReport is { Counts.Failed: 0 }
                    || testOutput.Contains("Passed!", StringComparison.OrdinalIgnoreCase)
                    || testOutput.Contains("Test Run Successful", StringComparison.OrdinalIgnoreCase)
                    || testOutput.Contains("No test matches", StringComparison.OrdinalIgnoreCase)))
                return PassedStep();
            if (CompletedRed(process) && FailedNames(process).Count > 0)
            {
                findings.Add(new BuildTestGateFinding("diagnostic-baseline-test-failure", command.TestScope,
                    command.Command, "named baseline tests failed", process.ExitCode, LastEvidence(process)));
                return PassedStep();
            }
            return WithFailure(new BuildTestGateResult(BuildTestGateVerdict.Fail, process.ExitCode,
                (long)budget.Consumed(sw.Elapsed).TotalMilliseconds, output.Text, FailureReason(Describe(command), process), ranBackend, ranFrontend)
            {
                Processes = evidence,
            }, BuildTestGateFailureKind.Environment);
        }
        // A sharded step is settled by its shards; its synthetic exit code can be 0 for a crashed shard.
        if (shardedKind is { } settled
                ? settled != BuildTestGateFailureKind.None
                : process.OomKilled || process.ExitCode != 0 || process.TimedOut || process.Cancelled || process.LaunchError is not null)
        {
            var kind = shardedKind ?? ClassifyFailure(process);
            if (process.TimedOut && process.ShardHang is null && process.StageStall is null && priorFindings)
                kind = BuildTestGateFailureKind.Code;
            if (kind == BuildTestGateFailureKind.Code && !command.BlocksWorkPackage && !process.TimedOut)
            {
                findings.Add(new BuildTestGateFinding(
                    "out-of-work-package-test-failure",
                    command.TestScope,
                    command.Command,
                    $"{Describe(command)} failed outside the selected work package",
                    process.ExitCode,
                    LastEvidence(process)));
                output.AppendLine("# non-blocking finding: continuous test failure recorded separately");
                return PassedStep();
            }

            // AGT-W57 D4: failures of actively quarantined tests do not
            // block; they are recorded for the run and fleet reports. A
            // sharded step already settled quarantine and re-runs per shard.
            if (kind == BuildTestGateFailureKind.Code && command.Kind == VerifyCommandKind.Test && shardedKind is null
                && !backendGuardStep)
            {
                var partition = TestQuarantinePolicy.Partition(
                    GateFlakyRerunPolicy.ParseFailedTests($"{process.StandardOutput}\n{process.StandardError}"),
                    quarantine.Entries,
                    quarantineDay);
                quarantined.AddRange(partition.Ignored);
                foreach (var hit in partition.Ignored)
                {
                    output.AppendLine(
                        $"# test quarantine: {hit.Test} failed; quarantined by {hit.Card} until {hit.ExpiresOn:yyyy-MM-dd}, not blocking");
                }
                if (partition.AllQuarantined) return PassedStep();
            }

            // AGT-2853: one targeted re-run of exactly the failed tests, on
            // the same build, charged to the same gate-run budget. A green
            // re-run keeps the gate green and records the names as flaky; a
            // second red leaves the original verdict untouched.
            var rerun = backendGuardStep
                ? GateFlakyRerunDecision.No("fast integration scanner result is mandatory")
                : shardedKind is not null
                ? GateFlakyRerunDecision.No("per-shard")
                : GateFlakyRerunPolicy.Decide(
                    command.Kind,
                    kind,
                    command.Command,
                    $"{process.StandardOutput}\n{process.StandardError}",
                    budget.Remaining(sw.Elapsed));
            if (shardedKind is null)
                output.AppendLine(
                    $"# flaky re-run decision: {rerun.Reason} " +
                    $"failed={(rerun.FailedTests.Count == 0 ? "none" : string.Join(", ", rerun.FailedTests))}");
            if (rerun.ShouldRerun)
            {
                retryPerformed = true;
                var rerunElapsedBefore = sw.Elapsed;
                var rerunProcess = await RunShellAsync(
                    workingDirectory,
                    rerun.Command!,
                    command.Shell,
                    budget,
                    rerunElapsedBefore,
                    output,
                    ct,
                    phase: FlakyRerunPhase,
                    projectPreparation, verification: command)
                    .ConfigureAwait(false);
                evidence.Add(rerunProcess);
                if (rerunProcess.OomKilled)
                {
                    process = rerunProcess;
                    kind = BuildTestGateFailureKind.Environment;
                }
                else if (CompletedNormally(rerunProcess) && rerunProcess.ExitCode == 0)
                {
                    flakyQuarantined.AddRange(rerun.FailedTests);
                    output.AppendLine(
                        $"# {ReviewFlakyQuarantine.Classification}: the targeted re-run of " +
                        $"{string.Join(", ", rerun.FailedTests)} passed; recorded as flaky, gate not blocked");
                    return PassedStep();
                }
                if (!rerunProcess.OomKilled)
                    output.AppendLine("# the targeted re-run failed again; the original red is the verdict");
            }

            var verdict = kind == BuildTestGateFailureKind.Code && mode != PostStepMode.Fail
                ? BuildTestGateVerdict.Warn
                : BuildTestGateVerdict.Fail;
            var reason = FailureReason(Describe(command), process);
            // AGT-4020: only a failed guard test is a guard violation. A guard
            // step that timed out, ran out of the gate budget, crashed or
            // could not start found no violation; calling it one sent a fix
            // round after a host fault and hid the real cause on the card.
            var guardViolation = guardStep && kind == BuildTestGateFailureKind.Code
                && (process.FailedTestsObserved
                    || GateTestTiming.HasFailedTests(process.StandardOutput + "\n" + process.StandardError));
            if (guardStep)
                reason = guardViolation
                    ? $"guard violation, full suite not run: {reason}"
                    : $"guard step failed without a failing guard test ({GuardStepFailure(kind, process)}), full suite not run: {reason}";
            return WithFailure(new BuildTestGateResult(
                verdict, process.ExitCode, (long)budget.Consumed(sw.Elapsed).TotalMilliseconds, output.Text,
                reason, ranBackend, ranFrontend)
            {
                Processes = evidence,
                Findings = findings,
                TerminationSignal = process.TerminationSignal,
                ViolatedBudget = process.ViolatedBudget,
                RetryPerformed = retryPerformed,
                FlakyQuarantinedFailures = flakyQuarantined,
                QuarantinedFailures = quarantined,
                QuarantineIssues = quarantine.Issues,
                GuardViolation = guardViolation,
                FailedStepKind = command.Kind,
                TestShards = testShards,
            }, kind);
        }

        return PassedStep();

        BuildTestGateResult PassedStep() => new(BuildTestGateVerdict.Ok, 0,
            (long)budget.Consumed(sw.Elapsed).TotalMilliseconds, output.Text, "", ranBackend, ranFrontend)
        {
            Processes = evidence,
            Findings = findings,
            TestShards = testShards,
            FlakyQuarantinedFailures = flakyQuarantined,
            QuarantinedFailures = quarantined,
            RetryPerformed = retryPerformed,
        };
    }

    /// <summary>
    /// Names the quarantined failures in the one-line reason so an ignored
    /// failure is visible wherever the verdict is read.
    /// </summary>
    internal static string QuarantineReason(string reason, IReadOnlyList<TestQuarantineHit> quarantined)
        => quarantined.Count == 0
            ? reason
            : $"{reason}; test-quarantine: " +
              string.Join(", ", quarantined.Select(hit => $"{hit.Test} ({hit.Card}, until {hit.ExpiresOn:yyyy-MM-dd})")) +
              " failed and did not block";

    /// <summary>
    /// Names the quarantined tests in the gate's own one-line reason so the
    /// flake is visible wherever that reason is read, not only in the log body.
    /// </summary>
    internal static string FlakyReason(string reason, IReadOnlyList<string> flakyQuarantined)
        => flakyQuarantined.Count == 0
            ? reason
            : $"{reason}; {ReviewFlakyQuarantine.Classification}: " +
              $"{string.Join(", ", flakyQuarantined)} failed once and passed on the targeted re-run";

    private sealed record DependencyPreparationDecision(
        GateDependencyScope Scope,
        string InstallRoot,
        ReviewDependencyCacheEvidenceDto Decision);

    private static BuildTestGateDependencyCacheEvidence ToCacheEvidence(
        DependencyPreparationDecision item,
        bool installRan)
        => new(
            DisplayScope(item.Scope.WorkingSubdir),
            item.Decision.State,
            item.Decision.Reason,
            item.Decision.LockHash,
            item.Decision.Lockfiles,
            installRan);

    private static string DisplayScope(string workingSubdir)
        => string.IsNullOrWhiteSpace(workingSubdir) ? "." : workingSubdir;

    private static string CoverageReason(string reason, TestSelectionAudit audit)
    {
        var omitted = audit.OmittedTestCommands.Count;
        return $"{reason}; test-level={audit.Level}; selected={audit.SelectedCommands.Count}; "
               + SuiteSelectionEvidence.Summary(audit) + " " +
               (audit.FullSuiteRan
                   ? audit.Selector == "deterministic-map-full-fallback"
                       ? "full-suite=map-fallback-and-run"
                       : audit.FullSuiteRequired ? "full-suite=required-and-run" : "full-suite=run-conservatively"
                   : $"full-suite=not-run; omitted={omitted}");
    }

    private static TestSelectionAudit CompleteAudit(
        TestSelectionAudit audit,
        IReadOnlyList<VerifyCommand> commands,
        IReadOnlyList<BuildTestGateProcessEvidence> processes)
    {
        // Match command identities because guard-first execution inserts steps
        // ahead of the selected tests. A failure can stop before a selected
        // suite starts. An empty declared test inventory is complete
        // after the remaining verify commands finish successfully; the verdict
        // still guards that case at the pre-main boundary.
        var verificationProcesses = processes
            .Where(process => string.Equals(process.Phase, "verification", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        bool Attempted(VerifyCommand command) => verificationProcesses.Any(process =>
            process.Command == command.Command && process.LaunchError is null);
        var attempted = commands.Where(command => command.Kind == VerifyCommandKind.Test && Attempted(command))
            .Select(TestSelectionPlanner.Describe).ToArray();
        var allTestsAttempted = commands.Where(command => command.Kind == VerifyCommandKind.Test).All(Attempted);
        var notRun = commands.Where(command => command.Kind == VerifyCommandKind.Test && !Attempted(command))
            .Select(TestSelectionPlanner.Describe);
        return audit with
        {
            AttemptedTestCommands = attempted,
            AttemptedSuites = audit.SuiteCommands.Where(suite => attempted.Any(command =>
                command == suite.Value || command.EndsWith(": " + suite.Value, StringComparison.Ordinal)))
                .Select(suite => suite.Key).ToArray(),
            FullSuiteRan = audit.Level == TestExecutionLevels.Full && allTestsAttempted,
            OmittedTestCommands = audit.OmittedTestCommands
                .Concat(notRun)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList(),
        };
    }

    private static string LastEvidence(BuildTestGateProcessEvidence process)
    {
        var text = string.Join('\n', process.StandardOutput, process.StandardError);
        var lines = text.Replace("\r", string.Empty).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        return string.Join('\n', lines.TakeLast(40));
    }

    /// <summary>What stopped a guard step that reported no failing guard test (AGT-4020).</summary>
    internal static string GuardStepFailure(BuildTestGateFailureKind kind, BuildTestGateProcessEvidence process)
        => kind switch
        {
            BuildTestGateFailureKind.Timeout or BuildTestGateFailureKind.Environment when process.TimedOut
                => process.ViolatedBudget is { } budget ? $"timed out on the {budget.Name} budget" : "timed out",
            BuildTestGateFailureKind.Environment => "gate environment",
            BuildTestGateFailureKind.OutOfMemory => "out of memory",
            BuildTestGateFailureKind.ProcessLaunch => "the test process did not start",
            BuildTestGateFailureKind.Lock => "a build output lock",
            BuildTestGateFailureKind.DiskFull => "disk full",
            BuildTestGateFailureKind.Cancellation => "cancelled",
            _ => $"exit {process.ExitCode?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "n/a"} before any test failed",
        };

    private static string FailureReason(
        string commandDescription,
        BuildTestGateProcessEvidence process,
        string suffix = "")
    {
        if (process.OomKilled)
            return $"{GateEnvironmentKinds.OomReasonPrefix}{process.Phase} stage `{process.Command}`";
        if (process.AdmissionError is { } refusal) return $"{commandDescription}: {refusal}";
        if (process.ShardHang is { } hang)
            return hang.Summary();
        if (process.StageStall is { } stall)
            return stall.Summary();
        var excerpt = FailureOutputExcerpt(process);
        if (process.FailedTestsObserved && process.TimedOut) commandDescription += "; failed tests were observed before cutoff";
        if (process.ViolatedBudget is not null)
            return BudgetFailureReason(
                commandDescription + suffix,
                process.ViolatedBudget,
                excerpt);
        return $"{commandDescription} exit {process.ExitCode?.ToString() ?? "n/a"}{suffix}" +
               (string.IsNullOrWhiteSpace(excerpt) ? string.Empty : $"; output: {excerpt}");
    }

    private static BuildTestGateBudgetEvidence NewBudgetEvidence(
        string name,
        TimeSpan limit,
        TimeSpan consumed,
        string phase)
        => new(
            name,
            Math.Max(1, (long)Math.Round(limit.TotalMilliseconds)),
            Math.Max(0, (long)Math.Round(consumed.TotalMilliseconds)),
            phase);

    private static string BudgetFailureReason(
        string operation,
        BuildTestGateBudgetEvidence? budget,
        string? detail = null)
    {
        var prefix = budget is null
            ? $"{operation} failed"
            : $"{operation} violated {budget.Name} budget " +
              $"(limit={budget.LimitMs}ms, consumed={budget.ConsumedMs}ms, phase={budget.Phase})";
        if (string.IsNullOrWhiteSpace(detail)) return prefix;
        var normalized = Whitespace.Replace(detail, " ").Trim();
        if (normalized.Length > 900) normalized = "..." + normalized[^900..];
        return $"{prefix}; evidence: {normalized}";
    }

    /// <summary>
    /// Returns a single-line, bounded stdout/stderr excerpt suitable for the
    /// durable gate reason stored in <c>pipeline-execution.json</c>. The detailed
    /// streams remain available in process evidence and the gate log.
    /// </summary>
    internal static string FailureOutputExcerpt(BuildTestGateProcessEvidence process)
    {
        var parts = new List<string>();
        // Prefer a compiler or MSBuild diagnostic to a generic tool error.
        // Search only the beginning and end of each stream, and bound each
        // regex input so malformed or very large output cannot stall the gate.
        string? diagnostic = null;
        string? plainError = null;
        foreach (var stream in new[] { process.StandardError, process.StandardOutput })
        {
            const int windowChars = 64 * 1024;
            Scan(stream[..Math.Min(stream.Length, windowChars)], skipFirstLine: false);
            if (stream.Length > windowChars)
                Scan(stream[^windowChars..], skipFirstLine: true);
        }
        var error = diagnostic ?? plainError;
        if (error is not null)
            parts.Add("error: " + (error.Length <= 900 ? error : error[..897] + "..."));
        Append("stderr", process.StandardError);
        Append("stdout", process.StandardOutput);
        Append("launch", process.LaunchError);
        var excerpt = string.Join(" | ", parts);
        return excerpt.Length <= MaxFailureExcerptChars
            ? excerpt
            : excerpt[..(MaxFailureExcerptChars - 3)].TrimEnd() + "...";

        void Append(string label, string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            var normalized = Whitespace.Replace(value, " ").Trim();
            const int perStreamLimit = 900;
            if (normalized.Length > perStreamLimit)
                normalized = "..." + normalized[^perStreamLimit..];
            parts.Add($"{label}: {normalized}");
        }

        void Scan(string window, bool skipFirstLine)
        {
            using var reader = new StringReader(window);
            if (skipFirstLine) reader.ReadLine();
            while (reader.ReadLine() is { } line)
            {
                line = line.TrimEnd('\r');
                if (line.Length > 2048) line = line[..2048];
                try
                {
                    if (diagnostic is null && BuildDiagnostic.IsMatch(line))
                        diagnostic = Whitespace.Replace(line, " ").Trim();
                    else if (plainError is null && PlainErrorLine.IsMatch(line))
                        plainError = Whitespace.Replace(line, " ").Trim();
                }
                catch (RegexMatchTimeoutException ex)
                {
                    // The stream tail still appears in the ordinary excerpt.
                    SilentCatch.Note(ex, "BuildTestGateRunner: build diagnostic match");
                }
                if (diagnostic is not null) return;
            }
        }
    }

    /// <summary>
    /// The budget for WAITING in the machine-gate queue for the one running gate
    /// ahead to finish. The machine lock is held for a gate's entire build+test run
    /// (15-25 min in production), so a queued card must be willing to wait roughly
    /// one full run - NOT the short infra-op SLA. Budgeting the queue wait against
    /// the infra SLA made every card queued behind a running gate escalate as
    /// "Timeout persisted" after 120 s (AGT-2182, 21.07.). An explicit
    /// <paramref name="configured"/> value wins; otherwise derive run-timeout plus
    /// infra-timeout so one full run ahead is tolerated.
    /// </summary>
    internal static TimeSpan ResolveQueueWaitTimeout(
        TimeSpan? configured,
        TimeSpan runTimeout,
        TimeSpan infrastructureTimeout)
    {
        if (configured is { } value && value > TimeSpan.Zero)
            return value;
        var run = runTimeout > TimeSpan.Zero ? runTimeout : TimeSpan.Zero;
        var infra = infrastructureTimeout > TimeSpan.Zero ? infrastructureTimeout : TimeSpan.Zero;
        var derived = run + infra;
        return derived > TimeSpan.Zero ? derived : TimeSpan.FromMinutes(2);
    }

    internal static string WarmWorkspacePath(string repositoryPath)
        => Path.Combine(ReviewWorkspaceRoot, "integration-" + Convert.ToHexStringLower(
            SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(repositoryPath)))));

    private async Task<WorkspacePreparation> PrepareExactWorkspaceAsync(
        string repositoryPath,
        string? expectedSha,
        string? subjectRef,
        string gateRunId,
        TimeSpan infrastructureTimeout,
        CancellationToken ct,
        IReadOnlyList<string>? sourcePaths = null, bool warm = false)
    {
        if (!Directory.Exists(repositoryPath))
            return WorkspacePreparation.Failed(BuildTestGateFailureKind.MissingSource,
                $"repository not found: {repositoryPath}");
        if (string.IsNullOrWhiteSpace(expectedSha) || !SafeSha.IsMatch(expectedSha))
            return WorkspacePreparation.Failed(BuildTestGateFailureKind.MissingSource,
                "exact review subject SHA is missing or invalid");

        var stopwatch = Stopwatch.StartNew();
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(ct);
        bounded.CancelAfter(infrastructureTimeout);
        try
        {
            Directory.CreateDirectory(ReviewWorkspaceRoot);
            // The fetch and `worktree add` below write the shared ref store; a
            // ref lock left by a dead git process would fail every gate
            // (AGT-3000). The project checkout's own index is not ours to clear.
            await _staleLocks.EnsureWritableAsync(repositoryPath, GitLockSurface.SharedRefs, bounded.Token)
                .ConfigureAwait(false);
            var selfHealed = false;
            var available = await RunGitAsync(
                repositoryPath, ["cat-file", "-e", expectedSha + "^{commit}"],
                Remaining(infrastructureTimeout, stopwatch.Elapsed), bounded.Token)
                .ConfigureAwait(false);
            if (available.ExitCode != 0)
            {
                var fetchTargets = SubjectFetchTargets(expectedSha, subjectRef);
                var fetchTarget = fetchTargets[0];
                var fetch = await RunGitAsync(
                    repositoryPath, ["fetch", "--no-tags", "origin", fetchTarget!],
                    Remaining(infrastructureTimeout, stopwatch.Elapsed), bounded.Token)
                    .ConfigureAwait(false);
                available = await RunGitAsync(
                    repositoryPath, ["cat-file", "-e", expectedSha + "^{commit}"],
                    Remaining(infrastructureTimeout, stopwatch.Elapsed), bounded.Token)
                    .ConfigureAwait(false);
                if (available.ExitCode != 0)
                {
                    // A named subject can disappear after the result envelope is
                    // accepted. Ask origin for the immutable object id as the
                    // only fallback. Never mirror every origin branch into the
                    // Task Server checkout: result and quarantine namespaces can
                    // contain thousands of refs and are indexed by attempt
                    // authority already.
                    var shaFetch = fetchTargets.Count == 1
                        ? fetch
                        : await RunGitAsync(
                            repositoryPath,
                            ["fetch", "--no-tags", "origin", fetchTargets[1]],
                            Remaining(infrastructureTimeout, stopwatch.Elapsed),
                            bounded.Token).ConfigureAwait(false);
                    available = await RunGitAsync(
                        repositoryPath, ["cat-file", "-e", expectedSha + "^{commit}"],
                        Remaining(infrastructureTimeout, stopwatch.Elapsed), bounded.Token)
                        .ConfigureAwait(false);
                    if (available.ExitCode != 0)
                    {
                        var fetchEvidence =
                            $"targeted fetch:\n{fetch.StandardOutput}\n{fetch.StandardError}\n" +
                            $"immutable SHA fetch:\n{shaFetch.StandardOutput}\n{shaFetch.StandardError}\n" +
                            $"subject probe:\n{available.StandardOutput}\n{available.StandardError}";
                        return WorkspacePreparation.Failed(
                            ClassifyInfrastructureOrMissing(fetchEvidence),
                            "exact review subject could not be fetched",
                            fetchEvidence,
                            FirstInfrastructureBudget(
                                infrastructureTimeout,
                                stopwatch.Elapsed,
                                "materialization",
                                fetch,
                                shaFetch,
                                available));
                    }

                    selfHealed = true;
                    _logger.LogInformation(
                        "build_test_gate_subject_self_healed repository={Repository} expected_sha={ExpectedSha} self_healed={SelfHealed}",
                        repositoryPath, expectedSha, true);
                }
            }

            var workspace = Path.Combine(ReviewWorkspaceRoot, warm ? Path.GetFileName(WarmWorkspacePath(repositoryPath)) : gateRunId);
            if (warm && sourcePaths is { Count: > 0 })
                return WorkspacePreparation.Failed(BuildTestGateFailureKind.MissingSource, "Warm integration requires a complete tree.");
            var existingWarm = warm && Directory.Exists(workspace);
            if (existingWarm)
                await _staleLocks.EnsureWritableAsync(workspace, GitLockSurface.All, bounded.Token).ConfigureAwait(false);
            if (warm && !existingWarm)
                await RunGitAsync(repositoryPath, ["worktree", "prune"],
                    Remaining(infrastructureTimeout, stopwatch.Elapsed), bounded.Token).ConfigureAwait(false);
            if (sourcePaths is { Count: > 0 } && (sourcePaths.Count > 32
                || sourcePaths.Any(path => string.IsNullOrWhiteSpace(path)
                    || Path.IsPathRooted(path)
                    || path.Split('/', '\\').Any(part => part is ".." or "." or ""))))
                return WorkspacePreparation.Failed(BuildTestGateFailureKind.MissingSource,
                    "gate source paths are invalid");
            var add = await RunGitAsync(
                existingWarm ? workspace : repositoryPath, existingWarm
                    ? ["reset", "--hard", expectedSha]
                    : sourcePaths is { Count: > 0 }
                    ? ["worktree", "add", "--no-checkout", "--detach", workspace, expectedSha]
                    : ["worktree", "add", "--detach", workspace, expectedSha],
                Remaining(infrastructureTimeout, stopwatch.Elapsed), bounded.Token)
                .ConfigureAwait(false);
            if (add.ExitCode != 0)
            {
                var addEvidence = add.StandardOutput + "\n" + add.StandardError;
                return WorkspacePreparation.Failed(
                    ClassifyInfrastructureOrMissing(addEvidence),
                    "exact review workspace could not be created",
                    addEvidence,
                    FirstInfrastructureBudget(
                        infrastructureTimeout,
                        stopwatch.Elapsed,
                        "materialization",
                        add));
            }

            if (sourcePaths is { Count: > 0 })
            {
                var sparse = await RunGitAsync(workspace,
                    ["sparse-checkout", "set", "--cone", "--", .. sourcePaths],
                    Remaining(infrastructureTimeout, stopwatch.Elapsed), bounded.Token).ConfigureAwait(false);
                if (sparse.ExitCode != 0)
                {
                    await RunGitAsync(repositoryPath, ["worktree", "remove", "--force", workspace],
                        Remaining(infrastructureTimeout, stopwatch.Elapsed), bounded.Token).ConfigureAwait(false);
                    return WorkspacePreparation.Failed(BuildTestGateFailureKind.MissingSource,
                        "gate sparse checkout could not be created", sparse.StandardError);
                }
            }

            if (warm)
            {
                var clean = await RunGitAsync(workspace, ["clean", "-fd"],
                    Remaining(infrastructureTimeout, stopwatch.Elapsed), bounded.Token).ConfigureAwait(false);
                if (clean.ExitCode != 0) return WorkspacePreparation.Failed(
                    BuildTestGateFailureKind.Environment, "Warm integration workspace could not be cleaned", clean.StandardError);
                Directory.SetLastWriteTimeUtc(workspace, DateTime.UtcNow);
            }
            await EnsureGateWorkspaceWritableAsync(workspace, bounded.Token).ConfigureAwait(false);
            var lease = new ExactWorkspaceLease(repositoryPath, workspace, "missing", _logger, _staleLocks)
                { ReusedWarmWorkspace = existingWarm };
            string? testedSha;
            try
            {
                testedSha = await ReadHeadShaAsync(
                        workspace,
                        Remaining(infrastructureTimeout, stopwatch.Elapsed),
                        bounded.Token)
                    .ConfigureAwait(false);
                lease.SetTestedSha(testedSha ?? "missing");
            }
            catch
            {
                await lease.RemoveBestEffortAsync(infrastructureTimeout).ConfigureAwait(false);
                throw;
            }
            if (!string.Equals(expectedSha, testedSha, StringComparison.OrdinalIgnoreCase))
            {
                await lease.RemoveBestEffortAsync(infrastructureTimeout).ConfigureAwait(false);
                return WorkspacePreparation.Failed(BuildTestGateFailureKind.MissingSource,
                    $"exact review subject mismatch: expected {expectedSha}, tested {testedSha ?? "missing"}");
            }

            _logger.LogInformation(
                "build_test_gate_workspace_ready repository={Repository} expected_sha={ExpectedSha} tested_sha={TestedSha} workspace={Workspace} self_healed={SelfHealed}",
                repositoryPath, expectedSha, testedSha, workspace, selfHealed);
            return WorkspacePreparation.Ready(lease, selfHealed);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            stopwatch.Stop();
            var budget = NewBudgetEvidence(
                "workspace-materialization",
                infrastructureTimeout,
                stopwatch.Elapsed,
                "materialization");
            return WorkspacePreparation.Failed(BuildTestGateFailureKind.Timeout,
                BudgetFailureReason("exact review subject materialization", budget),
                violatedBudget: budget);
        }
    }

    internal Task<GitLockGuardResult> EnsureGateWorkspaceWritableAsync(string workspacePath, CancellationToken ct)
        => _staleLocks.EnsureWritableAsync(workspacePath, GitLockSurface.All, ct);

    internal static IReadOnlyList<string> SubjectFetchTargets(string expectedSha, string? subjectRef)
    {
        var targets = new List<string>(2);
        if (!string.IsNullOrWhiteSpace(subjectRef)) targets.Add(subjectRef.Trim());
        if (targets.Count == 0 || !string.Equals(targets[0], expectedSha, StringComparison.OrdinalIgnoreCase))
            targets.Add(expectedSha);
        return targets;
    }

    private static BuildTestGateBudgetEvidence? FirstInfrastructureBudget(
        TimeSpan limit,
        TimeSpan consumed,
        string phase,
        params GitCommandResult[] commands)
        => commands.Any(command => command.FailureKind == GitProcessFailureKind.TimedOut)
            ? NewBudgetEvidence($"workspace-{phase}", limit, consumed, phase)
            : null;

    private static BuildTestGateFailureKind ClassifyInfrastructureOrMissing(string evidence)
    {
        var classified = ClassifyFailure(evidence);
        return classified == BuildTestGateFailureKind.None
            ? BuildTestGateFailureKind.MissingSource
            : classified;
    }

    private static async Task<string?> ReadHeadShaAsync(
        string path,
        TimeSpan timeout,
        CancellationToken ct)
    {
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(ct);
        bounded.CancelAfter(timeout);
        var result = await RunGitAsync(path, ["rev-parse", "HEAD"], timeout, bounded.Token)
            .ConfigureAwait(false);
        return result.ExitCode == 0 ? result.StandardOutput.Trim() : null;
    }

    internal static async Task<GitCommandResult> RunGitAsync(
        string workingDirectory,
        IReadOnlyList<string> args,
        TimeSpan timeout,
        CancellationToken ct)
    {
        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        var result = await GitProcessBoundary.RunAsync(
            psi,
            stdin: null,
            timeout,
            ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return new GitCommandResult(
            result.ExitCode,
            result.StandardOutput,
            result.StandardError,
            result.FailureKind);
    }

    internal static bool IsBareRepository(string directory)
        => AgentStudio.Git.HostGitProcessHardening.IsBareRepository(directory);

    internal sealed record GitCommandResult(
        int? ExitCode,
        string StandardOutput,
        string StandardError,
        GitProcessFailureKind FailureKind);

    private sealed record WorkspacePreparation(
        ExactWorkspaceLease? Lease,
        BuildTestGateFailureKind FailureKind,
        string Reason,
        string Output,
        bool SelfHealed,
        BuildTestGateBudgetEvidence? ViolatedBudget)
    {
        public static WorkspacePreparation Ready(ExactWorkspaceLease lease, bool selfHealed)
            => new(lease, BuildTestGateFailureKind.None, string.Empty, string.Empty, selfHealed, null);

        public static WorkspacePreparation Failed(
            BuildTestGateFailureKind kind,
            string reason,
            string output = "",
            BuildTestGateBudgetEvidence? violatedBudget = null)
            => new(null, kind, reason, output, false, violatedBudget);
    }

    private sealed record WorkspaceCleanupError(
        BuildTestGateFailureKind FailureKind,
        string Evidence,
        BuildTestGateBudgetEvidence? ViolatedBudget);

    private sealed class ExactWorkspaceLease
    {
        private readonly string _repositoryPath;
        private readonly ILogger _logger;
        private readonly GitStaleLockGuard _staleLocks;
        private bool _removed;
        public bool KeepWarm { get; set; }
        public bool ReusedWarmWorkspace { get; init; }

        public ExactWorkspaceLease(string repositoryPath, string path, string testedSha, ILogger logger,
            GitStaleLockGuard staleLocks)
        {
            _repositoryPath = repositoryPath;
            Path = path;
            TestedSha = testedSha;
            _logger = logger;
            _staleLocks = staleLocks;
        }

        public string Path { get; }
        public string TestedSha { get; private set; }

        public void SetTestedSha(string testedSha)
            => TestedSha = testedSha;

        public async Task<WorkspaceCleanupError?> RemoveAsync(TimeSpan timeout, CancellationToken ct)
        {
            if (_removed || KeepWarm) return null;
            var stopwatch = Stopwatch.StartNew();
            using var bounded = CancellationTokenSource.CreateLinkedTokenSource(ct);
            bounded.CancelAfter(timeout);
            var evidence = new StringBuilder();
            try
            {
                for (var attempt = 1; attempt <= 3; attempt++)
                {
                    await _staleLocks.EnsureWritableAsync(Path, GitLockSurface.All, bounded.Token)
                        .ConfigureAwait(false);
                    var remove = await RunGitAsync(
                        _repositoryPath,
                        ["worktree", "remove", "--force", Path],
                        Remaining(timeout, stopwatch.Elapsed),
                        bounded.Token)
                        .ConfigureAwait(false);
                    if (remove.ExitCode == 0)
                    {
                        _removed = true;
                        return null;
                    }
                    evidence.AppendLine($"cleanup attempt {attempt}: {remove.StandardOutput} {remove.StandardError}".Trim());
                    if (remove.FailureKind == GitProcessFailureKind.TimedOut)
                    {
                        stopwatch.Stop();
                        var budget = NewBudgetEvidence(
                            "workspace-cleanup", timeout, stopwatch.Elapsed, "cleanup");
                        return new WorkspaceCleanupError(
                            BuildTestGateFailureKind.Timeout,
                            evidence.ToString().Trim(),
                            budget);
                    }

                    if (attempt < 3)
                        await Task.Delay(TimeSpan.FromMilliseconds(100 * attempt), bounded.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                stopwatch.Stop();
                var budget = NewBudgetEvidence(
                    "workspace-cleanup", timeout, stopwatch.Elapsed, "cleanup");
                return new WorkspaceCleanupError(
                    BuildTestGateFailureKind.Timeout,
                    evidence.Append("cleanup infrastructure SLA expired").ToString(),
                    budget);
            }
            return new WorkspaceCleanupError(
                ClassifyInfrastructureOrMissing(evidence.ToString()),
                evidence.ToString().Trim(),
                null);
        }

        public async Task RemoveBestEffortAsync(TimeSpan timeout)
        {
            try
            {
                var error = await RemoveAsync(timeout, CancellationToken.None).ConfigureAwait(false);
                if (error is not null)
                {
                    _logger.LogWarning(
                        "BuildTestGateRunner: exact workspace cleanup failed for {Workspace}: {Error}",
                        Path, error.Evidence);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex,
                    "BuildTestGateRunner: exact workspace cleanup threw for {Workspace}", Path);
            }
        }
    }

    private Task<BuildTestGateProcessEvidence> RunShellAsync(
        string workingDirectory,
        string command,
        VerifyCommandShell shell,
        GateContentionBudget budget,
        TimeSpan elapsedBefore,
        RingOutput output,
        CancellationToken ct,
        string phase,
        ProjectPreparationResult? projectPreparation,
        GateShardHangWatch? shardWatch = null,
        VerifyCommand? verification = null,
        bool stageMeasurement = false)
    {
        var executableCommand = command;
        string? reportDirectory = null;
        string? reportPrefix = null;
        if (GateFlakyRerunPolicy.IsTargetableDotNetTest(command))
        {
            // Use the existing OS temp folder with a unique prefix. This avoids
            // creating and structurally deleting a directory from the pipeline
            // feature while still isolating parallel gate reports.
            reportDirectory = Path.GetTempPath();
            reportPrefix = "agentstudio-gate-" + Guid.NewGuid().ToString("N");
            executableCommand += $" --logger \"trx;LogFilePrefix={reportPrefix}\" --logger \"console;verbosity=normal\" --results-directory \"{reportDirectory.Replace('\\', '/')}\"";
            if (shardWatch is not null)
            {
                // VSTest records the running test sequence before its per-test
                // hang timeout ends the host. Our silence watchdog is the backstop.
                var blameMs = Math.Max(1, (long)(shardWatch.IdleBound.TotalMilliseconds * 0.9));
                executableCommand += $" --blame-hang-timeout {blameMs}ms --blame-hang-dump-type none";
            }
        }
        if (budget.Stages?.CaptureFullCheck == true && FullCheckReport.IsFrontend(command))
        {
            reportDirectory = Path.GetTempPath();
            reportPrefix = "agentstudio-vitest-" + Guid.NewGuid().ToString("N");
        }
        // Windows: cmd.exe /c cannot carry the composed command intact (the
        // backslash-escaped inner quotes of the appended `--logger "trx;..."`
        // and `--logger "console;verbosity=normal"` arguments reach dotnet as
        // literal characters and MSBuild fails with MSB4177/MSB1006, AGT-2912),
        // so platform commands run through Git Bash there, exactly like
        // explicit build-profile commands already do.
        var (fileName, args) = GateShellInvocation.Build(
            executableCommand, shell, OperatingSystem.IsWindows(),
            BashExecutable.Path, File.Exists(BashExecutable.Path));
        return RunProcessAsync(
            workingDirectory, command, fileName, args,
            budget, elapsedBefore, output, ct, phase, projectPreparation, reportDirectory, reportPrefix, shardWatch, verification,
            stageMeasurement);
    }

    private async Task<BuildTestGateProcessEvidence> RunProcessAsync(
        string workingDirectory,
        string command,
        string fileName,
        IReadOnlyList<string> args,
        GateContentionBudget budget,
        TimeSpan elapsedBefore,
        RingOutput output,
        CancellationToken ct,
        string phase,
        ProjectPreparationResult? projectPreparation,
        string? reportDirectory,
        string? reportPrefix,
        GateShardHangWatch? shardWatch,
        VerifyCommand? verification,
        bool stageMeasurement)
    {
        // AGT-5317: the run deadline names the running stage and the finished ones.
        var deadline = GateRunDeadline.Current;
        deadline?.StageStarted(command);
        var evidence = await RunProcessCoreAsync(workingDirectory, command, fileName, args, budget, elapsedBefore,
            output, ct, phase, projectPreparation, reportDirectory, reportPrefix, shardWatch, verification,
            stageMeasurement).ConfigureAwait(false);
        deadline?.StageEnded(evidence);
        return evidence;
    }

    private async Task<BuildTestGateProcessEvidence> RunProcessCoreAsync(
        string workingDirectory,
        string command,
        string fileName,
        IReadOnlyList<string> args,
        GateContentionBudget budget,
        TimeSpan elapsedBefore,
        RingOutput output,
        CancellationToken ct,
        string phase,
        ProjectPreparationResult? projectPreparation,
        string? reportDirectory,
        string? reportPrefix,
        GateShardHangWatch? shardWatch,
        VerifyCommand? verification,
        bool stageMeasurement)
    {
        var startedAt = DateTimeOffset.UtcNow;
        var context = budget.Stages;
        var hostMemory = context?.Memory;
        var admission = GateHostMemory.Request.Resolve(context?.Plan, verification, command, stageMeasurement);
        var stage = admission.Stage;
        var resourcesDeclaration = stage?.Resources;
        var stageId = stage?.Id ?? GateStageContext.LegacyStageId(
            verification is null ? phase : $"{verification.Kind}:{verification.WorkingSubdir}",
            verification?.Command ?? command);
        var stageLimit = stage?.TimeoutSeconds is { } seconds ? TimeSpan.FromSeconds(seconds) : (TimeSpan?)null;
        var declared = ProjectExecutionStagePolicy.MergeEnvironment(
            context?.Plan.Environment ?? TestEnvelope.EmptyEnvironment, stage);
        using var envelope = new TestCommandEnvelope(declared, output.AppendLine,
            ActiveTestWorkspace.Value?.Home, ActiveTestWorkspace.Value?.Temp,
            processorCount: ActiveProcessors.Value, processorLimit: ActiveProcessors.Value);
        var launch = envelope.Launch(fileName, args);
        var psi = new ProcessStartInfo
        {
            FileName = launch.FileName,
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in launch.Arguments) psi.ArgumentList.Add(arg);
        psi.Environment.Clear();
        foreach (var (name, value) in envelope.Environment) psi.Environment[name] = value;
        if (reportPrefix is not null && FullCheckReport.IsFrontend(command))
            psi.Environment[FullCheckReport.FrontendVariable] = Path.Combine(reportDirectory!, reportPrefix + ".json");
        var npmCache = ActiveNpmCachePath;
        psi.Environment["NPM_CONFIG_CACHE"] = npmCache;
        if (GateArtifactOutput.Current is { } artifactDirectory)
            psi.Environment["AGENTSTUDIO_GATE_ARTIFACT_DIR"] = artifactDirectory;
        // AGT-2820: gate builds are one-shot. A reused MSBuild node outlives the
        // gate that started it, is reparented to init when the backend or the
        // worker goes away, and accumulates - 26 such nodes held 2963 MB on one
        // host, the oldest idle for eight days.
        psi.Environment["MSBUILDDISABLENODEREUSE"] = "1";
        // AGT-5317: every process of this stage, also one that left its process
        // tree, carries the stage mark, so the stage end can find and end it.
        var stageMark = GateStageProcessSweep.NewMark();
        psi.Environment[GateStageProcessSweep.Variable] = stageMark;
        if (ActiveProcessors.Value is { } processors && !psi.Environment.ContainsKey("GOMAXPROCS"))
            psi.Environment["GOMAXPROCS"] = processors.ToString(System.Globalization.CultureInfo.InvariantCulture);
        // Repository preparation restored this gate's dependencies into its own
        // per-run cache folders. A verify command that does not see them resolves
        // against a package folder the restore never wrote to and fails with
        // NETSDK1064 on `--no-restore` (TE-52), so the preparation binding is the
        // last layer and overrides the gate's own dependency cache.
        PreparationCacheEnvironment.Apply(psi, projectPreparation);
        // The Studio backend starts the gate, so the child inherits the Studio's
        // own listener configuration. A verify command that boots an ASP.NET Core
        // host then reads the Studio's URL as its own and fails on a machine that
        // runs the Studio while passing everywhere else (AGT-2840). Nothing a gate
        // command does needs an inherited listener, so the boundary is unconditional
        // and runs after every layer that builds this environment.
        HostListenerEnvironment.RemoveFrom(psi.Environment);
        var queueClock = Stopwatch.StartNew();
        var admissionBudget = budget.Remaining(elapsedBefore);
        GateHostMemory.CapacityException? refusal = null;
        using var memory = await AcquireMemoryAsync().ConfigureAwait(false);
        queueClock.Stop();
        elapsedBefore += queueClock.Elapsed;
        var remainingAtLaunch = budget.Remaining(elapsedBefore);
        GateStageEvidence Receipt(GateStageOutcome outcome, long durationMs = 0, long? peak = null,
            string? peakMemoryMeasure = null)
            => new(context?.Project ?? "", context?.Plan.Revision, stageId, Environment.MachineName,
                memory?.Source ?? (hostMemory is null ? "ungated" : admission.Source),
                stage is null ? null : context?.Plan.Source, memory?.RequestedBytes ?? refusal?.RequestedBytes ?? resourcesDeclaration?.MemoryBytes, memory?.ReservedBytes,
                resourcesDeclaration?.MaxPerHost, resourcesDeclaration?.MeasurementGroup,
                hostMemory is null ? 0 : queueClock.ElapsedMilliseconds, durationMs, peak,
                (long)Math.Max(0, Math.Min(stageLimit?.TotalMilliseconds ?? double.MaxValue, remainingAtLaunch.TotalMilliseconds)),
                (long)budget.Limit.TotalMilliseconds, outcome)
            {
                CapacityBytes = refusal?.CapacityBytes,
                PeakMemoryMeasure = peakMemoryMeasure,
            };

        if (queueClock.ElapsedMilliseconds >= 250)
            output.AppendLine($"# host stage admission waited {queueClock.ElapsedMilliseconds}ms");
        if (ct.IsCancellationRequested || refusal is not null || remainingAtLaunch <= TimeSpan.Zero
            || hostMemory is not null && memory is null)
        {
            var cancelled = ct.IsCancellationRequested;
            var expired = !cancelled && refusal is null;
            return NewProcessEvidence(startedAt, command, fileName, args, workingDirectory, phase) with
            {
                CompletedAtUtc = DateTimeOffset.UtcNow,
                Stage = Receipt(cancelled ? GateStageOutcome.Cancelled
                    : expired ? GateStageOutcome.AdmissionTimedOut : GateStageOutcome.CapacityRefused),
                AdmissionError = refusal?.Message,
                TimedOut = expired,
                Cancelled = cancelled,
                TerminationSignal = cancelled ? "cancellation" : expired ? "timeout" : null,
                ViolatedBudget = expired ? NewBudgetEvidence("gate-run", budget.Limit, budget.Consumed(elapsedBefore), phase) : null,
            };
        }

        async Task<GateHostMemory.Lease?> AcquireMemoryAsync()
        {
            if (hostMemory is null || admissionBudget <= TimeSpan.Zero) return null;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(admissionBudget);
            try
            {
                return await hostMemory.AcquireAsync(context!.Project, stageId,
                    stage is null ? null : context.Plan.MeasurementRevision(stage),
                    admission.Resources, deadline.Token, trackStage: stage is not null,
                    sharedDefault: admission.SharedDefault, invocation: admission.Invocation,
                    processorCount: ActiveProcessors.Value, logger: _logger).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested)
            {
                return null;
            }
            catch (GateHostMemory.CapacityException exception)
            {
                refusal = exception;
                return null;
            }
        }

        var probeClock = Stopwatch.StartNew();
        using (var probeDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            probeDeadline.CancelAfter(remainingAtLaunch);
            try { await envelope.ProbeSdkAsync(workingDirectory, probeDeadline.Token); }
            catch (OperationCanceledException exception) when (probeDeadline.IsCancellationRequested)
            {
                SilentCatch.Note(exception, "Gate SDK probe reached its deadline.");
            }
        }
        elapsedBefore += probeClock.Elapsed;
        remainingAtLaunch = budget.Remaining(elapsedBefore);
        if (ct.IsCancellationRequested || remainingAtLaunch <= TimeSpan.Zero)
        {
            var cancelled = ct.IsCancellationRequested;
            return NewProcessEvidence(startedAt, command, fileName, args, workingDirectory, phase) with
            {
                CompletedAtUtc = DateTimeOffset.UtcNow,
                Stage = Receipt(cancelled ? GateStageOutcome.Cancelled : GateStageOutcome.ExecutionTimedOut),
                TimedOut = !cancelled,
                Cancelled = cancelled,
                TerminationSignal = cancelled ? "cancellation" : "timeout",
                ViolatedBudget = cancelled ? null : NewBudgetEvidence("gate-run", budget.Limit, budget.Consumed(elapsedBefore), phase),
            };
        }

        startedAt = DateTimeOffset.UtcNow;
        var oomBaseline = hostMemory?.ReadOomKills();
        output.AppendLine($"> {fileName} {string.Join(' ', args)}");
        Process? process;
        GitProcessSpan? gitSpan = null;
        try
        {
            Directory.CreateDirectory(npmCache);
            gitSpan = GitProcessBoundary.BeginIfGit(psi);
            process = StartStage(psi);
        }
        catch (Exception ex)
        {
            gitSpan?.Dispose();
            _logger.LogWarning(ex, "BuildTestGateRunner: Process.Start failed for {FileName}", fileName);
            output.AppendLine(ex.Message);
            return NewProcessEvidence(startedAt, command, fileName, args, workingDirectory, phase) with
            {
                CompletedAtUtc = DateTimeOffset.UtcNow,
                LaunchError = ex.Message,
                Stage = Receipt(GateStageOutcome.LaunchFailed),
            };
        }
        using var gitProcessScope = gitSpan;
        if (process is null)
        {
            const string error = "Process.Start returned null";
            output.AppendLine(error);
            return NewProcessEvidence(startedAt, command, fileName, args, workingDirectory, phase) with
            {
                CompletedAtUtc = DateTimeOffset.UtcNow,
                LaunchError = error,
                Stage = Receipt(GateStageOutcome.LaunchFailed),
            };
        }

        using (process)
        using (var bounded = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            var timings = new GateTestTiming();
            using var resources = _resourceFactory(process.Id);
            var processClock = Stopwatch.StartNew();
            var stallWatch = new GateStageStallWatch(GateStageProgress.Label(command),
                StageStallWindowForTesting ?? GateStageStallWatch.DefaultWindow);
            GateStageProgress.Started(command);
            var stdoutCapture = new StageOutputCapture();
            var stderrCapture = new StageOutputCapture();
            var stdoutTask = ReadTestOutputAsync(process.StandardOutput, stdoutCapture, timings, shardWatch, stallWatch);
            var stderrTask = ReadTestOutputAsync(process.StandardError, stderrCapture, timings, shardWatch, stallWatch);
            var measurement = resources.Sample();
            stallWatch.Check(measurement);
            var timedOut = false;
            var cancelled = false;
            var oomKilled = false;
            var stageExpired = false;
            GateShardHangEvidence? shardHang = null;
            GateStageStallEvidence? stageStall = null;
            try
            {
                var exit = process.WaitForExitAsync(bounded.Token);
                var resourcePoll = shardWatch is null
                    ? TimeSpan.FromSeconds(memory is not null && (reportPrefix is not null
                        || stage?.Resources?.MeasuredFloorBytes is not null) ? 1 : 5)
                    : ShardCompletedGraceForTesting is null ? TimeSpan.FromSeconds(1)
                    : TimeSpan.FromMilliseconds(250);
                // AGT-4696: sample often enough that the stall watch sees its window.
                if (stallWatch.Window < resourcePoll * 4) resourcePoll = stallWatch.Window / 4;
                var oomPoll = hostMemory?.CanWatchOom == true ? TimeSpan.FromMilliseconds(250) : resourcePoll;
                var lastSample = processClock.Elapsed;
                while (!exit.IsCompleted)
                {
                    if (oomBaseline is { Length: > 0 } && hostMemory!.OomKillSince(oomBaseline))
                    {
                        oomKilled = true;
                        bounded.Cancel();
                        break;
                    }
                    if (shardWatch?.Check(reportDirectory, reportPrefix) is { } hang)
                    {
                        shardHang = hang;
                        bounded.Cancel();
                        break;
                    }
                    // AGT-4696: a stage without output or CPU progress is killed
                    // as an environment failure long before the run budget ends.
                    if (stallWatch.Check(measurement) is { } stall)
                    {
                        stageStall = stall;
                        bounded.Cancel();
                        break;
                    }
                    var remaining = budget.Remaining(elapsedBefore + processClock.Elapsed);
                    if (stageLimit is { } limit && limit - processClock.Elapsed <= remaining)
                    {
                        remaining = limit - processClock.Elapsed;
                        if (remaining <= TimeSpan.Zero)
                        {
                            stageExpired = true;
                            bounded.Cancel();
                            break;
                        }
                    }
                    if (remaining <= TimeSpan.Zero)
                    {
                        measurement = resources.Sample();
                        if (phase != "preparation" && budget.TryExtend(measurement, timings.Failed))
                        {
                            output.AppendLine($"# contention budget extended once: {budget.Extension}");
                            continue;
                        }
                        bounded.Cancel();
                        break;
                    }
                    using var sampleWait = CancellationTokenSource.CreateLinkedTokenSource(bounded.Token);
                    var delay = Task.Delay(remaining < oomPoll ? remaining : oomPoll, sampleWait.Token);
                    await Task.WhenAny(exit, delay).ConfigureAwait(false);
                    await sampleWait.CancelAsync().ConfigureAwait(false);
                    if (processClock.Elapsed - lastSample >= resourcePoll)
                    {
                        measurement = resources.Sample();
                        lastSample = processClock.Elapsed;
                    }
                    bounded.Token.ThrowIfCancellationRequested();
                }
                await exit.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                cancelled = !oomKilled && ct.IsCancellationRequested;
                timedOut = !oomKilled && !cancelled;
                if (!oomKilled) measurement = resources.Sample();
                try { process.Kill(entireProcessTree: true); }
                catch (Exception ex) { SilentCatch.Note(ex, "BuildTestGateRunner: process tree kill"); }
                // A descendant that left the tree (setsid, double fork) is not
                // in the kill above; the stage mark still finds it.
                var escaped = GateStageProcessSweep.Kill(stageMark);
                if (escaped.Count > 0)
                    output.AppendLine($"# ended {escaped.Count} stage process(es) outside the process tree: {string.Join(",", escaped)}");
                try { await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false); }
                catch (Exception ex) { SilentCatch.Note(ex, "BuildTestGateRunner: process exit after kill"); }
            }

            if (!timedOut && !cancelled && process.ExitCode != 0 && oomBaseline is { Length: > 0 })
                oomKilled |= hostMemory!.OomKillSince(oomBaseline);
            gitSpan?.Complete(process.ExitCode, timedOut);
            // AGT-5317: a process that outlived the stage and still holds its
            // output pipe never lets the readers finish. End it by the stage
            // mark, and stop waiting for the pipe after a bounded grace.
            var drained = Task.WhenAll(stdoutTask, stderrTask);
            var drainGrace = PipeDrainGrace;
            if (await Task.WhenAny(drained, Task.Delay(drainGrace, CancellationToken.None)).ConfigureAwait(false) != drained)
            {
                var holders = GateStageProcessSweep.Kill(stageMark);
                output.AppendLine($"# stage output stayed open after the stage ended; ended {holders.Count} process(es) holding it: {string.Join(",", holders)}");
                await Task.WhenAny(drained, Task.Delay(drainGrace, CancellationToken.None)).ConfigureAwait(false);
            }
            var stdout = stdoutTask.IsCompletedSuccessfully ? stdoutTask.Result : stdoutCapture.Close();
            var stderr = stderrTask.IsCompletedSuccessfully ? stderrTask.Result : stderrCapture.Close();
            if (!oomKilled && shardHang is null && shardWatch is not null
                && (stdout.Contains("specified inactivity time", StringComparison.OrdinalIgnoreCase)
                    || stderr.Contains("specified inactivity time", StringComparison.OrdinalIgnoreCase)))
                shardHang = shardWatch.BlameExit();
            if (shardHang is not null
                && GateShardHangWatch.BlameSequenceNames(stdout + "\n" + stderr, reportDirectory) is { Count: > 0 } names)
                shardHang = shardHang with { Tests = names };
            measurement = resources.Sample();
            if (memory is not null && !oomKilled && !timedOut && !cancelled && process.ExitCode == 0)
                await memory.RecordPeakAsync(measurement.PeakProcessTreeRssBytes, ct).ConfigureAwait(false);
            FullCheckReport? caseReport = null;
            if (reportDirectory is not null && reportPrefix is not null)
            {
                var suite = FullCheckReport.SuiteFor(command) ?? stageId;
                if (FullCheckReport.IsFrontend(command))
                    caseReport = FullCheckReport.Collect(suite, reportDirectory, reportPrefix, true);
                else
                    caseReport = timings.CollectReports(reportDirectory, reportPrefix,
                        context?.CaptureFullCheck == true ? suite : null);
            }
            if (timings.Failed) budget.FailedTestsObserved = true;
            output.AppendBlock("stdout", stdout);
            output.AppendBlock("stderr", stderr);
            var completedAt = DateTimeOffset.UtcNow;
            BuildTestGateBudgetEvidence? violatedBudget = null;
            if (timedOut)
            {
                var consumed = shardHang is not null ? TimeSpan.FromMilliseconds(shardHang.StallMs)
                    : stageStall is not null ? TimeSpan.FromMilliseconds(stageStall.StalledMs)
                    : stageExpired ? processClock.Elapsed : elapsedBefore + processClock.Elapsed;
                violatedBudget = shardHang is not null
                    ? NewBudgetEvidence("test-shard-hang",
                        shardHang.Kind == "completed report but host still alive"
                            ? shardWatch!.CompletedGrace : shardWatch!.IdleBound, consumed, phase)
                    : stageStall is not null
                    ? NewBudgetEvidence(GateStageStallEvidence.Reason, stallWatch.Window, consumed, phase)
                    : stageExpired ? NewBudgetEvidence("stage", stageLimit!.Value, consumed, phase)
                    : NewBudgetEvidence("gate-run", budget.Limit, budget.Consumed(consumed), phase);
                output.AppendLine(
                    $"{fileName} violated {violatedBudget.Name} budget " +
                    $"limit={violatedBudget.LimitMs}ms consumed={violatedBudget.ConsumedMs}ms phase={phase}");
            }
            if (shardHang is not null)
                output.AppendLine("# " + shardHang.Summary());
            if (stageStall is not null)
                output.AppendLine("# " + stageStall.Summary());
            if (cancelled) output.AppendLine($"{fileName} was cancelled");
            int? exitCode = process.HasExited ? process.ExitCode : null;
            var signal = oomKilled ? GateEnvironmentKinds.OomKilled : ResolveTerminationSignal(exitCode, timedOut, cancelled);
            if (oomKilled) output.AppendLine($"# {GateEnvironmentKinds.OomKilled}: {phase} stage `{command}`");
            return NewProcessEvidence(startedAt, command, fileName, args, workingDirectory, phase) with
            {
                Envelope = envelope.Fingerprint(declared, command),
                CompletedAtUtc = completedAt,
                ExitCode = exitCode,
                TerminationSignal = signal,
                TimedOut = timedOut,
                Cancelled = cancelled,
                StandardOutput = stdout,
                StandardError = stderr,
                ViolatedBudget = violatedBudget,
                Resources = measurement,
                Stage = Receipt(oomKilled ? GateStageOutcome.OomKilled : cancelled ? GateStageOutcome.Cancelled
                    : timedOut ? GateStageOutcome.ExecutionTimedOut : exitCode == 0 ? GateStageOutcome.Passed : GateStageOutcome.Failed,
                    processClock.ElapsedMilliseconds,
                    measurement.PeakProcessTreeRssBytes > 0 ? measurement.PeakProcessTreeRssBytes : null,
                    measurement.PeakMemoryMeasure),
                BudgetExtension = budget.Extension,
                OriginalBudgetMs = (long)budget.OriginalLimit.TotalMilliseconds,
                FailedTestsObserved = timings.Failed,
                SlowTests = timings.Slowest,
                CaseReport = caseReport,
                TestReport = timings.Report,
                FailureMessages = timings.FailureDetails,
                ShardHang = shardHang,
                StageStall = stageStall,
            };
        }
    }

    private static async Task<string> ReadTestOutputAsync(StreamReader reader, StageOutputCapture capture,
        GateTestTiming timings, GateShardHangWatch? shardWatch = null, GateStageStallWatch? stallWatch = null)
    {
        while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
        {
            if (!capture.Append(line)) break;
            timings.Observe(line);
            shardWatch?.Observe(line);
            stallWatch?.Observe(line);
        }
        return capture.Close();
    }

    /// <summary>AGT-5317: wait for a stage's output pipes after the stage process ended.</summary>
    private static readonly TimeSpan PipeDrainGrace = TimeSpan.FromSeconds(10);

    /// <summary>
    /// The text one output pipe delivered. Closing it returns the text read so
    /// far; a reader that is still blocked on a held pipe adds nothing after that.
    /// </summary>
    private sealed class StageOutputCapture
    {
        private readonly StringBuilder _text = new();
        private string? _closed;

        internal bool Append(string line)
        {
            lock (_text)
            {
                if (_closed is not null) return false;
                _text.AppendLine(line);
                return true;
            }
        }

        internal string Close()
        {
            lock (_text) return _closed ??= _text.ToString();
        }
    }

    private static BuildTestGateProcessEvidence NewProcessEvidence(
        DateTimeOffset startedAt,
        string command,
        string fileName,
        IReadOnlyList<string> args,
        string workingDirectory,
        string phase)
        => new()
        {
            Phase = phase,
            Command = command,
            FileName = fileName,
            Arguments = args.ToArray(),
            WorkingDirectory = workingDirectory,
            StartedAtUtc = startedAt,
            CompletedAtUtc = startedAt,
        };

    private static string? ResolveTerminationSignal(int? exitCode, bool timedOut, bool cancelled)
    {
        if (timedOut) return "timeout";
        if (cancelled) return "cancellation";
        if (OperatingSystem.IsWindows() || exitCode is null || exitCode < 128) return null;
        return exitCode switch
        {
            137 => "SIGKILL",
            143 => "SIGTERM",
            _ => "signal-" + (exitCode - 128),
        };
    }

    internal static BuildTestGateFailureKind ClassifyFailure(BuildTestGateProcessEvidence process)
    {
        if (process.AdmissionError is not null) return BuildTestGateFailureKind.StageCapacity;
        if (process.OomKilled) return BuildTestGateFailureKind.Environment;
        // AGT-4696: a stalled stage never becomes a code verdict, red tests before the stall included.
        if (process.StageStall is not null) return BuildTestGateFailureKind.Environment;
        var evidence = process.StandardError + "\n" + process.StandardOutput;
        if (evidence.Contains("test envelope attach failed", StringComparison.Ordinal)) return BuildTestGateFailureKind.Environment;
        if (TestEnvelope.CanaryFailed(process.TestReport?.FailedTests
                ?? GateFlakyRerunPolicy.ParseFailedTests(evidence)))
            return BuildTestGateFailureKind.Environment;
        if (process.ShardHang is not null) return BuildTestGateFailureKind.Environment;
        if (ContainsAny(evidence, "no space left on device", "out of diskspace", "disk full"))
            return BuildTestGateFailureKind.DiskFull;
        if (process.FailedTestsObserved || GateTestTiming.HasFailedTests(process.StandardOutput + "\n" + process.StandardError))
            return BuildTestGateFailureKind.Code;
        if (process.LaunchError is not null) return BuildTestGateFailureKind.ProcessLaunch;
        if (process.Cancelled) return BuildTestGateFailureKind.Cancellation;
        if (process.TimedOut) return process.ViolatedBudget?.Name == "gate-run"
            ? BuildTestGateFailureKind.Environment
            : BuildTestGateFailureKind.Timeout;
        if (process.ExitCode == 137 || string.Equals(process.TerminationSignal, "SIGKILL", StringComparison.Ordinal))
            return BuildTestGateFailureKind.OutOfMemory;
        if (IsComposedLoggerArgumentFailure(process, evidence))
            return BuildTestGateFailureKind.Environment;
        var classified = ClassifyFailure(evidence);
        if (classified == BuildTestGateFailureKind.None)
            return BuildTestGateFailureKind.Code;
        // A verify command that ran to completion and returned an exit code was NOT
        // prevented from running by the host: whatever lock / OOM / timeout string it
        // printed is its own reported result - e.g. a test that logs an
        // IOException "... because it is being used by another process" on its temp
        // DB files (AGT-2110, 21.07.). Treating such a DETERMINISTIC test failure as
        // review infrastructure poisoned the environmental-retry budget: the same
        // 15-25 min build+test was re-run twice more, each time holding the machine
        // gate and starving every queued card, before escalating "Lock persisted".
        // Only a genuine MSBuild build-output lock (MSB3026/MSB3027) is a real,
        // retryable host fault; every other string from a completed process is a
        // code/test defect that must flow through the normal reissue path instead.
        // A genuine toolchain/bundler startup crash is one exemption:
        // it is an unambiguous signature that the process never reached test
        // discovery, so it cannot be a completed process reporting its own
        // product result the way a logged lock string can (CAC-18). The other is
        // a missing NuGet package inside this gate's private preparation-cache
        // run directory: that path is executor-owned and cannot be changed by
        // the delivery, so the torn-cache signature is equally narrow.
        if (CompletedNormally(process)
            && !IsGenuineBuildOutputLock(evidence)
            && classified is not (BuildTestGateFailureKind.Environment or BuildTestGateFailureKind.DiskFull))
            return BuildTestGateFailureKind.Code;
        return classified;
    }

    private static bool CompletedNormally(BuildTestGateProcessEvidence process)
        => process.LaunchError is null
           && !process.OomKilled
           && !process.TimedOut
           && !process.Cancelled
           && process.ExitCode is not null
           && process.ExitCode != 137;

    private static bool IsGenuineBuildOutputLock(string evidence)
        => evidence.Contains("MSB3026", StringComparison.OrdinalIgnoreCase)
           || evidence.Contains("MSB3027", StringComparison.OrdinalIgnoreCase);

    private static bool IsComposedLoggerArgumentFailure(BuildTestGateProcessEvidence process, string evidence)
        => GateFlakyRerunPolicy.IsTargetableDotNetTest(process.Command)
           && process.Arguments.Any(arg => arg.Contains("console;verbosity=normal", StringComparison.OrdinalIgnoreCase))
           && (evidence.Contains("MSB1006", StringComparison.OrdinalIgnoreCase)
               || evidence.Contains("MSB4177", StringComparison.OrdinalIgnoreCase))
           && (evidence.Contains("console%3bverbosity", StringComparison.OrdinalIgnoreCase)
               || evidence.Contains("console;verbosity", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Narrow, high-confidence signatures of a bundler/toolchain crash that
    /// happened before any test could run, e.g. vite's case-insensitive-FS probe
    /// throwing while loading its config or Angular requiring a missing relative
    /// worker from a corrupted or torn node_modules tree (CAC-18, WEB-19). Kept
    /// deliberately specific: a broad heuristic here would
    /// repeat the AGT-2110 mistake of misclassifying genuine product failures.
    /// </summary>
    internal static bool IsGenuineToolchainStartupCrash(string evidence)
        => evidence.Contains("testCaseInsensitiveFS", StringComparison.OrdinalIgnoreCase)
           || evidence.Contains("vite/dist/node/chunks/config.js", StringComparison.OrdinalIgnoreCase)
           || MissingRelativeModuleFromNodeModules.IsMatch(evidence)
           || (evidence.Contains("javascript-transformer-worker", StringComparison.OrdinalIgnoreCase)
               && evidence.Contains("node_modules/@angular/build", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// A high-confidence torn NuGet cache signature. The path must point into
    /// this gate's own <c>agentstudio-preparation-cache/.runs/&lt;run&gt;/nuget</c>
    /// directory; the same NuGet diagnostic for any repository or host path is
    /// deliberately not exempted from the completed-process Code rule.
    /// </summary>
    internal static bool IsPreparationCacheNuGetFailure(string? evidence)
    {
        var value = evidence ?? string.Empty;
        var cachePath = PreparationRunNuGetPath.Match(value);
        if (!cachePath.Success) return false;
        var nu1101 = value.IndexOf("NU1101", StringComparison.OrdinalIgnoreCase);
        if (nu1101 >= 0 && Math.Abs(cachePath.Index - nu1101) <= 8_192) return true;

        var missing = value.LastIndexOf(
            "Could not find file",
            cachePath.Index,
            StringComparison.OrdinalIgnoreCase);
        if (missing < 0 || cachePath.Index - missing > 8_192) return false;
        var package = value.IndexOf(".nupkg", cachePath.Index, StringComparison.OrdinalIgnoreCase);
        return package >= cachePath.Index && package - cachePath.Index <= 8_192;
    }

    internal static BuildTestGateFailureKind ClassifyFailure(string? text)
    {
        var value = text ?? string.Empty;
        if (ContainsAny(value, "no space left on device", "out of diskspace", "disk full"))
            return BuildTestGateFailureKind.DiskFull;
        if (IsPreparationCacheNuGetFailure(value))
            return BuildTestGateFailureKind.Environment;
        if (IsGenuineToolchainStartupCrash(value))
            return BuildTestGateFailureKind.Environment;
        if (ContainsAny(value,
                "being used by another process", "file is locked", "cannot access the file",
                "resource temporarily unavailable", "sharing violation", "MSB3026", "MSB3027"))
            return BuildTestGateFailureKind.Lock;
        if (ContainsAny(value,
                "out of memory", "outofmemoryexception", "cannot allocate memory", "heap limit"))
            return BuildTestGateFailureKind.OutOfMemory;
        if (ContainsAny(value,
                "timed out after", "deadline exceeded", "operation exceeded its time limit"))
            return BuildTestGateFailureKind.Timeout;
        if (ContainsAny(value,
                "process.start failed", "process.start returned null", "failed to start process",
                "executable file not found"))
            return BuildTestGateFailureKind.ProcessLaunch;
        if (ContainsAny(value, "operation was cancelled", "operation was canceled", "operationcanceledexception"))
            return BuildTestGateFailureKind.Cancellation;
        if (ContainsAny(value,
                "repository not found", "missing source", "bad object", "not a git repository",
                "unknown revision", "not a valid object name", "couldn't find remote ref"))
            return BuildTestGateFailureKind.MissingSource;
        if (ContainsAny(value, "review model", "model not found", "invalid model", "no parseable verdict"))
            return BuildTestGateFailureKind.ReviewModel;
        return BuildTestGateFailureKind.None;
    }

    private static bool ContainsAny(string value, params string[] needles)
        => needles.Any(needle => value.Contains(needle, StringComparison.OrdinalIgnoreCase));

    internal static string Fingerprint(BuildTestGateFailureKind kind, string evidence)
    {
        var normalized = VolatileNumber.Replace(
            VolatileHex.Replace(evidence.ToLowerInvariant(), "<sha>"), "<n>");
        normalized = Whitespace.Replace(normalized, " ").Trim();
        if (normalized.Length > 8_192) normalized = normalized[^8_192..];
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)))
            .ToLowerInvariant()[..16];
        return $"{kind.ToString().ToLowerInvariant()}:{hash}";
    }

    private static BuildTestGateResult Skipped(string reason)
        => new(BuildTestGateVerdict.Skipped, null, 0, string.Empty, reason, false, false);

    private static BuildTestGateResult NotApplicable(string reason)
        => new(BuildTestGateVerdict.NotApplicable, null, 0, string.Empty, reason, false, false);

    private static BuildTestGateResult InfrastructureFailure(
        BuildTestGateFailureKind kind,
        string reason,
        string output,
        BuildTestGateBudgetEvidence? violatedBudget = null)
    {
        var honestReason = violatedBudget is null
            || reason.Contains($"{violatedBudget.Name} budget", StringComparison.OrdinalIgnoreCase)
                ? reason
                : BudgetFailureReason(reason, violatedBudget, output);
        return WithFailure(new BuildTestGateResult(
            BuildTestGateVerdict.Fail, null, 0, output, honestReason, false, false)
        {
            ViolatedBudget = violatedBudget,
        }, kind);
    }

    internal static string DependencyCacheDecisionSummary(
        BuildTestGateDependencyCacheDecision? decision)
    {
        if (decision is null) return "not-used";
        return $"repository={decision.RepositoryKey} " +
               $"restored={(decision.Restored ? "yes" : "no")} " +
               $"ageSeconds={decision.AgeSeconds?.ToString() ?? "n/a"} " +
               $"sizeBytes={decision.SizeBytes} " +
               $"evicted={(decision.Evicted ? "yes" : "no")} " +
               $"evictionReason={decision.EvictionReason ?? "n/a"} " +
               $"rerunFromScratch={(decision.ReranFromScratch ? "yes" : "no")} " +
               $"savedVerified={(decision.SavedVerified ? "yes" : "no")}";
    }

    private static string AppendOutput(string current, string? addition)
    {
        if (string.IsNullOrWhiteSpace(addition)) return current;
        if (string.IsNullOrWhiteSpace(current)) return addition.Trim();
        return current.TrimEnd() + Environment.NewLine + addition.Trim();
    }

    private static BuildTestGateResult WithFailure(
        BuildTestGateResult result,
        BuildTestGateFailureKind kind)
    {
        var processEvidence = string.Join("\n", result.Processes.Select(p =>
            $"{p.Command}\nexit={p.ExitCode}\nsignal={p.TerminationSignal}\nlaunch={p.LaunchError}" +
            $"\nbudget={p.ViolatedBudget?.Name}\n{p.StandardOutput}\n{p.StandardError}"));
        return result with
        {
            FailureKind = kind,
            FailureFingerprint = Fingerprint(kind, result.Reason + "\n" + result.Output + "\n" + processEvidence),
            TerminationSignal = result.TerminationSignal
                ?? (result.ExitCode is null ? kind.ToString().ToLowerInvariant() : null),
        };
    }

    internal static bool ShouldRunForChange(VerifyCommand command, IReadOnlyList<string>? changedFiles)
    {
        if (changedFiles is null) return true;
        // Test selection has already applied the configured folder map. A second
        // package-prefix filter would silently discard cross-package tests.
        if (command.Kind == VerifyCommandKind.Test) return true;
        if (command.Ecosystem != VerifyEcosystem.Node || string.IsNullOrEmpty(command.WorkingSubdir))
            return true;
        var prefix = command.WorkingSubdir.Replace('\\', '/').TrimEnd('/') + "/";
        return changedFiles.Any(file =>
            file.Replace('\\', '/').StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
    }

    private static string Describe(VerifyCommand command)
    {
        var location = string.IsNullOrEmpty(command.WorkingSubdir) ? string.Empty : $" ({command.WorkingSubdir})";
        return $"`{command.Command}`{location}";
    }

    internal static string ResolveWorkingDirectory(string repositoryPath, VerifyCommand command)
        => ResolveWorkingDirectory(repositoryPath, command.WorkingSubdir);

    internal static string ResolveWorkingDirectory(string repositoryPath, string workingSubdir)
    {
        var repositoryRoot = Path.GetFullPath(repositoryPath);
        return string.IsNullOrEmpty(workingSubdir)
            ? repositoryRoot
            : Path.GetFullPath(Path.Combine(repositoryRoot, workingSubdir));
    }

    // Retained as a diagnostic compatibility helper. Admission itself is now
    // machine-wide, but callers can still compare linked checkout identities.
    internal static string ResolveAdmissionKey(string repositoryPath)
    {
        var canonical = Path.TrimEndingDirectorySeparator(Path.GetFullPath(repositoryPath));
        var commonGitDirectory = ReadOnlyGitRefFingerprint.ResolveCommonDirectory(canonical);
        return commonGitDirectory is null
            ? canonical
            : Path.TrimEndingDirectorySeparator(Path.GetFullPath(commonGitDirectory));
    }

    internal static bool HasCodeDiff(IReadOnlyList<string> changedFiles)
        => changedFiles.Any(IsCodePath);

    private static bool IsCodePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var normalized = path.Replace('\\', '/');
        if (normalized.StartsWith(".orchestrator/", StringComparison.OrdinalIgnoreCase)) return false;
        if (normalized.StartsWith("docs/", StringComparison.OrdinalIgnoreCase)) return false;
        if (normalized.EndsWith(".md", StringComparison.OrdinalIgnoreCase)) return false;
        if (normalized.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)) return false;
        if (normalized.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) return false;
        if (normalized.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase)) return false;
        if (normalized.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase)) return false;
        if (normalized.EndsWith(".gif", StringComparison.OrdinalIgnoreCase)) return false;
        var extension = Path.GetExtension(normalized);
        return CodeExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase);
    }

    /// <param name="allowExhausted">
    /// AGT-2853: the flaky re-run decision must be able to see a spent budget as
    /// spent. Every other caller starts a process and keeps the 1 ms floor, so a
    /// zero budget still produces a real timeout rather than an argument error.
    /// </param>
    private static TimeSpan Remaining(TimeSpan timeout, TimeSpan elapsed, bool allowExhausted = false)
    {
        var remaining = timeout - elapsed;
        if (remaining > TimeSpan.Zero) return remaining;
        return allowExhausted ? TimeSpan.Zero : TimeSpan.FromMilliseconds(1);
    }

    private sealed class RingOutput
    {
        private readonly int _capacity;
        private readonly Queue<string> _lines = new();
        private readonly object _lock = new();

        public RingOutput(int capacity) => _capacity = capacity;

        public string Text
        {
            get
            {
                lock (_lock) return string.Join(Environment.NewLine, _lines);
            }
        }

        public void AppendBlock(string stream, string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            using var reader = new StringReader(text);
            while (reader.ReadLine() is { } line) AppendLine($"[{stream}] {line}");
        }

        public void AppendLine(string? line)
        {
            if (line is null) return;
            lock (_lock)
            {
                _lines.Enqueue(line);
                while (_lines.Count > _capacity) _lines.Dequeue();
            }
        }
    }
}
