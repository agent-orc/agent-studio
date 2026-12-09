using AgentStudio.Pipeline;
using AgentStudio.Shared;
using AgentStudio.Tasks;
using AgentStudio.Watcher;

namespace AgentStudio.Personas;

/// <summary>Body for <c>POST /api/workspaces/{id}/personas/items/{itemId}/decision</c>.</summary>
public sealed record PersonaItemDecision(string Outcome, string? Reason = null, DateTime? ReviewAtUtc = null,
    string? MeasuredResult = null);

/// <summary>A decision the lifecycle refuses with <c>409</c>, for example an already-decided item.</summary>
public sealed class PersonaDecisionConflictException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

/// <summary>
/// Adapter from persona items to the scout proposal lifecycle (persona team
/// PT-6). The scout has no code of its own yet, so its lifecycle is the parts
/// it is built from: accept promotes through the <c>promote-concept</c> plan
/// and spawn ledger of the proposal's concept Dossier, reject writes the
/// Watcher fingerprint suppression, and defer records a review date and keeps
/// the proposal decidable. Findings take <c>resolved</c>. Decision requests
/// and objections also support explicit owner outcomes. <see cref="PersonaItemStore"/> keeps the feed record.
/// </summary>
public sealed class PersonaProposalLifecycle
{
    public const string Accepted = "accepted";
    public const string Rejected = "rejected";
    public const string Deferred = "deferred";
    public const string Resolved = "resolved";
    private static readonly TimeSpan DefaultDeferral = TimeSpan.FromDays(7);

    private readonly object _decisionGate = new();
    private readonly PersonaItemStore _items;
    private readonly WatcherSuppressionStore _suppressions;
    private readonly TaskScannerService _scanner;
    private readonly ConceptPromotionService _promotion;
    private readonly IConfiguration _configuration;
    private readonly PersonaActivationStore? _activations;

    public PersonaProposalLifecycle(PersonaItemStore items, WatcherSuppressionStore suppressions,
        TaskScannerService scanner, ConceptPromotionService promotion, IConfiguration configuration,
        PersonaActivationStore? activations = null)
    {
        _items = items;
        _suppressions = suppressions;
        _scanner = scanner;
        _promotion = promotion;
        _configuration = configuration;
        _activations = activations;
    }

    public PersonaItemV1 Decide(string workspaceId, string itemId, PersonaItemDecision request, DateTime now, string? actor = null)
    {
        lock (_decisionGate) return DecideLocked(workspaceId, itemId, request, now, actor);
    }

    private PersonaItemV1 DecideLocked(string workspaceId, string itemId, PersonaItemDecision request,
        DateTime now, string? actor)
    {
        var item = _items.Find(workspaceId, itemId) ?? throw new KeyNotFoundException("Persona item not found.");
        if (_activations?.FindByRecordKey(workspaceId, item.PersonaId)?.State == PersonaStates.Retired)
            throw new PersonaDecisionConflictException("persona-retired", "A retired persona is read-only.");
        var outcome = request.Outcome?.Trim().ToLowerInvariant() ?? "";
        var valid = item.Kind switch
        {
            PersonaItemKinds.Proposal => outcome is Accepted or Rejected or Deferred or "changed",
            PersonaItemKinds.DecisionRequest or PersonaItemKinds.Objection =>
                outcome is Accepted or Rejected or Resolved or "changed",
            _ => outcome == Resolved,
        };
        if (!valid)
            throw new ArgumentException("This outcome is unavailable for the persona item kind.");
        if (outcome == "changed" && string.IsNullOrWhiteSpace(request.Reason))
            throw new ArgumentException("Describe the owner's change.");
        if (request.MeasuredResult is { Length: > 1_200 })
            throw new ArgumentException("The measured result must be at most 1200 characters.");
        if (!PersonaItemStates.IsDecidable(item.State))
            throw new PersonaDecisionConflictException("persona-item-already-decided", "The persona item is already decided.");

        var reason = string.IsNullOrWhiteSpace(request.Reason) ? "owner-decision" : request.Reason.Trim();
        DateTime? deferredUntil = null;
        string? promoted = null;
        switch (outcome)
        {
            case Accepted:
                // A recut is a coordination proposal over existing cards. Acceptance
                // records the owner's choice; applying it still needs the recut API's
                // live lease and bounded T1 checks, or a separate explicit T2 action.
                if (item.Kind == PersonaItemKinds.Proposal && !item.Body.StartsWith("dispatch.recut.propose\n", StringComparison.Ordinal))
                    promoted = Promote(item);
                break;
            case Rejected:
                var root = _configuration["TaskRepository"];
                if (item.Kind == PersonaItemKinds.Proposal && !string.IsNullOrWhiteSpace(root))
                    _suppressions.Suppress(root, item.Fingerprint, reason,
                        TimeSpan.FromDays(WatcherOptions.FromConfiguration(_configuration).SuppressionDays), now);
                break;
            case Deferred:
                deferredUntil = request.ReviewAtUtc ?? now + DefaultDeferral;
                if (deferredUntil <= now) throw new ArgumentException("The review date must be in the future.");
                break;
        }
        return _items.RecordDecision(workspaceId, itemId, outcome, reason, now, deferredUntil, promoted, actor,
                string.IsNullOrWhiteSpace(request.MeasuredResult) ? null : request.MeasuredResult.Trim())
            ?? throw new PersonaDecisionConflictException("persona-item-already-decided", "The persona item is already decided.");
    }

    private string Promote(PersonaItemV1 item)
    {
        var source = string.IsNullOrWhiteSpace(item.DossierKey) ? null : _scanner.FindJob(item.DossierKey);
        if (source is null || !TaskModes.IsConcept(source.Mode))
            throw new PersonaDecisionConflictException("proposal-dossier-unavailable",
                "The proposal's concept Dossier card was not found.");
        if (source.State is not (TaskStates.HumanReview or TaskStates.Completed))
            throw new PersonaDecisionConflictException("proposal-dossier-not-reviewed",
                "Complete sight review of the concept before accepting proposals into it.");
        var plan = _scanner.BuildPromoteConceptPlan(source.Id, source.WatchPath)
            ?? throw new PersonaDecisionConflictException("proposal-dossier-not-reviewed",
                "The concept Dossier is missing or did not pass concept review.");
        var origin = item.History.FirstOrDefault()?.OccurrenceKey ?? "";
        var created = _promotion.PromoteProposal(source, plan, new ConceptImplementationTask
        {
            Id = item.Id,
            Title = (item.DraftTitle ?? item.Title).Trim(),
            Section = item.DossierSection,
            Summary = item.Summary,
            // Provenance leads, so the drafted brief keeps its sections in guide order.
            PromptMarkdown = $"""
                Provenance: persona `{item.PersonaId}` (role `{item.RoleId}`), item `{item.Id}`, occurrence `{origin}`, Dossier `{item.DossierKey}` {item.DossierSection}.

                {(item.DraftPrompt ?? item.Body).Trim()}
                """,
        }, "persona-proposal:" + item.Id);
        return created.TaskKey ?? created.JobId;
    }
}
