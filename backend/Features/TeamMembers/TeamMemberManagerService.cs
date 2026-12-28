using AgentStudio.TaskServer.Contracts;
using System.Text.Json;
using AgentStudio.Bus;
using AgentStudio.DecisionRecords;
using AgentStudio.Operator;
using AgentStudio.Runner;
using AgentStudio.Security;
using AgentStudio.Shared;
using AgentStudio.Tasks;

namespace AgentStudio.TeamMembers;

public sealed record TeamMemberManagerRequest(string? ItemId = null, string? CardId = null,
    string? TargetState = null, string? Revision = null, int? TargetIndex = null,
    int? Adjustment = null, string? Reason = null, string? FromTeamMemberId = null,
    string? ToTeamMemberId = null, int? Tokens = null, IReadOnlyList<DecisionCitationV1>? Citations = null);

public sealed record TeamMemberManagerReceipt(string Id, string WorkspaceId, string Operation,
    string Actor, string GrantId, DateTime AtUtc, string Outcome, string? Refusal,
    string? ItemId, string? CardId, string? PreviousLane, string? TargetLane,
    string? PreviousRevision, string? NextRevision, int? PreviousImportance,
    int? NextImportance, string? FromTeamMemberId, string? ToTeamMemberId, int? Tokens,
    string? PromotedTaskKey = null,
    DateTime? UndoneAtUtc = null, bool CalibrationReversal = false,
    int? PreviousIndex = null, string? Reason = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string? DecisionId = null);

/// <summary>Applies manager T1 bounds after the access middleware has admitted the grant.</summary>
public sealed class TeamMemberManagerService
{
    private readonly object _gate = new();
    private readonly SemaphoreSlim _serial = new(1, 1);
    private readonly string? _root;
    private readonly TeamMemberItemStore _items;
    private readonly TeamMemberActivationStore _activations;
    private readonly TeamMemberProposalLifecycle _proposals;
    private readonly TaskScannerService _cards;
    private readonly TaskTransitionService _transitions;
    private readonly TaskStateMachine _states;
    private readonly RunLeaseService _leases;
    private readonly OperatorCoordinationStore _attention;
    private readonly TimelineLog _timeline;
    private readonly AccessSecurityStore _security;
    private readonly AgentMessageBusStore _bus;
    private readonly TimeProvider _time;
    private readonly StudioDecisionStore _decisions;
    private readonly TeamMemberSchedulingService? _scheduling;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        TypeInfoResolver = TeamMemberDataNames.StorageResolver,
        WriteIndented = true };

    public TeamMemberManagerService(IConfiguration config, TeamMemberItemStore items,
        TeamMemberActivationStore activations, TeamMemberProposalLifecycle proposals,
        TaskScannerService cards, TaskTransitionService transitions,
        TaskStateMachine states,
        RunLeaseService leases,
        OperatorCoordinationStore attention, TimelineLog timeline,
        AccessSecurityStore security, AgentMessageBusStore bus, TimeProvider time, StudioDecisionStore decisions,
        TeamMemberSchedulingService? scheduling = null)
    {
        _root = config["TaskRepository"];
        if (!string.IsNullOrWhiteSpace(_root))
            TeamMemberStorageFolders.Migrate(Path.Combine(_root, ".metadata", ManagerFolder));
        _items = items; _activations = activations; _proposals = proposals;
        _cards = cards; _transitions = transitions; _states = states;
        _leases = leases; _attention = attention;
        _timeline = timeline; _security = security; _bus = bus; _time = time; _decisions = decisions; _scheduling = scheduling;
    }

    public IReadOnlyList<TeamMemberManagerReceipt> List(string workspaceId)
    {
        lock (_gate) return [.. Load(workspaceId)];
    }

    public async Task<TeamMemberManagerReceipt> RecordExpiryAsync(string workspaceId, string teamMemberId,
        string itemId, string sessionId, string grantId, DateTime now, CancellationToken ct)
    {
        var receipt = new TeamMemberManagerReceipt("pmr_" + Guid.CreateVersion7().ToString("N"),
            workspaceId, "team-member.decision.expire", "persona:" + teamMemberId + "/session:" + sessionId,
            grantId, now, "applied", null, itemId, null, null, null, null, null,
            null, null, null, null, null);
        var input = _items.Find(workspaceId, itemId);
        StudioDecisionSource[] sources = input is null ? [] :
        [
            StudioDecisionSource.Capture("team-member-item", input.Id,
                new { input.Id, input.DeadlineUtc, State = "open" }),
        ];
        if (input?.DecisionId is { } existing)
        {
            receipt = receipt with { DecisionId = existing };
            var decider = new StudioDecisionDecider("team-member", receipt.Actor, "expired", now)
                .WithSources(sources, [new(input.Id, DecisionCitationV1.Decisive, "The decision deadline elapsed.")]);
            _decisions.Append(existing, $"item-expiry:{input.History.Count}",
                new("item-expiry", now, StudioDecisionStatuses.Decided, "expired", "The decision deadline elapsed.", [decider]),
                _ =>
                {
                    Write(workspaceId, all => all.Add(receipt));
                    return true;
                });
        }
        else
            receipt = SaveDecision(receipt, teamMemberId, sources);
        var delegatedBy = _security.ListStandingGrants()
            .FirstOrDefault(g => g.Id == grantId)?.IssuedBy;
        _security.AppendTeamMemberAudit(receipt.Actor, "team-member.decision.expire", workspaceId,
            teamMemberId, new { receipt.Id, receipt.ItemId, receipt.GrantId, delegatedBy });
        foreach (var link in _items.Find(workspaceId, itemId)?.Evidence
                     .Where(e => e.Ref.StartsWith("card:", StringComparison.Ordinal))
                     .Select(e => e.Ref[5..]) ?? [])
            if (_cards.FindJob(link) is { } card)
                _timeline.Append(card.FolderPath, "team-member-manager", receipt.Actor,
                    "Decision request expired", details: new Dictionary<string, string>
                    { ["receiptId"] = receipt.Id, ["grantId"] = grantId, ["decisionId"] = receipt.DecisionId ?? "" });
        if (_root is not null)
        {
            await _bus.RegisterParticipantAsync(_root, new AgentParticipant
                { Id = "persona:" + teamMemberId, Kind = "TeamMember", DisplayName = teamMemberId }, ct);
            await _bus.AppendAsync(_root, new AgentMessage
            {
                Id = Guid.CreateVersion7().ToString("N"), CreatedAt = now,
                ParticipantId = "persona:" + teamMemberId, Role = "actor", Kind = "advisory",
                Severity = "Info", Summary = "Decision request expired",
                CorrelationId = receipt.Id, Payload = JsonSerializer.SerializeToElement(receipt, Json),
            }, ct);
        }
        return receipt;
    }

    public async Task<TeamMemberManagerReceipt> UndoAsync(string workspaceId, string receiptId,
        HumanPrincipal owner, CancellationToken ct)
    {
        await _serial.WaitAsync(ct);
        try
        {
        _security.RequireTeamMemberOwner(owner);
        var now = _time.GetUtcNow().UtcDateTime;
        TeamMemberManagerReceipt original;
        lock (_gate)
            original = Load(workspaceId).FirstOrDefault(r => r.Id == receiptId)
                ?? throw new TeamMemberManagerRefusal("manager-receipt-not-found");
        if (original.Outcome != "applied" || original.UndoneAtUtc is not null
            || now > original.AtUtc.AddHours(24))
            throw new TeamMemberManagerRefusal("manager-undo-unavailable");
        var actor = "human:" + owner.User.Id;
        string? restoredRevision = null;
        switch (original.Operation)
        {
            case "team-member.importance.adjust":
                _items.UndoManagerItem(workspaceId, original.ItemId!, original.NextImportance,
                    original.PreviousImportance, false, actor, now);
                break;
            case "team-member.proposal.accept":
            {
                var accepted = _items.Find(workspaceId, original.ItemId ?? "");
                // A lesson that keeps or replaces a change creates no card.
                var card = accepted is { Lesson: not null, DraftCard: false } ? null
                    : _cards.FindJob(original.PromotedTaskKey ?? "")
                        ?? throw new TeamMemberManagerRefusal("promoted-card-not-found");
                if (card is not null && card.State != TaskStates.Preparation)
                    throw new TeamMemberManagerRefusal("promoted-card-started");
                // The lesson goes first: a repeated undo accepts that it is gone, but not an archived card.
                if (accepted is { Lesson: not null } && !_proposals.UndoLesson(accepted, actor))
                    throw new TeamMemberManagerRefusal("undo-state-changed");
                if (card is not null)
                {
                    var moved = await _transitions.MoveAsync(card.Id, TaskStates.Archive,
                        card.WatchPath, ct, cause: actor, reason: "Owner undid manager promotion");
                    if (moved.Status != MoveJobStatus.Success)
                        throw new TeamMemberManagerRefusal("promotion-undo-refused");
                }
                _items.UndoManagerItem(workspaceId, original.ItemId!, null, null, true, actor, now);
                break;
            }
            case "card.requeue":
            {
                var card = _cards.FindJob(original.CardId ?? "")
                    ?? throw new TeamMemberManagerRefusal("card-not-found");
                if (card.State != original.TargetLane ||
                    OperatorCoordinationStore.Revision(card.FolderPath) != original.NextRevision)
                    throw new TeamMemberManagerRefusal("undo-state-changed");
                if (original.PreviousLane == original.TargetLane)
                {
                    if (!_states.SetOrderInLane(card.Id, card.WatchPath,
                            original.PreviousIndex ?? 0))
                        throw new TeamMemberManagerRefusal("lane-undo-refused");
                }
                else
                {
                    var moved = await _transitions.MoveAsync(card.Id, original.PreviousLane!,
                        card.WatchPath, ct, targetIndex: original.PreviousIndex,
                        cause: actor, reason: "Owner undid manager lane move",
                        expectedSourceState: original.TargetLane);
                    if (moved.Status != MoveJobStatus.Success)
                        throw new TeamMemberManagerRefusal("lane-undo-refused");
                }
                if (_cards.FindJob(card.Id, card.WatchPath) is { } restored)
                    restoredRevision = OperatorCoordinationStore.Revision(restored.FolderPath);
                break;
            }
            case "team-member.budget.rebalance":
                _activations.Rebalance(workspaceId, original.ToTeamMemberId!,
                    original.FromTeamMemberId!, original.Tokens!.Value, actor, now);
                break;
            case "team-member.pause":
                _activations.Resume(workspaceId, original.ToTeamMemberId!,
                    new TeamMemberChangeRequest("Owner undid manager pause"), owner);
                break;
            case "team-member.decision.expire":
                _items.UndoManagerItem(workspaceId, original.ItemId!, null, null,
                    false, actor, now, unexpire: true);
                break;
            default: throw new TeamMemberManagerRefusal("manager-undo-unavailable");
        }
        var undo = original with { Id = "pmr_" + Guid.CreateVersion7().ToString("N"),
            Actor = actor, AtUtc = now, Outcome = "owner-undo", UndoneAtUtc = now,
            CalibrationReversal = true, PreviousRevision = original.NextRevision,
            NextRevision = restoredRevision ?? original.NextRevision };
        bool LinkUndo(string _)
        {
            Write(workspaceId, all =>
            {
                var index = all.FindIndex(r => r.Id == receiptId);
                all[index] = original with { UndoneAtUtc = now };
                all.Add(undo);
            });
            return true;
        }

        if (original.DecisionId is { } id)
            _decisions.Append(id, "manager-undo:" + receiptId,
                new("manager-undo", now, StudioDecisionStatuses.Overridden, "owner-undo",
                    "Owner undid manager action.", [new("owner", actor, "owner-undo", now)]), LinkUndo);
        else
            LinkUndo("");
        _security.AppendTeamMemberAudit(actor, "team-member.manager.owner-undo", workspaceId,
            original.Actor, new { receiptId, undoId = undo.Id, original.GrantId });
        IEnumerable<string> itemCards = original.ItemId is { } linkedItemId
            ? _items.Find(workspaceId, linkedItemId)?.Evidence
                .Where(e => e.Ref.StartsWith("card:", StringComparison.Ordinal))
                .Select(e => e.Ref[5..]) ?? [] : [];
        foreach (var linkedCard in itemCards.Concat(original.CardId is { } cardId ? [cardId] : [])
                     .Distinct(StringComparer.Ordinal))
            if (_cards.FindJob(linkedCard) is { } cardAfter)
                _timeline.Append(cardAfter.FolderPath, "team-member-manager-undo", actor,
                    "Owner undid manager action", details: new Dictionary<string, string>
                    { ["receiptId"] = receiptId, ["grantId"] = original.GrantId, ["decisionId"] = undo.DecisionId ?? "" });
        if (_root is not null)
            await _bus.AppendAsync(_root, new AgentMessage
            {
                Id = Guid.CreateVersion7().ToString("N"), CreatedAt = now,
                ParticipantId = "persona:" + original.Actor.Split('/')[0].Replace("persona:", "", StringComparison.Ordinal),
                Role = "system", Kind = "advisory", Severity = "Info",
                Summary = "Owner undid manager action", CorrelationId = undo.Id,
                Payload = JsonSerializer.SerializeToElement(undo, Json),
            }, ct);
        return undo;
        }
        finally { _serial.Release(); }
    }

    public async Task<TeamMemberManagerReceipt> ApplyAsync(string workspaceId, string teamMemberId,
        string operation, TeamMemberManagerRequest request, ServiceAccountPrincipal principal,
        CancellationToken ct)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        var actor = principal.ActorId;
        var grant = _security.ListStandingGrants(principal.AccountId).FirstOrDefault(g =>
            g.RevokedAt is null && g.ExpiresAt > now && g.Operations.Contains(operation));
        var grantId = grant?.Id ?? "none";
        var receipt = new TeamMemberManagerReceipt("pmr_" + Guid.CreateVersion7().ToString("N"),
            workspaceId, operation, actor, grantId, now, "applied", null,
            request.ItemId, request.CardId, null, request.TargetState, request.Revision,
            null, null, null, request.FromTeamMemberId, request.ToTeamMemberId, request.Tokens,
            Reason: request.Reason);
        IReadOnlyList<StudioDecisionSource> sources = [];
        IReadOnlyList<DecisionCitationV1>? citations = null;
        TeamMemberOccurrenceReceipt? run = null;
        await _serial.WaitAsync(ct);
        try
        {
        try
        {
            if (principal.Origin != ServiceAccountOrigins.TeamMember || principal.TeamMemberId != teamMemberId
                || principal.TeamMemberWorkspaceId != workspaceId || grant is null)
                throw new TeamMemberManagerRefusal("manager-grant-required");
            if (!_security.ListStandingGrants(principal.AccountId).Any(g => g.Id == grantId
                && g.RevokedAt is null && g.ExpiresAt > _time.GetUtcNow().UtcDateTime))
                throw new TeamMemberManagerRefusal("manager-grant-required");
            var activation = _activations.FindInstance(workspaceId, teamMemberId);
            if (activation is null || activation.State != TeamMemberStates.Active)
                throw new TeamMemberManagerRefusal("manager-not-active");
            TeamMemberManagerPolicy.RequireRole(activation.RoleId ?? activation.Descriptor.Id, operation);
            if (string.IsNullOrWhiteSpace(request.Reason) || request.Reason.Length > 500)
                throw new TeamMemberManagerRefusal("reason-required");
            if (request.Citations is { } supplied &&
                (supplied.Count > 40 || supplied.Any(citation => citation?.IsValid() != true)))
                throw new TeamMemberManagerRefusal("invalid-decision-citations");
            run = _scheduling?.Receipts(workspaceId).FirstOrDefault(candidate =>
                candidate.Key == principal.OccurrenceId && candidate.TeamMemberId == activation.TeamMemberId);
            if (run?.ClaimToken is { } token)
                sources =
                [
                    .. TeamMemberOccurrenceService.LoadGrounds(_root, token, run.GroundsDigest)?.DecisionReadSources ?? [],
                    .. run.HistoryReadSources ?? [],
                ];
            citations = request.Citations;
            var prior = List(workspaceId);
            switch (operation)
            {
                case "team-member.importance.adjust":
                {
                    var old = _items.Find(workspaceId, request.ItemId ?? "")
                        ?? throw new TeamMemberManagerRefusal("item-not-found");
                    if (_activations.FindByRecordKey(workspaceId, old.TeamMemberId)?.State == TeamMemberStates.Retired)
                        throw new TeamMemberManagerRefusal("team-member-retired");
                    RequireItemScope(activation, old);
                    var next = _items.Adjust(workspaceId, old.Id, request.Adjustment ?? 0,
                        request.Reason, actor, now);
                    receipt = receipt with { PreviousImportance = old.Importance, NextImportance = next.Importance };
                    break;
                }
                case "team-member.proposal.accept":
                {
                    var item = _items.Find(workspaceId, request.ItemId ?? "")
                        ?? throw new TeamMemberManagerRefusal("item-not-found");
                    RequireItemScope(activation, item);
                    TeamMemberManagerPolicy.RequirePromotion(item, teamMemberId,
                        prior.Count(r => r.Operation == operation && r.Outcome == "applied" &&
                            r.AtUtc.Date == now.Date && r.Actor.StartsWith("persona:" + teamMemberId + "/", StringComparison.Ordinal)));
                    var accepted = _proposals.Decide(workspaceId, item.Id,
                        new TeamMemberItemDecision(TeamMemberProposalLifecycle.Accepted, request.Reason), now, actor,
                        activation.InstanceId ?? teamMemberId, sources, citations, run);
                    receipt = receipt with { PromotedTaskKey = accepted.PromotedTaskKey, DecisionId = accepted.DecisionId };
                    break;
                }
                case "card.requeue":
                {
                    await LeaseEndpoints.ClaimGate.WaitAsync(ct);
                    try
                    {
                    var card = _cards.FindJob(request.CardId ?? "")
                        ?? throw new TeamMemberManagerRefusal("card-not-found");
                    if (!activation.Scope.Projects.Contains("*", StringComparer.Ordinal)
                        && !activation.Scope.Projects.Contains(card.ProjectName, StringComparer.OrdinalIgnoreCase))
                        throw new TeamMemberManagerRefusal("card-out-of-scope");
                    TeamMemberManagerPolicy.RequireMove(card, request.TargetState ?? "", request.TargetIndex,
                        prior.Count(r => r.Operation == operation && r.Outcome == "applied" &&
                            r.AtUtc.Date == now.Date && r.Actor.StartsWith("persona:" + teamMemberId + "/", StringComparison.Ordinal)));
                    if (_leases.Peek(card.TaskKey).Lease is not null)
                        throw new TeamMemberManagerRefusal("running-card-forbidden");
                    if (request.TargetIndex is not null && _cards.GetResidentIdentityFacts()
                        .Any(other => other.WatchPath == card.WatchPath
                            && other.State == request.TargetState
                            && _leases.Peek(other.TaskKey).Lease is not null))
                        throw new TeamMemberManagerRefusal("running-card-order-frozen");
                    if (_attention.Current(card.TaskKey) is { } held && held.Holder != actor)
                        throw new TeamMemberManagerRefusal("attention-held");
                    var revision = OperatorCoordinationStore.Revision(card.FolderPath);
                    if (request.Revision is null) throw new TeamMemberManagerRefusal("card-revision-required");
                    if (request.Revision != revision) throw new TeamMemberManagerRefusal("stale-card-revision");
                    if (_attention.Acquire(card.TaskKey, actor, false) is null)
                        throw new TeamMemberManagerRefusal("attention-held");
                    var moved = card.State == request.TargetState
                        ? _states.SetOrderInLane(card.Id, card.WatchPath, request.TargetIndex!.Value)
                            ? new MoveJobOutcome(MoveJobStatus.Success, NewFolderPath: card.FolderPath)
                            : new MoveJobOutcome(MoveJobStatus.NotFound)
                        : await _transitions.MoveAsync(card.Id, request.TargetState!, card.WatchPath,
                            ct, request.TargetIndex, cause: actor, reason: request.Reason,
                            expectedSourceState: card.State);
                    if (moved.Status != MoveJobStatus.Success)
                        throw new TeamMemberManagerRefusal("card-move-refused");
                    var current = _cards.FindJob(card.Id, card.WatchPath);
                    receipt = receipt with { PreviousLane = card.State,
                        PreviousIndex = Math.Max(0, card.Order - 1),
                        NextRevision = moved.NewFolderPath is { } newPath
                            ? OperatorCoordinationStore.Revision(newPath)
                            : current is null ? null : OperatorCoordinationStore.Revision(current.FolderPath) };
                    }
                    finally { LeaseEndpoints.ClaimGate.Release(); }
                    break;
                }
                case "team-member.budget.rebalance":
                {
                    var source = _activations.FindInstance(workspaceId, request.FromTeamMemberId ?? "");
                    var to = _activations.FindInstance(workspaceId, request.ToTeamMemberId ?? "");
                    if (source is null || to is null) throw new TeamMemberManagerRefusal("team-member-not-active");
                    var weekStart = now.Date.AddDays(-(((int)now.DayOfWeek + 6) % 7));
                    var movedFrom = prior.Where(r => r.Operation == operation && r.Outcome == "applied"
                        && r.AtUtc >= weekStart && r.FromTeamMemberId == source.TeamMemberId)
                        .Sum(r => r.Tokens ?? 0);
                    var movedTo = prior.Where(r => r.Operation == operation && r.Outcome == "applied"
                        && r.AtUtc >= weekStart && r.ToTeamMemberId == to.TeamMemberId)
                        .Sum(r => r.Tokens ?? 0);
                    TeamMemberManagerPolicy.RequireRebalance(request.Tokens ?? 0,
                        source.Allowance.TokensPerWeek + movedFrom,
                        to.Allowance.TokensPerWeek - movedTo, movedFrom, movedTo);
                    _activations.Rebalance(workspaceId, source.InstanceId ?? source.TeamMemberId, to.InstanceId ?? to.TeamMemberId,
                        request.Tokens!.Value, actor, now);
                    break;
                }
                case "team-member.pause":
                {
                    var target = request.ToTeamMemberId ?? "";
                    var targetActivation = _activations.FindInstance(workspaceId, target)
                        ?? throw new TeamMemberManagerRefusal("team-member-not-active");
                    var targetRole = targetActivation.RoleId ?? targetActivation.Descriptor.Id;
                    if (target == teamMemberId || targetRole is "chief-of-staff" or "budget-steward")
                        throw new TeamMemberManagerRefusal("pause-target-forbidden");
                    if (targetRole == "operations-warden" && _items.List(workspaceId).Any(i =>
                            i.State == "open" && i.Floor >= 90))
                        throw new TeamMemberManagerRefusal("warden-floor-open");
                    _activations.ManagerPause(workspaceId, target, actor, now);
                    break;
                }
                default: throw new TeamMemberManagerRefusal("manager-operation-forbidden");
            }
        }
        catch (TeamMemberManagerRefusal ex)
        {
            receipt = receipt with { Outcome = "refused", Refusal = ex.Code };
        }
        catch (TeamMemberDecisionConflictException ex)
        {
            receipt = receipt with { Outcome = "refused", Refusal = ex.Code };
        }
        catch (SecurityOperationException ex)
        {
            receipt = receipt with { Outcome = "refused", Refusal = ex.Code };
        }
        catch (ArgumentException)
        {
            receipt = receipt with { Outcome = "refused", Refusal = "manager-input-invalid" };
        }
        receipt = SaveDecision(receipt, teamMemberId, sources, citations, run);
        _security.AppendTeamMemberAudit(actor, "team-member.manager." + receipt.Outcome,
            workspaceId, teamMemberId, new { receipt.Id, receipt.Operation, receipt.GrantId,
                delegatedBy = grant?.IssuedBy, receipt.Refusal, receipt.ItemId,
                receipt.CardId, receipt.Reason });
        IEnumerable<string> itemCards = receipt.ItemId is { } itemId
            ? _items.Find(workspaceId, itemId)?.Evidence
                .Where(e => e.Ref.StartsWith("card:", StringComparison.Ordinal))
                .Select(e => e.Ref[5..]) ?? [] : [];
        var linkedCards = itemCards
            .Concat(receipt.CardId is { } cardId ? [cardId] : [])
            .Distinct(StringComparer.Ordinal);
        foreach (var linkedCard in linkedCards)
            if (_cards.FindJob(linkedCard) is { } cardAfter)
                _timeline.Append(cardAfter.FolderPath, "team-member-manager", actor,
                    $"Manager {operation}: {receipt.Outcome}", details: new Dictionary<string, string>
                    { ["receiptId"] = receipt.Id, ["grantId"] = receipt.GrantId,
                        ["refusal"] = receipt.Refusal ?? "", ["decisionId"] = receipt.DecisionId ?? "" });
        if (_root is not null)
        {
            await _bus.RegisterParticipantAsync(_root, new AgentParticipant
                { Id = "persona:" + teamMemberId, Kind = "TeamMember", DisplayName = teamMemberId }, ct);
            await _bus.AppendAsync(_root, new AgentMessage
            {
                Id = Guid.CreateVersion7().ToString("N"), CreatedAt = now,
                ParticipantId = "persona:" + teamMemberId, Role = "actor", Kind = "advisory",
                Severity = receipt.Outcome == "refused" ? "Warn" : "Info",
                Summary = $"Manager {operation}: {receipt.Outcome}", CorrelationId = receipt.Id,
                Payload = JsonSerializer.SerializeToElement(receipt, Json),
            }, ct);
        }
        return receipt;
        }
        finally { _serial.Release(); }
    }

    private List<TeamMemberManagerReceipt> Load(string workspaceId)
    {
        var path = TeamMemberDataNames.ReadPath(PathFor(workspaceId));
        return path is not null && File.Exists(path)
            ? JsonSerializer.Deserialize<List<TeamMemberManagerReceipt>>(File.ReadAllText(path), Json) ?? [] : [];
    }

    private static void RequireItemScope(TeamMemberActivationV1 activation, TeamMemberItemV1 item)
    {
        if (item.Project is not null && !activation.Scope.Projects.Contains("*", StringComparer.Ordinal)
            && !activation.Scope.Projects.Contains(item.Project, StringComparer.OrdinalIgnoreCase))
            throw new TeamMemberManagerRefusal("item-out-of-scope");
    }

    private TeamMemberManagerReceipt SaveDecision(TeamMemberManagerReceipt receipt, string teamMemberId,
        IReadOnlyList<StudioDecisionSource> sources, IReadOnlyList<DecisionCitationV1>? citations = null,
        TeamMemberOccurrenceReceipt? run = null)
    {
        bool Link(string id)
        {
            receipt = receipt with { DecisionId = id };
            Write(receipt.WorkspaceId, all => all.Add(receipt));
            return true;
        }

        if (receipt.DecisionId is { } shared)
        {
            Link(shared);
            return receipt;
        }

        var item = receipt.ItemId is { } itemId ? _items.Find(receipt.WorkspaceId, itemId) : null;
        var cardRefs = item?.Evidence.Select(e => e.Ref)
            .Where(reference => reference.StartsWith("card:", StringComparison.Ordinal))
            .Select(reference => reference[5..]) ?? [];
        var cards = cardRefs.Concat(receipt.CardId is { } cardId ? [cardId] : [])
            .Distinct(StringComparer.OrdinalIgnoreCase).Select(reference => _cards.FindJob(reference))
            .OfType<TaskInfo>().ToArray();
        var projects = cards.Select(card => card.ProjectName).Concat(item?.Project is { } project ? [project] : [])
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var subject = item?.Title ?? cards.FirstOrDefault()?.Title;
        var question = subject is null ? $"Should the manager apply {receipt.Operation}?"
            : $"Should the manager apply {receipt.Operation} to {subject}?";
        var places = new StudioDecisionPlaces
        {
            CardKeys = cards.Select(card => card.Key ?? card.Id).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            TeamMemberIds = new[] { teamMemberId, item?.InstanceId, receipt.FromTeamMemberId, receipt.ToTeamMemberId }
                .OfType<string>().Select(id => _activations.FindInstance(receipt.WorkspaceId, id)?.InstanceId ?? id)
                .Distinct(StringComparer.Ordinal).ToArray(),
        };
        var action = receipt.Operation switch
        {
            "card.requeue" when receipt.TargetLane is { } lane => $"Queue in {lane}",
            "team-member.importance.adjust" when receipt.NextImportance is { } score => $"Set importance to {score}",
            "team-member.proposal.accept" => "Accept proposal",
            "team-member.decision.expire" => "Expire decision request",
            "team-member.budget.rebalance" when receipt.Tokens is { } tokens => $"Transfer {tokens} tokens",
            "team-member.pause" => "Pause team member",
            _ => "Apply",
        };
        _decisions.Create("manager:" + receipt.Id, projects.Length == 1 ? projects[0] : null, question,
            [new("applied", action), new("refused", "Refused"), new("owner-undo", "Undone by owner")], places,
            new("manager-decision", receipt.AtUtc, StudioDecisionStatuses.Decided, receipt.Outcome,
                string.Join("\n", new[] { receipt.Reason, receipt.Refusal }.OfType<string>()),
                [new StudioDecisionDecider("team-member", run?.InstanceId ?? teamMemberId, receipt.Outcome, receipt.AtUtc)
                    .WithSources(sources, citations).WithRun(run is null ? null : StudioRunIds.TeamMember(run.WorkspaceId, run.Key)) with
                    { Model = run?.ActualModel ?? run?.Model, ThinkingLevel = run?.ThinkingLevel }]), Link);
        return receipt;
    }

    /// <summary>The one receipt write path: load, change and replace the ledger atomically.</summary>
    private void Write(string workspaceId, Action<List<TeamMemberManagerReceipt>> change)
    {
        lock (_gate)
        {
            var path = PathFor(workspaceId);
            if (path is null) return;
            var all = Load(workspaceId);
            change(all);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(all, Json));
            File.Move(temporary, path, true);
        }
    }

    private const string ManagerFolder = "team-member-manager";

    private string? PathFor(string workspaceId)
    {
        if (_root is null) return null;
        if (!TeamMemberSlug.Pattern().IsMatch(workspaceId))
            throw new ArgumentException("Invalid workspace id.");
        return Path.Combine(_root, ".metadata", ManagerFolder, workspaceId + ".json");
    }
}
