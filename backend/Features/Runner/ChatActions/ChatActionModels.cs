using System.Text.Json;

namespace AgentStudio.Runner;

/// <summary>
/// The allow-list of actions a chat reply may propose (CH-7, decision CH-D2
/// option A). Each kind runs through the same handler as its board route:
/// <list type="bullet">
/// <item><c>card.create</c>: <c>POST /api/tasks/</c></item>
/// <item><c>card.move</c>: <c>POST /api/tasks/{card}/move</c> (never to the accepted lane)</item>
/// <item><c>card.continue</c>: <c>POST /api/tasks/{card}/continue</c></item>
/// <item><c>dossier.document</c>: <c>POST /api/projects/{project}/workbenches/{id}/document</c></item>
/// </list>
/// <c>document.*</c> and <c>goal.set</c> are not on the list yet.
/// </summary>
public static class ChatActionKinds
{
    public const string CardCreate = "card.create";
    public const string CardMove = "card.move";
    public const string CardContinue = "card.continue";
    public const string DossierDocument = "dossier.document";

    public static readonly IReadOnlyList<string> All = [CardCreate, CardMove, CardContinue, DossierDocument];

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
}

/// <summary>Who wrote the action: the model in a reply, or the person through a composer directive.</summary>
public static class ChatActionOrigins
{
    public const string Model = "model";
    /// <summary>The <c>/bug</c> directive: the person typed it, so it runs at once.</summary>
    public const string Directive = "directive";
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
    /// CH-D3 option A: false only for <c>card.create</c> into Backlog, which runs
    /// on one click and offers Undo. Every other action shows the approval block.
    /// </summary>
    public bool RequiresApproval { get; init; } = true;
    public bool Undoable { get; init; }
    public string Status { get; init; } = ChatActionStatuses.Proposed;
    public DateTime CreatedAt { get; init; }
    public DateTime? DecidedAt { get; init; }
    public string? DecidedBy { get; init; }
    public DateTime? FinishedAt { get; init; }
    /// <summary>The card key or Dossier id the executed action touched.</summary>
    public string? ResultKey { get; init; }
    /// <summary>Storage id of a created card, used by Undo.</summary>
    public string? ResultId { get; init; }
    public string? Error { get; init; }
    public DateTime? UndoneAt { get; init; }
    public string? UndoneBy { get; init; }
}

/// <summary>Body of the composer directive route (the <c>/bug</c> workflow).</summary>
public sealed record ChatDirectiveActionRequest(string? Kind, JsonElement Args, string? Rationale);
