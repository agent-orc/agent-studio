using AgentStudio.OrchestrationDecisions;
using AgentStudio.Cli;
using AgentStudio.Pipeline;
using AgentStudio.Runner;
using AgentStudio.TaskServer.Contracts.GitHubApp;
using System.Text;
using CodexRoutingPolicy = AgentStudio.TaskServer.Contracts.CodexRoutingPolicy;
using CapabilityProtocol = AgentStudio.TaskServer.Contracts.CapabilityProtocol;
using ClaudeCliRelease = AgentStudio.TaskServer.Contracts.ClaudeCliRelease;
using InstalledCliVersionPolicy = AgentStudio.TaskServer.Contracts.InstalledCliVersionPolicy;
using ModelProviderAuthentication = AgentStudio.TaskServer.Contracts.ModelProviderAuthentication;
using ProjectDefinitionIssueText = AgentStudio.TaskServer.Contracts.ProjectDefinitionIssueText;
using SelectionRoute = AgentStudio.TaskServer.Contracts.SelectionRoute;

namespace AgentStudio.RunnerProtocol;

/// <summary>
/// The fenced Runner ↔ Server run-lease API under <c>/api/runner/lease</c>
/// (parallel-task-execution.md §8.2C; ADR-0060). The server is the single lease
/// authority: <c>acquire</c> mints a lease id + a monotonic fencing token per
/// task, <c>renew</c>/<c>release</c> must present the current token, and a stale
/// token — presented after a TTL takeover raised the fence — is rejected. That
/// rejection is the split-brain guard.
///
/// <para>
/// The endpoints are thin glue over the unit-tested lease authority
/// (<see cref="RunLeaseService"/>): they validate the task exists, stamp the
/// caller's <see cref="RunnerIdentity"/> onto a partial acquire request, and
/// return the service's <see cref="RunLeaseResponse"/> verbatim. This is the
/// productive successor to the disk-backed <c>.pickup-lock.json</c> lease
/// (ADR-0044, <see cref="PickupLockFile"/>), which stays the same-machine pickup
/// guard until the runner split (ADR-0059) cuts over.
/// </para>
/// </summary>
public static partial class LeaseEndpoints
{
    internal static readonly SemaphoreSlim ClaimGate = new(1, 1);

    // ClaimGate is one gate for every card of every project in the process.
    // A per-card admission mark lets a card-scoped writer, such as draft
    // deletion, order itself against the admission of this card only.
    private static readonly object CardAdmissionLock = new();
    private static readonly Dictionary<string, string> CardAdmissionHolders = new(StringComparer.Ordinal);

    /// <summary>
    /// Marks the card as being admitted (or deleted) by <paramref name="holder"/>
    /// without waiting. Returns null and the current holder when another writer
    /// already holds the mark for this card. Dispose the result to release it.
    /// </summary>
    /// <summary>Escalation reason of a <c>card-definition-invalid</c> release: the runner's issue text plus the recovery.</summary>
    internal static string CardDefinitionInvalidReason(string? detail)
        => $"{ProjectDefinitionIssueText.CardDefinitionInvalid}: "
           + (string.IsNullOrWhiteSpace(detail) ? ProjectDefinitionIssueText.InvalidPrefix + "." : detail.Trim().TrimEnd('.') + ".")
           + " " + ProjectDefinitionIssueText.CardDefinitionRecovery;

    internal static IDisposable? TryEnterCardAdmission(TaskInfo card, string holder, out string? currentHolder)
    {
        var keys = CardAdmissionKeys(card);
        lock (CardAdmissionLock)
        {
            foreach (var key in keys)
            {
                if (CardAdmissionHolders.TryGetValue(key, out var held))
                {
                    currentHolder = held;
                    return null;
                }
            }
            foreach (var key in keys) CardAdmissionHolders[key] = holder;
        }
        currentHolder = null;
        return new CardAdmissionMark(keys);
    }

    private static string[] CardAdmissionKeys(TaskInfo card)
    {
        // Card ids and keys repeat across projects; scope them by watch path.
        var scope = AgentStudio.Shared.WatchPathComparison.Normalize(card.WatchPath);
        return new[] { card.Id, card.Key, card.TaskKey }
            .Where(key => !string.IsNullOrWhiteSpace(key))
            .Select(key => scope + "|" + key!.Trim().ToUpperInvariant())
            .Distinct(StringComparer.Ordinal)
            .ToArray();
    }

    private sealed class CardAdmissionMark(string[] keys) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            lock (CardAdmissionLock)
                foreach (var key in keys) CardAdmissionHolders.Remove(key);
        }
    }
    private static readonly AgentStudio.RunnerProtocol.RemoteRequeueLogLimiter DeferredLeaseLogs = new();

    /// <summary>Refusal code of a claim whose runner is too old to enforce the web access of the card.</summary>
    internal const string RunnerVersionOutdatedCode = "runner-version-outdated";

    /// <summary>
    /// AGT-5655: a runner that does not report <see cref="RunnerClaimRequest.EnforcesWebAccess"/> starts a
    /// research card with web access with tools that change files. Null when the card may be offered.
    /// </summary>
    internal static string? WebAccessRunnerRefusal(TaskInfo task, RunnerClaimRequest req, StableReleaseIdentity release)
        => req.EnforcesWebAccess || AgentStudio.TaskServer.Contracts.RunWebAccess.Decide(
            null, task.Mode, task.AllowWebAccess) != AgentStudio.TaskServer.Contracts.RunWebAccess.ReadOnly
            ? null
            : $"Runner {req.RunnerName} is too old for a research card with web access: it cannot keep the run read-only. "
              + $"Update the runner to version {release.Version}"
              + (release.Commit is { } commit ? $" (commit {HostReleaseDriftPolicy.Short(commit)})." : ".");

    private static bool NeedsCodexResultsWrite(string? cliType, TaskInfo task)
        => cliType == CliTypes.Codex && AgentStudio.TaskServer.Contracts.RunWebAccess.Decide(
            cliType, task.Mode, task.AllowWebAccess) == AgentStudio.TaskServer.Contracts.RunWebAccess.ReadOnly;

    internal static RunnerClaimResponse DiskFullClaim(string host) => new(
        RunnerClaimStatus.Empty,
        Message: $"Infrastructure disk full on {host}; claims are paused for recovery.",
        AdmissionReason: "infrastructure:disk-full");

    private static void RecordModelHealthEvent(ModelSelectionLedger ledger, TimelineLog timeline,
        TaskInfo task, string runnerId, string? attemptId, string kind, string rule,
        string provider, string model, string reason, DateTime? expiresAt = null)
    {
        var entry = new ModelSelectionEvent
        {
            Kind = kind, Consumer = "coding", Host = runnerId, Project = task.ProjectName,
            TaskKey = task.TaskKey, AttemptId = attemptId,
            From = new ModelSelectionRoute(provider, model, task.ThinkingLevel),
            To = new ModelSelectionRoute(provider, model, task.ThinkingLevel),
            Rule = rule, Reason = reason,
            ReturnToPrimaryAt = expiresAt is { } deadline ? new DateTimeOffset(deadline, TimeSpan.Zero) : null,
        };
        ledger.Append(entry);
        timeline.Append(task.FolderPath, $"model.{kind}", TimelineActors.System,
            $"{reason} Selection event {entry.Id}.", runId: attemptId,
            details: new Dictionary<string, string> { ["selectionEventId"] = entry.Id });
    }

    private static IReadOnlyList<AgentStudio.TaskServer.Contracts.ProviderModelFallback> RejectionCandidates(
        ModelRoutingPolicyRegistry routing, IModelEquivalenceCatalog catalogue,
        string? cli, string? model, string? thinking, bool unauthorized, bool includeSibling,
        bool continuation = false)
    {
        var provider = CliTypes.Normalize(cli);
        var sibling = includeSibling ? routing.ProviderRejectionFallback(provider, model) : null;
        var equivalent = catalogue.TryGetRoute(provider, model, thinking,
            provider == CliTypes.Codex ? CliTypes.Claude : CliTypes.Codex);
        AgentStudio.TaskServer.Contracts.ProviderModelFallback? policyEquivalent = null;
        if (provider == CliTypes.Codex
            && (model == ModelIds.Gpt56Sol || CodexRoutingPolicy.IsSupersededSolPreference(model)
                || CodexRoutingPolicy.IsGpt62(model))
            && thinking is "high" or "xhigh" or "max" or "ultra"
            && routing.Policy.Tiers.FirstOrDefault(tier => tier.Id == "sol-high")
                ?.VendorOverrides.GetValueOrDefault("anthropic") is { } highEquivalent)
            policyEquivalent = new(model!, highEquivalent.Model,
                continuation ? "The declared same-tier Opus route after Sol capacity."
                    : unauthorized ? "provider-unauthorized-policy-equivalent" : "model-capacity-policy-equivalent",
                CliTypes.Claude, highEquivalent.ThinkingLevel);
        return AgentStudio.TaskServer.Contracts.ProviderRejectionFallbackRoutes.Candidates(
            provider, unauthorized,
            sibling is null ? null : new(model!, sibling.ToModel,
                continuation ? sibling.Reason : "model-capacity-sibling", provider,
                CodexRoutingPolicy.IsGpt62(sibling.ToModel) ? CodexRoutingPolicy.ResolveThinkingLevel(thinking) : thinking),
            equivalent is null ? null : new(model!, equivalent.ToModel,
                continuation ? "The catalogue equivalent after a provider model refusal."
                    : unauthorized ? "provider-unauthorized-equivalent" : "model-capacity-equivalent",
                equivalent.ToCliType, equivalent.ToThinkingLevel),
            policyEquivalent);
    }

    public static void MapLeaseEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/runner/lease");

        group.MapPost("/{attemptId}/revoked-reference", (
            string attemptId, AgentStudio.TaskServer.Contracts.RevokedRunReferenceRequest req,
            HttpContext context, AttemptAuthorityService authority, ITaskScanner scanner,
            TimelineLog timeline) =>
        {
            if (!RunnerMatches(context, req.RunnerId)) return Results.Unauthorized();
            var run = authority.GetRun(attemptId);
            if (run is null) return Results.NotFound();
            if (run.State != AttemptLifecycleState.Superseded
                || run.TerminalOutcome != "operator-revoked"
                || run.Lease?.ExecutorId != req.RunnerId
                || run.Lease?.LeaseInstanceId != req.InstanceId
                || run.Lease?.LeaseId != req.LeaseId
                || run.Lease?.Fence != req.Fence)
                return Results.Conflict(new { error = "Run is not an operator-revoked attempt held by this runner." });
            if (string.IsNullOrWhiteSpace(req.Branch)
                || string.IsNullOrWhiteSpace(req.CommitSha)
                || !req.Branch.StartsWith("agent-studio/quarantine/", StringComparison.Ordinal)
                || req.CommitSha.Length is not (40 or 64)
                || !req.CommitSha.All(Uri.IsHexDigit)
                || !req.Branch.EndsWith("/" + req.CommitSha, StringComparison.OrdinalIgnoreCase))
                return Results.BadRequest(new { error = "A generation-scoped quarantine ref and commit SHA are required." });
            var task = FindTask(scanner, run.TaskKey);
            if (task is null) return Results.NotFound();
            timeline.Append(task.FolderPath, TimelineEventKinds.RunAttemptRevoked,
                TimelineActors.System,
                $"Revoked run {attemptId} retained its work at {req.Branch} ({req.CommitSha}).",
                attemptId,
                details: new Dictionary<string, string>
                {
                    ["quarantineRef"] = req.Branch,
                    ["commitSha"] = req.CommitSha,
                });
            return Results.Ok(new { status = "recorded" });
        }).WithPublicDemoExecutionDenied(ExecutionAdmissionPath.PostStep);

        group.MapPost("/acquire", async (
            RunLeaseAcquireRequest req,
            HttpContext context,
            ITaskScanner scanner,
            ProjectSettingsService settings,
            AgentStudio.Registry.ProjectRegistry projects,
            RunLeaseService leases,
            AgentStudio.Review.V1ReviewExecutorRegistry capabilityRegistry,
            RemoteRunStopRequestStore stops,
            RunnerIdentity identity,
            RunnerSignInRegistry signIns,
            CancellationToken ct) =>
        {
            if (!RunnerMatches(context, req.RunnerId, req.RunnerName)) return Results.Unauthorized();
            await ClaimGate.WaitAsync(ct);
            try
            {
                var task = FindTask(scanner, req.TaskKey);
                if (task is null)
                    return Results.NotFound(new RunLeaseResponse("TaskNotFound", false, null, $"No task '{req.TaskKey}'."));
                // Draft deletion holds this card's mark while it removes the
                // folder; the folder check covers a deletion that just finished.
                using var cardAdmission = TryEnterCardAdmission(task, "lease-acquire", out _);
                if (cardAdmission is null || !Directory.Exists(task.FolderPath))
                    return Results.NotFound(new RunLeaseResponse("TaskNotFound", false, null,
                        $"Task '{req.TaskKey}' is being deleted."));
                // AGT-5331: a direct start runs only a card the claim or an
                // operator already moved to Progress. It never moves the card.
                if (task.State != TaskStates.Progress)
                    return Results.Conflict(new RunLeaseResponse("NotInProgress", false, null,
                        $"Task '{req.TaskKey}' is in {task.State}; a direct start needs a card in {TaskStates.Progress}."));
                // One card holds one run under one name, whichever name the caller used.
                var leaseKey = TaskIdentity.AuthorityKey(task);
                if (context.Items[AccessSecurityMiddleware.RunnerPrincipalItem] is RunnerPrincipal principal)
                {
                    var settingsProject = settings.Get(task.ProjectName);
                    if (!ProjectExecutionPolicy.IsAssignedRemote(
                            settingsProject, principal.RunnerId, principal.RunnerName))
                        return Results.Json(new RunLeaseResponse(
                            "ProjectDenied", false, null,
                            "The Runner is not assigned to this project's execution location."), statusCode: StatusCodes.Status403Forbidden);
                }
                var taskProjectSettings = settings.Get(task.ProjectName);
                var classCapability = ExecutionLocations.RequiredClassCapability(
                    ProjectExecutionPolicy.ResolveExecutionLocation(taskProjectSettings));
                if (classCapability is not null
                    && !capabilityRegistry.EvaluateCodingAdmission(
                        req.RunnerId, req.LeaseInstanceId,
                        [CapabilityProtocol.CodingExecutor, classCapability]).Eligible)
                    return Results.Json(new RunLeaseResponse(
                        "ProjectDenied", false, null,
                        $"Runner lacks a fresh {classCapability} capability for this project."),
                        statusCode: StatusCodes.Status403Forbidden);
                var projectSlot = ProjectExecutionPolicy.EvaluateProjectSlot(
                    ProjectExecutionPolicy.ProjectOccupancy(scanner.ScanAllJobs(), excludingTaskId: task.Id),
                    task.ProjectName,
                    taskProjectSettings);
                if (!projectSlot.HasSlot)
                    return Results.Conflict(new RunLeaseResponse(
                        "ProjectCapacityFull", false, null, projectSlot.Detail));
                var project = projects.FindByStorageLocation(task.WatchPath)
                              ?? projects.FindByIdOrDisplayName(task.ProjectName);
                var repository = RemoteProjectRepositoryResolver.Resolve(
                    project,
                    settings.Get(task.ProjectName).IntegrationBranch);
                var clientId = context.Items["ClientId"] as string
                               ?? context.Request.Headers["X-Client-Id"].ToString();
                var canonical = StampIdentity(req, identity) with
                {
                    TaskKey = leaseKey,
                    RepositoryId = repository?.RepositoryId
                                   ?? (string.IsNullOrWhiteSpace(project?.Id) ? task.ProjectName : project.Id),
                    ClientId = string.IsNullOrWhiteSpace(clientId) ? null : clientId,
                    // Acceptance refuses a delivery whose run names no brief version.
                    BriefVersion = BriefVersionStore.ReadOrCreate(task.FolderPath),
                };
                var acquired = leases.GuardClaim(task,
                    repository?.DefaultBranch ?? taskProjectSettings.IntegrationBranch,
                    () => leases.TryAcquire(canonical, null,
                        signIns.Use(req.RunnerId, ReadPersistedQuotaPlan(task, task.PendingIntent, null)?.CliType ?? task.CliType)));
                if (acquired.Granted && acquired.Lease is { } acquiredLease)
                    stops.RetireSuperseded(
                        leaseKey, acquiredLease.AttemptId, acquiredLease.FencingToken);
                return Results.Ok(acquired);
            }
            finally
            {
                ClaimGate.Release();
            }
        }).WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Claim);

        // The renewal is also the only channel that reaches a remote worker, so
        // an operator stop recorded for this card rides back on it (AGT-2870).
        // The lease itself is still granted: the runner ends its own attempt and
        // hands the outcome back rather than being fenced out mid-run.
        group.MapPost("/renew", async (
            RunLeaseHeartbeatRequest req,
            HttpContext context,
            RunLeaseService leases,
            RemoteRunStopRequestStore stops,
            TaskScannerService scanner,
            TaskMutationService mutations,
            TaskSessionLog sessions,
            HostPreparationPauses hostPauses,
            CancellationToken ct) =>
        {
            if (!RunnerMatches(context, req.RunnerId)) return Results.Unauthorized();
            if (!CanonicalLeaseWritePresent(req.AttemptId, req.AuthorityEpoch, req.IdempotencyKey))
                return Results.Conflict(new RunLeaseResponse(
                    "Invalid", false, null,
                    "AttemptId, AuthorityEpoch, and IdempotencyKey are required for lease renewal."));
            if (req.Finalizing) await ClaimGate.WaitAsync(ct);
            try
            {
                string? promptRejection = null;
                string? ConfirmWorkerStart()
                {
                    var task = FindTask(scanner, req.TaskKey);
                    if (task is null)
                        return "The claimed task no longer exists.";
                    var stashed = mutations.ReadStashedPendingIntent(task.FolderPath);
                    if (stashed is not null
                        && !string.Equals(
                            AgentStudio.TaskServer.Contracts.FollowUpPromptDigest.Compute(stashed.Prompt),
                            req.StartedPromptSha256,
                            StringComparison.OrdinalIgnoreCase))
                        return "The worker-start prompt hash does not match the stashed follow-up.";
                    if (!sessions.ConfirmRunStartedWithPrompt(
                            task.Id,
                            req.AttemptId!,
                            req.StartedPromptSha256,
                            allowInitialConfirmation: stashed is not null,
                            task.WatchPath))
                        return "The worker-start prompt hash does not match the claimed run.";
                    var acknowledged = stashed is null
                        ? PendingIntentAcknowledgeResult.AlreadyResolved
                        : mutations.AcknowledgeStashedPendingIntent(
                            task.FolderPath,
                            req.StartedPromptSha256,
                            req.AttemptId!,
                            source: "remote-worker-start-heartbeat");
                    if (acknowledged is not PendingIntentAcknowledgeResult.Consumed
                        and not PendingIntentAcknowledgeResult.AlreadyResolved)
                        return $"The worker-start follow-up acknowledgement failed: {acknowledged}.";
                    return null;
                }
                var renewed = leases.Renew(req, string.IsNullOrWhiteSpace(req.StartedPromptSha256)
                    ? null
                    : () => promptRejection = ConfirmWorkerStart());
                if (promptRejection is not null)
                    return Results.Conflict(new RunLeaseResponse(
                        "PromptMismatch", false, renewed.Lease, promptRejection));
                if (!renewed.Granted) return Results.Ok(renewed);
                // The runner names the base commit once, right before it starts
                // the agent: the environment of this attempt is prepared.
                if (ReviewSubjectStore.IsValidResultSha(req.CodingBaseCommit))
                    hostPauses.RecordPrepared(CodingPreparationHolds.Host(renewed.Lease?.Hostname, req.RunnerId), req.AttemptId!);
                if (ReviewSubjectStore.IsValidResultSha(req.CodingBaseCommit)
                    && FindTask(scanner, req.TaskKey) is { } launchedTask)
                {
                    try
                    {
                        context.RequestServices.GetService<AgentStudio.DecisionRecords.StudioDecisionStore>()?.SetCodingBase(
                            AgentStudio.DecisionRecords.StudioRunIds.Coding(launchedTask.ProjectName, launchedTask.Id, req.AttemptId!),
                            req.CodingBaseCommit!);
                    }
                    catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or IOException)
                    {
                        context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("CodingInput")
                            .LogWarning(ex, "Coding base could not be stored for {TaskKey}", req.TaskKey);
                    }
                }
                var stop = stops.Observe(req.TaskKey, renewed.Lease?.AttemptId, renewed.Lease?.FencingToken ?? -1);
                return Results.Ok(stop is null
                    ? renewed
                    : renewed with
                    {
                        StopRequest = new RunStopDirectiveDto(
                            stop.TaskKey,
                            stop.Reason,
                            stop.RequestedAtUtc,
                            stop.AttemptId ?? req.AttemptId,
                            stop.RequestedBy,
                            stop.CommandId,
                            stop.FencingToken),
                    });
            }
            finally
            {
                if (req.Finalizing) ClaimGate.Release();
            }
        }).WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Continue);

        group.MapPost("/release", async (
            RunLeaseReleaseRequest req,
            HttpContext context,
            RunLeaseService leases,
            RemoteRunStopRequestStore stops,
            TaskScannerService scanner,
            TaskStateMachine states,
            TimelineLog timeline,
            TimeProvider clock,
            TaskMutationService mutations,
            TaskTransitionService transitions,
            RunTimeoutContinuationService continuations,
            HumanReviewEscalation humanReviewEscalation,
            OrchestratorLog orchestratorLog,
            ReviewInputDecisionGateway reviewInputDecisions,
            HostPreparationPauses hostPauses,
            IConfiguration configuration,
            ILoggerFactory loggerFactory,
            CancellationToken ct) =>
        {
            if (!RunnerMatches(context, req.RunnerId)) return Results.Unauthorized();
            if (!CanonicalLeaseWritePresent(req.AttemptId, req.AuthorityEpoch, req.IdempotencyKey))
                return Results.Conflict(new RunLeaseResponse(
                    "Invalid", false, null,
                    "AttemptId, AuthorityEpoch, and IdempotencyKey are required for lease release."));

            // The claim gate is held across the whole release so a lost worker's
            // continuation is prepared before any runner can claim the card it
            // returns to Ready. A typed prelaunch infrastructure release never
            // takes the lost-worker path: no agent process held the authority.
            var route = RemoteLeaseReleasePolicy.Classify(req.Outcome);
            await ClaimGate.WaitAsync(ct);
            try
            {
                var budget = new RemoteClaimFailureBudget(
                    loggerFactory.CreateLogger<RemoteClaimFailureBudget>(),
                    configuration.GetValue("Runner:RemoteClaimFailureBudget", RemoteClaimFailureBudget.MaxAttempts));
                var clientId = context.Items["ClientId"] as string;
                var interrupted = InterruptedRunWork.From(
                    req.SalvageBranch, req.SalvageCommitSha, req.SalvageChangedFiles);
                if (interrupted is not null && leases.IsInterruptedAttempt(req))
                    await RecordInterruptedWorkAsync(req, interrupted, scanner, states, timeline, clock,
                        leases.Inspect(req.TaskKey).Lease?.Hostname, loggerFactory);
                else if (route == RemoteLeaseReleaseRoute.LostWorker && !leases.IsCompletionPending(req.TaskKey))
                    await ApplyLostWorkerContinuationAsync(
                        req, scanner, continuations, humanReviewEscalation, orchestratorLog,
                        reviewInputDecisions, loggerFactory, ct);
                if (route == RemoteLeaseReleaseRoute.PrelaunchInfrastructure
                    && req.Outcome == CodingPreparationFailure.ReleaseOutcome
                    && CodingPreparationFailure.IsPreparationFailure(req.Detail))
                {
                    var holds = new CodingPreparationHolds(timeline, clock);
                    var task = FindTask(scanner, req.TaskKey);
                    RunLeaseResponse preparedRelease;
                    if (task is { State: TaskStates.Progress })
                    {
                        using var lane = states.TryAcquireLaneMutation(task.WatchPath);
                        if (lane is null)
                            return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable,
                                title: "The card is moving. Retry the preparation failure release.");
                        task = FindTask(scanner, req.TaskKey);
                        var host = CodingPreparationHolds.Host(leases.Inspect(req.TaskKey).Lease?.Hostname, req.RunnerId);
                        preparedRelease = leases.Release(req,
                            beforeActiveRelease: () =>
                            {
                                if (task is { State: TaskStates.Progress }
                                    && !hostPauses.RecordFailure(task, host, req.RunnerId, clientId,
                                        req.AttemptId!, req.Outcome!, req.Detail))
                                    holds.Record(task, host, req.AttemptId!, req.Detail!,
                                        mutations.ReadStashedPendingIntent(task.FolderPath));
                                stops.Clear(req.TaskKey, req.AttemptId, req.FencingToken, "released");
                            });
                    }
                    else
                    {
                        preparedRelease = leases.Release(req,
                            () => stops.Clear(req.TaskKey, req.AttemptId, req.FencingToken, "released"));
                    }
                    var failedHost = CodingPreparationHolds.Host(preparedRelease.Lease?.Hostname, req.RunnerId);
                    if (preparedRelease.Outcome == "Released" && task is { State: TaskStates.Progress }
                        && (holds.Recorded(task.FolderPath, failedHost, req.AttemptId!)
                            || hostPauses.Excuses(failedHost, req.AttemptId!)))
                    {
                        var write = leases.CurrentWriteReference(req.TaskKey, $"preparation-release:{req.AttemptId}:{req.LeaseId}");
                        mutations.RollbackStashedPendingIntent(task.FolderPath);
                        var moved = await RequeueCodingPreparationFailureAsync(task, transitions, write, ct);
                        if (moved.Status is not (MoveJobStatus.Success or MoveJobStatus.SourceStateMismatch))
                            return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable,
                                title: "The repository preparation failure was recorded. Retry moving the card to Ready.",
                                detail: moved.Message);
                        await hostPauses.CarryOutAsync(transitions, budget, ct);
                    }
                    return Results.Ok(preparedRelease);
                }
                var releaseWrite = leases.CurrentWriteReference(
                    req.TaskKey, $"infrastructure-release:{req.AttemptId}:{req.LeaseId}");
                var released = leases.Release(req, () => stops.Clear(
                    req.TaskKey, req.AttemptId, req.FencingToken, "released"));
                if (string.Equals(released.Outcome, "Released", StringComparison.OrdinalIgnoreCase))
                {
                    var task = FindTask(scanner, req.TaskKey);
                    if (task is not null)
                        mutations.RollbackStashedPendingIntent(task.FolderPath);
                    // A lost worker had started an agent process, so it ends the
                    // chain of consecutive prelaunch failures, as on the Task Server.
                    if (task is not null && route == RemoteLeaseReleaseRoute.LostWorker)
                    {
                        budget.Reset(task);
                        hostPauses.RecordPrepared(CodingPreparationHolds.Host(released.Lease?.Hostname, req.RunnerId),
                            req.AttemptId!, released.Lease?.AcquiredAt);
                    }
                    if (task is not null && route == RemoteLeaseReleaseRoute.ProviderCapacityWait)
                    {
                        var returned = await ReturnWaitingCardAsync(task, req, scanner, transitions, releaseWrite,
                            loggerFactory.CreateLogger("AgentStudio.Tasks.RemoteRunnerRelease"), ct);
                        if (!returned)
                            return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable,
                                title: "The card that waited for a sign-in could not return to Ready. Retry the release.");
                    }
                    if (task is { State: TaskStates.Progress }
                        && route == RemoteLeaseReleaseRoute.ProjectDefinitionIncompatible)
                    {
                        var moved = await humanReviewEscalation.EscalateAsync(
                            task.Id, task.WatchPath, task.ProjectName, ProjectDefinitionIssueText.Incompatibility,
                            req.Detail ?? ProjectDefinitionIssueText.CompatibilityRecovery,
                            ct, releaseWrite, expectedSourceState: TaskStates.Progress);
                        if (moved.Status is not (MoveJobStatus.Success or MoveJobStatus.SourceStateMismatch))
                            return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable,
                                title: "Unable to park the incompatible project definition.", detail: moved.Message);
                    }
                    if (task is { State: TaskStates.Progress }
                        && route == RemoteLeaseReleaseRoute.CardDefinitionInvalid)
                    {
                        // AGT-4822: a card-content fault. No budget record, so
                        // the host's environment health is not charged for it.
                        var moved = await humanReviewEscalation.EscalateAsync(
                            task.Id, task.WatchPath, task.ProjectName,
                            HumanReviewEscalationCategories.CardDefinitionInvalid,
                            CardDefinitionInvalidReason(req.Detail),
                            ct, releaseWrite, expectedSourceState: TaskStates.Progress);
                        if (moved.Status is not (MoveJobStatus.Success or MoveJobStatus.SourceStateMismatch))
                            return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable,
                                title: "Unable to park the card's invalid project definition.", detail: moved.Message);
                    }
                    if (task is { State: TaskStates.Progress }
                        && route == RemoteLeaseReleaseRoute.ContinuationBaseUnavailable)
                    {
                        await humanReviewEscalation.EscalateAsync(
                            task.Id, task.WatchPath, task.ProjectName,
                            req.Outcome!,
                            $"{req.Detail} Recovery: restore the reviewed ref or refresh the review subject, then continue the card.",
                            ct, releaseWrite);
                    }
                    if (task is { State: TaskStates.Progress }
                        && route == RemoteLeaseReleaseRoute.PrelaunchInfrastructure
                        && hostPauses.RecordFailure(task, CodingPreparationHolds.Host(released.Lease?.Hostname, req.RunnerId),
                            req.RunnerId, clientId, req.AttemptId!, req.Outcome!, req.Detail))
                    {
                        var moved = await transitions.MoveAsync(
                            task.Id, TaskStates.Ready, task.WatchPath, ct,
                            cause: HostPreparationPauses.AdmissionReason,
                            authorityWrite: releaseWrite,
                            suppressProductExecution: true,
                            transitionCause: LaneChangeCauses.ClaimEnvironmentRetry,
                            transitionDetail: HostPreparationPauses.AdmissionReason);
                        if (moved.Status is not (MoveJobStatus.Success or MoveJobStatus.SourceStateMismatch))
                            return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable,
                                title: "The preparation failure was recorded. Retry moving the card to Ready.",
                                detail: moved.Message);
                        await hostPauses.CarryOutAsync(transitions, budget, ct);
                    }
                    else if (task is { State: TaskStates.Progress }
                        && route == RemoteLeaseReleaseRoute.PrelaunchInfrastructure)
                    {
                        var decision = budget.Record(task, req.Detail, req.Outcome, released.Lease?.Hostname);
                        var failure = budget.GetState(task)!;
                        var reason = $"runner-environment-broken: fingerprint={failure.Fingerprint}; " +
                                     $"attempt={decision.Attempt}/{decision.MaximumAttempts}; " +
                                     $"host={failure.Host ?? "unknown"}; error={failure.Reason}. " +
                                     "Recovery: repair the runner environment or results ownership, then move this card to Ready.";
                        if (decision.Escalate)
                        {
                            await humanReviewEscalation.EscalateAsync(
                                task.Id, task.WatchPath, task.ProjectName,
                                HumanReviewEscalationCategories.RunnerEnvironmentBroken,
                                reason, ct, releaseWrite);
                            loggerFactory.CreateLogger("AgentStudio.Tasks.RemoteRunnerRelease").LogError(
                                "runner-environment-broken task={TaskKey} fingerprint={Fingerprint} host={Host} attempts={Attempts}",
                                req.TaskKey, failure.Fingerprint, failure.Host, decision.Attempt);
                        }
                        else
                            await transitions.MoveAsync(
                                task.Id, TaskStates.Ready, task.WatchPath, ct,
                                cause: "remote-runner-infrastructure-retry",
                                authorityWrite: releaseWrite,
                                suppressProductExecution: true,
                                transitionCause: LaneChangeCauses.LeaseRecovery,
                                transitionDetail: $"{failure.Fingerprint}:{decision.Attempt}");
                    }
                }
                return Results.Ok(released);
            }
            finally
            {
                ClaimGate.Release();
            }
        }).WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Continue);

        group.MapGet("/{taskKey}", (string taskKey, RunLeaseService leases) =>
            Results.Ok(leases.Peek(taskKey)));

        // Interactive project-chat work uses the same remote pull direction as
        // card runs. Studio queues an opaque request for the project's assigned
        // runner; the host claims, renews and completes it with a claim token.
        // No central process reaches into the runner over SSH.
        // A local turn that waits for the per-context chat gate (CH-4) reports
        // its queue position through the same status the waiting component reads.
        app.MapGet("/api/runner/project-chat/status",
            (string projectName, string? contextKey, RemoteChatWorkBroker broker, OrchestratorChatTurnGate localTurns) =>
            {
                var local = localTurns.GetStatus(projectName, contextKey);
                return Results.Ok(local is { State: "queued" }
                    ? local
                    : broker.GetStatus(projectName, contextKey) ?? local);
            });
        app.MapGet("/api/runner/project-chat/usage",
            (RemoteChatWorkBroker broker) => Results.Ok(broker.GetUsage()));
        app.MapPost("/api/runner/project-chat/claim",
            (RemoteChatWorkClaimRequest req,
                HttpContext context,
                RemoteChatWorkBroker broker,
                V1ReviewExecutorRegistry capabilityRegistry,
                ILoggerFactory loggerFactory) =>
            {
                if (!RunnerMatches(context, req.RunnerId, req.RunnerName))
                    return Results.Unauthorized();
                var logger = loggerFactory.CreateLogger("AgentStudio.Tasks.RemoteProjectChatClaim");
                return Results.Ok(broker.TryClaim(req with
                {
                    CaptureUsage = context.Items[AccessSecurityMiddleware.RunnerPrincipalItem] is RunnerPrincipal,
                }, candidate =>
                {
                    if (!string.Equals(
                            candidate.Kind,
                            RemoteChatWorkKinds.Turn,
                            StringComparison.OrdinalIgnoreCase))
                    {
                        return new RemoteChatWorkClaimPreparation(true);
                    }

                    var cliType = CliTypes.Normalize(candidate.CliType);
                    var requiredCapabilities = new[]
                    {
                        CapabilityProtocol.CliExecution(cliType),
                        CapabilityProtocol.ProviderAuthentication(cliType),
                    };
                    var admission = capabilityRegistry.EvaluateCodingAdmission(
                        req.RunnerId.Trim(),
                        req.CapabilityInstanceId,
                        requiredCapabilities);
                    if (admission.Eligible)
                        return new RemoteChatWorkClaimPreparation(true);

                    logger.LogInformation(
                        "remote-project-chat-claim-skipped-capability runner={Runner} workId={WorkId} project={Project} cli={CliType} reason={Reason}",
                        req.RunnerName,
                        candidate.WorkId,
                        candidate.ProjectName,
                        cliType,
                        admission.Message);
                    return new RemoteChatWorkClaimPreparation(
                        false,
                        $"Project chat requires a healthy {cliType} CLI and provider login on this runner: {admission.Message}");
                }));
            }).WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Claim);

        app.MapPost("/api/runner/project-chat/renew",
            (RemoteChatWorkRenewRequest req, HttpContext context, RemoteChatWorkBroker broker) =>
            {
                if (!RunnerMatches(context, req.RunnerId))
                    return Results.Unauthorized();
                return broker.Renew(req) is { } renewed
                    ? Results.Ok(renewed)
                    : Results.Conflict(new { renewed = false, error = "stale project-chat claim" });
            }).WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Continue);

        app.MapPost("/api/runner/project-chat/progress",
            (RemoteChatWorkProgressRequest req, HttpContext context, RemoteChatWorkBroker broker) =>
            {
                if (!RunnerMatches(context, req.RunnerId))
                    return Results.Unauthorized();
                if (!RemoteChatWorkBroker.ValidProgress(req))
                    return Results.BadRequest(new { error = "invalid project-chat progress" });
                return broker.Progress(req)
                    ? Results.Ok(new { accepted = true })
                    : Results.Conflict(new { accepted = false, error = "stale project-chat claim" });
            }).WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Continue);

        app.MapPost("/api/runner/project-chat/complete",
            (RemoteChatWorkCompletionRequest req, HttpContext context, RemoteChatWorkBroker broker) =>
            {
                if (!RunnerMatches(context, req.RunnerId))
                    return Results.Unauthorized();
                return broker.Complete(req)
                    ? Results.Ok(new { accepted = true })
                    : Results.Conflict(new { accepted = false, error = "stale project-chat claim" });
            }).WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Chat);

        // Daemon pickup is selected server-side from the project record. The
        // gate makes scan + fenced lease + ready-to-progress move one claim
        // critical section for all remote contenders. The local runner reads
        // the same resolved executionLocation and therefore never enters this race.
        app.MapPost("/api/runner/claim", async (
            RunnerClaimRequest req,
            TaskScannerService scanner,
            AgentStudio.Projects.ProjectSettingsService settings,
            AgentStudio.Registry.ProjectRegistry projects,
            AgentStudio.Registry.OrchestratorDefaultsProvider orchestratorDefaults,
            TaskTransitionService transitions,
            RunLeaseService leases,
            RemoteRunStopRequestStore stops,
            TaskSessionLog sessions,
            TimelineLog timeline,
            TimeProvider clock,
            HttpContext context,
            AgentStudio.Clients.ClientIdentityStore clients,
            AgentStudio.Clients.HostTelemetryStore telemetry,
            AgentStudio.Clients.HostStartAdmission hostStarts,
            AgentStudio.Clients.ApiHostDiskService apiHostDisk,
            AccessSecurityStore accessSecurity,
            HumanReviewEscalation humanReviewEscalation,
            AgentStudio.Review.V1ReviewExecutorRegistry capabilityRegistry,
            AgentStudio.Prompts.RuntimePromptService prompts,
            IConfiguration configuration,
            ILoggerFactory loggerFactory,
            PromptEnrichmentService promptEnrichment,
            DossierMaintenanceService dossierMaintenance,
            RemoteDispatchRejectionStore dispatchRejections,
            AgentStudio.Runner.RemoteClaimDecisionLog claimDecisions,
            HostPreparationPauses hostPauses,
            OverlapDispatchGuard overlapGuard,
            CliQuotaWaitPolicyService quotaWaitPolicy,
            IModelSelectionService modelSelection,
            ModelSelectionLedger selectionLedger,
            QuotaAdmissionRecorder quotaAdmissionRecorder,
            RunnerSignInRegistry signIns,
            IModelEquivalenceCatalog equivalenceCatalog,
            TaskMutationService mutations,
            ModelRoutingPolicyRegistry modelRouting,
            ModelQualificationService qualification,
            TaskListGitProjectionCache dependencyGitProjection,
            OrchestratorDecisionStore decisionReceipts,
            IReadOnlyDictionary<string, WorkloadFederationTarget> federationTargets,
            StableReleaseIdentity release,
            AgentStudio.Cli.ModelSelectionPolicyStore modelSelectionPolicy,
            CancellationToken ct) =>
        {
            using var work = scanner.BeginIndexWork("coding-claim");
            var logger = loggerFactory.CreateLogger("AgentStudio.Tasks.RemoteRunnerClaim");
            var preparationHolds = new CodingPreparationHolds(timeline, clock);
            var remoteClaimFailures = new RemoteClaimFailureBudget(
                loggerFactory.CreateLogger<RemoteClaimFailureBudget>(),
                configuration.GetValue("Runner:RemoteClaimFailureBudget", RemoteClaimFailureBudget.MaxAttempts));
            var remoteDeliveryFailures = new RemoteDeliveryFailureStore(
                loggerFactory.CreateLogger<RemoteDeliveryFailureStore>());
            var reprobeCapabilities = new HashSet<string>(StringComparer.Ordinal);
            bool UsesProviderFederation(string project, string? cli)
                => federationTargets.Values.Any(target => target.FederatesCli(cli, project, projects));
            bool FederationCapable(string cli) => context.Items[AccessSecurityMiddleware.RunnerPrincipalItem] is RunnerPrincipal
                && capabilityRegistry.EvaluateCodingAdmission(req.RunnerId.Trim(), req.CapabilityInstanceId,
                    [CapabilityProtocol.CliExecution(cli), ModelProviderAuthentication.Capability]).Eligible;

            string ResultsWriteRefusal(ProjectSettings project, IReadOnlyList<string> requiredCapabilities)
            {
                var host = capabilityRegistry.HostIdOf(req.RunnerId.Trim()) ?? req.Hostname;
                var error = req.CodexResultsWrite?.Detail?.Trim() is { Length: > 0 } detail
                    ? detail : "The runner did not report a results write check.";
                var alternate = capabilityRegistry.ListCapabilitySnapshots().FirstOrDefault(other =>
                    !string.Equals(other.HostId, host, StringComparison.OrdinalIgnoreCase) && other.Status == "active"
                    && ProjectExecutionPolicy.IsAssignedRemote(project, other.RunnerId, other.Name)
                    && other.HostAdmission.AdmissionState == "open"
                    && capabilityRegistry.EvaluateCodingAdmission(other.RunnerId, other.InstanceId,
                        [.. requiredCapabilities, CapabilityProtocol.CodexResultsWrite]).Eligible);
                var remedy = alternate is null
                    ? "No host has passed the required check. Allow the sandbox on a host or create the card without web access."
                    : $"{alternate.HostId} passed the results write check.";
                return $"The Codex sandbox on {host} cannot write to the results folder. {remedy} {error[..Math.Min(error.Length, 450)]}";
            }

            void RecordRejection(TaskInfo task, string code, string? reason, string? capability = null,
                string? quotaCliType = null, string? quotaWindow = null, bool leaseRefused = false)
            {
                // AGT-4780: every refusal of a claim tick, also an unchanged one the
                // store skips, goes to the operator's claim decision record.
                claimDecisions.Rejected(req.RunnerId?.Trim() ?? "", req.RunnerName?.Trim() ?? "", task.ProjectName,
                    task.Key ?? (string.IsNullOrWhiteSpace(task.TaskKey) ? task.Id : task.TaskKey), code, reason, leaseRefused);
                dispatchRejections.Record(
                    task,
                    req.RunnerId,
                    req.RunnerName,
                    code,
                    reason,
                    capability: capability,
                    quotaCliType: quotaCliType,
                    quotaWindow: quotaWindow);
            }
            // AGT-5225: a project's own federated credential is no host sign-in.
            ProviderLeaseUse? HostSignInUse(string project, string? cli)
                => UsesProviderFederation(project, cli) ? null : signIns.Use(req.RunnerId.Trim(), cli);
            void HoldForClaudeCap(TaskInfo task, QuotaAdmissionPlan route, string reason, bool leaseRefused = false)
            {
                QuotaWaitMarker.Clear(task.FolderPath);
                quotaAdmissionRecorder.EmitAdmissionDecision(task, ClaudeParallelCap.Hold(route, reason),
                    source: "remote-claim", host: req.RunnerId);
                RecordRejection(task, ClaudeParallelCap.Code, reason, leaseRefused: leaseRefused);
            }
            if (string.IsNullOrWhiteSpace(req.RunnerId) || string.IsNullOrWhiteSpace(req.RunnerName))
                return Results.BadRequest(new RunnerClaimResponse(RunnerClaimStatus.Invalid, Message: "runnerId and runnerName are required."));
            if (!RunnerMatches(context, req.RunnerId, req.RunnerName))
                return Results.Unauthorized();

            // AGT-5789: the host's own override, else the all-hosts value, else null ("no
            // choice" - the host keeps its own RUNNER_CODEX_RUNS_PER_SIGN_IN or the recommendation).
            var codexRunsPerSignIn = AgentStudio.Cli.CodexRunsPerSignInSetting.Of(
                modelSelectionPolicy.Get(), capabilityRegistry.HostIdOf(req.RunnerId.Trim()) ?? req.Hostname);
            var runnerPrincipal = context.Items[AccessSecurityMiddleware.RunnerPrincipalItem] as RunnerPrincipal;
            var clientId = context.Items["ClientId"] as string ?? context.Request.Headers["X-Client-Id"].ToString();
            if (req.Telemetry is not null && !string.IsNullOrWhiteSpace(clientId))
            {
                try { telemetry.Append(clientId, req.Telemetry); }
                catch (IOException ex) when (HostDiskWriteFailure.IsDiskFull(ex))
                {
                    logger.LogError(ex, "runner-claim-infrastructure-disk-full host={Host}", req.Hostname);
                    return Results.Ok(DiskFullClaim(req.Hostname) with { CodexRunsPerSignIn = codexRunsPerSignIn });
                }
            }
            var runnerDiskPressure = telemetry.DiskPressure(clientId ?? req.RunnerId,
                req.Telemetry?.Filesystems);
            var apiDiskPressure = apiHostDisk.Admission();
            var diskPressure = runnerDiskPressure.Level == AgentStudio.TaskServer.Contracts.HostDiskPressureLevel.Critical
                ? runnerDiskPressure : apiDiskPressure;
            if (diskPressure.Level == AgentStudio.TaskServer.Contracts.HostDiskPressureLevel.Critical)
            {
                try
                {
                    foreach (var waiting in scanner.ScanAllJobs().Where(task =>
                        task.State == TaskStates.Ready
                        && ProjectExecutionPolicy.IsAssignedRemote(
                            settings.Get(task.ProjectName), req.RunnerId, req.RunnerName)))
                    {
                        try { RecordRejection(waiting, "host-disk-pressure", diskPressure.Reason); }
                        catch (IOException error)
                        { logger.LogWarning(error, "disk-pressure-card-reason-write-failed task={Task}", waiting.Key ?? waiting.Id); }
                    }
                }
                catch (IOException error)
                { logger.LogWarning(error, "disk-pressure-card-inventory-unavailable host={Host}", req.Hostname); }
                return Results.Ok(new RunnerClaimResponse(RunnerClaimStatus.Empty,
                    Message: $"Claims paused on {req.Hostname}: {diskPressure.Reason}",
                    AdmissionReason: "infrastructure:disk-pressure", CodexRunsPerSignIn: codexRunsPerSignIn));
            }
            int? activeSlots = req.ActiveSlots is not null
                ? Math.Max(0, req.ActiveSlots.Value)
                : req.Telemetry is null
                    ? null
                    : Math.Max(0, req.Telemetry.ActiveSlots);
            var securedRunner = runnerPrincipal is null
                ? null
                : accessSecurity.RecordRunnerActivity(
                    runnerPrincipal.RunnerId, activeSlots, req.AvailableSlots, claimed: false);
            // Seeds the central ceiling on first contact only, from what the
            // daemon itself declared: RUNNER_MAX_PARALLELISM, or - for daemons
            // too old to send it - the ceiling they report as adopted. The
            // deprecated project maxParallelism may only narrow that value - it
            // is an operator intent to run fewer things at once, while raising
            // the seed above the declaration would hand out slots the host does
            // not have. A host that declares nothing keeps a null ceiling: the
            // server enforces nothing rather than inventing a cap out of a
            // project setting.
            // Once a ceiling is persisted the seed is not recomputed - the
            // project scan must not run on every poll.
            // DEPRECATED COMPAT: drop the project term after 2026-10-01.
            var persistedCeiling = string.IsNullOrWhiteSpace(clientId)
                ? null
                : clients.Find(clientId)?.RunnerDesiredMaxParallelism;
            var daemonDeclaredCeiling = req.BootstrapMaxParallelism is > 0
                ? req.BootstrapMaxParallelism
                : req.EffectiveMaxParallelism;
            var projectCompatCeiling = persistedCeiling is > 0
                ? null
                : DeprecatedProjectCompatCeiling(settings, req.RunnerId, req.RunnerName);
            var seedCeiling = persistedCeiling is > 0
                ? persistedCeiling
                : HostCapacityPolicy.ResolveCeiling(
                    null,
                    projectCompatCeiling,
                    daemonDeclaredCeiling);
            var client = string.IsNullOrWhiteSpace(clientId)
                ? null
                : clients.RecordRunnerActivity(
                    clientId,
                    activeSlots,
                    req.AvailableSlots,
                    claimed: false,
                    seedMaxParallelism: seedCeiling,
                    effectiveMaxParallelism: req.EffectiveMaxParallelism,
                    effectiveMaxParallelismAppliedAt: req.EffectiveMaxParallelismAppliedAt);
            // The migration is a one-off state change on the host identity and
            // must be readable in the log; it used to happen silently. The guard
            // makes it fire on the single poll that persists the seed.
            if (persistedCeiling is not > 0 && client?.RunnerDesiredMaxParallelism is > 0)
                logger.LogInformation(
                    "host-capacity-seeded client={ClientId} runner={Runner} ceiling={Ceiling} " +
                    "daemonDeclared={DaemonDeclared} projectCompat={ProjectCompat}",
                    clientId, req.RunnerName, client.RunnerDesiredMaxParallelism,
                    daemonDeclaredCeiling, projectCompatCeiling);
            // Null ceiling: no operator target, no daemon report, no project
            // opt-in. The server then enforces nothing - inventing a ceiling
            // would be a silent throttle on a fleet that never asked for one.
            var hostCeiling = HostCapacityPolicy.ResolveCeiling(
                client?.RunnerDesiredMaxParallelism, null, seedCeiling);
            var capacityTargets = hostCeiling is null ? null : new HostCapacityTargets(
                hostCeiling.Value,
                client?.RunnerTargetLoadPercent ?? HostCapacityPolicy.DefaultTargetLoadPercent,
                RunnerRampStrategies.Normalize(client?.RunnerRampStrategy));
            // Every poll answer carries the central policy, granted or not, so a
            // daemon adopts a changed ceiling without waiting for a claim.
            RunnerClaimResponse WithCapacity(RunnerClaimResponse response, string? admissionReason = null)
                => response with
                {
                    DesiredMaxParallelism = capacityTargets?.MaxParallelism,
                    TargetLoadPercent = capacityTargets?.TargetLoadPercent,
                    RampStrategy = capacityTargets?.RampStrategy,
                    AdmissionReason = admissionReason ?? response.AdmissionReason,
                    ClaimLoadThreshold = client is null ? null : new(client.RunnerClaimMaxLoadPerCore),
                    CodexRunsPerSignIn = codexRunsPerSignIn,
                };
            if (securedRunner is not null && !accessSecurity.RunnerAcceptsClaims(securedRunner.Id))
                return Results.Ok(WithCapacity(new RunnerClaimResponse(RunnerClaimStatus.Empty,
                    Message: securedRunner.RetiredAt is not null
                        ? "runner is retired"
                        : securedRunner.RetireRequestedAt is not null
                            ? "runner is draining and will retire after active work finishes"
                            : "runner is draining; no new leases are admitted")));
            if (client?.DrainRequestedAt is not null || client?.Kind == ClientIdentityKind.Retired)
                return Results.Ok(WithCapacity(new RunnerClaimResponse(RunnerClaimStatus.Empty,
                    Message: client.Kind == ClientIdentityKind.Retired
                        ? "runner is retired"
                        : client.RetireRequestedAt is not null
                            ? "runner is draining and will retire after active work finishes"
                            : "runner is draining; no new leases are admitted")));
            await scanner.EnterWithCurrentIndexAsync(ClaimGate, ct);
            try
            {
                // A successful claim has already moved its selected card to
                // Progress, so replay must consult durable acquire authority
                // before Ready-task selection. Any known delivery, including a
                // stale or superseded one, is terminal for this request and
                // must never fall through to claim unrelated work.
                var requestedClaimKey = req.IdempotencyKey?.Trim();
                if (!string.IsNullOrWhiteSpace(requestedClaimKey))
                {
                    var replay = leases.TryReplayAcquire(
                        req.RunnerId.Trim(), requestedClaimKey, out var admittedRoute);
                    if (replay is not null)
                    {
                        if (!replay.Granted || replay.Lease is null)
                        {
                            return Results.Ok(WithCapacity(new RunnerClaimResponse(
                                RunnerClaimStatus.Empty,
                                Message: replay.Message ?? replay.Outcome)));
                        }

                        var replayedTask = FindTask(scanner, replay.Lease.TaskKey);
                        if (replayedTask is null)
                        {
                            return Results.Ok(WithCapacity(new RunnerClaimResponse(
                                RunnerClaimStatus.Empty,
                                Message: "The original claim task is no longer available.")));
                        }

                        var replayLane = RemoteClaimReplayLanePolicy.Decide(replayedTask.State);
                        if (replayLane.Action == RemoteClaimReplayLaneAction.Refuse)
                        {
                            return Results.Ok(WithCapacity(new RunnerClaimResponse(
                                RunnerClaimStatus.Empty,
                                Message: replayLane.Message)));
                        }
                        var replayedProject = projects.FindByStorageLocation(replayedTask.WatchPath)
                                              ?? projects.FindByIdOrDisplayName(replayedTask.ProjectName);
                        var replayedRepository = RemoteProjectRepositoryResolver.Resolve(
                            replayedProject, settings.Get(replayedTask.ProjectName).IntegrationBranch);
                        if (replayedRepository is null)
                            return Results.Ok(WithCapacity(new RunnerClaimResponse(RunnerClaimStatus.Empty,
                                Message: "The original claim repository is no longer configured.")));
                        var admittedReplay = leases.GuardClaim(replayedTask, replayedRepository.DefaultBranch, () => replay);
                        if (!admittedReplay.Granted)
                            return Results.Ok(WithCapacity(new RunnerClaimResponse(RunnerClaimStatus.Empty,
                                Message: admittedReplay.Message)));

                        if (replayLane.Action == RemoteClaimReplayLaneAction.RepairToProgress)
                        {
                            var replayMove = await transitions.MoveAsync(
                                replayedTask.Id,
                                TaskStates.Progress,
                                replayedTask.WatchPath,
                                ct,
                                cause: $"remote-runner-replay:{req.RunnerName.Trim()}",
                                authorityWrite: new AttemptWriteReference(
                                    replay.Lease.AttemptId!,
                                    replay.Lease.FencingToken,
                                    replay.Lease.AuthorityEpoch,
                                    $"lane-claim:{requestedClaimKey}"),
                                expectedSourceState: TaskStates.Ready,
                                transitionCause: LaneChangeCauses.Claimed,
                                transitionDetail: "claim-replay");
                            if (replayMove.Status != MoveJobStatus.Success)
                            {
                                // Do not release replayed authority here. The
                                // original process may already be running, and
                                // its live lease is the remaining admission
                                // guard until a later replay converges the lane.
                                logger.LogWarning(
                                    "remote-runner-claim-replay-move-failed task={TaskKey} runner={Runner} status={Status} message={Message}",
                                    replay.Lease.TaskKey,
                                    req.RunnerName,
                                    replayMove.Status,
                                    replayMove.Message);
                                return Results.Ok(WithCapacity(new RunnerClaimResponse(
                                    RunnerClaimStatus.Empty,
                                    Message: $"claim replay move refused: {replayMove.Status} {replayMove.Message}")));
                            }

                            logger.LogInformation(
                                "remote-runner-claim-replay-lane-repaired task={TaskKey} runner={Runner} attempt={AttemptId} from={FromState} to={ToState}",
                                replay.Lease.TaskKey,
                                req.RunnerName,
                                replay.Lease.AttemptId,
                                TaskStates.Ready,
                                TaskStates.Progress);
                        }

                        // Read back task truth after the convergence write. Do
                        // not return Claimed while folder/task.json still expose
                        // the card as claimable, even when acquire authority is
                        // already durable.
                        replayedTask = FindTask(scanner, replay.Lease.TaskKey);
                        if (replayedTask is null
                            || !string.Equals(replayedTask.State, TaskStates.Progress, StringComparison.Ordinal))
                        {
                            return Results.Ok(WithCapacity(new RunnerClaimResponse(
                                RunnerClaimStatus.Empty,
                                Message: "The original claim lane did not converge to Progress.")));
                        }

                        // A replay re-serves a lease this host already holds, so
                        // occupancy does not grow. Recording the unchanged count
                        // keeps the ledger free of the old "active + 1" drift.
                        var replayedActiveRuns = Math.Max(
                            CountHostLeases(
                                scanner.ScanAllJobs().Where(task => !task.Fixture),
                                leases,
                                clientId,
                                req.RunnerId),
                            activeSlots ?? 0);
                        // Without a ceiling there is nothing to derive from, so the
                        // daemon's own headroom minus the served lease stays the
                        // compatibility answer.
                        var replayedFreeSlots = capacityTargets is null
                            ? Math.Max(0, req.AvailableSlots - 1)
                            : HostCapacityPolicy.FreeSlots(capacityTargets.MaxParallelism, replayedActiveRuns);
                        if (runnerPrincipal is not null)
                            accessSecurity.RecordRunnerActivity(
                                runnerPrincipal.RunnerId,
                                replayedActiveRuns,
                                replayedFreeSlots,
                                claimed: true);
                        if (!string.IsNullOrWhiteSpace(clientId))
                            clients.RecordRunnerActivity(
                                clientId,
                                replayedActiveRuns,
                                replayedFreeSlots,
                                claimed: true,
                                seedMaxParallelism: seedCeiling,
                                effectiveMaxParallelism: req.EffectiveMaxParallelism,
                                effectiveMaxParallelismAppliedAt: req.EffectiveMaxParallelismAppliedAt,
                                claimProject: replayedProject?.Id, claimTask: replayedTask.TaskKey,
                                claimLease: replay.Lease.LeaseId, claimAcquiredAt: replay.Lease.AcquiredAt);
                        var replayIntent = mutations.ReadStashedPendingIntent(replayedTask.FolderPath);
                        var replayPlan = ReadPersistedQuotaPlan(replayedTask, replayIntent, replay.Lease.AttemptId);
                        var replayRunSpec = AddStashedFollowUp(
                            AddPersistedPromptEnrichment(
                                BuildRunSpec(
                                    replayedTask,
                                    settings,
                                    prompts,
                                    timeline,
                                    dossierMaintenance,
                                    admittedRoute ?? ResolveRunRoute(replayedTask, replayPlan),
                                    decisionReceipts, orchestratorDefaults),
                                replayedTask, replay.Lease.AttemptId),
                            replayIntent,
                            replay.Lease.AttemptId);
                        replayRunSpec = replayRunSpec with
                        {
                            FederatedProviderAuth = UsesProviderFederation(replayedTask.ProjectName, replayRunSpec.CliType),
                            WebAccess = AgentStudio.TaskServer.Contracts.RunWebAccess.Decide(
                                replayRunSpec.CliType, replayedTask.Mode, replayedTask.AllowWebAccess),
                        };
                        CaptureRemoteRunVersions(context.RequestServices, replayedTask, replayRunSpec, replay.Lease.AttemptId!, logger);
                        return Results.Ok(WithCapacity(new RunnerClaimResponse(
                            RunnerClaimStatus.Claimed,
                            replay.Lease.TaskKey,
                            replayedTask.Id,
                            replayedTask.ProjectName,
                            replay.Lease,
                            ProjectId: replayedRepository.ProjectId,
                            RepositoryUrl: replayedRepository.RepositoryUrl,
                            DefaultBranch: replayedRepository.DefaultBranch,
                            TaskKind: replayedTask.Kind,
                            // A replay must describe the same run as the original
                            // claim, including the persisted enrichment framing.
                            RunSpec: replayRunSpec,
                            FreshRunReason: replayPlan?.ReturnedToCardRoute == true ? CodingRoutePolicy.CardRouteAvailable : null)));
                    }
                }

                var recoveredSources = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                var activeTaskKeys = req.ActiveTaskKeys is null
                    ? null
                    : req.ActiveTaskKeys.ToHashSet(StringComparer.OrdinalIgnoreCase);
                var requeueGraceSeconds = Math.Clamp(
                    configuration.GetValue("Runner:RemoteRequeue:GraceSeconds", 120),
                    1,
                    900);
                var now = DateTime.UtcNow;

                // A daemon or server restart may leave the card in Progress while
                // its original CLI still runs. A free lease is therefore not
                // enough to requeue: wait through the authority grace and require
                // this assigned runner poll to answer that the task is absent
                // from its active process set.
                var claimSnapshot = scanner.GetLiveSnapshotWithReferenceIndex();
                var progressTasks = claimSnapshot.Live
                    .Where(t => !t.Fixture && t.State == TaskStates.Progress)
                    .ToList();
                DeferredLeaseLogs.RetainProgressTasks(progressTasks
                    .Select(t => t.Key ?? t.TaskKey ?? t.Id)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase));
                var recovered = false;
                foreach (var interrupted in progressTasks)
                {
                    if (!RunnerProjectBinding.Allows(runnerPrincipal, interrupted.ProjectName, projects)) continue;
                    var project = settings.Get(interrupted.ProjectName);
                    if (!ProjectExecutionPolicy.AllowsAutomaticPickup(project)
                        || !ProjectExecutionPolicy.IsAssignedRemote(project, req.RunnerId, req.RunnerName))
                        continue;
                    var interruptedKey = interrupted.Key ?? interrupted.TaskKey ?? interrupted.Id;
                    if (leases.Peek(interruptedKey).Outcome != "Free") continue;
                    var inspection = leases.Inspect(interruptedKey);
                    var lastAuthorityActivity = inspection.Lease?.LastHeartbeatAt
                                                ?? interrupted.EnteredLaneAt;
                    // AGT-5332: a class placement makes every runner of the
                    // class "assigned", so this poll's active set says nothing
                    // about a lease another runner holds. Its owner's last
                    // contact with the server decides when it counts as gone.
                    var leaseOwner = RemoteRunRequeuePolicy.LeaseOwner(
                        inspection.Lease,
                        req.RunnerId,
                        string.IsNullOrWhiteSpace(inspection.Lease?.ClientId)
                            ? null
                            : clients.Find(inspection.Lease.ClientId)?.LastSeenAt,
                        now);
                    var requeueDecision = RemoteRunRequeuePolicy.Decide(
                        new RemoteRunRequeueFacts(
                            Math.Max(0, (now - lastAuthorityActivity.ToUniversalTime()).TotalSeconds),
                            requeueGraceSeconds,
                            RunnerRespondedWithActiveSet: activeTaskKeys is not null,
                            RunnerReportsTaskActive: activeTaskKeys?.Contains(interruptedKey) == true,
                            CompletionPending: leases.IsCompletionPending(interruptedKey),
                            LeaseHeldByOtherRunner: leaseOwner.HeldByOtherRunner,
                            SecondsSinceLeaseOwnerSeen: leaseOwner.SecondsSinceOwnerSeen));
                    if (requeueDecision.Action != RemoteRunRequeueAction.Requeue)
                    {
                        if (DeferredLeaseLogs.ShouldLog(interruptedKey, inspection.Lease?.LeaseId)) logger.LogInformation(
                            "remote-runner-requeue-deferred task={TaskKey} runner={Runner} reason={Reason} detail={Detail}",
                            interruptedKey, req.RunnerName, requeueDecision.ReasonCode, requeueDecision.Detail);
                        continue;
                    }
                    // The same lease check as the stale-progress sweep, again
                    // right before the move: the owner may have re-acquired.
                    if (leases.HoldsRun([interruptedKey])) continue;
                    recovered = true;
                    var recoveryWrite = leases.CurrentWriteReference(
                        interruptedKey,
                        $"lane-recovery:{interruptedKey}:{req.RunnerId.Trim()}");
                    // A free lease with no reported worker means this claim never
                    // proved process start. Restore its reserved follow-up before
                    // the card becomes claimable again.
                    mutations.RollbackStashedPendingIntent(interrupted.FolderPath);
                    var preparationFailure = remoteClaimFailures.GetState(interrupted);
                    if (preparationFailure?.Attempts >= remoteClaimFailures.MaximumAttempts)
                    {
                        var reason =
                            $"Remote claim repository/environment preparation failed " +
                            $"({preparationFailure.Attempts}/{remoteClaimFailures.MaximumAttempts}): " +
                            preparationFailure.Reason;
                        var escalated = await humanReviewEscalation.EscalateAsync(
                            interrupted.Id,
                            interrupted.WatchPath,
                            interrupted.ProjectName,
                            HumanReviewEscalationCategories.RemoteClaimEnvironment,
                            reason,
                            ct,
                            recoveryWrite);
                        logger.Log(
                            escalated.Status == MoveJobStatus.Success
                                ? LogLevel.Error
                                : LogLevel.Critical,
                            "remote-claim-exhausted-recovery project={Project} task={TaskKey} status={Status} reason={Reason}",
                            interrupted.ProjectName,
                            interruptedKey,
                            escalated.Status,
                            reason);
                        if (escalated.Status == MoveJobStatus.Success)
                            DeferredLeaseLogs.ForgetTask(interruptedKey);
                        continue;
                    }
                    var requeued = await transitions.MoveAsync(
                        interrupted.Id, TaskStates.Ready, interrupted.WatchPath, ct,
                        cause: $"remote-runner-lease-recovery:{req.RunnerName.Trim()}",
                        authorityWrite: recoveryWrite,
                        suppressProductExecution: true,
                        transitionCause: LaneChangeCauses.LeaseRecovery,
                        transitionDetail: requeueDecision.ReasonCode);
                    if (requeued.Status == MoveJobStatus.Success)
                        DeferredLeaseLogs.ForgetTask(interruptedKey);
                    if (recoveryWrite is not null)
                        recoveredSources[interruptedKey] = recoveryWrite.AttemptId;
                }

                // Only a recovery above changed cards; without one the same
                // generation answers (AGT-5691).
                if (recovered) claimSnapshot = scanner.GetLiveSnapshotWithReferenceIndex();
                var liveSnapshot = claimSnapshot.Live;
                var waitsOn = claimSnapshot.References;

                // Server-owned occupancy: leases this host currently holds. The
                // daemon's own count is only a floor, so a second daemon process
                // on the same host cannot spend the ceiling twice.
                TaskIndexWork.FilterRows(liveSnapshot.Count);
                var hostActiveRuns = Math.Max(
                    CountHostLeases(liveSnapshot, leases, clientId, req.RunnerId),
                    activeSlots ?? 0);

                // The ramp timestamp is read here for the same reason as the
                // lease count: it was captured before this request queued on the
                // gate, so a claim granted while we waited would be invisible and
                // the conservative one-per-60s would degrade to one per waiting
                // request. RecordRunnerActivity only advances it on a granted
                // claim, so re-reading sees exactly the last admission.
                var lastAdmissionAt = (string.IsNullOrWhiteSpace(clientId)
                    ? null
                    : clients.Find(clientId)?.RunnerLastClaimAt) ?? client?.RunnerLastClaimAt;

                if (req.AvailableSlots <= 0)
                    return Results.Ok(WithCapacity(new RunnerClaimResponse(
                        RunnerClaimStatus.Empty,
                        Message: "runner status recorded; the daemon reports no free host slots")));

                // AGT-5478: a host on which several cards failed to prepare gets
                // no coding card until its pause ends, and then one at a time.
                var claimHost = CodingPreparationHolds.Host(req.Hostname, req.RunnerId);
                await hostPauses.CarryOutAsync(transitions, remoteClaimFailures, ct);
                var hostPause = hostPauses.Admit(claimHost, req.RunnerId, clientId, (leaseKey, attemptId) =>
                    leases.Inspect(leaseKey) is { State: "active", Lease: { } testLease } && testLease.AttemptId == attemptId);
                if (!hostPause.Admitted)
                    return Results.Ok(WithCapacity(
                        new RunnerClaimResponse(RunnerClaimStatus.Empty, Message: hostPause.Detail),
                        HostPreparationPauses.AdmissionReason));

                var admission = capacityTargets is null
                    ? new HostAdmissionVerdict(
                        true, HostAdmissionReasons.NoCentralCeiling, "no central host ceiling is configured")
                    : HostCapacityPolicy.Decide(
                        capacityTargets,
                        new HostAdmissionFacts(
                            hostActiveRuns,
                            now,
                            lastAdmissionAt,
                            req.Telemetry?.CpuPercent));
                if (admission.Admitted)
                    admission = hostStarts.Decide(req.RunnerId.Trim(), req.Hostname);
                if (!admission.Admitted)
                {
                    logger.LogDebug(
                        "remote-runner-capacity-hold runner={Runner} reason={Reason} detail={Detail} active={Active} ceiling={Ceiling}",
                        req.RunnerName, admission.ReasonCode, admission.Detail,
                        hostActiveRuns, capacityTargets?.MaxParallelism);
                    return Results.Ok(WithCapacity(
                        new RunnerClaimResponse(
                            RunnerClaimStatus.Empty,
                            Message: admission.Detail),
                        admission.ReasonCode));
                }

                TaskIndexWork.FilterRows(liveSnapshot.Count);
                var dependencyTargets = waitsOn.DependencyTargets(liveSnapshot.Where(t => t.State == TaskStates.Ready));
                var dependencyStatuses = dependencyGitProjection.ReadDependencyIntegration(dependencyTargets);
                // AGT-5281: a paused Outcome holds its Ready cards out of the claim.
                var goalPauses = context.RequestServices.GetService<AgentStudio.Goals.GoalPauseReader>();
                TaskIndexWork.FilterRows(liveSnapshot.Count);
                var routable = liveSnapshot
                    .Where(t => !t.Fixture && t.State == TaskStates.Ready
                        && !t.WaitingForEngineDecision)
                    .Where(t => goalPauses?.Decide(t).Admit != false)
                    // SM-9: a runner credential claims only cards of its bound projects.
                    .Where(t => RunnerProjectBinding.Allows(runnerPrincipal, t.ProjectName, projects))
                    .Where(t =>
                    {
                        var project = settings.Get(t.ProjectName);
                        return RemoteDispatchEligibility.IsAssignedAndRoutable(
                            t, project, req.RunnerId, req.RunnerName, waitsOn, dependencyStatuses);
                    })
                    .ToList();
                // AGT-3587: claim in each project's displayed Ready order, the
                // same order the local runner and the board use.
                var eligible = overlapGuard.Order(routable, settings.Get, path: "remote-claim");
                var occupiedByProject = ProjectExecutionPolicy.ProjectOccupancy(liveSnapshot);
                // DS-0: the scope comparison set per project, built once per
                // claim and only for a project that has a candidate.
                var overlapSets = new Dictionary<string, OverlapComparisonSet.ProjectSet>(StringComparer.OrdinalIgnoreCase);
                var overlapBlocked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var overlapIntegration = dependencyGitProjection.ReadDependencyIntegration(liveSnapshot);

                TaskInfo? failedPreflightCandidate = null;
                RemoteProjectRepository? failedPreflightRepository = null;
                RunnerProjectPreflight? failedProjectPreflight = null;
                string? nonRemoteCapableProject = null;
                string? capabilityMismatch = null;
                string? refusedAcquireMessage = null;
                string? claudeCapReason = null;
                // AGT-4692: a card that waits on quota admission keeps its
                // queue position and the scan continues to the next card in
                // queue order, bounded so one claim cannot walk an unbounded lane.
                if (eligible.Count > RemoteClaimScan.MaxCandidates)
                    logger.LogInformation(
                        "remote-runner-coding-claim-scan-bounded runner={Runner} eligible={Eligible} scanned={Scanned}",
                        req.RunnerName, eligible.Count, RemoteClaimScan.MaxCandidates);
                var codexSignIns = new CodexSignInGate(
                    context.RequestServices.GetRequiredService<AttemptAuthorityService>(),
                    capabilityRegistry, liveSnapshot, UsesProviderFederation);
                // AGT-4774: one bounded window per claim. A card whose lease
                // acquire is refused records the refusal and the scan resumes
                // with the next card of the same window, so one card that cannot
                // take a lease never empties the claim for the cards behind it.
                // The one card after a pause is, where possible, a card that has
                // not failed on this host, so that a card with a defect of its own
                // does not keep a repaired host paused.
                var scanWindow = eligible
                    .OrderBy(task => hostPause.FailedCards.Contains(HostPreparationEvent.CardIdOf(task.WatchPath, task.Id))).Where(task =>
                {
                    if (preparationHolds.Waiting(task, claimHost) is not { } preparationHold) return true;
                    var reason = preparationHold.RetryAtUtc is { } retryAt
                        ? $"Repository preparation on {claimHost} can retry after {retryAt:O}."
                        : $"Repository preparation on {claimHost} is held until the card changes.";
                    RecordRejection(task, TimelineEventKinds.CodingPreparationHeld, reason);
                    return false;
                }).Take(RemoteClaimScan.MaxCandidates).ToList();
                var scanFrom = 0;
                while (true)
                {
                    TaskInfo? candidate = null;
                    QuotaAdmissionPlan? candidateQuotaPlan = null;
                    var candidateHostHealthFallback = false;
                    RemoteProjectRepository? repository = null;
                    foreach (var task in scanWindow.Skip(scanFrom))
                    {
                        var readyKey = task.Key ?? task.TaskKey ?? task.Id;
                        // AGT-4774: the attempt authority refuses a new lease while
                        // the current attempt owns its completion. Skip the card
                        // instead of offering it and emptying the claim.
                        if (leases.PendingCompletion(readyKey) is { } pendingCompletion)
                        {
                            RecordRejection(task, RemoteDispatchRejection.CompletionPendingCode,
                                CompletionPendingReason(pendingCompletion));
                            continue;
                        }
                        var earlierRun = leases.Inspect(readyKey);
                        if (earlierRun is { State: "active", Lease: not null })
                        {
                            RecordRejection(task, "earlier-run-still-leased",
                                $"Earlier run attempt {earlierRun.Lease.AttemptId} still holds a lease until {earlierRun.Lease.ExpiresAt:O}.");
                            continue;
                        }
                        var taskProjectSettings = settings.Get(task.ProjectName);
                        if (leases.ConflictHold(task, taskProjectSettings.IntegrationBranch) is { } conflictHold)
                        {
                            RecordRejection(task, "linked-integration-conflict", conflictHold);
                            continue;
                        }
                        var projectSlot = ProjectExecutionPolicy.EvaluateProjectSlot(
                            occupiedByProject, task.ProjectName, taskProjectSettings);
                        if (!projectSlot.HasSlot)
                        {
                            RecordRejection(task, "project-concurrency-full", projectSlot.Detail);
                            continue;
                        }
                        var buildProfileGate = BuildProfileGate.Evaluate(taskProjectSettings.BuildProfile);
                        if (!buildProfileGate.AllowsPickup)
                        {
                            RecordRejection(task, "build-profile-gate", buildProfileGate.Reason);
                            logger.LogWarning(
                                "remote-runner-coding-claim-skipped-build-profile-gate runner={Runner} task={TaskKey} reason={Reason}",
                                req.RunnerName,
                                task.Key ?? task.TaskKey ?? task.Id,
                                buildProfileGate.Reason);
                            continue;
                        }
                        if (WebAccessRunnerRefusal(task, req, release) is { } outdatedRunner)
                        {
                            RecordRejection(task, RunnerVersionOutdatedCode, outdatedRunner);
                            capabilityMismatch ??= outdatedRunner;
                            continue;
                        }
                        // AGT-2751: resolve the pre-launch admission decision
                        // BEFORE the capability check, and gate capability on the
                        // RESOLVED cli - the same pre-launch decision the local
                        // ProjectRunner path applies before it spawns
                        // (QuotaAdmissionPlanner). A card whose CLI family is
                        // capped no longer ships to the runner with its raw,
                        // exhausted spec (AGT-2748/2749); a Wait/Throttle outcome
                        // skips this candidate for the next one, a LaunchFallback
                        // outcome both carries the resolved cli/model/thinking
                        // into BuildRunSpec below AND is what the capability check
                        // is evaluated against - a runner that only advertises the
                        // fallback family (e.g. claude-only during a codex outage)
                        // can still claim a codex-configured card once quota
                        // routes it to claude.
                        var hardPin = CodingSelectionCalls.HasHardPin(task);
                        var coding = CodingSelectionCalls.For(task, task.ProjectName, hostActiveRuns,
                            DateTime.UtcNow, qualification);
                        var requestedCli = coding.Request.Continuation?.SessionCli ?? coding.Request.Pins.CliType;
                        var requestedModel = coding.Request.Continuation?.SessionModel ?? coding.Request.Pins.Model;
                        var requestedThinking = coding.Request.Continuation?.SessionThinkingLevel ?? coding.Request.Pins.ThinkingLevel;
                        if (!string.IsNullOrWhiteSpace(requestedModel)
                            && capabilityRegistry.TakeExpiredModelCapacity(req.RunnerId.Trim(),
                                CliTypes.Normalize(requestedCli), requestedModel))
                            RecordModelHealthEvent(selectionLedger, timeline, task, req.RunnerId,
                                null, "health-cleared", "model-capacity",
                                CliTypes.Normalize(requestedCli), requestedModel,
                                $"The capacity retry window ended for {requestedModel} on this host.");
                        // MS-5 selection remains the admission boundary; health
                        // marks supply host facts and a pending switch supplies the
                        // route for this fresh attempt.
                        bool SignInAvailable(string provider)
                        {
                            if (UsesProviderFederation(task.ProjectName, provider)) return FederationCapable(provider);
                            if (capabilityRegistry.IsProviderUnauthorized(req.RunnerId.Trim(), provider)) return false;
                            if (provider == CliTypes.Codex)
                                return codexSignIns.Refuse(req.RunnerId.Trim(), (id, name) =>
                                    ProjectExecutionPolicy.IsAssignedRemote(taskProjectSettings, id, name)) is null;
                            return HostSignInUse(task.ProjectName, provider) is not { } use || leases.ClaudeRefusal(use) is null;
                        }

                        var claim = coding with
                        {
                            ExecutionPath = "remote-coding-claim",
                            Request = coding.Request with { Host = new AgentStudio.TaskServer.Contracts.SelectionHost(req.RunnerName) },
                            CheckCardRoute = coding.CheckCardRoute && SignInAvailable(CliTypes.Normalize(task.CliType)),
                            HostAdmission = (provider, candidateModel) => UsesProviderFederation(task.ProjectName, provider)
                                ? (FederationCapable(provider) ? AgentStudio.TaskServer.Contracts.ModelAcceptanceAdmission.Accepted
                                    : AgentStudio.TaskServer.Contracts.ModelAcceptanceAdmission.Unavailable)
                                : capabilityRegistry.ModelAdmission(req.RunnerId.Trim(), req.CapabilityInstanceId, provider, candidateModel),
                            DecisionKey = req.IdempotencyKey,
                        };
                        var selection = modelSelection.Select(claim);
                        var quotaPlan = selection.Admission;
                        if (quotaPlan.ReturnedToCardRoute)
                        {
                            requestedCli = quotaPlan.CliType;
                            requestedModel = quotaPlan.Model;
                            requestedThinking = quotaPlan.ThinkingLevel;
                        }
                        var unauthorizedOnHost = !UsesProviderFederation(task.ProjectName, CliTypes.Normalize(requestedCli))
                            && capabilityRegistry.IsProviderUnauthorized(
                            req.RunnerId.Trim(), CliTypes.Normalize(requestedCli));
                        var capacityOnHost = quotaPlan.Outcome == QuotaAdmissionOutcome.HostCapabilityMissing
                            && !string.IsNullOrWhiteSpace(requestedModel)
                            && capabilityRegistry.HasModelCapacity(req.RunnerId.Trim(),
                                CliTypes.Normalize(requestedCli), requestedModel);
                        var hostHealthFallback = false;
                        if (capacityOnHost || unauthorizedOnHost)
                        {
                            var floor = coding.CorrectnessFloor?.Invoke();
                            var choices = RejectionCandidates(modelRouting, equivalenceCatalog,
                                requestedCli, requestedModel, requestedThinking, unauthorizedOnHost, capacityOnHost);
                            // The MS-7 hard pin waits for its requested route.
                            foreach (var choice in hardPin ? [] : choices)
                            {
                                if (!modelRouting.RouteMeetsFloor(choice.To, choice.ThinkingLevel, floor)
                                    || capabilityRegistry.ModelAdmission(req.RunnerId.Trim(), req.CapabilityInstanceId,
                                        choice.CliType, choice.To)
                                        != AgentStudio.TaskServer.Contracts.ModelAcceptanceAdmission.Accepted)
                                    continue;
                                var candidatePlan = modelSelection.Select(claim with
                                {
                                    ExecutionPath = "remote-coding-claim-capacity",
                                    Request = claim.Request with
                                    {
                                        Pins = claim.Request.Pins with
                                        {
                                            CliType = choice.CliType, Model = choice.To, ThinkingLevel = choice.ThinkingLevel,
                                        },
                                        Continuation = null,
                                        IsExplicitPin = true,
                                    },
                                }).Admission;
                                if (!candidatePlan.ShouldLaunch
                                    || !modelRouting.RouteMeetsFloor(candidatePlan.Model ?? choice.To,
                                        candidatePlan.ThinkingLevel, floor)) continue;
                                quotaPlan = candidatePlan with
                                {
                                    Outcome = QuotaAdmissionOutcome.LaunchFallback,
                                    IsFallback = true,
                                    Reason = unauthorizedOnHost
                                        ? $"{requestedCli} is unauthorized on this host; switched to {candidatePlan.Model}."
                                        : $"{requestedModel} is at capacity on this host; switched to {candidatePlan.Model}.",
                                    ModelFallback = new ModelFallbackInfo(requestedModel ?? string.Empty, candidatePlan.Model ?? choice.To,
                                        choice.Reason, candidatePlan.CliType, candidatePlan.ThinkingLevel),
                                };
                                hostHealthFallback = true;
                                break;
                            }
                            if (unauthorizedOnHost && !quotaPlan.IsFallback)
                                quotaPlan = quotaPlan with
                                {
                                    Outcome = QuotaAdmissionOutcome.HostCapabilityMissing,
                                    IsFallback = false,
                                    Reason = $"{requestedCli} is unauthorized on this host and no accepted equivalent clears the floor.",
                                };
                        }
                        if (quotaPlan.IsDeferred)
                        {
                            var waitingForHost = quotaPlan.Selection is { Outcome: AgentStudio.TaskServer.Contracts.SelectionOutcome.Wait,
                                Rule: AgentStudio.TaskServer.Contracts.SelectionRules.HostCapability };
                            var key = CapabilityProtocol.RouteCapability(quotaPlan.CliType, quotaPlan.Model);
                            // A fresh pick can give a blank card a concrete model. Report the missing
                            // prerequisite even while the host is checking that model.
                            if ((waitingForHost || quotaPlan.Outcome == QuotaAdmissionOutcome.HostCapabilityMissing)
                                && (string.IsNullOrWhiteSpace(quotaPlan.Model) || coding.Qualification is { CatalogueSource: not "card" }))
                            {
                                var provider = quotaPlan.CliType;
                                var cliKey = CapabilityProtocol.CliExecution(provider);
                                var authKey = UsesProviderFederation(task.ProjectName, provider)
                                    ? ModelProviderAuthentication.Capability
                                    : CapabilityProtocol.ProviderAuthentication(provider);
                                var host = capabilityRegistry.EvaluateCodingAdmission(
                                    req.RunnerId.Trim(), req.CapabilityInstanceId, [cliKey, authKey]);
                                if (!host.Eligible)
                                {
                                    key = host.Capability ?? cliKey;
                                    capabilityMismatch ??= host.Message;
                                }
                            }
                            if (waitingForHost)
                            {
                                QuotaWaitMarker.Clear(task.FolderPath);
                                quotaAdmissionRecorder.EmitAdmissionDecision(task, quotaPlan, source: "remote-claim", host: req.RunnerId);
                                capabilityMismatch ??= quotaPlan.Reason;
                                RecordRejection(task, "host-capability-missing", quotaPlan.Reason, key);
                                continue;
                            }
                            if (quotaPlan.Outcome == QuotaAdmissionOutcome.HostCapabilityMissing)
                            {
                                QuotaWaitMarker.Clear(task.FolderPath);
                                var hostCli = capabilityRegistry.CliModelCapabilityFor(
                                    req.RunnerId.Trim(), req.CapabilityInstanceId, quotaPlan.CliType);
                                var installed = hostCli?.InstalledVersion;
                                if (quotaPlan.CliType == CliTypes.Claude
                                    && ClaudeCliRelease.MinimumVersionForModel(quotaPlan.Model) is { } minimum
                                    && InstalledCliVersionPolicy.IsBelow(installed, minimum))
                                {
                                    var versionRefusal = ModelPinAdmissionPolicy.Evaluate(quotaPlan.CliType, quotaPlan.Model,
                                        CodingSelectionCalls.IsPinned(task), installed);
                                    RecordRejection(task, ModelPinAdmissionPolicy.RejectionCode, versionRefusal.Reason);
                                    continue;
                                }
                                var modelDecision = capabilityRegistry.ModelAdmission(
                                    req.RunnerId.Trim(), req.CapabilityInstanceId,
                                    quotaPlan.CliType, quotaPlan.Model);
                                if (selection.MissingQuotaEvidence && !unauthorizedOnHost
                                    && modelDecision is AgentStudio.TaskServer.Contracts.ModelAcceptanceAdmission.Accepted
                                        or AgentStudio.TaskServer.Contracts.ModelAcceptanceAdmission.Legacy)
                                {
                                    RecordRejection(task, RemoteDispatchRejection.QuotaEvidenceMissingCode, quotaPlan.Reason);
                                    continue;
                                }
                                var reason = AgentStudio.TaskServer.Contracts.ModelAcceptanceAdmissionPolicy.Refusal(
                                    req.RunnerName, key, modelDecision);
                                capabilityMismatch ??= reason;
                                RecordRejection(task,
                                    modelDecision == AgentStudio.TaskServer.Contracts.ModelAcceptanceAdmission.Unavailable
                                        ? "host-model-unavailable" : "host-capability-missing", reason, key);
                                continue;
                            }
                            if (quotaPlan.Outcome == QuotaAdmissionOutcome.Wait)
                                QuotaWaitMarker.Write(task.FolderPath, new QuotaWaitRecord
                                {
                                    CliType = task.CliType ?? "claude",
                                    StartedAt = now,
                                    ResetAt = quotaPlan.NextResetAt ?? now.AddMinutes(10),
                                    Reason = quotaPlan.Reason,
                                    Scope = "quota",
                                });
                            quotaAdmissionRecorder.EmitAdmissionDecision(task, quotaPlan, source: "remote-claim",
                                host: req.RunnerId);
                            RecordRejection(task, RemoteDispatchRejection.QuotaAdmissionCode, quotaPlan.Reason,
                                quotaCliType: quotaPlan.Selection?.Primary.CliType ?? CliTypes.Normalize(requestedCli),
                                quotaWindow: quotaPlan.Selection?.Quota?.Window);
                            logger.LogInformation(
                                "remote-runner-coding-claim-skipped-quota runner={Runner} task={TaskKey} outcome={Outcome} reason={Reason}",
                                req.RunnerName,
                                task.Key ?? task.TaskKey ?? task.Id,
                                quotaPlan.Outcome,
                                quotaPlan.Reason);
                            continue;
                        }
                        var cliType = quotaPlan.CliType;
                        var modelCapability = capabilityRegistry.CliModelCapabilityFor(
                            req.RunnerId.Trim(),
                            req.CapabilityInstanceId,
                            cliType);
                        // For version-gated Claude routes the claiming host's live acceptance
                        // is authoritative. Claude runners do not advertise a picker model list.
                        var supportedModels = modelCapability?.SupportedModels;
                        if (cliType == CliTypes.Claude && quotaPlan.Model is { } claudeModel
                            && ClaudeCliRelease.MinimumVersionForModel(claudeModel) is not null)
                            supportedModels = capabilityRegistry.ModelAdmission(req.RunnerId.Trim(), req.CapabilityInstanceId,
                                cliType, claudeModel) == AgentStudio.TaskServer.Contracts.ModelAcceptanceAdmission.Accepted
                                ? [claudeModel] : [];
                        var modelAdmission = ModelPinAdmissionPolicy.Evaluate(
                            cliType, quotaPlan.Model,
                            explicitlyPinned: CodingSelectionCalls.IsPinned(task) && !quotaPlan.IsFallback,
                            modelCapability?.InstalledVersion, supportedModels,
                            probeRequiresAttempt: UsesProviderFederation(task.ProjectName, cliType));
                        if (!modelAdmission.IsAllowed)
                        {
                            RecordRejection(
                                task,
                                modelAdmission.Code ?? ModelPinAdmissionPolicy.RejectionCode,
                                modelAdmission.Reason);
                            logger.LogWarning(
                                "remote-runner-coding-claim-skipped-model runner={Runner} task={TaskKey} cli={CliType} model={Model} reason={Reason}",
                                req.RunnerName,
                                task.Key ?? task.TaskKey ?? task.Id,
                                cliType,
                                quotaPlan.Model,
                                modelAdmission.Reason);
                            continue;
                        }
                        var requiredCapabilities = (req.RequiredCapabilities ?? [])
                            .Concat(ExecutionLocations.RequiredClassCapability(
                                ProjectExecutionPolicy.ResolveExecutionLocation(taskProjectSettings)) is { } hostClass
                                ? [hostClass] : Array.Empty<string>())
                            .Append(CapabilityProtocol.CodingExecutor)
                            .Append(CapabilityProtocol.CliExecution(cliType))
                            .Append(UsesProviderFederation(task.ProjectName, cliType)
                                ? ModelProviderAuthentication.Capability : CapabilityProtocol.ProviderAuthentication(cliType))
                            .Distinct(StringComparer.Ordinal)
                            .ToArray();
                        var capabilityAdmission = capabilityRegistry.EvaluateCodingAdmission(
                            req.RunnerId.Trim(),
                            req.CapabilityInstanceId,
                            requiredCapabilities);
                        if (!capabilityAdmission.Eligible)
                        {
                            foreach (var capability in ProviderAuthReprobeRequest(
                                         capabilityAdmission.Eligible,
                                         capabilityAdmission.Required) ?? [])
                                reprobeCapabilities.Add(capability);
                            capabilityMismatch ??= capabilityAdmission.Message;
                            RecordRejection(task, "capability-mismatch", capabilityAdmission.Message,
                                capabilityAdmission.Capability);
                            logger.LogInformation(
                                "remote-runner-coding-claim-skipped-capability runner={Runner} task={TaskKey} cli={CliType} reason={Reason}",
                                req.RunnerName,
                                task.Key ?? task.TaskKey ?? task.Id,
                                cliType,
                                capabilityAdmission.Message);
                            continue;
                        }
                        if (NeedsCodexResultsWrite(cliType, task) && req.CodexResultsWrite?.Ready != true)
                        {
                            var reason = ResultsWriteRefusal(taskProjectSettings, requiredCapabilities);
                            RecordRejection(task, RemoteDispatchRejection.CodexResultsWriteUnavailableCode,
                                reason, CapabilityProtocol.CodexResultsWrite);
                            capabilityMismatch ??= reason;
                            continue;
                        }
                        if (cliType == CliTypes.Codex && !UsesProviderFederation(task.ProjectName, cliType)
                            && codexSignIns.Refuse(req.RunnerId.Trim(), (id, name) =>
                                ProjectExecutionPolicy.IsAssignedRemote(taskProjectSettings, id, name)) is { } noSignIn)
                        {
                            RecordRejection(task, noSignIn.Code, noSignIn.Reason);
                            continue;
                        }
                        if (HostSignInUse(task.ProjectName, cliType) is { } signInUse
                            && leases.ClaudeRefusal(signInUse) is { } claudeRefusal)
                        {
                            HoldForClaudeCap(task, quotaPlan, claudeRefusal);
                            claudeCapReason = claudeRefusal;
                            continue;
                        }
                        var registryProject = projects.FindByStorageLocation(task.WatchPath)
                                              ?? projects.FindByIdOrDisplayName(task.ProjectName);
                        var targetBranch = taskProjectSettings.IntegrationBranch;
                        repository = RemoteProjectRepositoryResolver.Resolve(
                            registryProject,
                            targetBranch);
                        if (repository is not null)
                        {
                            var cached = string.IsNullOrWhiteSpace(clientId)
                                ? null
                                : clients.FindRunnerProjectPreflight(clientId, repository.ProjectId);
                            if (cached is not null
                                && string.Equals(cached.RegistrationFingerprint,
                                    ProjectDeliveryPreflightFingerprint.Create(repository), StringComparison.Ordinal)
                                && ProjectDeliveryPreflightPolicy.Applies(cached, now, req.RepositoryCredentialGeneration)
                                && !string.Equals(cached.Status, "ready", StringComparison.OrdinalIgnoreCase))
                            {
                                RecordRejection(
                                    task,
                                    "project-preflight-failed",
                                    $"project delivery preflight failed: {cached.Detail}");
                                failedPreflightCandidate ??= task;
                                failedPreflightRepository ??= repository;
                                failedProjectPreflight ??= cached;
                                repository = null;
                                continue;
                            }
                            // DS-0 (DS-D10 B): the remote claim applies the pick-gate
                            // scope rule as the local pickup does, against the leased
                            // running cards of the project and, under the in-flight
                            // window, every card that started and has not integrated.
                            // Slots stay with the host and project checks above.
                            var overlapWindow = OverlapWindows.Resolve(taskProjectSettings);
                            if (!overlapSets.TryGetValue(task.ProjectName, out var overlapSet))
                            {
                                overlapSet = OverlapComparisonSet.ForProject(
                                    liveSnapshot, task.ProjectName, overlapWindow, overlapGuard.Predict,
                                    overlapIntegration, repository.DefaultBranch);
                                overlapSets[task.ProjectName] = overlapSet;
                            }
                            var overlap = overlapGuard.Decide(
                                task,
                                overlapSet.Running,
                                OverlapComparisonSet.For(task, overlapSet.InFlight),
                                int.MaxValue, overlapWindow, "remote-claim", repository.DefaultBranch);
                            if (!overlap.Admitted)
                            {
                                RecordRejection(task, RunnerPickupWaitCodes.ParallelConflict, overlap.Reason);
                                if (overlap.IsScopeConflict) overlapBlocked.Add(task.Id);
                                continue;
                            }
                            candidate = task;
                            candidateQuotaPlan = quotaPlan;
                            candidateHostHealthFallback = hostHealthFallback;
                            break;
                        }

                        nonRemoteCapableProject = task.ProjectName;
                        RecordRejection(
                            task,
                            "repository-url-missing",
                            "project has no repositoryUrl");
                        if (registryProject is not null && !string.IsNullOrWhiteSpace(clientId))
                        {
                            var missingRepositoryDetail =
                                "repository URL is not configured; add the project's Repository URL before remote delivery";
                            var missingFingerprint = ProjectDeliveryPreflightFingerprint.CreateUnconfigured(
                                registryProject.Id,
                                targetBranch);
                            var existingMissing = clients.FindRunnerProjectPreflight(clientId, registryProject.Id);
                            if (existingMissing is null
                                || !string.Equals(existingMissing.RegistrationFingerprint, missingFingerprint, StringComparison.Ordinal)
                                || !string.Equals(existingMissing.Detail, missingRepositoryDetail, StringComparison.Ordinal))
                            {
                                clients.SetRunnerProjectPreflight(clientId, new RunnerProjectPreflight
                                {
                                    ProjectId = registryProject.Id,
                                    ProjectName = task.ProjectName,
                                    RegistrationFingerprint = missingFingerprint,
                                    TargetBranch = targetBranch,
                                    Status = "failed",
                                    Detail = missingRepositoryDetail,
                                    CheckedAt = now,
                                });
                            }
                        }
                        logger.LogWarning(
                            "remote-runner-project-not-remote-capable project={Project} task={TaskKey} reason=repository-url-not-configured",
                            task.ProjectName,
                            task.Key ?? task.TaskKey ?? task.Id);
                    }

                    foreach (var group in eligible.GroupBy(task => task.ProjectName, StringComparer.OrdinalIgnoreCase))
                        overlapGuard.FinishSweep(group.Key, req.AvailableSlots > (candidate is null ? 0 : 1)
                            && !string.Equals(candidate?.ProjectName, group.Key, StringComparison.OrdinalIgnoreCase)
                            && group.All(task => overlapBlocked.Contains(task.Id)));

                    if ((candidate is null || repository is null)
                        && failedPreflightCandidate is not null
                        && failedPreflightRepository is not null
                        && failedProjectPreflight is not null)
                    {
                        RecordRejection(
                            failedPreflightCandidate,
                            "project-preflight-failed",
                            $"project delivery preflight failed: {failedProjectPreflight.Detail}");
                        return Results.Ok(WithCapacity(new RunnerClaimResponse(
                            RunnerClaimStatus.PreflightFailed,
                            ProjectName: failedPreflightCandidate.ProjectName,
                            Message: $"Project delivery preflight failed: {failedProjectPreflight.Detail}",
                            ProjectId: failedPreflightRepository.ProjectId,
                            RepositoryUrl: failedPreflightRepository.RepositoryUrl,
                            DefaultBranch: failedPreflightRepository.DefaultBranch,
                            TaskKind: failedPreflightCandidate.Kind,
                            RegistrationFingerprint: ProjectDeliveryPreflightFingerprint.Create(failedPreflightRepository))));
                    }

                    if (candidate is null || repository is null)
                        return Results.Ok(WithCapacity(new RunnerClaimResponse(
                            RunnerClaimStatus.Empty,
                            Message: nonRemoteCapableProject is not null
                                ? $"project '{nonRemoteCapableProject}' is not remote-capable: repository URL is not configured"
                                : capabilityMismatch ?? refusedAcquireMessage
                                    ?? claudeCapReason,
                            ReprobeCapabilities: reprobeCapabilities.Count == 0
                                ? null
                                : reprobeCapabilities.ToArray())));

                    if (string.IsNullOrWhiteSpace(clientId))
                        return Results.Ok(WithCapacity(new RunnerClaimResponse(
                            RunnerClaimStatus.Invalid,
                            Message: "A registered host client identity is required for project delivery preflight.")));

                    var registrationFingerprint = ProjectDeliveryPreflightFingerprint.Create(repository);
                    // A scan that resumed after a refused acquire may reach another
                    // project than the one this preflight report was made for. That
                    // project then asks for its own preflight below.
                    if (req.ProjectPreflight is not null
                        && (scanFrom == 0 || string.Equals(req.ProjectPreflight.ProjectId, repository.ProjectId,
                            StringComparison.OrdinalIgnoreCase)))
                    {
                        if (!string.Equals(req.ProjectPreflight.ProjectId, repository.ProjectId, StringComparison.OrdinalIgnoreCase)
                            || !string.Equals(req.ProjectPreflight.RegistrationFingerprint, registrationFingerprint, StringComparison.Ordinal))
                        {
                            return Results.Ok(WithCapacity(new RunnerClaimResponse(
                                RunnerClaimStatus.Invalid,
                                ProjectName: candidate.ProjectName,
                                Message: "The project registration changed while delivery preflight was running. Retry the claim.",
                                ProjectId: repository.ProjectId,
                                RepositoryUrl: repository.RepositoryUrl,
                                DefaultBranch: repository.DefaultBranch,
                                RegistrationFingerprint: registrationFingerprint)));
                        }

                        var urlsMatch = SameRepositoryUrl(req.ProjectPreflight.FetchUrl, repository.RepositoryUrl)
                                        && SameRepositoryUrl(req.ProjectPreflight.PushUrl, repository.RepositoryUrl);
                        var succeeded = req.ProjectPreflight.Succeeded && urlsMatch;
                        var detail = urlsMatch
                            ? OneLine(req.ProjectPreflight.Detail)
                            : $"fetch and push URL must both match registered repository '{repository.RepositoryUrl}'";
                        var previousPreflight = clients.FindRunnerProjectPreflight(clientId, repository.ProjectId);
                        clients.SetRunnerProjectPreflight(clientId, new RunnerProjectPreflight
                        {
                            ProjectId = repository.ProjectId,
                            ProjectName = candidate.ProjectName,
                            RegistrationFingerprint = registrationFingerprint,
                            RepositoryUrl = repository.RepositoryUrl,
                            FetchUrl = req.ProjectPreflight.FetchUrl?.Trim() ?? "",
                            PushUrl = req.ProjectPreflight.PushUrl?.Trim() ?? "",
                            TargetBranch = repository.DefaultBranch,
                            Status = succeeded ? "ready" : "failed",
                            Detail = detail,
                            // Server receipt time is the cache authority. A host
                            // clock cannot make a stale proof live indefinitely.
                            CheckedAt = DateTime.UtcNow,
                            FirstFailedAt = succeeded ? null : previousPreflight is { Status: "failed" }
                                && previousPreflight.RegistrationFingerprint == registrationFingerprint
                                ? previousPreflight.FirstFailedAt ?? previousPreflight.CheckedAt
                                : DateTime.UtcNow,
                            CredentialGeneration = req.RepositoryCredentialGeneration,
                        });
                        logger.Log(succeeded ? LogLevel.Information : LogLevel.Warning,
                            "remote-runner-project-preflight project={Project} projectId={ProjectId} runner={Runner} status={Status} detail={Detail}",
                            candidate.ProjectName, repository.ProjectId, req.RunnerName, succeeded ? "ready" : "failed", detail);
                    }

                    var projectPreflight = clients.FindRunnerProjectPreflight(clientId, repository.ProjectId);
                    if (projectPreflight is null
                        || !string.Equals(projectPreflight.RegistrationFingerprint, registrationFingerprint, StringComparison.Ordinal)
                        || !ProjectDeliveryPreflightPolicy.Applies(projectPreflight, DateTime.UtcNow, req.RepositoryCredentialGeneration))
                    {
                        return Results.Ok(WithCapacity(new RunnerClaimResponse(
                            RunnerClaimStatus.PreflightRequired,
                            ProjectName: candidate.ProjectName,
                            Message: "A fresh project delivery preflight is required before this claim.",
                            ProjectId: repository.ProjectId,
                            RepositoryUrl: repository.RepositoryUrl,
                            DefaultBranch: repository.DefaultBranch,
                            TaskKind: candidate.Kind,
                            RegistrationFingerprint: registrationFingerprint)));
                    }

                    if (!string.Equals(projectPreflight.Status, "ready", StringComparison.OrdinalIgnoreCase))
                    {
                        RecordRejection(
                            candidate,
                            "project-preflight-failed",
                            $"project delivery preflight failed: {projectPreflight.Detail}");
                        return Results.Ok(WithCapacity(new RunnerClaimResponse(
                            RunnerClaimStatus.PreflightFailed,
                            ProjectName: candidate.ProjectName,
                            Message: $"Project delivery preflight failed: {projectPreflight.Detail}",
                            ProjectId: repository.ProjectId,
                            RepositoryUrl: repository.RepositoryUrl,
                            DefaultBranch: repository.DefaultBranch,
                            TaskKind: candidate.Kind,
                            RegistrationFingerprint: registrationFingerprint)));
                    }

                    var taskKey = TaskIdentity.AuthorityKey(candidate);
                    // From here the claim writes into the candidate's folder and
                    // moves it to Progress. Hold this card's admission mark until the
                    // claim ends so a draft deletion of this card refuses at once.
                    using var cardAdmission = TryEnterCardAdmission(candidate, $"remote claim by {req.RunnerName.Trim()}", out _);
                    if (cardAdmission is null || !Directory.Exists(candidate.FolderPath))
                        return Results.Ok(WithCapacity(new RunnerClaimResponse(RunnerClaimStatus.Empty,
                            Message: "The selected card is being deleted; retry the claim.")));
                    var currentRoute = FindTask(scanner, taskKey);
                    // AGT-4782: a park written before this mark was taken holds the card.
                    if (currentRoute?.OperatorPark is not null)
                        return Results.Ok(WithCapacity(new RunnerClaimResponse(RunnerClaimStatus.Empty,
                            Message: "The selected card was parked by an operator; retry the claim.")));
                    if (currentRoute is null || currentRoute.CliType != candidate.CliType ||
                        currentRoute.EstimatedSize != candidate.EstimatedSize || currentRoute.TaskType != candidate.TaskType ||
                        currentRoute.Mode != candidate.Mode || currentRoute.Title != candidate.Title ||
                        currentRoute.AllowWebAccess != candidate.AllowWebAccess ||
                        currentRoute.Model != candidate.Model || currentRoute.ThinkingLevel != candidate.ThinkingLevel ||
                        currentRoute.NextRoundRouteSetAt != candidate.NextRoundRouteSetAt ||
                        currentRoute.PinMode != candidate.PinMode || currentRoute.ModelExplicit != candidate.ModelExplicit ||
                        currentRoute.ThinkingLevelExplicit != candidate.ThinkingLevelExplicit ||
                        currentRoute.UseOwnSession != candidate.UseOwnSession)
                        return Results.Ok(WithCapacity(new RunnerClaimResponse(RunnerClaimStatus.Empty,
                            Message: "Card routing changed during admission. Retry the claim.")));
                    var runSpec = BuildRunSpec(candidate, settings, prompts, timeline, dossierMaintenance,
                        ResolveRunRoute(candidate, candidateQuotaPlan), decisionReceipts, orchestratorDefaults);
                    runSpec = AgentStudio.Runner.MechanicalFreshRunRoutePolicy.Qualify(
                        runSpec, candidate,
                        // A route change does not replace the floor of a pending mechanical round.
                        AgentStudio.Runner.SessionContinuationLedgerStore.PeekFreshReason(candidate.FolderPath)
                            is { } freshReason and not AgentStudio.Runner.SessionContinuationLedgerStore.RouteProviderChangedReason
                            ? freshReason
                            : (AgentStudio.Runner.SessionContinuationLedgerStore.PeekDelta(candidate.FolderPath) is null
                                ? null : "pending-mechanical-continuation"),
                        modelRouting);
                    runSpec = runSpec with
                    {
                        FederatedProviderAuth = UsesProviderFederation(candidate.ProjectName, runSpec.CliType),
                        // After the route is final: the level depends on the CLI that runs.
                        WebAccess = AgentStudio.TaskServer.Contracts.RunWebAccess.Decide(
                            runSpec.CliType, candidate.Mode, candidate.AllowWebAccess),
                    };
                    // Continuation can change the CLI after admission. Recheck before taking the lease.
                    if (NeedsCodexResultsWrite(runSpec.CliType, candidate) && req.CodexResultsWrite?.Ready != true)
                        return Results.Ok(WithCapacity(new RunnerClaimResponse(RunnerClaimStatus.Empty,
                            Message: "The selected route now requires the Codex sandbox. Retry the claim.")));
                    if (runSpec.FederatedProviderAuth && !FederationCapable(runSpec.CliType!))
                        return Results.Ok(WithCapacity(new RunnerClaimResponse(RunnerClaimStatus.Empty,
                            Message: "This project requires an enrolled coding runner with provider federation.")));
                    PromptEnrichmentPreparation? enrichmentPreparation = null;
                    try
                    {
                        var promptPath = Path.Combine(candidate.FolderPath, "prompt.md");
                        var authoredPrompt = File.Exists(promptPath)
                            ? await File.ReadAllTextAsync(promptPath, ct)
                            : string.Empty;
                        enrichmentPreparation =
                            promptEnrichment.Prepare(candidate, authoredPrompt, runSpec.Model,
                                launchCli: runSpec.CliType);
                    }
                    catch (Exception ex)
                    {
                        logger.LogError(ex,
                            "remote-runner-prompt-enrichment-blocked project={Project} task={TaskKey}",
                            candidate.ProjectName,
                            taskKey);
                        RecordRejection(
                            candidate,
                            "dispatch-preparation-failed",
                            $"prompt enrichment blocked dispatch: {ex.Message}");
                        return Results.Ok(new RunnerClaimResponse(
                            RunnerClaimStatus.Empty,
                            Message: $"Prompt enrichment blocked dispatch: {ex.Message}",
                            CodexRunsPerSignIn: codexRunsPerSignIn));
                    }
                    if (enrichmentPreparation?.Skills is { } preparedSkills
                        && AiOperatorDecisionGateway.AdmitSkills(preparedSkills, preparedSkills.Receipt.Candidates) is { } skillFailure)
                    {
                        RunSkillSelector.Bind(candidate, preparedSkills,
                            AiOperatorDecisionGateway.FactsSubjectKey(skillFailure.Code, taskKey,
                                new { preparedSkills.Receipt.ForecastId, preparedSkills.Receipt.Candidates }), skillFailure);
                        context.RequestServices.GetService<AgentStudio.DecisionRecords.StudioDecisionStore>()?.TryImportSkillReceipts(candidate);
                        RecordRejection(candidate, skillFailure.Code, skillFailure.Detail);
                        await humanReviewEscalation.EscalateAsync(candidate.Id, candidate.WatchPath,
                            candidate.ProjectName, HumanReviewEscalationCategories.AgentBlocked,
                            $"{skillFailure.Code}: {skillFailure.Detail}", ct, expectedSourceState: candidate.State);
                        return Results.Ok(WithCapacity(new RunnerClaimResponse(RunnerClaimStatus.Empty,
                            Message: skillFailure.Detail, AdmissionReason: skillFailure.Code)));
                    }
                    runSpec = AddPromptEnrichment(runSpec, enrichmentPreparation?.ContextMarkdown);
                    preparationHolds.PrepareForClaim(candidate);
                    remoteClaimFailures.PrepareForClaim(candidate);
                    remoteDeliveryFailures.PrepareForClaim(candidate);
                    // Resolve provenance before the lane move. The scanner may
                    // still publish the source-lane snapshot immediately after a
                    // successful transition, while the folder itself has moved.
                    var priorSessionEventCount = sessions
                        .ReadSessionEvents(candidate.Id, candidate.WatchPath)
                        .Count;
                    var concernRound = ReviewConcernRoundStore.Read(candidate.FolderPath);
                    var claimKey = string.IsNullOrWhiteSpace(req.IdempotencyKey)
                        ? $"claim:{taskKey}:{req.RunnerId.Trim()}:{Guid.NewGuid():N}"
                        : req.IdempotencyKey.Trim();
                    var briefVersion = BriefVersionStore.ReadOrCreate(candidate.FolderPath);
                    runSpec = runSpec with { BriefVersion = briefVersion };
                    if (!overlapGuard.ValidateLive(candidate))
                    {
                        RecordRejection(candidate, "dispatch-plan-refresh", "The live dispatch plan or lease changed; wait for the next claim.");
                        return Results.Ok(WithCapacity(new RunnerClaimResponse(RunnerClaimStatus.Empty,
                            Message: "The live dispatch plan or lease changed; retry the claim.")));
                    }
                    // AGT-5431: a review claim does not wait for the claim gate, so
                    // the memory check is repeated together with the acquire.
                    var routeOrigin = CodingRoutePolicy.Origin(candidate, candidateQuotaPlan);
                    var acquire = hostStarts.TryStart(req.RunnerId.Trim(), req.Hostname,
                        () => leases.GuardClaim(candidate, repository.DefaultBranch,
                        () => leases.TryAcquire(new RunLeaseAcquireRequest(
                        taskKey, req.RunnerId.Trim(), req.RunnerName.Trim(), req.Hostname,
                        req.Pid, req.BackendName, req.RequestedTtlSeconds,
                        repository.RepositoryId,
                        SourceRunAttemptId: recoveredSources.GetValueOrDefault(taskKey),
                        IdempotencyKey: claimKey)
                    {
                        ClientId = string.IsNullOrWhiteSpace(clientId) ? null : clientId,
                        LeaseInstanceId = req.CapabilityInstanceId,
                        BriefVersion = briefVersion,
                        SignInPool = runSpec.FederatedProviderAuth
                            ? RunLeaseAcquireRequest.FederatedSignInPool : CliTypes.Normalize(runSpec.CliType),
                    }, req.Inventory, HostSignInUse(candidate.ProjectName, runSpec.CliType),
                        new SelectionRoute(runSpec.CliType!, runSpec.Model, runSpec.ThinkingLevel), routeOrigin)), out var start);
                    if (acquire is null)
                        return Results.Ok(WithCapacity(new RunnerClaimResponse(
                            RunnerClaimStatus.Empty, Message: start.Detail), start.ReasonCode));
                    if (!acquire.Granted || acquire.Lease is null)
                    {
                        logger.LogWarning(
                            "remote-runner-lease-acquire-refused project={Project} task={TaskKey} runner={Runner} outcome={Outcome} message={Message}",
                            candidate.ProjectName, taskKey, req.RunnerName, acquire.Outcome, acquire.Message);
                        var refusedPending = leases.PendingCompletion(taskKey);
                        if (refusedPending is not null)
                            RecordRejection(candidate, RemoteDispatchRejection.CompletionPendingCode,
                                CompletionPendingReason(refusedPending), leaseRefused: true);
                        else if (acquire.Outcome == ClaudeParallelCap.Code && candidateQuotaPlan is not null)
                            HoldForClaudeCap(candidate, candidateQuotaPlan, acquire.Message ?? acquire.Outcome, leaseRefused: true);
                        else
                            RecordRejection(candidate, "lease-acquire-refused",
                                $"Lease acquire refused: {acquire.Outcome}: {acquire.Message ?? "no detail"}", leaseRefused: true);
                        refusedAcquireMessage = acquire.Message ?? acquire.Outcome;
                        // AGT-4774: continue with the next card of the window. A
                        // refusal that already spent this delivery key on an
                        // attempt (a released conflict claim) stays the answer, so
                        // a replay of the key can never name two attempts.
                        if (leases.TryReplayAcquire(req.RunnerId.Trim(), claimKey) is not null)
                            return Results.Ok(WithCapacity(new RunnerClaimResponse(
                                RunnerClaimStatus.Empty, Message: refusedAcquireMessage)));
                        scanFrom = scanWindow.IndexOf(candidate) + 1;
                        continue;
                    }

                    if (hostPause.Admission == HostPreparationAdmission.OneCard)
                        hostPauses.RecordTestCard(claimHost, candidate, taskKey, acquire.Lease.AttemptId!);
                    overlapGuard.Claimed(candidate, acquire.Lease.AttemptId);
                    stops.RetireSuperseded(taskKey, acquire.Lease.AttemptId, acquire.Lease.FencingToken);
                    var stashedIntent = candidate.PendingIntent is null
                        ? null
                        : mutations.ReadAndStashPendingIntent(candidate.FolderPath);
                    runSpec = AddStashedFollowUp(
                        runSpec,
                        stashedIntent,
                        acquire.Lease.AttemptId);
                    MoveJobOutcome move;
                    try
                    {
                        if (enrichmentPreparation?.Skills is { } selected)
                        {
                            runSpec = runSpec with
                            {
                                SkillSelection = RunSkillSelector.Bind(candidate, selected, acquire.Lease.AttemptId!),
                                SkillPlatformRules = enrichmentPreparation.SkillPlatformRules,
                            };
                            context.RequestServices.GetService<AgentStudio.DecisionRecords.StudioDecisionStore>()?.TryImportSkillReceipts(candidate);
                        }
                        dispatchRejections.Clear(candidate);
                        move = await transitions.MoveAsync(
                            candidate.Id, TaskStates.Progress, candidate.WatchPath, ct,
                            cause: $"remote-runner:{req.RunnerName.Trim()}",
                            authorityWrite: new AttemptWriteReference(
                                acquire.Lease.AttemptId!,
                                acquire.Lease.FencingToken,
                                acquire.Lease.AuthorityEpoch,
                                $"lane-claim:{claimKey}"),
                            transitionCause: LaneChangeCauses.Claimed);
                    }
                    catch
                    {
                        if (stashedIntent is not null)
                            mutations.RollbackStashedPendingIntent(candidate.FolderPath);
                        leases.Release(new RunLeaseReleaseRequest(
                            taskKey, acquire.Lease.LeaseId, acquire.Lease.FencingToken, req.RunnerId.Trim(),
                            acquire.Lease.AttemptId, acquire.Lease.AuthorityEpoch,
                            $"claim-exception-rollback:{taskKey}:{acquire.Lease.LeaseId}"));
                        throw;
                    }
                    if (move.Status != MoveJobStatus.Success)
                    {
                        if (stashedIntent is not null)
                            mutations.RollbackStashedPendingIntent(candidate.FolderPath);
                        leases.Release(new RunLeaseReleaseRequest(
                            taskKey, acquire.Lease.LeaseId, acquire.Lease.FencingToken, req.RunnerId.Trim(),
                            acquire.Lease.AttemptId, acquire.Lease.AuthorityEpoch,
                            $"claim-rollback:{taskKey}:{acquire.Lease.LeaseId}"));
                        logger.LogWarning(
                            "remote-runner-claim-move-failed project={Project} task={TaskKey} runner={Runner} status={Status} message={Message}",
                            candidate.ProjectName, taskKey, req.RunnerName, move.Status, move.Message);
                        RecordRejection(
                            candidate,
                            "dispatch-transition-failed",
                            $"claim move refused: {move.Status} {move.Message}");
                        return Results.Ok(WithCapacity(new RunnerClaimResponse(
                            RunnerClaimStatus.Empty, Message: $"claim move refused: {move.Status} {move.Message}")));
                    }
                    CaptureRemoteRunVersions(context.RequestServices, candidate, runSpec, acquire.Lease.AttemptId!, logger);
                    // The claim immediately records and then projects its run.
                    // Publish the new lane synchronously instead of waiting for
                    // the filesystem watcher's debounce window.
                    scanner.InvalidateCache();
                    scanner.PublishCoreFromKnownFolder(candidate.FolderPath);
                    logger.LogInformation(
                        "remote-runner-task-claimed project={Project} projectId={ProjectId} task={TaskKey} runner={Runner} lease={LeaseId} token={FencingToken} repositorySource={RepositorySource} defaultBranch={DefaultBranch}",
                        candidate.ProjectName, repository.ProjectId, taskKey, req.RunnerName, acquire.Lease.LeaseId,
                        acquire.Lease.FencingToken, repository.Source, repository.DefaultBranch);
                    claimDecisions.Claimed(req.RunnerId.Trim(), req.RunnerName.Trim(), candidate.ProjectName, taskKey);
                    // AGT-2751: document the admission decision this claim was
                    // actually launched with, and - when it switched CLI families -
                    // persist a durable marker (there is no long-lived ProjectRunner
                    // instance for a remote-claimed job to hold this in memory) so
                    // the card badge / status bar reflect the fallback exactly as
                    // they do for a local run.
                    var claimedFolderPath = move.NewFolderPath ?? candidate.FolderPath;
                    AgentStudio.Integration.MergeRoundDependencies.RecordStart(timeline, claimedFolderPath, candidate,
                        waitsOn, dependencyStatuses, settings.Get(candidate.ProjectName).IntegrationBranch,
                        acquire.Lease.AttemptId);
                    if (candidateQuotaPlan is not null)
                    {
                        var claimedInfo = candidate with { FolderPath = claimedFolderPath };
                        if (candidateQuotaPlan.Qualification is { } decision)
                            await qualification.RecordDecisionAsync(claimedFolderPath,
                                decision.ForLaunch(runSpec.CliType, runSpec.Model, runSpec.ThinkingLevel), CancellationToken.None);
                        quotaAdmissionRecorder.EmitAdmissionDecision(claimedInfo, candidateQuotaPlan, source: "remote-claim",
                            host: req.RunnerId, attemptId: acquire.Lease.AttemptId);
                        QuotaWaitMarker.Clear(claimedInfo.FolderPath);
                        if (candidateQuotaPlan.IsFallback)
                        {
                            if (candidateHostHealthFallback)
                            {
                                var switchReceipt = new ModelSelectionEvent
                                {
                                    Kind = "switched", Consumer = "remote-claim", Host = req.RunnerId,
                                    Project = candidate.ProjectName, TaskKey = taskKey,
                                    AttemptId = acquire.Lease.AttemptId,
                                    From = new ModelSelectionRoute(candidate.CliType, candidate.Model,
                                        candidate.ThinkingLevel),
                                    To = new ModelSelectionRoute(candidateQuotaPlan.CliType,
                                        candidateQuotaPlan.Model, candidateQuotaPlan.ThinkingLevel),
                                    Rule = candidateQuotaPlan.ModelFallback?.Reason ?? "model-capacity",
                                    Reason = candidateQuotaPlan.Reason,
                                };
                                selectionLedger.Append(switchReceipt);
                                timeline.Append(claimedFolderPath, "model.switched", TimelineActors.System,
                                    $"Model selection event {switchReceipt.Id}.",
                                    runId: acquire.Lease.AttemptId,
                                    details: new Dictionary<string, string>
                                    {
                                        ["selectionEventId"] = switchReceipt.Id,
                                    });
                            }
                            QuotaFallbackMarker.Write(claimedFolderPath, new QuotaFallbackRecord
                            {
                                CliType = candidateQuotaPlan.CliType,
                                Model = candidateQuotaPlan.Model,
                                ThinkingLevel = candidateQuotaPlan.ThinkingLevel,
                                Reason = candidateQuotaPlan.Reason,
                                ModelFallback = candidateQuotaPlan.ModelFallback,
                            }, logger);
                            quotaAdmissionRecorder.EmitFallbackActivated(
                                claimedInfo,
                                CliTypes.Normalize(candidate.CliType),
                                candidate.Model,
                                new CliRouteDecision(
                                    candidateQuotaPlan.CliType, candidateQuotaPlan.Model, candidateQuotaPlan.ThinkingLevel,
                                    true, candidateQuotaPlan.Reason, CapEvaluation.NotBlocked),
                                source: "remote-claim",
                                modelFallback: candidateQuotaPlan.ModelFallback);
                        }
                        else
                        {
                            QuotaFallbackMarker.Clear(claimedFolderPath, logger);
                        }
                    }
                    var graceRunsRemaining = settings.ConsumeBuildProfileRevalidationGraceRun(candidate.ProjectName);
                    if (graceRunsRemaining is not null)
                    {
                        logger.LogWarning(
                            "build-profile-revalidation-grace-consumed project={Project} task={TaskKey} remainingRuns={RemainingRuns}",
                            candidate.ProjectName, taskKey, graceRunsRemaining);
                    }
                    var remoteTrigger = BuildRemoteClaimTrigger(
                        candidate.OwnerClientId,
                        candidate.PendingIntent,
                        priorSessionEventCount,
                        concernRound,
                        acquire.Lease.RunnerId,
                        acquire.Lease.AttemptId ?? string.Empty);
                    sessions.AppendSessionEventToFolder(claimedFolderPath, new SessionEvent
                    {
                        Ts = acquire.Lease.AcquiredAt,
                        Kind = "start",
                        Trigger = remoteTrigger.Trigger,
                        TriggeredBy = remoteTrigger.TriggeredBy,
                        TriggerReason = remoteTrigger.TriggerReason,
                        TriggerSource = remoteTrigger.TriggerSource,
                        ReviewFindingIds = remoteTrigger.ReviewFindingIds,
                        Cli = "remote-runner",
                        ExecutionCli = runSpec.CliType,
                        RunAttemptId = acquire.Lease.AttemptId,
                        DispatchDecisionId = overlapGuard.TakeDecisionId(candidate),
                        Model = runSpec.Model,
                        ThinkingLevel = runSpec.ThinkingLevel,
                        // An older runner ignores the level, so the record claims none.
                        WebAccess = req.EnforcesWebAccess ? runSpec.WebAccess : null,
                        RouteOrigin = routeOrigin,
                        RouteChange = CodingRoutePolicy.RouteChange(candidate, runSpec.CliType,
                            runSpec.Model, runSpec.ThinkingLevel, candidateQuotaPlan),
                        Cwd = candidate.FolderPath,
                        ExecutionLocation = new TaskExecutionLocation
                        {
                            State = TaskExecutionStates.RemoteRunning,
                            ExecutionKind = "remote",
                            RunnerId = acquire.Lease.RunnerId,
                            ClientId = acquire.Lease.ClientId ?? acquire.Lease.RunnerId,
                            HostDisplayName = string.IsNullOrWhiteSpace(acquire.Lease.RunnerName) ? acquire.Lease.Hostname : acquire.Lease.RunnerName,
                            ConfiguredRunnerId = ProjectExecutionPolicy.ResolveExecutionLocation(settings.Get(candidate.ProjectName)),
                            StartedAt = acquire.Lease.AcquiredAt,
                            LastHeartbeat = acquire.Lease.LastHeartbeatAt,
                            LastActivityAt = acquire.Lease.LastHeartbeatAt,
                            ProcessId = acquire.Lease.Pid > 0 ? acquire.Lease.Pid : null,
                            Branch = candidate.Provenance?.Branch,
                            WorktreePath = candidate.FolderPath,
                            ConnectionState = "connected",
                            LeaseState = "active",
                            TrustReason = "Captured from the fenced run lease granted by the task server.",
                        },
                    }, candidate.Id);
                    // One more lease is now held by this host. Free slots follow from
                    // the central ceiling, not from the daemon's reported headroom.
                    var occupiedAfterClaim = hostActiveRuns + 1;
                    var freeAfterClaim = capacityTargets is null
                        ? Math.Max(0, req.AvailableSlots - 1)
                        : HostCapacityPolicy.FreeSlots(capacityTargets.MaxParallelism, occupiedAfterClaim);
                    if (runnerPrincipal is not null)
                        accessSecurity.RecordRunnerActivity(
                            runnerPrincipal.RunnerId,
                            occupiedAfterClaim,
                            freeAfterClaim,
                            claimed: true);
                    if (!string.IsNullOrWhiteSpace(clientId))
                        clients.RecordRunnerActivity(
                            clientId,
                            occupiedAfterClaim,
                            freeAfterClaim,
                            claimed: true,
                            seedMaxParallelism: seedCeiling,
                            effectiveMaxParallelism: req.EffectiveMaxParallelism,
                            effectiveMaxParallelismAppliedAt: req.EffectiveMaxParallelismAppliedAt,
                            claimProject: (projects.FindByStorageLocation(candidate.WatchPath)
                                ?? projects.FindByIdOrDisplayName(candidate.ProjectName))?.Id,
                            claimTask: taskKey, claimLease: acquire.Lease.LeaseId, claimAcquiredAt: acquire.Lease.AcquiredAt);
                    if (runnerPrincipal is not null)
                    {
                        accessSecurity.AppendRunAudit(new RunSecurityAuditEvent(
                            DateTime.UtcNow, "claim", taskKey, candidate.ProjectName,
                            InitiatingPrincipal(candidate.OwnerClientId), runnerPrincipal.RunnerId, runnerPrincipal.CredentialId,
                            acquire.Lease.FencingToken));
                    }
                    logger.LogInformation(
                        "remote-runner-run-spec task={TaskKey} cli={CliType} model={Model} thinking={ThinkingLevel} permission={PermissionMode} context={ContextMode}",
                        taskKey,
                        runSpec.CliType,
                        runSpec.Model ?? "<cli-default>",
                        runSpec.ThinkingLevel ?? "<cli-default>",
                        runSpec.PermissionMode,
                        runSpec.ContextMode);
                    // AGT-2870: a continuation round opened for a lost worker starts
                    // its worktree on the salvage that round was opened for. The
                    // record is consumed here so a later, unrelated claim of the
                    // same card can never be prepared on a stale generation. A
                    // review fix-round base (AGT-3056) stays until its run completes.
                    ClaimReturnStore.Save(claimedFolderPath, candidate, acquire.Lease.AttemptId!);
                    var continuationBase = ContinuationBaseStore.ConsumeForClaim(claimedFolderPath);
                    if (continuationBase is not null)
                    {
                        logger.LogInformation(
                            "remote-claim-continuation-base task={TaskKey} ref={Ref} sha={Sha} reason={Reason} priorAttempt={PriorAttempt}",
                            taskKey,
                            continuationBase.Ref,
                            continuationBase.CommitSha,
                            continuationBase.Reason,
                            continuationBase.AttemptId);
                    }
                    return Results.Ok(WithCapacity(new RunnerClaimResponse(
                        RunnerClaimStatus.Claimed,
                        taskKey,
                        candidate.Id,
                        candidate.ProjectName,
                        acquire.Lease,
                        ProjectId: repository.ProjectId,
                        RepositoryUrl: repository.RepositoryUrl,
                        DefaultBranch: repository.DefaultBranch,
                        TaskKind: candidate.Kind,
                        LeaseInstanceId: req.CapabilityInstanceId,
                        RunSpec: runSpec,
                        ContinuationBaseRef: continuationBase?.Ref,
                        ContinuationBaseSha: continuationBase?.CommitSha,
                        ContinuationBaseReason: continuationBase?.Reason,
                        PreviousSession: candidateQuotaPlan?.ReturnedToCardRoute == true
                            ? null : CodingSelectionCalls.PreviousSession(candidate, claimedFolderPath, runSpec),
                        MechanicalDelta: AgentStudio.Runner.SessionContinuationLedgerStore.ConsumeDelta(claimedFolderPath),
                        FreshRunReason: AgentStudio.Runner.SessionContinuationLedgerStore.ConsumeFreshReason(claimedFolderPath)
                            ?? (candidateQuotaPlan?.ReturnedToCardRoute == true ? CodingRoutePolicy.CardRouteAvailable : null)), admission.ReasonCode));
                }
            }
            catch (Exception ex) when (HostDiskWriteFailure.IsDiskFull(ex))
            {
                logger.LogError(ex, "runner-claim-infrastructure-disk-full host={Host}", req.Hostname);
                return Results.Ok(DiskFullClaim(req.Hostname) with { CodexRunsPerSignIn = codexRunsPerSignIn });
            }
            finally
            {
                ClaimGate.Release();
            }
        }).WithPublicDemoExecutionDenied(ExecutionAdmissionPath.Claim).WithCodingClaimReprobes();

        app.MapPost("/api/runner/completion", async (
            RemoteRunCompletionRequest req,
            HttpContext context,
            TaskScannerService scanner,
            TaskTransitionService transitions,
            RunLeaseService leases,
            AttemptAuthorityService authority,
            ReviewAttemptTaskLifecycleService reviewAttemptLifecycle,
            TaskSessionLog sessions,
            TimelineLog timeline,
            TimeProvider clock,
            AccessSecurityStore accessSecurity,
            WorkspaceArtifactCommitService artifactCommits,
            AgentStudio.Registry.ProjectRegistry projects,
            AgentStudio.Projects.ProjectSettingsService projectSettings,
            RemoteReviewPlanBuilder remoteReviewPlans,
            TaskMutationService mutations,
            RemoteTokenReceiptService tokenReceipts,
            GitService git,
            TaskStateMachine states,
            OrchestratorChatLog chatLog,
            OrchestratorLog orchestratorLog,
            HumanReviewEscalation humanReviewEscalation,
            RunTimeoutContinuationService timeoutContinuations,
            RemoteRunStopRequestStore stops,
            ProviderRejectionContinuationService providerRejectionContinuations,
            ModelSelectionLedger selectionLedger,
            ModelRoutingPolicyRegistry modelRouting,
            IModelEquivalenceCatalog equivalenceCatalog,
            V1ReviewExecutorRegistry capabilityRegistry,
            QuotaAdmissionService quotaAdmission,
            MonolithOrchestrationStore orchestration,
            DecisionGroundsCollector decisionGrounds,
            AiOperatorDecisionGateway aiOperator,
            OrchestratorDecisionStore decisionReceipts,
            ReviewInputDecisionGateway reviewInputDecisions,
            AgentStudio.Projects.RunTimeRecorder runTime,
            HostPreparationPauses hostPauses,
            IConfiguration configuration,
            ILoggerFactory loggerFactory,
            CancellationToken ct) =>
        {
            if (!RunnerMatches(context, req.RunnerId)) return Results.Unauthorized();
            await ClaimGate.WaitAsync(ct);
            try
            {
            var remoteClaimFailures = new RemoteClaimFailureBudget(
                loggerFactory.CreateLogger<RemoteClaimFailureBudget>(),
                configuration.GetValue("Runner:RemoteClaimFailureBudget", RemoteClaimFailureBudget.MaxAttempts));
            var remoteDeliveryFailures = new RemoteDeliveryFailureStore(
                loggerFactory.CreateLogger<RemoteDeliveryFailureStore>());
            var reportedOutcome = req.Outcome ?? string.Empty;
            // The gate is held: read this card, do not wait for the whole index.
            var task = scanner.ReadKnownCard(req.TaskKey) is { } addressed && addressed.State != TaskStates.Archive
                ? addressed
                : scanner.ScanAllJobs().FirstOrDefault(t =>
                    string.Equals(t.TaskKey, req.TaskKey, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(t.Id, req.TaskKey, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(t.Key, req.TaskKey, StringComparison.OrdinalIgnoreCase));
            if (task is null)
                return Results.NotFound(new RemoteRunCompletionResponse(
                    req.TaskKey, reportedOutcome, TaskStates.Progress, $"No task '{req.TaskKey}'."));

            // AGT-5018: a delivered concept that asks for input completes as Done; the
            // reported status and its question stay on the card for the concept review.
            var reportedStatus = reportedOutcome.Trim().ToLowerInvariant();
            var outcome = MonolithTransitionAdapter.TransitionDecisionPolicyConceptCompletionOutcome(
                reportedStatus, TaskModes.IsConcept(task.Mode),
                ReviewSubjectStore.IsValidResultSha(req.ResultSha)
                && !string.IsNullOrWhiteSpace(req.AttemptChainId)
                && string.Equals(req.AttemptChainId, req.LeaseId, StringComparison.Ordinal));
            var repositoryPreparationFailed = outcome == "environmentfailure"
                && CodingPreparationFailure.IsPreparationFailure(req.Reason);
            var preparationHolds = new CodingPreparationHolds(timeline, clock);
            var providerSignInExpired = req.OutcomeDecision?.Outcome
                == AgentStudio.TaskServer.Contracts.ExecutionOutcomeKind.ProviderSignInExpired;
            var modelCapacity = req.OutcomeDecision?.Outcome
                == AgentStudio.TaskServer.Contracts.ExecutionOutcomeKind.TransientModelCapacity;
            var providerRejection = req.OutcomeDecision?.Outcome
                                    == AgentStudio.TaskServer.Contracts.ExecutionOutcomeKind.ProviderRejectedRequest
                ? req.OutcomeDecision.ProviderRejection
                : modelCapacity
                    ? new AgentStudio.TaskServer.Contracts.ProviderRequestRejection(
                        "model_capacity", null, "Selected model is at capacity.")
                    : null;
            var targetState = MonolithTransitionAdapter.TransitionDecisionPolicyCompletionLane(outcome, providerRejection is not null);
            var operatorStopped = string.Equals(outcome, "stopped", StringComparison.Ordinal);
            if (targetState.Length == 0)
                return Results.BadRequest(new RemoteRunCompletionResponse(
                    req.TaskKey, reportedOutcome, TaskStates.Progress,
                    "Outcome must be Done, NoOp, Blocked, NeedsInput, Unknown, EnvironmentFailure, Stopped, MechanicalFallback, or TransientFailure."));

            if (targetState == TaskStates.AutoReview
                && (!ReviewSubjectStore.IsValidResultSha(req.ResultSha)
                    || string.IsNullOrWhiteSpace(req.AttemptChainId)
                    || !string.Equals(req.AttemptChainId, req.LeaseId, StringComparison.Ordinal)))
            {
                return Results.BadRequest(new RemoteRunCompletionResponse(
                    req.TaskKey, reportedOutcome, TaskStates.Progress,
                    "Done/NoOp completion requires a full fenced ResultSha and AttemptChainId equal to the current lease id.",
                    RunAttemptId: req.AttemptId,
                    FailureClassification: AttemptWriteStatus.Invalid.ToString()));
            }

            if (string.IsNullOrWhiteSpace(req.AttemptId)
                || !req.AuthorityEpoch.HasValue
                || string.IsNullOrWhiteSpace(req.IdempotencyKey))
            {
                return Results.Conflict(new RemoteRunCompletionResponse(
                    req.TaskKey, reportedOutcome, TaskStates.Progress,
                    "Attempt ID, fence, authority epoch, and idempotency key are required for Remote completion.",
                    RunAttemptId: req.AttemptId,
                    FailureClassification: AttemptWriteStatus.Invalid.ToString()));
            }

            var attemptId = req.AttemptId.Trim();
            if (req.SessionContinuation is { } sessionEvidence
                && (!string.Equals(sessionEvidence.AttemptId, attemptId, StringComparison.Ordinal)
                    || !string.Equals(sessionEvidence.TaskKey, req.TaskKey, StringComparison.OrdinalIgnoreCase)))
                return Results.BadRequest(new RemoteRunCompletionResponse(
                    req.TaskKey, reportedOutcome, TaskStates.Progress,
                    "Session continuation evidence does not match the fenced attempt."));
            var epoch = req.AuthorityEpoch.Value;
            if (!string.IsNullOrWhiteSpace(req.ImmutableResultRef)
                && !string.IsNullOrWhiteSpace(req.ResultSha))
            {
                string expectedResultRef;
                try
                {
                    expectedResultRef =
                        AgentStudio.TaskServer.Contracts.FencedGitRefs.ImmutableResult(
                            attemptId,
                            req.FencingToken,
                            req.ResultSha);
                }
                catch (ArgumentException ex)
                {
                    return Results.BadRequest(new RemoteRunCompletionResponse(
                        req.TaskKey,
                        reportedOutcome,
                        TaskStates.Progress,
                        ex.Message,
                        RunAttemptId: attemptId,
                        FailureClassification: AttemptWriteStatus.Invalid.ToString()));
                }
                if (!string.Equals(
                        req.ImmutableResultRef,
                        expectedResultRef,
                        StringComparison.Ordinal))
                {
                    return Results.BadRequest(new RemoteRunCompletionResponse(
                        req.TaskKey,
                        reportedOutcome,
                        TaskStates.Progress,
                        $"Immutable result ref must be '{expectedResultRef}' for the current fenced attempt.",
                        RunAttemptId: attemptId,
                        FailureClassification: AttemptWriteStatus.SubjectMismatch.ToString()));
                }
            }
            // Result-SHA is independent authority. A salvage commit is useful
            // evidence, but it must never be promoted into the review subject.
            var resultSha = req.ResultSha;
            var completionKey = req.IdempotencyKey.Trim();
            AgentStudio.TaskServer.Contracts.ImmutableResultEnvelope? resultEnvelope = null;
            string? resultEnvelopeDigest = null;
            var leasedRun = authority.GetRun(attemptId);
            var runHost = CodingPreparationHolds.Host(leasedRun?.Lease?.HostId, req.RunnerId);
            var worktreeBlocked = (req.GateItems ?? []).Any(item =>
                item.TrimStart().StartsWith(
                    HumanReviewEscalationCategories.WorktreeBlocked + ":",
                    StringComparison.OrdinalIgnoreCase));
            var activeDecisionStop = stops.Peek(req.TaskKey);
            var decisionStopRequested = activeDecisionStop?.Reason == RemoteRunStopReasons.DecisionStop
                && activeDecisionStop.AttemptId == attemptId
                && activeDecisionStop.FencingToken == req.FencingToken;
            var envelopeDecision = RemoteCompletionEnvelopePolicy.Decide(
                requiresEnvelope: !TaskModes.IsReportOnly(task.Mode)
                                  && !worktreeBlocked
                                  && !decisionStopRequested,
                outcome,
                runAttemptKnown: leasedRun is not null,
                hasResultSha: ReviewSubjectStore.IsValidResultSha(req.ResultSha),
                hasBaseSha: ReviewSubjectStore.IsValidResultSha(req.BaseSha),
                hasImmutableResultRef: !string.IsNullOrWhiteSpace(req.ImmutableResultRef),
                hasArtifactManifestDigest: IsSha256(req.ArtifactManifestDigest),
                reportedReason: req.Reason);
            var responseOutcome = reportedOutcome;
            string? unverifiedDelivery = null;
            if (envelopeDecision.ShouldPersist)
            {
                resultEnvelope = new AgentStudio.TaskServer.Contracts.ImmutableResultEnvelope(
                    leasedRun!.RepositoryId,
                    attemptId,
                    req.BaseSha!,
                    resultSha!,
                    req.ImmutableResultRef!,
                    null,
                    req.ArtifactManifestDigest!,
                    RepositoryUrl: req.Repository);
                resultEnvelopeDigest =
                    AgentStudio.TaskServer.Contracts.ResultEnvelopeDigest.Compute(resultEnvelope);
            }
            else if (envelopeDecision.ShouldFailDelivery)
            {
                outcome = envelopeDecision.AuthorityOutcome;
                responseOutcome = RemoteDeliveryFailurePolicy.DeliveryFailed;
                targetState = TaskStates.Ready;
                unverifiedDelivery = envelopeDecision.Reason;
            }
            RemoteTokenReceiptResult? tokenReceipt = null;
            RemoteTokenReceiptResult PersistReceipt() => tokenReceipts.PersistFromLog(
                task,
                attemptId,
                req.RunnerId,
                req.OutcomeDecision?.RawFacts.EffectiveModel,
                req.SessionContinuation);
            IResult ReceiptPersistenceFailure() => Results.Problem(
                statusCode: StatusCodes.Status503ServiceUnavailable,
                title: "Status command receipt persistence failed",
                detail: $"The card counters for run {attemptId} could not be saved. Retry completion.");

            var abandonmentReceipt = MonolithTransitionAdapter.AbandonsCodingCompletion(task.State)
                ? AttemptAuthorityService.BacklogCompletionReceipt(req.TaskKey, attemptId)
                : null;
            var settled = authority.SettleRun(new SettleRunAttemptRequest
            {
                Write = new AttemptWriteReference(
                    attemptId,
                    req.FencingToken,
                    epoch,
                    completionKey),
                Outcome = outcome,
                ResultSha = resultSha,
                Reason = unverifiedDelivery ?? req.Reason,
                ExecutorId = req.RunnerId,
                LeaseId = req.LeaseId,
                ExpectedTaskKey = req.TaskKey,
                RequireResultSha = outcome is ("done" or "noop"),
                ResultEnvelope = resultEnvelope,
                ResultEnvelopeDigest = resultEnvelopeDigest,
                RequiresCompletionReceipt = true,
            }, () =>
            {
                tokenReceipt = PersistReceipt();
                if (tokenReceipt is { Persisted: false, StatusCommands: not null }) return false;
                if (repositoryPreparationFailed && task.State == TaskStates.Progress
                    && !hostPauses.RecordFailure(task, runHost, req.RunnerId, context.Items["ClientId"] as string,
                        attemptId, CodingPreparationFailure.ReleaseOutcome, req.Reason))
                    preparationHolds.Record(task, runHost, attemptId, req.Reason!, mutations.ReadStashedPendingIntent(task.FolderPath));
                return true;
            }, abandonmentReceipt);
            if (settled.Status == AttemptWriteStatus.ReceiptPersistenceFailed)
                return ReceiptPersistenceFailure();
            if (!settled.Accepted)
            {
                var response = new RemoteRunCompletionResponse(
                    req.TaskKey, reportedOutcome, task.State, settled.Message,
                    RunAttemptId: attemptId,
                    FailureClassification: settled.Status.ToString());
                return settled.Status == AttemptWriteStatus.Invalid
                    ? Results.BadRequest(response)
                    : Results.Conflict(response);
            }
            if (settled.RunAttempt?.CompletionReceipt is { } receipt)
                return Results.Ok(receipt);
            // AGT-4790: the authority matched this replay to a settlement whose
            // settle key was trimmed. Once the card has left Progress, the
            // completion's lane hand-off has been overtaken: record the receipt
            // from server evidence and never move the card. A refusal is not a
            // displacement, so the runner keeps its completion and retries.
            if (settled.Message == AttemptAuthorityService.SettleReplayRecovered
                && !string.Equals(task.State, TaskStates.Progress, StringComparison.OrdinalIgnoreCase))
            {
                var recovered = context.RequestServices.GetRequiredService<PendingCompletionRecoveryService>()
                    .RecoverRunnerReplay(task, attemptId, req.RunnerId);
                return recovered.Receipt is { } recoveredReceipt
                    ? Results.Ok(recoveredReceipt)
                    : Results.Conflict(new RemoteRunCompletionResponse(
                        req.TaskKey, reportedOutcome, task.State, recovered.Message,
                        RunAttemptId: attemptId,
                        FailureClassification: AttemptWriteStatus.InvalidState.ToString()));
            }
            if (abandonmentReceipt is not null)
            {
                var abandoned = authority.AbandonSettledCodingCompletion(attemptId);
                return abandoned is not null ? Results.Ok(abandoned)
                    : Results.Conflict(new RemoteRunCompletionResponse(
                        req.TaskKey, reportedOutcome, task.State, "The coding attempt is no longer current.",
                        RunAttemptId: attemptId, FailureClassification: AttemptWriteStatus.Superseded.ToString()));
            }

            IResult Acknowledge(RemoteRunCompletionResponse response)
            {
                authority.RecordRemoteCompletionReceipt(attemptId, response);
                return Results.Ok(response);
            }

            // The disposition of an offered delivery survives a replay of its completion.
            if (settled.Status == AttemptWriteStatus.Duplicate
                && OlderBriefDeliveryStore.Read(task.FolderPath)?.AttemptId == attemptId)
                return Acknowledge(new RemoteRunCompletionResponse(
                    req.TaskKey, reportedOutcome, task.State,
                    "Older-brief delivery offer already recorded.", RunAttemptId: attemptId));

            // Settlement has already committed the attempt's terminal fact, so a plain stop
            // receipt is retired even if a later projection fails. A decision Stop stays
            // pending until its card hold succeeds; a retry after a failed timeline write
            // must still take the hold path (AGT-3147).
            var settledStop = decisionStopRequested
                ? activeDecisionStop
                : stops.Clear(req.TaskKey, attemptId, req.FencingToken, "settled");
            var decisionStop = decisionStopRequested;
            if (decisionStop) targetState = TaskStates.Escalated;
            if (settled.Status == AttemptWriteStatus.Duplicate
                && timeline.ReadAll(task.FolderPath).Any(item =>
                    item.Kind == "run-completion-superseded"
                    && string.Equals(item.RunId, attemptId, StringComparison.Ordinal)))
            {
                return Acknowledge(new RemoteRunCompletionResponse(
                    req.TaskKey, reportedOutcome, task.State,
                    "Superseded run completion already recorded.", RunAttemptId: attemptId));
            }
            if (req.OutcomeDecision?.Outcome
                    == AgentStudio.TaskServer.Contracts.ExecutionOutcomeKind.TransientModelCapacity
                && req.OutcomeDecision.RawFacts.EffectiveCliType is { Length: > 0 } capacityCli
                && req.OutcomeDecision.RawFacts.EffectiveModel is { Length: > 0 } capacityModel)
            {
                var capacityEvidence = AgentStudio.TaskServer.Contracts.ProviderAccessClassifier.ClassifyRun(
                    1, req.OutcomeDecision.RawFacts.StdOut, req.OutcomeDecision.RawFacts.StdErr);
                capabilityRegistry.MarkModelCapacity(req.RunnerId.Trim(), capacityCli, capacityModel,
                    capacityEvidence.LimitedUntil?.UtcDateTime);
                var capacityNow = DateTime.UtcNow;
                var capacityUntil = capacityEvidence.LimitedUntil?.UtcDateTime is { } retryAt && retryAt > capacityNow
                    ? retryAt : capacityNow.AddMinutes(15);
                RecordModelHealthEvent(selectionLedger, timeline, task, req.RunnerId,
                    attemptId, "health-marked", "model-capacity", capacityCli, capacityModel,
                    $"{capacityModel} is at capacity on host {capabilityRegistry.HostIdOf(req.RunnerId.Trim()) ?? req.RunnerId} until {capacityUntil:u}.",
                    capacityUntil);
            }
            var settledRun = settled.RunAttempt ?? authority.GetRun(attemptId);
            var terminalAt = settledRun?.TerminalAt ?? DateTime.UtcNow;
            var terminalResult = settledRun?.TerminalOutcome ?? outcome;
            if (!sessions.CloseSessionEvent(task.Id, new RunSessionCloseout
                {
                    RunAttemptId = attemptId,
                    FinishedAt = terminalAt,
                    Result = terminalResult,
                    Status = RunCloseoutPolicy.StatusFor(terminalResult, recordedStatus: null),
                    ExitCode = req.ExitCode
                }, task.WatchPath))
            {
                loggerFactory.CreateLogger("AgentStudio.Tasks.RemoteRunnerCompletion").LogWarning(
                    "remote-run-closeout-missing task={TaskKey} attempt={AttemptId}",
                    req.TaskKey,
                    attemptId);
            }
            // AGT-4740: the run-time breakdown reads the closed session window off the request path.
            runTime.EnqueueCodingAttempt(task, attemptId, req.RunnerId);
            // Older settlements may have committed before the receipt write.
            tokenReceipt ??= PersistReceipt();
            if (tokenReceipt is { Persisted: false, StatusCommands: not null })
                return ReceiptPersistenceFailure();
            // Earlier attempts closed as superseded or lost never reached this
            // endpoint; record their usage or an unpriced marker now (AGT-4660).
            tokenReceipts.PersistMissingAttemptReceipts(task, attemptId);
            if (req.SessionContinuation is { } completedSession)
            {
                try
                {
                    SessionContinuationLedgerStore.RecordCompletion(task.FolderPath, completedSession,
                        settledRun?.RouteOrigin, tokenReceipt.TotalTokens);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    loggerFactory.CreateLogger("AgentStudio.Tasks.RemoteRunnerCompletion").LogWarning(ex,
                        "remote-session-ledger-write-failed task={TaskKey} attempt={AttemptId}", req.TaskKey, attemptId);
                    return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable,
                        title: "Session evidence persistence failed",
                        detail: $"The coding session for attempt {attemptId} could not be saved. Retry completion.");
                }
            }
            if (!string.IsNullOrWhiteSpace(tokenReceipt.Warning))
            {
                loggerFactory.CreateLogger("AgentStudio.Tasks.RemoteRunnerCompletion").LogWarning(
                    "remote-token-receipt task={TaskKey} attempt={AttemptId} warning={Warning}",
                    req.TaskKey,
                    attemptId,
                    tokenReceipt.Warning);
            }
            var currentBriefVersion = BriefVersionStore.ReadOrCreate(task.FolderPath);
            if (outcome != "transientfailure" && RunDispositionPolicy.DecideCompletion(
                    settledRun?.BriefVersion, currentBriefVersion)
                == RemoteCompletionDisposition.OfferOlderBrief)
            {
                // The result is a terminal attempt fact, but it is not this
                // card's delivery. Keep its immutable ref for an explicit
                // decision and park the card outside automated review.
                var offerMove = await transitions.MoveAsync(
                    task.Id, TaskStates.Escalated, task.WatchPath, ct,
                    cause: "remote-older-brief-offer",
                    reason: "Delivered against an older brief; choose accept, use as a starting point, or discard.",
                    authorityWrite: new AttemptWriteReference(
                        attemptId, req.FencingToken, epoch, $"older-brief-offer:{completionKey}"),
                    suppressProductExecution: true,
                    transitionDetail: "older-brief-offer");
                if (offerMove.Status != MoveJobStatus.Success)
                    return Results.Conflict(new RemoteRunCompletionResponse(
                        req.TaskKey, reportedOutcome, task.State,
                        $"Older-brief offer lane move refused: {offerMove.Status} {offerMove.Message}",
                        RunAttemptId: attemptId));
                var offerFolder = offerMove.NewFolderPath ?? scanner.FindJob(task.Id, task.WatchPath)?.FolderPath ?? task.FolderPath;
                var offer = new OlderBriefDeliveryOffer(
                    attemptId, settledRun?.BriefVersion ?? "unknown", currentBriefVersion,
                    req.ResultSha, req.ImmutableResultRef, req.SalvageBranch, req.SalvageCommitSha,
                    DateTime.UtcNow);
                OlderBriefDeliveryStore.Write(offerFolder, offer);
                timeline.Append(offerFolder, TimelineEventKinds.OlderBriefDeliveryOffered,
                    TimelineActors.System,
                    $"Run {attemptId} delivered against an older brief. Its result is retained for an operator decision.",
                    attemptId,
                    payloadRef: "results/older-brief-delivery.json",
                    details: new Dictionary<string, string>
                    {
                        ["attemptId"] = attemptId,
                        ["briefVersion"] = offer.BriefVersion,
                        ["currentBriefVersion"] = currentBriefVersion,
                    });
                scanner.InvalidateCache();
                scanner.PublishCoreFromKnownFolder(offerFolder);
                return Acknowledge(new RemoteRunCompletionResponse(
                    req.TaskKey, reportedOutcome, TaskStates.Escalated,
                    "Delivered against an older brief; operator decision required.",
                    RunAttemptId: attemptId));
            }
            RemoteDeliveryFailureDecision? deliveryFailure = null;
            if (envelopeDecision.ShouldFailDelivery)
            {
                deliveryFailure = settled.Status == AttemptWriteStatus.Duplicate
                    ? remoteDeliveryFailures.GetDecision(task)
                    : null;
                deliveryFailure ??= remoteDeliveryFailures.Record(
                    task,
                    unverifiedDelivery!,
                    req.SalvageRecoveryBranch ?? req.SalvageBranch,
                    req.SalvageRecoveryCommitSha ?? req.SalvageCommitSha);
                targetState = deliveryFailure.Escalate
                    ? TaskStates.Escalated
                    : TaskStates.Ready;
                if (deliveryFailure.Escalate)
                {
                    mutations.AddJobTag(
                        task.Id, OutOfBandStampPolicy.UnverifiedDeliveryTag, task.WatchPath);
                }
                loggerFactory.CreateLogger("AgentStudio.Tasks.RemoteRunnerCompletion").LogWarning(
                    "remote-completion-envelope-missing task={TaskKey} attempt={AttemptId} runner={RunnerId} deliveryAttempt={DeliveryAttempt}/{MaximumAttempts} targetState={TargetState} fence={FenceBranch} reason={Reason}",
                    req.TaskKey,
                    attemptId,
                    req.RunnerId,
                    deliveryFailure.Attempt,
                    deliveryFailure.MaximumAttempts,
                    targetState,
                    req.SalvageRecoveryBranch ?? req.SalvageBranch ?? "none",
                    unverifiedDelivery);
            }
            else if (settled.Status != AttemptWriteStatus.Duplicate)
            {
                remoteDeliveryFailures.Reset(task);
            }

            // The immutable ResultEnvelope ref is the reviewed delivery. A
            // salvage branch is recovery evidence only and must never outrank
            // the immutable result when both are present. AGT-2494: a divergent
            // salvage parks the run's result on its collision branch, so the
            // canonical branch is ranked behind that recovery branch.
            var deliveryCandidates = RemoteDeliveryRefPolicy.Candidates(
                req.ImmutableResultRef,
                req.SalvageResolution,
                req.SalvageBranch,
                req.SalvageRecoveryBranch,
                req.SalvageRecoveryCommitSha,
                resultSha);
            var deliveryBranch = deliveryCandidates.Count > 0
                ? deliveryCandidates[0].Ref
                : null;
            RemoteDeliveryCommitRange? deliveryRange = null;
            RemoteCommitAttributionResult? remoteAttribution = null;
            string? attributionWarning = null;
            var attributionFailed = false;
            // Set when the completion cannot produce a verified, materializable
            // coding subject: either its immutable envelope is absent or the
            // target repository actively contradicts the claimed delivery.
            if (outcome is ("done" or "noop"))
            {
                var reportedIntegrationBranch =
                    TaskIntegrationBranch.NormalizeRef(req.IntegrationBranch);
                if (reportedIntegrationBranch is not null)
                {
                    mutations.SetRunIntegrationBranchOnFolder(
                        task.FolderPath,
                        reportedIntegrationBranch);
                }
                var repoRoot = git.ResolveRepoRootForWatchPath(task.WatchPath);
                if (string.IsNullOrWhiteSpace(repoRoot)
                    || string.IsNullOrWhiteSpace(deliveryBranch)
                    || string.IsNullOrWhiteSpace(resultSha))
                {
                    attributionWarning =
                        "Remote commit attribution skipped because repository, delivery branch, or result SHA was unavailable.";
                    attributionFailed = true;
                }
                else
                {
                    deliveryRange = git.InspectRemoteDeliveryCommitRange(
                        repoRoot,
                        deliveryBranch,
                        resultSha,
                        req.IntegrationBranch,
                        req.BaseSha,
                        ct,
                        taskKey: req.TaskKey);
                    // AGT-2494: the top-ranked claim is contradicted by the
                    // repository, so let the repository name the ref instead of
                    // the ranking. A divergent salvage published this run's
                    // result to its collision branch; reviewing it there beats
                    // escalating a delivery that demonstrably exists.
                    if (deliveryRange.IsDisproved && deliveryCandidates.Count > 1)
                    {
                        var reselected = RemoteDeliveryRefPolicy.Select(
                            deliveryCandidates,
                            candidate => git.VerifyDeliveredCommit(repoRoot, candidate, resultSha));
                        if (reselected.CarriesResult
                            && !string.Equals(reselected.Ref, deliveryBranch, StringComparison.Ordinal))
                        {
                            loggerFactory.CreateLogger("AgentStudio.Tasks.RemoteRunnerCompletion").LogWarning(
                                "remote-delivery-ref-reselected task={TaskKey} claimed={Claimed} selected={Selected} origin={Origin} verification={Verification}",
                                req.TaskKey,
                                deliveryBranch,
                                reselected.Ref,
                                reselected.Origin,
                                reselected.Verification);
                            deliveryBranch = reselected.Ref!;
                            deliveryRange = git.InspectRemoteDeliveryCommitRange(
                                repoRoot,
                                deliveryBranch,
                                resultSha,
                                req.IntegrationBranch,
                                req.BaseSha,
                                ct,
                                taskKey: req.TaskKey);
                        }
                    }
                    if (!deliveryRange.Success)
                    {
                        attributionWarning = deliveryRange.Warning;
                        attributionFailed = true;
                    }
                    else
                    {
                        if (context.RequestServices.GetService<IntegrationConflictOwnership>() is { } conflicts
                            && !conflicts.RecordVerifiedResolution(task, req.FencingToken,
                                deliveryRange.IntegrationBranch ?? req.IntegrationBranch ?? "",
                                new ContinuationBaseRecord(deliveryBranch, resultSha,
                                    AgentStudio.TaskServer.Contracts.ContinuationBaseReasons.ContinueRoundResult,
                                    attemptId, DateTime.UtcNow,
                                    RetainUntilIntegrated: true), git, repoRoot))
                            return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable,
                                title: "Conflict resolution persistence failed",
                                detail: "The fenced resolution could not be saved. Retry completion.");

                        // AGT-3968: the runner reports the round's start head as
                        // its base, and that head already holds the runner's
                        // develop merge. A round that adds no commit of its own
                        // (AGT-3905, AGT-3914) has an empty pickup range and its
                        // result SHA would never be recorded for this attempt.
                        // AGT-4695: the same holds when the persisted chain
                        // is empty (AGT-4640 lost it before an unchanged
                        // redelivery) or when the pickup range holds only a
                        // develop sync merge: the card's earlier commits on
                        // the delivery are the basis, never the sync merge.
                        var continuationRange = false;
                        if (RemoteCommitAttributionGuard.NeedsContinuationRange(
                                deliveryRange.Commits, task.Commits))
                        {
                            var widened = git.InspectRemoteDeliveryCommitRange(
                                repoRoot, deliveryBranch, resultSha, req.IntegrationBranch,
                                expectedBaseSha: null, ct, taskKey: req.TaskKey);
                            if (widened.Success && widened.Commits.Count > 0)
                            {
                                deliveryRange = widened;
                                continuationRange = true;
                            }
                        }
                        var integrationRefForParents = "refs/remotes/origin/"
                            + TaskIntegrationBranch.Name(deliveryRange.IntegrationBranch);
                        remoteAttribution = RemoteCommitAttributionGuard.Attribute(
                            req.TaskKey,
                            deliveryBranch,
                            deliveryRange.Commits,
                            req.Repository,
                            RemoteCommitAttributionGuard.CardReferencedKeys(task),
                            task.Commits,
                            parent => git.IsAncestor(repoRoot, parent, integrationRefForParents),
                            continuationRange,
                            context.RequestServices.GetService<IntegrationConflictOwnership>()
                                ?.RepairedSource(task) is { } repairedSource
                                ? repairedSource.Key ?? repairedSource.Id : null);
                        attributionWarning = string.Join(" ", new[]
                            { deliveryRange.Warning, remoteAttribution.Warning }
                            .Where(value => !string.IsNullOrWhiteSpace(value)));
                        if (remoteAttribution.Accepted && remoteAttribution.Commits.Count == 0)
                            attributionWarning = "Verified delivery has no attributable commits for this task.";
                        attributionFailed = !remoteAttribution.Accepted
                            || remoteAttribution.Commits.Count == 0;
                        mutations.SetRunIntegrationBranchOnFolder(
                            task.FolderPath,
                            deliveryRange.IntegrationBranch!);
                        if (remoteAttribution.Accepted && remoteAttribution.Commits.Count > 0
                            && !mutations.SetRemoteCommitAttributionOnFolder(
                                task.FolderPath, attemptId, req.RunnerId, resultSha,
                                remoteAttribution.Commits))
                        {
                            attributionWarning = "Verified delivery commit attribution could not be persisted.";
                            attributionFailed = true;
                        }
                    }
                }

                if (!string.IsNullOrWhiteSpace(attributionWarning))
                {
                    loggerFactory.CreateLogger("AgentStudio.Tasks.RemoteRunnerCompletion").LogWarning(
                        "remote-commit-attribution task={TaskKey} branch={Branch} warning={Warning}",
                        req.TaskKey,
                        deliveryBranch,
                        attributionWarning);
                }

                // AGT-2220: a delivery the repository actively contradicts must
                // not ride on into 4-auto-review as if it were clean. That is
                // exactly what happened to AGT-2220 itself on 28.07.: origin held
                // 744deb89 while the completion claimed f538f896, the mismatch
                // was logged as a warning only, commits[] stayed empty - and the
                // card was stamped Done anyway. A *disproved* delivery now routes
                // to the honest escalated state. "Could not check" (no origin, no
                // branch, no SHA) is deliberately NOT treated as disproof - it is
                // recorded, never upgraded to proof.
                if (deliveryRange is not null && deliveryRange.IsDisproved)
                {
                    unverifiedDelivery =
                        $"Delivery not verified against the target repository: {attributionWarning} "
                        + "No completion stamp was written (AGT-2220).";
                    targetState = deliveryRange.Verification == DeliveryVerificationStatus.BaseNotAncestor
                        ? TaskStates.Ready
                        : TaskStates.Escalated;
                    if (targetState == TaskStates.Escalated)
                        mutations.AddJobTag(
                            task.Id, OutOfBandStampPolicy.UnverifiedDeliveryTag, task.WatchPath);
                }

                // GP-D8 B: a Steering delivery outside its live grant, including
                // either side of a rename or a deleted path, never reaches review.
                if (unverifiedDelivery is null && !string.IsNullOrWhiteSpace(repoRoot)
                    && !string.IsNullOrWhiteSpace(resultSha)
                    && context.RequestServices.GetService<AgentStudio.Integration.SteeringDeliveryScope>() is { } steeringScope
                    && steeringScope.RefuseBeforeReview(task, repoRoot,
                        ReviewSubjectStore.IsValidResultSha(deliveryRange?.MergeBaseSha)
                            ? deliveryRange!.MergeBaseSha!
                            : "refs/remotes/origin/" + TaskIntegrationBranch.Name(deliveryRange?.IntegrationBranch ?? req.IntegrationBranch),
                        resultSha) is { } steeringRefusal)
                {
                    unverifiedDelivery = AgentStudio.Integration.SteeringDeliveryScope.ParkPrefix + steeringRefusal;
                    targetState = TaskStates.Escalated;
                    mutations.AddJobTag(task.Id, AgentStudio.Integration.SteeringDeliveryScope.RefusedTag, task.WatchPath);
                }
            }

            ReviewAttemptDto? reviewAttempt = null;
            CreateReviewAttemptRequest? reviewAttemptRequest = null;
            // Report-only modes (planning / research) deliver a document into the
            // task folder on THIS server; there is no code subject to materialize
            // on a review-executor host. Their completion is validated
            // deterministically by the lightweight report pipeline
            // (ReviewDecisionOrchestrator.ProcessReportOnlyDoneAsync), so no
            // remote ReviewAttempt is minted for them.
            // No review subject is minted for an envelope-less or repository-
            // disproved delivery. There is nothing materializable to review,
            // and minting one is how the AGT-2220 incident acquired a subject
            // pinned to a SHA that was never on its recorded ref.
            if (MonolithTransitionAdapter.TransitionDecisionPolicyCreateReview(outcome,
                unverifiedDelivery is null, TaskModes.IsReportOnly(task.Mode)))
            {
                var requirementsPath = Path.Combine(task.FolderPath, "prompt.md");
                var requirements = File.Exists(requirementsPath) ? File.ReadAllText(requirementsPath) : task.Id;
                var run = settled.RunAttempt!;
                var taskProjectSettings = projectSettings.Get(task.ProjectName);
                var repositoryPath = git.ResolveRepoRootForWatchPath(task.WatchPath);
                var integrationRef = ReviewBaselineBranchPolicy.Decide(
                    task.IntegrationBranch ?? req.IntegrationBranch,
                    taskProjectSettings.IntegrationBranch,
                    RemoteProjectRepositoryResolver.ReadRepositoryDefaultBranch(projects.FindByStorageLocation(task.WatchPath)
                        ?? projects.FindByIdOrDisplayName(task.ProjectName))).IntegrationRef;
                reviewAttemptRequest = new CreateReviewAttemptRequest(
                    req.TaskKey,
                    run.RepositoryId,
                    run.ResultSha!,
                    run.AttemptId,
                    TaskModes.IsConcept(task.Mode)
                        ? BriefVersionStore.ReadCurrent(task.FolderPath)
                        : AttemptAuthorityService.Hash(requirements),
                    AttemptAuthorityService.Hash("remote-review-policy:v1"),
                    run.EvidenceDigests,
                    $"review-subject:{run.AttemptId}:{run.ResultSha}",
                    RepositoryUrl: req.Repository,
                    ResultRef: deliveryBranch,
                    Plan: remoteReviewPlans.Build(
                        task,
                        repositoryPath,
                        taskProjectSettings,
                        integrationRef,
                        run.ResultSha,
                        immutableResultRef: deliveryBranch,
                        changedFilesAtTarget: target => RemoteReviewPlanBuilder.CompletionChangedFiles(
                            git, repositoryPath, deliveryRange?.MergeBaseSha, target, run.ResultSha),
                        ct: ct));
            }

            if (settled.Status == AttemptWriteStatus.Duplicate
                && string.Equals(task.State, targetState, StringComparison.OrdinalIgnoreCase))
            {
                var existingReview = authority
                    .GetTaskProjection(req.TaskKey)
                    .CurrentReviewAttempt;
                return Acknowledge(new RemoteRunCompletionResponse(
                    req.TaskKey, responseOutcome, targetState, "duplicate delivery",
                    RunAttemptId: attemptId,
                    ReviewAttemptId: existingReview?.AttemptId,
                    ReviewSubjectId: existingReview?.Subject.SubjectId));
            }

            var source = CredentialRedactor.Redact(
                string.IsNullOrWhiteSpace(req.Source) ? req.RunnerId : req.Source.Trim());
            var salvageBranch = CredentialRedactor.Redact(req.SalvageBranch);
            var salvageCommitSha = CredentialRedactor.Redact(req.SalvageCommitSha);
            var salvageBranchUrl = CredentialRedactor.Redact(req.SalvageBranchUrl);
            var salvageRecoveryBranchUrl = CredentialRedactor.Redact(req.SalvageRecoveryBranchUrl);
            var reportedReason = CredentialRedactor.Redact(req.Reason);
            var activeModelFallback = task.PendingIntent?.ModelFallback;
            ProviderRejectionContinuationPlan? providerRejectionPlan = null;
            RunSalvageReference? providerRejectionSalvage = null;
            var providerRejectionModel = req.OutcomeDecision?.RawFacts.EffectiveModel?.Trim();
            var providerRejectionThinking = req.OutcomeDecision?.RawFacts.EffectiveThinkingLevel?.Trim();
            if (providerRejection is not null)
            {
                var effectiveCli = req.OutcomeDecision?.RawFacts.EffectiveCliType;
                providerRejectionModel = string.IsNullOrWhiteSpace(providerRejectionModel)
                    ? activeModelFallback?.To ?? task.Model
                    : providerRejectionModel;
                providerRejectionThinking = string.IsNullOrWhiteSpace(providerRejectionThinking)
                    ? activeModelFallback?.ThinkingLevel ?? task.ThinkingLevel
                    : providerRejectionThinking;
                providerRejectionSalvage = unverifiedDelivery is null
                    ? RunSalvageReference.From(
                        salvageBranch,
                        salvageCommitSha,
                        req.SalvageRecoveryBranch,
                        req.SalvageRecoveryCommitSha)
                    : null;
                var hostInstance = capabilityRegistry.CurrentInstanceId(req.RunnerId.Trim());
                var candidates = RejectionCandidates(modelRouting, equivalenceCatalog,
                    effectiveCli, providerRejectionModel, providerRejectionThinking,
                    unauthorized: false, includeSibling: true, continuation: true);
                var promptPath = Path.Combine(task.FolderPath, "prompt.md");
                var promptText = File.Exists(promptPath) ? File.ReadAllText(promptPath) : string.Empty;
                var floor = modelRouting.CorrectnessFloor(task.TaskType, task.Title, promptText);
                var selected = candidates.FirstOrDefault(candidate =>
                    modelRouting.RouteMeetsFloor(candidate.To, candidate.ThinkingLevel, floor)
                    && capabilityRegistry.ModelAdmission(req.RunnerId.Trim(), hostInstance,
                        candidate.CliType, candidate.To)
                        == AgentStudio.TaskServer.Contracts.ModelAcceptanceAdmission.Accepted);
                var declaredFallback = selected is null ? null : new ProviderRejectionModelFallback
                {
                    CliType = selected.CliType, FromModel = selected.From,
                    ToModel = selected.To, Reason = selected.Reason,
                };
                var meetsFloor = declaredFallback is not null;
                var refusalCount = string.IsNullOrWhiteSpace(providerRejectionModel)
                    ? 1
                    : providerRejectionContinuations.CountRefusals(task, providerRejectionModel) + 1;
                providerRejectionPlan = ProviderRejectionContinuationPolicy.Decide(
                    isProviderRejection: true,
                    hasSalvage: providerRejectionSalvage is not null,
                    fallback: declaredFallback,
                    fallbackMeetsFloor: meetsFloor,
                    refusalCount: refusalCount,
                    rejectedRunWasFallback: activeModelFallback is not null && declaredFallback is null);
                if (providerRejectionPlan.PinCard
                    && (modelCapacity || declaredFallback is not null
                        && !string.Equals(declaredFallback.CliType, effectiveCli, StringComparison.OrdinalIgnoreCase)))
                    providerRejectionPlan = providerRejectionPlan with { PinCard = false };
            }
            var details = new Dictionary<string, string>
            {
                ["cli"] = "remote-runner",
                ["status"] = outcome,
                ["runner"] = source,
                ["runAttemptId"] = attemptId,
                ["fence"] = req.FencingToken.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["authorityEpoch"] = epoch.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["idempotencyKey"] = completionKey,
                ["sentinel"] = outcome switch
                {
                    "needsinput" => "TASK_NEEDS_INPUT",
                    "unknown" or "unverified" => string.Empty,
                    _ => $"TASK_{outcome.ToUpperInvariant()}",
                },
            };
            if (reportedStatus != outcome) details["reportedStatus"] = reportedStatus;
            if (tokenReceipt.StatusCommands is { } statusCommands)
            {
                details["commandCalls"] = statusCommands.CommandCalls.ToString(System.Globalization.CultureInfo.InvariantCulture);
                details["delayedCommandCalls"] = statusCommands.DelayedCalls.ToString(System.Globalization.CultureInfo.InvariantCulture);
                details["repeatedStatusCommandShare"] = statusCommands.RepeatedStatusShare.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
            if (reviewAttemptRequest?.Plan?.DeepReviewDecision is { } deepReview)
            {
                details["deepReviewReceiptId"] = deepReview.ReceiptId;
                details["deepReviewMode"] = deepReview.Mode;
                details["deepReviewSelected"] = deepReview.Selected ? "true" : "false";
                details["deepReviewModel"] = deepReview.Model;
                details["deepReviewThinkingLevel"] = deepReview.ThinkingLevel;
                details["deepReviewGrounds"] = string.Join(",", deepReview.Grounds);
            }
            if (!string.IsNullOrWhiteSpace(salvageBranch))
                details["salvageBranch"] = salvageBranch;
            if (!string.IsNullOrWhiteSpace(salvageCommitSha))
                details["salvageCommitSha"] = salvageCommitSha;
            if (!string.IsNullOrWhiteSpace(salvageBranchUrl))
                details["salvageBranchUrl"] = salvageBranchUrl;
            if (!string.IsNullOrWhiteSpace(req.ResultSha))
                details["resultSha"] = req.ResultSha;
            if (req.SessionContinuation?.IntegrationConflictResolved == true)
                details["integrationConflictResolved"] = "true";
            if (req.OutcomeDecision?.RawFacts.TimedOut == true
                && req.OutcomeDecision.Detail != "resume-token-ceiling")
                details["timedOut"] = "true";
            if (!string.IsNullOrWhiteSpace(req.AttemptChainId))
                details["attemptChainId"] = req.AttemptChainId;
            if (!string.IsNullOrWhiteSpace(req.SalvageResolution))
                details["salvageResolution"] = req.SalvageResolution;
            if (!string.IsNullOrWhiteSpace(req.SalvageLocalCommitSha))
                details["salvageLocalCommitSha"] = req.SalvageLocalCommitSha;
            if (!string.IsNullOrWhiteSpace(req.SalvageRecoveryBranch))
                details["salvageRecoveryBranch"] = req.SalvageRecoveryBranch;
            if (!string.IsNullOrWhiteSpace(req.SalvageRecoveryCommitSha))
                details["salvageRecoveryCommitSha"] = req.SalvageRecoveryCommitSha;
            if (!string.IsNullOrWhiteSpace(salvageRecoveryBranchUrl))
                details["salvageRecoveryBranchUrl"] = salvageRecoveryBranchUrl;
            if (!string.IsNullOrWhiteSpace(req.SalvageAuthoritativeBaseBranch))
                details["salvageAuthoritativeBaseBranch"] = req.SalvageAuthoritativeBaseBranch;
            if (!string.IsNullOrWhiteSpace(req.SalvageAuthoritativeBaseSha))
                details["salvageAuthoritativeBaseSha"] = req.SalvageAuthoritativeBaseSha;
            if (!string.IsNullOrWhiteSpace(deliveryRange?.IntegrationBranch))
                details["integrationBranch"] = deliveryRange.IntegrationBranch;
            else if (!string.IsNullOrWhiteSpace(req.IntegrationBranch))
                details["integrationBranch"] = TaskIntegrationBranch.NormalizeRef(req.IntegrationBranch)!;
            if (remoteAttribution is not null)
                details["attributedCommitCount"] = remoteAttribution.Commits.Count.ToString();
            if (!string.IsNullOrWhiteSpace(attributionWarning))
                details["commitAttributionWarning"] = attributionWarning;
            if (deliveryRange?.Verification == DeliveryVerificationStatus.BaseNotAncestor)
            {
                details["deliveryAction"] = "requeue";
                details["fencedBaseSha"] = req.BaseSha!;
                details["refusedResultSha"] = resultSha!;
            }
            if (!string.IsNullOrWhiteSpace(reportedReason))
                details["reason"] = reportedReason;
            else if (outcome == "done" && attributionFailed)
                details["reason"] = attributionWarning ?? "Commit attribution failed for this delivery.";
            if (providerRejection is not null)
            {
                details["typedOutcome"] = AgentStudio.TaskServer.Contracts.ExecutionOutcomeKind.ProviderRejectedRequest.ToString();
                details["providerRejectionCode"] = providerRejection.Code ?? string.Empty;
                details["providerRejectionParam"] = providerRejection.Parameter ?? string.Empty;
                details["providerRejectionMessage"] = providerRejection.Message;
                details["providerRejectionModel"] = providerRejectionModel ?? string.Empty;
                details["refusalDay"] = DateTime.UtcNow.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
                if (providerRejectionPlan?.Fallback is { } fallback)
                {
                    details["modelFallback"] = System.Text.Json.JsonSerializer.Serialize(new
                    {
                        from = fallback.FromModel,
                        to = fallback.ToModel,
                        reason = fallback.Reason,
                    });
                }
            }
            if (deliveryFailure is not null)
            {
                details["deliveryStatus"] = RemoteDeliveryFailurePolicy.DeliveryFailed;
                details["deliveryAttempt"] = deliveryFailure.Attempt.ToString();
                details["maximumDeliveryAttempts"] = deliveryFailure.MaximumAttempts.ToString();
                details["missingEnvelopeFacts"] = string.Join(",", envelopeDecision.MissingFacts ?? []);
                details["deliveryAction"] = deliveryFailure.Escalate ? "escalate" : "requeue";
            }
            // Ready retries keep the reviewed delivery unless a newer salvage
            // or mechanical fallback base replaces it later in this completion.
            var queuedContinuation = scanner.FindJob(task.Id, task.WatchPath);
            if (targetState != TaskStates.Ready
                && queuedContinuation is not { State: TaskStates.Ready, PendingIntent: not null })
                ContinuationBaseStore.ClearAfterCompletion(task.FolderPath);
            RemoteClaimFailureDecision? claimFailure = null;
            // Only an agent that ran proves that the preparation succeeded.
            if (outcome is "done" or "noop" or "blocked" or "needsinput" or "unknown")
                hostPauses.RecordPrepared(runHost, attemptId, leasedRun?.Lease?.AcquiredAt);
            // The runner revoked only its Codex results-write proof. Keep the host's
            // other routes open and leave the card's preparation budget intact.
            var sandboxFailure = outcome == "environmentfailure"
                && req.OutcomeDecision is { Outcome: AgentStudio.TaskServer.Contracts.ExecutionOutcomeKind.LaunchFailure,
                    RawFacts: { CodexSandboxFailure: not null } sandboxFacts }
                && NeedsCodexResultsWrite(sandboxFacts.EffectiveCliType, task);
            var hostFailure = sandboxFailure || outcome == "environmentfailure"
                && (repositoryPreparationFailed
                    ? hostPauses.Excuses(runHost, attemptId)
                    : task.State == TaskStates.Progress
                        && hostPauses.RecordFailure(task, runHost, req.RunnerId, context.Items["ClientId"] as string,
                            attemptId, CodingPreparationFailure.ReleaseOutcome, reportedReason));
            if (sandboxFailure)
                details["failedHostCapability"] = CapabilityProtocol.CodexResultsWrite;
            else if (hostFailure)
                details["hostPause"] = $"The failure belongs to the pause of host {runHost}; the card keeps its attempts.";
            else if (outcome == "environmentfailure" && !repositoryPreparationFailed)
            {
                claimFailure = remoteClaimFailures.Record(task, reportedReason,
                    "runner-environment-preparation-failed",
                    leases.Inspect(req.TaskKey).Lease?.Hostname);
                details["attempt"] = claimFailure.Attempt.ToString();
                details["maximumAttempts"] = claimFailure.MaximumAttempts.ToString();
            }
            if (reviewAttempt is not null)
            {
                details["reviewAttemptId"] = reviewAttempt.AttemptId;
                details["reviewSubjectId"] = reviewAttempt.Subject.SubjectId;
                details["expectedResultSha"] = reviewAttempt.Subject.ExpectedResultSha;
            }
            var gateFile = WriteGateItems(task.FolderPath, req.GateItems);
            if (gateFile is not null)
            {
                details["gateItems"] = string.Join(" | ", req.GateItems!);
                artifactCommits.TryCommitArtifactUpload(null, task.Id, task.FolderPath, [gateFile]);
            }
            NeedsInputStatus? needsInput = null;
            if (reportedStatus == "needsinput" && !string.IsNullOrWhiteSpace(req.NeedsInputMessage))
            {
                var needsInputLogger = loggerFactory.CreateLogger("AgentStudio.Tasks.NeedsInput");
                var uploadedNeedsInput = NeedsInputArtifact.TryRead(task.FolderPath, needsInputLogger);
                needsInput = NeedsInputArtifact.Write(
                    task.FolderPath,
                    req.NeedsInputMessage,
                    attemptId,
                    req.SalvageRecoveryBranch ?? req.SalvageBranch ?? uploadedNeedsInput?.SalvageBranch,
                    needsInputLogger);
                if (needsInput is not null)
                {
                    details["needsInputFile"] = needsInput.ArtifactPath;
                    details["needsInputFirstLine"] = needsInput.FirstLine;
                    artifactCommits.TryCommitArtifactUpload(
                        null, task.Id, task.FolderPath, [NeedsInputArtifact.RelativePath]);
                }
            }
            if (!string.IsNullOrWhiteSpace(salvageBranch)
                && !string.IsNullOrWhiteSpace(salvageCommitSha))
            {
                var resultsDir = TaskPaths.ResultsDir(task.FolderPath);
                Directory.CreateDirectory(resultsDir);
                var deliverablesPath = Path.Combine(resultsDir, "deliverables.md");
                var branchRef = !string.IsNullOrWhiteSpace(salvageBranchUrl)
                    ? $"[{salvageBranch}]({salvageBranchUrl})"
                    : $"`{salvageBranch}`";
                var recoveryLine = !string.IsNullOrWhiteSpace(req.SalvageRecoveryBranch)
                    && !string.IsNullOrWhiteSpace(req.SalvageRecoveryCommitSha)
                    ? $"- Divergent local history preserved on " +
                      (!string.IsNullOrWhiteSpace(salvageRecoveryBranchUrl)
                          ? $"[{req.SalvageRecoveryBranch}]({salvageRecoveryBranchUrl})"
                          : $"`{req.SalvageRecoveryBranch}`") +
                      $" at `{req.SalvageRecoveryCommitSha}`; " +
                      $"`{req.SalvageAuthoritativeBaseBranch ?? salvageBranch}` at " +
                      $"`{req.SalvageAuthoritativeBaseSha ?? salvageCommitSha}` was the authoritative pickup base.{Environment.NewLine}"
                    : string.Empty;
                var existingDeliverables = File.Exists(deliverablesPath)
                    ? File.ReadAllText(deliverablesPath)
                    : $"# Remote runner deliverables{Environment.NewLine}";
                var salvageLine = $"- Salvage branch {branchRef} at `{salvageCommitSha}`.{Environment.NewLine}";
                if (!existingDeliverables.Contains(salvageLine, StringComparison.Ordinal))
                    File.WriteAllText(
                        deliverablesPath,
                        existingDeliverables.TrimEnd() + Environment.NewLine + Environment.NewLine +
                        salvageLine + recoveryLine,
                        System.Text.Encoding.UTF8);
                artifactCommits.TryCommitArtifactUpload(
                    null, task.Id, task.FolderPath, ["results/deliverables.md"]);
            }
            if (deliveryFailure is not null)
            {
                RemoteDeliveryFailureNote.Append(
                    task.FolderPath,
                    attemptId,
                    deliveryFailure,
                    unverifiedDelivery!,
                    CredentialRedactor.Redact(req.SalvageRecoveryBranch ?? req.SalvageBranch),
                    CredentialRedactor.Redact(req.SalvageRecoveryCommitSha ?? req.SalvageCommitSha),
                    CredentialRedactor.Redact(req.SalvageRecoveryBranchUrl ?? req.SalvageBranchUrl));
                artifactCommits.TryCommitArtifactUpload(
                    null, task.Id, task.FolderPath, ["status.md", "prompt.md"]);
            }
            var timelineAlreadyRecorded = timeline.ReadAll(task.FolderPath).Any(evt =>
                evt.Details is not null
                && evt.Details.TryGetValue("idempotencyKey", out var recordedKey)
                && string.Equals(recordedKey, completionKey, StringComparison.Ordinal));
            var runSummary = providerSignInExpired ? req.OutcomeDecision!.Detail
                : providerRejection is not null
                             && providerRejectionPlan?.Action == ProviderRejectionContinuationAction.StartContinuation
                             && providerRejectionPlan.Fallback is { } summaryFallback
                ? $"Provider refused the request ({ProviderRejectionContinuationPolicy.Describe(providerRejection)}); continued on {summaryFallback.ToModel}."
                : $"remote run {outcome} on {source}";
            if (!timelineAlreadyRecorded && !timeline.Append(
                    task.FolderPath,
                    TimelineEventKinds.AgentRunFinished,
                    TimelineActors.Agent,
                    summary: runSummary,
                    runId: attemptId,
                    details: details))
            {
                return Results.Problem(
                    statusCode: StatusCodes.Status503ServiceUnavailable,
                    title: "Remote completion timeline persistence failed",
                    detail: $"RunAttempt '{attemptId}' is settled, but its idempotent timeline fact was not persisted. Retry the same completion delivery.");
            }

            var laneWrite = new AttemptWriteReference(
                attemptId,
                req.FencingToken,
                epoch,
                $"lane-completion:{completionKey}");

            // The fenced run can finish after an operator has returned the card
            // to Ready and queued another continuation. Its terminal attempt and
            // timeline evidence are durable above; keep the queued prompt in
            // Ready so the next claim can consume it.
            if (providerSignInExpired)
            {
                mutations.RollbackStashedPendingIntent(task.FolderPath);
                if (mutations.ReadStashedPendingIntent(task.FolderPath) is not null)
                    return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable,
                        title: "Claude follow-up could not be returned to the queue",
                        detail: "The run is settled. Retry completion to restore the reserved follow-up.");
            }
            task = scanner.FindJob(task.Id, task.WatchPath) ?? task;
            if (task.State == TaskStates.Ready && task.PendingIntent is not null)
            {
                // A fenced next run cannot infer its base from the old work
                // branch. Preserve this delivery as its starting commit unless
                // a newer queued continuation selected another base. A review
                // base still present from the finished claim can be advanced.
                var savedBase = ContinuationBaseStore.Read(task.FolderPath);
                var canAdvanceBase = savedBase is null
                    || savedBase is { RetainUntilIntegrated: false }
                        && ReviewFixRoundBase.IsFixRound(savedBase.Reason)
                        && savedBase.SavedAtUtc < leasedRun?.Lease?.AcquiredAt;
                if (outcome is ("done" or "noop")
                    && unverifiedDelivery is null
                    && !string.IsNullOrWhiteSpace(deliveryBranch)
                    && ReviewSubjectStore.IsValidResultSha(resultSha)
                    && canAdvanceBase
                    && !ContinuationBaseStore.TrySaveWhen(task.FolderPath, savedBase,
                        new ContinuationBaseRecord(deliveryBranch!, resultSha!,
                            "queued-follow-up-after-live-run", attemptId, DateTime.UtcNow),
                        () => scanner.FindJob(task.Id, task.WatchPath) is
                            { State: TaskStates.Ready, PendingIntent: not null })
                    && ContinuationBaseStore.Read(task.FolderPath) == savedBase)
                    return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable,
                        title: "Queued continuation base persistence failed",
                        detail: $"Run {attemptId} settled, but its delivery base was not saved. Retry completion.");
                if (!timeline.Append(task.FolderPath, "run-completion-superseded",
                    TimelineActors.System,
                    $"Run {attemptId} finished after a newer continuation was queued; the continuation remains ready.",
                    runId: attemptId,
                    details: new Dictionary<string, string>
                    {
                        ["attemptId"] = attemptId,
                        ["outcome"] = outcome,
                        ["resultSha"] = resultSha ?? string.Empty,
                    }))
                    return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable,
                        title: "Superseded completion receipt persistence failed",
                        detail: "The run is settled, but its supersession receipt was not saved. Retry the completion.");
                return Acknowledge(new RemoteRunCompletionResponse(
                    req.TaskKey, responseOutcome, TaskStates.Ready,
                    "Run completion recorded; queued continuation remains ready.",
                    RunAttemptId: attemptId));
            }

            // A remote claim reads the run-scoped fallback from the pending
            // intent. Once that run settles, remove both pending and consumed
            // forms so a later round returns to the card's own route.
            if (activeModelFallback is not null && !providerSignInExpired)
                mutations.DiscardPendingIntent(task.FolderPath);

            if ((repositoryPreparationFailed || hostFailure) && task.State == TaskStates.Progress)
            {
                mutations.RollbackStashedPendingIntent(task.FolderPath);
                var moved = await RequeueCodingPreparationFailureAsync(task, transitions, laneWrite, ct);
                if (moved.Status != MoveJobStatus.Success)
                    return Results.Conflict(new RemoteRunCompletionResponse(
                        req.TaskKey, reportedOutcome, task.State, moved.Message, RunAttemptId: attemptId));
                if (!sandboxFailure)
                    await hostPauses.CarryOutAsync(transitions, remoteClaimFailures, ct);
                return Acknowledge(new RemoteRunCompletionResponse(
                    req.TaskKey, reportedOutcome, TaskStates.Ready, reportedReason, RunAttemptId: attemptId));
            }

            if (claimFailure is not null)
            {
                var failureState = remoteClaimFailures.GetState(task)!;
                var reason = $"runner-environment-broken: fingerprint={failureState.Fingerprint}; " +
                    $"attempt={claimFailure.Attempt}/{claimFailure.MaximumAttempts}; " +
                    $"host={failureState.Host ?? "unknown"}; error={claimFailure.Reason}. " +
                    "Recovery: repair the runner environment, then move this card to Ready.";
                if (claimFailure.Signal is { } signal && reviewInputDecisions.EngineDecides)
                {
                    var summary = System.Text.Json.JsonSerializer.Serialize(new
                    {
                        failureState.Fingerprint,
                        failureState.Cause,
                        failureState.Host,
                        claimFailure.Attempt,
                        claimFailure.MaximumAttempts,
                        claimFailure.Reason,
                    });
                    var digest = "sha256:" + Convert.ToHexStringLower(
                        System.Security.Cryptography.SHA256.HashData(
                            System.Text.Encoding.UTF8.GetBytes(summary)));
                    var occurrence = reviewInputDecisions.Submit(new ReviewInputDecisionRequest(
                        "loop-exhaustion", task.ProjectName, task.Id, task.State,
                        $"remote-claim:{failureState.Fingerprint}:{claimFailure.Attempt}",
                        summary, digest, [], attemptId, req.FencingToken, epoch, signal));
                    EngineDecisionWaitMarker.Write(task.FolderPath, occurrence.RunId);
                    return Acknowledge(new RemoteRunCompletionResponse(
                        req.TaskKey, reportedOutcome, task.State,
                        $"Environment preparation exhaustion awaits engine decision {occurrence.RunId}.",
                        RunAttemptId: attemptId));
                }
                if (!claimFailure.Escalate)
                {
                    var retryMove = await transitions.MoveAsync(
                        task.Id,
                        TaskStates.Ready,
                        task.WatchPath,
                        ct,
                        cause: $"remote-claim-environment-retry:{claimFailure.Attempt}/{claimFailure.MaximumAttempts}",
                        authorityWrite: laneWrite,
                        suppressProductExecution: true,
                        transitionCause: LaneChangeCauses.ClaimEnvironmentRetry,
                        transitionDetail: $"{claimFailure.Attempt}/{claimFailure.MaximumAttempts}");
                    if (retryMove.Status != MoveJobStatus.Success)
                        return Results.Conflict(new RemoteRunCompletionResponse(
                            req.TaskKey,
                            reportedOutcome,
                            task.State,
                            $"Environment retry lane move refused: {retryMove.Status} {retryMove.Message}",
                            RunAttemptId: attemptId));

                    loggerFactory.CreateLogger("AgentStudio.Tasks.RemoteRunnerCompletion").LogWarning(
                        "remote-claim-environment-retry project={Project} task={TaskKey} runner={Runner} attempt={Attempt}/{MaximumAttempts} reason={Reason}",
                        task.ProjectName,
                        req.TaskKey,
                        source,
                        claimFailure.Attempt,
                        claimFailure.MaximumAttempts,
                        claimFailure.Reason);
                    return Acknowledge(new RemoteRunCompletionResponse(
                        req.TaskKey,
                        reportedOutcome,
                        TaskStates.Ready,
                        reason,
                        RunAttemptId: attemptId));
                }

                var escalated = await humanReviewEscalation.EscalateAsync(
                    task.Id,
                    task.WatchPath,
                    task.ProjectName,
                    HumanReviewEscalationCategories.RunnerEnvironmentBroken,
                    reason,
                    ct,
                    laneWrite);
                if (escalated.Status != MoveJobStatus.Success)
                    return Results.Conflict(new RemoteRunCompletionResponse(
                        req.TaskKey,
                        reportedOutcome,
                        task.State,
                        $"Environment escalation lane move refused: {escalated.Status} {escalated.Message}",
                        RunAttemptId: attemptId));

                timeline.Append(
                    escalated.NewFolderPath ?? task.FolderPath,
                    TimelineEventKinds.OrchestratorEscalated,
                    TimelineActors.System,
                    reason,
                    runId: attemptId,
                    details: new Dictionary<string, string>
                    {
                        ["category"] = HumanReviewEscalationCategories.RunnerEnvironmentBroken,
                        ["attempt"] = claimFailure.Attempt.ToString(),
                        ["maximumAttempts"] = claimFailure.MaximumAttempts.ToString(),
                        ["fingerprint"] = failureState.Fingerprint ?? "unknown",
                        ["host"] = failureState.Host ?? "unknown",
                        ["reason"] = claimFailure.Reason,
                    });
                loggerFactory.CreateLogger("AgentStudio.Tasks.RemoteRunnerCompletion").LogError(
                    "remote-claim-environment-escalated project={Project} task={TaskKey} runner={Runner} attempt={Attempt}/{MaximumAttempts} reason={Reason}",
                    task.ProjectName,
                    req.TaskKey,
                    source,
                    claimFailure.Attempt,
                    claimFailure.MaximumAttempts,
                    claimFailure.Reason);
                return Acknowledge(new RemoteRunCompletionResponse(
                    req.TaskKey,
                    reportedOutcome,
                    TaskStates.Escalated,
                    reason,
                    RunAttemptId: attemptId));
            }

            remoteClaimFailures.Reset(task);

            if (deliveryRange?.Verification == DeliveryVerificationStatus.BaseNotAncestor)
            {
                var continuation = await timeoutContinuations.StartAsync(
                    task,
                    new RunSalvageReference(deliveryBranch!, resultSha!),
                    unverifiedDelivery!,
                    attemptId,
                    laneWrite,
                    ct,
                    RunContinuationCause.FencedDeliveryRefusal(req.BaseSha!, resultSha!));
                if (!continuation.Started)
                    return Results.Problem(
                        statusCode: StatusCodes.Status503ServiceUnavailable,
                        title: "Fenced delivery continuation could not be queued",
                        detail: continuation.Reason);
                return Acknowledge(new RemoteRunCompletionResponse(
                    req.TaskKey, responseOutcome, TaskStates.Ready,
                    $"Automatic continuation will merge fenced base {req.BaseSha} into result {resultSha}.",
                    RunAttemptId: attemptId));
            }

            if (decisionStop)
            {
                var hold = await transitions.MoveAsync(
                    task.Id, TaskStates.Escalated, task.WatchPath, ct,
                    cause: $"remote-decision-stop:{source}", authorityWrite: laneWrite,
                    suppressProductExecution: true,
                    transitionCause: LaneChangeCauses.RunnerRequeue,
                    transitionDetail: "decision-stop");
                if (hold.Status != MoveJobStatus.Success)
                    return Results.Conflict(new RemoteRunCompletionResponse(
                        req.TaskKey, reportedOutcome, task.State,
                        $"Decision stop hold refused: {hold.Status} {hold.Message}",
                        RunAttemptId: attemptId));
                if (settledStop?.CommandId.StartsWith("decision-stop:", StringComparison.Ordinal) == true)
                {
                    var receiptId = settledStop.CommandId["decision-stop:".Length..];
                    var fenceSuffix = $":fence:{settledStop.FencingToken}";
                    if (receiptId.EndsWith(fenceSuffix, StringComparison.Ordinal))
                        receiptId = receiptId[..^fenceSuffix.Length];
                    decisionReceipts.SetOperatorOutcome(receiptId,
                        operatorStopped ? "applied:stopped-and-held" : "applied:run-finished-held");
                }
                stops.Clear(req.TaskKey, attemptId, req.FencingToken, "settled");
                return Acknowledge(new RemoteRunCompletionResponse(
                    req.TaskKey, responseOutcome, TaskStates.Escalated,
                    "The operator decision stopped the run and held the card.",
                    RunAttemptId: attemptId));
            }

            if (targetState == TaskStates.Escalated)
            {
                if (ProviderModelCapabilityRecoveryPolicy.ShouldHold(
                        providerRejection, providerRejectionModel,
                        providerRejectionSalvage is not null,
                        unverifiedDelivery is not null,
                        decisionStop))
                {
                    capabilityRegistry.MarkModelRejected(
                        req.RunnerId.Trim(),
                        req.OutcomeDecision?.RawFacts.EffectiveCliType ?? task.CliType ?? "codex",
                        providerRejectionModel!);
                    RecordModelHealthEvent(selectionLedger, timeline, task, req.RunnerId,
                        attemptId, "health-marked", "model-unavailable",
                        req.OutcomeDecision?.RawFacts.EffectiveCliType ?? task.CliType ?? "codex",
                        providerRejectionModel!,
                        $"{providerRejectionModel} is unavailable on this host pending fresh model acceptance.");
                    var holdPlan = quotaAdmission.Plan(new QuotaAdmissionRequest(
                        task.CliType, task.Model, task.ThinkingLevel, task.ProjectName, 0,
                        "remote-model-rejection",
                        (provider, model) => capabilityRegistry.AcceptsModel(
                            req.RunnerId.Trim(),
                            capabilityRegistry.CurrentInstanceId(req.RunnerId.Trim()), provider, model)));
                    var holdReason = $"Host {req.RunnerId} refused {providerRejectionModel}: {providerRejection.Message}. {holdPlan.Reason}";
                    var requeued = await transitions.MoveAsync(
                        task.Id, TaskStates.Ready, task.WatchPath, ct,
                        cause: $"remote-model-capability:{source}", authorityWrite: laneWrite,
                        suppressProductExecution: true,
                        transitionCause: LaneChangeCauses.RunnerRequeue,
                        transitionDetail: "model-capability-hold");
                    if (requeued.Status != MoveJobStatus.Success)
                        return Results.Conflict(new RemoteRunCompletionResponse(
                            req.TaskKey, responseOutcome, task.State,
                            $"Model capability hold lane move refused: {requeued.Status} {requeued.Message}",
                            RunAttemptId: attemptId));
                    var holdFolder = requeued.NewFolderPath ?? task.FolderPath;
                    QuotaWaitMarker.Write(holdFolder, new QuotaWaitRecord
                    {
                        CliType = task.CliType ?? "claude",
                        StartedAt = DateTime.UtcNow,
                        ResetAt = holdPlan.NextResetAt ?? DateTime.UtcNow.AddMinutes(10),
                        Reason = holdReason,
                        Scope = "model-capability",
                    });
                    scanner.InvalidateCache();
                    var selection = new ModelSelectionEvent
                    {
                        Kind = "waiting", Consumer = "remote-completion", Host = req.RunnerId,
                        Project = task.ProjectName, TaskKey = task.TaskKey, AttemptId = attemptId,
                        From = new ModelSelectionRoute(task.CliType, providerRejectionModel, task.ThinkingLevel),
                        Rule = "host-model-unavailable", Reason = holdReason,
                        Evidence = new ModelSelectionEvidence(providerRejection.Message, "model-unavailable"),
                        ReturnToPrimaryAt = holdPlan.NextResetAt,
                    };
                    selectionLedger.Append(selection);
                    timeline.Append(holdFolder, TimelineEventKinds.QuotaAdmissionDecision,
                        TimelineActors.System, holdReason, runId: attemptId,
                        details: new Dictionary<string, string>
                        {
                            ["outcome"] = "Wait",
                            ["reason"] = "host-model-unavailable",
                            ["host"] = req.RunnerId,
                            ["model"] = providerRejectionModel!,
                            ["selectionEventId"] = selection.Id,
                        });
                    return Acknowledge(new RemoteRunCompletionResponse(
                        req.TaskKey, responseOutcome, TaskStates.Ready, holdReason,
                        RunAttemptId: attemptId));
                }
                if (providerRejection is not null && providerRejectionPlan is not null)
                {
                    if (providerRejectionPlan.Action == ProviderRejectionContinuationAction.StartContinuation
                        && providerRejectionPlan.Fallback is { } fallback
                        && providerRejectionSalvage is not null)
                    {
                        var continuation = await providerRejectionContinuations.StartAsync(
                            task,
                            providerRejectionSalvage,
                            fallback,
                            providerRejection,
                            providerRejectionThinking ?? task.ThinkingLevel ?? "medium",
                            providerRejectionPlan.PinCard,
                            attemptId,
                            laneWrite,
                            ct);
                        if (continuation.Started)
                        {
                            orchestratorLog.Append(task.WatchPath, new OrchestratorLogEntry
                            {
                                Kind = OrchestratorLogKinds.Decision,
                                Topic = ProviderRejectionContinuationPolicy.ContinuationReason,
                                JobId = task.Id,
                                Summary = continuation.Reason,
                                Reasoning = fallback.Reason,
                            });
                            return Acknowledge(new RemoteRunCompletionResponse(
                                req.TaskKey,
                                responseOutcome,
                                TaskStates.Ready,
                                continuation.Reason,
                                RunAttemptId: attemptId));
                        }
                        providerRejectionPlan = providerRejectionPlan with
                        {
                            Action = ProviderRejectionContinuationAction.Escalate,
                            Reason = continuation.Reason,
                        };
                        task = scanner.FindJob(task.Id, task.WatchPath) ?? task;
                    }

                    var rejectionReason = ProviderRejectionContinuationPolicy.ComposeEscalationReason(
                        providerRejection,
                        providerRejectionPlan.Reason);
                    var rejected = await humanReviewEscalation.EscalateAsync(
                        task.Id,
                        task.WatchPath,
                        task.ProjectName,
                        HumanReviewEscalationCategories.ProviderRejectedRequest,
                        rejectionReason,
                        ct,
                        laneWrite);
                    if (rejected.Status != MoveJobStatus.Success)
                        return Results.Conflict(new RemoteRunCompletionResponse(
                            req.TaskKey,
                            responseOutcome,
                            task.State,
                            $"Provider-refusal escalation lane move refused: {rejected.Status} {rejected.Message}",
                            RunAttemptId: attemptId));
                    timeline.Append(
                        rejected.NewFolderPath ?? task.FolderPath,
                        TimelineEventKinds.OrchestratorEscalated,
                        TimelineActors.System,
                        rejectionReason,
                        runId: attemptId,
                        details: new Dictionary<string, string>
                        {
                            ["category"] = HumanReviewEscalationCategories.ProviderRejectedRequest,
                            ["providerCode"] = providerRejection.Code ?? string.Empty,
                            ["providerParam"] = providerRejection.Parameter ?? string.Empty,
                            ["providerModel"] = providerRejectionModel ?? string.Empty,
                        });
                    return Acknowledge(new RemoteRunCompletionResponse(
                        req.TaskKey,
                        responseOutcome,
                        TaskStates.Escalated,
                        rejectionReason,
                        RunAttemptId: attemptId));
                }

                // AGT-2861: a run that ended without a recognized terminal
                // outcome but transferred a salvage commit already produced a
                // delivery; it only lacks its finishing round. One bounded
                // automatic continuation on the salvage replaces the escalation,
                // a repeat in the same delivery generation parks the card with
                // the salvage named in its reason.
                var salvage = unverifiedDelivery is null
                                  && MonolithTransitionAdapter.RunTimeoutSalvageContinuationPolicyIsNonTerminalOutcome(outcome)
                    ? RunSalvageReference.From(
                        salvageBranch,
                        salvageCommitSha,
                        req.SalvageRecoveryBranch,
                        req.SalvageRecoveryCommitSha)
                    : null;
                var continuationRoundsUsed = salvage is null
                    ? 0
                    : timeoutContinuations.CountAutomaticRounds(task);
                // AGT-3060: the continuation-or-park choice belongs to the AI
                // Operator. The attempt is settled; the card waits in its lane
                // for the engine receipt, applied by RunTimeoutSalvageEffect.
                AiOperatorDecision? timeoutDecision = null;
                if (unverifiedDelivery is null
                    && MonolithTransitionAdapter.RunTimeoutSalvageContinuationPolicyIsNonTerminalOutcome(outcome))
                {
                    if (reviewInputDecisions.EngineDecides && salvage is not null
                        && MonolithTransitionAdapter.LoopSignal(
                            "completion.run-timeout-salvage-continuation",
                            continuationRoundsUsed,
                            RunTimeoutSalvageContinuationPolicy.MaxAutomaticContinuationRounds,
                            "per-delivery-generation", attemptId,
                            ["checkpoint", "retry", "salvage handoff", "ask"]) is { } timeoutSignal)
                    {
                        var summary = System.Text.Json.JsonSerializer.Serialize(new
                        {
                            outcome,
                            continuationRoundsUsed,
                            salvage.Branch,
                            salvage.CommitSha,
                            reportedReason,
                        });
                        var digest = "sha256:" + Convert.ToHexStringLower(
                            System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(summary)));
                        var occurrence = reviewInputDecisions.Submit(new ReviewInputDecisionRequest(
                            "loop-exhaustion", task.ProjectName, task.Id, task.State,
                            $"timeout-salvage:{attemptId}:{completionKey}", summary, digest, [], attemptId,
                            req.FencingToken, epoch, timeoutSignal));
                        EngineDecisionWaitMarker.Write(task.FolderPath, occurrence.RunId);
                        scanner.InvalidateCache();
                        scanner.PublishCoreFromKnownFolder(task.FolderPath);
                        return Acknowledge(new RemoteRunCompletionResponse(req.TaskKey, responseOutcome,
                            task.State, "Waiting for engine decision.", RunAttemptId: attemptId));
                    }
                    var submission = aiOperator.Submit(new AiOperatorDecisionRequest(task.ProjectName, task.Id,
                        task.State,
                        new AiOperatorDecisionPayload(AiOperatorDeciders.TimeoutSalvage,
                            RunTimeoutSalvageEffect.SubjectKey(attemptId, completionKey),
                            TimeoutSalvage: new TimeoutSalvageFacts(outcome, salvage, continuationRoundsUsed,
                                reportedReason)),
                        Period: null, attemptId, req.FencingToken, epoch));
                    if (submission.WaitsForEngine)
                    {
                        scanner.InvalidateCache();
                        scanner.PublishCoreFromKnownFolder(task.FolderPath);
                        return Acknowledge(new RemoteRunCompletionResponse(req.TaskKey, responseOutcome,
                            task.State, "Waiting for engine decision.", RunAttemptId: attemptId));
                    }
                    timeoutDecision = submission.MonolithDecision;
                }
                if (timeoutDecision?.Effect == AiOperatorEffects.StartContinuation)
                {
                    var continuation = await timeoutContinuations.StartAsync(
                        task, salvage!, reportedReason, attemptId, laneWrite, ct);
                    if (continuation.Started)
                    {
                        orchestratorLog.Append(task.WatchPath, new OrchestratorLogEntry
                        {
                            Kind = OrchestratorLogKinds.Decision,
                            Topic = RunTimeoutSalvageContinuationPolicy.ContinuationReason,
                            JobId = task.Id,
                            Summary =
                                $"Started continuation round {continuation.Round} for \"{task.Title}\": "
                                + $"the run ended without a terminal outcome, salvaged as {salvage!.Describe()}.",
                            Reasoning = continuation.Reason,
                        });
                        return Acknowledge(new RemoteRunCompletionResponse(
                            req.TaskKey,
                            responseOutcome,
                            TaskStates.Ready,
                            $"Automatic continuation round {continuation.Round} of "
                            + $"{RunTimeoutSalvageContinuationPolicy.MaxAutomaticContinuationRounds} "
                            + $"started on salvage {salvage.Describe()}.",
                            RunAttemptId: attemptId));
                    }
                    loggerFactory.CreateLogger("AgentStudio.Tasks.RemoteRunnerCompletion").LogWarning(
                        "continuation-round-not-started task={TaskKey} attempt={AttemptId} salvage={SalvageBranch}@{SalvageSha} reason={Reason}",
                        req.TaskKey,
                        attemptId,
                        salvage!.Branch,
                        salvage.CommitSha,
                        continuation.Reason);
                    task = scanner.FindJob(task.Id, task.WatchPath) ?? task;
                }

                // An unverified completion carries its own category and exact
                // boundary reason instead of a generic agent-outcome text.
                var (category, reason) = unverifiedDelivery is not null
                    ? (HumanReviewEscalationCategories.UnverifiedDelivery, unverifiedDelivery)
                    : RemoteEscalation(
                        outcome,
                        req.Reason,
                        req.NeedsInputMessage,
                        req.GateItems,
                        salvage,
                        continuationRoundsUsed);
                var escalated = await humanReviewEscalation.EscalateAsync(
                    task.Id,
                    task.WatchPath,
                    task.ProjectName,
                    category,
                    reason,
                    ct,
                    laneWrite);
                if (escalated.Status != MoveJobStatus.Success)
                    return Results.Conflict(new RemoteRunCompletionResponse(
                        req.TaskKey,
                        responseOutcome,
                        task.State,
                        $"Escalation lane move refused: {escalated.Status} {escalated.Message}",
                        RunAttemptId: attemptId));
                var settledTask = scanner.FindJob(task.Id, task.WatchPath);
                if (settledTask?.State == TaskStates.Ready)
                    return Acknowledge(new RemoteRunCompletionResponse(req.TaskKey, responseOutcome,
                        TaskStates.Ready, "Waiting for parent delivery integration.", RunAttemptId: attemptId));
                timeline.Append(
                    escalated.NewFolderPath ?? task.FolderPath,
                    TimelineEventKinds.OrchestratorEscalated,
                    TimelineActors.System,
                    reason,
                    runId: attemptId,
                    details: new Dictionary<string, string>
                    {
                        ["category"] = category,
                        ["reason"] = reason,
                    });
                var escalatedFolder = escalated.NewFolderPath ?? task.FolderPath;
                if (needsInput is not null)
                    NeedsInputArtifact.ReferenceFromParkedBlocker(
                        escalatedFolder,
                        loggerFactory.CreateLogger("AgentStudio.Tasks.NeedsInput"));
                orchestratorLog.Append(task.WatchPath, new OrchestratorLogEntry
                {
                    Kind = OrchestratorLogKinds.Intervention,
                    Topic = category,
                    JobId = task.Id,
                    Summary = needsInput is null
                        ? $"Escalated \"{task.Title}\": {reason}"
                        : $"Needs input for \"{task.Title}\": {needsInput.FirstLine}",
                    Reasoning = reason,
                });
                return Acknowledge(new RemoteRunCompletionResponse(
                    req.TaskKey,
                    responseOutcome,
                    TaskStates.Escalated,
                    reason,
                    RunAttemptId: attemptId));
            }

            // Persist recovery custody before either authority can publish Ready.
            // Engine completion returns below without running the monolith lane path.
            var resolutionReported = outcome == "mechanicalfallback"
                && req.SessionContinuation?.IntegrationConflictResolved == true;
            var recoveryRef = req.ImmutableResultRef ?? req.SalvageRecoveryBranch ?? req.SalvageBranch;
            var recoverySha = req.ResultSha ?? req.SalvageRecoveryCommitSha ?? req.SalvageCommitSha;
            var hasRecoveryResult = !string.IsNullOrWhiteSpace(recoveryRef)
                && ReviewSubjectStore.IsValidResultSha(recoverySha);
            var recoveryBaseSaved = !resolutionReported;
            if (!providerSignInExpired && outcome is ("mechanicalfallback" or "transientfailure")
                && hasRecoveryResult)
            {
                var ready = scanner.FindJob(task.Id, task.WatchPath) ?? task;
                var recoveryBase = new ContinuationBaseRecord(
                    recoveryRef!,
                    recoverySha!,
                    outcome == "transientfailure" ? "transient-model-capacity" :
                        req.SessionContinuation?.FallbackReason ?? "mechanical-fallback",
                    attemptId, DateTime.UtcNow);
                recoveryBaseSaved = outcome == "mechanicalfallback"
                    ? IntegrationConflictRecovery.SaveMechanicalFallbackBase(
                        git, git.ResolveRepoRootForWatchPath(task.WatchPath), ready.FolderPath, recoveryBase,
                        resolutionReported)
                    : ContinuationBaseStore.SaveAttemptResult(ready.FolderPath, recoveryBase);
            }
            if (recoveryBaseSaved && resolutionReported && hasRecoveryResult
                && context.RequestServices.GetService<IntegrationConflictOwnership>() is { } conflictOwnership)
            {
                var ready = scanner.FindJob(task.Id, task.WatchPath) ?? task;
                var pin = ContinuationBaseStore.Read(ready.FolderPath);
                if (pin is { AttemptId: var sourceAttempt } && sourceAttempt == attemptId
                    && string.Equals(pin.CommitSha, recoverySha, StringComparison.OrdinalIgnoreCase))
                    recoveryBaseSaved = conflictOwnership.RecordVerifiedResolution(ready, req.FencingToken,
                        req.IntegrationBranch ?? task.IntegrationBranch ?? "", pin, git,
                        git.ResolveRepoRootForWatchPath(task.WatchPath));
            }
            if (!recoveryBaseSaved)
                return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable,
                    title: "Continuation base persistence failed",
                    detail: $"Run {attemptId} settled, but its fresh-attempt base could not be verified or saved. Retry completion.");
            if (outcome == "mechanicalfallback")
            {
                var ready = scanner.FindJob(task.Id, task.WatchPath) ?? task;
                AgentStudio.Runner.SessionContinuationLedgerStore.SaveFreshReason(
                    ready.FolderPath,
                    req.SessionContinuation?.FallbackReason ?? "resumed-round-failed");
            }

            var codingMode = MonolithTransitionSwitch.For(configuration, "CodingCompletion");
            var codingModelActive = codingMode == OrchestrationExecutionMode.Engine
                && configuration.GetValue("Orchestration:DecisionModel:ActiveCodingCompletion", false);
            var codingOccurrenceKey = $"coding-completion:{attemptId}:{completionKey}";
            var priorCodingOccurrence = orchestration.GetByIdempotencyKey(codingOccurrenceKey);
            var pendingCodingOccurrence = priorCodingOccurrence is not null
                && priorCodingOccurrence.Status is ("pending" or "leased" or "applying")
                && orchestration.GetOccurrence(priorCodingOccurrence.RunId)?.Shadow == false;
            if ((codingMode is (OrchestrationExecutionMode.Engine or OrchestrationExecutionMode.Shadow)
                    || pendingCodingOccurrence)
                && !string.Equals(task.State, targetState, StringComparison.OrdinalIgnoreCase))
            {
                var payload = System.Text.Json.JsonSerializer.Serialize(new
                {
                    agentOutcome = outcome,
                    runAttemptId = attemptId,
                    targetState,
                    resultSha,
                    resultRef = req.ImmutableResultRef,
                    reviewAttemptRequest,
                    reviewSubject = reviewAttemptRequest is null ? null : new ReviewSubjectRecord
                    {
                        TaskKey = req.TaskKey,
                        RunAttemptId = settled.RunAttempt!.AttemptId,
                        Project = task.ProjectName,
                        Repository = req.Repository ?? git.ResolveRepoRootForWatchPath(task.WatchPath) ?? string.Empty,
                        ResultSha = settled.RunAttempt.ResultSha!,
                        BaseSha = settled.RunAttempt.ResultEnvelope?.BaseSha ?? req.BaseSha,
                        AttemptChainId = req.AttemptChainId!,
                        Executor = req.RunnerId,
                        LeaseId = req.LeaseId,
                        FencingToken = req.FencingToken,
                        ImmutableResultRef = settled.RunAttempt.ResultEnvelope?.ImmutableRemoteRef,
                        ResultRef = reviewAttemptRequest.ResultRef,
                        IntegrationBranch = deliveryRange?.IntegrationBranch
                            ?? TaskIntegrationBranch.NormalizeRef(req.IntegrationBranch),
                        CompletedAtUtc = new DateTimeOffset(DateTime.SpecifyKind(
                            settled.RunAttempt.TerminalAt ?? settled.RunAttempt.CreatedAt,
                            DateTimeKind.Utc)),
                    },
                });
                var codingDecision = AgentStudio.Runner.MonolithTransitionAdapter.StageCoding(
                    task.Id, attemptId, targetState);
                var occurrence = orchestration.Create(task.ProjectName, task.Id,
                    AgentStudio.TaskServer.Contracts.OrchestrationStage.ReviewDecision,
                    payload, codingOccurrenceKey, task.State,
                    attemptId, req.FencingToken, epoch,
                    claimable: !codingModelActive,
                    profile: "CodingCompletion", shadow: codingMode == OrchestrationExecutionMode.Shadow,
                    monolithAction: codingMode == OrchestrationExecutionMode.Shadow
                        ? codingDecision.Action.ToString() : null,
                    monolithReason: codingMode == OrchestrationExecutionMode.Shadow
                        ? codingDecision.Reason : null);
                if (codingMode == OrchestrationExecutionMode.Shadow || codingModelActive)
                {
                    // The engine receives the same frozen grounds in shadow and active modes.
                    try
                    {
                        decisionGrounds.FreezeCodingCompletion(new CodingCompletionObservation(
                            occurrence.RunId, task, attemptId, req.FencingToken, epoch, outcome, targetState,
                            settledRun?.ResultSha ?? resultSha,
                            settledRun?.ResultEnvelope?.BaseSha ?? req.BaseSha,
                            settledRun?.ResultEnvelope?.ImmutableRemoteRef ?? req.ImmutableResultRef,
                            settledRun?.ResultEnvelope is not null, codingDecision, occurrence.CreatedAt),
                            codingModelActive
                                ? AgentStudio.OrchestrationDecisions.DecisionReceiptPolicy.ActiveMode
                                : AgentStudio.OrchestrationDecisions.DecisionReceiptPolicy.ShadowMode);
                    }
                    catch (Exception exception)
                    {
                        if (codingModelActive) throw;
                        loggerFactory.CreateLogger("AgentStudio.Runner.DecisionGrounds").LogWarning(exception,
                            "decision-grounds-freeze-failed task={TaskKey} occurrence={Occurrence}",
                            req.TaskKey, occurrence.RunId);
                    }
                }
                if (codingModelActive)
                    orchestration.Activate(occurrence.RunId);
                var occurrenceIsEngine = orchestration.GetOccurrence(occurrence.RunId)?.Shadow != true;
                if (occurrenceIsEngine
                    && occurrence.Status is ("pending" or "leased" or "applying"))
                    EngineDecisionWaitMarker.Write(task.FolderPath, occurrence.RunId);
                if (occurrenceIsEngine)
                {
                    scanner.InvalidateCache();
                    scanner.PublishCoreFromKnownFolder(task.FolderPath);
                    return Acknowledge(new RemoteRunCompletionResponse(req.TaskKey, responseOutcome,
                        task.State, "Waiting for engine decision.", RunAttemptId: attemptId,
                        ReviewAttemptId: reviewAttempt?.AttemptId,
                        ReviewSubjectId: reviewAttempt?.Subject.SubjectId));
                }
            }
            if (!string.Equals(task.State, targetState, StringComparison.OrdinalIgnoreCase))
            {
                var move = await transitions.MoveAsync(
                    task.Id, targetState, task.WatchPath, ct,
                    cause: operatorStopped
                        ? $"remote-operator-stop:{source}"
                        : deliveryFailure is null
                            ? $"remote-runner-completion:{source}"
                            : $"remote-delivery-envelope-retry:{deliveryFailure.Attempt}/{deliveryFailure.MaximumAttempts}",
                    authorityWrite: laneWrite,
                    suppressProductExecution: true,
                    // A verified completion is the delivery hand-off; an unverified
                    // one is requeued for another delivery round by the runner, and
                    // an operator stop returns the card without claiming either.
                    transitionCause: deliveryFailure is null && !operatorStopped
                        && outcome is not ("mechanicalfallback" or "transientfailure")
                        ? LaneChangeCauses.Delivered
                        : LaneChangeCauses.RunnerRequeue,
                    transitionDetail: operatorStopped
                        ? "operator-stop"
                        : deliveryFailure is null
                            ? outcome
                            : $"delivery-envelope-retry {deliveryFailure.Attempt}/{deliveryFailure.MaximumAttempts}");
                if (move.Status != MoveJobStatus.Success)
                    return Results.Conflict(new RemoteRunCompletionResponse(
                        req.TaskKey, reportedOutcome, task.State, $"Lane move refused: {move.Status} {move.Message}",
                        RunAttemptId: attemptId,
                        ReviewAttemptId: reviewAttempt?.AttemptId,
                        ReviewSubjectId: reviewAttempt?.Subject.SubjectId));
            }

            // AGT-2870: the stop request this attempt answered is spent. A
            // Pause-and-Send stop queued its follow-up as a pending intent, so
            // the stopped card goes to the front of Ready and the next claim
            // consumes that follow-up as the next round.
            if (operatorStopped)
            {
                var stopRequest = settledStop;
                task = scanner.FindJob(task.Id, task.WatchPath) ?? task;
                if (RemoteRunStopReasons.IsFollowup(stopRequest?.Reason) && task.PendingIntent is not null)
                {
                    var position = states.PromoteToReadyTop(
                        task.Id,
                        task.WatchPath,
                        transitionCause: LaneChangeCauses.RunnerRequeue,
                        transitionDetail: "operator-stop-followup");
                    loggerFactory.CreateLogger("AgentStudio.Tasks.RemoteRunnerCompletion").LogInformation(
                        "remote-operator-stop-followup-released task={TaskKey} attempt={AttemptId} mode={Mode} position={Position}",
                        req.TaskKey,
                        attemptId,
                        task.PendingIntent.Mode,
                        position);
                }
            }
            // The claim guard and this mint share ReviewAttemptTaskLifecycleService's
            // lifecycle lock. The persisted lane transition above therefore closes
            // the former Progress-window race: a poll sees either no attempt or an
            // attempt whose task is already in Auto Review.
            if (reviewAttemptRequest is not null)
            {
                task = scanner.FindJob(task.Id, task.WatchPath) ?? task;
                var review = reviewAttemptLifecycle.CreateReviewAttemptInAutoReview(task, reviewAttemptRequest);
                if (!review.Accepted || review.ReviewAttempt is null)
                {
                    return Results.Conflict(new RemoteRunCompletionResponse(
                        req.TaskKey, reportedOutcome, task.State, review.Message,
                        RunAttemptId: attemptId,
                        FailureClassification: review.Status.ToString()));
                }
                reviewAttempt = review.ReviewAttempt;
                var run = settled.RunAttempt!;
                ReviewSubjectStore.Write(task.FolderPath, new ReviewSubjectRecord
                {
                    TaskKey = req.TaskKey,
                    RunAttemptId = run.AttemptId,
                    Project = task.ProjectName,
                    Repository = req.Repository
                                 ?? git.ResolveRepoRootForWatchPath(task.WatchPath)
                                 ?? string.Empty,
                    ResultSha = run.ResultSha!,
                    BaseSha = run.ResultEnvelope?.BaseSha ?? req.BaseSha,
                    AttemptChainId = req.AttemptChainId!,
                    Executor = req.RunnerId,
                    LeaseId = req.LeaseId,
                    FencingToken = req.FencingToken,
                    ImmutableResultRef = run.ResultEnvelope?.ImmutableRemoteRef,
                    ResultRef = reviewAttemptRequest.ResultRef,
                    IntegrationBranch = deliveryRange?.IntegrationBranch
                                        ?? TaskIntegrationBranch.NormalizeRef(req.IntegrationBranch),
                    CompletedAtUtc = DateTimeOffset.UtcNow,
                });
            }

            loggerFactory.CreateLogger("AgentStudio.Tasks.RemoteRunnerCompletion").LogInformation(
                "remote-runner-completion project={Project} task={TaskKey} runner={Runner} outcome={Outcome} targetState={TargetState} token={FencingToken}",
                task.ProjectName, req.TaskKey, source, outcome, targetState, req.FencingToken);
            if (context.Items[AccessSecurityMiddleware.RunnerPrincipalItem] is RunnerPrincipal runnerPrincipal)
            {
                accessSecurity.AppendRunAudit(new RunSecurityAuditEvent(
                    DateTime.UtcNow, "completion", req.TaskKey, task.ProjectName,
                    InitiatingPrincipal(task.OwnerClientId), runnerPrincipal.RunnerId, runnerPrincipal.CredentialId,
                    req.FencingToken, outcome));
            }
            return Acknowledge(new RemoteRunCompletionResponse(
                req.TaskKey, responseOutcome, targetState,
                Message: deliveryFailure is null ? null : unverifiedDelivery,
                RunAttemptId: attemptId,
                ReviewAttemptId: reviewAttempt?.AttemptId,
                ReviewSubjectId: reviewAttempt?.Subject.SubjectId));
            }
            finally
            {
                ClaimGate.Release();
            }
        }).WithPublicDemoExecutionDenied(ExecutionAdmissionPath.PostStep);
    }

    internal static IReadOnlyList<string>? ProviderAuthReprobeRequest(
        bool eligible,
        IEnumerable<string> requiredCapabilities)
    {
        if (eligible) return null;
        var requested = requiredCapabilities
            .Where(key => key.StartsWith("provider-auth:", StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        return requested.Length == 0 ? null : requested;
    }

    private static string? WriteGateItems(string folderPath, IReadOnlyList<string>? gateItems)
    {
        var items = (gateItems ?? [])
            .Where(item => !string.IsNullOrWhiteSpace(item))
            .Select(item => item.Replace('\r', ' ').Replace('\n', ' ').Trim())
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (items.Count == 0) return null;

        const string relativePath = "orchestrator-follow-up.md";
        var path = Path.Combine(folderPath, relativePath);
        var existing = File.Exists(path) ? File.ReadAllText(path) : string.Empty;
        var sb = new StringBuilder(existing);
        if (sb.Length == 0)
            sb.Append("# Orchestrator follow-up\n\n");
        else if (!existing.EndsWith("\n\n", StringComparison.Ordinal))
            sb.Append(existing.EndsWith('\n') ? "\n" : "\n\n");
        foreach (var item in items)
        {
            var row = $"- [ ] {item}";
            if (!existing.Contains(row, StringComparison.Ordinal))
                sb.Append(row).Append('\n');
        }
        File.WriteAllText(path, sb.ToString(), Encoding.UTF8);
        return relativePath;
    }

    private static bool CanonicalLeaseWritePresent(
        string? attemptId,
        long? authorityEpoch,
        string? idempotencyKey) =>
        !string.IsNullOrWhiteSpace(attemptId)
        && authorityEpoch is > 0
        && !string.IsNullOrWhiteSpace(idempotencyKey);

    private static bool SameRepositoryUrl(string? actual, string expected) =>
        string.Equals(actual?.Trim().TrimEnd('/'), expected.Trim().TrimEnd('/'), StringComparison.Ordinal)
        || GitHubRepositoryName.MatchesAppCloneUrl(expected, actual);

    // Stable per attempt, so a repeated refusal does not rewrite the card.
    internal static string CompletionPendingReason(PendingRunCompletion pending) =>
        $"Earlier run attempt {pending.AttemptId} owns a pending completion since " +
        $"{pending.Since.ToUniversalTime():O}; the card waits until the server acknowledges that completion.";

    private static string OneLine(string? value)
    {
        var clean = (value ?? "preflight failed").Replace('\r', ' ').Replace('\n', ' ').Trim();
        return clean.Length <= 1000 ? clean : clean[..1000];
    }

    /// <summary>
    /// Fill a partial acquire request with this backend's runner identity so a
    /// local caller need only name the task; a remote runner supplies its own
    /// identity and those values win. Keeps the previously-unused lease API
    /// productive for the in-process runner without forcing every caller to
    /// re-derive host/pid/backend.
    /// </summary>
    private static RunLeaseAcquireRequest StampIdentity(RunLeaseAcquireRequest req, RunnerIdentity identity) => req with
    {
        RunnerId = string.IsNullOrWhiteSpace(req.RunnerId) ? identity.RunnerId : req.RunnerId,
        RunnerName = string.IsNullOrWhiteSpace(req.RunnerName) ? identity.RunnerName : req.RunnerName,
        Hostname = string.IsNullOrWhiteSpace(req.Hostname) ? identity.Hostname : req.Hostname,
        BackendName = string.IsNullOrWhiteSpace(req.BackendName) ? identity.BackendName : req.BackendName,
        Pid = req.Pid == 0 ? Environment.ProcessId : req.Pid,
    };

    /// <summary>
    /// Server-side occupancy of one execution host: tasks in Progress or Ready whose
    /// current run lease belongs to this host. This is the count host capacity
    /// admission spends, so a daemon that under-reports (or a second daemon
    /// process on the same machine) cannot exceed the central ceiling.
    /// </summary>
    private static int CountHostLeases(
        IEnumerable<TaskInfo> snapshot,
        RunLeaseService leases,
        string? clientId,
        string runnerId)
    {
        var count = 0;
        foreach (var task in snapshot)
        {
            if (task.Fixture) continue;
            if (task.State is not (TaskStates.Progress or TaskStates.Ready)) continue;
            var key = task.Key ?? task.TaskKey ?? task.Id;
            if (string.IsNullOrWhiteSpace(key)) continue;
            var inspection = leases.Inspect(key);
            if (inspection.State != "active" || inspection.Lease is null) continue;
            var lease = inspection.Lease;
            if ((!string.IsNullOrWhiteSpace(clientId)
                 && string.Equals(lease.ClientId, clientId, StringComparison.OrdinalIgnoreCase))
                || string.Equals(lease.RunnerId, runnerId, StringComparison.OrdinalIgnoreCase))
            {
                count++;
            }
        }
        return count;
    }

    /// <summary>
    /// DEPRECATED COMPATIBILITY READ (remove after 2026-10-01). Capacity now
    /// lives on the host, but a host that has never been given a central target
    /// must not lose the parallelism its projects were configured with. The
    /// largest <c>maxParallelism</c> among the projects assigned to this runner
    /// seeds the host ceiling once; after that the host target is authoritative
    /// and this value is ignored.
    /// </summary>
    private static int? DeprecatedProjectCompatCeiling(
        ProjectSettingsService settings,
        string runnerId,
        string runnerName)
    {
        var ceiling = 0;
        foreach (var project in settings.GetAll().Values)
        {
            if (ExecutionLocations.RequiredClassCapability(
                    ProjectExecutionPolicy.ResolveExecutionLocation(project)) is not null)
                continue;
            if (!ProjectExecutionPolicy.IsAssignedRemote(project, runnerId, runnerName)) continue;
            ceiling = Math.Max(ceiling, project.MaxParallelism);
        }
        return ceiling > 0 ? ceiling : null;
    }

    /// T0b (CAR migration plan §3 T0b / §7 AP3) — resolve the claimed card's
    /// execution specification for the wire. This is deliberately the <b>same</b>
    /// source the local path reads at spawn time, so a card runs the same way
    /// wherever it lands:
    /// <list type="bullet">
    ///   <item>CLI: <c>task.cliType</c>, normalized exactly as <c>CliRouter.Get</c>
    ///     resolves it (unknown / unset ⇒ claude, the project default).</item>
    ///   <item>Model / thinking level: the route admitted for this attempt.</item>
    ///   <item>Permission / context mode: <c>ProjectSettingsService.ResolveCliMode</c>
    ///     and <c>ResolveContextMode</c> — the identical live lookups the local
    ///     spawn performs, so a project toggle takes effect on the next claim.</item>
    /// </list>
    ///
    /// <para>
    /// The local launch and remote claim share the fresh coding selection.
    /// A replay uses the final route persisted with the lease. Older attempts use
    /// the start event, durable fallback marker or configured card route.
    /// </para>
    /// </summary>
    private static RunSpecDto BuildRunSpec(
        TaskInfo task,
        ProjectSettingsService settings,
        AgentStudio.Prompts.RuntimePromptService prompts,
        TimelineLog timeline,
        DossierMaintenanceService? dossierMaintenance,
        SelectionRoute route,
        OrchestratorDecisionStore? decisionReceipts = null,
        AgentStudio.Registry.OrchestratorDefaultsProvider? orchestratorDefaults = null)
    {
        var projectSettings = settings.Get(task.ProjectName);

        var modeFraming = InterruptedRunWork.AppendSection(
            DeliveryFailureEvidence.Append(task.FolderPath,
                BuildModeFraming(task, prompts, dossierMaintenance) ?? string.Empty),
            timeline.ReadAll(task.FolderPath));

        var emergency = orchestratorDefaults?.ResolveCodingEmergencyLimit(task.ProjectName)
            ?? (AgentStudio.TaskServer.Contracts.CodingEmergencyLimit.DefaultSeconds, "platform");
        var operatorLimit = decisionReceipts?.AppliedRunLimitSeconds(task.Id, task.ProjectName);
        return new RunSpecDto(
            route.CliType,
            route.Model,
            route.ThinkingLevel,
            settings.ResolveCliMode(task.ProjectName, route.CliType).Mode,
            settings.ResolveContextMode(task.ProjectName, route.CliType, task.ContextMode).Mode,
            modeFraming,
            RunTimeoutSeconds: operatorLimit ?? emergency.Item1,
            RunTimeoutSource: operatorLimit is null ? emergency.Item2 : "operator",
            TaskTitle: task.Title,
            AllowWebAccess: task.AllowWebAccess,
            StatusCommandIntervalSeconds: projectSettings.StatusCommandIntervalSeconds,
            TaskSummary: task.Summary,
            CommitCoAuthor: AgentStudio.TaskServer.Contracts.CommitCoAuthor.Normalize(projectSettings.CommitCoAuthor));
    }

    private static SelectionRoute ResolveRunRoute(TaskInfo task, QuotaAdmissionPlan? admissionPlan)
    {
        var pending = admissionPlan is null ? CodingSelectionCalls.PendingRoute(task) : null;
        var cli = CliTypes.Normalize(!string.IsNullOrWhiteSpace(pending?.CliType)
            ? pending.CliType : admissionPlan?.CliType ?? task.CliType);
        var model = pending?.To ?? admissionPlan?.Model ?? task.Model;
        model = string.IsNullOrWhiteSpace(model) ? null : model.Trim();
        var thinking = admissionPlan is not null ? admissionPlan.ThinkingLevel
            : pending?.ThinkingLevel ?? task.ThinkingLevel;
        return new SelectionRoute(cli, model, string.IsNullOrWhiteSpace(thinking)
            ? null : ModelMetadataRegistry.ResolveThinkingLevel(cli, model, thinking));
    }

    internal static string? BuildModeFraming(
        TaskInfo task,
        AgentStudio.Prompts.RuntimePromptService prompts,
        DossierMaintenanceService? dossierMaintenance)
    {
        // The standalone runner fetches prompt.md verbatim, so mode and Dossier
        // contracts must travel with the claim. Best-effort: discovery or a
        // framing render failure must never block a claim.
        string framing;
        try
        {
            framing = prompts.RenderModeFraming(task.Mode, task.AllowWebAccess);
        }
        catch (Exception ex)
        {
            SilentCatch.Note(ex, "BuildRunSpec: mode framing is best-effort");
            return null;
        }

        try
        {
            if (!TaskModes.IsReportOnly(task.Mode)
                && !TaskModes.IsConcept(task.Mode)
                && dossierMaintenance is not null)
            {
                var targets = dossierMaintenance.ResolveTargets(task.ProjectName, task);
                if (targets.Count > 0)
                {
                    var taskKey = string.IsNullOrWhiteSpace(task.Key) ? task.Id : task.Key;
                    framing += prompts.RenderDossierMaintenanceFraming(
                        taskKey,
                        DossierMaintenanceService.RenderTargetList(targets),
                        new PromptCallContext(
                            task.ProjectName,
                            PipelineCatalogue.DossierMaintenanceStepId,
                        task.Model));
                }
            }
        }
        catch (Exception ex)
        {
            SilentCatch.Note(ex, "BuildRunSpec: Dossier framing is best-effort");
        }
        return string.IsNullOrWhiteSpace(framing) ? null : framing;
    }

    private static RunSpecDto AddPromptEnrichment(RunSpecDto runSpec, string? enrichmentContext)
        => runSpec with
        {
            ModeFraming = PromptEnrichmentService.ComposeModeFraming(
                runSpec.ModeFraming,
                enrichmentContext),
        };

    private static RunSpecDto AddStashedFollowUp(
        RunSpecDto runSpec,
        PendingIntent? intent,
        string? claimId)
        => intent is null
            ? runSpec
            : runSpec with
            {
                FollowUp = new AgentStudio.TaskServer.Contracts.FollowUpDeliveryDto(
                    intent.Prompt,
                    intent.Mode,
                    AgentStudio.TaskServer.Contracts.FollowUpPromptDigest.Compute(intent.Prompt),
                    intent.SavedAt,
                    intent.SavedReason,
                    intent.Author,
                    claimId),
            };

    private static void CaptureRemoteRunVersions(IServiceProvider services, TaskInfo task, RunSpecDto runSpec, string attemptId, ILogger logger)
    {
        if (services.GetService<AgentStudio.DecisionRecords.StudioDecisionStore>()?.Capture is not { } capture)
            return;
        try
        {
            capture.StartCodingRun(task.ProjectName, task.Id, attemptId,
                null, runSpec.CliType, runSpec.Model, runSpec.ThinkingLevel, runSpec.SkillSelection, DateTime.UtcNow,
                runSpec.BriefVersion ?? BriefVersionStore.ReadCurrent(task.FolderPath), task.Mode,
                platformRules: runSpec.SkillPlatformRules,
                brief: File.Exists(Path.Combine(task.FolderPath, "prompt.md")) ? File.ReadAllText(Path.Combine(task.FolderPath, "prompt.md")) : null);
        }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or IOException or InvalidOperationException)
        {
            logger.LogWarning(ex, "Coding run versions could not be stored for {Project}/{JobId}", task.ProjectName, task.Id);
        }
    }

    private static RunSpecDto AddPersistedPromptEnrichment(RunSpecDto runSpec, TaskInfo task, string? attemptId)
    {
        if (attemptId is not null && RunSkillSelector.ReadPin(task) is { } selection)
        {
            runSpec = runSpec with
            {
                SkillSelection = selection with { Receipt = selection.Receipt with { AttemptId = attemptId } },
            };
        }
        try
        {
            var report = PromptEnrichmentService.ReadReport(task.FolderPath);
            if (report is null || report.Status != PromptEnrichmentStatuses.Enriched)
                return runSpec;
            if (runSpec.SkillSelection is { PromptText.Length: > 0 })
            {
                var ids = report.RuleBlocks.Select(rule => rule.Id).ToHashSet(StringComparer.Ordinal);
                runSpec = runSpec with
                {
                    SkillPlatformRules = string.Join("\n\n", report.AppendedBlocks
                        .Where(block => ids.Contains(block.Id)).Select(block => block.ExactContent)),
                };
            }
            var contextPath = Path.Combine(
                task.FolderPath,
                IntakeRunner.EnrichedContextRelativePath.Replace('/', Path.DirectorySeparatorChar));
            return File.Exists(contextPath)
                ? AddPromptEnrichment(runSpec, File.ReadAllText(contextPath))
                : runSpec;
        }
        catch (Exception ex)
        {
            SilentCatch.Note(ex, "AddPersistedPromptEnrichment: replay uses base mode framing");
            return runSpec;
        }
    }

    private static QuotaAdmissionPlan? ReadPersistedQuotaPlan(TaskInfo task, PendingIntent? intent, string? attemptId)
    {
        if (!string.IsNullOrWhiteSpace(attemptId) && TaskSessionLog.ReadSessionEventsInFolder(task.FolderPath)
            .LastOrDefault(row => row.RunAttemptId == attemptId && row.Kind == "start") is { ExecutionCli.Length: > 0 } started)
            return new QuotaAdmissionPlan(QuotaAdmissionOutcome.LaunchPrimary, started.ExecutionCli,
                started.Model, started.ThinkingLevel, false, "Replayed the admitted run route.", null, null)
            {
                ReturnedToCardRoute = CodingRoutePolicy.IsCardRouteReturn(started.RouteChange),
            };

        // A restart can leave the old sidecar beside a newly published intent.
        if (intent?.UseCardRoute == true) return null;
        var marker = QuotaFallbackMarker.TryRead(task.FolderPath);
        if (marker is null || string.IsNullOrWhiteSpace(marker.CliType)) return null;
        return new QuotaAdmissionPlan(
            QuotaAdmissionOutcome.LaunchFallback,
            marker.CliType,
            marker.Model,
            marker.ThinkingLevel,
            IsFallback: true,
            Reason: marker.Reason ?? "replayed quota fallback",
            NextResetAt: null,
            Projection: null);
    }

    /// <summary>
    /// AGT-5627: stores the work a host saved for its dead run on the card, before
    /// the release lets another host claim it. A failure keeps the release going;
    /// the branch stays on origin and the log names it.
    /// </summary>
    private static async Task RecordInterruptedWorkAsync(
        RunLeaseReleaseRequest req,
        InterruptedRunWork work,
        TaskScannerService scanner,
        TaskStateMachine states,
        TimelineLog timeline,
        TimeProvider clock,
        string? host,
        ILoggerFactory loggerFactory)
    {
        var recorded = false;
        Exception? failure = null;
        try
        {
            // The lane lock keeps a concurrent move from leaving the row in the old folder.
            if (FindTask(scanner, req.TaskKey) is { } task)
                await states.ApplyIfCurrentAsync(task.Id, task.WatchPath, static _ => true, live =>
                {
                    recorded = work.Record(
                        timeline, live.FolderPath, req.AttemptId!, host, clock.GetUtcNow().UtcDateTime);
                    return Task.CompletedTask;
                });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException)
        {
            failure = ex;
        }
        loggerFactory.CreateLogger("AgentStudio.Tasks.RemoteRunnerRelease").Log(
            recorded ? LogLevel.Information : LogLevel.Error, failure,
            "interrupted-run-work task={TaskKey} attempt={AttemptId} ref={Ref} sha={Sha} recorded={Recorded}",
            req.TaskKey, req.AttemptId, work.Ref, work.CommitSha, recorded);
    }

    /// <summary>
    /// AGT-2870: a release that reports a lost detached worker and names the
    /// salvage the runner published for that attempt is the same situation as an
    /// AGT-2861 timeout - the work exists and only lacks its finishing round. It
    /// therefore gets the same bounded automatic continuation, built by the same
    /// service, and escalates with the ref once the budget for this delivery
    /// generation is spent.
    /// </summary>
    private static async Task ApplyLostWorkerContinuationAsync(
        RunLeaseReleaseRequest req,
        TaskScannerService scanner,
        RunTimeoutContinuationService continuations,
        HumanReviewEscalation humanReviewEscalation,
        OrchestratorLog orchestratorLog,
        ReviewInputDecisionGateway reviewInputDecisions,
        ILoggerFactory loggerFactory,
        CancellationToken ct)
    {
        if (!LostWorkerContinuationPolicy.IsLostWorkerRelease(req.Outcome)) return;

        var logger = loggerFactory.CreateLogger("AgentStudio.Tasks.RemoteWorkerLost");
        var task = FindTask(scanner, req.TaskKey);
        if (task is null)
        {
            logger.LogWarning(
                "worker-lost-release-unknown-task task={TaskKey} attempt={AttemptId}",
                req.TaskKey,
                req.AttemptId);
            return;
        }

        var salvage = RunSalvageReference.From(req.SalvageBranch, req.SalvageCommitSha, null, null);
        var roundsUsed = salvage is null ? 0 : continuations.CountAutomaticRounds(task);
        var action = LostWorkerContinuationPolicy.Decide(req.Outcome, salvage is not null, roundsUsed);
        logger.LogInformation(
            "worker-lost-release task={TaskKey} attempt={AttemptId} salvage={Salvage} rounds={Rounds} action={Action}",
            req.TaskKey,
            req.AttemptId,
            salvage?.Describe() ?? "none",
            roundsUsed,
            action);
        if (action == RunTimeoutSalvageAction.None) return;

        var attemptId = (req.AttemptId ?? req.LeaseId).Trim();
        var laneWrite = new AttemptWriteReference(
            attemptId,
            req.FencingToken,
            req.AuthorityEpoch ?? 0,
            $"lane-worker-lost:{attemptId}");
        if (action == RunTimeoutSalvageAction.StartContinuation)
        {
            var continuation = await continuations.StartAsync(
                task,
                salvage!,
                LostWorkerContinuationPolicy.ReleaseOutcome,
                attemptId,
                laneWrite,
                ct,
                RunContinuationCause.WorkerLost(
                    LostWorkerContinuationPolicy.ReleaseOutcome,
                    req.Detail));
            if (continuation.Started)
            {
                orchestratorLog.Append(task.WatchPath, new OrchestratorLogEntry
                {
                    Kind = OrchestratorLogKinds.Decision,
                    Topic = LostWorkerContinuationPolicy.ContinuationReason,
                    JobId = task.Id,
                    Summary =
                        $"Started continuation round {continuation.Round} for \"{task.Title}\": "
                        + $"the detached worker was lost, salvaged as {salvage!.Describe()}.",
                    Reasoning = continuation.Reason,
                });
                return;
            }

            logger.LogWarning(
                "worker-lost-continuation-not-started task={TaskKey} attempt={AttemptId} salvage={Salvage} reason={Reason}",
                req.TaskKey,
                attemptId,
                salvage!.Describe(),
                continuation.Reason);
        }

        if (reviewInputDecisions.EngineDecides && salvage is not null
            && MonolithTransitionAdapter.LoopSignal(
                "completion.run-timeout-salvage-continuation", roundsUsed,
                RunTimeoutSalvageContinuationPolicy.MaxAutomaticContinuationRounds,
                "per-delivery-generation", attemptId,
                ["checkpoint", "retry", "salvage handoff", "ask"]) is { } lostWorkerSignal)
        {
            var summary = System.Text.Json.JsonSerializer.Serialize(new
            {
                outcome = req.Outcome,
                roundsUsed,
                salvage.Branch,
                salvage.CommitSha,
                req.Detail,
            });
            var digest = "sha256:" + Convert.ToHexStringLower(
                System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(summary)));
            var occurrence = reviewInputDecisions.Submit(new ReviewInputDecisionRequest(
                "loop-exhaustion", task.ProjectName, task.Id, task.State,
                $"lost-worker:{attemptId}", summary, digest, [], attemptId,
                req.FencingToken, req.AuthorityEpoch ?? 0, lostWorkerSignal));
            EngineDecisionWaitMarker.Write(task.FolderPath, occurrence.RunId);
            return;
        }

        var escalationReason = LostWorkerContinuationPolicy.ComposeEscalationReason(
            req.Detail, salvage, roundsUsed);
        var escalated = await humanReviewEscalation.EscalateAsync(
            task.Id,
            task.WatchPath,
            task.ProjectName,
            HumanReviewEscalationCategories.InfraCrash,
            escalationReason,
            ct,
            laneWrite);
        if (escalated.Status != MoveJobStatus.Success)
        {
            logger.LogWarning(
                "worker-lost-escalation-refused task={TaskKey} attempt={AttemptId} status={Status} message={Message}",
                req.TaskKey,
                attemptId,
                escalated.Status,
                escalated.Message);
            return;
        }
        orchestratorLog.Append(task.WatchPath, new OrchestratorLogEntry
        {
            Kind = OrchestratorLogKinds.Intervention,
            Topic = HumanReviewEscalationCategories.InfraCrash,
            JobId = task.Id,
            Summary = $"Parked \"{task.Title}\": {escalationReason}",
            Reasoning = escalationReason,
        });
    }

    internal static RunTriggerMetadata BuildRemoteClaimTrigger(
        string? ownerClientId,
        PendingIntent? pendingIntent,
        int priorRunCount,
        ReviewConcernRoundLedger? concernRound,
        string runnerId,
        string attemptId)
    {
        if (concernRound is { StillOpen: true })
        {
            return new RunTriggerMetadata(
                concernRound.RoundKind,
                "pipeline",
                concernRound.RoundKind == RunTriggers.ReviewConcern
                    ? $"Review concern round {concernRound.Used} of {concernRound.Maximum}."
                    : $"Blocking findings from review {concernRound.ReviewAttemptId} require another coding run.",
                $"review={concernRound.ReviewAttemptId};aspects={string.Join(',', concernRound.AspectIds)}")
            { ReviewFindingIds = concernRound.FindingIds };
        }

        if (pendingIntent is not null)
            return PendingIntentTriggerPolicy.Resolve(pendingIntent, ownerClientId);

        return new RunTriggerMetadata(
            priorRunCount == 0 ? RunTriggers.Initial : RunTriggers.DependencyRelease,
            $"runner {runnerId}",
            priorRunCount == 0
                ? "Remote runner claimed the initial task run."
                : "A dependency release made the task eligible for a remote run.",
            $"attempt={attemptId}");
    }

    private static Task<MoveJobOutcome> RequeueCodingPreparationFailureAsync(TaskInfo task,
        TaskTransitionService transitions, AttemptWriteReference? write, CancellationToken ct)
        => transitions.MoveAsync(task.Id, TaskStates.Ready, task.WatchPath, ct,
            cause: "remote-runner-repository-preparation-retry",
            authorityWrite: write,
            expectedSourceState: TaskStates.Progress,
            expectedSourceEnteredLaneAt: task.EnteredLaneAt,
            suppressProductExecution: true,
            transitionCause: LaneChangeCauses.ClaimEnvironmentRetry);

    /// <summary>
    /// AGT-5481: puts a card whose run only waited for a sign-in back at its old
    /// Ready position. A repeated release finishes a restore that was interrupted
    /// after the move.
    /// </summary>
    private static async Task<bool> ReturnWaitingCardAsync(TaskInfo task, RunLeaseReleaseRequest req,
        TaskScannerService scanner, TaskTransitionService transitions, AttemptWriteReference? write,
        ILogger logger, CancellationToken ct)
    {
        var folder = task.FolderPath;
        if (task.State == TaskStates.Progress)
        {
            var moved = await transitions.MoveAsync(task.Id, TaskStates.Ready, task.WatchPath, ct,
                cause: "remote-runner-sign-in-wait-expired",
                authorityWrite: write,
                expectedSourceState: TaskStates.Progress,
                expectedSourceEnteredLaneAt: task.EnteredLaneAt,
                suppressProductExecution: true,
                transitionCause: LaneChangeCauses.ClaimEnvironmentRetry,
                transitionDetail: req.Detail);
            if (moved.Status == MoveJobStatus.SourceStateMismatch) return true;
            if (moved.Status != MoveJobStatus.Success) return false;
            folder = moved.NewFolderPath ?? folder;
        }
        else if (task.State != TaskStates.Ready) return true;

        try
        {
            if (!ClaimReturnStore.Restore(folder, req.AttemptId!)) return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            logger.LogError(ex, "remote-runner-sign-in-wait-restore-failed task={TaskKey} attempt={AttemptId}",
                req.TaskKey, req.AttemptId);
            return false;
        }
        scanner.InvalidateCache();
        scanner.PublishCoreFromKnownFolder(folder);
        logger.LogInformation(
            "remote-runner-sign-in-wait-expired task={TaskKey} attempt={AttemptId} reason={Reason}",
            req.TaskKey, req.AttemptId, req.Detail);
        return true;
    }

    private static TaskInfo? FindTask(ITaskScanner scanner, string taskKey)
    {
        if (string.IsNullOrWhiteSpace(taskKey)) return null;
        // Several callers hold the claim gate, where a wait for the whole index
        // stops every other claim, move and continue (AGT-5691).
        if (scanner is TaskScannerService cards
            && cards.ReadKnownCard(taskKey) is { Fixture: false } card && card.State != TaskStates.Archive)
            return card;
        return scanner.ScanAllJobs().FirstOrDefault(t =>
            !t.Fixture
            && (string.Equals(t.TaskKey, taskKey, StringComparison.OrdinalIgnoreCase)
                || string.Equals(t.Id, taskKey, StringComparison.OrdinalIgnoreCase)
                || string.Equals(t.Key, taskKey, StringComparison.OrdinalIgnoreCase)));
    }

    private static bool RunnerMatches(HttpContext context, string runnerId, string? runnerName = null)
    {
        if (context.Items[AccessSecurityMiddleware.RunnerPrincipalItem] is not RunnerPrincipal principal) return true;
        return string.Equals(principal.RunnerId, runnerId, StringComparison.Ordinal)
               && (runnerName is null || string.Equals(principal.RunnerName, runnerName, StringComparison.OrdinalIgnoreCase));
    }

    private static string InitiatingPrincipal(string? ownerClientId)
        => string.IsNullOrWhiteSpace(ownerClientId) ? "automation:unknown" : ownerClientId;

    private static bool IsSha256(string? value)
        => value is { Length: 64 } && value.All(Uri.IsHexDigit);


}
