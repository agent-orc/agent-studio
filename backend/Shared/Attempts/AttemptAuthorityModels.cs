namespace AgentStudio.Shared;

public enum AttemptLifecycleState
{
    Pending,
    Leased,
    Completed,
    Failed,
    Cancelled,
    Superseded,
}

public sealed record AttemptLeaseDto(
    string LeaseId,
    long Fence,
    long AuthorityEpoch,
    string ExecutorId,
    string HostId,
    DateTime AcquiredAt,
    DateTime ExpiresAt,
    DateTime LastHeartbeat,
    string? ExecutorDisplayName = null,
    string? BackendName = null,
    int ProcessId = 0,
    string? ClientId = null,
    string? LeaseInstanceId = null,
    string? AdoptedByInstanceId = null,
    AgentStudio.TaskServer.Contracts.RunnerReleaseIdentityDto? WorkerRelease = null,
    string? SignInPool = null,
    AgentStudio.TaskServer.Contracts.RunnerWire.RunCapacityWaitDto? CapacityWait = null);

public sealed record ReviewSubjectDto(
    string SubjectId,
    string RepositoryId,
    string ExpectedResultSha,
    string SourceRunAttemptId,
    string TaskRequirementsHash,
    string ReviewPolicyHash,
    IReadOnlyList<string> EvidenceDigestInputs,
    DateTime CreatedAt,
    string? RepositoryUrl = null,
    string? ResultRef = null,
    AgentStudio.TaskServer.Contracts.ReviewPlanDto? Plan = null,
    string? CodingHostId = null);

public sealed record RunAttemptDto(
    string AttemptId,
    string TaskKey,
    string RepositoryId,
    string? SourceAttemptId,
    AttemptLifecycleState State,
    AttemptLeaseDto? Lease,
    long LastFence,
    long AuthorityEpoch,
    DateTime CreatedAt,
    DateTime? TerminalAt,
    string? ResultSha,
    string? TerminalOutcome,
    string? TerminalReason,
    IReadOnlyList<string> EvidenceDigests,
    AgentStudio.TaskServer.Contracts.ImmutableResultEnvelope? ResultEnvelope = null,
    string? ResultEnvelopeDigest = null,
    string? BriefVersion = null,
    bool CompletionPending = false,
    RemoteRunCompletionResponse? CompletionReceipt = null,
    DateTime? CompletionPendingSince = null)
{
    // Server-owned admission evidence is internal to the fenced completion path.
    internal AgentStudio.TaskServer.Contracts.SessionRouteOrigin? RouteOrigin { get; init; }
}

public sealed record ReviewAttemptDto(
    string AttemptId,
    string TaskKey,
    string RepositoryId,
    string SourceRunAttemptId,
    string? SourceReviewAttemptId,
    ReviewSubjectDto Subject,
    AttemptLifecycleState State,
    AttemptLeaseDto? Lease,
    long LastFence,
    long AuthorityEpoch,
    DateTime CreatedAt,
    DateTime? TerminalAt,
    ReviewTerminalOutcome? Outcome,
    string? FailureClassification,
    string? TestedResultSha,
    string? TerminalReason,
    IReadOnlyList<ReviewReportDeliveryDto> Reports,
    ReviewLeaseExpiryRecovery? LeaseExpiryRecovery = null)
{
    internal AgentStudio.OrchestrationDecisions.ReviewPlanReaderHold? PlanReaderHold { get; init; }
}

public sealed record ReviewLeaseExpiryRecovery(
    string ExecutorId,
    string HostId,
    DateTime? LastHeartbeatAt,
    System.Collections.Immutable.ImmutableArray<string> AttemptChain,
    DateTime? NextEligibleAt,
    string Owner,
    int RetrySlotsSpent)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public bool Held => NextEligibleAt is null;
}

/// <summary>One leased attempt an executor still runs; Kind is <c>coding</c> or <c>review</c>.</summary>
public sealed record ExecutorActiveAttempt(string Kind, string AttemptId, string TaskKey, DateTime AcquiredAt);

public sealed record ReviewReportDeliveryDto(
    string IdempotencyKey,
    long Fence,
    long AuthorityEpoch,
    string MaterializedResultSha,
    ReviewTerminalOutcome Outcome,
    string? FailureClassification,
    string? Reason,
    AttemptWriteStatus AuthorityStatus,
    DateTime ReceivedAt);

public sealed record AttemptWriteReference(
    string AttemptId,
    long Fence,
    long AuthorityEpoch,
    string IdempotencyKey);

public enum AttemptWriteStatus
{
    Accepted,
    Duplicate,
    Invalid,
    NotFound,
    StaleFence,
    AuthorityEpochMismatch,
    LeaseExpired,
    Superseded,
    SubjectMismatch,
    InvalidState,
    ReceiptPersistenceFailed,
    /// <summary>AGT-5225: the Claude sign-in already carries its limit of heavy attempts.</summary>
    ClaudeParallelCap,
}

public sealed record AttemptWriteResult(
    AttemptWriteStatus Status,
    string AttemptId,
    string? Message = null,
    RunAttemptDto? RunAttempt = null,
    ReviewAttemptDto? ReviewAttempt = null)
{
    public bool Accepted => Status is AttemptWriteStatus.Accepted or AttemptWriteStatus.Duplicate;
}

public sealed record CreateReviewAttemptRequest(
    string TaskKey,
    string RepositoryId,
    string ExpectedResultSha,
    string SourceRunAttemptId,
    string TaskRequirementsHash,
    string ReviewPolicyHash,
    IReadOnlyList<string>? EvidenceDigestInputs,
    string IdempotencyKey,
    string? SourceReviewAttemptId = null,
    string? RepositoryUrl = null,
    string? ResultRef = null,
    AgentStudio.TaskServer.Contracts.ReviewPlanDto? Plan = null)
{
    internal string? ExpectedScheduledRetryAttemptId { get; init; }
}

public sealed record ClaimReviewAttemptRequest(
    string AttemptId,
    string ExecutorId,
    string HostId,
    string IdempotencyKey,
    int? RequestedTtlSeconds = null);

public sealed record RenewAttemptLeaseRequest(
    AttemptWriteReference Write,
    string ExecutorId,
    int? RequestedTtlSeconds = null);

/// <summary>
/// Named settlement contract for a fenced RunAttempt. Integration identity,
/// executor ownership, and the immutable result envelope travel as one object
/// so adding a field cannot shift a positional service call.
/// </summary>
public sealed record SettleRunAttemptRequest
{
    public required AttemptWriteReference Write { get; init; }
    public required string Outcome { get; init; }
    public string? ResultSha { get; init; }
    public string? Reason { get; init; }
    public string? ExecutorId { get; init; }
    public string? LeaseId { get; init; }
    public string? ExpectedTaskKey { get; init; }
    public bool RequireResultSha { get; init; } = true;
    public bool RequiresCompletionReceipt { get; init; }
    public AgentStudio.TaskServer.Contracts.ImmutableResultEnvelope? ResultEnvelope { get; init; }
    public string? ResultEnvelopeDigest { get; init; }
}

public sealed record SettleReviewAttemptRequest(
    AttemptWriteReference Write,
    string MaterializedResultSha,
    ReviewTerminalOutcome Outcome,
    string? FailureClassification = null,
    string? Reason = null,
    bool? DiagnosisRetryAllowed = null);

public sealed record AttemptAuthorityProjection(
    string TaskKey,
    long AuthorityEpoch,
    RunAttemptDto? CurrentRunAttempt,
    ReviewSubjectDto? CurrentReviewSubject,
    ReviewAttemptDto? CurrentReviewAttempt,
    IReadOnlyList<RunAttemptDto> RunAttempts,
    IReadOnlyList<ReviewAttemptDto> ReviewAttempts,
    bool LegacyTask);
