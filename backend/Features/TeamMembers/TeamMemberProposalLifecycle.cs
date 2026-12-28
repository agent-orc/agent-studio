using AgentStudio.DecisionRecords;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.Improvements;
using AgentStudio.Pipeline;
using AgentStudio.Registry;
using AgentStudio.Shared;
using AgentStudio.Tasks;
using AgentStudio.Watcher;

namespace AgentStudio.TeamMembers;

/// <summary>Body for <c>POST /api/workspaces/{id}/team-members/items/{itemId}/decision</c>.</summary>
public sealed record TeamMemberItemDecision(string Outcome, string? Reason = null, DateTime? ReviewAtUtc = null,
    string? MeasuredResult = null);

/// <summary>A decision the lifecycle refuses with <c>409</c>, for example an already-decided item.</summary>
public sealed class TeamMemberDecisionConflictException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

/// <summary>
/// Adapter from team member items to the scout proposal lifecycle (team member team
/// PT-6). The scout has no code of its own yet, so its lifecycle is the parts
/// it is built from: accept promotes through the <c>promote-concept</c> plan
/// and spawn ledger of the proposal's concept Dossier, reject writes the
/// Watcher fingerprint suppression, and defer records a review date and keeps
/// the proposal decidable. Findings take <c>resolved</c>. Decision requests
/// and objections also support explicit owner outcomes. <see cref="TeamMemberItemStore"/> keeps the feed record.
/// </summary>
public sealed class TeamMemberProposalLifecycle
{
    public const string Accepted = "accepted";
    public const string Rejected = "rejected";
    public const string Deferred = "deferred";
    public const string Resolved = "resolved";
    private static readonly TimeSpan DefaultDeferral = TimeSpan.FromDays(7);

    private readonly object _decisionGate = new();
    private readonly TeamMemberItemStore _items;
    private readonly WatcherSuppressionStore _suppressions;
    private readonly TaskScannerService _scanner;
    private readonly ConceptPromotionService _promotion;
    private readonly IConfiguration _configuration;
    private readonly TeamMemberActivationStore? _activations;
    private readonly ImprovementEffectService? _improvements;
    private readonly ProjectRegistry? _projects;
    private readonly ImprovementLessonService? _lessons;

    public TeamMemberProposalLifecycle(TeamMemberItemStore items, WatcherSuppressionStore suppressions,
        TaskScannerService scanner, ConceptPromotionService promotion, IConfiguration configuration,
        TeamMemberActivationStore? activations = null, ImprovementEffectService? improvements = null, ProjectRegistry? projects = null,
        ImprovementLessonService? lessons = null)
    {
        _items = items;
        _suppressions = suppressions;
        _scanner = scanner;
        _promotion = promotion;
        _configuration = configuration;
        _activations = activations;
        _improvements = improvements;
        _projects = projects;
        _lessons = lessons;
    }

    public TeamMemberItemV1 Decide(string workspaceId, string itemId, TeamMemberItemDecision request, DateTime now, string? actor = null, string? managerId = null, IReadOnlyList<StudioDecisionSource>? managerSources = null,
        IReadOnlyList<DecisionCitationV1>? managerCitations = null, TeamMemberOccurrenceReceipt? managerRun = null)
    {
        lock (_decisionGate) return DecideLocked(workspaceId, itemId, request, now, actor, managerId, managerSources, managerCitations, managerRun);
    }

    private TeamMemberItemV1 DecideLocked(string workspaceId, string itemId, TeamMemberItemDecision request,
        DateTime now, string? actor, string? managerId, IReadOnlyList<StudioDecisionSource>? managerSources,
        IReadOnlyList<DecisionCitationV1>? managerCitations, TeamMemberOccurrenceReceipt? managerRun)
    {
        var item = _items.Find(workspaceId, itemId) ?? throw new KeyNotFoundException("Team member item not found.");
        if (_activations?.FindByRecordKey(workspaceId, item.TeamMemberId)?.State == TeamMemberStates.Retired)
            throw new TeamMemberDecisionConflictException("team-member-retired", "A retired team member is read-only.");
        if (item.RoleId == PlatformRole.Id && TeamMemberDecisionV1.Includes(item) &&
            (managerId is not null || string.IsNullOrWhiteSpace(actor)))
            throw new TeamMemberDecisionConflictException("platform-owner-approval-required", "Only the Owner decides Platform proposals and requests.");
        var outcome = request.Outcome?.Trim().ToLowerInvariant() ?? "";
        var valid = item.Kind switch
        {
            TeamMemberItemKinds.Proposal => outcome is Accepted or Rejected or Deferred or "changed",
            TeamMemberItemKinds.DecisionRequest or TeamMemberItemKinds.Objection =>
                outcome is Accepted or Rejected or Resolved or "changed",
            _ => outcome == Resolved,
        };
        if (!valid)
            throw new ArgumentException("This outcome is unavailable for the team member item kind.");
        if (outcome == "changed" && string.IsNullOrWhiteSpace(request.Reason))
            throw new ArgumentException("Describe the owner's change.");
        if (request.MeasuredResult is { Length: > 1_200 })
            throw new ArgumentException("The measured result must be at most 1200 characters.");
        if (!TeamMemberItemStates.IsDecidable(item.State))
            throw new TeamMemberDecisionConflictException("team-member-item-already-decided", "The team member item is already decided.");

        var reason = string.IsNullOrWhiteSpace(request.Reason) ? "owner-decision" : request.Reason.Trim();
        DateTime? deferredUntil = null;
        string? promoted = null;
        switch (outcome)
        {
            case Accepted when item.Lesson is { } lesson:
                promoted = AcceptLesson(item, lesson, TimelineActors.Human(actor ?? ""));
                break;
            case Accepted:
                // A recut is a coordination proposal over existing cards. Acceptance
                // records the owner's choice; applying it still needs the recut API's
                // live lease and bounded T1 checks, or a separate explicit T2 action.
                if (item.Kind == TeamMemberItemKinds.Proposal && item.EnvironmentPaths is null && !item.Body.StartsWith("dispatch.recut.propose\n", StringComparison.Ordinal))
                    promoted = Promote(item);
                break;
            case Rejected:
                var root = _configuration["TaskRepository"];
                if (item.Kind == TeamMemberItemKinds.Proposal && item.EnvironmentPaths is null && !string.IsNullOrWhiteSpace(root))
                    _suppressions.Suppress(root, item.Fingerprint, reason,
                        TimeSpan.FromDays(WatcherOptions.FromConfiguration(_configuration).SuppressionDays), now);
                break;
            case Deferred:
                deferredUntil = request.ReviewAtUtc ?? now + DefaultDeferral;
                if (deferredUntil <= now) throw new ArgumentException("The review date must be in the future.");
                break;
        }
        return _items.RecordDecision(workspaceId, itemId, outcome, reason, now, deferredUntil, promoted, actor,
                string.IsNullOrWhiteSpace(request.MeasuredResult) ? null : request.MeasuredResult.Trim(), managerId, managerSources, managerCitations, managerRun)
            ?? throw new TeamMemberDecisionConflictException("team-member-item-already-decided", "The team member item is already decided.");
    }

    /// <summary>
    /// Writes the lesson the team accepted (AGT-5598). The card that takes a change back is created first and
    /// becomes the follow-up card; a repeated decision finds that card and the stored lesson.
    /// </summary>
    private string? AcceptLesson(TeamMemberItemV1 item, ImprovementLessonProposal lesson, string author)
    {
        var card = _lessons?.FindCard(item.Project, lesson.Card ?? "")
            ?? throw new TeamMemberDecisionConflictException("improvement-lesson-card-missing", "The card of this lesson was not found.");
        Require(_lessons.Check(card, lesson.Request(), replace: false));
        var promoted = item.DraftCard ? Promote(item) : null;
        Require(_lessons.Save(card, lesson.Request(promoted), author, replace: false));
        return promoted;

        static void Require(ImprovementLessonOutcome outcome)
        {
            if (outcome.Status == ImprovementLessonStatus.Saved) return;
            var (code, message) = outcome.Status switch
            {
                ImprovementLessonStatus.Refused => ("improvement-lesson-invalid", outcome.Error!),
                ImprovementLessonStatus.Exists => ("improvement-lesson-exists", "The card already has another lesson."),
                ImprovementLessonStatus.NotClosed => ("improvement-not-closed", "The check of the card is not closed."),
                _ => ("improvement-lesson-not-written", "The lesson could not be stored. Try again."),
            };
            throw new TeamMemberDecisionConflictException(code, message);
        }
    }

    /// <summary>Removes the lesson of an accepted proposal. False when the card has another lesson by now.</summary>
    internal bool UndoLesson(TeamMemberItemV1 item, string actor)
        => item.Lesson is not { } lesson || _lessons?.FindCard(item.Project, lesson.Card ?? "") is not { } card
            || _lessons.Remove(card, lesson.Request(), actor);

    private string Promote(TeamMemberItemV1 item)
    {
        var source = string.IsNullOrWhiteSpace(item.DossierKey) ? null : _scanner.FindJob(item.DossierKey);
        if (source is null || !TaskModes.IsConcept(source.Mode))
            throw new TeamMemberDecisionConflictException("proposal-dossier-unavailable",
                "The proposal's concept Dossier card was not found.");
        if (source.State is not (TaskStates.HumanReview or TaskStates.Completed))
            throw new TeamMemberDecisionConflictException("proposal-dossier-not-reviewed",
                "Complete sight review of the concept before accepting proposals into it.");
        var plan = _scanner.BuildPromoteConceptPlan(source.Id, source.WatchPath)
            ?? throw new TeamMemberDecisionConflictException("proposal-dossier-not-reviewed",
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
                Provenance: teamMember `{item.TeamMemberId}` (role `{item.RoleId}`), item `{item.Id}`, occurrence `{origin}`, Dossier `{item.DossierKey}` {item.DossierSection}.

                {(item.DraftPrompt ?? item.Body).Trim()}
                """,
        }, item.DesignWalk?.TriggeredBy, improvement: ImprovementOf(item, source), reason:
            "persona-proposal:" + item.Id);
        return created.TaskKey ?? created.JobId;
    }

    // The target was checked when the draft was stored. A release never fails because the value fell below it since.
    private TaskImprovement? ImprovementOf(TeamMemberItemV1 item, TaskInfo source)
    {
        if (item.Improvement is not { LossKey: { } lossKey, TargetMinutesPerCard: { } target }) return null;
        var project = _projects?.FindByStorageLocation(source.WatchPath);
        return ImprovementTargetPolicy.WithStart(lossKey, target,
            project is null ? null : _improvements?.NewestList(project.Id));
    }
}
