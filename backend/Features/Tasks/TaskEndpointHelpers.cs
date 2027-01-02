

namespace AgentStudio.Tasks;

/// <summary>
/// Internal helpers shared across the job endpoint groups: the
/// <see cref="MoveJobOutcome"/> to <see cref="IResult"/> translation and the
/// runtime overlay (CLI execution + auto-loop snapshot) applied to
/// <see cref="TaskInfo"/> and <see cref="TaskDetail"/> on read.
/// </summary>
internal static class TaskEndpointHelpers
{
    /// <summary>
    /// Phase 2b of the watchPath-encapsulation cleanup (ASS-1760): the external
    /// API addresses a project by a path-free handle — a short code / Kürzel
    /// (e.g. <c>ASS</c>), a stable <c>PROJ-NNN</c> id, or the display name used
    /// by project-scoped UI tabs — and the server resolves
    /// it to the project's storage watchPath here, so the filesystem layout never
    /// has to travel over the wire as a query parameter. The deprecated
    /// <paramref name="watchPath"/> query param is still honoured for legacy
    /// callers during the migration; when <paramref name="project"/> is set it
    /// wins. This legacy helper is retained for routes that have yet to
    /// migrate to the fail-closed selector contract.
    /// </summary>
    internal static string? ResolveWatchPath(
        AgentStudio.Registry.ProjectRegistry projects,
        string? project,
        string? watchPath)
    {
        if (string.IsNullOrWhiteSpace(project)) return watchPath;

        var record = FindProjectHandle(projects, project);

        return record is { StorageLocation: { Length: > 0 } storage } ? storage : watchPath;
    }

    private static ProjectRecord? FindProjectHandle(ProjectRegistry projects, string project)
    {
        var handle = project.Trim();
        return projects.FindByShortCode(handle) ?? projects.FindByIdOrDisplayName(handle);
    }

    internal sealed record ResolvedTaskProject(string Id, string Name, string WatchPath);
    internal readonly record struct TaskProjectSelection(ResolvedTaskProject? Project, IResult? Error);
    internal sealed record TaskProjectAddress(string Permission);

    internal static RouteHandlerBuilder WithTaskProjectAddress(this RouteHandlerBuilder route, string permission)
        => route.WithMetadata(new TaskProjectAddress(permission));

    internal static ResolvedTaskProject? AddressedTaskProject(HttpContext context)
        => context.Items[typeof(ResolvedTaskProject)] as ResolvedTaskProject;

    internal static TaskProjectSelection ResolveTaskProject(
        ProjectRegistry projects, TaskScannerService scanner, string? project, string? watchPath,
        bool allowLegacyProjectAlias = false)
    {
        if (project is null && watchPath is null) return default;

        var record = project is null ? null : FindProjectHandle(projects, project);
        if (record is null && (project is null || allowLegacyProjectAlias))
        {
            var path = project ?? watchPath;
            record = projects.List().FirstOrDefault(candidate =>
                WatchPathComparison.PathsEqual(candidate.StorageLocation, path));
        }

        ResolvedTaskProject? resolved = null;
        if (record is not null && !string.IsNullOrWhiteSpace(record.StorageLocation))
            resolved = new(record.Id, record.DisplayName, record.StorageLocation);
        // A recognized registry record is the only acceptable answer for its
        // handle: when it has no storage, fail instead of letting the legacy
        // alias pick a different project that shares the name or path.
        else if (record is null && (project is null || allowLegacyProjectAlias))
        {
            var legacy = scanner.GetWatchPaths().FirstOrDefault(entry =>
                WatchPathComparison.PathsEqual(entry.Path, project ?? watchPath)
                || (allowLegacyProjectAlias && string.Equals(entry.Name, project, StringComparison.OrdinalIgnoreCase)));
            if (legacy is not null)
            {
                var registered = projects.List().FirstOrDefault(candidate =>
                    WatchPathComparison.PathsEqual(candidate.StorageLocation, legacy.Path));
                resolved = new(registered?.Id ?? legacy.Name, registered?.DisplayName ?? legacy.Name, legacy.Path);
            }
        }

        if (resolved is null)
            return new(null, Results.NotFound(new { error = "project-not-found" }));
        if (watchPath is not null && !WatchPathComparison.PathsEqual(resolved.WatchPath, watchPath))
            return new(null, ProjectSelectorConflict());
        return new(resolved, null);
    }

    internal static IResult ProjectSelectorConflict()
        => Results.BadRequest(new { error = "project-selector-conflict" });

    /// <summary>
    /// Resolves a scanned task back to its immutable registry identity and its
    /// canonical watch-path entry. Display names are deliberately not used:
    /// they are mutable and are not unique, while storage location is the
    /// registry-backed identity bridge used by task scanning.
    /// </summary>
    internal static TaskProjectContext? ResolveProjectContext(
        AgentStudio.Registry.ProjectRegistry projects,
        TaskScannerService scanner,
        TaskInfo task)
    {
        var project = projects.FindByStorageLocation(task.WatchPath);
        if (project == null) return null;
        var entry = scanner.GetWatchPaths().FirstOrDefault(candidate =>
            SameWatchPath(candidate.Path, project.StorageLocation));
        return entry == null ? null : new TaskProjectContext(project, entry);
    }

    private static bool SameWatchPath(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right)) return false;
        try
        {
            return string.Equals(
                Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        }
        catch
        {
            return string.Equals(
                left.Replace('\\', '/').TrimEnd('/'),
                right.Replace('\\', '/').TrimEnd('/'),
                StringComparison.OrdinalIgnoreCase);
        }
    }

    internal sealed record TaskProjectContext(ProjectRecord Project, WatchPathEntry Entry);

    internal static IResult MoveResult(MoveJobOutcome outcome) => outcome.Status switch
    {
        MoveJobStatus.Success when outcome.Notice is { } notice => Results.Ok(new { message = notice }),
        MoveJobStatus.Success => Results.Ok(),
        MoveJobStatus.NotFound => Results.NotFound(),
        MoveJobStatus.TargetFolderExists => Results.Conflict(new { error = outcome.Message }),
        MoveJobStatus.MagazinePublicationRefused => Results.Conflict(new
        {
            error = outcome.Message,
            code = "magazine-publication-refused",
        }),
        MoveJobStatus.DesignDecisionRequired => Results.Conflict(new
        {
            error = outcome.Message,
            code = "design-decision-required",
            decision = outcome.DesignDecision,
        }),
        MoveJobStatus.IntegrationFailed when outcome.Message == "batch-gate-evidence-missing" =>
            Results.Conflict(new
            {
                error = "batch-gate-evidence-missing",
                code = "batch-gate-evidence-missing",
                hint = "The current delivery has no batch gate, integrated fallback, or published containment evidence. Verify its published branch and retry the move.",
            }),
        MoveJobStatus.IntegrationFailed when outcome.UncoveredPublication is { } uncovered => Results.Conflict(new
        {
            error = outcome.Message,
            code = "integration-dead-end",
            uncoveredPublication = uncovered,
        }),
        MoveJobStatus.IntegrationFailed when outcome.ContentReview is { } content => Results.Conflict(new
        {
            error = outcome.Message,
            code = "completion-content-gap",
            contentReview = content,
        }),
        MoveJobStatus.IntegrationFailed => Results.Conflict(new
        {
            error = outcome.Message,
            code = outcome.Message?.StartsWith("Completion refused:", StringComparison.Ordinal) == true
                ? "completion-content-gap"
                : outcome.Message?.StartsWith(
                    AcceptanceAttemptLineagePolicy.MissingRunAttemptRefusal, StringComparison.Ordinal) == true
                    ? "run-attempt-missing" : "integration-dead-end",
        }),
        MoveJobStatus.ActiveBatchMember when outcome.ActiveBatch is { } batch => Results.Json(
            AgentStudio.Gates.ActiveBatchMemberGuardPolicy.Body(batch),
            statusCode: StatusCodes.Status409Conflict),
        MoveJobStatus.PendingIntentSupersedeFailed => Results.Json(
            new
            {
                error = "pending-intent-supersede-failed",
                message = outcome.Message,
            },
            statusCode: StatusCodes.Status500InternalServerError),
        MoveJobStatus.ArchiveOverrideRefused => Results.Json(
            new { error = "archive-override-refused", message = outcome.Message },
            statusCode: StatusCodes.Status403Forbidden),
        MoveJobStatus.DirectoryLocked => Results.Json(
            new { error = outcome.Message ?? "Task folder is temporarily locked by another process. Retry after the active process releases its file handles." },
            statusCode: StatusCodes.Status423Locked),
        _ => Results.Json(new { error = outcome.Message ?? "Failed to move job" }, statusCode: StatusCodes.Status500InternalServerError)
    };

    internal static TaskInfo WithRuntime(ITokenPricing pricing, TaskInfo job, CliRouter router, TaskRunnerService runners)
        => WithRuntime(pricing, job, router, runners, tokensByJobId: null, verdictsByJobKey: null);

    internal static TaskInfo WithRuntime(ITokenPricing pricing,
        TaskInfo job,
        CliRouter router,
        TaskRunnerService runners,
        IReadOnlyDictionary<string, TaskTokenSummary>? tokensByJobId)
        => WithRuntime(pricing, job, router, runners, tokensByJobId, verdictsByJobKey: null, waitsOnByJobKey: null, transitiveWaitersByJobKey: null);

    internal static TaskInfo WithRuntime(ITokenPricing pricing,
        TaskInfo job,
        CliRouter router,
        TaskRunnerService runners,
        IReadOnlyDictionary<string, TaskTokenSummary>? tokensByJobId,
        IReadOnlyDictionary<string, string>? verdictsByJobKey)
        => WithRuntime(pricing, job, router, runners, tokensByJobId, verdictsByJobKey, waitsOnByJobKey: null, transitiveWaitersByJobKey: null);

    /// <summary>
    /// Overlay variant that also folds in per-job orchestrator token totals,
    /// the latest orchestrator-review verdict, and the AGT-2029 waits-on
    /// status. The caller is expected to have built the lookups once per
    /// request, so this stays O(1) per job — the perf contract locked by
    /// <c>JobsEndpointPerfTests.WithRuntime_Over200Jobs_FinishesWellUnderOneSecond</c>
    /// still holds.
    /// </summary>
    internal static TaskInfo WithRuntime(ITokenPricing pricing,
        TaskInfo job,
        CliRouter router,
        TaskRunnerService runners,
        IReadOnlyDictionary<string, TaskTokenSummary>? tokensByJobId,
        IReadOnlyDictionary<string, string>? verdictsByJobKey,
        IReadOnlyDictionary<string, WaitsOnStatus>? waitsOnByJobKey,
        IReadOnlyDictionary<string, TransitiveWaitersStatus>? transitiveWaitersByJobKey)
    {
        // Lane is the single source of truth for "is this card live". A job
        // outside 3-progress has finished or been moved on; surfacing a stale
        // (or even live) Execution snapshot here lets a "running" status leak
        // onto cards in 4-auto-review / 5-human-review / 6-completed, which
        // the per-card pill then renders as a misleading "Running" badge.
        // Clearing at the wire-overlay layer keeps Lane > Execution-Status
        // > Default as the deterministic precedence for every consumer.
        var exec = job.State == TaskStates.Progress
            ? router.Get(job.CliType).GetExecution(job.TaskKey)
            : null;
        // Look up auto-loop state by ProjectName (O(1) ConcurrentDictionary
        // hit) rather than by re-scanning all jobs from disk. Locked by
        // JobsEndpointPerfTests.WithRuntime_Over200Jobs_FinishesWellUnderOneSecond.
        var loop = runners.GetStuckLoopStateForJob(job.Id, job.ProjectName);
        // The summarizer is fire-and-forget after a job lands in 4-review.
        // We surface its in-progress state on the TaskInfo so the kanban
        // card can show "auto-reviewing" instead of looking idle while
        // the Haiku call is still working. Only return non-None states
        // so the field stays absent on cards where nothing is happening.
        var summary = runners.SummaryService.GetState(job.TaskKey);
        TaskTokenSummary? tokens = null;
        if (tokensByJobId != null && tokensByJobId.TryGetValue(job.TaskKey, out var t)
            && (t.TotalTokens > 0 || t.StatusCommandsByRun is { Count: > 0 }))
        {
            tokens = new RunModelPricing(pricing).Apply(t, exec?.Model ?? job.Model);
        }
        string? verdict = null;
        if (verdictsByJobKey != null && verdictsByJobKey.TryGetValue(job.TaskKey, out var v))
        {
            verdict = v;
        }
        // AGT-2029: fold in the pre-computed waits-on status (which dependsOn
        // targets are fulfilled / open, blocked, or on a cycle) so the kanban
        // card can render a state-aware, navigable dependency chip. Only cards
        // with dependsOn edges get an entry; the rest carry null.
        WaitsOnStatus? waitsOn = null;
        if (waitsOnByJobKey != null && waitsOnByJobKey.TryGetValue(job.TaskKey, out var w))
        {
            waitsOn = w;
        }
        TransitiveWaitersStatus? transitiveWaiters = null;
        if (transitiveWaitersByJobKey != null
            && transitiveWaitersByJobKey.TryGetValue(job.TaskKey, out var impact))
        {
            transitiveWaiters = impact;
        }
        // Reconcile a stale Warn-class outcome chip against the final verdict: an
        // accepted card must not surface a classifier-unknown/heuristic-done/
        // missing-terminal-sentinel chip that contradicts its accept (ASS-775).
        // The scanner already clears this when the accept note is in the log; this
        // covers 5-human-review accepts whose accept note never reached the log.
        var outcomeIssue = IsOutcomeIssueFromSupersededAttempt(job)
            || TaskOutcomeIssueReconciliation.ShouldSuppress(
                job.OutcomeIssue, verdictAccepted: string.Equals(verdict, "accept", StringComparison.Ordinal))
            ? null
            : job.OutcomeIssue;
        // ASS-1751: classify why a 3-progress card looks "untouched" — a live
        // run, a failed run waiting out the rapid-crash backoff, or an orphan
        // killed by a backend restart. Gated on the Progress lane (same O(1)
        // runner lookup as the auto-loop snapshot above) so the perf contract
        // holds; pure visibility, no behavior. Null on every other lane.
        // AGT-2703: the classification no longer reads the clock. The backoff
        // instant travels on the wire and the card decides whether it is still
        // holding, which is what lets an unchanged board answer 304.
        TaskRunActivity? runActivity = job.State == TaskStates.Progress
            ? TaskRunActivityClassifier.Classify(
                runners.GetRunActivityForJob(job.Id, job.ProjectName),
                exec,
                outcomeIssue)
            : null;
        // AGT-2003: project the active run-lease owner onto the card while the
        // task is in-progress. Same Progress-lane gate + O(1) in-memory peek as
        // RunActivity above, so the JobsEndpointPerfTests contract still holds. A
        // remote runner acquires this lease; a plain local in-process run holds
        // none, so this stays null and the card shows the quiet local presentation.
        TaskRunnerInfo? runner = job.State == TaskStates.Progress
            ? runners.ResolveRunnerBadge(job)
            : null;
        // AGT-2069: spawn-visibility + spawn-contract projection for planning
        // tasks. Gated strictly on planning mode (rare) so the two small sidecar
        // reads never touch the coding-card common case and the
        // JobsEndpointPerfTests contract holds. Null on every non-planning card.
        var planningSpawn = BuildPlanningSpawnSummary(job);
        var conceptDossier = BuildConceptDossierSummary(job);
        // AGT-2818: name the queued-but-unpickable state on a pickup-lane card.
        // Gated on the pickup lane, and both runtime lookups are the same O(1)
        // in-memory reads the Progress-lane overlays above already perform, so
        // the JobsEndpointPerfTests contract holds.
        var pickupHold = PickupHoldPolicy.IsPickupLane(job.State)
            ? PickupHoldPolicy.Evaluate(new PickupHoldFacts(
                Task: job,
                WaitsOn: waitsOn,
                IntakeEnabled: runners.IsIntakeEnabled(job.ProjectName),
                CrashBackoffUntilUtc: runners.GetRunActivityForJob(job.Id, job.ProjectName).BackoffUntil,
                Rejection: job.RemoteDispatchRejection,
                NowUtc: DateTime.UtcNow,
                ExecutionLocation: runners.ResolvePlacement(job.ProjectName),
                AllowsLocalCoding: runners.AllowsLocalCoding,
                SuggestedRemoteRunnerId: runners.SuggestedRemoteRunnerId,
                DenyAllLocalRuns: runners.DenyAllLocalRuns,
                GoalPickup: runners.GoalPickup(job),
                RunnerBinding: runners.RunnerBinding(job.ProjectName)))
            : null;
        var dispatch = runners.DispatchPresentation(job);
        if (pickupHold is null && dispatch is { Admit: false })
            pickupHold = new PickupHoldStatus { Mechanism = "dispatch-plan",
                Reason = $"{dispatch.Reason}: waits for {dispatch.WaitsFor}"
                    + (dispatch.ExpiresAt is { } expiry ? $" until {expiry:u}." : "."),
                SinceUtc = job.EnteredLaneAt, ExpiresAtUtc = dispatch.ExpiresAt?.UtcDateTime };
        return job with
        {
            Execution = exec,
            // A local run tracks its fallback in ProjectRunner's in-memory
            // active-run table; a remote-claimed or review-claimed run has no
            // such instance, so it falls back to the durable
            // quota-fallback.json marker TaskScannerService already projected
            // onto `job` (AGT-2751). The in-memory value wins when both exist
            // since it is live for the exact run in progress.
            QuotaFallback = job.State == TaskStates.Progress
                ? runners.GetQuotaFallbackForJob(job.Id, job.ProjectName) ?? job.QuotaFallback
                : null,
            OutcomeIssue = outcomeIssue,
            RunActivity = runActivity,
            Runner = runner,
            ExecutionLocation = runners.ResolveExecutionLocation(job, exec, runActivity),
            AutoLoop = loop == null ? null : new AutoLoopSnapshot
            {
                Iteration = loop.IterationCount,
                MaxIterations = runners.StuckLoopBudget.MaxIterations,
                TokensUsed = loop.CumulativeOrchestratorTokens,
                MaxTokens = runners.StuckLoopBudget.MaxOrchestratorTokens,
                StartedAt = loop.FirstAt,
                LastAt = loop.LastAt,
                LastQuestion = loop.LastQuestion,
                LastReply = loop.LastReply,
                LastError = loop.LastError
            },
            SummaryState = summary != null && summary.Status != TaskSummaryStatus.None ? summary : null,
            TokenSummary = tokens,
            OrchestratorVerdict = verdict,
            WaitsOn = waitsOn,
            BlockedBy = DecisionBlockProjection.BlockedBy(waitsOn),
            PickupHold = pickupHold,
            DispatchPlanPosition = dispatch?.Position,
            TransitiveWaiters = transitiveWaiters,
            PlanningSpawn = planningSpawn,
            ConceptDossier = conceptDossier
        };
    }

    /// <summary>
    /// AGT-2069 — build the read-time spawn-visibility + spawn-contract summary
    /// for a planning task from its two app-owned sidecars: the AGT-2028 spawn
    /// ledger (<c>.metadata/spawned-tasks.jsonl</c>) and the no-follow-up
    /// declaration (<c>.metadata/planning-closure.json</c>). Returns null for any
    /// non-planning task so the field stays absent on the coding-card common
    /// case; the two reads only ever run for the rare planning card, keeping the
    /// per-job overlay O(1) for the board.
    /// </summary>
    internal static PlanningSpawnSummary? BuildPlanningSpawnSummary(TaskInfo job)
    {
        if (!PlanningCompletionGate.Applies(job.Mode)) return null;
        if (string.IsNullOrWhiteSpace(job.FolderPath)) return new PlanningSpawnSummary();

        var spawned = SpawnedTaskLedger.Read(job.FolderPath)
            .Select(r => new PlanningSpawnRef
            {
                TargetKey = r.TargetKey,
                TargetJobId = r.TargetJobId,
                TargetProject = r.TargetProject,
                Reason = r.Reason,
                At = r.At,
            })
            .ToList();

        var closure = PlanningClosureStore.Read(job.FolderPath);
        return new PlanningSpawnSummary
        {
            Spawned = spawned,
            NoFollowUpDeclared = closure?.NoFollowUpDeclared ?? false,
            NoFollowUpReason = closure?.Reason,
            DeclaredAt = closure?.DeclaredAt,
        };
    }

    /// <summary>
    /// The primary task Dossier is the same membership used by the board and
    /// Dossier card list. Legacy result paths are migrated by catalogue backfill.
    /// </summary>
    internal static ConceptDossierSummary? BuildConceptDossierSummary(TaskInfo job)
    {
        if (!TaskModes.IsConcept(job.Mode)) return null;
        var legacy = string.IsNullOrWhiteSpace(job.FolderPath)
            ? new ConceptDossierSummary()
            : ConceptDossierContract.Read(job.FolderPath);
        return legacy with
        {
            RepoRelativePath = job.Dossier?.Path,
            ReferenceSource = job.Dossier is null ? null : "task.json.dossier",
            NoDossierNeeded = job.Dossier is null && legacy.NoDossierNeeded,
            NoDossierReason = job.Dossier is null ? legacy.NoDossierReason : null,
            AttachedPage = job.Dossier is null ? legacy.AttachedPage : null,
        };
    }

    /// <summary>
    /// AGT-2046: folds the batched board merge signal onto each job. List and
    /// detail routes read <see cref="TaskListGitProjectionCache"/>. The fold stays an O(1)
    /// dictionary hit per job. Jobs without a committed or merged anchor are
    /// passed through untouched.
    /// </summary>
    internal static IEnumerable<TaskInfo> WithMergeSignal(
        this IEnumerable<TaskInfo> jobs,
        IReadOnlyDictionary<string, TaskMergeSignal> mergeByJobKey)
        => jobs.Select(job =>
            mergeByJobKey.TryGetValue(job.TaskKey, out var signal)
                ? job with { MergeSignal = signal }
                : job);

    /// <summary>
    /// Folds the newest-attempt live pipeline projection onto board/detail
    /// tasks. The lookup is built once per request; this method is an O(1)
    /// dictionary read per task.
    /// </summary>
    internal static IEnumerable<TaskInfo> WithLiveStatus(
        this IEnumerable<TaskInfo> jobs,
        IReadOnlyDictionary<string, TaskLiveStatus> liveByJobKey)
        => jobs.Select(job =>
            liveByJobKey.TryGetValue(job.TaskKey, out var status)
                ? job with { LiveStatus = status }
                : job);

    /// <summary>
    /// AGT-2202: folds the batched per-task integration verdict onto each accepted
    /// card. List routes use the cache-only task-list Git projection, so this is
    /// an O(1) dictionary hit per job with no request-thread Git work. Jobs without
    /// a verdict because they are outside an accepted lane pass through untouched.
    /// </summary>
    internal static IEnumerable<TaskInfo> WithIntegrationStatus(
        this IEnumerable<TaskInfo> jobs,
        IReadOnlyDictionary<string, TaskIntegrationStatus> integrationByJobKey)
        => jobs.Select(job =>
            integrationByJobKey.TryGetValue(job.TaskKey, out var status)
                ? job with { Integration = status }
                : job);

    /// <summary>
    /// AGT-3810: a delivered card of a project without a server checkout has no
    /// Git projection. It keeps the integration failure its last merge attempt
    /// recorded, so the card can offer that failure's remedy. A card that
    /// already carries a verdict passes through untouched.
    /// </summary>
    internal static IEnumerable<TaskInfo> WithRecordedIntegrationFailure(
        this IEnumerable<TaskInfo> jobs,
        TaskIntegrationStatusService integration)
    {
        var list = jobs as IReadOnlyList<TaskInfo> ?? jobs.ToList();
        var recorded = integration.BuildRecordedFailuresWithoutCheckout(list.Where(job => job.Integration is null));
        return recorded.Count == 0 ? list : list.WithIntegrationStatus(recorded);
    }

    /// <summary>
    /// AGT-3621: a card whose delivery contract expects no repository change is
    /// <c>not-applicable</c> without any Git fact. While the Git projection is
    /// still warming for a new card, the detail read says so instead of leaving
    /// the field empty, which held Human Review Accept as "Await integration".
    /// </summary>
    internal static TaskInfo WithContractIntegration(TaskInfo job, string? integrationBranch)
        => job.Integration is not null || AcceptanceIntegrationPolicy.IsIntegrationRequired(job)
            ? job
            : job with
            {
                Integration = new TaskIntegrationStatus
                {
                    Status = IntegrationStatuses.NotApplicable,
                    IntegrationBranch = integrationBranch,
                    Detail = "The delivery contract expects no repository change.",
                },
            };

    /// <summary>
    /// PUB-1: folds the batched per-task publish signal onto each accepted card.
    /// List routes use the cache-only task-list Git projection, so this stays an
    /// O(1) dictionary hit per job. Jobs without a signal because they are not
    /// accepted or touch no derived target pass through untouched.
    /// </summary>
    internal static IEnumerable<TaskInfo> WithPublishSignal(
        this IEnumerable<TaskInfo> jobs,
        IReadOnlyDictionary<string, TaskPublishSignal> publishByJobKey)
        => jobs.Select(job =>
            publishByJobKey.TryGetValue(job.TaskKey, out var signal)
                ? job with { PublishSignal = signal }
                : job);

    /// <summary>
    /// AGT-2029 — builds a per-TaskKey lookup of waits-on status for the jobs
    /// that actually carry dependsOn edges. Resolution is <b>archive-inclusive</b>
    /// (a dependency is fulfilled when its target reaches 6-completed OR
    /// 7-archive, and the board snapshot omits archive), so the key index is
    /// read from the archive-inclusive resident core reference index.
    /// Cards without dependencies are skipped, keeping the common case free.
    /// Target publications reach this graph before a background board rescan.
    /// </summary>
    /// <summary>
    /// The registered client a board read is made for, or null for an
    /// anonymous or unregistered caller (which keeps the global
    /// read-after-write target).
    /// </summary>
    internal static string? BoardReadClientId(HttpContext context)
        => context.Items.TryGetValue("ClientId", out var clientId) ? clientId as string : null;

    internal static DependencyGraphLookups BuildDependencyGraphLookups(
        IEnumerable<TaskInfo> jobs,
        TaskScannerService scanner,
        IEnumerable<TaskInfo>? eligibleWaiters = null,
        AttemptAuthorityService? attemptAuthority = null,
        TaskListGitProjectionCache? gitProjection = null,
        ProjectSettingsService? projectSettings = null)
    {
        var snapshot = jobs as IReadOnlyCollection<TaskInfo> ?? jobs.ToList();
        var withDeps = snapshot.Where(j => j.References?.DependsOn.Count > 0).ToList();
        var holdingCards = snapshot.Where(j => j.State is TaskStates.HumanReview or TaskStates.Escalated or TaskStates.CodeNotComplete
            || j.ParkedBlocker is not null && !WaitsOnEvaluator.IsFulfilledState(j.State)).ToList();
        if (withDeps.Count == 0 && holdingCards.Count == 0) return new();

        // Dependency targets come from the read-after-write core graph. A
        // target publish must be visible even while the board scan is pending.
        var index = scanner.GetCoreReferenceIndex();
        var integration = gitProjection?.ReadDependencyIntegration(index.DependencyTargets(withDeps));
        var eligibleKeys = (eligibleWaiters ?? snapshot)
            .Where(j => !string.IsNullOrWhiteSpace(j.Key))
            .Select(j => j.Key!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var reviewActivity = attemptAuthority?.ReadBoardReviewActivity();
        var waitsOn = new Dictionary<string, WaitsOnStatus>(StringComparer.Ordinal);
        foreach (var job in withDeps)
        {
            var status = index.EvaluateWaitsOn(job, integration,
                projectSettings?.Get(job.ProjectName).IntegrationBranch);
            if (reviewActivity is not null)
            {
                status = status with
                {
                    Items = status.Items.Select(item =>
                    {
                        if (!item.Resolved) return item;
                        var active = reviewActivity.TryGetValue(item.Key, out var review)
                            && (review.State == AttemptLifecycleState.Pending
                                || review.State == AttemptLifecycleState.Leased
                                   && review.LeaseExpiresAt > DateTime.UtcNow);
                        return item with { TargetHasActiveReviewAttempt = active };
                    }).ToList(),
                };
            }
            waitsOn[job.TaskKey] = status;
        }
        var transitiveWaiters = new Dictionary<string, TransitiveWaitersStatus>(StringComparer.Ordinal);
        foreach (var job in holdingCards)
        {
            var impact = index.FindTransitiveWaiters(job.Key, eligibleKeys);
            if (impact.Count > 0) transitiveWaiters[job.TaskKey] = impact;
        }
        return new(waitsOn, transitiveWaiters);
    }

    internal sealed record DependencyGraphLookups(
        IReadOnlyDictionary<string, WaitsOnStatus> WaitsOn,
        IReadOnlyDictionary<string, TransitiveWaitersStatus> TransitiveWaiters)
    {
        public DependencyGraphLookups() : this(
            new Dictionary<string, WaitsOnStatus>(StringComparer.Ordinal),
            new Dictionary<string, TransitiveWaitersStatus>(StringComparer.Ordinal)) { }
    }

    /// <summary>
    /// Builds a per-TaskKey lookup of the latest orchestrator-review
    /// verdict, sourced from <see cref="ReviewDecisionLog"/>. One JSONL
    /// read per (workspace, project) pair so the per-job overlay stays
    /// O(1). Maps <see cref="ReviewDecisionKind"/> to the wire enum
    /// (<c>reissue</c> / <c>escalate</c> / <c>accept</c>); skipped
    /// records do not surface a verdict.
    /// </summary>
    internal static Dictionary<string, string> BuildOrchestratorVerdictLookup(
        IEnumerable<TaskInfo> jobs,
        IConfiguration configuration)
    {
        var verdicts = new Dictionary<string, string>(StringComparer.Ordinal);
        var workspace = configuration["TaskRepository"];
        if (string.IsNullOrWhiteSpace(workspace)) return verdicts;

        // Resolve each (workspace, project) journal index at most once per
        // request. ReviewDecisionLog validates a tiny fingerprint and parses
        // only appended bytes, so a board poll never rehydrates the full JSONL.
        var byProject = new Dictionary<string, IReadOnlyDictionary<string, ReviewDecisionRecord>>(StringComparer.OrdinalIgnoreCase);
        foreach (var job in jobs)
        {
            if (string.IsNullOrWhiteSpace(job.ProjectName)) continue;
            if (!byProject.TryGetValue(job.ProjectName, out var latestByJob))
            {
                try { latestByJob = ReviewDecisionLog.ReadLatestByJob(workspace!, job.ProjectName); }
                catch { latestByJob = new Dictionary<string, ReviewDecisionRecord>(StringComparer.Ordinal); }
                byProject[job.ProjectName] = latestByJob;
            }
            if (!latestByJob.TryGetValue(job.Id, out var latest)) continue;
            var attemptEpoch = CurrentAttemptEpoch(job);
            if (attemptEpoch.HasValue && latest.CreatedAt < attemptEpoch.Value) continue;
            var verdict = latest.Kind switch
            {
                ReviewDecisionKind.Reissue      => "reissue",
                ReviewDecisionKind.Escalate     => "escalate",
                ReviewDecisionKind.AcceptAsDone => "accept",
                _                                => (string?)null
            };
            if (verdict != null) verdicts[job.TaskKey] = verdict;
        }
        return verdicts;
    }

    /// <summary>
    /// The latest transition into Progress is the claim boundary for the
    /// currently visible attempt. A decision older than that boundary belongs
    /// to the superseded attempt and must not drive card badges or banners.
    /// Legacy tasks without transition provenance retain the old projection.
    /// </summary>
    private static DateTime? CurrentAttemptEpoch(TaskInfo job)
    {
        var transitions = job.Provenance?.Transitions;
        if (transitions is not { Count: > 0 }) return null;
        for (var i = transitions.Count - 1; i >= 0; i--)
        {
            if (string.Equals(transitions[i].Lane, TaskStates.Progress, StringComparison.Ordinal))
                return transitions[i].AtUtc;
        }
        return null;
    }

    /// <summary>
    /// Runner outcome issues are derived from the output log and may survive a
    /// lane-only requeue. Once a newer Progress claim exists, an issue last
    /// observed before that boundary belongs to the superseded attempt and
    /// must not drive the current card's Blocked banner.
    /// </summary>
    internal static bool IsOutcomeIssueFromSupersededAttempt(TaskInfo job)
    {
        var issueAt = job.OutcomeIssue?.LastSeenAt;
        var attemptEpoch = CurrentAttemptEpoch(job);
        return issueAt.HasValue
            && attemptEpoch.HasValue
            && issueAt.Value < attemptEpoch.Value;
    }

    /// <summary>
    /// Builds the per-project → per-job token lookup used by
    /// <c>WithRuntime</c> in the listing endpoints. Reads each unique
    /// hybrid project projection at most once.
    /// </summary>
    internal static Dictionary<string, TaskTokenSummary> BuildTokenLookup(
        IEnumerable<TaskInfo> jobs,
        ITokenAggregator tokens)
    {
        // Read each project projection at most once. Keyed by TaskKey
        // (watchPath::jobId) so jobs that share an id across watched
        // workspaces stay distinct.
        var byProject = new Dictionary<string, Dictionary<string, TaskTokenSummary>>(StringComparer.OrdinalIgnoreCase);
        var merged = new Dictionary<string, TaskTokenSummary>(StringComparer.Ordinal);
        foreach (var job in jobs)
        {
            if (string.IsNullOrWhiteSpace(job.WatchPath)) continue;
            var projectKey = string.IsNullOrWhiteSpace(job.ProjectName)
                ? job.WatchPath
                : $"{job.ProjectName}\n{job.WatchPath}";
            if (!byProject.TryGetValue(projectKey, out var perJob))
            {
                perJob = tokens.WorkspacePerJob(job.ProjectName, job.WatchPath);
                byProject[projectKey] = perJob;
            }
            if (perJob.TryGetValue(job.Id, out var t))
            {
                merged[job.TaskKey] = t;
            }
        }
        return merged;
    }

    internal static TaskDetail WithRuntime(ITokenPricing pricing, TaskDetail detail, CliRouter router, TaskRunnerService runners)
        => detail with { Info = WithRuntime(pricing, detail.Info, router, runners) };

    internal static TaskDetail WithRuntime(ITokenPricing pricing,
        TaskDetail detail,
        CliRouter router,
        TaskRunnerService runners,
        IReadOnlyDictionary<string, TaskTokenSummary>? tokensByJobId)
        => detail with { Info = WithRuntime(pricing, detail.Info, router, runners, tokensByJobId) };

    internal static TaskDetail WithRuntime(ITokenPricing pricing,
        TaskDetail detail,
        CliRouter router,
        TaskRunnerService runners,
        IReadOnlyDictionary<string, TaskTokenSummary>? tokensByJobId,
        IReadOnlyDictionary<string, string>? verdictsByJobKey)
        => detail with { Info = WithRuntime(pricing, detail.Info, router, runners, tokensByJobId, verdictsByJobKey, waitsOnByJobKey: null, transitiveWaitersByJobKey: null) };

    internal static TaskDetail WithRuntime(ITokenPricing pricing,
        TaskDetail detail,
        CliRouter router,
        TaskRunnerService runners,
        IReadOnlyDictionary<string, TaskTokenSummary>? tokensByJobId,
        IReadOnlyDictionary<string, string>? verdictsByJobKey,
        IReadOnlyDictionary<string, WaitsOnStatus>? waitsOnByJobKey,
        IReadOnlyDictionary<string, TransitiveWaitersStatus>? transitiveWaitersByJobKey)
    {
        using var trace = TaskSwitchTrace.Span("runtime");
        return detail with { Info = WithRuntime(pricing, detail.Info, router, runners, tokensByJobId, verdictsByJobKey, waitsOnByJobKey, transitiveWaitersByJobKey) };
    }
}
