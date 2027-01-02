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
    RemoteChatSessionTurn? Session = null,
    // AGT-5165: the turn may write artifacts into a fresh scratch folder. Older runners ignore it.
    bool Artifacts = false);

/// <summary>
/// Session form of a remote chat turn (E1). The Runner keeps one CLI session per
/// <see cref="ConversationKey"/>. A new session gets the item's full prompt; a later
/// turn gets <see cref="UserText"/> while <see cref="ContextHash"/> is unchanged and
/// <see cref="RefreshPrompt"/> otherwise. <see cref="ArtifactNotes"/> are the conversation's
/// recent artifact turns; a session is told once about each one it did not see.
/// A Runner without sessions ignores this.
/// </summary>
public sealed record RemoteChatSessionTurn(
    string ConversationKey,
    string ContextHash,
    string RefreshPrompt,
    string UserText,
    IReadOnlyList<ChatArtifactNote>? ArtifactNotes = null);

/// <summary>What an open session is told about one artifact turn, which ran outside it (AGT-5437).</summary>
public sealed record ChatArtifactNote(string TurnId, string Text);

/// <summary>
/// Keeps a claim alive. During a session turn the Runner renews every 250 ms and
/// reports the session's steer capability and follow-up deliveries in <see cref="Session"/>.
/// </summary>
public sealed record RemoteChatWorkRenewRequest(
    string WorkId,
    string ClaimToken,
    string RunnerId,
    bool Heavy = false,
    double? CpuPercent = null,
    RemoteChatSessionState? Session = null);

/// <summary>The running turn's session: whether it steers, and delivery reports since the last renew.</summary>
public sealed record RemoteChatSessionState(
    bool Steer,
    IReadOnlyList<ChatFollowUpReport>? Deliveries = null);

/// <summary>One follow-up's delivery state, one of <see cref="ChatFollowUpDeliveryStates"/>.</summary>
public sealed record ChatFollowUpReport(string Id, string State, string? Reason = null);

/// <summary>
/// Answer of the renew route: <see cref="Stop"/> asks the Runner to interrupt the
/// turn, <see cref="FollowUps"/> are messages to steer into it.
/// </summary>
public sealed record RemoteChatWorkRenewResponse(
    bool Renewed,
    bool Stop = false,
    IReadOnlyList<RemoteChatFollowUpSignal>? FollowUps = null);

/// <summary>A message the person sent with Enter while the remote turn runs.</summary>
public sealed record RemoteChatFollowUpSignal(string Id, string Text);

/// <summary>Delivery states of a chat follow-up (CH-6 and TM-12), as the composer shows them.</summary>
public static class ChatFollowUpDeliveryStates
{
    /// <summary>Waits in Studio's queue and goes out as the next turn.</summary>
    public const string Queued = "queued";
    /// <summary>Handed to the running turn's CLI session; the running turn answers it.</summary>
    public const string InTurn = "in-turn";
    /// <summary>The CLI read it. The message moves into the transcript.</summary>
    public const string Delivered = "delivered";
    /// <summary>The session ended before the CLI read it; the text is kept for Send again.</summary>
    public const string NotDelivered = "not-delivered";
}

/// <summary>
/// Prompt forms of a chat turn in an open CLI session (E1), shared by the
/// workstation runtime and the Runner. The first turn of a session sends the
/// complete prompt, which carries the transcript continuity. Later turns send
/// the new message, with member instructions and context evidence again when
/// either changed.
/// </summary>
public static class ChatSessionPrompts
{
    public static string ContextHash(string grounds, string? memberInstructions)
        => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes((memberInstructions ?? "") + "\u0000" + grounds)));

    public static string Refresh(string grounds, string? memberInstructions, string userText)
    {
        var member = memberInstructions is null ? "" : $"=== CURRENT MEMBER INSTRUCTIONS ===\n{memberInstructions}\n\n";
        return member + $"=== CURRENT CONTEXT EVIDENCE (supersedes earlier evidence) ===\n{grounds}\n"
               + $"=== USER MESSAGE ===\n{userText}";
    }

    public static string Select(bool fresh, string? sessionHash, string contextHash,
        string fullPrompt, string refreshPrompt, string userText)
        => fresh ? fullPrompt : sessionHash == contextHash ? userText : refreshPrompt;

    /// <summary>
    /// Puts the notes about artifact turns in front of a later turn's prompt. A bare message gets
    /// its header, so the CLI can tell the notes from what the person wrote.
    /// </summary>
    public static string WithArtifactNotes(string prompt, IReadOnlyList<ChatArtifactNote> notes, string userText)
        => notes.Count == 0 ? prompt
            : "=== ARTIFACT TURNS SINCE YOUR LAST ANSWER (each ran in its own process) ===\n"
              + string.Join("\n", notes.Select(note => note.Text)) + "\n\n"
              + (prompt == userText ? "=== USER MESSAGE ===\n" : "") + prompt;
}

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
    RemoteChatSessionState? Session = null,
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
    /// <summary>True when the receipt writer already took the earlier runs of the conversation off these counters.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? CountsOnlyAdded { get; init; }
    /// <summary>Set by the ledger reader when this record restates an earlier run of its conversation, or is restated itself.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ContinuedUsage? Continued { get; init; }
}

/// <summary>
/// How one usage record of a continued conversation is counted. A record that
/// holds the tokens of the run before it counts with the difference only; the
/// counters it was written with stay here. Derived on read, never persisted.
/// </summary>
/// <param name="Recorded">The counters as recorded when this record was reduced; null when it counts in full.</param>
/// <param name="ContainedInLater">True when the next run of the conversation holds this record once more.</param>
public sealed record ContinuedUsage(RecordedUsage? Recorded, bool ContainedInLater);

/// <summary>The four token counters of a usage record as its CLI reported them.</summary>
public sealed record RecordedUsage(long InputTokens, long OutputTokens, long CacheReadTokens, long CacheCreationTokens);
