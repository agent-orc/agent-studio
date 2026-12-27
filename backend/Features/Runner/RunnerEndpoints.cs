using AgentStudio.Orchestrator;
using AgentStudio.DecisionRecords;

namespace AgentStudio.Runner;

/// <summary>
/// Project-runner control surface under <c>/api/runner</c>: the
/// status snapshot the board polls plus the manual mode / start /
/// stop toggles. Per-job execution lives in
/// <see cref="AgentStudio.Tasks.TaskRunnerEndpoints"/> —
/// these routes operate at project granularity.
/// </summary>
public static class RunnerEndpoints
{
    internal static ChatSessionSender ChatSender(HttpContext context) => new(context.Items["ClientId"] as string,
        (context.Items[AccessSecurityMiddleware.HumanPrincipalItem] as HumanPrincipal)?.User.Id, IsChatOwner(context));

    private static bool IsChatOwner(HttpContext context) =>
        StudioDecisionContext.Owner(context, context.RequestServices.GetRequiredService<AccessSecurityStore>()) is not null;

    /// <summary>
    /// Rows the workspace feed returns. Each journal contributes only its
    /// newest rows of this count, read as a bounded tail (AGT-4821).
    /// </summary>
    private const int FeedLimit = 500;

    public static void MapRunnerEndpoints(this WebApplication app)
    {
        var runnerGroup = app.MapGroup("/api/runner");

        runnerGroup.MapGet("/status", (HttpContext context, TaskRunnerService runner,
            AgentStudio.Registry.ProjectRegistry projects,
            AgentStudio.Cli.LocalCliRepairService cliRepair) =>
        {
            var status = runner.GetStatus() with { CliRepairs = cliRepair.Current() };
            if (context.Items[AccessSecurityMiddleware.HumanPrincipalItem] is HumanPrincipal human)
            {
                status = status with
                {
                    Projects = status.Projects
                        .Where(pair => ProjectAccessAuthorization.Allows(human.User, pair.Key, projects))
                        .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase),
                };
            }
            return Results.Ok(status);
        });

        // Global orchestrator session: the singleton that lives above the
        // per-project orchestrators. Surfaces the same shape as the per-
        // project session so the frontend can reuse the rendering. Lives
        // at /api/runner/global/orchestrator-session for symmetry with the
        // per-project route.
        runnerGroup.MapGet("/global/orchestrator-session",
            (GlobalOrchestratorSessionStore store) =>
            {
                var session = store.Read();
                return Results.Ok(new { project = "(global)", session });
            });

        // Workspace-wide activity feed. Keep the project on every row so the
        // client can group and navigate without issuing one request per watch
        // path. The result is capped after the merge: a noisy project cannot
        // force every other project out before timestamps are compared.
        runnerGroup.MapGet("/orchestrator-feed",
            (HttpContext context, TaskScannerService scanner, OrchestratorLog log,
                TimelineLog timeline, AgentStudio.Docs.ProjectDocsService docs,
                SteeringFeedbackProjection feedback,
                AgentStudio.Registry.ProjectRegistry projects,
                AgentStudio.Watcher.WatcherActivityProjector? watcherActivity,
                AgentStudio.Pipeline.PipelineHealthService health,
                AgentStudio.Magazine.MagazineStore magazine,
                AgentStudio.Registry.WorkspaceRegistry workspaces,
                AgentStudio.DecisionRecords.StudioDecisionStore decisions, AccessSecurityStore security) =>
            {
                var perProject = scanner.GetWatchPaths()
                    .Where(project => context.Items[AccessSecurityMiddleware.HumanPrincipalItem] is not HumanPrincipal human
                                      || ProjectAccessAuthorization.Allows(human.User, project.Name, projects))
                    .SelectMany(project => log.ReadLatest(project.Path, FeedLimit).Concat(health.ResultPushEntries(project.Name, project.Path))
                        .Select(entry => new
                    {
                        project = (string?)project.Name,
                        watchPath = (string?)project.Path,
                        entry.Ts,
                        entry.Kind,
                        entry.Topic,
                        entry.Summary,
                        entry.Reasoning,
                        entry.JobId,
                        entry.ParticipantId,
                        entry.TokenUsage,
                        entry.UserOverride,
                        entry.TestingUndoSequence,
                        commandId = (string?)null,
                        attemptId = entry.ResultPush?.AttemptId,
                        incidentId = entry.IncidentId,
                        settlementId = (string?)null
                    }));

                // Rebuild receipt observations from authority after a restart.
                // Only the current unresolved generation is acute; a repeated
                // route observation keeps one incident identity in the feed.
                var receiptEntries = scanner.ScanAllJobsWithArchive()
                    .Where(task => !task.Fixture
                        && task.LastActivity >= DateTime.UtcNow.AddDays(-7)
                        && (context.Items[AccessSecurityMiddleware.HumanPrincipalItem] is not HumanPrincipal human
                            || ProjectAccessAuthorization.Allows(human.User, task.ProjectName, projects)))
                    .OrderByDescending(task => task.LastActivity).Take(200)
                    .SelectMany(task => feedback.Build(task, includeArchived: false).History.Select(fact => new { task, fact }))
                    .GroupBy(item => item.fact.IncidentId is { Length: > 0 } incident
                        ? $"incident:{incident}" : $"{item.task.TaskKey}:{item.fact.Identity}")
                    .Select(group => new
                    {
                        latest = group.OrderByDescending(item => item.fact.AtUtc).First(),
                        incident = group.Key.StartsWith("incident:", StringComparison.Ordinal),
                        affected = group.Select(item => item.fact.AttemptId).Where(id => id is not null).Distinct().Count(),
                        unresolved = group.Count(item => item.fact.State == "unresolved" && item.fact.Current),
                        recovered = group.Count(item => item.fact.State == "recovered"),
                        quarantined = group.Count(item => item.fact.State == "quarantined" && item.fact.Current),
                    })
                    .Select(group => new
                    {
                        project = (string?)group.latest.task.ProjectName,
                        watchPath = (string?)group.latest.task.WatchPath,
                        Ts = group.latest.fact.AtUtc,
                        Kind = group.unresolved > 0 || group.quarantined > 0 || (!group.incident
                            && group.latest.fact.Current
                            && group.latest.fact.State is "unresolved" or "quarantined")
                            ? "alert" : "observation",
                        Topic = "steering-receipt",
                        Summary = group.incident ? $"Route incident: {group.affected} affected attempt(s)"
                            : $"{group.latest.fact.Kind}: {group.latest.fact.State}",
                        Reasoning = (string?)(group.incident
                            ? $"{group.unresolved} unresolved, {group.recovered} recovered, "
                              + $"{group.quarantined} quarantined. {group.latest.fact.Reason}"
                            : group.latest.fact.Reason),
                        JobId = (string?)group.latest.task.Id,
                        ParticipantId = (string?)null,
                        TokenUsage = (AgentStudio.TaskServer.Contracts.RunnerWire.OrchestratorTokenUsage?)null,
                        UserOverride = (OrchestratorIntervention?)null,
                        TestingUndoSequence = (long?)null,
                        commandId = group.latest.fact.CommandId,
                        attemptId = group.latest.fact.AttemptId,
                        incidentId = group.latest.fact.IncidentId,
                        settlementId = group.latest.fact.SettlementId,
                    });

                // Workspace-wide Watcher findings (e.g. quota probe silence/drift)
                // are not attributable to one project; they merge with
                // project: null, matching the dossier's §4a workspace health
                // event convention. Visible to every authorized viewer since
                // they carry no per-project access boundary of their own.
                var workspacePath = watcherActivity?.WorkspaceWatchPath();
                var workspaceEntries = string.IsNullOrWhiteSpace(workspacePath)
                    ? []
                    : log.ReadLatest(workspacePath, FeedLimit).Select(entry => new
                    {
                        project = (string?)null,
                        watchPath = (string?)null,
                        entry.Ts,
                        entry.Kind,
                        entry.Topic,
                        entry.Summary,
                        entry.Reasoning,
                        entry.JobId,
                        entry.ParticipantId,
                        entry.TokenUsage,
                        entry.UserOverride,
                        entry.TestingUndoSequence,
                        commandId = (string?)null,
                        attemptId = (string?)null,
                        incidentId = (string?)null,
                        settlementId = (string?)null
                    });

                var entries = perProject.Concat(workspaceEntries).Concat(receiptEntries)
                    .OrderByDescending(entry => entry.Ts)
                    .Take(FeedLimit)
                    .ToList();

                var allowed = scanner.GetWatchPaths()
                    .Select(path => path.Name)
                    .Where(name => context.Items[AccessSecurityMiddleware.HumanPrincipalItem] is not HumanPrincipal human
                        || ProjectAccessAuthorization.Allows(human.User, name, projects))
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                var ownerEntries = OwnerActivityProjection.Read(scanner.ScanAllJobsWithArchive(),
                    timeline, docs.GetPublishedWikiWorkbenches, allowed);
                // ED-11: articles that ask the owner to act. Each Magazine
                // scope is authorized before its titles or counts are read,
                // and the row cap applies after that check.
                var magazineEntries = AgentStudio.Magazine.MagazineOwnerAttentionFeed.Read(
                    context, magazine, projects, workspaces);
                var teamEntries = AgentStudio.DecisionRecords.StudioDecisionContext.Owner(context, security) is null
                    ? [] : decisions.TeamDecisions()
                        .Where(record => AgentStudio.DecisionRecords.StudioDecisionEndpoints.IsTopChange(record)
                            && AgentStudio.DecisionRecords.StudioDecisionEndpoints.CanReadProject(context, record.Project, projects))
                        .Select(record => new
                        {
                            project = record.Project is { } id ? projects.FindById(id)?.DisplayName : null,
                            ts = record.Timeline[0].AtUtc, kind = "decision", topic = "Team change",
                            summary = record.Question, reasoning = record.Timeline[0].Reasons, decisionId = record.Id,
                        }).Take(FeedLimit).ToArray();
                return Results.Ok(new { entries, ownerEntries, magazineEntries, teamEntries });
            });

        runnerGroup.MapPut("/{projectName}/mode", (string projectName, SetRunnerModeRequest req, TaskRunnerService runner, TaskScannerService scanner) =>
        {
            var result = runner.RequestModeChange(projectName, req.Mode, req.Reason);
            if (result == null)
            {
                // The project can be registered (it has a WatchPaths entry and shows
                // up everywhere else in the UI) while still having no ProjectRunner,
                // when it has no configured local working directory. Without this check
                // that case reports "Unknown project", which reads as "this project
                // doesn't exist" and sends the operator looking in the wrong place
                // (observed against the "Agent Studio" WatchPaths entry, which had
                // Path but no RootPath after a lost-and-partially-reconstructed
                // appsettings.Local.json - see its "//WatchPaths" comment).
                var watchEntry = scanner.GetWatchPaths().FirstOrDefault(e => e.Name == projectName);
                if (watchEntry != null && string.IsNullOrWhiteSpace(watchEntry.RootPath))
                {
                    return Results.Conflict(new
                    {
                        error = $"Project '{projectName}' has no RootPath configured, so its runner was never started.",
                        hint = "Save a local checkout and working directory in Project Settings."
                    });
                }
                return Results.NotFound(new { error = $"Unknown project '{projectName}'" });
            }
            if (result.Outcome == ModeChangeOutcome.Invalid)
                return Results.BadRequest(new
                {
                    error = $"Invalid mode '{req.Mode}'. Allowed: manual, auto-single, auto-continuous, paused.",
                    mode = result.CurrentMode
                });
            // Applied = mode is live now; Deferred = the requested mode is queued
            // behind the active job. Both surface the requested vs. current mode
            // so the frontend can render "MANUAL (after current)" pills without
            // probing the status endpoint a second time.
            return Results.Ok(new SetRunnerModeResponse(
                Applied: result.Outcome == ModeChangeOutcome.Applied,
                Mode: result.CurrentMode,
                PendingMode: result.PendingMode,
                WillApplyAfterJobId: result.WillApplyAfterJobId));
        }).WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Start);

        // Live, in-progress decision surface (ADR-0027): unresolved
        // [[TASK_NEEDS_INPUT]] / [[TASK_BLOCKED]] sentinels the named
        // project's running job has emitted. Distinct from
        // /api/projects/{name}/review-decisions-pending, which scans the
        // 4-auto-review lane post-run; this surface is the *during-run*
        // banner the project view uses to make decision moments stand out.
        runnerGroup.MapGet("/{projectName}/pending-decisions",
            (string projectName, TaskRunnerService runner) =>
            {
                var entries = runner.GetPendingDecisions(projectName);
                if (entries == null) return Results.NotFound(new { error = $"Unknown project '{projectName}'" });

                var items = entries
                    .Select(e => new RunnerPendingDecisionDto(
                        JobId: e.JobId,
                        Title: e.Title,
                        Kind: e.Decision.Kind switch
                        {
                            PendingDecisionKind.NeedsInput => "needs-input",
                            PendingDecisionKind.Blocked    => "blocked",
                            _                              => "unknown"
                        },
                        Reason: e.Decision.Reason,
                        DetectedAt: e.Decision.DetectedAt))
                    .ToList();

                return Results.Ok(new RunnerPendingDecisionsResponse(projectName, items));
            });

        runnerGroup.MapPost("/{projectName}/start", (string projectName, TaskRunnerService runner) =>
        {
            var success = runner.StartRunner(projectName);
            return success ? Results.Ok() : Results.NotFound();
        }).WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Start);

        runnerGroup.MapPost("/{projectName}/stop", (string projectName, TaskRunnerService runner) =>
        {
            var success = runner.StopRunner(projectName);
            return success ? Results.Ok() : Results.NotFound();
        });

        // Orchestrator log: chronological feed of decisions / actions /
        // observations / interventions for the named project. Read-only;
        // entries are appended by the runner today and (Phase D+) by a
        // dedicated orchestrator process. The frontend renders this as
        // the "Orchestrator" feed in the project detail view.
        runnerGroup.MapGet("/{projectName}/orchestrator-log",
            (string projectName, TaskScannerService scanner, OrchestratorLog log,
                AgentStudio.Pipeline.PipelineHealthService health) =>
            {
                var entry = scanner.GetWatchPaths().FirstOrDefault(e => e.Name == projectName);
                if (entry == null) return Results.NotFound(new { error = $"Unknown project '{projectName}'" });
                var entries = log.Read(entry.Path).Concat(health.ResultPushEntries(entry.Name, entry.Path))
                    .OrderBy(item => item.Ts).ToArray();
                return Results.Ok(new { project = projectName, entries });
            });

        // Long-lived orchestrator session for the project. Surfaces the
        // session id (so the user can `claude -r <id>` themselves to
        // inspect or talk directly to it), the boot prompt preview ("what
        // did you read on boot?"), the boot reply preview ("what did you
        // say back?"), and cumulative token totals across the session's
        // lifetime. Read-only.
        runnerGroup.MapGet("/{projectName}/orchestrator-session",
            (string projectName, TaskScannerService scanner, OrchestratorSessionStore sessions) =>
            {
                var entry = scanner.GetWatchPaths().FirstOrDefault(e => e.Name == projectName);
                if (entry == null) return Results.NotFound(new { error = $"Unknown project '{projectName}'" });
                var session = sessions.Read(entry.Path);
                return Results.Ok(new { project = projectName, session });
            });

        // Token summary: per-project rollup of orchestrator-log token
        // amounts plus a *theoretical* API-cost estimate. The frontend
        // renders amounts prominently, the cost smaller and behind a
        // disclaimer (the user pays via CLI subscriptions, not API).
        runnerGroup.MapGet("/{projectName}/token-summary",
            (string projectName, TaskScannerService scanner, ITokenAggregator tokens) =>
            {
                var entry = scanner.GetWatchPaths().FirstOrDefault(e => e.Name == projectName);
                if (entry == null) return Results.NotFound(new { error = $"Unknown project '{projectName}'" });
                return Results.Ok(tokens.LifetimeSummary(projectName, entry.Path));
            });

        // The status-bar usage modal shows totals for the reader's visible
        // projects. An unrestricted refresh also publishes the workspace cache.
        runnerGroup.MapGet("/token-summary-aggregate",
            (HttpContext context, TaskScannerService scanner, ITokenAggregator tokens,
                AgentStudio.Registry.ProjectRegistry registry) =>
            {
                if (context.Items[AccessSecurityMiddleware.HumanPrincipalItem] is not HumanPrincipal human
                    || ProjectAccessAuthorization.HasUnrestrictedProjectAccess(human.User))
                    return Results.Ok(tokens.RefreshWorkspaceAggregate());

                var projects = scanner.GetWatchPaths()
                    .Where(project => ProjectAccessAuthorization.Allows(human.User, project.Name, registry))
                    .Select(project => (project.Name, project.Path));
                return Results.Ok(tokens.WorkspaceAggregate(projects));
            });

        // Cache-only aggregate: returns the on-disk snapshot without
        // touching the orchestrator logs. The status-bar modal calls
        // this on first paint so the cached value appears even before
        // the live aggregator finishes scanning the JSONL files.
        runnerGroup.MapGet("/token-summary-aggregate/cached",
            (HttpContext context, ITokenAggregator tokens) =>
            {
                if (context.Items[AccessSecurityMiddleware.HumanPrincipalItem] is HumanPrincipal human
                    && !ProjectAccessAuthorization.HasUnrestrictedProjectAccess(human.User))
                    return Results.NoContent();
                var snap = tokens.CachedWorkspaceAggregate();
                return snap == null ? Results.NoContent() : Results.Ok(snap);
            });

        // User override on an orchestrator decision (Phase F). Appends an
        // intervention entry to the feed and, when the named job is in a
        // continuable state, routes the new direction through the existing
        // Continue path so the override actually takes effect on the agent.
        runnerGroup.MapPost("/{projectName}/orchestrator-log/override",
            async (string projectName, OrchestratorOverrideRequest req, TaskScannerService scanner, OrchestratorLog log, TaskRunnerService runner, AgentStudio.Gates.BatchIsolationGuard isolation, CancellationToken ct) =>
            {
                if (string.IsNullOrWhiteSpace(req?.NewDirection))
                    return Results.BadRequest(new { error = "newDirection is required" });

                var watchEntry = scanner.GetWatchPaths().FirstOrDefault(e => e.Name == projectName);
                if (watchEntry == null) return Results.NotFound(new { error = $"Unknown project '{projectName}'" });
                // AGT-3483: the override is a steer; a member of an isolating
                // batch takes no steer until isolation ends.
                if (!string.IsNullOrWhiteSpace(req.JobId)
                    && scanner.FindJob(req.JobId, watchEntry.Path) is { } steered
                    && isolation.Find(steered) is { } isolating)
                    return Results.Json(AgentStudio.Gates.BatchIsolationGuardPolicy.Body(isolating),
                        statusCode: StatusCodes.Status409Conflict);

                // Always record the intervention in the feed, regardless of
                // whether we can route the follow-up. The audit trail is
                // half the value.
                log.Append(watchEntry.Path, new OrchestratorLogEntry
                {
                    Kind = OrchestratorLogKinds.Intervention,
                    Topic = "user-override",
                    JobId = string.IsNullOrWhiteSpace(req.JobId) ? null : req.JobId,
                    Summary = $"User overrode an orchestrator entry from {req.OriginalTs:u}.",
                    Reasoning = $"New direction: {Truncate(req.NewDirection, 600)}",
                    UserOverride = new OrchestratorIntervention
                    {
                        At = DateTime.UtcNow,
                        NewDirection = req.NewDirection
                    }
                });

                // If the override names a job, treat the new direction as a
                // Continue follow-up. Reuses the busy-project queue path:
                // when the project is currently busy with another job, the
                // intent is saved on the target and runs on next pickup.
                if (!string.IsNullOrWhiteSpace(req.JobId))
                {
                    try
                    {
                        await runner.ContinueJobAsync(req.JobId, req.NewDirection, watchEntry.Path, modelOverride: null, cliTypeOverride: null, thinkingLevelOverride: null, mode: "steer", ct: ct);
                    }
                    catch (Exception ex)
                    {
                        return Results.Ok(new
                        {
                            applied = false,
                            error = ex.Message,
                            note = "Override recorded in the feed; Continue could not be routed."
                        });
                    }
                    return Results.Ok(new { applied = true });
                }

                return Results.Ok(new { applied = false, note = "Override recorded in the feed; no jobId was given to route to." });
            }).WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Continue);

        // Orchestrator chat (Phase 3): the side-sheet conversation surface.
        // Different from the orchestrator log: the log records what the
        // runner / orchestrator did on its own; the chat is a real
        // bidirectional dialogue between the user and the global orchestrator
        // session, scoped to one project tab. The Task Server centrally owns
        // the managed context, transcript, receipts, summary, and lifecycle.
        // CH-10: the composer picker reads the same allow-list the send path
        // enforces, so the two never disagree about a CLI, model or effort.
        runnerGroup.MapGet("/orchestrator-chat/model-allow-list",
            (OrchestratorChatService chatService) => Results.Ok(chatService.ChatModels()));

        runnerGroup.MapGet("/{projectName}/orchestrator-chat",
            async (string projectName, HttpContext ctx, TaskScannerService scanner, OrchestratorChatService chatService, CancellationToken ct) =>
            {
                var entry = scanner.GetWatchPaths().FirstOrDefault(e => e.Name == projectName);
                if (entry == null) return Results.NotFound(new { error = $"Unknown project '{projectName}'" });
                var turns = await chatService.ReadAsync(projectName, entry.Path, context: null, 1000, ct);
                var executionReadiness = chatService.ResolveExecutionReadiness(projectName, entry.Path);
                var executionContext = executionReadiness.Ready
                    ? chatService.ResolveExecutionContext(projectName, entry.Path)
                    : null;
                return Results.Ok(new { project = projectName, turns = PresentTurns(chatService, ctx, turns), executionContext, executionReadiness });
            });

        runnerGroup.MapPost("/{projectName}/orchestrator-chat",
            async (string projectName, SendOrchestratorChatRequest req, HttpContext ctx, TaskScannerService scanner, OrchestratorChatService chatService, CancellationToken ct) =>
            {
                if (req == null || string.IsNullOrWhiteSpace(req.Text))
                    return Results.BadRequest(new { error = "text is required" });

                var entry = scanner.GetWatchPaths().FirstOrDefault(e => e.Name == projectName);
                if (entry == null) return Results.NotFound(new { error = $"Unknown project '{projectName}'" });

                // Forward the registered X-Client-Id so the orchestrator's
                // per-turn USER PREFERENCES block resolves to the live
                // defaults of the user who is actually chatting.
                var clientId = ctx.Items["ClientId"] as string;
                try
                {
                    var reply = await chatService.SendAsync(projectName, entry.Path, req, clientId, null, null, ct, ChatSender(ctx));
                    var executionContext = chatService.ResolveExecutionContext(projectName, entry.Path);
                    return Results.Ok(new { project = projectName, reply = chatService.PresentForViewer(reply, IsChatOwner(ctx)), executionContext });
                }
                catch (OrchestratorContextEnvelopeException exception)
                {
                    return Results.BadRequest(new { code = exception.Code, error = exception.Message });
                }
            }).WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Chat);

        // Per-context transcript history (MC-2, Concept §4). The side sheet's
        // context follows the operator's navigation — the board yields a
        // `project:<PROJ>` context, a task page a `task:<PROJ>/<KEY>` one — and
        // the contextKey mirrors OrchestratorContextKey. A task context reads
        // and writes its own thread so a pinned task and the board no longer
        // share one history; a project context resolves to the same canonical
        // per-project thread the bare-project route above serves, so existing
        // project chats are byte-for-byte unaffected. The literal-prefixed
        // routes are strictly more specific than `{projectName}`, so routing
        // prefers them without ambiguity (same pattern as the orchestrator
        // session-turn endpoints).
        static IReadOnlyList<OrchestratorChatTurn> PresentTurns(OrchestratorChatService chat, HttpContext context,
            IReadOnlyList<OrchestratorChatTurn> turns)
        {
            var owner = IsChatOwner(context);
            return turns.Select(turn => chat.PresentForViewer(turn, owner)).ToArray();
        }

        static IReadOnlyList<ChatOpinionGroup> OpinionGroups(HttpContext context, string watchPath,
            OrchestratorContextKey key, IReadOnlyList<OrchestratorChatTurn> turns) =>
            context.RequestServices.GetRequiredService<ChatOpinionService>().ReadGroups(watchPath, key, turns, IsChatOwner(context));

        static async Task<IResult> ReadContextChat(
            string rawContextKey,
            HttpContext ctx,
            TaskScannerService scanner,
            OrchestratorChatService chatService,
            CancellationToken ct)
        {
            if (!OrchestratorContextKey.TryParse(rawContextKey, out var key))
                return Results.BadRequest(new { error = "Invalid orchestrator context key." });
            var entry = scanner.GetWatchPaths().FirstOrDefault(e => e.Name == key.ProjectId);
            if (entry == null) return Results.NotFound(new { error = $"Unknown project '{key.ProjectId}'" });
            var turns = await chatService.ReadAsync(key.ProjectId!, entry.Path, key, 1000, ct);
            var executionReadiness = chatService.ResolveExecutionReadiness(key.ProjectId!, entry.Path);
            var executionContext = executionReadiness.Ready
                ? chatService.ResolveExecutionContext(key.ProjectId!, entry.Path, key)
                : null;
            return Results.Ok(new { contextKey = key.Value, project = key.ProjectId, turns = PresentTurns(chatService, ctx, turns),
                opinionGroups = OpinionGroups(ctx, entry.Path, key, turns), executionContext, executionReadiness });
        }

        static async Task<IResult> SendContextChat(
            string rawContextKey, SendOrchestratorChatRequest req, HttpContext ctx,
            TaskScannerService scanner, OrchestratorChatService chatService, CancellationToken ct)
        {
            if (req == null || string.IsNullOrWhiteSpace(req.Text))
                return Results.BadRequest(new { error = "text is required" });
            if (!OrchestratorContextKey.TryParse(rawContextKey, out var key))
                return Results.BadRequest(new { error = "Invalid orchestrator context key." });
            var entry = scanner.GetWatchPaths().FirstOrDefault(e => e.Name == key.ProjectId);
            if (entry == null) return Results.NotFound(new { error = $"Unknown project '{key.ProjectId}'" });

            // Forward the registered X-Client-Id so the orchestrator's per-turn
            // USER PREFERENCES block resolves to the live defaults of the user
            // who is actually chatting (matches the per-project route above).
            var clientId = ctx.Items["ClientId"] as string;
            try
            {
                var reply = await chatService.SendAsync(key.ProjectId!, entry.Path, req, clientId, key, null, ct, ChatSender(ctx));
                var executionContext = chatService.ResolveExecutionContext(key.ProjectId!, entry.Path, key);
                return Results.Ok(new { contextKey = key.Value, project = key.ProjectId, reply = chatService.PresentForViewer(reply, IsChatOwner(ctx)), executionContext });
            }
            catch (OrchestratorContextEnvelopeException exception)
            {
                return Results.BadRequest(new { code = exception.Code, error = exception.Message });
            }
        }

        runnerGroup.MapGet("/project:{projectId}/orchestrator-chat",
            (string projectId, HttpContext ctx, TaskScannerService scanner, OrchestratorChatService chatService, CancellationToken ct) =>
                ReadContextChat($"project:{projectId}", ctx, scanner, chatService, ct));
        runnerGroup.MapGet("/workbench:{projectId}/{workbenchKey}/orchestrator-chat",
            (string projectId, string workbenchKey, HttpContext ctx, TaskScannerService scanner, OrchestratorChatService chatService, CancellationToken ct) =>
                ReadContextChat($"workbench:{projectId}/{workbenchKey}", ctx, scanner, chatService, ct));
        runnerGroup.MapGet("/task:{projectId}/{taskKey}/orchestrator-chat",
            (string projectId, string taskKey, HttpContext ctx, TaskScannerService scanner, OrchestratorChatService chatService, CancellationToken ct) =>
                ReadContextChat($"task:{projectId}/{taskKey}", ctx, scanner, chatService, ct));

        runnerGroup.MapPost("/project:{projectId}/orchestrator-chat",
            (string projectId, SendOrchestratorChatRequest req, HttpContext ctx, TaskScannerService scanner, OrchestratorChatService chatService, CancellationToken ct) =>
                SendContextChat($"project:{projectId}", req, ctx, scanner, chatService, ct))
            .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Chat);
        runnerGroup.MapPost("/workbench:{projectId}/{workbenchKey}/orchestrator-chat",
            (string projectId, string workbenchKey, SendOrchestratorChatRequest req, HttpContext ctx, TaskScannerService scanner, OrchestratorChatService chatService, CancellationToken ct) =>
                SendContextChat($"workbench:{projectId}/{workbenchKey}", req, ctx, scanner, chatService, ct))
            .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Chat);
        runnerGroup.MapPost("/task:{projectId}/{taskKey}/orchestrator-chat",
            (string projectId, string taskKey, SendOrchestratorChatRequest req, HttpContext ctx, TaskScannerService scanner, OrchestratorChatService chatService, CancellationToken ct) =>
                SendContextChat($"task:{projectId}/{taskKey}", req, ctx, scanner, chatService, ct))
            .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Chat);

        // Streamed chat turns (CH-1, decision CH-D1 option A). The POST
        // accepts a turn with the same admission and envelope validation as
        // the synchronous POST above and returns 202 before the model
        // finishes. Step and text events go to the project's TaskHub group as
        // `orchestratorChatTurnEvent`; the events route replays a turn's
        // bounded in-memory log after a sequence number, and stop cancels the
        // turn through its runtime. Turn handles are not kept across a
        // backend restart, so an earlier turn id answers 404, never running.
        static IResult StartContextTurn(
            string rawContextKey, SendOrchestratorChatRequest req, HttpContext ctx,
            TaskScannerService scanner, OrchestratorChatTurnService turns)
        {
            if (req == null || string.IsNullOrWhiteSpace(req.Text))
                return Results.BadRequest(new { error = "text is required" });
            if (!OrchestratorContextKey.TryParse(rawContextKey, out var key))
                return Results.BadRequest(new { error = "Invalid orchestrator context key." });
            var entry = scanner.GetWatchPaths().FirstOrDefault(e => e.Name == key.ProjectId);
            if (entry == null) return Results.NotFound(new { error = $"Unknown project '{key.ProjectId}'" });
            try
            {
                var clientId = ctx.Items["ClientId"] as string;
                var sender = ChatSender(ctx);
                var accepted = turns.Start(key.ProjectId!, entry.Path, req, clientId, key, sender);
                return Results.Accepted(value: new { contextKey = accepted.ContextKey, turnId = accepted.TurnId, status = accepted.Status });
            }
            catch (OrchestratorContextEnvelopeException exception)
            {
                return Results.BadRequest(new { code = exception.Code, error = exception.Message });
            }
        }

        static IResult ReadContextTurnEvents(
            string rawContextKey, string turnId, long? after, OrchestratorChatTurnService turns)
        {
            if (!OrchestratorContextKey.TryParse(rawContextKey, out var key))
                return Results.BadRequest(new { error = "Invalid orchestrator context key." });
            var page = turns.Events(key.Value, turnId, after ?? 0);
            return page is null
                ? Results.NotFound(new { error = "Unknown chat turn. Turns are not kept across a backend restart." })
                : Results.Ok(page);
        }

        static async Task<IResult> StopContextTurn(
            string rawContextKey, string turnId, OrchestratorChatTurnService turns)
        {
            if (!OrchestratorContextKey.TryParse(rawContextKey, out var key))
                return Results.BadRequest(new { error = "Invalid orchestrator context key." });
            var stopped = await turns.StopAsync(key.Value, turnId, TimeSpan.FromSeconds(5));
            return stopped is null
                ? Results.NotFound(new { error = "Unknown chat turn. Turns are not kept across a backend restart." })
                : Results.Ok(new { contextKey = stopped.ContextKey, turnId = stopped.TurnId, status = stopped.Status });
        }

        runnerGroup.MapPost("/project:{projectId}/orchestrator-chat/turns",
            (string projectId, SendOrchestratorChatRequest req, HttpContext ctx, TaskScannerService scanner, OrchestratorChatTurnService turns) =>
                StartContextTurn($"project:{projectId}", req, ctx, scanner, turns))
            .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Chat);
        runnerGroup.MapPost("/workbench:{projectId}/{workbenchKey}/orchestrator-chat/turns",
            (string projectId, string workbenchKey, SendOrchestratorChatRequest req, HttpContext ctx, TaskScannerService scanner, OrchestratorChatTurnService turns) =>
                StartContextTurn($"workbench:{projectId}/{workbenchKey}", req, ctx, scanner, turns))
            .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Chat);
        runnerGroup.MapPost("/task:{projectId}/{taskKey}/orchestrator-chat/turns",
            (string projectId, string taskKey, SendOrchestratorChatRequest req, HttpContext ctx, TaskScannerService scanner, OrchestratorChatTurnService turns) =>
                StartContextTurn($"task:{projectId}/{taskKey}", req, ctx, scanner, turns))
            .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Chat);

        static async Task<IResult> PreviewContextRecipient(
            string rawContextKey, PreviewChatRecipientRequest request, TaskScannerService scanner,
            OrchestratorChatService chat, CancellationToken ct)
        {
            if (!OrchestratorContextKey.TryParse(rawContextKey, out var key))
                return Results.BadRequest(new { error = "Invalid orchestrator context key." });
            var entry = scanner.GetWatchPaths().FirstOrDefault(e => e.Name == key.ProjectId);
            if (entry == null) return Results.NotFound(new { error = $"Unknown project '{key.ProjectId}'" });
            return Results.Ok(await chat.PreviewRecipientAsync(key.ProjectId!, entry.Path, key, request.Text ?? "", ct));
        }

        runnerGroup.MapPost("/project:{projectId}/orchestrator-chat/recipient",
            (string projectId, PreviewChatRecipientRequest request, TaskScannerService scanner, OrchestratorChatService chat, CancellationToken ct) =>
                PreviewContextRecipient($"project:{projectId}", request, scanner, chat, ct))
            .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Chat);
        runnerGroup.MapPost("/workbench:{projectId}/{workbenchKey}/orchestrator-chat/recipient",
            (string projectId, string workbenchKey, PreviewChatRecipientRequest request, TaskScannerService scanner, OrchestratorChatService chat, CancellationToken ct) =>
                PreviewContextRecipient($"workbench:{projectId}/{workbenchKey}", request, scanner, chat, ct))
            .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Chat);
        runnerGroup.MapPost("/task:{projectId}/{taskKey}/orchestrator-chat/recipient",
            (string projectId, string taskKey, PreviewChatRecipientRequest request, TaskScannerService scanner, OrchestratorChatService chat, CancellationToken ct) =>
                PreviewContextRecipient($"task:{projectId}/{taskKey}", request, scanner, chat, ct))
            .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Chat);

        runnerGroup.MapGet("/project:{projectId}/orchestrator-chat/turns/{turnId}/events",
            (string projectId, string turnId, long? after, OrchestratorChatTurnService turns) =>
                ReadContextTurnEvents($"project:{projectId}", turnId, after, turns));
        runnerGroup.MapGet("/workbench:{projectId}/{workbenchKey}/orchestrator-chat/turns/{turnId}/events",
            (string projectId, string workbenchKey, string turnId, long? after, OrchestratorChatTurnService turns) =>
                ReadContextTurnEvents($"workbench:{projectId}/{workbenchKey}", turnId, after, turns));
        runnerGroup.MapGet("/task:{projectId}/{taskKey}/orchestrator-chat/turns/{turnId}/events",
            (string projectId, string taskKey, string turnId, long? after, OrchestratorChatTurnService turns) =>
                ReadContextTurnEvents($"task:{projectId}/{taskKey}", turnId, after, turns));

        runnerGroup.MapPost("/project:{projectId}/orchestrator-chat/turns/{turnId}/stop",
            (string projectId, string turnId, OrchestratorChatTurnService turns) =>
                StopContextTurn($"project:{projectId}", turnId, turns))
            .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Chat);
        runnerGroup.MapPost("/workbench:{projectId}/{workbenchKey}/orchestrator-chat/turns/{turnId}/stop",
            (string projectId, string workbenchKey, string turnId, OrchestratorChatTurnService turns) =>
                StopContextTurn($"workbench:{projectId}/{workbenchKey}", turnId, turns))
            .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Chat);
        runnerGroup.MapPost("/task:{projectId}/{taskKey}/orchestrator-chat/turns/{turnId}/stop",
            (string projectId, string taskKey, string turnId, OrchestratorChatTurnService turns) =>
                StopContextTurn($"task:{projectId}/{taskKey}", turnId, turns))
            .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Chat);

        // CH-6 (decision CH-D6 option A): messages sent while a turn runs
        // wait in a server-side queue per context. Add, edit, list and remove
        // queued messages; when the running turn ends with `turn.finished`
        // or `turn.stopped` the queue goes out as one next turn. Send now
        // stops the running turn and starts one turn with its partial answer,
        // its finished steps, the other queued messages and the chosen one.
        // When the running turn's CLI session steers (TM-12), steer and Send
        // now hand the message into the running turn without a stop.
        foreach (var contextRoute in new[]
                 { "/project:{projectId}", "/workbench:{projectId}/{workbenchKey}", "/task:{projectId}/{taskKey}" })
        {
            var followUps = contextRoute + "/orchestrator-chat/follow-ups";
            runnerGroup.MapGet(followUps,
                (HttpContext ctx, TaskScannerService scanner, OrchestratorChatTurnService turns) =>
                    ListFollowUps(ctx, scanner, turns));
            runnerGroup.MapPost(followUps,
                (SendOrchestratorChatRequest req, HttpContext ctx, TaskScannerService scanner, OrchestratorChatTurnService turns) =>
                    QueueFollowUp(req, ctx, scanner, turns))
                .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Chat);
            runnerGroup.MapPost(followUps + "/steer",
                (SendOrchestratorChatRequest req, HttpContext ctx, TaskScannerService scanner, OrchestratorChatTurnService turns,
                    CancellationToken ct) => SteerFollowUp(req, ctx, scanner, turns, ct))
                .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Chat);
            runnerGroup.MapPut(followUps + "/{followUpId}",
                (string followUpId, EditOrchestratorChatFollowUpRequest req, HttpContext ctx, TaskScannerService scanner, OrchestratorChatTurnService turns) =>
                    EditFollowUp(followUpId, req, ctx, scanner, turns))
                .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Chat);
            runnerGroup.MapDelete(followUps + "/{followUpId}",
                (string followUpId, HttpContext ctx, TaskScannerService scanner, OrchestratorChatTurnService turns) =>
                    RemoveFollowUp(followUpId, ctx, scanner, turns))
                .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Chat);
            runnerGroup.MapPost(followUps + "/{followUpId}/send-now",
                (string followUpId, HttpContext ctx, TaskScannerService scanner, OrchestratorChatTurnService turns) =>
                    SendFollowUpNow(followUpId, ctx, scanner, turns))
                .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Chat);
        }

        // Rebuild the context key from the route values of the three context
        // route shapes above.
        static string FollowUpContextKey(HttpContext ctx)
        {
            var values = ctx.Request.RouteValues;
            var projectId = values["projectId"] as string;
            if (values["taskKey"] is string taskKey) return $"task:{projectId}/{taskKey}";
            if (values["workbenchKey"] is string workbenchKey) return $"workbench:{projectId}/{workbenchKey}";
            return $"project:{projectId}";
        }

        static IResult? ResolveFollowUpContext(
            HttpContext ctx, TaskScannerService scanner, out OrchestratorContextKey key, out string watchPath)
        {
            key = null!;
            watchPath = "";
            if (!OrchestratorContextKey.TryParse(FollowUpContextKey(ctx), out var parsed) || parsed is null)
                return Results.BadRequest(new { error = "Invalid orchestrator context key." });
            key = parsed;
            var projectId = key.ProjectId;
            var entry = scanner.GetWatchPaths().FirstOrDefault(e => e.Name == projectId);
            if (entry == null) return Results.NotFound(new { error = $"Unknown project '{projectId}'" });
            watchPath = entry.Path;
            return null;
        }

        static IResult ListFollowUps(HttpContext ctx, TaskScannerService scanner, OrchestratorChatTurnService turns)
        {
            if (ResolveFollowUpContext(ctx, scanner, out var key, out var watchPath) is { } refused) return refused;
            return Results.Ok(new OrchestratorChatFollowUpList(key.Value, turns.FollowUps(watchPath, key),
                turns.RunningTurnId(key), turns.CanSteer(key)));
        }

        // TM-12: Enter while a turn runs. The running turn's CLI session takes
        // the message when it can steer; otherwise it waits in the queue.
        static async Task<IResult> SteerFollowUp(
            SendOrchestratorChatRequest req, HttpContext ctx, TaskScannerService scanner, OrchestratorChatTurnService turns,
            CancellationToken ct)
        {
            if (req == null || string.IsNullOrWhiteSpace(req.Text))
                return Results.BadRequest(new { error = "text is required" });
            if (ResolveFollowUpContext(ctx, scanner, out var key, out var watchPath) is { } refused) return refused;
            try
            {
                return Results.Ok(await turns.SteerFollowUpAsync(key.ProjectId!, watchPath, req,
                    ctx.Items["ClientId"] as string, key, ct, ChatSender(ctx)));
            }
            catch (OrchestratorContextEnvelopeException exception)
            {
                return Results.BadRequest(new { code = exception.Code, error = exception.Message });
            }
            catch (OrchestratorChatFollowUpQueueFullException exception)
            {
                return Results.Conflict(new { error = exception.Message });
            }
        }

        static IResult QueueFollowUp(
            SendOrchestratorChatRequest req, HttpContext ctx, TaskScannerService scanner, OrchestratorChatTurnService turns)
        {
            if (req == null || string.IsNullOrWhiteSpace(req.Text))
                return Results.BadRequest(new { error = "text is required" });
            if (ResolveFollowUpContext(ctx, scanner, out var key, out var watchPath) is { } refused) return refused;
            try
            {
                return Results.Ok(turns.QueueFollowUp(key.ProjectId!, watchPath, req, ctx.Items["ClientId"] as string, key,
                    ChatSender(ctx)));
            }
            catch (OrchestratorContextEnvelopeException exception)
            {
                return Results.BadRequest(new { code = exception.Code, error = exception.Message });
            }
            catch (OrchestratorChatFollowUpQueueFullException exception)
            {
                return Results.Conflict(new { error = exception.Message });
            }
        }

        static IResult EditFollowUp(
            string followUpId, EditOrchestratorChatFollowUpRequest req, HttpContext ctx,
            TaskScannerService scanner, OrchestratorChatTurnService turns)
        {
            if (req == null || string.IsNullOrWhiteSpace(req.Text))
                return Results.BadRequest(new { error = "text is required" });
            if (ResolveFollowUpContext(ctx, scanner, out var key, out var watchPath) is { } refused) return refused;
            var edited = turns.EditFollowUp(watchPath, key, followUpId, req.Text);
            return edited is null ? FollowUpGone() : Results.Ok(edited);
        }

        static IResult RemoveFollowUp(
            string followUpId, HttpContext ctx, TaskScannerService scanner, OrchestratorChatTurnService turns)
        {
            if (ResolveFollowUpContext(ctx, scanner, out var key, out var watchPath) is { } refused) return refused;
            return turns.RemoveFollowUp(watchPath, key, followUpId) ? Results.NoContent() : FollowUpGone();
        }

        static async Task<IResult> SendFollowUpNow(
            string followUpId, HttpContext ctx, TaskScannerService scanner, OrchestratorChatTurnService turns)
        {
            if (ResolveFollowUpContext(ctx, scanner, out var key, out var watchPath) is { } refused) return refused;
            try
            {
                var accepted = await turns.SendFollowUpNowAsync(key.ProjectId!, watchPath,
                    ctx.Items["ClientId"] as string, key, followUpId, TimeSpan.FromSeconds(5), ChatSender(ctx));
                return accepted is null ? FollowUpGone() : Results.Accepted(value: accepted);
            }
            catch (OrchestratorContextEnvelopeException exception)
            {
                return Results.BadRequest(new { code = exception.Code, error = exception.Message });
            }
        }

        static IResult FollowUpGone() =>
            Results.NotFound(new { error = "The queued message was already sent or removed." });

        // Chat actions (CH-7, decisions CH-D2 and CH-D3 option A): approve,
        // reject and undo one proposal, and the composer's /bug directive.
        runnerGroup.MapOrchestratorChatActionEndpoints();

        // AGT-5103: second opinions through the team decision coordinator.
        runnerGroup.MapOrchestratorChatOpinionEndpoints();

        // Attachment upload + serving for the orchestrator chat composer.
        // Files land under <watchPath>/.orchestrator/chat-attachments/.
        // The frontend uploads each pasted/dropped image first, then sends
        // the chat message with the relative paths so the orchestrator
        // sees them as proper file references rather than placeholders.
        // Text files (CH-11) are uploaded when attached and travel as
        // `chat-attachment` references in the context envelope.
        runnerGroup.MapPost("/{projectName}/orchestrator-chat/attachments",
            async (string projectName, HttpRequest request, TaskScannerService scanner, OrchestratorChat chat) =>
            {
                if (!request.HasFormContentType)
                    return Results.BadRequest(new { error = "multipart/form-data expected" });

                var entry = scanner.GetWatchPaths().FirstOrDefault(e => e.Name == projectName);
                if (entry == null) return Results.NotFound(new { error = $"Unknown project '{projectName}'" });

                var form = await request.ReadFormAsync();
                var file = form.Files["file"] ?? form.Files.FirstOrDefault();
                if (file is null || file.Length == 0)
                    return Results.BadRequest(new { error = "No file uploaded" });

                using var ms = new MemoryStream();
                await file.CopyToAsync(ms);

                var (fileName, relativePath, error) = chat.SaveAttachment(entry.Path, ms.ToArray(), file.FileName, file.ContentType);
                if (fileName is null) return Results.BadRequest(new { error });

                return Results.Ok(new
                {
                    fileName,
                    relativePath,
                    url = $"/api/runner/{Uri.EscapeDataString(projectName)}/orchestrator-chat/attachments/{fileName}"
                });
            }).DisableAntiforgery();

        runnerGroup.MapGet("/{projectName}/orchestrator-chat/attachments/{fileName}",
            (string projectName, string fileName, TaskScannerService scanner, OrchestratorChat chat) =>
            {
                var entry = scanner.GetWatchPaths().FirstOrDefault(e => e.Name == projectName);
                if (entry == null) return Results.NotFound();
                var (path, contentType) = chat.ResolveAttachment(entry.Path, fileName);
                return path is null ? Results.NotFound() : Results.File(path, contentType);
            });

        static string Truncate(string s, int max)
        {
            if (string.IsNullOrEmpty(s) || s.Length <= max) return s;
            return s[..(max - 1)].TrimEnd() + "...";
        }
    }
}

/// <summary>
/// One unresolved interruptive decision sentinel the project's running
/// job has emitted. Shape of an entry under
/// <c>GET /api/runner/{project}/pending-decisions</c>.
/// </summary>
public sealed record RunnerPendingDecisionDto(
    string JobId,
    string Title,
    string Kind,
    string? Reason,
    DateTime DetectedAt);

/// <summary>
/// Response body for the runner's continuous-decision surface
/// (<c>GET /api/runner/{project}/pending-decisions</c>). <c>Items</c> is
/// empty when nothing is pending.
/// </summary>
public sealed record RunnerPendingDecisionsResponse(
    string Project,
    IReadOnlyList<RunnerPendingDecisionDto> Items);

/// <summary>
/// Response body for <c>PUT /api/runner/{project}/mode</c> (ADR-0044).
/// <para>
/// <see cref="Applied"/> is <c>true</c> when the requested mode is live now;
/// <c>false</c> when the change is deferred behind an active job (in that
/// case the live mode stays at its previous <c>auto-*</c> value and
/// <see cref="PendingMode"/> + <see cref="WillApplyAfterJobId"/> describe
/// the deferred change). The frontend renders the pill as "<see cref="Mode"/>
/// (then <see cref="PendingMode"/> after <see cref="WillApplyAfterJobId"/>)"
/// while the queued change is pending.
/// </para>
/// </summary>
public sealed record SetRunnerModeResponse(
    bool Applied,
    string Mode,
    string? PendingMode,
    string? WillApplyAfterJobId);
