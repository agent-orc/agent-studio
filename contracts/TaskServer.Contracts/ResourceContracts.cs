using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentStudio.TaskServer.Contracts;

public sealed record WorkspaceDto(
    string WorkspaceId,
    string Name,
    long Version,
    DateTime CreatedAt,
    DateTime UpdatedAt);

public sealed record ProjectDto(
    string ProjectId,
    string WorkspaceId,
    string Name,
    string TaskKeyPrefix,
    long Version,
    DateTime CreatedAt,
    DateTime UpdatedAt);

/// <summary>
/// Project-wide runner placement. A capability key such as platform:linux or
/// toolchain:dotnet describes a class of interchangeable hosts. A runner pin is
/// reserved for work tied to one machine. Missing policy retains legacy routing.
/// </summary>
public sealed record ProjectPlacementDto(
    string ProjectId,
    IReadOnlyList<string> RequiredCapabilities,
    string? PinnedRunnerId,
    int MaxParallelism,
    long Version,
    DateTime UpdatedAt);

public sealed record UpdateProjectPlacementRequest(
    IReadOnlyList<string>? RequiredCapabilities,
    string? PinnedRunnerId,
    int MaxParallelism,
    long ExpectedVersion);

public sealed record ProjectPlacementAdmissionDto(
    string ProjectId,
    string RunnerId,
    string Reason,
    DateTime ObservedAt);

public sealed record TaskDto(
    string TaskId,
    string ProjectId,
    string TaskKey,
    string Title,
    string State,
    long Version,
    DateTime CreatedAt,
    DateTime UpdatedAt,
    string? Body = null,
    string? ArchiveState = null,
    DateTime? ArchivedAt = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RemoteClaimFailureResponse? RemoteClaimFailure { get; init; }

    // The Studio create caller has historically used the shorter id field.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Id { get; init; }

    public string? Summary { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Mode { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public MagazineDeliverableDeclaration? MagazineDeliverable { get; init; }
}

public sealed record RemoteClaimFailureResponse(int Attempts, string Reason);

public sealed record RunnerInfrastructureFailureDto(
    string TaskKey,
    int Attempts,
    string Fingerprint,
    string Host,
    string LastError);

public sealed record RunDto(
    string RunId,
    string TaskId,
    string Status,
    string? RunnerId,
    long? Fence,
    DateTime CreatedAt,
    DateTime? StartedAt,
    DateTime? FinishedAt,
    string? ResultSha = null,
    string? RepositoryId = null,
    string? BriefVersion = null,
    StatusCommandSummary? StatusCommands = null,
    // AGT-5038: executor and capability choice recorded before launch; absent on older runs.
    AttemptExecutionRecord? Execution = null);

public sealed record OlderBriefDeliveryDto(
    string RunId, string BriefVersion, string CurrentBriefVersion,
    string? ResultSha, string? ResultRef, string? SalvageBranch,
    string? SalvageCommitSha, string Status, DateTime OfferedAt,
    DateTime? DecidedAt = null);

public sealed record ExecutionAttemptTimelineDto(
    RunDto Run,
    ExecutionOutcomeDecision? OutcomeDecision);

public sealed record CreateWorkspaceRequest(string Name, string? WorkspaceId = null);
public sealed record CreateProjectRequest(string WorkspaceId, string Name, string TaskKeyPrefix, string? ProjectId = null);
public sealed record CreateTaskRequest(string Title, string? Body = null, string State = "0-backlog", string? TaskId = null, string? TaskKey = null)
{
    public string? CliType { get; init; }
    public string? Summary { get; init; }
    public string? Mode { get; init; }
    public string? CreationCorrelationId { get; init; }
    public IReadOnlyList<string>? InitialTagIds { get; init; }
    public string? Kind { get; init; }
    public MagazineDeliverableRequest? MagazineDeliverable { get; init; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? CompatibilityFields { get; init; }
}
public sealed record UpdateTaskRequest(
    string? Title, string? Body, string? State, long ExpectedVersion,
    MechanicalRoundDelta? MechanicalDelta = null)
{
    public string? Summary { get; init; }
}

public sealed record EventIngestRequest(
    string EventId,
    string Kind,
    string PayloadJson,
    string IdempotencyKey,
    long Fence,
    DateTime? OccurredAt = null,
    string? RunnerId = null,
    string? InstanceId = null,
    string? LeaseId = null,
    long? Sequence = null);

public sealed record EventDto(
    long Cursor,
    string EventId,
    string RunId,
    string TaskId,
    string Kind,
    string PayloadJson,
    string IdempotencyKey,
    long Fence,
    DateTime OccurredAt,
    long? Sequence = null);

public sealed record ArtifactIngestRequest(
    string ArtifactId,
    string Name,
    string MediaType,
    string ContentBase64,
    string Sha256,
    string IdempotencyKey,
    long Fence,
    string? RunnerId = null,
    string? InstanceId = null,
    string? LeaseId = null,
    long? Sequence = null);

/// <summary>
/// Several result files of one run in one request (AGT-5484). Every file keeps
/// its own digest and idempotency key; the fenced identity is stated once.
/// </summary>
public sealed record ArtifactPackageRequest(
    IReadOnlyList<ArtifactPackageFile> Files,
    long Fence,
    string? RunnerId = null,
    string? InstanceId = null,
    string? LeaseId = null);

public sealed record ArtifactPackageFile(
    string ArtifactId,
    string Name,
    string MediaType,
    string ContentBase64,
    string Sha256,
    string IdempotencyKey);

/// <summary>The stored names, and the refused files with the answer each gets when it is sent alone.</summary>
public sealed record ArtifactPackageResponse(
    IReadOnlyList<string> Stored,
    IReadOnlyList<RunnerWire.ArtifactRefusal> Refused);

public static class ArtifactPackageProtocol
{
    public const int MaxFiles = 50;
    public const long MaxContentBytes = 6L * 1024 * 1024;
}

public sealed record ArtifactChunkRequest(
    string Name,
    string MediaType,
    string Sha256,
    long SizeBytes,
    int Index,
    int Count,
    string ContentBase64);

public static class ArtifactChunkProtocol
{
    public const int MaxChunkBytes = 4 * 1024 * 1024;
}

public sealed record ArtifactChunkStatus(IReadOnlyList<int> ReceivedIndices, int Count, long SizeBytes);

public sealed record ArtifactChunkCompleteRequest(
    string ArtifactId,
    string Name,
    string MediaType,
    string Sha256,
    long SizeBytes,
    int Count,
    string IdempotencyKey,
    long Fence,
    string? RunnerId,
    string? InstanceId,
    string? LeaseId,
    long? Sequence = null);

public sealed record ArtifactDto(
    string ArtifactId,
    string RunId,
    string Name,
    string MediaType,
    string Sha256,
    long SizeBytes,
    string IdempotencyKey,
    long Fence,
    DateTime CreatedAt,
    long? Sequence = null,
    string? SourcePath = null,
    bool PointerOnly = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? FromReviewedRun = null);

public sealed record ArtifactTransferLimitsResponse(
    long MaxRequestBodyBytes,
    long MaxFileBytes,
    long MaxTotalBytes,
    long? MaxChunkedFileBytes = null,
    int? MaxFilesPerRequest = null)
{
    [JsonIgnore]
    public long TransferFileLimitBytes => MaxChunkedFileBytes is > 0
        ? MaxChunkedFileBytes.Value
        : MaxFileBytes;
}

/// <summary>
/// One immutable identity needed to reconstruct a coding result. Git submodules
/// use the path and commit SHA. LFS objects use the repository path and object
/// id. Entries are sorted before the envelope digest is calculated.
/// </summary>
public sealed record ResultDependencyIdentity(string Path, string ObjectId);

/// <summary>
/// Immutable coding result handed from a Remote Coding Executor to the Task
/// Server. Exactly one of <see cref="ImmutableRemoteRef"/> and
/// <see cref="SourceBundleDigest"/> must be present.
/// </summary>
public sealed record ImmutableResultEnvelope(
    string RepositoryId,
    string SourceRunAttemptId,
    string BaseSha,
    string ResultSha,
    string? ImmutableRemoteRef,
    string? SourceBundleDigest,
    string ArtifactManifestDigest,
    IReadOnlyList<ResultDependencyIdentity>? Submodules = null,
    IReadOnlyList<ResultDependencyIdentity>? LfsObjects = null,
    string? RepositoryUrl = null);

public sealed record ResultHandoffRequest(
    string RunnerId,
    string InstanceId,
    string LeaseId,
    long Fence,
    long Sequence,
    string IdempotencyKey,
    string EnvelopeDigest,
    ImmutableResultEnvelope Envelope);

public sealed record ResultHandoffAck(
    string RunId,
    long AcknowledgedSequence,
    string EnvelopeDigest,
    string State,
    DateTime AcknowledgedAt,
    DateTime RetainUntil,
    bool Replay);

public sealed record ResultHandoffDto(
    string RunId,
    ImmutableResultEnvelope Envelope,
    string EnvelopeDigest,
    long AcknowledgedSequence,
    DateTime AcknowledgedAt,
    DateTime RetainUntil);

public sealed record RunnerOutboxStatusRequest(
    string InstanceId,
    long LastSequence,
    long LastAcknowledgedSequence,
    int BacklogCount,
    long? OldestUnacknowledgedSequence,
    string FinalHandoffState,
    string? RunId,
    string? EnvelopeDigest,
    DateTime ObservedAt);

public sealed record RunnerOutboxStatusDto(
    string RunnerId,
    string InstanceId,
    long LastSequence,
    long LastAcknowledgedSequence,
    int BacklogCount,
    long? OldestUnacknowledgedSequence,
    string FinalHandoffState,
    string? RunId,
    string? EnvelopeDigest,
    DateTime ObservedAt);

public sealed record ArtifactContentDto(
    string ArtifactId,
    string RunId,
    string Name,
    string MediaType,
    string Sha256,
    string ContentBase64,
    long SizeBytes,
    string? SourcePath = null,
    bool PointerOnly = false);

/// <summary>
/// Application-owned Result finalization state for one completed core run.
/// <see cref="Retryable"/> keeps only the post-core summary step open;
/// <see cref="Degraded"/> is terminal and reviewable after the bounded summary
/// budget is exhausted.
/// </summary>
public enum ResultFinalizationStatus
{
    None,
    Retryable,
    Ready,
    Degraded,
}

public sealed record ResultFinalizationRequest(
    string RunnerId,
    string InstanceId,
    string LeaseId,
    long Fence,
    int Attempt,
    string IdempotencyKey);

public sealed record ResultFinalizationDto(
    string RunId,
    ResultFinalizationStatus Status,
    int Attempt,
    int MaxAttempts,
    string? ArtifactId,
    string? ArtifactSha256,
    string? Error,
    DateTime UpdatedAt);

public sealed record TaskHistoryDto(
    TaskDto Task,
    IReadOnlyList<RunDto> Runs,
    IReadOnlyList<EventDto> Events,
    IReadOnlyList<ArtifactDto> Artifacts,
    IReadOnlyList<AuditRecordDto> Audit,
    long LastCursor,
    ResultFinalizationDto? ResultFinalization = null);

public sealed record AuditRecordDto(
    long Sequence,
    DateTime OccurredAt,
    string ActorId,
    string Action,
    string TargetType,
    string TargetId,
    string DetailJson);

public static class LifecycleEventKinds
{
    public const string AgentMessage = "agent.message";
    public const string ToolTrace = "tool.trace";
    public const string RunnerTrace = "runner.trace";
    public const string ProtocolUnknownFrame = "runner.protocol.unknown-frame";
    public const string RunCompleted = "lifecycle.run-completed";
    public const string PostProcessingCompleted = "lifecycle.post-processing-completed";
    public const string ResultFinalizationRetryable = "lifecycle.result-finalization-retryable";
    public const string ResultFinalizationReady = "lifecycle.result-finalization-ready";
    public const string ResultFinalizationDegraded = "lifecycle.result-finalization-degraded";
    public const string ReviewCompleted = "lifecycle.review-completed";
    public const string Reissued = "lifecycle.reissued";
    public const string TerminalHandoff = "lifecycle.terminal-handoff";
    public const string RunnerDisconnected = "lifecycle.runner-disconnected";
    public const string RunnerReconnected = "lifecycle.runner-reconnected";
    public const string TaskServerUnavailable = "lifecycle.task-server-unavailable";
    public const string ProcessUnknown = "lifecycle.process-unknown";
    public const string RunnerUnavailable = "lifecycle.runner-unavailable";
    public const string NoOverlapProven = "lifecycle.no-overlap-proven";
}
