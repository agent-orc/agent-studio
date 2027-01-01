using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace AgentStudio.TaskServer.Contracts;

/// <summary>
/// A queued follow-up reserved by a coding claim. The server keeps the intent
/// stashed until a runner acknowledges <see cref="PromptSha256"/> after the CLI
/// child has started; a pre-start lease loss restores the queued instruction.
/// <see cref="ClaimId"/> is the identity used to compose the instruction into
/// the worker prompt exactly once without comparing operator-authored text.
/// </summary>
public sealed record FollowUpDeliveryDto(
    string Prompt,
    string Mode,
    string PromptSha256,
    DateTime SavedAt,
    string SavedReason,
    string? Author = null,
    string? ClaimId = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    ModelCallTrigger? Trigger = null)
{
    public const string DiagnosticRecoveryReason = "operator-diagnostic";
}

public static class FollowUpPromptDigest
{
    public static string Compute(string prompt) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(prompt ?? string.Empty)))
            .ToLowerInvariant();
}

public sealed record RegisterRunnerRequest(
    string Name,
    string HostId,
    string InstanceId,
    string RunnerVersion,
    int ProtocolVersion,
    IReadOnlyList<string>? Capabilities = null,
    string? HostOrchestratorMinimum = null,
    string? HostOrchestratorMaximum = null,
    int BootstrapMaxParallelism = 2,
    IReadOnlyList<RunnerActiveAttempt>? ActiveAttempts = null,
    int AttemptLeaseTtlSeconds = 120,
    RunnerReleaseIdentityDto? Release = null,
    int? RunTimeoutSeconds = null);

public static class RunnerAttemptKinds
{
    public const string Coding = "coding";
    public const string Review = "review";
}

public sealed record CheckoutReadProbeRequest(string InstanceId);

public sealed record CheckoutReadProbeResponse(string Token);

/// <summary>
/// Exact fenced authority retained by a runner while the Task Server was
/// unavailable. Registration reports only attempts whose process generation or
/// durable terminal handoff is still positively present on the runner host.
/// <para>
/// AGT-4805: <see cref="WorkerRelease"/> names the release of the detached
/// worker process the reporting instance adopted. A worker handed off by an
/// earlier daemon generation can run an older release than the daemon that
/// reports it. Studio records it on the lease together with the adopting
/// instance, so the runtime compatibility cohort resolves the worker by its
/// own release. Null when the reporter does not know the worker release.
/// </para>
/// </summary>
public sealed record RunnerActiveAttempt(
    string Kind,
    string AttemptId,
    string TaskKey,
    string LeaseId,
    long Fence,
    long AuthorityEpoch = 0,
    string? LeaseInstanceId = null,
    RunnerReleaseIdentityDto? WorkerRelease = null);

public sealed record RunnerAttemptAdoption(
    string Kind,
    string AttemptId,
    string TaskKey,
    string Status,
    DateTime? ExpiresAt = null,
    string? Message = null);

/// <summary>
/// Server-owned runtime admission policy for one execution host. Projects use
/// this shared host policy and do not create independent capacity ceilings.
/// </summary>
public sealed record RuntimeCapacitySettingsDto(
    string HostId,
    int MaxParallelism,
    int TargetLoadPercent,
    string RampStrategy,
    long Version,
    DateTime UpdatedAt,
    long AllocationVersion = 0,
    PhysicalReservationProfile? PhysicalReservation = null,
    string? PhysicalHostId = null);

public sealed record UpdateRuntimeCapacitySettingsRequest(
    int MaxParallelism,
    int TargetLoadPercent,
    string RampStrategy,
    long ExpectedVersion,
    PhysicalReservationProfile? PhysicalReservation = null);

/// <summary>Authority-owned CPU ceiling and fixed per-role charges, in half-cores.</summary>
public sealed record PhysicalReservationProfile(
    int CpuHalfCores,
    int BridgeGateHalfCores,
    IReadOnlyList<string> SiblingHostIds,
    int CodingHalfCores = 4,
    int ReviewHalfCores = 4,
    int PostHalfCores = 2,
    int GateHalfCores = 12,
    PhysicalResourceProfile? Resources = null);

/// <summary>Aggregate and bridge ceilings, with immutable per-half-core launch limits.</summary>
public sealed record PhysicalResourceProfile(
    long MemoryBytes,
    int TasksMax,
    long MemoryBytesPerHalfCore,
    int TasksPerHalfCore,
    long BridgeGateMemoryBytes = 0,
    int BridgeGateTasksMax = 0);

public sealed record PhysicalLaunchLimits(long MemoryBytes, int TasksMax);

public sealed record PhysicalHostGrant(string HostId, long AllocationVersion, int HalfCores,
    PhysicalLaunchLimits? Limits = null);

/// <summary>
/// Server-owned project admission policy for one execution host. The Task
/// Server applies it while selecting claims, so runners never need a second
/// project-policy resolver.
/// </summary>
public sealed record HostProjectPolicyDto(
    string HostId,
    bool AllowAllProjects,
    IReadOnlyList<string> AllowedProjectIds,
    long Version,
    DateTime UpdatedAt);

public sealed record UpdateHostProjectPolicyRequest(
    bool AllowAllProjects,
    IReadOnlyList<string>? AllowedProjectIds,
    long ExpectedVersion);

public sealed record RunnerDto(
    string RunnerId,
    string Name,
    string HostId,
    string InstanceId,
    string RunnerVersion,
    int ProtocolVersion,
    string Status,
    DateTime RegisteredAt,
    DateTime LastSeenAt,
    RuntimeCapacitySettingsDto? RuntimeCapacity = null,
    IReadOnlyList<RunnerAttemptAdoption>? AttemptAdoptions = null)
{
    // Review executors echo this token only after a successful sandbox probe.
    public string? CheckoutReadProbeToken { get; init; }
}

public sealed record ClaimRequest(
    string RunnerId,
    string InstanceId,
    int RequestedTtlSeconds = 120,
    int AvailableSlots = 1,
    RunnerProcessInventory? Inventory = null,
    IReadOnlyList<string>? RequiredCapabilities = null,
    int? EffectiveMaxParallelism = null,
    long? RuntimeCapacityAppliedVersion = null,
    bool PhysicalLaunchReady = false);

public sealed record ClaimResponse(
    string Status,
    RunDto? Run = null,
    TaskDto? Task = null,
    LeaseDto? Lease = null,
    string? Message = null,
    IReadOnlyList<RunnerReconciliationAction>? ReconciliationActions = null,
    IReadOnlyList<string>? RequiredCapabilities = null,
    IReadOnlyList<string>? CanaryCapabilities = null,
    RuntimeCapacitySettingsDto? RuntimeCapacity = null,
    ProviderModelFallback? ModelFallback = null,
    string? ContinuationBaseRef = null,
    string? ContinuationBaseSha = null,
    IReadOnlyList<string>? ReprobeCapabilities = null,
    SessionContinuationLedgerEntry? PreviousSession = null,
    MechanicalRoundDelta? MechanicalDelta = null,
    MechanicalFreshRunRoute? MechanicalFreshRoute = null,
    FollowUpDeliveryDto? FollowUp = null,
    string? PlacementReason = null,
    ContinuationIntentProjection? ContinuationIntent = null,
    // AGT-3061: why the base was recorded. "review-fix-round" (D17) makes the
    // base required for the worktree; see ContinuationBaseReasons.
    string? ContinuationBaseReason = null,
    SelectionResult? ModelSelection = null,
    PhysicalHostGrant? PhysicalGrant = null,
    int? StatusCommandIntervalSeconds = null,
    SelectionPins? PrimaryRoute = null,
    // AGT-4784: the project's human co-author for runner commits; null adds none.
    CommitCoAuthor? CommitCoAuthor = null,
    // AGT-5789: how many heavy Codex runs may share one sign-in, echoed on every poll (granted or
    // not) so the daemon adopts a change without a restart. Null means "no choice": the daemon
    // keeps its own RUNNER_CODEX_RUNS_PER_SIGN_IN or the recommendation. An older daemon ignores it.
    int? CodexRunsPerSignIn = null,
    // Until the first policy sync, preserve the runner's last adopted value.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    bool CodexRunsPerSignInPending = false);

/// <summary>A run-scoped sibling route selected after a provider refusal.</summary>
public sealed record ProviderModelFallback(
    string From,
    string To,
    string Reason,
    string CliType,
    string? ThinkingLevel,
    bool CardPinned = false);

/// <summary>Safe daily fleet rollup of provider request refusals.</summary>
public sealed record ProviderRejectionDailyCountDto(
    string Day,
    string Model,
    int Count,
    IReadOnlyList<string> Refusals);

public sealed record LeaseDto(
    string LeaseId,
    string RunId,
    string TaskId,
    string RunnerId,
    string InstanceId,
    long Fence,
    DateTime AcquiredAt,
    DateTime ExpiresAt,
    string Status);

public sealed record LeaseRenewRequest(
    string RunnerId,
    string InstanceId,
    string LeaseId,
    long Fence,
    int RequestedTtlSeconds = 120,
    RunnerProcessInventory? Inventory = null,
    string? StartedPromptSha256 = null);

/// <summary>
/// The salvage a runner published before it released a lease it could not
/// complete, and the diagnostic that explains why (AGT-2870). Both parts of the
/// pair are required: a ref without a commit names no work, and a commit without
/// a ref cannot be fetched by the next round.
/// </summary>
public sealed record LeaseReleaseSalvage(
    string Branch,
    string CommitSha,
    string? Detail = null);

public sealed record LeaseReleaseRequest(
    string RunnerId,
    string InstanceId,
    string LeaseId,
    long Fence,
    string Outcome,
    LeaseReleaseSalvage? Salvage = null,
    string? Detail = null);

/// <summary>
/// Server -> Runner: an operator asked this attempt to stop. It travels on the
/// lease renewal because the server never reaches into a remote host.
/// </summary>
public sealed record RunStopDirective(
    string TaskKey,
    string Reason,
    DateTime RequestedAtUtc,
    string? AttemptId = null,
    string? RequestedBy = null,
    string? CommandId = null,
    long? FencingToken = null);

public sealed record LeaseResponse(
    string Status,
    LeaseDto? Lease = null,
    string? Message = null,
    IReadOnlyList<RunnerReconciliationAction>? ReconciliationActions = null,
    RunStopDirective? StopRequest = null);

/// <summary>
/// Comparable process truth reported by a runner on every claim poll and lease
/// heartbeat. A preparing run uses pid 0 until its CLI child has started.
/// </summary>
public sealed record RunnerProcessInventory(
    DateTime ObservedAt,
    IReadOnlyList<RunnerProcessInfo> Processes,
    IReadOnlyList<RunnerInvariantReport>? Reports = null,
    IReadOnlyList<string>? AcknowledgedActionIds = null);

public sealed record RunnerProcessInfo(
    string RunId,
    string TaskKey,
    int Pid,
    string Cwd,
    DateTime StartedAt);

/// <summary>
/// Runner-side invariant observation, including self-healing performed before
/// the report was sent, such as terminating a process whose cwd was deleted.
/// </summary>
public sealed record RunnerInvariantReport(
    string ReportId,
    string Category,
    DateTime DetectedAt,
    string Action,
    string Detail,
    string? RunId = null,
    string? TaskKey = null,
    int? Pid = null);

/// <summary>
/// Idempotent server reconciliation directive. The runner acknowledges the
/// action id in its next inventory after applying the action.
/// </summary>
public sealed record RunnerReconciliationAction(
    string ActionId,
    string Category,
    string Action,
    string Detail,
    int? Pid = null,
    string? RunId = null,
    string? TaskKey = null);

public sealed record CompleteRunRequest(
    string RunnerId,
    string InstanceId,
    string LeaseId,
    long Fence,
    string Outcome,
    string? Summary = null,
    string? ResultEnvelopeDigest = null,
    string? IdempotencyKey = null,
    long? Sequence = null,
    ExecutionOutcomeDecision? OutcomeDecision = null,
    string? NeedsInputMessage = null,
    string? SalvageBranch = null,
    string? SalvageCommitSha = null,
    // AGT-2820: board-visible incident lines for this completion. The legacy
    // completion plane has carried them since AGT-2220; the durable plane
    // dropped them, so a missing-terminal-sentinel incident reported through
    // the outbox reached the card as prose only. Additive and optional: an
    // older runner omits the field and the server records no gate item.
    IReadOnlyList<string>? GateItems = null,
    SessionContinuationLedgerEntry? SessionContinuation = null);

/// <summary>Non-authoritative reference to work quarantined after an operator revoked its lease.</summary>
public sealed record RevokedRunReferenceRequest(
    string RunnerId, string InstanceId, string LeaseId, long Fence,
    string Branch, string CommitSha);
