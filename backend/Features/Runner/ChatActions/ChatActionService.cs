using System.Text.Json;
using AgentStudio.Docs;
using AgentStudio.DecisionRecords;
using AgentStudio.Operator;
using AgentStudio.Orchestrator;
using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.Tasks;
using AgentStudio.TeamMembers;
using static AgentStudio.Tasks.TaskEndpointHelpers;

namespace AgentStudio.Runner;

/// <summary>Result of an approve, reject, undo or directive call.</summary>
public sealed record ChatActionOutcome(int StatusCode, ChatActionProposal? Proposal, string? Code = null, string? Error = null);

/// <summary>
/// Chat actions (CH-7, decisions CH-D2 and CH-D3 option A). The model only
/// proposes; this service validates every proposal against the allow-list and
/// the context's project, stores it on its reply turn, and executes it only
/// when the person approves it. Execution runs as the approving person
/// through the same handler and IAM check as the board route, and every
/// executed action is written to the operator log with the chat context and
/// turn id.
/// </summary>
public sealed class ChatActionService(
    ChatActionStore store,
    TaskScannerService scanner,
    ProjectRegistry projects,
    ProjectDocsService docs,
    ILogger<ChatActionService> logger,
    TimeProvider? clock = null,
    StudioDecisionStore? decisions = null,
    IServiceProvider? services = null)
{
    /// <summary>An approval that never finished (backend stopped mid-way) is closed as failed after this.</summary>
    internal static readonly TimeSpan StaleApproval = TimeSpan.FromMinutes(10);

    private const int MaxTitleLength = 200;
    private const int MaxPromptLength = 20_000;
    private static readonly string[] CreateLanes = [TaskStates.Backlog, TaskStates.Preparation, TaskStates.Ready];
    private static readonly string[] MoveLanes = [TaskStates.Backlog, TaskStates.Preparation, TaskStates.Ready];

    internal const string AcceptedLaneRefusal =
        "A chat proposal cannot move a card to 6-completed. Acceptance stays a Human Review decision.";

    private DateTime Now => (clock ?? TimeProvider.System).GetUtcNow().UtcDateTime;

    /// <summary>
    /// Validate and store the action blocks of one reply turn. A block that
    /// fails validation is stored as <see cref="ChatActionStatuses.Failed"/>
    /// with the reason, so the person sees it and nothing runs.
    /// </summary>
    public IReadOnlyList<ChatActionProposal> Propose(
        string projectName, string watchPath, string contextKey, string turnId,
        IReadOnlyList<ParsedChatAction> actions)
    {
        if (actions.Count == 0) return [];
        var now = Now;
        var proposals = actions.Select((action, index) =>
        {
            var proposal = NewProposal(projectName, contextKey, turnId, action, index) with { CreatedAt = now };
            if (action.Error is { } parseError)
                return proposal with { Status = ChatActionStatuses.Failed, Error = parseError, FinishedAt = now };
            var check = Validate(proposal, watchPath);
            return check.Error is { } error
                ? proposal with { Status = ChatActionStatuses.Failed, Error = error, Effect = check.Effect, FinishedAt = now }
                : proposal with { Effect = check.Effect, RequiresApproval = check.RequiresApproval, Undoable = check.Undoable };
        }).ToArray();
        store.Add(watchPath, contextKey, proposals);
        foreach (var proposal in proposals)
            logger.LogInformation(
                "[chat-actions] proposal {ProposalId} kind={Kind} status={Status} context={ContextKey} turn={TurnId}",
                proposal.Id, proposal.Kind, proposal.Status, contextKey, turnId);
        return proposals;
    }

    internal ChatActionProposal NewProposal(string project, string context, string turn, ParsedChatAction action, int index) =>
        new()
        {
            Id = $"{turn}-{index + 1}",
            ContextKey = context,
            Project = project,
            TurnId = turn,
            Kind = action.Kind ?? "",
            Args = action.Args.ValueKind == JsonValueKind.Object ? action.Args : EmptyArgs(),
            Rationale = action.Rationale,
            CreatedAt = Now,
        };

    internal void StoreMemberApprovals(string watchPath, string contextKey, IReadOnlyList<ChatActionProposal> approvals)
    {
        if (approvals.Count > 0) store.Add(watchPath, contextKey, approvals);
    }

    /// <summary>The context's proposals the coordinator sent to a second opinion.</summary>
    internal IReadOnlyList<ChatActionProposal> OpinionProposals(string watchPath, string contextKey) =>
        store.Read(watchPath, contextKey).Where(item => item.SecondOpinion).ToArray();

    /// <summary>Shows or withholds the approval block after an exchange. False when a person already acted on it.</summary>
    internal bool SettleOpinion(string watchPath, string contextKey, string id, bool supported)
    {
        var status = supported ? ChatActionStatuses.Proposed : ChatActionStatuses.Withheld;
        var (current, applied) = store.Update(watchPath, contextKey, id, proposal => proposal.Status != status
            && proposal.Status is ChatActionStatuses.AwaitingOpinion or ChatActionStatuses.Withheld or ChatActionStatuses.Proposed
                ? proposal with { Status = status } : null);
        return applied || current?.Status == status;
    }

    internal ActionCheck ValidateMemberProposal(ChatActionProposal proposal, string watchPath)
    {
        if (proposal.Kind == ChatActionKinds.CardCreate && Lane(proposal.Args, TaskStates.Backlog) != TaskStates.Backlog)
            return new("A team member can propose a Backlog card.", "", true, false);
        if (proposal.Kind == ChatActionKinds.DocumentMove && FindDocument(proposal, out _) is { } document &&
            DocumentColumn(document) == DossierKinds.DraftColumn &&
            DossierKinds.Column(document.Kind, String(proposal.Args, "to")?.Trim(), String(proposal.Args, "to")?.Trim() ?? "") != DossierKinds.DraftColumn)
            return new("Use document.publish to publish a Draft.", "", true, false);
        return Validate(proposal, watchPath);
    }

    internal ChatActionProposal? PrepareMemberChange(ChatActionProposal proposal, TeamMemberActivationV1 member)
    {
        try
        {
            return services?.GetRequiredService<ChatConfigurationChanges>().Prepare(
                proposal with { ProposedByMember = ChatRecipient.FromMember(member).Handle }, proposer: member);
        }
        catch (Exception error) when (error is JsonException or SecurityOperationException or IOException)
        {
            logger.LogDebug(error, "Could not prepare chat change {Proposal}.", proposal.Id);
            return null;
        }
    }

    private bool RecordChoice(ChatActionProposal proposal, string actor, string choice, DateTime now)
    {
        if (proposal.DecisionId is not { } id) return true;
        if (decisions?.Read(id) is not { } record || record.Timeline[0].ChatProposal is not { } link
            || (link.Mode is not (TeamDecisionRight.Alone or TeamDecisionRight.WithSecondOpinion)
                && !(link.Mode == TeamDecisionRight.OwnerOnly && ChatActionKinds.IsConfigurationChange(proposal.Kind)))
            || link.ProposalId != proposal.Id || link.ContextKey != proposal.ContextKey) return false;

        decisions.ResolveOpen(id, StudioDecisionWriter.Step("chat-proposal-" + choice, now, choice, null, actor));
        return decisions.Read(id)?.Choice == choice;
    }

    /// <summary>Attach each turn's proposals for the transcript read.</summary>
    public IReadOnlyList<OrchestratorChatTurn> Attach(
        string watchPath, string contextKey, IReadOnlyList<OrchestratorChatTurn> turns)
    {
        var now = Now;
        var proposals = store.Read(watchPath, contextKey).Select(item => Resumable(item, now))
            .Where(item => item.TurnId.Length > 0
                && item.Status is not (ChatActionStatuses.AwaitingOpinion or ChatActionStatuses.Withheld))
            .GroupBy(item => item.TurnId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => (IReadOnlyList<ChatActionProposal>)group.ToArray(), StringComparer.Ordinal);
        if (proposals.Count == 0) return turns;
        var attached = turns.Select(turn => proposals.TryGetValue(turn.Id, out var own) ? turn with { Proposals = own } : turn);
        var directives = proposals.Values.SelectMany(items => items)
            .Where(item => item.ComposerCommand is not null)
            .SelectMany(item => new OrchestratorChatTurn[]
            {
                new() { Id = item.TurnId + "-user", Ts = item.CreatedAt, Text = item.ComposerCommand! },
                new() { Id = item.TurnId, Ts = item.CreatedAt, Role = OrchestratorChatRoles.Orchestrator, Proposals = [item] },
            }).ToArray();
        return directives.Length == 0 ? attached.ToArray() : attached.Concat(directives).OrderBy(turn => turn.Ts).ToArray();
    }

    public ChatActionProposal? Find(string watchPath, string contextKey, string id) =>
        store.Find(watchPath, contextKey, id) is { } proposal ? Resumable(proposal, Now) : null;

    /// <summary>
    /// An approval of a presentation change that the Studio stopped in shows its buttons again: the member can
    /// propose nothing while the decision is open, and publishing the same file twice changes nothing.
    /// </summary>
    private static ChatActionProposal Resumable(ChatActionProposal proposal, DateTime now) =>
        proposal is { Kind: ChatActionKinds.MemberPresentationSet, Status: ChatActionStatuses.Approved, DecidedAt: { } decided }
            && now - decided > StaleApproval
            ? proposal with { Status = ChatActionStatuses.Proposed, DecidedAt = null, DecidedBy = null } : proposal;

    /// <summary>A presentation proposal whose decision is already closed takes over that outcome and can no longer run.</summary>
    private void FollowDecision(ChatActionProposal? proposal, string watchPath, string contextKey, DateTime now)
    {
        if (proposal is not { Kind: ChatActionKinds.MemberPresentationSet, DecisionId: { } decision }
            || decisions?.Read(decision) is not { } record || record.Status == StudioDecisionStatuses.Open) return;
        store.Update(watchPath, contextKey, proposal.Id, current => Resumable(current, now).Status != ChatActionStatuses.Proposed ? null
            : record.Choice switch
            {
                "approve" => current with { Status = ChatActionStatuses.Executed, FinishedAt = now },
                "reject" => current with { Status = ChatActionStatuses.Rejected, FinishedAt = now },
                _ => current with { Status = ChatActionStatuses.Failed, FinishedAt = now, Error = record.Reasons ?? "The decision is closed." },
            });
    }

    /// <summary>
    /// Approve and execute one proposal. Only the call that moves it from
    /// proposed to approved executes it; a repeated approval returns the
    /// stored outcome, so approving twice creates one card.
    /// </summary>
    public async Task<ChatActionOutcome> ApproveAsync(
        HttpContext context, string projectName, string watchPath, string contextKey, string id, CancellationToken ct)
    {
        var found = store.Find(watchPath, contextKey, id);
        var presentationId = found?.Kind == ChatActionKinds.MemberPresentationSet ? found.DecisionId : null;
        using var claim = presentationId is null ? null : decisions?.TryClaimPresentation(presentationId);
        if (presentationId is not null && claim is null)
            return new(409, null, "proposal-settled", "Another request is deciding this proposal.");
        FollowDecision(found, watchPath, contextKey, Now);
        var existing = Find(watchPath, contextKey, id);
        if (existing is null) return new(StatusCodes.Status404NotFound, null, "proposal-not-found", "Unknown chat proposal.");
        var configurationChange = ChatActionKinds.IsConfigurationChange(existing.Kind);
        var refusalProposal = configurationChange ? null : existing;
        if (RefuseNonPerson(context) is { } personRefusal) return personRefusal with { Proposal = refusalProposal };
        if (!Allowed(context, watchPath, projectName, existing.Kind))
            return new(StatusCodes.Status403Forbidden, refusalProposal, "project-scope-denied",
                "This account may not run this action in the project.");

        if (configurationChange)
        {
            try
            {
                var security = context.RequestServices.GetRequiredService<AccessSecurityStore>();
                ChatConfigurationChanges.RequireEditor(context, projectName, security);
                if (existing.Status == ChatActionStatuses.Proposed)
                {
                    if (ChatConfigurationChanges.ExpectedPreview(existing) is not { } expected)
                        return new(409, existing, "chat-preview-required", "Propose this change again to load an impact preview.");
                    if (decisions?.ShownChatPreview(expected, StudioDecisionContext.ChangeActor(context).Identity, Now) is not { } shown)
                        return new(409, existing, "chat-preview-required", "Load a current impact preview before approving.");
                    if (shown.Blocked)
                        return new(422, existing, "change-blocked", string.Join(" ", shown.Violations.Select(limit => limit.Message)));
                }
            }
            catch (SecurityOperationException error)
            {
                return new(error.Status, null, error.Code, error.Message);
            }
        }

        var actor = OperatorEndpoints.Actor(context);
        var now = Now;
        var (current, won) = store.Update(watchPath, contextKey, id, proposal => Resumable(proposal, now).Status switch
        {
            ChatActionStatuses.Proposed when ChatActionKinds.IsConfigurationChange(proposal.Kind) || RecordChoice(proposal, actor, "approve", now) =>
                proposal with { Status = ChatActionStatuses.Approved, DecidedAt = now, DecidedBy = actor },
            ChatActionStatuses.Approved when proposal.DecidedAt is { } decided && now - decided > StaleApproval =>
                proposal with
                {
                    Status = ChatActionStatuses.Failed,
                    FinishedAt = now,
                    Error = "The Studio stopped before this action finished. Check the board before you propose it again.",
                },
            _ => null,
        });
        if (current is null) return new(StatusCodes.Status404NotFound, null, "proposal-not-found", "Unknown chat proposal.");
        if (!won || current.Status != ChatActionStatuses.Approved)
            return Settled(current);
        return await ExecuteAsync(context, projectName, watchPath, current, actor, ct).ConfigureAwait(false);
    }

    public ChatActionOutcome Reject(HttpContext context, string watchPath, string contextKey, string id)
    {
        var actor = OperatorEndpoints.Actor(context);
        var now = Now;
        var found = store.Find(watchPath, contextKey, id);
        if (found is not null && ChatActionKinds.IsConfigurationChange(found.Kind))
        {
            try
            {
                ChatConfigurationChanges.RequireEditor(context, found.Project, context.RequestServices.GetRequiredService<AccessSecurityStore>());
            }
            catch (SecurityOperationException error) { return new(error.Status, null, error.Code, error.Message); }
        }
        else if (found is { DecisionId: not null } member && RefuseNonPerson(context) is { } refusal)
            return refusal with { Proposal = member };
        FollowDecision(found, watchPath, contextKey, now);
        var (current, won) = store.Update(watchPath, contextKey, id, proposal => proposal.Status == ChatActionStatuses.Proposed
            && RecordChoice(proposal, actor, "reject", now)
            ? proposal with { Status = ChatActionStatuses.Rejected, DecidedAt = now, DecidedBy = actor, FinishedAt = now }
            : null);
        if (current is null) return new(StatusCodes.Status404NotFound, null, "proposal-not-found", "Unknown chat proposal.");
        if (won)
            logger.LogInformation("[chat-actions] proposal {ProposalId} rejected by {Actor}", id, actor);
        return won || current.Status == ChatActionStatuses.Rejected
            ? new(StatusCodes.Status200OK, current)
            : new(StatusCodes.Status409Conflict, current, "proposal-settled", $"The proposal is already {current.Status}.");
    }

    /// <summary>
    /// Undo a draft-class action: delete the Backlog card a <c>card.create</c>
    /// made, through the same draft deletion as <c>DELETE /api/tasks/{id}</c>,
    /// or the Draft document a <c>document.create</c> made, through the same
    /// service as <c>DELETE /api/projects/{project}/dossiers/{id}</c>. A card
    /// that has started, or a document that was published, is refused there
    /// and must be archived instead.
    /// </summary>
    public async Task<ChatActionOutcome> UndoAsync(
        HttpContext context, string projectName, string watchPath, string contextKey, string id, CancellationToken ct)
    {
        var current = store.Find(watchPath, contextKey, id);
        if (current is null) return new(StatusCodes.Status404NotFound, null, "proposal-not-found", "Unknown chat proposal.");
        if (ChatActionKinds.IsConfigurationChange(current.Kind))
            return new(409, null, "not-undoable", "Use the editor to review a new change.");
        if (current.UndoneAt is not null) return new(StatusCodes.Status200OK, current);
        if (!current.Undoable || current.Status != ChatActionStatuses.Executed || string.IsNullOrWhiteSpace(current.ResultId))
            return new(StatusCodes.Status409Conflict, current, "undo-unavailable", "Only an executed draft action can be undone.");
        if (RefuseNonPerson(context) is { } personRefusal) return personRefusal with { Proposal = current };
        if (!Allowed(context, watchPath, projectName, current.Kind))
            return new(StatusCodes.Status403Forbidden, current, "project-scope-denied",
                current.Kind == ChatActionKinds.DocumentCreate
                    ? "This account may not change documents in the project."
                    : "This account may not change cards in the project.");

        if (current.Kind == ChatActionKinds.DocumentCreate)
        {
            // Undo removes the Draft as long as it is still one, edits included,
            // like the card Undo; a published document is refused.
            var deleted = context.RequestServices.GetRequiredService<DossierAuthoringService>()
                .DeleteDraft(projectName, current.ResultId!, null, TaskCrudEndpoints.OperatorActor(context), requireRevision: false);
            if (deleted is { Success: true, Changed: true }) docs.InvalidateWikiContent(projectName);
            if (!deleted.Success && deleted.ErrorCode != "not-found")
                return new(StatusCodes.Status409Conflict, current, deleted.ErrorCode ?? "undo-refused",
                    deleted.Error ?? "The document can no longer be deleted. Archive it from Documents instead.");
        }
        else
        {
            var outcome = context.RequestServices.GetRequiredService<TaskStateMachine>()
                .DeleteJobChecked(current.ResultId!, watchPath);
            if (outcome.Status is not (DeleteJobStatus.Success or DeleteJobStatus.NotFound))
                return new(StatusCodes.Status409Conflict, current, outcome.Code ?? "undo-refused",
                    outcome.Message ?? "The card can no longer be deleted. Archive it from the board instead.");
        }
        var actor = OperatorEndpoints.Actor(context);
        var now = Now;
        var (undone, _) = store.Update(watchPath, contextKey, id, proposal => proposal.UndoneAt is null
            ? proposal with { UndoneAt = now, UndoneBy = actor }
            : null);
        await WriteOperatorLogAsync(context, actor, undone ?? current,
            $"Undid chat action {current.Kind} ({current.ResultKey}) from {contextKey}, turn {current.TurnId}.", ct)
            .ConfigureAwait(false);
        return new(StatusCodes.Status200OK, undone ?? current);
    }

    /// <summary>
    /// A composer directive the person typed (the <c>/bug</c> workflow). It
    /// runs at once, because typing the directive is the confirmation, and
    /// only as a <c>card.create</c> into Backlog. It uses the same validation
    /// and execution path as an approved model proposal.
    /// </summary>
    public async Task<ChatActionOutcome> RunDirectiveAsync(
        HttpContext context, string projectName, string watchPath, string contextKey,
        ChatDirectiveActionRequest request, CancellationToken ct)
    {
        if (request.Kind == ChatActionKinds.TeamEdit)
            return ProposeRightChange(context, projectName, watchPath, contextKey, request);
        if (request.Kind == ChatActionKinds.DocumentPublish)
            return ProposeForPerson(context, projectName, watchPath, contextKey, request);
        if (request.Kind != ChatActionKinds.CardCreate)
            return new(StatusCodes.Status400BadRequest, null, "directive-kind",
                "A chat directive can only create a card or propose to publish a document.");
        if (RefuseNonPerson(context) is { } personRefusal) return personRefusal;
        if (!Allowed(context, watchPath, projectName, ChatActionKinds.CardCreate))
            return new(StatusCodes.Status403Forbidden, null, "project-scope-denied",
                "This account is not a member of the requested project.");
        var actor = OperatorEndpoints.Actor(context);
        var now = Now;
        var proposal = new ChatActionProposal
        {
            Id = "directive-" + Guid.NewGuid().ToString("N")[..12],
            ContextKey = contextKey,
            Project = projectName,
            Origin = ChatActionOrigins.Directive,
            Kind = ChatActionKinds.CardCreate,
            Args = request.Args.ValueKind == JsonValueKind.Object ? request.Args.Clone() : EmptyArgs(),
            Rationale = request.Rationale?.Trim() ?? "",
            CreatedAt = now,
        };
        var check = Validate(proposal, watchPath);
        if (check.Error is null && Lane(proposal.Args, TaskStates.Backlog) != TaskStates.Backlog)
            check = check with { Error = "A chat directive creates its card in 0-backlog." };
        if (check.Error is { } error)
            return new(StatusCodes.Status400BadRequest, null, "invalid-action", error);
        proposal = proposal with
        {
            Effect = check.Effect,
            RequiresApproval = false,
            Undoable = check.Undoable,
            Status = ChatActionStatuses.Approved,
            DecidedAt = now,
            DecidedBy = actor,
        };
        store.Add(watchPath, contextKey, [proposal]);
        return await ExecuteAsync(context, projectName, watchPath, proposal, actor, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The Publish button of an inline Draft (CH-8). Publishing is a
    /// publication, so CH-D3 option A asks first: the click stores a
    /// <c>document.publish</c> proposal on the reply turn that created the
    /// Draft, and only Approve runs it. A second click returns the waiting one.
    /// </summary>
    private ChatActionOutcome ProposeForPerson(
        HttpContext context, string projectName, string watchPath, string contextKey, ChatDirectiveActionRequest request)
    {
        if (RefuseNonPerson(context) is { } personRefusal) return personRefusal;
        if (!Allowed(context, watchPath, projectName, ChatActionKinds.DocumentPublish))
            return new(StatusCodes.Status403Forbidden, null, "project-scope-denied",
                "This account may not change documents in the project.");
        var turnId = request.TurnId?.Trim() ?? "";
        var existing = store.Read(watchPath, contextKey);
        if (turnId.Length == 0 || !existing.Any(item => item.TurnId == turnId))
            return new(StatusCodes.Status400BadRequest, null, "turn-unknown",
                "Publish a Draft from the reply that created it.");
        var now = Now;
        var proposal = new ChatActionProposal
        {
            Id = $"{turnId}-publish-{Guid.NewGuid().ToString("N")[..8]}",
            ContextKey = contextKey,
            Project = projectName,
            TurnId = turnId,
            Origin = ChatActionOrigins.Person,
            Kind = ChatActionKinds.DocumentPublish,
            Args = request.Args.ValueKind == JsonValueKind.Object ? request.Args.Clone() : EmptyArgs(),
            Rationale = Excerpt(request.Rationale?.Trim() ?? "", 500),
            CreatedAt = now,
        };
        var check = Validate(proposal, watchPath);
        if (check.Error is { } error)
            return new(StatusCodes.Status400BadRequest, null, "invalid-action", error);
        var document = String(proposal.Args, "document")?.Trim();
        if (existing.FirstOrDefault(item => item.Kind == ChatActionKinds.DocumentPublish
                && item.Status is ChatActionStatuses.Proposed or ChatActionStatuses.Approved
                && string.Equals(String(item.Args, "document")?.Trim(), document, StringComparison.OrdinalIgnoreCase)) is { } waiting)
            return new(StatusCodes.Status200OK, waiting);
        proposal = proposal with { Effect = check.Effect, RequiresApproval = true, Undoable = false };
        store.Add(watchPath, contextKey, [proposal]);
        logger.LogInformation(
            "[chat-actions] proposal {ProposalId} kind={Kind} status={Status} context={ContextKey} turn={TurnId} origin=person",
            proposal.Id, proposal.Kind, proposal.Status, contextKey, turnId);
        return new(StatusCodes.Status200OK, proposal);
    }

    private ChatActionOutcome ProposeRightChange(HttpContext context, string project, string watchPath, string contextKey,
        ChatDirectiveActionRequest request)
    {
        try
        {
            ChatConfigurationChanges.RequireEditor(context, project, context.RequestServices.GetRequiredService<AccessSecurityStore>());
            var command = String(request.Args, "command")?.Trim() ?? "";
            var parts = command.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (command.Length > 300 || parts is not ["/grant", _, _, ..] and not ["/revoke", _, _]
                || parts.Length > 4 || !parts[1].StartsWith('@'))
                return new(400, null, "invalid-right-directive", "Use /grant @handle <operation> [mode] or /revoke @handle <operation>.");
            var args = JsonSerializer.SerializeToElement(new
            {
                action = parts[0][1..], handle = parts[1], operation = parts[2], mode = parts.Length == 4 ? parts[3] : null,
            }, JsonOptions);
            var turn = "team-edit-" + Guid.NewGuid().ToString("N");
            var proposal = NewProposal(project, contextKey, turn, new(ChatActionKinds.TeamEdit, args, "", null), 0)
                with { Origin = ChatActionOrigins.Directive, ComposerCommand = command };
            proposal = context.RequestServices.GetRequiredService<ChatConfigurationChanges>().Prepare(proposal, directive: true);
            store.Add(watchPath, contextKey, [proposal]);
            return new(200, proposal);
        }
        catch (SecurityOperationException error) { return new(error.Status, null, error.Code, error.Message); }
        catch (IOException) { return new(503, null, "studio-data-unavailable", "The team could not be loaded from Studio data."); }
    }

    private async Task<ChatActionOutcome> ExecuteAsync(
        HttpContext context, string projectName, string watchPath, ChatActionProposal approved, string actor,
        CancellationToken ct)
    {
        // The state may have changed since the proposal was written; check again.
        var check = ChatActionKinds.IsConfigurationChange(approved.Kind)
            ? new ActionCheck(null, approved.Effect, true, false)
            : approved.DecisionId is null ? Validate(approved, watchPath) : ValidateMemberProposal(approved, watchPath);
        IResult result;
        string? failureCode = null;
        ExecutedTarget? target = null;
        if (check.Error is { } error)
        {
            result = Results.Conflict(new { error });
        }
        else
        {
            try
            {
                (result, target) = await DispatchAsync(context, projectName, watchPath, approved, ct).ConfigureAwait(false);
            }
            catch (SecurityOperationException refusal)
            {
                failureCode = refusal.Code;
                result = Results.Json(new { error = refusal.Code, message = refusal.Message }, statusCode: refusal.Status);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger.LogError(exception, "[chat-actions] proposal {ProposalId} threw while executing", approved.Id);
                result = Results.Json(new { error = "The action failed in the Studio. Check the board before you try again." },
                    statusCode: StatusCodes.Status500InternalServerError);
            }
        }

        var status = (result as IStatusCodeHttpResult)?.StatusCode ?? StatusCodes.Status200OK;
        var succeeded = status is >= 200 and < 300;
        var now = Now;
        // The editor refused before writing. Leave the proposal available after verification.
        var presentation = approved.Kind == ChatActionKinds.MemberPresentationSet;
        if (failureCode is "step-up-required" or "step-up-other-action" || presentation && failureCode == "team-data-changed")
        {
            var (pending, _) = store.Update(watchPath, approved.ContextKey, approved.Id, proposal =>
                proposal.Status == ChatActionStatuses.Approved
                    ? proposal with { Status = ChatActionStatuses.Proposed, DecidedAt = null, DecidedBy = null } : null);
            return new(status, pending, failureCode, ErrorText(result, status));
        }
        if (succeeded && ChatActionKinds.IsConfigurationChange(approved.Kind))
        {
            if (!RecordChoice(approved, actor, "approve", now) && presentation)
                return new(409, approved, "decision-changed", "The team was saved but the approval could not be recorded.");
        }
        else if (presentation && approved.DecisionId is { } decision)
            // An open decision would keep the member from proposing again. No choice, so the 14 days do not start.
            decisions?.ResolveOpen(decision, StudioDecisionWriter.Step("chat-proposal-not-applied", now, null, ErrorText(result, status), actor));
        var (settled, _) = store.Update(watchPath, approved.ContextKey, approved.Id, proposal =>
            proposal.Status != ChatActionStatuses.Approved
                ? null
                : succeeded
                    ? proposal with
                    {
                        Status = ChatActionStatuses.Executed, FinishedAt = now,
                        ResultKey = target?.Key, ResultId = target?.Id, ResultPath = target?.Path, Effect = check.Effect.Length > 0 ? check.Effect : proposal.Effect,
                    }
                    : proposal with { Status = ChatActionStatuses.Failed, FinishedAt = now, Error = ErrorText(result, status) });
        settled ??= approved;
        logger.LogInformation(
            "[chat-actions] proposal {ProposalId} kind={Kind} {Status} by {Actor} context={ContextKey} turn={TurnId}",
            approved.Id, approved.Kind, settled.Status, actor, approved.ContextKey, approved.TurnId);
        if (settled.Status == ChatActionStatuses.Executed)
        {
            await WriteOperatorLogAsync(context, actor, settled,
                $"Chat action {settled.Kind} executed from {settled.ContextKey}, turn {DisplayTurn(settled)}, "
                + $"proposal {settled.Id}: {settled.Effect}", ct).ConfigureAwait(false);
            return new(StatusCodes.Status200OK, settled);
        }
        return new(status is >= 400 ? status : StatusCodes.Status409Conflict, settled, failureCode ?? "action-failed", settled.Error);
    }

    private sealed record ExecutedTarget(string? Key, string? Id, string? Path = null);

    private async Task<(IResult Result, ExecutedTarget? Target)> DispatchAsync(
        HttpContext context, string projectName, string watchPath, ChatActionProposal proposal, CancellationToken ct)
    {
        var services = context.RequestServices;
        var record = projects.FindByStorageLocation(watchPath);
        var args = proposal.Args;
        if (ChatActionKinds.IsConfigurationChange(proposal.Kind))
        {
            var reason = $"Approved in chat turn {proposal.TurnId}"
                + (proposal.ProposedByMember is { } member ? $", proposed by {member}." : ".");
            return (services.GetRequiredService<ChatConfigurationChanges>().Save(context, proposal, reason, Now), null);
        }
        switch (proposal.Kind)
        {
            case ChatActionKinds.CardCreate:
            {
                var lane = Lane(args, TaskStates.Backlog);
                var request = new CreateTaskRequest
                {
                    Title = String(args, "title")!.Trim(),
                    PromptMarkdown = PromptWithSource(String(args, "prompt"), proposal),
                    TargetState = lane,
                    TaskType = String(args, "taskType"),
                    Tags = Strings(args, "tags"),
                    Project = record?.Id,
                    WatchPath = record is null ? watchPath : "",
                };
                var result = await TaskCrudEndpoints.CreateTask(request, context,
                    services.GetRequiredService<TaskMutationService>(), projects,
                    services.GetRequiredService<ComponentRoutingService>(),
                    services.GetRequiredService<AgentStudio.Tags.AreaRegistryService>(),
                    services.GetRequiredService<ModelRoutingPolicyRegistry>(),
                    services.GetRequiredService<IModelRoutingModeProvider>(),
                    services.GetRequiredService<AgentStudio.Cli.CliRouter>(),
                    services.GetRequiredService<QuotaAdmissionService>(),
                    services.GetRequiredService<AgentStudio.Tags.AutoTagCreationWorker>(),
                    services.GetRequiredService<IConfiguration>(), ct).ConfigureAwait(false);
                var created = Value(result);
                return (result, new ExecutedTarget(
                    String(created, "taskKey") ?? String(created, "id"), String(created, "id")));
            }
            case ChatActionKinds.CardMove:
            {
                if (Denied(services, ExecutionAdmissionPath.Start) is { } denied) return (denied, null);
                var card = scanner.FindJob(String(args, "card")!, watchPath)!;
                var request = new MoveJobRequest
                {
                    TargetState = Lane(args, "")!,
                    ExpectedSourceState = card.State,
                    Reason = ReasonFor(proposal),
                };
                var project = new ResolvedTaskProject(record?.Id ?? projectName, record?.DisplayName ?? projectName, watchPath);
                var result = await TaskCrudEndpoints.MoveRouteAsync(card.Id, project, request, context,
                    services.GetRequiredService<TaskTransitionService>(), scanner,
                    services.GetRequiredService<RunLeaseService>(),
                    services.GetRequiredService<AttemptAuthorityService>(),
                    services.GetRequiredService<TimelineLog>(),
                    services.GetRequiredService<AgentStudio.Gates.BatchIsolationGuard>(), ct).ConfigureAwait(false);
                return (result, new ExecutedTarget(card.Key ?? card.TaskKey, card.Id));
            }
            case ChatActionKinds.CardContinue:
            {
                if (Denied(services, ExecutionAdmissionPath.Continue) is { } denied) return (denied, null);
                var card = scanner.FindJob(String(args, "card")!, watchPath)!;
                var request = new ContinueJobRequest
                {
                    Prompt = String(args, "prompt")!.Trim(),
                    Mode = String(args, "mode"),
                    Reason = ReasonFor(proposal),
                };
                var result = await TaskRunnerEndpoints.ContinueRouteAsync(card.Id, watchPath, request,
                    services.GetRequiredService<TaskRunnerService>(),
                    services.GetRequiredService<MonolithOrchestrationStore>(), scanner,
                    services.GetRequiredService<AgentStudio.Gates.BatchIsolationGuard>(), context, ct).ConfigureAwait(false);
                return (result, new ExecutedTarget(card.Key ?? card.TaskKey, card.Id));
            }
            case ChatActionKinds.DossierDocument:
            {
                var workbench = WorkbenchId(proposal)!;
                var actor = OperatorEndpoints.Actor(context);
                var result = ProjectDocsEndpoints.DocumentWorkbench(projectName, workbench,
                    new DocumentWorkbenchRequest
                    {
                        Actor = actor.Length > 120 ? actor[..120] : actor,
                        ExpectedRevision = String(args, "expectedRevision"),
                    },
                    services.GetRequiredService<WorkbenchLifecycleService>(),
                    services.GetRequiredService<ProjectDocsService>());
                return (result, new ExecutedTarget(workbench, null));
            }
            case ChatActionKinds.DocumentCreate:
            {
                // The same service and request as POST /api/projects/{project}/dossiers (studio-op doc new).
                var written = services.GetRequiredService<DossierAuthoringService>().Create(projectName,
                    new CreateDossierRequest
                    {
                        Title = String(args, "title")!.Trim(),
                        Summary = String(args, "summary"),
                        Kind = NonEmpty(String(args, "kind")),
                        Body = String(args, "body"),
                        Format = DossierEntryFormats.Markdown,
                    },
                    TaskCrudEndpoints.OperatorActor(context));
                return (DossierResult(projectName, written, created: true),
                    new ExecutedTarget(written.Key ?? written.Id, written.Id, written.Path));
            }
            case ChatActionKinds.DocumentPublish:
            case ChatActionKinds.DocumentMove:
            {
                // The same service and request as POST /api/projects/{project}/dossiers/{id}/move (studio-op doc move).
                var document = FindDocument(proposal, out _)!;
                var to = proposal.Kind == ChatActionKinds.DocumentPublish
                    ? DossierKinds.PublishTarget(document.Kind)
                    : String(args, "to")!.Trim();
                var written = services.GetRequiredService<DossierAuthoringService>().Move(projectName, document.Id,
                    new MoveDossierRequest
                    {
                        To = to,
                        Reason = ReasonFor(proposal),
                        ExpectedRevision = docs.ReadWikiWorkbenchRevision(projectName, document),
                    },
                    TaskCrudEndpoints.OperatorActor(context));
                return (DossierResult(projectName, written),
                    new ExecutedTarget(document.Key ?? document.Id, document.Id, written.Path ?? document.EntryPath));
            }
            default:
                return (Results.BadRequest(new { error = "This action is not on the allow-list." }), null);
        }
    }

    internal sealed record ActionCheck(string? Error, string Effect, bool RequiresApproval, bool Undoable);

    /// <summary>
    /// The allow-list and its argument rules. The model's arguments never
    /// name a project: every action acts in the chat context's project.
    /// </summary>
    internal ActionCheck Validate(ChatActionProposal proposal, string watchPath)
    {
        var args = proposal.Args;
        var project = proposal.Project;
        switch (proposal.Kind)
        {
            case ChatActionKinds.CardCreate:
            {
                var title = String(args, "title")?.Trim();
                var lane = Lane(args, TaskStates.Backlog);
                if (string.IsNullOrWhiteSpace(title))
                    return Refused("card.create needs a title.");
                if (title.Length > MaxTitleLength)
                    return Refused($"card.create titles are at most {MaxTitleLength} characters.");
                if ((String(args, "prompt")?.Length ?? 0) > MaxPromptLength)
                    return Refused($"card.create prompts are at most {MaxPromptLength} characters.");
                if (lane is null || !CreateLanes.Contains(lane, StringComparer.Ordinal))
                    return Refused($"card.create can create a card in {string.Join(", ", CreateLanes)}.");
                var draft = lane == TaskStates.Backlog;
                return new(null, $"Creates card \"{title}\" in {lane} of {project}.", RequiresApproval: !draft, Undoable: draft);
            }
            case ChatActionKinds.CardMove:
            {
                var lane = Lane(args, "");
                if (lane == TaskStates.Completed) return Refused(AcceptedLaneRefusal);
                if (lane is null || !MoveLanes.Contains(lane, StringComparer.Ordinal))
                    return Refused($"card.move can move a card to {string.Join(", ", MoveLanes)}.");
                if (FindCard(args, watchPath, out var refusal) is not { } card) return Refused(refusal!);
                if (card.State == TaskStates.Completed || card.State == TaskStates.Archive)
                    return Refused($"{Label(card)} is in {card.State}; a chat proposal does not move it.");
                if (card.State == lane) return Refused($"{Label(card)} is already in {lane}.");
                return new(null, $"Moves {Label(card)} from {card.State} to {lane}.", true, false);
            }
            case ChatActionKinds.CardContinue:
            {
                var prompt = String(args, "prompt")?.Trim();
                if (string.IsNullOrWhiteSpace(prompt)) return Refused("card.continue needs a prompt.");
                if (prompt.Length > MaxPromptLength)
                    return Refused($"card.continue prompts are at most {MaxPromptLength} characters.");
                var mode = String(args, "mode");
                if (mode is not (null or "continue" or "steer"))
                    return Refused("card.continue mode is continue or steer.");
                if (FindCard(args, watchPath, out var refusal) is not { } card) return Refused(refusal!);
                return new(null,
                    $"Continues {Label(card)} ({card.State}) with the follow-up \"{Excerpt(prompt, 160)}\". This can start a run.",
                    true, false);
            }
            case ChatActionKinds.DossierDocument:
            {
                var workbench = WorkbenchId(proposal);
                if (string.IsNullOrWhiteSpace(workbench)) return Refused("dossier.document needs a workbench id.");
                return new(null, $"Marks Dossier {workbench} of {project} as documented. This ends its lifecycle.", true, false);
            }
            case ChatActionKinds.DocumentCreate:
            {
                var title = String(args, "title")?.Trim();
                if (string.IsNullOrWhiteSpace(title)) return Refused("document.create needs a title.");
                if (title.Length > DossierAuthoringService.TitleMax || title.Contains('\n'))
                    return Refused($"document.create titles are one line of at most {DossierAuthoringService.TitleMax} characters.");
                if ((String(args, "summary")?.Length ?? 0) > DossierAuthoringService.SummaryMax)
                    return Refused($"document.create summaries are at most {DossierAuthoringService.SummaryMax} characters.");
                if (System.Text.Encoding.UTF8.GetByteCount(String(args, "body") ?? "") > DossierPagePolicy.MaxPageBytes)
                    return Refused("document.create pages are at most 2 MiB.");
                var kind = NonEmpty(String(args, "kind"));
                if (kind is not null && !DossierKinds.IsKind(kind))
                    return Refused($"document.create kinds are {string.Join(", ", DossierKinds.KindIds.Where(id => id != GoalDocumentPolicy.Kind))}.");
                if (kind == GoalDocumentPolicy.Kind)
                    return Refused("document.create cannot create a Goal document; link the document to its goal first, then set the kind.");
                return new(null,
                    $"Creates the Draft document \"{Excerpt(title, 120)}\" in {project}. It stays off the published Documents list until you publish it.",
                    RequiresApproval: false, Undoable: true);
            }
            case ChatActionKinds.DocumentPublish:
            {
                if (FindDocument(proposal, out var refusal) is not { } document) return Refused(refusal!);
                if (DocumentColumn(document) != DossierKinds.DraftColumn)
                    return Refused($"{DocumentLabel(document)} is not a Draft ({document.State ?? document.Status}); it is already published.");
                var target = DossierKinds.PublishTarget(document.Kind);
                return new(null,
                    $"Publishes {DocumentLabel(document)}: moves it from Draft to {target}, so it appears on the Documents list of {project}.",
                    true, false);
            }
            case ChatActionKinds.DocumentMove:
            {
                var to = String(args, "to")?.Trim();
                if (string.IsNullOrWhiteSpace(to)) return Refused("document.move needs the state to move to (to).");
                if (FindDocument(proposal, out var refusal) is not { } document) return Refused(refusal!);
                if (document.Kind is { } kind)
                {
                    if (DossierKinds.State(kind, to) is null)
                        return Refused($"A {kind} has the states {string.Join(", ", DossierKinds.StatesOf(kind))}; it has no state {to}.");
                }
                else if (!DossierKinds.Statuses.Contains(to))
                    return Refused($"A document without a kind moves to {string.Join(", ", DossierKinds.Statuses)}.");
                var current = document.State ?? document.Status;
                if (string.Equals(current, to, StringComparison.Ordinal) && (document.Kind is not null || document.Status == to))
                    return Refused($"{DocumentLabel(document)} is already {to}.");
                return new(null, $"Moves {DocumentLabel(document)} from {current} to {to}.", true, false);
            }
            default:
                return Refused(string.IsNullOrWhiteSpace(proposal.Kind)
                    ? "The action has no kind."
                    : $"{proposal.Kind} is not on the allow-list. Chat can propose {string.Join(", ", ChatActionKinds.All)}.");
        }

        static ActionCheck Refused(string error) => new(error, "", true, false);
    }

    /// <summary>The permission of the board route each kind runs through.</summary>
    internal static string PermissionFor(string kind) => kind switch
    {
        ChatActionKinds.GoalSet or ChatActionKinds.MemberModelSet or ChatActionKinds.MemberPresentationSet or ChatActionKinds.AgentRuleSet or ChatActionKinds.TeamEdit
            => IamPermissions.WorkspaceAdminister,
        ChatActionKinds.CardContinue => IamPermissions.ProjectRunsOperate,
        ChatActionKinds.DossierDocument => IamPermissions.ProjectDocsWrite,
        ChatActionKinds.DocumentCreate or ChatActionKinds.DocumentPublish or ChatActionKinds.DocumentMove
            => IamPermissions.ProjectDossiersWrite,
        _ => IamPermissions.ProjectCardsWrite,
    };

    private bool Allowed(HttpContext context, string watchPath, string projectName, string kind)
    {
        var project = projects.FindByStorageLocation(watchPath)?.Id ?? projectName;
        return ProjectAccessAuthorization.AllowsTasks(context, [project], PermissionFor(kind), projects);
    }

    /// <summary>
    /// The confirmation is the person's. An API token or service account
    /// (for example <c>studio-op</c>) uses the board routes and their
    /// attention-lease contract directly, not chat approvals.
    /// </summary>
    private static ChatActionOutcome? RefuseNonPerson(HttpContext context)
        => context.Items[AccessSecurityMiddleware.ServiceAccountPrincipalItem] is ServiceAccountPrincipal
            ? new(StatusCodes.Status403Forbidden, null, "person-required", "A person approves chat actions.")
            : null;

    private static IResult? Denied(IServiceProvider services, ExecutionAdmissionPath path)
    {
        var decision = services.GetService<StartupExecutionAdmission>()?.Decide(path);
        return decision is { Allowed: false }
            ? Results.Json(new { error = decision.Message }, statusCode: StatusCodes.Status403Forbidden)
            : null;
    }

    private static ChatActionOutcome Settled(ChatActionProposal current) => current.Status switch
    {
        ChatActionStatuses.Executed or ChatActionStatuses.Approved => new(StatusCodes.Status200OK, current),
        _ => new(StatusCodes.Status409Conflict, current, "proposal-settled", current.Error ?? $"The proposal is {current.Status}."),
    };

    private async Task WriteOperatorLogAsync(HttpContext context, string actor, ChatActionProposal proposal, string text,
        CancellationToken ct)
    {
        var log = context.RequestServices.GetService<OperatorCoordinationStore>();
        if (log is null) return;
        try
        {
            await log.AppendAsync(actor, new OperatorLogRequest(proposal.Project, "did", text,
                proposal.ResultKey is { } key && ChatActionKinds.TouchesCard(proposal.Kind) ? [key] : [],
                [$"chat-proposal:{proposal.Id}"]), ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // The action already ran; a lost journal line must not report it as failed.
            logger.LogError(exception,
                "[chat-actions] operator log write failed for proposal {ProposalId} context={ContextKey} turn={TurnId}",
                proposal.Id, proposal.ContextKey, proposal.TurnId);
        }
    }

    private AgentStudio.Shared.TaskInfo? FindCard(JsonElement args, string watchPath, out string? refusal)
    {
        refusal = null;
        var key = String(args, "card")?.Trim();
        if (string.IsNullOrWhiteSpace(key))
        {
            refusal = "The action needs a card key.";
            return null;
        }
        var card = scanner.FindJob(key, watchPath);
        if (card is null) refusal = $"Card {key} was not found in this project.";
        return card;
    }

    /// <summary>
    /// The document a <c>document.publish</c> or <c>document.move</c> names by
    /// id or key in <c>args.document</c>, or the Dossier of a workbench chat.
    /// Published and archived documents count too (the history catalogue).
    /// </summary>
    private WorkbenchListItem? FindDocument(ChatActionProposal proposal, out string? refusal)
    {
        refusal = null;
        var name = String(proposal.Args, "document")?.Trim();
        if (string.IsNullOrWhiteSpace(name))
            name = OrchestratorContextKey.TryParse(proposal.ContextKey, out var key) ? key.WorkbenchKey : null;
        if (string.IsNullOrWhiteSpace(name))
        {
            refusal = $"{proposal.Kind} needs the document id or key (document).";
            return null;
        }
        var document = docs.GetWikiWorkbenchCatalogue(proposal.Project, includeHistory: true)?.Items
            .FirstOrDefault(item => item.Valid
                && (string.Equals(item.Id, name, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(item.Key, name, StringComparison.OrdinalIgnoreCase)));
        if (document is null) refusal = $"Document {name} was not found in this project.";
        return document;
    }

    private static string? DocumentColumn(WorkbenchListItem document)
        => DossierKinds.Column(document.Kind, document.State, document.Status);

    private static string DocumentLabel(WorkbenchListItem document)
        => $"{document.Key ?? document.Id} \"{Excerpt(document.Title, 80)}\"";

    /// <summary>Answers like the Dossier route and drops the warm Wiki bytes after a write, as the route does.</summary>
    private IResult DossierResult(string projectName, DossierWriteResult written, bool created = false)
    {
        if (written is { Success: true, Changed: true }) docs.InvalidateWikiContent(projectName);
        return DossierAuthoringEndpoints.HttpResult(written, created);
    }

    private static string? NonEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string? WorkbenchId(ChatActionProposal proposal)
    {
        var id = String(proposal.Args, "workbench")?.Trim();
        if (!string.IsNullOrWhiteSpace(id)) return id;
        return OrchestratorContextKey.TryParse(proposal.ContextKey, out var key) ? key.WorkbenchKey : null;
    }

    private static string? Lane(JsonElement args, string? fallback)
    {
        var lane = String(args, "lane")?.Trim();
        return string.IsNullOrEmpty(lane) ? fallback : lane;
    }

    private static string Label(AgentStudio.Shared.TaskInfo card)
        => $"{card.Key ?? card.TaskKey} \"{Excerpt(card.Title ?? "", 80)}\"";

    private static string ReasonFor(ChatActionProposal proposal)
        => Excerpt(string.IsNullOrWhiteSpace(proposal.Rationale)
            ? $"Approved chat proposal {proposal.Id}"
            : $"Approved chat proposal {proposal.Id}: {proposal.Rationale}", 500);

    private static string? PromptWithSource(string? prompt, ChatActionProposal proposal)
    {
        var source = proposal.Origin == ChatActionOrigins.Directive
            ? proposal.Rationale
            : $"Proposed in {proposal.ContextKey} chat, turn {proposal.TurnId}.";
        var body = prompt?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(source)) return body.Length == 0 ? null : body;
        return body.Length == 0 ? source : $"{body}\n\n---\n\n{source}";
    }

    private static string DisplayTurn(ChatActionProposal proposal)
        => proposal.TurnId.Length > 0 ? proposal.TurnId : "none (composer directive)";

    private static string Excerpt(string text, int max)
    {
        var compact = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return compact.Length <= max ? compact : compact[..(max - 3)].TrimEnd() + "...";
    }

    private static string? String(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object
           && element.TryGetProperty(name, out var value)
           && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static List<string>? Strings(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var value)
            || value.ValueKind != JsonValueKind.Array)
            return null;
        var items = value.EnumerateArray()
            .Where(item => item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
            .Select(item => item.GetString()!.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(20)
            .ToList();
        return items.Count == 0 ? null : items;
    }

    private static JsonElement Value(IResult result)
        => result is IValueHttpResult { Value: { } value }
            ? JsonSerializer.SerializeToElement(value, value.GetType(), JsonOptions)
            : default;

    /// <summary>The refusal text of a route result, for callers that show it next to a card.</summary>
    internal static string ErrorText(IResult result, int status)
    {
        var value = Value(result);
        var message = value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Object => String(value, "message") ?? String(value, "error"),
            _ => null,
        };
        return string.IsNullOrWhiteSpace(message) ? $"The Studio refused the action ({status})." : message;
    }

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private static JsonElement EmptyArgs()
    {
        using var document = JsonDocument.Parse("{}");
        return document.RootElement.Clone();
    }
}
