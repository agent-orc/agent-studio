using System.Text.Json;
using System.Text.Json.Serialization;
using AgentStudio.Security;

namespace AgentStudio.Runner;

/// <summary>
/// The allow-list of actions a chat reply may propose (CH-7, decision CH-D2
/// option A). Each kind runs through the same handler as its board route:
/// <list type="bullet">
/// <item><c>card.create</c>: <c>POST /api/tasks/</c></item>
/// <item><c>card.move</c>: <c>POST /api/tasks/{card}/move</c> (never to the accepted lane)</item>
/// <item><c>card.continue</c>: <c>POST /api/tasks/{card}/continue</c></item>
/// <item><c>dossier.document</c>: <c>POST /api/projects/{project}/workbenches/{id}/document</c></item>
/// <item><c>document.create</c>: <c>POST /api/projects/{project}/dossiers</c>, a Draft (CH-8)</item>
/// <item><c>document.publish</c>: <c>POST /api/projects/{project}/dossiers/{id}/move</c> out of the draft column</item>
/// <item><c>document.move</c>: <c>POST /api/projects/{project}/dossiers/{id}/move</c></item>
/// </list>
/// The <c>document.*</c> kinds run through <see cref="AgentStudio.Docs.DossierAuthoringService"/>, the
/// service behind <c>studio-op doc</c>; the backend owns every commit.
/// </summary>
public static class ChatActionKinds
{
    public const string CardCreate = "card.create";
    public const string CardMove = "card.move";
    public const string CardContinue = "card.continue";
    public const string DossierDocument = "dossier.document";
    public const string DocumentCreate = "document.create";
    public const string DocumentPublish = "document.publish";
    public const string DocumentMove = "document.move";

    internal const string GoalSet = "goal.set";
    internal const string MemberModelSet = "member.model.set";
    internal const string MemberPresentationSet = TeamMembers.TeamPresentationProposal.Kind;
    internal const string AgentRuleSet = "agent-rule.set";
    internal const string TeamEdit = "team.edit";

    internal static bool IsConfigurationChange(string kind) => kind is GoalSet or MemberModelSet or MemberPresentationSet
        or AgentRuleSet or TeamEdit;

    // Member proposals use the team decision coordinator. Studio chat keeps its existing kinds.
    internal static readonly IReadOnlyDictionary<string, string> MemberOperations = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        [CardCreate] = OperatorOperationIds.TeamMemberProposalDraft,
        [CardContinue] = OperatorOperationIds.CardSteer,
        [CardMove] = OperatorOperationIds.CardRequeue,
        [DossierDocument] = OperatorOperationIds.DossierSet,
        [DocumentCreate] = OperatorOperationIds.DossierCreate,
        [DocumentPublish] = OperatorOperationIds.DossierPublish,
        [DocumentMove] = OperatorOperationIds.DossierMove,
        [GoalSet] = OperatorOperationIds.GoalChange,
        [MemberModelSet] = OperatorOperationIds.TeamMemberChangeRequest,
        [MemberPresentationSet] = OperatorOperationIds.TeamMemberChangeRequest,
        [AgentRuleSet] = OperatorOperationIds.CatalogueChange,
        [TeamEdit] = TeamMembers.TeamAuthority.Edit,
    };

    public static readonly IReadOnlyList<string> All =
        [CardCreate, CardMove, CardContinue, DossierDocument, DocumentCreate, DocumentPublish, DocumentMove];

    /// <summary>The kinds whose result is a card, so the operator log names its key.</summary>
    public static bool TouchesCard(string kind) => kind.StartsWith("card.", StringComparison.Ordinal);

    public static bool IsAllowed(string? kind) => kind is not null && All.Contains(kind, StringComparer.Ordinal);
}

/// <summary>Lifecycle of one chat action proposal.</summary>
public static class ChatActionStatuses
{
    public const string Proposed = "proposed";
    /// <summary>Approved and executing. Only one approval wins the transition.</summary>
    public const string Approved = "approved";
    public const string Rejected = "rejected";
    public const string Executed = "executed";
    public const string Failed = "failed";
    /// <summary>Waits for a second opinion; the chat shows no approval block yet (AGT-5103).</summary>
    public const string AwaitingOpinion = "awaiting-opinion";
    /// <summary>The second-opinion exchange did not support the proposal, so it shows no approval block.</summary>
    public const string Withheld = "withheld";
}

/// <summary>Who wrote the action: the model in a reply, or the person through a composer directive or a control.</summary>
public static class ChatActionOrigins
{
    public const string Model = "model";
    /// <summary>The <c>/bug</c> directive: the person typed it, so it runs at once.</summary>
    public const string Directive = "directive";
    /// <summary>A control the person clicked (the Publish button of a Draft); the proposal still waits for Approve.</summary>
    public const string Person = "person";
}

/// <summary>
/// One typed action proposal on an orchestrator reply turn. The proposal id
/// is the idempotency key: only the request that moves it from
/// <see cref="ChatActionStatuses.Proposed"/> to
/// <see cref="ChatActionStatuses.Approved"/> executes it.
/// </summary>
public sealed record ChatActionProposal
{
    public string Id { get; init; } = "";
    public string ContextKey { get; init; } = "";
    public string Project { get; init; } = "";
    /// <summary>The orchestrator reply turn the proposal belongs to.</summary>
    public string TurnId { get; init; } = "";
    public string Origin { get; init; } = ChatActionOrigins.Model;
    public string Kind { get; init; } = "";
    public JsonElement Args { get; init; }
    public string Rationale { get; init; } = "";
    /// <summary>The effect stated in the approval block, written by the Studio, not the model.</summary>
    public string Effect { get; init; } = "";
    /// <summary>
    /// CH-D3 option A: false only for the Drafts, <c>card.create</c> into Backlog and
    /// <c>document.create</c>, which run on one click and offer Undo. Every other
    /// action, publishing and moving a document included, shows the approval block.
    /// </summary>
    public bool RequiresApproval { get; init; } = true;
    public bool Undoable { get; init; }
    public string Status { get; init; } = ChatActionStatuses.Proposed;
    public DateTime CreatedAt { get; init; }
    public DateTime? DecidedAt { get; init; }
    public string? DecidedBy { get; init; }
    public DateTime? FinishedAt { get; init; }
    /// <summary>The card key or Dossier key (id when it has none) the executed action touched.</summary>
    public string? ResultKey { get; init; }
    /// <summary>Storage id of a created card, or the id of the touched document; Undo uses it.</summary>
    public string? ResultId { get; init; }
    /// <summary>Repository path of the touched document's page, for the inline Draft (CH-8).</summary>
    public string? ResultPath { get; init; }
    public string? Error { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DecisionId { get; init; }
    /// <summary>The coordinator asked for a second opinion on the proposal (AGT-5103).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool SecondOpinion { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? ImpactPreview { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ChangeBaseVersion { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ProposedByMember { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ComposerCommand { get; init; }
    public DateTime? UndoneAt { get; init; }
    public string? UndoneBy { get; init; }
}

/// <summary>
/// Body of the person's action route: the <c>/bug</c> directive (<c>card.create</c>,
/// runs at once), or the Publish button of an inline Draft (<c>document.publish</c>,
/// stored as a proposal that waits for Approve). <paramref name="TurnId"/> anchors
/// the proposal to the reply turn that created the Draft, so it shows beside it.
/// </summary>
public sealed record ChatDirectiveActionRequest(string? Kind, JsonElement Args, string? Rationale, string? TurnId = null);
