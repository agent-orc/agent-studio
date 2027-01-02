namespace AgentStudio.Shared;

/// <summary>
/// Body for <c>POST /api/tasks/{id}/review-evidence/{evidenceId}/follow-up</c>.
/// Optional title override; the endpoint defaults to the finding's title when
/// omitted. The created task is queued in the same project as the source job
/// and lands in <c>1-preparation</c>; the user promotes it to <c>2-ready</c>
/// when they want auto-pickup to run it.
/// </summary>
public record CreateFollowupFromEvidenceRequest
{
    public string? Title { get; init; }
    public string? TargetState { get; init; }
}

/// <summary>
/// Response shape for the follow-up endpoint. <c>JobId</c> remains the
/// storage slug for backwards compatibility; <c>TaskKey</c> is the stable,
/// globally resolvable reference clients should put in links.
/// </summary>
public record CreateFollowupFromEvidenceResponse
{
    public string JobId { get; init; } = "";
    public string? TaskKey { get; init; }
    public string TargetState { get; init; } = TaskStates.Preparation;
}

/// <summary>
/// Body for <c>POST /api/tasks/{id}/external-completion</c>. Reconciles a task
/// that was completed outside the runner (operator chat, external agent, a
/// remote host) in one atomic call, per
/// <c>docs/concepts/out-of-band-task-completion.md</c> §3: writes
/// <c>status.md</c> + <c>results/deliverables.md</c>, terminalizes
/// <c>lifecycle.json</c>, appends an <c>external</c> timeline entry, moves the
/// lane, and commits the workspace evidence.
/// </summary>
public record ExternalCompletionRequest
{
    /// <summary>Result summary that replaces the stale <c>status.md</c> text. Required.</summary>
    public string? Summary { get; init; }
    /// <summary>Externally produced HTML report for an installation assignment.</summary>
    public string? AssignmentReportHtml { get; init; }
    /// <summary>What was delivered and where (repo paths + commits, or URLs).</summary>
    public List<ExternalDeliverable>? Deliverables { get; init; }
    /// <summary>Who or which channel did the work (operator name, agent id, "chat", ...).</summary>
    public string? Source { get; init; }
    /// <summary>
    /// Optional destination lane. Defaults to <c>5-human-review</c> (the card
    /// still gets a quick operator confirmation). Must be a valid
    /// <see cref="TaskStates"/> value.
    /// </summary>
    public string? TargetState { get; init; }
    /// <summary>
    /// Optional open checklist items that require operator action. Remote
    /// runners use this when a worktree could not be secured and therefore
    /// remains on its host.
    /// </summary>
    public List<string>? GateItems { get; init; }

    /// <summary>
    /// AGT-2220: the full 40-character commit SHA this completion claims was
    /// delivered into the target repository. The backend re-verifies it against
    /// git; a coding-mode card without a provable SHA is never stamped
    /// completed. Prose in <see cref="Summary"/> is not proof.
    /// </summary>
    public string? ResultSha { get; init; }

    /// <summary>
    /// AGT-2220: the ref in the target repository that is expected to carry
    /// <see cref="ResultSha"/> (branch name or full ref). Optional - without it
    /// the SHA is searched across all remote refs.
    /// </summary>
    public string? ResultRef { get; init; }

    /// <summary>
    /// Pickup base for this delivery attempt. A result equal to this SHA is an
    /// empty delivery and is rejected before any completion evidence is written.
    /// </summary>
    public string? BaseSha { get; init; }
}

/// <summary>One delivered artifact recorded in <c>results/deliverables.md</c>.</summary>
public record ExternalDeliverable
{
    /// <summary>Repo-relative path (with an optional <c>@sha</c> commit hint) of the delivered artifact.</summary>
    public string? Path { get; init; }
    /// <summary>External URL when the deliverable lives outside the repo.</summary>
    public string? Url { get; init; }
    /// <summary>Free-form note about this deliverable.</summary>
    public string? Note { get; init; }
}

/// <summary>Typed outcome of the external-completion service, mapped to HTTP by the endpoint.</summary>
public enum ExternalCompletionStatus
{
    Success,
    NotFound,
    InvalidRequest,
    MoveConflict,
    MoveFailed,

    /// <summary>The claimed result is identical to the attempt base.</summary>
    NoDelivery,

    /// <summary>
    /// AGT-2220: the claimed delivery could not be proven against the target
    /// repository. No completion stamp was written; the card was routed to an
    /// honest <c>unverified-delivery</c> state instead.
    /// </summary>
    UnverifiedDelivery
}

/// <summary>
/// Result of an external-completion attempt. <see cref="TargetState"/> and
/// <see cref="EvidenceCommitSha"/> are populated only on
/// <see cref="ExternalCompletionStatus.Success"/>.
/// </summary>
public record ExternalCompletionOutcome(
    ExternalCompletionStatus Status,
    string? Message = null,
    string? JobId = null,
    string? TargetState = null,
    string? EvidenceCommitSha = null);

/// <summary>200 body for <c>POST /api/tasks/{id}/external-completion</c>.</summary>
public record ExternalCompletionResponse
{
    public string JobId { get; init; } = "";
    public string TargetState { get; init; } = TaskStates.HumanReview;
    public string Source { get; init; } = "";
    /// <summary>Short SHA of the workspace evidence commit, or null when nothing was committed.</summary>
    public string? EvidenceCommitSha { get; init; }
}

public record MoveJobRequest
{
    /// <summary>Optional compare-and-swap fence for API orchestration clients.</summary>
    public string? ExpectedSourceState { get; init; }
    /// <summary>Refuse a move once any run attempt or session has started.</summary>
    public bool RequireUnstarted { get; init; }
    /// <summary>Saved Packer receipt authorizing archival of an untouched recut member.</summary>
    public string? DispatchRecutId { get; init; }
    public string TargetState { get; init; } = "";
    /// <summary>Findings and owner note explicitly chosen for an Escalated to Ready reissue.</summary>
    public OperatorReissueInstructions? ReissueInstructions { get; init; }
    /// <summary>Explicit handling of a live remote attempt when leaving Progress: revoke or steer.</summary>
    public string? RunIntent { get; init; }
    /// <summary>
    /// Legacy completion exception for a code-free deliverable with a written
    /// reason. A repository change still requires integration.
    /// </summary>
    public bool OperatorOverride { get; init; }
    /// <summary>Owner-only, one-card archive override with a written reason.</summary>
    public bool ArchiveOverride { get; init; }
    /// <summary>Explicitly withdraw this card from its active batch before leaving Auto Review.</summary>
    public bool WithdrawFromBatch { get; init; }

    /// <summary>
    /// Optional operator rationale for the lane move. It is persisted on the
    /// timeline and, for a requeue out of a decision lane, on the fresh
    /// review-attempt epoch boundary.
    /// </summary>
    public string? Reason { get; init; }

    /// <summary>
    /// Optional 0-based insertion slot in the target lane. When supplied,
    /// the move pins the dropped job to that position and rewrites every
    /// other job's <c>order</c> in the same lane + project so the
    /// resulting sequence is stable. <c>null</c> preserves the legacy
    /// behaviour: the folder moves and the job keeps whatever <c>order</c>
    /// value it had in the source lane.
    /// </summary>
    public int? TargetIndex { get; init; }
}

public enum MoveJobStatus
{
    Success,
    NotFound,
    TargetFolderExists,
    DirectoryLocked,
    Failure,
    PendingIntentSupersedeFailed,
    SourceStateMismatch,
    IntegrationFailed,
    /// <summary>An operator move would take a member of an active batch out of Auto Review (AGT-3719).</summary>
    ActiveBatchMember,
    MagazinePublicationRefused,
    DesignDecisionRequired,
    /// <summary>An archive override from an actor nothing admitted, or without a usable reason (AGT-5883).</summary>
    ArchiveOverrideRefused
}

public sealed record TaskDesignDecision(string Id, string Kind, string Question, string? Choice, bool BlocksAcceptance)
{
    public string Message => BlocksAcceptance
        ? $"Design decision {Id} ({Kind}) must be resolved before acceptance."
        : $"Design decision {Id} ({Kind}) was resolved with {Choice}.";
}

public record OperatorReissueInstructions
{
    public IReadOnlyList<string> Findings { get; init; } = [];
    public string? Note { get; init; }
}

/// <summary>
/// Result of a <c>TaskStateMachine.MoveJob</c>
/// call. <paramref name="NewFolderPath"/> is populated only on
/// <see cref="MoveJobStatus.Success"/> and carries the absolute path of the
/// post-move job folder. Callers that want to write into the moved folder
/// (chat-log line, follow-up file) MUST use this rather than re-finding the
/// job through the scanner — the cache may not yet reflect the move, and
/// a stale path would silently recreate the source folder on first write.
/// </summary>
public record MoveJobOutcome(MoveJobStatus Status, string? Message = null, string? NewFolderPath = null)
{
    /// <summary>The batch named by an <see cref="MoveJobStatus.ActiveBatchMember"/> refusal.</summary>
    public AgentStudio.Shared.ActiveBatchMembership? ActiveBatch { get; init; }
    /// <summary>The exact content evidence that refused completion, including concern provenance.</summary>
    public AgentStudio.Shared.CompletionContentFacts? ContentReview { get; init; }
    public TaskDesignDecision? DesignDecision { get; init; }
    public string? UncoveredPublication { get; init; }
    /// <summary>
    /// What a successful move could not do, in one sentence for the person who
    /// moved the card (AGT-5487). Null for an ordinary move.
    /// </summary>
    public string? Notice { get; init; }
    /// <summary>
    /// AGT-5318: the lane-entry instant the move wrote, under the lane lock.
    /// Orders the provenance anchors of one card that are written after the answer.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public DateTime? EnteredLaneAtUtc { get; init; }
}

/// <summary>Result of <c>POST /api/tasks/{id}/restore-from-failed-pickup</c>.</summary>
public enum RestoreFromFailedPickupStatus
{
    /// <summary>Folder was restored into the target lane under the resolved slug.</summary>
    Success,
    /// <summary>Slug is not in <c>3a-failed-pickup</c>: either it does not exist
    /// or it has already been restored. Distinguished from <see cref="NotFound"/>
    /// by the caller (the endpoint maps <c>NotFound</c> to 404 and <c>NoOp</c>
    /// to 200 with a status payload so the call is idempotent).</summary>
    NoOp,
    /// <summary>No folder with this slug exists in <c>3a-failed-pickup</c>.</summary>
    NotFound,
    /// <summary>A folder with the resolved slug already exists in the target lane.</summary>
    TargetFolderExists,
    /// <summary>The slug did not match the dead-letter shape <c>&lt;original&gt;-pickup-failed-&lt;yyyy-mm-dd&gt;</c>.</summary>
    InvalidSlug,
    /// <summary>Filesystem operation failed unexpectedly.</summary>
    Failure
}

/// <summary>Outcome of a <c>POST /api/tasks/{id}/restore-from-failed-pickup</c> call.
/// On <see cref="RestoreFromFailedPickupStatus.Success"/> the caller can read
/// <see cref="RestoredSlug"/> (the slug the folder now lives under) and
/// <see cref="OriginalSlug"/> (the slug parsed back from the dead-letter name).</summary>
public record RestoreFromFailedPickupOutcome(
    RestoreFromFailedPickupStatus Status,
    string? RestoredSlug = null,
    string? OriginalSlug = null,
    string? SourceSlug = null,
    string? Message = null);

/// <summary>Body for <c>POST /api/tasks/{id}/restore-from-failed-pickup</c>.
/// Body is optional; defaults to restoring the original slug.</summary>
public record RestoreFromFailedPickupRequest
{
    /// <summary>When <c>true</c>, keep the <c>-pickup-failed-&lt;utc&gt;</c>
    /// suffix on the restored folder. Default <c>false</c>: strip the suffix
    /// so the slug matches the pre-dead-letter name.</summary>
    public bool KeepDeadLetterSlug { get; init; }
}

/// <summary>
/// Per-item entry for <c>POST /api/tasks/batch-move</c>. Each item names
/// the job, the watch path that disambiguates a slug that lives in two
/// workspaces, the target lane, and an optional 0-based insertion slot
/// (<see cref="MoveJobRequest.TargetIndex"/>). Items are processed
/// independently by a background job: a failure on one item does not roll
/// back items that already moved. The endpoint returns a job handle and the
/// caller reads progress from <c>GET /api/tasks/batch-move/{batchId}</c>.
/// </summary>
public record BatchMoveItem
{
    public string JobId { get; init; } = "";
    public string? WatchPath { get; init; }
    public string TargetState { get; init; } = "";
    public int? TargetIndex { get; init; }
    public string? Reason { get; init; }
    /// <summary>Explicit disposition of a live remote attempt for this item.</summary>
    public string? RunIntent { get; init; }
    /// <summary>
    /// Card revision the caller previewed (AGT-4309). When set, the move applies
    /// only if the card still has this revision inside the lane lock; otherwise
    /// the item is <c>skipped</c>. Older callers omit it and keep the unguarded move.
    /// </summary>
    public string? ExpectedRevision { get; init; }
    /// <summary>Caller correlation (for example the desk occurrence id) echoed in the item receipt.</summary>
    public string? Correlation { get; init; }
}

public record BatchMoveRequest
{
    public List<BatchMoveItem> Items { get; init; } = [];
    /// <summary>
    /// Optional caller key (AGT-4309). Resubmitting the same key by the same actor
    /// returns the job it already queued instead of queuing the moves again.
    /// </summary>
    public string? IdempotencyKey { get; init; }
}

/// <summary>
/// Per-item outcome string for the batch-move response:
/// <list type="bullet">
/// <item><description><c>moved</c>: folder transitioned to the target lane.</description></item>
/// <item><description><c>not-found</c>: no job folder matched the (jobId, watchPath) pair.</description></item>
/// <item><description><c>conflict</c>: a non-recoverable target path conflict blocked the move.</description></item>
/// <item><description><c>rejected</c>: invalid input (unknown lane name, empty jobId, etc.).</description></item>
/// <item><description><c>refused</c>: the card is a member of an active batch; the message names the batch, its phase and its other members.</description></item>
/// <item><description><c>failed</c>: an unexpected IO error blocked the move.</description></item>
/// <item><description><c>skipped</c>: the card changed after the caller's preview (<see cref="BatchMoveItem.ExpectedRevision"/>).</description></item>
/// </list>
/// </summary>
/// <summary>Batch item statuses added for the previewed desk batch (AGT-4309).</summary>
public static class BatchMoveItemStatuses
{
    public const string Moved = "moved";
    public const string Skipped = "skipped";
    public const string RevisionChanged = "revision-changed";
}

public record BatchMoveItemResult
{
    public string JobId { get; init; } = "";
    public string Status { get; init; } = "";
    public string? Message { get; init; }
}

public record CreateTaskRequest
{
    public string? TriggeredBy { get; init; }

    // One-version compatibility for clients that still send removed fields.
    [System.Text.Json.Serialization.JsonExtensionData]
    public Dictionary<string, System.Text.Json.JsonElement>? CompatibilityFields { get; init; }
    public string Id { get; init; } = "";
    public string Title { get; init; } = "";
    public int Order { get; init; } = 999;
    public string Agent { get; init; } = "claude";
    public string? CreationSource { get; init; }
    public string? WaveId { get; init; }
    public IReadOnlyList<string> CitedPaths { get; init; } = [];
    public string? CreatedBy { get; init; }

    /// <summary>
    /// Preferred, path-free project handle: a short code / Kürzel (e.g.
    /// <c>ASS</c>) or a stable project id (<c>PROJ-NNN</c>). The server resolves
    /// it to the project's storage location, so the filesystem layout never
    /// travels over the wire. When set, this takes precedence over
    /// <see cref="WatchPath"/>.
    /// </summary>
    public string? Project { get; init; }

    /// <summary>
    /// Deprecated absolute filesystem path of the target project. Retained for
    /// legacy callers during the watchPath-encapsulation migration; new callers
    /// should send <see cref="Project"/> (Kürzel or <c>PROJ-NNN</c>) instead.
    /// Also accepts a <c>PROJ-NNN</c> id or short code, which is resolved
    /// server-side.
    /// </summary>
    public string WatchPath { get; init; } = "";
    public string? Summary { get; init; }
    public string? ShortVersion { get; init; }
    public string? PromptMarkdown { get; init; }
    public AgentStudio.TaskServer.Contracts.MagazineDeliverableRequest? MagazineDeliverable { get; init; }
    /// <summary>
    /// Optional structured delivery boundary used by requirement-fit review.
    /// Use <c>bounded-slice</c> for one independently shippable Dossier
    /// slice; omit it when the whole task body must be delivered together.
    /// </summary>
    public TaskAcceptanceScope? AcceptanceScope { get; init; }
    /// <summary>AGT-5422: optional loss and target; the server adds the start values.</summary>
    public SetImprovementRequest? Improvement { get; init; }
    public string? Model { get; init; }
    public string? ThinkingLevel { get; init; }
    /// <summary>
    /// Provenance for model qualification. Null preserves the legacy API rule
    /// that a supplied value is explicit; false means the UI merely
    /// materialized its default and qualification may replace it.
    /// </summary>
    public bool? ModelExplicit { get; init; }
    public bool? ThinkingLevelExplicit { get; init; }
    public string? TargetState { get; init; }
    /// <summary>Optional CLI backend (claude|codex|gemini). Defaults to claude when omitted.</summary>
    public string? CliType { get; init; }
    /// <summary>Card kind: <c>task</c> (default) or <c>decision</c>. See <see cref="TaskKinds"/>.</summary>
    public string? Kind { get; init; }

    /// <summary>
    /// AGT-2795: structured decision content (question, options, recommendation,
    /// decider, due date). Required and validated when <see cref="Kind"/> is
    /// <see cref="TaskKinds.Decision"/>; ignored for every other kind.
    /// </summary>
    public DecisionContent? Decision { get; init; }
    /// <summary>The one Dossier that owns this card and its source location.</summary>
    public TaskDossier? Dossier { get; init; }
    /// <summary>Execution mode: <c>coding</c> (default) | <c>planning</c> | <c>research</c> | <c>concept</c>. See <see cref="TaskModes"/>.</summary>
    public string? Mode { get; init; }
    /// <summary>Allow web search/fetch for this run. When null, defaults by mode (research = on, else off).</summary>
    public bool? AllowWebAccess { get; init; }
    /// <summary>Explicitly declare that the task is expected to have no delivery branch.</summary>
    public bool NoBranchExpected { get; init; }
    public bool? RequiresIntegration { get; init; }
    /// <summary>
    /// Optional client identity that owns the new job. When omitted, the
    /// endpoint falls back to the X-Client-Id header on the incoming
    /// request, then to <see cref="DefaultClientIdentity.Id"/>.
    /// </summary>
    public string? OwnerClientId { get; init; }

    /// <summary>
    /// When <c>true</c>, the new job is marked as an E2E test fixture and is
    /// hidden from the default kanban response. Used by Playwright specs that
    /// create real job folders to keep their fixtures out of the user's view
    /// on stable.
    /// </summary>
    public bool Fixture { get; init; }

    /// <summary>
    /// Structural classification (<c>bug</c>, <c>feature</c>, <c>chore</c>).
    /// Defaults to <see cref="TaskTypes.Chore"/> when omitted. Validated on
    /// the server and normalized via <see cref="TaskTypes.Normalize"/>; legacy
    /// <c>"user-story"</c> input maps to <see cref="TaskTypes.Feature"/>.
    /// </summary>
    public string? TaskType { get; init; }

    /// <summary>
    /// Optional tag ids to attach to the new job. Unknown ids are dropped
    /// silently; the registry is the source of truth for label and colour.
    /// </summary>
    public List<string>? Tags { get; init; }

    /// <summary>
    /// Affected surface/component supplied by task-creation clients. When
    /// present the server resolves the destination from project ownership
    /// metadata instead of assuming the navigation project owns the fix.
    /// </summary>
    public ComponentRoutingRequest? Routing { get; init; }
    /// <summary>Optional caller-derived prefix. Must match the resolved destination.</summary>
    public string? RequestedTaskPrefix { get; init; }
}

/// <summary>
/// Payload from <c>GET /api/tasks/{id}/promote-to-coding</c>: a fully
/// pre-filled coding-task draft derived from a finished planning task.
/// The frontend seeds the existing create-task modal with these fields so
/// the modal stays the single source of truth for the create UX. Images
/// are returned as fetchable references (not inline bytes); the modal
/// re-uploads them byte-for-byte into the new task's <c>attachments/</c>
/// on save. See docs/concepts/planning-research-task-kinds-2026-05.md.
/// </summary>
public record PromoteToCodingResponse
{
    /// <summary>Title for the new coding task (the planning task's title, or its report heading).</summary>
    public string Title { get; init; } = "";

    /// <summary>Prompt body, extracted from the report's <c>## Proposed task prompt</c> section.</summary>
    public string? Summary { get; init; }
    public string PromptMarkdown { get; init; } = "";

    /// <summary>Always <see cref="TaskModes.Coding"/> — the promotion target mode.</summary>
    public string Mode { get; init; } = TaskModes.Coding;

    /// <summary>Always <see cref="TaskStates.Preparation"/> so the user gets one review pass before pickup (decision 3).</summary>
    public string TargetState { get; init; } = TaskStates.Preparation;

    /// <summary>Watch path of the source planning task; the new task lands in the same project.</summary>
    public string WatchPath { get; init; } = "";

    /// <summary>Project name of the source planning task (display convenience).</summary>
    public string ProjectName { get; init; } = "";

    /// <summary>Every image under the planning task's <c>results/</c> and <c>attachments/</c> folders, deduped by file name.</summary>
    public List<PromoteAttachmentRef> Attachments { get; init; } = [];
}

/// <summary>
/// One copyable image attachment surfaced by
/// <see cref="PromoteToCodingResponse"/>. The frontend fetches
/// <see cref="Url"/> as a blob, then re-uploads it into the new task.
/// </summary>
public record PromoteAttachmentRef
{
    public string FileName { get; init; } = "";

    /// <summary>Source folder: <c>results</c> or <c>attachments</c>.</summary>
    public string Source { get; init; } = "";

    /// <summary>Relative API URL that serves the image bytes from the source task.</summary>
    public string Url { get; init; } = "";
}

/// <summary>
/// One entry in the workspace-level tag registry. Stored as one element of
/// the JSON array at <c>&lt;TaskRepository&gt;/tags.json</c> and surfaced via
/// <c>GET /api/tags</c>. The id is the lookup key referenced from each
/// <see cref="TaskInfo.Tags"/> entry; label, colour, and description are
/// pure display metadata.
/// </summary>
public record TagRegistryEntry
{
    public string Id { get; init; } = "";
    public string Label { get; init; } = "";
    public string Color { get; init; } = "#94a3b8";
    public string Description { get; init; } = "";

    /// <summary>
    /// AGT-2803: <c>area</c> or <c>facet</c>. An area tag names the bounded
    /// part of the application an item belongs to and owns a glossary; a facet
    /// tag names a cross-cutting aspect. Rows written before this field existed
    /// read as <c>facet</c> unless their id is an area id, which always wins.
    /// </summary>
    public string Kind { get; init; } = "facet";
}

/// <summary>
/// Body for <c>POST /api/tags</c>. When <see cref="Id"/> is omitted, the
/// server derives it from <see cref="Label"/> by lowercasing and stripping
/// to <c>[a-z0-9-]</c>.
/// </summary>
public record CreateTagRequest
{
    public string? Id { get; init; }
    public string Label { get; init; } = "";
    public string? Color { get; init; }
    public string? Description { get; init; }

    /// <summary>
    /// Optional tag kind. Only <c>facet</c> is accepted here: area tags are
    /// created by declaring the area in the project areas registry, so the
    /// area vocabulary and its glossaries stay in one place.
    /// </summary>
    public string? Kind { get; init; }
}

/// <summary>
/// Body for <c>PUT /api/tasks/{id}/tags</c>. Replace-all: the supplied list is
/// the new full set of tag ids on the job. Empty list clears tags. Unknown
/// ids are accepted (the registry may evolve), but they will render as a
/// ghost chip until the registry catches up or the job is re-tagged.
/// </summary>
public record SetJobTagsRequest
{
    public List<string> Tags { get; init; } = [];
}

/// <summary>
/// Body for <c>POST /api/tasks/{id}/decision</c> (AGT-2795): the decider's
/// chosen option and optional rationale.
/// </summary>
public sealed record DecisionCardSourceInput(string Kind, string Ref, string Revision, long? TokenCount = null);

public record DecideCardRequest
{
    public IReadOnlyList<string>? GoalKeys { get; init; }
    public IReadOnlyList<DecisionCardSourceInput>? ReadSources { get; init; }

    public string? OptionId { get; init; }
    public string? Rationale { get; init; }
    /// <summary>AGT-5592: <see cref="Rationale"/> is the answer in the decider's own words and <see cref="OptionId"/> stays empty.</summary>
    public bool OwnAnswer { get; init; }
}

/// <summary>
/// Body for <c>POST /api/tasks/{id}/decision/reopen</c> (AGT-2795): an optional
/// note explaining why a settled decision is being reopened.
/// </summary>
public record ReopenDecisionRequest
{
    public string? Note { get; init; }
}

/// <summary>One-off, guarded conversion of an active prose request.</summary>
public record MigrateDecisionRequest
{
    public string? ExpectedPromptSha256 { get; init; }
    public DecisionContent? Decision { get; init; }
}

/// <summary>Typed outcome of a decision-card operation, mapped to HTTP by the endpoint.</summary>
public enum DecisionCardStatus
{
    Success,
    NotFound,
    NotDecision,
    InvalidRequest,
    Conflict,
    Forbidden,
}

/// <summary>
/// Result of a decide/reopen operation. On <see cref="DecisionCardStatus.Success"/>
/// the mutated <see cref="Decision"/> and resulting lane
/// <see cref="TargetState"/> are populated. On <see cref="DecisionCardStatus.InvalidRequest"/> the
/// <see cref="Errors"/> carry the per-field reasons.
/// </summary>
public record DecisionCardOutcome(
    DecisionCardStatus Status,
    DecisionContent? Decision = null,
    string? TargetState = null,
    IReadOnlyList<DecisionCardError>? Errors = null,
    string? Message = null);

/// <summary>
/// Body for <c>PUT /api/tasks/{id}/task-type</c>. Validated via
/// <see cref="TaskTypes.Normalize"/>; an unknown value collapses to
/// <see cref="TaskTypes.Chore"/>.
/// </summary>
public record SetJobTaskTypeRequest
{
    public string TaskType { get; init; } = TaskTypes.Chore;
}

public record SetJobRequiresIntegrationRequest
{
    public bool? RequiresIntegration { get; init; }
}

/// <summary>
/// Body for <c>PUT /api/tasks/{id}/release</c>. The flag is an explicit content
/// approval and is never inferred from the task's lane.
/// </summary>
public record SetJobReleasedRequest
{
    public bool Released { get; init; }
}

public record ReorderRequest
{
    public List<string> JobIds { get; init; } = [];
    public List<TaskOrderItem> Jobs { get; init; } = [];
}

public record OrphanFolderDeleteRequest
{
    public string? WatchPath { get; init; }
    public string? Lane { get; init; }
    public string? Folder { get; init; }
}

public record TaskOrderItem
{
    public string JobId { get; init; } = "";
    public string WatchPath { get; init; } = "";
}

public record ChangeProjectRequest
{
    /// <summary>
    /// Preferred, path-free handle of the destination project: a short code /
    /// Kürzel (e.g. <c>ASS</c>) or a stable <c>PROJ-NNN</c> id. Resolved
    /// server-side to the project's storage location; wins over the deprecated
    /// <see cref="TargetWatchPath"/> when set.
    /// </summary>
    public string? TargetProject { get; init; }

    /// <summary>
    /// Deprecated absolute filesystem path of the destination project. Retained
    /// for legacy callers during the watchPath-encapsulation migration; new
    /// callers should send <see cref="TargetProject"/> instead.
    /// </summary>
    public string TargetWatchPath { get; init; } = "";
}

public record UpdateJobFileRequest
{
    public string FileName { get; init; } = "";
    public string Content { get; init; } = "";
}

public record GitCommitRequest
{
    public string Message { get; init; } = "";
}

/// <summary>
/// Body for <c>POST /api/tasks/{jobId}/git/withheld-candidates/commit</c>
/// (AGT-2828). Both fields are optional: an empty body commits exactly the
/// recorded withheld set under a generated message. <see cref="Paths"/> narrows
/// the commit to the reviewed subset of that set.
/// </summary>
public record CommitWithheldCandidatesRequest
{
    public string? Message { get; init; }
    public IReadOnlyList<string>? Paths { get; init; }
}

/// <summary>
/// Body for <c>PUT /api/projects/{name}/build-profile</c> (Slice P / ASS-1663).
/// Declares or edits the project's build profile. A first declaration starts in
/// <see cref="BuildProfileStatuses.Declared"/>. An edit to a validated profile
/// keeps bounded pickup grace while exact-profile revalidation is pending.
/// </summary>
public record SetBuildProfileRequest
{
    public string? Stack { get; init; }
    public string? InstallCmd { get; init; }
    public IReadOnlyList<string>? BuildCmds { get; init; }
    public IReadOnlyList<string>? TestCmds { get; init; }
    public IReadOnlyList<AgentStudio.TaskServer.Contracts.ProjectExecutionStage>? Stages { get; init; }
    public IReadOnlyList<string>? Lockfiles { get; init; }
    public bool InstallCoveredByLockfiles { get; init; }
    public IReadOnlyList<string>? PreserveGlobs { get; init; }
    public int? PoolSize { get; init; }
}

public record SetExecutionDefinitionOverrideRequest
{
    public string Definition { get; init; } = "";
    public string Justification { get; init; } = "";
}

/// <summary>Body for the server-owned remote runner assignment.</summary>
public record SetExecutionRunnerRequest
{
    /// <summary>
    /// Legacy composite field. Values <c>auto-continuous</c>, <c>manual</c>,
    /// and <c>paused</c> change pickup intent; any registered runner id means
    /// automatic pickup at that runner; null/local selects local execution.
    /// </summary>
    public string? ExecutionRunner { get; init; }

    /// <summary>Canonical pickup dimension: auto, manual, or paused.</summary>
    public string? PickupMode { get; init; }

    /// <summary>Canonical placement dimension: local or a registered runner id.</summary>
    public string? ExecutionLocation { get; init; }

    /// <summary>Legacy compatibility input. False resolves placement to local.</summary>
    public bool? RemoteExecutionEnabled { get; init; }
}

/// <summary>
/// Body for <c>PUT /api/projects/{name}/integration-branch</c> (ADR-0052).
/// Blank reverts to the default integration branch.
/// </summary>
public record SetIntegrationBranchRequest
{
    public string? Branch { get; init; }
}

/// <summary>
/// Body for <c>PUT /api/projects/{name}/integration-strategy</c> (ADR-0052).
/// Unknown values normalize to <see cref="IntegrationStrategies.DirectMerge"/>.
/// </summary>
public record SetIntegrationStrategyRequest
{
    public string Strategy { get; init; } = IntegrationStrategies.DirectMerge;
}

/// <summary>
/// Body for <c>PUT /api/projects/{name}/autonomy</c>. The integer level is
/// clamped to <c>0..4</c> server-side. See ADR-0026.
/// </summary>
public record SetAutonomyLevelRequest
{
    public int Level { get; init; }
}

/// <summary>
/// Body for <c>PUT /api/projects/{name}/dispatch/overlap-window</c> (DS-0):
/// <c>off</c>, <c>running</c> or <c>in-flight</c>; null clears the stored value and the
/// project resolves to the default <c>off</c>.
/// </summary>
public record SetDispatchOverlapWindowRequest
{
    public string? Window { get; init; }
    public int? StarvationMinutes { get; init; }
}

/// <summary>
/// Body for <c>PUT /api/projects/{projectName}/pipeline-step</c>. Sets the
/// per-project override for one pipeline step. Null fields leave that
/// dimension on its built-in default; an all-null body clears the override.
/// </summary>
public record SetPipelineStepRequest
{
    /// <summary>The pipeline type whose chain is being edited.</summary>
    public string PipelineType { get; init; } = PipelineTypes.Task;
    /// <summary>Full pipeline step id (e.g. <c>aspect-code-quality</c>) or bare suffix (<c>code-quality</c>).</summary>
    public string StepId { get; init; } = "";
    public bool? Enabled { get; init; }
    public bool? EconomyModel { get; init; }
    public List<string>? EnrichmentBlockIds { get; init; }
    /// <summary>Bounded loop cap for steps that expose iteration semantics.</summary>
    public int? MaxIterations { get; init; }
    public string? Mode { get; init; }
    public string? CliType { get; init; }
    public string? Model { get; init; }
    public string? ThinkingLevel { get; init; }
    public string PinMode { get; init; } = "preference";
    public NonBlockingReviewerSetting? NonBlockingReviewer { get; init; }
    public bool ClearNonBlockingReviewer { get; init; }

    /// <summary>Per-step prompt override (pipeline-admin: editable tool/LLM step
    /// prompts). Null leaves the step's built-in prompt. Added to match the
    /// endpoint that already reads <c>req.Prompt</c> (build break CS1061 otherwise).</summary>
    public string? Prompt { get; init; }

    /// <summary>
    /// Run condition for this step (see <see cref="PipelineStepConditions"/>).
    /// Null leaves the condition on its built-in default; an
    /// <see cref="PipelineStepConditions.Always"/> condition is treated as "no
    /// override" and clears any stored condition.
    /// </summary>
    public PipelineStepCondition? Condition { get; init; }
}

/// <summary>
/// Body for <c>POST /api/runner/{projectName}/orchestrator-log/override</c>.
/// The user is overriding an orchestrator decision: <see cref="OriginalTs"/>
/// names the entry being overridden (timestamp from the feed),
/// <see cref="NewDirection"/> is the new follow-up the user wants applied
/// to <see cref="JobId"/>.
/// </summary>
public record OrchestratorOverrideRequest
{
    public DateTime OriginalTs { get; init; }
    public string JobId { get; init; } = "";
    public string NewDirection { get; init; } = "";
}

public record SetJobModelRequest
{
    public string? Model { get; init; }
    public string? ThinkingLevel { get; init; }
    public string PinMode { get; init; } = "preference";
}

public record SetJobThinkingLevelRequest
{
    public string? ThinkingLevel { get; init; }
    public string PinMode { get; init; } = "preference";
}

public record SetJobCliTypeRequest
{
    public string CliType { get; init; } = "";
    public bool? UseOwnSession { get; init; }
    public string PinMode { get; init; } = "preference";
}

/// <summary>
/// Body for <c>PUT /api/tasks/{id}/route</c> (AGT-4746): the whole card route
/// in one write. The operator pins it, so <see cref="PinMode"/> defaults to
/// <c>hard</c>.
/// </summary>
public record SetJobRouteRequest
{
    public string CliType { get; init; } = "";
    public string? Model { get; init; }
    public string? ThinkingLevel { get; init; }
    public string PinMode { get; init; } = "hard";
}

/// <summary>Body for <c>POST /api/tasks/{id}/prompt/append</c> (AGT-4746): one Markdown section.</summary>
public sealed record AppendPromptSectionRequest(string? Section);

public sealed record SetShortVersionRequest([property: System.Text.Json.Serialization.JsonRequired] string? ShortVersion);
public sealed record SetJobSummaryRequest(string? Summary);
/// <summary>
/// Body for <c>PUT /api/tasks/{id}/exclusive</c> (AGT-5029): <c>true</c> with a
/// one-line reason marks the card to run alone in its project, <c>false</c>
/// clears the mark.
/// </summary>
public sealed record SetExclusiveMarkRequest(bool? Exclusive, string? Reason);
/// <summary>
/// Body for <c>PUT /api/tasks/{id}/quick</c> (AGT-5565): <c>beta</c> or
/// <c>master</c> marks the card as a quick change, <c>null</c> removes the mark.
/// </summary>
public sealed record SetQuickMarkRequest([property: System.Text.Json.Serialization.JsonRequired] string? Target);
/// <summary>AGT-4782: why an operator takes a card out of dispatch; one line.</summary>
public sealed record OperatorParkRequest(string? Reason);

public record SetJobTitleRequest
{
    public string Title { get; init; } = "";
}

public record SetRunnerModeRequest
{
    public string Mode { get; init; } = "manual";

    /// <summary>
    /// Optional cause of the change, threaded into the runner's structured log
    /// and <c>ClassifyModeSource</c>. The UI toggle omits it (defaults to the
    /// operator "api:" reason → source <c>user</c>). The update-service sends
    /// <c>update-quiesce</c> / <c>update-resume</c> so its transient flip to
    /// manual classifies as <c>system</c> and does not overwrite the operator's
    /// durable <see cref="AgentStudio.Shared.ProjectSettings.DesiredRunnerMode"/>
    /// (ASS-1753).
    /// </summary>
    public string? Reason { get; init; }
}

public record SetCliPathRequest
{
    public string Path { get; init; } = "";
}

/// <summary>
/// Body for <c>PUT /api/cli/quota/caps</c>. Sets one cap entry by
/// <c>(cliType, windowLabel)</c>; the label matches what the per-CLI quota
/// probe emits (e.g. "Current 5-hour session", "Weekly", "Premium requests").
/// </summary>
public record SetCliQuotaCapRequest
{
    public string CliType { get; init; } = "";
    public string WindowLabel { get; init; } = "";
    public int CapPct { get; init; }
}

public record SetCliModelRouteRequest
{
    public string CliType { get; init; } = "";
    public string? PrimaryModel { get; init; }
    public string? PrimaryThinkingLevel { get; init; }
    public string? FallbackCliType { get; init; }
    public string? FallbackModel { get; init; }
    public string? FallbackThinkingLevel { get; init; }
}

public sealed record CreateTaskBatchRequest(IReadOnlyList<CreateTaskRequest> Cards);
