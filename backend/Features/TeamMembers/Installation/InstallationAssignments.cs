using AgentStudio.OrchestrationDecisions;
using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.Shared;
using AgentStudio.Tasks;

namespace AgentStudio.TeamMembers;

public sealed partial class InstallationAssignments(IConfiguration configuration, InstallationModelWatch installation,
    AccessSecurityStore security, TeamMemberSchedulingService ledger, InstallationResearchCards research,
    ProjectRegistry projects, TaskMutationService tasks, TaskFileHistoryService history, TimeProvider clock)
{
    internal const string Chief = "chief-of-staff";
    internal const string ExecutionHold = "bounded-card-execution-unavailable";
    private const string CardReconciliationRequired = "card-reconciliation-required";
    internal static readonly string[] Roles = [InstallationMeasurements.CostRole, InstallationMeasurements.QualityRole,
        InstallationMeasurements.OperationsRole, Chief];

    internal static (long TeamMemberTokens, decimal TeamMemberUsd, long AssignmentTokens, decimal AssignmentUsd) Limits(string role)
        => role switch
        {
            InstallationMeasurements.CostRole => (180_000, 6m, 30_000, 1m),
            InstallationMeasurements.QualityRole => (100_000, 4m, 25_000, 1m),
            InstallationMeasurements.OperationsRole => (100_000, 4m, 20_000, 1m),
            Chief => (80_000, 3m, 20_000, 0.75m),
            _ => throw new ArgumentOutOfRangeException(nameof(role)),
        };

    internal object Read(string? teamMember = null)
    {
        var roles = installation.AssignmentRoster().Where(role => teamMember is null || role.Id == teamMember).ToArray();
        var history = History();
        return new
        {
            roles,
            assignments = teamMember is null ? history : history.Where(row => row.Current.Preview.Draft.TeamMember == teamMember)
                .Select(row => ProjectHistory(row, teamMember)).ToArray(),
            model = InstallationMeasurements.StandardModel,
            thinking = InstallationMeasurements.StandardEffort,
        };
    }

    internal InstallationAssignment[] History() => ledger.AssignmentLedger(state =>
        (state, state.Assignments.OrderByDescending(row => row.Current.ConfirmedAtUtc).ToArray()));

    private static InstallationAssignment ProjectHistory(InstallationAssignment row, string teamMember)
    {
        var revisions = row.Revisions.Where(revision => revision.Preview.Draft.TeamMember == teamMember).ToArray();
        var visible = revisions.Select(revision => revision.Preview.Revision).ToHashSet();
        return row with { Revisions = revisions, Occurrences = row.Occurrences.Where(item => visible.Contains(item.Revision)).ToArray() };
    }

    internal AssignmentPreview Preview(string requester, AssignmentRequest request, string? id, int? revision)
    {
        RequireStore();
        var now = clock.GetUtcNow().UtcDateTime;
        var draft = AssignmentDraft.Resolve(request, now);
        if (!installation.AssignmentRoster().Any(row => row.Id == draft.TeamMember && row.Areas.Contains(draft.Scope)))
            throw AssignmentDraft.Invalid("Choose an approved fact area for this team member.");
        return ledger.AssignmentLedger(state =>
        {
            var nextRevision = id is null ? 1 : Editable(state.Find(id), revision, draft.DueAtUtc).Current.Preview.Revision + 1;
            var preview = AssignmentPreview.Create(requester, draft, id, nextRevision);
            var drafts = state.Drafts.Where(row => row.ExpiresAtUtc > now && row.Preview.Id != preview.Id).ToArray();
            if (drafts.Length >= 100) throw Conflict("Too many drafts are awaiting confirmation.");
            return (state with { Drafts = [.. drafts, new PendingAssignment(preview, requester, now.AddMinutes(30))] }, preview);
        });
    }

    internal InstallationAssignment Confirm(string requester, string previewId)
    {
        RequireStore();
        var now = clock.GetUtcNow().UtcDateTime;
        return ledger.AssignmentLedger(state =>
        {
            var replay = state.Assignments.FirstOrDefault(row => row.Revisions.Any(revision =>
                revision.Preview.Id == previewId && revision.Requester == requester));
            if (replay is not null) return (state, replay);
            var pending = state.Drafts.FirstOrDefault(row => row.Preview.Id == previewId
                && row.Requester == requester && row.ExpiresAtUtc > now)
                ?? throw Conflict("Preview the exact assignment again before confirming.");
            var preview = pending.Preview;
            var current = preview.Revision == 1
                ? new InstallationAssignment(preview.AssignmentId, "active", [], null, null, 0, [])
                : Editable(state.Find(preview.AssignmentId), preview.Revision - 1, preview.Draft.DueAtUtc);
            var updated = current.Schedule(new(preview, requester, now));
            return (state.Put(updated) with { Drafts = state.Drafts.Where(row => row.Preview.Id != previewId).ToArray() }, updated);
        });
    }

    internal InstallationAssignment Control(string id, string action, int revision, string? occurrence)
    {
        RequireStore();
        var now = clock.GetUtcNow().UtcDateTime;
        return ledger.AssignmentLedger(state =>
        {
            var row = state.Find(id);
            if (row.Current.Preview.Revision != revision) throw Conflict("Reload the current assignment revision.");
            var next = action switch
            {
                "pause" when row.State == "active" => row with { State = "paused" },
                "resume" when row.State == "paused" => row with { State = "active" },
                "cancel" when row.State is "active" or "paused" => row with
                {
                    State = "cancelled", NextDueUtc = null, EarliestAtUtc = null,
                    Occurrences = row.Occurrences.Select(item => Cancel(row, item)).ToArray(),
                },
                "run-next" when row.State == "active" && row.NextDueUtc is not null => row with { EarliestAtUtc = now },
                "retry" when row.State == "active" && row.Occurrences.FirstOrDefault(item =>
                    item.Key == occurrence && item.State == "held") is { } held
                    => row.Update(held.Execution is { State: "interrupted" } execution && held.Reservation?.Card is not null
                        ? held with { State = "awaiting-evidence", Reason = "execution-queued",
                            Execution = execution with { State = "queued" } }
                        : held with { State = "pending", Reason = null }),
                // A cancelled assignment only rechecks a card already written for its reservation; it admits nothing new.
                "retry" when row.State == "cancelled" && row.Occurrences.FirstOrDefault(item =>
                    item.Key == occurrence && NeedsCardReconciliation(item)) is { } unlinked
                    => row.Update(Cancel(row, unlinked)),
                _ => throw Conflict("That action is unavailable in the current assignment state."),
            };
            return (state.Put(next), next);
        });
    }

    internal InstallationAssignment Accept(string requester, string id, string key, string? version, string? evidence)
    {
        RequireStore();
        version = version?.Trim().ToLowerInvariant();
        evidence = evidence?.Trim();
        if (evidence is not { Length: > 0 and <= 1800 })
            throw AssignmentDraft.Invalid("Describe how the accepted result satisfies the finish condition.");
        var row = ledger.AssignmentLedger(state => (state, state.Find(id)));
        var item = row.Occurrences.FirstOrDefault(candidate => candidate.Key == key)
            ?? throw Conflict("The assignment occurrence is unavailable.");
        if (item.Finish is { } prior && prior.ResultVersion == version && prior.Evidence == evidence)
            return row;
        if (version is null || item.State is not ("awaiting-evidence" or "held") || item.Reservation is not { Project: { } project, Card: not null } action
            || projects.FindById(project) is not { } target || research.FindReservedCard(action, target) is not { } card
            || card.CreationSource != AssignmentCardPolicy.SourcePrefix + key
            || card.State is not (TaskStates.Completed or TaskStates.Archive)
            || !history.IsAcceptedAssignmentResult(card, version))
            throw Conflict("Select the exact accepted result from this occurrence's card.");
        return ledger.AssignmentLedger(state =>
        {
            var current = state.Find(id);
            var latest = current.Occurrences.Single(candidate => candidate.Key == key);
            if (latest != item)
            {
                if (latest.Finish is { } finish && finish.ResultVersion == version && finish.Evidence == evidence)
                    return (state, current);
                throw Conflict("The occurrence changed while its evidence was checked.");
            }
            var updated = current.Update(item with
            {
                State = "accepted", Reason = null,
                Finish = new(requester, clock.GetUtcNow().UtcDateTime, version, evidence),
                Reservation = action with { Status = "released" },
            });
            if (updated.State is "active" or "paused" && updated.NextDueUtc is null
                && updated.Occurrences.All(candidate => candidate.State == "accepted"))
                updated = updated with { State = "completed" };
            return (state.Put(updated), updated);
        });
    }

    internal void Sweep(DateTime now, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(configuration["TaskRepository"])) return;
        var ids = ledger.AssignmentLedger(state => (state, state.Assignments
            .Where(row => row.State == "active" || row.State == "cancelled" && row.Occurrences.Any(NeedsCardReconciliation))
            .Select(row => row.Id).ToArray()));
        foreach (var id in ids)
        {
            ct.ThrowIfCancellationRequested();
            var row = ledger.AssignmentLedger(state =>
            {
                var current = state.Find(id);
                if (current.State == "cancelled")
                {
                    var reconciled = ReconcileCancelled(current);
                    return (reconciled == current ? state : state.Put(reconciled), reconciled);
                }
                if (current.State != "active" || current.NextDueUtc is not { } due || current.EarliestAtUtc > now)
                    return (state, current);
                var preview = current.Current.Preview;
                var key = TeamMemberSchedulingService.Key(InstallationModelWatch.ScopeId, preview.Draft.TeamMember, due,
                    $"{id}/{preview.Revision}");
                var updated = current.Advance(new(key, preview.Revision, due, "pending", null));
                return (state.Put(updated), updated);
            });
            if (row.State != "active") continue;
            foreach (var occurrence in row.Occurrences.Where(item => item.State is "pending" or "reserved"))
                Publish(id, occurrence.Key, now);
        }
    }

    private void Publish(string id, string key, DateTime now)
    {
        // Activation's lock precedes the scheduling ledger lock, as it does for GP-2.
        var revision = ledger.AssignmentLedger(state =>
        {
            var row = state.Find(id);
            return (state, row.Revisions[row.Occurrences.Single(item => item.Key == key).Revision - 1]);
        });
        // A card already written for a durable reservation is linked without a new admission check.
        if (ledger.AssignmentLedger(state => Reconcile(state, id, key, revision))) return;
        var role = revision.Preview.Draft.TeamMember;
        var activation = installation.CurrentActivation(role);
        var principal = security.InstallationTeamMemberPrincipal(role);
        if (activation is null || principal is null ||
            !installation.WithActiveDuty(role, activation.ActivationRevision, principal, active =>
            {
                var reserved = ledger.AssignmentLedger(state => Reserve(state, id, key, revision, active, principal, now));
                if (reserved is not null)
                    ledger.AssignmentLedger(state => CreateCard(state, id, key, revision, active));
                return true;
            }))
            ledger.AssignmentLedger(state => Hold(state, id, key, "team-member-authority-unavailable"));
    }

    private (AssignmentLedgerState, AssignmentOccurrence?) Reserve(AssignmentLedgerState state, string id, string key,
        AssignmentRevision revision, TeamMemberActivationV1 activation, string principal, DateTime now)
    {
        var row = state.Find(id);
        var item = row.Occurrences.Single(candidate => candidate.Key == key);
        if (row.State != "active" || item.State is not ("pending" or "reserved")) return (state, null);
        var draft = revision.Preview.Draft;
        var project = item.Reservation is { Project: { } original }
            ? projects.FindById(original)
            : projects.FindByIdOrDisplayName((configuration["InstallationTeamMembers:MaintenanceProject"] ?? configuration["InstallationPersonas:MaintenanceProject"]));
        if (project is not { Archived: false }) return Hold(state, id, key, "maintenance-project-unavailable");
        if (item.ActivationRevision is { } previous && previous != activation.ActivationRevision
            || !activation.Scope.Areas.Contains(draft.Scope)
            || !security.CanDraftInstallationAssignment(revision.Requester, principal, project.Id))
            return Hold(state, id, key, "team-member-authority-unavailable");
        if (item.Reservation is not null)
        {
            // A retried hold keeps its durable reservation; restore it so the card write can resume.
            var resumed = item with { State = "reserved", Reason = null };
            return (state.Put(row.Update(resumed)), resumed);
        }
        var (tokens, usd, hold) = research.AssignmentEnvelope(draft.TeamMember, activation, key, draft.CostCapUsd, now);
        if (hold is not null) return Hold(state, id, key, hold);
        var reserved = item with
        {
            State = "reserved",
            Principal = principal,
            ActivationRevision = activation.ActivationRevision,
            Reservation = new("persona-assignment-" + InstallationResearchCards.Hash(key), key, "reserved",
                null, project.Id, null, tokens, usd, now),
        };
        return (state.Put(row.Update(reserved)), reserved);
    }

    private (AssignmentLedgerState, bool) CreateCard(AssignmentLedgerState state, string id, string key,
        AssignmentRevision revision, TeamMemberActivationV1 activation)
    {
        var row = state.Find(id);
        var item = row.Occurrences.Single(candidate => candidate.Key == key);
        if (row.State != "active" || item.State != "reserved" || item.Reservation is not { } action
            || item.Principal is not { } principal || action.Project is not { } project
            || projects.FindById(project) is not { Archived: false } target
            || !security.CanDraftInstallationAssignment(revision.Requester, principal, project))
            return (state, false);

        if (research.FindReservedCard(action, target) is { } existing)
            return Link(state, id, key, revision, existing);

        var draft = revision.Preview.Draft;
        var card = tasks.CreateInstallationResearch(new CreateTaskRequest
        {
            Id = action.Id, Project = project, Title = $"Research assignment for {draft.TeamMember}",
            Agent = "codex", CliType = "codex", CreationSource = AssignmentCardPolicy.SourcePrefix + key,
            CreatedBy = TimelineActors.TeamMember(activation.TeamMemberId, key), OwnerClientId = revision.Requester,
            Mode = TaskModes.Research, TargetState = TaskStates.Backlog, NoBranchExpected = true,
            RequiresIntegration = false, AllowWebAccess = false, Model = InstallationMeasurements.StandardModel,
            ModelExplicit = true, ThinkingLevel = InstallationMeasurements.StandardEffort, ThinkingLevelExplicit = true,
            PromptMarkdown = $"""
                Prepare the confirmed research deliverable using approved facts in {draft.Scope}.
                Deliverable: {draft.Deliverable}
                Finish condition: {draft.FinishCondition}
                Cite evidence and include coverage and gaps in the result.
                Assignment occurrence: {key}
                Budget reservation: {action.ReservedTokens} tokens, USD {action.ReservedUsd}.
                """,
        });
        if (card is null)
            return (Hold(state, id, key, "card-draft-unavailable").Item1, false);
        return (state.Put(row.Update(Drafted(item, action, card))), true);
    }

    private (AssignmentLedgerState, bool) Reconcile(AssignmentLedgerState state, string id, string key,
        AssignmentRevision revision)
    {
        var item = state.Find(id).Occurrences.Single(candidate => candidate.Key == key);
        if (item.State is not ("pending" or "reserved") || item.Reservation is not { } action
            || FindUnlinkedCard(action) is not { } card)
            return (state, false);
        return Link(state, id, key, revision, card);
    }

    private InstallationAssignment ReconcileCancelled(InstallationAssignment row)
    {
        var updated = row;
        // The cancel validation links a matching card, keeps a mismatched card held and releases a missing card's reservation.
        foreach (var item in row.Occurrences.Where(NeedsCardReconciliation))
        {
            var next = Cancel(row, item);
            if (next != item) updated = updated.Update(next);
        }
        return updated;
    }

    private static bool NeedsCardReconciliation(AssignmentOccurrence item)
        => item is { State: "held", Reason: CardReconciliationRequired };

    private TaskInfo? FindUnlinkedCard(InstallationResearch action)
        => action is { Card: null, Project: { } project } && projects.FindById(project) is { } target
            ? research.FindReservedCard(action, target)
            : null;

    private static (AssignmentLedgerState, bool) Link(AssignmentLedgerState state, string id, string key,
        AssignmentRevision revision, TaskInfo card)
    {
        var row = state.Find(id);
        var item = row.Occurrences.Single(candidate => candidate.Key == key);
        if (item.State is not ("pending" or "reserved") || item.Reservation is not { } action) return (state, false);
        if (!Matches(card, key, revision))
            return (Hold(state, id, key, CardReconciliationRequired).Item1, true);
        return (state.Put(row.Update(Drafted(item, action, card.Id))), true);
    }

    private static bool Matches(TaskInfo card, string key, AssignmentRevision revision)
        => card.CreationSource == AssignmentCardPolicy.SourcePrefix + key && card.OwnerClientId == revision.Requester
            && card.CreatedBy == TimelineActors.TeamMember(revision.Preview.Draft.TeamMember, key)
            && File.Exists(Path.Combine(card.FolderPath, "prompt.md"));

    private static AssignmentOccurrence Drafted(AssignmentOccurrence item, InstallationResearch action, string card)
        => item with { State = "awaiting-evidence", Reason = ExecutionHold, Reservation = action with { Status = "drafted", Card = card } };

    private static (AssignmentLedgerState, AssignmentOccurrence?) Hold(AssignmentLedgerState state,
        string id, string key, string reason)
    {
        var row = state.Find(id);
        var item = row.Occurrences.Single(candidate => candidate.Key == key);
        if (row.State != "active" || item.State is not ("pending" or "reserved")) return (state, null);
        return (state.Put(row.Update(item with { State = "held", Reason = reason })), null);
    }

    private AssignmentOccurrence Cancel(InstallationAssignment row, AssignmentOccurrence item)
    {
        // A linked card keeps its finish receipt path, including any independently submitted evidence.
        if (item.State == "accepted") return item;
        if (item.Execution is { State: not "published" } execution && item.Reservation?.Card is not null)
            return EndExecution(item, execution, "cancelled", "owner-cancelled");
        if (item.State == "awaiting-evidence") return item;
        var action = item.Reservation;
        if (action is not null && FindUnlinkedCard(action) is { } card)
        {
            // A written card is linked only when it matches its confirmed occurrence, as recovery requires.
            return Matches(card, item.Key, row.Revisions[item.Revision - 1])
                ? Drafted(item, action, card.Id)
                : item with { State = "held", Reason = CardReconciliationRequired };
        }
        return item with
        {
            State = "cancelled", Reason = "owner-cancelled",
            Reservation = action is null ? null : action with { Status = "released" },
        };
    }

    private static InstallationAssignment Editable(InstallationAssignment row, int? revision, DateTime due)
        => row.State is "active" or "paused" && row.NextDueUtc is not null
            && row.Occurrences.All(item => item.DueAtUtc < due)
            && row.Current.Preview.Revision == revision && row.Current.Preview.Draft.Cadence != "once"
            ? row : throw Conflict("Reload the current recurring assignment before editing future work.");

    private void RequireStore()
    {
        if (string.IsNullOrWhiteSpace(configuration["TaskRepository"]))
            throw Conflict("Installation assignment storage is unavailable.");
    }

    private static SecurityOperationException Conflict(string message) => new(409, "assignment-conflict", message);
}
