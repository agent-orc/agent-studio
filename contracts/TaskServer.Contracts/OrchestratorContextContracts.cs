using System.Text.Json.Serialization;

namespace AgentStudio.TaskServer.Contracts;

public static class OrchestratorContextKinds
{
    public const string Project = "project";
    public const string Task = "task";
    public const string Workbench = "workbench";
}

public static class OrchestratorContextVisibilityPolicy
{
    /// <summary>
    /// Only task contexts hide on archive. A Dossier (workbench) context has
    /// no task-server-owned lifecycle row to key off - its descriptor lives in
    /// the Studio-owned repository checkout, not this store - so it stays
    /// permanently visible, the same as a project context.
    /// </summary>
    public static bool IsHidden(string kind, string? taskState)
        => string.Equals(kind, OrchestratorContextKinds.Task, StringComparison.Ordinal)
           && string.Equals(taskState, "7-archive", StringComparison.Ordinal);
}

/// <summary>
/// Operator archive decisions for an orchestrator chat context. Archiving is a
/// display marker only: it never deletes turns, and a new turn clears it. It is
/// independent of <see cref="OrchestratorContextVisibilityPolicy"/>, which
/// hides task contexts whose task reached <c>7-archive</c>.
/// </summary>
public static class OrchestratorContextArchivePolicy
{
    public const string RuntimeActive = "active";
    public const string RuntimeQueued = "queued";

    /// <summary>
    /// Only project, task, and workbench contexts are archivable. The global
    /// context is a singleton surface, so it has nothing to archive.
    /// </summary>
    public static bool IsArchivableKind(string? kind)
        => kind is OrchestratorContextKinds.Project
            or OrchestratorContextKinds.Task
            or OrchestratorContextKinds.Workbench;

    /// <summary>
    /// A context with a running or queued turn cannot be archived: the turn
    /// would immediately unarchive it again and the operator would lose sight
    /// of live work. Idle, parked, completed, and failed contexts are archivable.
    /// </summary>
    public static bool CanArchive(string? runtimeStatus)
        => !string.Equals(runtimeStatus, RuntimeActive, StringComparison.Ordinal)
           && !string.Equals(runtimeStatus, RuntimeQueued, StringComparison.Ordinal);

    /// <summary>Unarchiving is always allowed; archiving follows <see cref="CanArchive"/>.</summary>
    public static bool CanSetArchived(bool archived, string? runtimeStatus)
        => !archived || CanArchive(runtimeStatus);

    /// <summary>
    /// The archive marker after an archive-state request: keep an existing
    /// marker when archiving again (idempotent), stamp <paramref name="now"/>
    /// on a fresh archive, and clear it on unarchive.
    /// </summary>
    public static DateTime? NextArchivedAt(DateTime? current, bool archived, DateTime now)
        => archived ? current ?? now : null;
}

public sealed record OrchestratorContextDto(
    string ContextKey,
    string Kind,
    string ProjectId,
    string ProjectName,
    string? TaskId,
    string? TaskKey,
    string Summary,
    DateTime CreatedAt,
    DateTime UpdatedAt,
    DateTime? HiddenAt,
    long TurnCount,
    string? Model = null,
    long CumulativeInputTokens = 0,
    long CumulativeOutputTokens = 0,
    long CumulativeCacheReadTokens = 0,
    long CumulativeCacheCreationTokens = 0,
    string? WorkbenchKey = null,
    DateTime? ArchivedAt = null);

public sealed record OrchestratorContextListResponse(
    IReadOnlyList<OrchestratorContextDto> Contexts);

public sealed record OrchestratorContextSourceReceiptDto(
    string SourceId,
    string Kind,
    string? Revision,
    string? Sha256,
    string Freshness,
    int IncludedCharacters,
    int EstimatedTokens,
    string Status,
    string? Reason = null);

public sealed record OrchestratorContextBudgetReceiptDto(
    int AutomaticSoftCapTokens,
    int AutomaticHardCapTokens,
    int TotalHardCapTokens,
    int EstimatedIncludedTokens);

public sealed record OrchestratorContextReceiptDto(
    string ReceiptId,
    string UserTurnId,
    string ContextKey,
    DateTime CapturedAt,
    OrchestratorContextBudgetReceiptDto Budget,
    IReadOnlyList<OrchestratorContextSourceReceiptDto> Sources);

public sealed record OrchestratorContextTokenUsageDto(
    string? Model,
    long InputTokens,
    long OutputTokens,
    long CacheReadTokens,
    long CacheCreationTokens);

public sealed record OrchestratorChatMetadataDto(
    string? Model,
    string? Effort,
    string? ProviderThreadId,
    string? Host,
    DateTime? QueuedAt,
    DateTime? StartedAt,
    DateTime? FinishedAt,
    long? InputTokens,
    long? CachedInputTokens,
    long? OutputTokens,
    long? ReasoningTokens,
    decimal? Cost,
    string? Currency,
    string? PriceCatalogueVersion)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Status { get; init; }
    public DateTime? FirstEventAt { get; init; }
    public DateTime? FirstTextAt { get; init; }
}

public sealed record OrchestratorContextAttachmentDto(
    string Alt,
    string RelativePath);

/// <summary>
/// A handover between team members (AGT-5102). On a member reply it is the
/// offer the person can confirm; on the next user turn it is the confirmed
/// handover. The handles and names keep the divider readable after a rename.
/// </summary>
public sealed record OrchestratorChatHandoverDto(
    string FromInstanceId,
    string ToInstanceId,
    string Reason,
    string Summary)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? FromHandle { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? FromName { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ToHandle { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ToName { get; init; }
    /// <summary>The retired member the reply named when the offer went to its successor instead.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RetiredHandle { get; init; }
}

public sealed record OrchestratorChatDecisionDto(string Id, string Mode, string? LeadHandle, string? Question);

/// <summary>A structured question a reply asked (CH-9), with 2 to 6 options.</summary>
public sealed record OrchestratorChatQuestionDto(
    string Id, string Question, IReadOnlyList<OrchestratorChatQuestionOptionDto> Options, bool AllowOther);

public sealed record OrchestratorChatQuestionOptionDto(string Id, string Label, string? Detail, bool Recommended);

/// <summary>The answer a user turn gave to a question (CH-9): an option id or free text.</summary>
public sealed record OrchestratorChatQuestionAnswerDto(string QuestionId, string? OptionId, string? Text);

public sealed record OrchestratorContextTurnDto(
    string TurnId,
    DateTime CreatedAt,
    string Role,
    string Body,
    string? Model = null,
    OrchestratorContextTokenUsageDto? TokenUsage = null,
    string? ErrorMessage = null,
    string? ErrorDetail = null,
    IReadOnlyList<OrchestratorContextAttachmentDto>? Attachments = null,
    OrchestratorContextReceiptDto? Receipt = null,
    OrchestratorChatMetadataDto? Metadata = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? MemberInstanceId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? MemberHandle { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? MemberName { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? MemberRole { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RecipientReason { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RunId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public OrchestratorChatHandoverDto? Handover { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<OrchestratorChatDecisionDto>? Decisions { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public OrchestratorChatNotesReceiptDto? Noted { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public OrchestratorChatQuestionDto? Question { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public OrchestratorChatQuestionAnswerDto? Answer { get; init; }
    /// <summary>True on the reply of an artifact turn, which ran outside the conversation's session (AGT-5437).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ArtifactTurn { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<OrchestratorChatArtifactDto>? Artifacts { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public OrchestratorChatVerdictDto? Verdict { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public OrchestratorChatMarkDto? Mark { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public OrchestratorChatOpinionDto? Opinion { get; init; }
    /// <summary>JSON of the navigation context and context envelope a user turn was sent with (AGT-5103).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SendContext { get; init; }
}

/// <summary>The position a team member's answer takes (AGT-5103).</summary>
public sealed record OrchestratorChatVerdictDto(string Position, string Stance, string? OptionId = null);

/// <summary>How certain a team member's answer in the morning round is, with the sources that carry it (AGT-5546).</summary>
public sealed record OrchestratorChatMarkDto(string Mark, IReadOnlyList<OrchestratorChatMarkSourceDto> Sources);

/// <summary>One source of a marked answer: its kind and its key or id, never a title.</summary>
public sealed record OrchestratorChatMarkSourceDto(string Kind, string Ref);

/// <summary>Links a turn to its second-opinion exchange (AGT-5103).</summary>
public sealed record OrchestratorChatOpinionDto(string Role, string QuestionTurnId, string? DecisionId = null, int Turns = 0);

/// <summary>One artifact a reply's turn wrote: a stored version, or why it was not stored.</summary>
public sealed record OrchestratorChatArtifactDto(string Name, int? Version, string? Kind, string? Rejection);

public sealed record OrchestratorChatNotesReceiptDto(
    string WorkspaceId, string InstanceId, IReadOnlyList<string> NoteIds);

public sealed record OrchestratorContextTranscriptResponse(
    OrchestratorContextDto Context,
    IReadOnlyList<OrchestratorContextTurnDto> Turns);

/// <summary>
/// Operator archive toggle for one orchestrator context, addressed by its
/// canonical key (<c>project:{name}</c>, <c>task:{name}/{key}</c>, or
/// <c>workbench:{name}/{key}</c>).
/// </summary>
public sealed record SetOrchestratorContextArchivedRequest(
    string ContextKey,
    bool Archived);

public sealed record AppendOrchestratorContextTurnRequest(
    OrchestratorContextTurnDto Turn);

public sealed record ImportLegacyOrchestratorChatRequest(
    string SourceSha256,
    IReadOnlyList<OrchestratorContextTurnDto> Turns);

public sealed record ImportLegacyOrchestratorChatResponse(
    string ContextKey,
    int Imported,
    int AlreadyPresent,
    int Rejected);
