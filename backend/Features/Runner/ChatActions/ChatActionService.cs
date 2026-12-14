using System.Text.Json;
using AgentStudio.Docs;
using AgentStudio.Operator;
using AgentStudio.Orchestrator;
using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.Tasks;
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
    ILogger<ChatActionService> logger,
    TimeProvider? clock = null)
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
            var proposal = new ChatActionProposal
            {
                Id = $"{turnId}-{index + 1}",
                ContextKey = contextKey,
                Project = projectName,
                TurnId = turnId,
                Origin = ChatActionOrigins.Model,
                Kind = action.Kind ?? "",
                Args = action.Args.ValueKind == JsonValueKind.Object ? action.Args : EmptyArgs(),
                Rationale = action.Rationale,
                CreatedAt = now,
            };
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

    /// <summary>Attach each turn's proposals for the transcript read.</summary>
    public IReadOnlyList<OrchestratorChatTurn> Attach(
        string watchPath, string contextKey, IReadOnlyList<OrchestratorChatTurn> turns)
    {
        var proposals = store.Read(watchPath, contextKey)
            .Where(item => item.TurnId.Length > 0)
            .GroupBy(item => item.TurnId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => (IReadOnlyList<ChatActionProposal>)group.ToArray(), StringComparer.Ordinal);
        if (proposals.Count == 0) return turns;
        return turns.Select(turn => proposals.TryGetValue(turn.Id, out var own) ? turn with { Proposals = own } : turn).ToArray();
    }

    public ChatActionProposal? Find(string watchPath, string contextKey, string id) => store.Find(watchPath, contextKey, id);

    /// <summary>
    /// Approve and execute one proposal. Only the call that moves it from
    /// proposed to approved executes it; a repeated approval returns the
    /// stored outcome, so approving twice creates one card.
    /// </summary>
    public async Task<ChatActionOutcome> ApproveAsync(
        HttpContext context, string projectName, string watchPath, string contextKey, string id, CancellationToken ct)
    {
        var existing = store.Find(watchPath, contextKey, id);
        if (existing is null) return new(StatusCodes.Status404NotFound, null, "proposal-not-found", "Unknown chat proposal.");
        if (RefuseNonPerson(context) is { } personRefusal) return personRefusal with { Proposal = existing };
        if (!Allowed(context, watchPath, projectName, existing.Kind))
            return new(StatusCodes.Status403Forbidden, existing, "project-scope-denied",
                "This account may not run this action in the project.");

        var actor = OperatorEndpoints.Actor(context);
        var now = Now;
        var (current, won) = store.Update(watchPath, contextKey, id, proposal => proposal.Status switch
        {
            ChatActionStatuses.Proposed => proposal with { Status = ChatActionStatuses.Approved, DecidedAt = now, DecidedBy = actor },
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
        var (current, won) = store.Update(watchPath, contextKey, id, proposal => proposal.Status == ChatActionStatuses.Proposed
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
    /// made, through the same draft deletion as <c>DELETE /api/tasks/{id}</c>.
    /// A card that has started is refused there and must be archived instead.
    /// </summary>
    public async Task<ChatActionOutcome> UndoAsync(
        HttpContext context, string projectName, string watchPath, string contextKey, string id, CancellationToken ct)
    {
        var current = store.Find(watchPath, contextKey, id);
        if (current is null) return new(StatusCodes.Status404NotFound, null, "proposal-not-found", "Unknown chat proposal.");
        if (current.UndoneAt is not null) return new(StatusCodes.Status200OK, current);
        if (!current.Undoable || current.Status != ChatActionStatuses.Executed || string.IsNullOrWhiteSpace(current.ResultId))
            return new(StatusCodes.Status409Conflict, current, "undo-unavailable", "Only an executed draft action can be undone.");
        if (RefuseNonPerson(context) is { } personRefusal) return personRefusal with { Proposal = current };
        if (!Allowed(context, watchPath, projectName, current.Kind))
            return new(StatusCodes.Status403Forbidden, current, "project-scope-denied",
                "This account may not change cards in the project.");

        var outcome = context.RequestServices.GetRequiredService<TaskStateMachine>()
            .DeleteJobChecked(current.ResultId!, watchPath);
        if (outcome.Status is not (DeleteJobStatus.Success or DeleteJobStatus.NotFound))
            return new(StatusCodes.Status409Conflict, current, outcome.Code ?? "undo-refused",
                outcome.Message ?? "The card can no longer be deleted. Archive it from the board instead.");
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
        if (request.Kind != ChatActionKinds.CardCreate)
            return new(StatusCodes.Status400BadRequest, null, "directive-kind", "A chat directive can only create a card.");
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

    private async Task<ChatActionOutcome> ExecuteAsync(
        HttpContext context, string projectName, string watchPath, ChatActionProposal approved, string actor,
        CancellationToken ct)
    {
        // The state may have changed since the proposal was written; check again.
        var check = Validate(approved, watchPath);
        IResult result;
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
        var (settled, _) = store.Update(watchPath, approved.ContextKey, approved.Id, proposal =>
            proposal.Status != ChatActionStatuses.Approved
                ? null
                : succeeded
                    ? proposal with
                    {
                        Status = ChatActionStatuses.Executed, FinishedAt = now,
                        ResultKey = target?.Key, ResultId = target?.Id, Effect = check.Effect.Length > 0 ? check.Effect : proposal.Effect,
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
        return new(status is >= 400 ? status : StatusCodes.Status409Conflict, settled, "action-failed", settled.Error);
    }

    private sealed record ExecutedTarget(string? Key, string? Id);

    private async Task<(IResult Result, ExecutedTarget? Target)> DispatchAsync(
        HttpContext context, string projectName, string watchPath, ChatActionProposal proposal, CancellationToken ct)
    {
        var services = context.RequestServices;
        var record = projects.FindByStorageLocation(watchPath);
        var args = proposal.Args;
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
        ChatActionKinds.CardContinue => IamPermissions.ProjectRunsOperate,
        ChatActionKinds.DossierDocument => IamPermissions.ProjectDocsWrite,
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
                proposal.ResultKey is { } key && proposal.Kind != ChatActionKinds.DossierDocument ? [key] : [],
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

    private static string ErrorText(IResult result, int status)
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
