using System.Text.Json;
using AgentStudio.Bus;
using AgentStudio.Cli;
using AgentStudio.Diagnostics;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.Registry;
using AgentStudio.Projects;
using AgentStudio.Security;
using AgentStudio.Shared;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.Tasks;

namespace AgentStudio.Runner;

/// <summary>
/// AGT-W73 OD-S1 routes. The engine reads frozen grounds input, creates the
/// shadow model job and stores the receipt under the orchestration scope; a
/// runner host claims and completes the job with its own provider credential;
/// Studio reads receipts. Nothing here decides a transition.
/// </summary>
public static class OrchestratorDecisionEndpoints
{
    private static readonly JsonSerializerOptions WireJson = DecisionGroundsPolicy.Json;
    public static readonly TimeSpan MaxHostObservationSkew = TimeSpan.FromMinutes(10);
    public const string ProxyProfileRefusal = "decision-rules-not-on-proxy-profile";

    /// <param name="proxyProfile">
    /// True when a standalone Task Server owns workspaces. Studio cannot resolve
    /// those workspace ids, so rule and host-occurrence routes answer a typed 409.
    /// </param>
    public static void MapOrchestratorDecisionEndpoints(this WebApplication app, bool proxyProfile = false)
    {
        // Grounds, jobs and receipts share the Studio store with host submissions,
        // including when Task Server owns the proxied card orchestration routes.
        var engine = app.MapGroup("/api/v1/orchestration");
        engine.MapGet("/runs/{runId}/grounds-input", (HttpContext context, string runId,
            AccessSecurityStore security, OrchestratorDecisionStore store) =>
            MonolithOrchestrationEndpoints.Authorize(context, security) is null ? Results.Unauthorized()
                : store.GetInputs(runId) is { } input ? Wire(input) : Results.NotFound());
        engine.MapGet("/decision-grounds/pending", (HttpContext context, int? limit,
            AccessSecurityStore security, OrchestratorDecisionStore store) =>
            MonolithOrchestrationEndpoints.Authorize(context, security) is null ? Results.Unauthorized()
                : Wire(store.PendingReceipts(limit ?? 10)));
        engine.MapPost("/decision-jobs", (HttpContext context, OrchestratorDecisionJobRequest request,
            AccessSecurityStore security, OrchestratorDecisionStore store) =>
            MonolithOrchestrationEndpoints.Execute(() =>
                MonolithOrchestrationEndpoints.Authorize(context, security) is null ? Results.Unauthorized()
                    : Wire(store.CreateJob(request))))
            .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Start);
        engine.MapGet("/decision-jobs/{jobId}", (HttpContext context, string jobId,
            AccessSecurityStore security, OrchestratorDecisionStore store) =>
            MonolithOrchestrationEndpoints.Authorize(context, security) is null ? Results.Unauthorized()
                : store.GetJob(jobId) is { } job ? Wire(job) : Results.NotFound());
        engine.MapPut("/runs/{runId}/decision-receipt", async (HttpContext context, string runId,
            OrchestratorDecisionReceiptV1 receipt, AccessSecurityStore security,
            OrchestratorDecisionStore store, AgentMessageBusBridge bus, CancellationToken ct) =>
        {
            OrchestratorDecisionReceiptV1? createdReceipt = null;
            IReadOnlyList<DecisionLateCallV1> billedCalls = [];
            var result = MonolithOrchestrationEndpoints.Execute(() =>
            {
                if (MonolithOrchestrationEndpoints.Authorize(context, security) is null)
                    return Results.Unauthorized();
                if (receipt.OccurrenceId != runId)
                    return Results.BadRequest(new ApiError("invalid-request", "Receipt occurrence does not match the route."));
                var projection = store.PutReceiptWithProjection(receipt);
                if (projection.Created)
                {
                    createdReceipt = projection.Receipt;
                    billedCalls = projection.OtherBilledCalls;
                }
                return Wire(projection.Receipt);
            });
            if (createdReceipt is not null)
                await bus.EmitDecisionReceiptAsync(createdReceipt, ct, billedCalls);
            return result;
        }).WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Continue);
        var host = app.MapGroup("/api/v1/orchestration");
        host.MapPost("/host-decisions", (HttpContext context, HostDecisionOccurrenceRequestV1 request,
            AccessSecurityStore security, OrchestratorDecisionStore store,
            DecisionRuleVersionStore rules, WorkspaceRegistry workspaces, IConfiguration configuration,
            TimeProvider time) => MonolithOrchestrationEndpoints.Execute(() =>
        {
            if (MonolithOrchestrationEndpoints.Authorize(context, security) is null)
                return Results.Unauthorized();
            if (proxyProfile) return ProxyProfileConflict();
            if (request.WorkspaceId is null || workspaces.Find(request.WorkspaceId) is null) return Results.NotFound();
            if (HostOccurrenceRefusal(request, time.GetUtcNow().UtcDateTime) is { } refusal)
                return Results.BadRequest(new ApiError("invalid-host-decision", refusal));
            if (!security.ListRunners().Any(runner => runner.Id == request.HostId
                    && runner.Id.StartsWith("runner_", StringComparison.Ordinal)
                    && runner.RevokedAt is null && runner.RetiredAt is null))
                return Results.BadRequest(new ApiError("unknown-host", "Host occurrence names no enrolled runner host."));
            var activeRules = rules.EffectiveRules(request.WorkspaceId);
            var policyVersion = rules.ActiveVersionId(request.WorkspaceId) ?? "platform.v1";
            var route = DecisionGroundsCollector.RuleRoute(DecisionGroundsCollector.Route(configuration),
                activeRules, rules.Models, request.TriggerKind);
            var at = request.ObservedAt;
            var ledger = new CardRunLedgerV1(0, 0, 0, DecisionTokenUsageV1.Zero, 0,
                DecisionTokenUsageV1.Zero, 0, 0, 0, [], DecisionPriceStatuses.NoUsage, "host", []);
            var grounds = new DecisionGroundsInputV1(request.OccurrenceId,
                new(request.TriggerKind, request.Profile, at, request.Cadence),
                new("host", null, null, null, null, null, request.HostId, request.WorkspaceId),
                null, null, policyVersion, route,
                request.Facts.Concat(MonolithTransitionAdapter.DecisionRulePolicySignals(activeRules, request.TriggerKind,
                    request.Facts, policyVersion, at)).ToArray(),
                MonolithTransitionAdapter.DecisionRulePolicyApply(activeRules, request.TriggerKind, request.Profile,
                    request.Facts, request.Alternatives, at), [], ledger,
                new("host.v1", "Host occurrence has no card rounds.", null, 0, 0, 0), request.Omissions);
            var frozen = store.FreezeHostInputs(new(grounds, DecisionActionKinds.Observe,
                request.HostId, "Host occurrence", DecisionReceiptPolicy.ActiveMode));
            return frozen.Input is { } input ? Wire(input)
                : Results.Json(new ApiError("host-day-cap-exhausted", frozen.CapReason!), WireJson,
                    statusCode: StatusCodes.Status429TooManyRequests);
        })).WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Start);

        app.MapPost("/api/runner/orchestrator-decisions/claim", (HttpContext context,
            OrchestratorDecisionJobClaimRequest request, OrchestratorDecisionStore store,
            V1ReviewExecutorRegistry hosts, HostQuotaCoordinator hostQuota, QuotaService quota,
            IModelSelectionService selection, IConfiguration configuration, TimeProvider time,
            ModelInvocationPublisher modelCalls) =>
        {
            if (!RunnerMatches(context, request.RunnerId)) return Results.Unauthorized();
            var claim = ClaimDecisionJob(request, store, hosts, hostQuota, quota, selection, configuration, time);
            if (context.Items[AccessSecurityMiddleware.RunnerPrincipalItem] is not RunnerPrincipal ||
                claim.Work is not { } work || store.GetJob(work.JobId) is not { } job ||
                store.GetInputs(job.OccurrenceId) is not { } input) return Wire(claim);
            var scope = input.Grounds.Scope;
            var decisionId = store.OpenModelDecision(input);
            var grant = modelCalls.Grant(request.RunnerId, request.RunnerId, work.Cli, work.Model,
                work.ThinkingLevel, new("decision-job", scope.WorkspaceId, scope.ProjectId, scope.TaskId,
                    job.OccurrenceId, ManifestId: DecisionReceiptPolicy.SchemaVersion, Mode: input.Mode == DecisionReceiptPolicy.ShadowMode ? "shadow" : "live",
                    SelectionId: job.Admission?.LedgerId, DecisionId: decisionId,
                    Decider: decisionId is null ? null : "orchestrator-engine"), work.Prompt);
            return Wire(claim with { Work = work with { UsageGrant = grant } });
        })
            .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Claim);
        app.MapPost("/api/runner/orchestrator-decisions/complete", async (HttpContext context,
            OrchestratorDecisionJobCompletion completion, OrchestratorDecisionStore store,
            IModelSelectionService selection, AgentMessageBusBridge bus, CancellationToken ct) =>
        {
            if (!RunnerMatches(context, completion.RunnerId)) return Results.Unauthorized();
            var job = store.GetJob(completion.JobId);
            var projection = store.CompleteWithProjection(completion);
            if (!projection.Accepted)
                return Results.Conflict(new { accepted = false, error = "stale decision-job claim" });
            if (projection.Admission?.LedgerId is { } selectionId && projection.Result is { } result
                && result.ProviderCause() is var cause
                && (result.Success || result.TransportFailure || result.Tokens.Total > 0
                    || ProviderOutagePolicy.IsOutage(cause)))
            {
                try { selection.RecordExecution(selectionId, result.Provider, cause); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    SilentCatch.Warn(exception, "Decision job execution receipt write failed");
                }
            }
            var receipt = job is null ? null : store.ReceiptForOccurrence(job.OccurrenceId);
            if (receipt is not null)
                foreach (var call in projection.NewLateCalls)
                    await bus.EmitDecisionLateCallAsync(receipt, call, ct);
            return Results.Ok(new { accepted = true });
        })
            .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Continue);

        var studio = app.MapGroup("/api/orchestration/decision-receipts");
        app.MapGet("/api/orchestration/review-inputs/{runId}", (HttpContext context,
            string runId, MonolithOrchestrationStore orchestration, ProjectRegistry projects) =>
        {
            var occurrence = orchestration.GetOccurrence(runId);
            return occurrence is { Run.CurrentStage: OrchestrationStage.ReviewInputDecision }
                && AllowsProject(context, occurrence.Run.ProjectId, projects)
                ? Wire(occurrence.Run) : Results.NotFound();
        });
        studio.MapGet("", (HttpContext context, string? taskId, string? projectId, string? hostId,
            string? workspaceId, int? limit,
            OrchestratorDecisionStore store, ProjectRegistry projects) =>
            Wire(store.ListReceipts(string.IsNullOrWhiteSpace(taskId) ? null : taskId, limit ?? 20,
                string.IsNullOrWhiteSpace(projectId) ? null : projectId,
                project => AllowsProject(context, project, projects), hostId, workspaceId)));
        studio.MapGet("/spend", (HttpContext context, string? taskId, string? projectId, string? hostId,
            string? workspaceId,
            OrchestratorDecisionStore store, ProjectRegistry projects) =>
            Wire(store.SpendSummary(string.IsNullOrWhiteSpace(taskId) ? null : taskId,
                string.IsNullOrWhiteSpace(projectId) ? null : projectId,
                project => AllowsProject(context, project, projects), hostId, workspaceId)));
        studio.MapGet("/{receiptId}", (HttpContext context, string receiptId,
            OrchestratorDecisionStore store, ProjectRegistry projects) =>
            AuthorizedReceipt(context, receiptId, store, projects) is { } receipt
                ? Wire(receipt) : Results.NotFound());
        studio.MapGet("/{receiptId}/operator-intent", (HttpContext context, string receiptId,
            OrchestratorDecisionStore store, ProjectRegistry projects) =>
            AuthorizedReceipt(context, receiptId, store, projects) is null ? Results.NotFound()
                : store.GetOperatorIntent(receiptId) is { } intent ? Wire(intent) : Results.NotFound());
        studio.MapPost("/{receiptId}/operator-intent", async (HttpContext context, string receiptId,
            DecisionOperatorIntentRequest request, OrchestratorDecisionStore store,
            ProjectRegistry projects, TaskScannerService scanner, TaskRunnerService runner,
            RunLeaseService leases, RemoteRunStopRequestStore stops,
            TaskTransitionService transitions, ProjectSettingsService settings,
            V1ReviewExecutorRegistry runners, OrchestratorDefaultsProvider defaults,
            CancellationToken ct) =>
            await ApplyOperatorIntentAsync(context, receiptId, request, store, projects, scanner,
                runner, leases, stops, transitions, settings, runners, defaults, ct))
            .WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Continue);
        studio.MapGet("/{receiptId}/outcome", (HttpContext context, string receiptId,
            OrchestratorDecisionStore store, MonolithOrchestrationStore orchestration,
            ProjectRegistry projects) =>
        {
            if (AuthorizedReceipt(context, receiptId, store, projects) is not { } receipt)
                return Results.NotFound();
            var occurrence = orchestration.GetOccurrence(receipt.OccurrenceId);
            var later = receipt.Scope.TaskId is { } taskId
                ? store.ReceiptsForTask(taskId).Where(item => item.Scope.ProjectId == receipt.Scope.ProjectId
                        && item.EndedAt > receipt.EndedAt)
                    .Select(store.Summary).ToArray()
                : [];
            return Wire(new
            {
                receipt.ReceiptId,
                receipt.OccurrenceId,
                occurrenceStatus = occurrence?.Run.Status,
                appliedAction = occurrence?.MonolithReceipt?.Action,
                appliedReason = occurrence?.MonolithReceipt?.Reason,
                engineAction = occurrence?.EngineReceipt?.Action,
                operatorIntent = store.GetOperatorIntent(receipt.ReceiptId),
                spend = store.Summary(receipt),
                lateCalls = store.LateCalls(receipt.OccurrenceId),
                laterDecisions = later,
            });
        });
    }

    private static IResult Wire(object value) => Results.Json(value, WireJson);

    internal static IResult ProxyProfileConflict()
        => Results.Json(new ApiError(ProxyProfileRefusal,
            "The standalone Task Server owns workspaces in this profile; Studio cannot resolve rule or host-occurrence workspace ids."),
            WireJson, statusCode: StatusCodes.Status409Conflict);

    /// <summary>Boundary validation of a card-free occurrence; null admits it.</summary>
    internal static string? HostOccurrenceRefusal(HostDecisionOccurrenceRequestV1 request, DateTime now)
    {
        if (string.IsNullOrWhiteSpace(request.OccurrenceId) || request.OccurrenceId.Length > 160
            || string.IsNullOrWhiteSpace(request.HostId) || request.HostId.Length > 128)
            return "Host occurrence needs a bounded occurrence id and host id.";
        if (!DecisionRuleTriggers.IsHost(request.TriggerKind) || request.Profile != request.TriggerKind)
            return $"Host occurrence trigger must be one of: {string.Join(", ", DecisionRuleTriggers.Host)}.";
        if (request.Cadence is not ("scheduled" or "event"))
            return "Host occurrence cadence must be scheduled or event.";
        if (request.ObservedAt.Kind != DateTimeKind.Utc
            || (request.ObservedAt - now).Duration() > MaxHostObservationSkew)
            return $"Host occurrence observedAt must be UTC and within {MaxHostObservationSkew.TotalMinutes:0} minutes of now.";
        if (request.Facts is null || request.Alternatives is null || request.Omissions is null
            || request.Facts.Count > DecisionGroundsPolicy.MaxFacts
            || request.Alternatives.Count > DecisionGroundsPolicy.MaxAlternatives)
            return "Host occurrence needs bounded facts, alternatives and omissions.";
        var known = DecisionRuleTriggers.KnownFacts(request.TriggerKind);
        if (request.Facts.Any(fact => fact is null || fact.Source is null
                || !known.Contains(fact.Id, StringComparer.Ordinal)
                || string.IsNullOrWhiteSpace(fact.Source.Ref)
                || fact.Source.Ref.Length > 256
                || fact.Source.Ref.Contains("raw-session", StringComparison.OrdinalIgnoreCase)
                || fact.Source.Ref.StartsWith("file:", StringComparison.OrdinalIgnoreCase)
                || fact.Source.Ref.StartsWith('/')))
            return $"Host occurrence facts must come from the {request.TriggerKind} vocabulary with bounded source references.";
        return request.Alternatives.Any(candidate => candidate is null
                || !DecisionActionKinds.All.Contains(candidate.Action))
            ? "Host occurrence candidates must come from the shared action union." : null;
    }

    private static async Task<IResult> ApplyOperatorIntentAsync(HttpContext context, string receiptId,
        DecisionOperatorIntentRequest request, OrchestratorDecisionStore store, ProjectRegistry projects,
        TaskScannerService scanner, TaskRunnerService runner, RunLeaseService leases,
        RemoteRunStopRequestStore stops, TaskTransitionService transitions,
        ProjectSettingsService settings, V1ReviewExecutorRegistry runners,
        OrchestratorDefaultsProvider defaults, CancellationToken ct)
    {
        var receipt = AuthorizedReceipt(context, receiptId, store, projects);
        if (receipt is null) return Results.NotFound();
        if (receipt.Scope.ProjectId is { } receiptProject
            && !ProjectAccessAuthorization.AllowsTasks(context, [receiptProject],
                IamPermissions.ProjectRunsOperate, projects))
            return Results.NotFound();
        // AGT-3147: a pending remote decision Stop can be lost on lease release
        // or takeover. Keep the action unavailable until every attempt exit
        // applies the card hold before another claim can begin.
        if (request.Action == "stop")
            return Results.Conflict(new ApiError("stop-not-available",
                "Stop is temporarily unavailable for decision receipts."));
        var activeRunner = receipt.Scope.TaskId is { } taskKey
            ? leases.Peek(taskKey).Lease?.RunnerId : null;
        var location = receipt.Scope.ProjectId is { } projectId
            ? ProjectExecutionPolicy.ResolveExecutionLocation(settings.Get(projectId))
            : ExecutionLocations.Local;
        var classCapability = ExecutionLocations.RequiredClassCapability(location);
        var classTimeouts = activeRunner is null && classCapability is not null
            ? runners.GetCodingRunTimeoutSecondsForClass(classCapability) : [];
        var runnerTimeoutSeconds = activeRunner is not null
            ? runners.GetCodingRunTimeoutSeconds(activeRunner)
            : classCapability is not null
                ? classTimeouts.Count == 0 ? null
                    : request.Action == "raise" ? classTimeouts.Max() : classTimeouts.Min()
                : runners.GetCodingRunTimeoutSeconds(location);
        if (request.Action is "raise" or "cut" && runnerTimeoutSeconds is null
            && (activeRunner is not null || location != ExecutionLocations.Local)
            && (receipt.Scope.TaskId is not { } cardId
                || store.AppliedRunLimitSeconds(cardId, receipt.Scope.ProjectId) is null))
            return Results.Conflict(new ApiError("runner-timeout-unavailable",
                "The coding runner must report its run timeout before this limit can be applied."));
        var configuredEmergency = receipt.Scope.ProjectId is { } project
            ? defaults.ResolveCodingEmergencyLimit(project)
            : (CodingEmergencyLimit.DefaultSeconds, "platform");
        var defaultRunLimitSeconds = configuredEmergency.Item1;
        DecisionOperatorIntentV1 intent;
        try
        {
            var actor = context.Items[AccessSecurityMiddleware.HumanPrincipalItem] is HumanPrincipal human
                ? human.User.Username : context.User.Identity?.Name ?? "Human Operator";
            intent = store.PutOperatorIntent(receiptId, request, actor, defaultRunLimitSeconds);
            if (intent.AppliedAt is not null) return Wire(intent);
            if (intent.Action is "raise" or "cut")
                return Wire(store.ApplyRunLimit(receiptId, defaultRunLimitSeconds));
        }
        catch (ArgumentException ex) { return Results.BadRequest(new ApiError("invalid-request", ex.Message)); }
        catch (InvalidOperationException ex) { return Results.Conflict(new ApiError("invalid-state", ex.Message)); }

        var task = scanner.ScanAllJobs().FirstOrDefault(item => item.Id == intent.TaskId
            && item.ProjectName == receipt.Scope.ProjectId);
        if (task is null) return Results.Conflict(new ApiError("card-missing", "The card is no longer available."));
        var authorityKey = TaskIdentity.AuthorityKey(task);
        await LeaseEndpoints.ClaimGate.WaitAsync(ct);
        try
        {
            var lease = leases.Peek(authorityKey).Lease;
            if (lease is { AttemptId: not null })
            {
                try
                {
                    var stop = stops.Record(authorityKey, RemoteRunStopReasons.DecisionStop, lease.AttemptId,
                        intent.Actor, lease.FencingToken,
                        $"decision-stop:{receiptId}:fence:{lease.FencingToken}", lease.RunnerId);
                    stop = stops.ReconcileWithLease(stop, leases.Peek(authorityKey));
                    if (stop.TerminalReason == "superseded")
                        return Results.Conflict(new ApiError("stop-superseded",
                            "The run changed before the stop request reached its owner. Retry to stop the current run."));
                    if (stop.TerminalAtUtc is null)
                        return Wire(store.SetOperatorOutcome(receiptId, "recorded, not applied:stop-requested"));
                }
                catch (InvalidOperationException ex)
                {
                    return Results.Conflict(new ApiError("stop-conflict", ex.Message));
                }
            }
            runner.StopJob(task.Id, task.WatchPath);
            var move = await transitions.MoveAsync(task.Id, TaskStates.Escalated, task.WatchPath, ct,
                cause: TimelineActors.Human(intent.Actor), reason: intent.Reason,
                suppressProductExecution: true, transitionCause: LaneChangeCauses.RunnerRequeue,
                transitionDetail: "decision-stop");
            if (move.Status != MoveJobStatus.Success)
                return Results.Conflict(new ApiError("stop-hold-refused", move.Message ?? move.Status.ToString()));
            return Wire(store.SetOperatorOutcome(receiptId, "applied:stopped-and-held"));
        }
        finally
        {
            LeaseEndpoints.ClaimGate.Release();
        }
    }

    private static OrchestratorDecisionReceiptV1? AuthorizedReceipt(HttpContext context, string receiptId,
        OrchestratorDecisionStore store, ProjectRegistry projects)
    {
        var receipt = store.GetReceipt(receiptId);
        return receipt is not null && AllowsProject(context, receipt.Scope.ProjectId, projects) ? receipt : null;
    }

    internal static bool AllowsProject(HttpContext context, string? projectId, ProjectRegistry projects)
        => context.Items[AccessSecurityMiddleware.HumanPrincipalItem] is not HumanPrincipal human
            || ProjectAccessAuthorization.Allows(human.User, projectId, projects);

    private static OrchestratorDecisionJobClaimResponse ClaimDecisionJob(OrchestratorDecisionJobClaimRequest request,
        OrchestratorDecisionStore store, V1ReviewExecutorRegistry hosts, HostQuotaCoordinator hostQuota,
        QuotaService quota, IModelSelectionService selection, IConfiguration configuration, TimeProvider time)
    {
        var instance = request.CapabilityInstanceId;
        if (string.IsNullOrWhiteSpace(instance) || hosts.InstanceIdOf(request.RunnerId) != instance)
            return new(DecisionJobClaimStatuses.Empty);

        var now = time.GetUtcNow().UtcDateTime;
        var host = hosts.ListCapabilitySnapshots().FirstOrDefault(item =>
            item.RunnerId == request.RunnerId && item.InstanceId == instance);
        if (host is null) return new(DecisionJobClaimStatuses.Empty);
        var local = SecurityProfiles.IsLocal(configuration);
        var readings = local ? hostQuota.Readings() : [];
        var ttl = TimeSpan.FromSeconds(configuration.GetValue("Quota:TtlSeconds", HostQuotaCoordinator.DefaultTtlSeconds));
        var codex = AccountSnapshot("codex");
        var claude = AccountSnapshot("claude");
        var hardPin = string.Equals(configuration["Orchestration:DecisionModel:PinMode"], "hard",
            StringComparison.OrdinalIgnoreCase);

        return store.Claim(request, job =>
        {
            if (job.Attempt == 2 && hardPin) return null;
            var decision = selection.Select(new ModelSelectionCall(new SelectionRequest
            {
                Consumer = SelectionConsumers.OneShot("orchestrator-decision"),
                WorkClass = SelectionWorkClasses.Decision,
                Project = job.ProjectId,
                TaskKey = job.TaskId,
                AttemptId = job.JobId,
                IsExplicitPin = true,
                Pins = new(job.Cli, job.Model, job.ThinkingLevel,
                    hardPin || job.Attempt == 2 ? SelectionPinMode.Hard : SelectionPinMode.Preference),
                Host = new(host.HostId),
            }, "orchestrator-decision-claim", HostAccepts: Accepts,
                DecisionKey: $"{job.JobId}:{instance}:{job.ClaimedAt:O}",
                SnapshotOverride: cli => cli == "codex" ? codex : cli == "claude" ? claude : null));
            var result = decision.Result;
            return result.ShouldLaunch ? new(result.Route, result.Outcome, decision.PinMode,
                result.Rule, result.Reason, result.LedgerId) : null;
        });

        bool Accepts(string cli, string? model)
        {
            if (string.IsNullOrWhiteSpace(model) || request.AccountFor(cli)?.Generation is not { Length: > 0 } generation)
                return false;
            var auth = host.Capabilities.FirstOrDefault(item => item.Key == CapabilityProtocol.ProviderAuthentication(cli));
            return auth is not null && auth.CredentialGeneration == generation
                && !((auth.HealthOutcome ?? auth.Signal) == "quota_exhausted"
                    && (auth.LimitedUntil is null || auth.LimitedUntil > now))
                && host.Capabilities.Any(item => item.Key == CapabilityProtocol.ModelAcceptance(cli, model)
                    && item.IsFresh && item.CredentialGeneration == generation)
                && hosts.HoldsQuotaCapability(request.RunnerId, instance, cli, healthyOnly: true)
                && hosts.ModelAdmission(request.RunnerId, instance, cli, model) == ModelAcceptanceAdmission.Accepted;
        }

        QuotaSnapshot AccountSnapshot(string cli)
        {
            if (request.AccountFor(cli) is { IsAlias: false, Digest: { } key, Generation.Length: > 0 }
                && HostQuotaCoordinator.Valid(cli, key) && key != ProviderAccountDigest.Create(cli, null))
            {
                if (!local && quota.GetRoutingEvidence(cli).Accounts.FirstOrDefault(item =>
                        item.SubscriptionKey == key && item.Windows.Any(window => window.UsedPct is not null)) is { } current)
                    return current;
                if (local && readings.FirstOrDefault(item => item.Provider == cli && item.SubscriptionKey == key
                        && HostQuotaCoordinator.IsFreshForAdmission(item.ObservedAt, item.Error, now,
                            HostQuotaCoordinator.AdmissionTtl(item.Windows.Select(window => window.UsedPct), ttl))
                        && item.Windows.Any(window => window.UsedPct is not null)) is { } reading)
                    return new QuotaSnapshot
                    {
                        CliType = cli, SubscriptionKey = key, FetchedAt = reading.ObservedAt,
                        Windows = reading.Windows.Select(window => new QuotaWindow
                        {
                            Label = window.Label, UsedPct = window.UsedPct, ResetAt = window.ResetAt,
                        }).ToList(),
                    };
            }
            // A null snapshot would let the planner treat quota as uncapped.
            return new QuotaSnapshot { CliType = cli, Error = "No fresh quota for the claiming host's subscription." };
        }
    }

    private static bool RunnerMatches(HttpContext context, string runnerId)
        => context.Items[AccessSecurityMiddleware.RunnerPrincipalItem] is not RunnerPrincipal principal
            || string.Equals(principal.RunnerId, runnerId, StringComparison.Ordinal);
}
