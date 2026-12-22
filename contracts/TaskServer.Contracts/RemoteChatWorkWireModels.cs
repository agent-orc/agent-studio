using System.Text.Json.Serialization;

namespace AgentStudio.TaskServer.Contracts.RunnerWire;

public static class RemoteChatWorkKinds
{
    public const string Inspect = "project-chat-inspect";
    public const string Turn = "project-chat-turn";
}

public static class RemoteChatWorkClaimStatuses
{
    public const string Claimed = "claimed";
    public const string Empty = "empty";
}

public sealed record RemoteChatWorkClaimRequest(
    string RunnerId,
    string RunnerName,
    string Hostname,
    string? CapabilityInstanceId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    bool CaptureUsage = false);

public sealed record RemoteChatWorkClaimResponse(
    string Status,
    RemoteChatWorkItem? Work = null,
    string? Message = null);

public sealed record RemoteChatWorkItem(
    string WorkId,
    string ClaimToken,
    string Kind,
    string ProjectId,
    string ProjectName,
    string RepositoryUrl,
    string DefaultBranch,
    string? Prompt,
    string? Model,
    string? ThinkingLevel,
    DateTime CreatedAt,
    DateTime ClaimExpiresAt,
    string? CliType = null,
    string? ConfiguredCliType = null,
    string? ConfiguredModel = null,
    string? QuotaFallbackReason = null, string? UsageGrant = null,
    // AGT-5165: the turn may write artifacts into a fresh scratch folder. Older runners ignore it.
    bool Artifacts = false);

public sealed record RemoteChatWorkRenewRequest(
    string WorkId,
    string ClaimToken,
    string RunnerId,
    bool Heavy = false,
    double? CpuPercent = null);

/// <summary>Best-effort live output for a single fenced claim. Completion carries the full answer.</summary>
public sealed record RemoteChatWorkProgressRequest(
    string WorkId,
    string ClaimToken,
    string RunnerId,
    long Batch,
    IReadOnlyList<RemoteChatProgressEvent> Events);

public sealed record RemoteChatProgressEvent(
    string Type,
    DateTime At,
    string Label,
    string? StepId = null,
    string? Kind = null,
    string? Text = null,
    bool Failed = false);

public sealed record RemoteChatWorkCompletionRequest(
    string WorkId,
    string ClaimToken,
    string RunnerId,
    bool Success,
    string? ReplyText,
    string? Model,
    OrchestratorTokenUsage? TokenUsage,
    string? ErrorMessage,
    ChatExecutionContext? ExecutionContext,
    string? CliType = null,
    string? ConfiguredCliType = null,
    string? ConfiguredModel = null,
    string? QuotaFallbackReason = null,
    string? ProviderThreadId = null,
    DateTime? FirstEventAt = null,
    DateTime? FirstTextAt = null,
    // AGT-5165: what a successful artifact turn wrote into its scratch folder, or why it was not taken.
    IReadOnlyList<ChatArtifactUpload>? Artifacts = null);

public sealed record ChatExecutionContext(
    string ExecutionKind,
    string HostName,
    string? RepoPath,
    string? Branch,
    string? HeadSha,
    string State,
    DateTime CapturedAt);

/// <summary>Token usage for a single orchestrator or one-shot LLM call.</summary>
public record OrchestratorTokenUsage
{
    public string? Model { get; init; }
    public int InputTokens { get; init; }
    public int OutputTokens { get; init; }
    public int CacheReadTokens { get; init; }
    public int CacheCreationTokens { get; init; }
    /// <summary>Subset of output tokens spent on reasoning, when reported.</summary>
    public int? ReasoningTokens { get; init; }
    /// <summary>
    /// True when the provider's raw input counter included cached tokens,
    /// false when input and cache-read were reported separately, and null for
    /// legacy rows that predate provider-semantics provenance.
    /// </summary>
    public bool? InputIncludesCached { get; init; }
    public string? UsageNormalization { get; init; }
    /// <summary>
    /// Effective reasoning / thinking level of the call, when the caller knows
    /// it (AGT-2811). Null keeps legacy rows readable as "level unknown".
    /// </summary>
    public string? ThinkingLevel { get; init; }
    /// <summary>Coding launch provenance: resumed or fresh; null when unrecorded.</summary>
    public string? SessionMode { get; init; }
    /// <summary>CLI that made the call, when the writer knows it (AGT-2986).</summary>
    public string? CliType { get; init; }
    /// <summary>
    /// Host that executed the call: a remote runner id or <c>local</c>.
    /// Null keeps legacy rows readable; readers derive a host from the
    /// participant id (when projecting usage).
    /// </summary>
    public string? Host { get; init; }
    /// <summary>The model pinned for the run when it differs from observed usage.</summary>
    public string? PinnedModel { get; init; }
    /// <summary>True when provider usage identified a model other than the pin.</summary>
    public bool ModelMismatch { get; init; }
    public DateTime? FirstEventAt { get; init; }
    public DateTime? FirstTextAt { get; init; }
}
