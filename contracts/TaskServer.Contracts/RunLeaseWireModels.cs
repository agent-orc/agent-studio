using System.Text.Json.Serialization;

namespace AgentStudio.TaskServer.Contracts.RunnerWire;

/// <summary>
/// Wire contracts for the fenced Runner ↔ Task Server run lease
/// (<c>/api/runner/lease</c>; parallel-task-execution.md §8.2C; ADR-0060). A
/// runner leases a task before it spawns a CLI, heartbeats while it works, and
/// releases when done. The server is the lease authority: on acquire it mints a
/// <see cref="RunLeaseInfoDto.LeaseId"/> and a monotonic
/// <see cref="RunLeaseInfoDto.FencingToken"/> per task, and every heartbeat /
/// release / state-affecting write must present the current token and a stale token
/// (after a TTL takeover raised the fence) is rejected. This is the productive
/// successor to the disk-backed <c>.pickup-lock.json</c> lease (ADR-0044), which
/// remains the same-machine pickup guard until the runner split cuts over.
///
/// <para>
/// The owner identity (runner id/name, host, pid, backend) travels in the request
/// because a remote runner's pid is meaningless to the server — the lease's TTL
/// plus fencing token, not the pid, decide takeover and staleness.
/// </para>
/// </summary>
public sealed record RunLeaseAcquireRequest(
    string TaskKey,
    string RunnerId,
    string RunnerName,
    string Hostname,
    int Pid,
    string BackendName,
    int? RequestedTtlSeconds = null,
    string? RepositoryId = null,
    string? SourceRunAttemptId = null,
    string? IdempotencyKey = null,
    string? LeaseInstanceId = null)
{
    /// <summary>Authenticated task API client identity when acquisition came through a daemon claim.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ClientId { get; init; }
    /// <summary>SHA-256 version of the authored brief captured when this attempt was claimed.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BriefVersion { get; init; }
    /// <summary>
    /// AGT-5481: the sign-in pool of the run's host that this run occupies, for
    /// example <c>codex</c>, or <see cref="FederatedSignInPool"/> for a run that
    /// uses no sign-in of the host. The claim count of free sign-ins reads it.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SignInPool { get; init; }

    public const string FederatedSignInPool = "federated";
}

/// <summary>
/// AGT-5481: a started run whose agent process has no provider sign-in yet.
/// <paramref name="Reason"/> is one of <see cref="RunCapacityWaitReasons"/>.
/// </summary>
public sealed record RunCapacityWaitDto(string Reason, DateTime SinceUtc);

/// <summary>Reasons and the ending of a wait for a provider sign-in on the runner host.</summary>
public static class RunCapacityWaitReasons
{
    public const string CodexSignInBusy = "codex-sign-in-busy";
    public const string CodexSignInRequired = "codex-sign-in-required";
    public const string ClaudeParallelCap = "claude-parallel-cap";

    /// <summary>Release outcome of a run that waited the full limit before its first agent process.</summary>
    public const string Expired = "provider-capacity-wait-expired";

    /// <summary>Longest time a run may hold its slot before its first agent process starts.</summary>
    public static readonly TimeSpan MaximumWait = TimeSpan.FromMinutes(10);
}

/// <summary>Heartbeat: extends the lease only when lease id + fencing token + runner still match the current holder.</summary>
public sealed record RunLeaseHeartbeatRequest(
    string TaskKey,
    string LeaseId,
    long FencingToken,
    string RunnerId,
    int? RequestedTtlSeconds = null,
    string? AttemptId = null,
    long? AuthorityEpoch = null,
    string? IdempotencyKey = null,
    string? StartedPromptSha256 = null,
    bool Finalizing = false,
    RunnerProcessInventory? Inventory = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? CodingBaseCommit = null,
    // AGT-5481: set while the worker waits for a provider sign-in. A heartbeat
    // without it ends the wait on the card.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    RunCapacityWaitDto? CapacityWait = null);

/// <summary>
/// Release: drops the lease only for the matching current holder; the fencing
/// token keeps climbing for the next acquire.
///
/// <para>
/// AGT-2870: a release whose <see cref="Outcome"/> reports a lost detached
/// worker also names the salvage the runner published for that exact attempt
/// and the worker's last diagnostic line. That pair is what lets the server open
/// the automatic continuation round instead of returning the card to Ready with
/// no context.
/// </para>
///
/// <para>
/// A release after an exhausted lease deadline (the host was down) names the
/// salvage as well. The server then only records it for the next run's prompt.
/// <see cref="SalvageChangedFiles"/> counts the files that differ from the
/// integration branch; null from an older runner or when it could not be read.
/// </para>
/// </summary>
public sealed record RunLeaseReleaseRequest(
    string TaskKey,
    string LeaseId,
    long FencingToken,
    string RunnerId,
    string? AttemptId = null,
    long? AuthorityEpoch = null,
    string? IdempotencyKey = null,
    string? Outcome = null,
    string? SalvageBranch = null,
    string? SalvageCommitSha = null,
    string? Detail = null,
    int? SalvageChangedFiles = null);

/// <summary>
/// Server -> Runner: an operator asked this attempt to stop. It travels on the
/// lease renewal, because the server never reaches into a remote host.
/// </summary>
public sealed record RunStopDirectiveDto(
    string TaskKey,
    string Reason,
    DateTime RequestedAtUtc,
    string? AttemptId = null,
    string? RequestedBy = null,
    string? CommandId = null,
    long? FencingToken = null);

/// <summary>Wire projection of the server-held run-lease record.</summary>
public sealed record RunLeaseInfoDto(
    string TaskKey,
    string RunnerId,
    string RunnerName,
    string Hostname,
    int Pid,
    string BackendName,
    string LeaseId,
    long FencingToken,
    DateTime AcquiredAt,
    DateTime ExpiresAt,
    string? AttemptId = null,
    long AuthorityEpoch = 0)
{
    /// <summary>Most recent successful acquire/re-entry/renewal activity.</summary>
    public DateTime LastHeartbeatAt { get; init; } = AcquiredAt;
    public string? ClientId { get; init; }
}

/// <summary>
/// Result of a run-lease operation. <see cref="Outcome"/> is the discriminator
/// (<c>Acquired</c> / <c>AlreadyOwn</c> / <c>Held</c> / <c>Renewed</c> /
/// <c>Released</c> / <c>Expired</c> / <c>StaleToken</c> / <c>NotHeld</c> /
/// <c>Free</c> / <c>Invalid</c> / <c>TaskNotFound</c>); <see cref="Granted"/> is
/// the boolean callers branch on (true ⇒ this runner holds the lease and may
/// proceed).
/// </summary>
public sealed record RunLeaseResponse(
    string Outcome,
    bool Granted,
    RunLeaseInfoDto? Lease,
    string? Message = null,
    // AGT-2870: a granted renewal that also carries an operator stop for this
    // card. The runner still owns the attempt and ends it itself.
    RunStopDirectiveDto? StopRequest = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<RunnerReconciliationAction>? ReconciliationActions = null);

/// <summary>
/// Remote daemon request for the next server-assigned, pickup-eligible card.
/// The server selects and leases the card as one fenced claim operation.
/// </summary>
public sealed record RunnerClaimRequest(
    string RunnerId,
    string RunnerName,
    string Hostname,
    int Pid,
    string BackendName,
    int? RequestedTtlSeconds = null,
    HostTelemetrySample? Telemetry = null,
    int AvailableSlots = 1,
    int? ActiveSlots = null,
    string? IdempotencyKey = null,
    IReadOnlyList<string>? ActiveTaskKeys = null,
    RunnerProjectPreflightReport? ProjectPreflight = null,
    // Ceiling the daemon has actually adopted, reported as telemetry.
    int? EffectiveMaxParallelism = null,
    DateTime? EffectiveMaxParallelismAppliedAt = null,
    // The daemon's own RUNNER_MAX_PARALLELISM. It only seeds the central host
    // ceiling on first contact; afterwards the server value wins.
    int? BootstrapMaxParallelism = null,
    string? CapabilityInstanceId = null,
    IReadOnlyList<string>? RequiredCapabilities = null,
    // Changes whenever the host's repository credential files change. A failed
    // delivery preflight from another generation no longer refuses the claim.
    string? RepositoryCredentialGeneration = null,
    RunnerProcessInventory? Inventory = null,
    // AGT-5655: this runner enforces RunSpecDto.WebAccess. The server records
    // a run's web access level, and offers a research card with web access,
    // only when the runner says so.
    bool EnforcesWebAccess = false,
    CodexResultsWriteProbe? CodexResultsWrite = null);

public sealed record CodexResultsWriteProbe(bool Ready, string Detail);

/// <summary>Host result for the unleased project offered by the previous claim poll.</summary>
public sealed record RunnerProjectPreflightReport(
    string ProjectId,
    string RegistrationFingerprint,
    bool Succeeded,
    string Detail,
    DateTime CheckedAt,
    string FetchUrl,
    string PushUrl);

/// <summary>Typed status handed back by one daemon pickup poll.</summary>
public enum RunnerClaimStatus
{
    Claimed,
    Empty,
    PreflightRequired,
    PreflightFailed,
    Invalid,
}

/// <summary>
/// T0b, the execution specification of the claimed card, carried on the claim
/// (CAR migration plan §3 T0b / §7 AP3). Before this existed, a remote run took
/// its CLI, model, and reasoning level from the runner host's
/// <c>RUNNER_CLI_*</c> environment, so the card's choice was silently ignored while the local path honoured it. The claim names the
/// card and carries its execution settings.
///
/// <para>
/// Every field is optional by contract: a runner built before T0b ignores the
/// whole object, and a server built before T0b simply does not send it, in which
/// case the runner falls back to its <c>RUNNER_CLI_*</c> configuration exactly as
/// it did before. That is the additive-first rule from
/// <c>distributed-agent-studio-target-architecture</c> §10 and the reason this
/// change needs no protocol-version bump and no rollback step.
/// </para>
/// </summary>
/// <param name="CliType">Card CLI (<c>claude</c> / <c>codex</c>), normalized the way <c>CliRouter.Get</c> resolves it.</param>
/// <param name="Model">Card model id; null means "no pin", so the CLI's own default wins.</param>
/// <param name="ThinkingLevel">Reasoning level, resolved against what the CLI + model actually support; null when the card pinned none.</param>
/// <param name="PermissionMode">Resolved per-project permission posture. Transported for parity; the runner does not build flags from it yet (T1).</param>
/// <param name="ContextMode">Resolved per-task / per-project context mode. Transported for parity; clean context on the runner waits for CAR-B.</param>
/// <param name="ModeFraming">Server-rendered per-mode framing, including any audited prompt-enrichment block. The local runner uses the same composition seam.</param>
public sealed record RunSpecDto(
    string? CliType = null,
    string? Model = null,
    string? ThinkingLevel = null,
    string? PermissionMode = null,
    string? ContextMode = null,
    string? ModeFraming = null,
    FollowUpDeliveryDto? FollowUp = null,
    string? BriefVersion = null,
    int? RunTimeoutSeconds = null,
    string? RunTimeoutSource = null,
    string? TaskTitle = null,
    // Null when the claim carries no decision of the card (Task Server route).
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    bool? AllowWebAccess = null,
    int? StatusCommandIntervalSeconds = null,
    string? TaskSummary = null,
    CommitCoAuthor? CommitCoAuthor = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? LedgerProjectId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? CardMode = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    bool FederatedProviderAuth = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    RunSkillSelection? SkillSelection = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? SkillPlatformRules = null,
    // AGT-5655: one of RunWebAccess, decided from the card. A claim without it
    // comes from the Task Server route or from an older server.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? WebAccess = null);

/// <summary>Result of one daemon pickup poll.</summary>
public sealed record RunnerClaimResponse(
    RunnerClaimStatus Status,
    string? TaskKey = null,
    string? JobId = null,
    string? ProjectName = null,
    RunLeaseInfoDto? Lease = null,
    string? Message = null,
    string? ProjectId = null,
    string? RepositoryUrl = null,
    string? DefaultBranch = null,
    string? TaskKind = null,
    string? RegistrationFingerprint = null,
    // Central host capacity echoed on every poll, granted or not. The daemon
    // adopts these values instead of its own environment configuration, which
    // makes the host row in Studio the one place capacity is steered.
    int? DesiredMaxParallelism = null,
    int? TargetLoadPercent = null,
    string? RampStrategy = null,
    // Reason code when a poll was held back by host capacity.
    string? AdmissionReason = null,
    // T0b: additive execution spec. An older runner ignores the whole object;
    // prompt enrichment travels inside its existing ModeFraming component.
    RunSpecDto? RunSpec = null,
    string? LeaseInstanceId = null,
    // AGT-2870: the salvage a previous round of this card left behind, so a
    // continuation round prepares its worktree on the rescued commit instead of
    // on the integration branch.
    string? ContinuationBaseRef = null,
    string? ContinuationBaseSha = null,
    IReadOnlyList<string>? ReprobeCapabilities = null,
    SessionContinuationLedgerEntry? PreviousSession = null,
    MechanicalRoundDelta? MechanicalDelta = null,
    string? FreshRunReason = null,
    // AGT-3056: why the base was recorded. A runner treats a
    // "review-fix-round" base as the only correct start of the round and fails
    // the preparation instead of falling back to the integration branch.
    string? ContinuationBaseReason = null,
    // AGT-4781: the runner record's claim load threshold, echoed on every poll
    // so the daemon adopts a change without a restart.
    CentralClaimLoadThresholdDto? ClaimLoadThreshold = null,
    // AGT-5789: how many heavy Codex runs may share one sign-in, echoed on every poll (granted or
    // not) so the daemon adopts a change without a restart. Null means "no choice": the daemon
    // keeps its own RUNNER_CODEX_RUNS_PER_SIGN_IN or the recommendation. An older daemon ignores it.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    int? CodexRunsPerSignIn = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? RunId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<RunnerReconciliationAction>? ReconciliationActions = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<string>? RequiredCapabilities = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    PhysicalHostGrant? PhysicalGrant = null);

/// <summary>
/// Fenced handoff from a standalone runner after its CLI exits. This is a
/// normal runner completion, not an out-of-band reconciliation: successful
/// outcomes enter auto-review and retain the regular agent-run timeline.
/// </summary>
public sealed record RemoteRunCompletionRequest(
    string TaskKey,
    string LeaseId,
    long FencingToken,
    string RunnerId,
    string Outcome,
    string? Reason = null,
    string? Source = null,
    int? ExitCode = null,
    string? SalvageBranch = null,
    string? SalvageCommitSha = null,
    string? SalvageBranchUrl = null,
    string? ResultSha = null,
    string? AttemptChainId = null,
    string? SalvageResolution = null,
    string? SalvageLocalCommitSha = null,
    string? SalvageRecoveryBranch = null,
    string? SalvageRecoveryCommitSha = null,
    string? SalvageRecoveryBranchUrl = null,
    string? SalvageAuthoritativeBaseBranch = null,
    string? SalvageAuthoritativeBaseSha = null,
    string? Repository = null,
    string? AttemptId = null,
    long? AuthorityEpoch = null,
    string? IdempotencyKey = null,
    IReadOnlyList<string>? GateItems = null,
    ExecutionOutcomeDecision? OutcomeDecision = null,
    string? BaseSha = null,
    string? ImmutableResultRef = null,
    string? ArtifactManifestDigest = null,
    string? IntegrationBranch = null,
    string? NeedsInputMessage = null,
    SessionContinuationLedgerEntry? SessionContinuation = null);

public sealed record RemoteRunCompletionResponse(
    string TaskKey,
    string Outcome,
    string TargetState,
    string? Message = null,
    string? RunAttemptId = null,
    string? ReviewAttemptId = null,
    string? ReviewSubjectId = null,
    string? FailureClassification = null);

/// <summary>Thirty-second host snapshot piggybacked on the daemon claim poll.</summary>
public sealed record HostTelemetrySample(
    DateTime Timestamp,
    double? CpuPercent,
    double? Load1,
    double? Load5,
    double? Load15,
    long? MemoryUsedBytes,
    long? MemoryTotalBytes,
    long? SwapInBytesPerSecond,
    long? SwapOutBytesPerSecond,
    double? CpuStealPercent,
    double? IoWaitPercent,
    int CpuCores,
    int ActiveSlots,
    string TaskServerConnectionStatus = "unknown",
    DateTime? TaskServerConnectionObservedAt = null,
    DateTime? TaskServerConnectionFailureStartedAt = null,
    int TaskServerConnectionConsecutiveFailures = 0,
    DateTime? TaskServerConnectionEscalatedAt = null,
    string? TaskServerConnectionLastError = null,
    DateTime? TaskServerConnectionLastRecoveredAt = null,
    IReadOnlyList<HostFilesystemUsageDto>? Filesystems = null,
    long? SwapUsedBytes = null,
    long? SwapTotalBytes = null,
    // AGT-4234: MemAvailable and the "some avg10" percentages of /proc/pressure.
    long? MemoryAvailableBytes = null,
    double? CpuPressureAvg10 = null,
    double? MemoryPressureAvg10 = null,
    double? IoPressureAvg10 = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    HostPlacementDto? Placement = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    long? NetworkReceiveBytesPerSecond = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    long? NetworkTransmitBytesPerSecond = null);
