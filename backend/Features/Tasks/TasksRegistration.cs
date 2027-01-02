namespace AgentStudio.Tasks;

internal static class TasksRegistration
{
    internal static void AddTasks(
        this IServiceCollection registrations,
        IConfiguration hostConfiguration,
        bool publicDemoExecutionProfile,
        StartupServiceRegistrationOrder registrationOrder)
    {
        registrations.AddSingleton<TaskDetailLatencyMetrics>();
        registrations.AddSingleton<TaskScannerService>();
        registrations.AddSingleton<CliOutputLogMaintenanceService>();
        registrations.AddSingleton<TaskKeyResolver>();
        registrations.AddSingleton<ScreenshotIndexService>();
        registrations.AddSingleton<PicturePairService>();
        registrations.AddSingleton<CardPicturesReader>();
        // F21: TaskStateMachine, TaskMutationService, and TaskAccessService share
        // the per-project lane mutex. See docs/system/architecture/runner-lanes/progress-lane-writers.md.
        registrations.AddSingleton<LaneMutexRegistry>();
        // SignalR fanout for fine-grained job mutation events (jobCreated /
        // jobUpdated / jobMoved / jobDeleted / jobsReordered). The mutation
        // services take the notifier as a constructor dependency.
        registrations.AddSingleton<TaskChangeNotifier>();
        registrations.AddSingleton<TaskStateMachine>();
        registrations.AddSingleton<TaskMutationService>();
        registrations.AddSingleton<ITaskHistoryGitRunner, ProcessTaskHistoryGitRunner>();
        registrations.AddSingleton<TaskFileHistoryService>();
        registrations.AddSingleton<ResultVersionStore>();
        registrations.AddSingleton<LegacyResultHistoryBackfill>();
        registrations.AddSingleton<ResultHistoryQueryService>();
        // Consolidation/merge API + completed-lane audit (Part 1+2 of the
        // api-consolidationmerge-api task). All mutations route through
        // MergeService / CompletedLaneAuditService; the audit log lives at
        // <TaskRepository>/.audit/merges.jsonl. AuditRunStore is in-memory so
        // in-flight audit runs are lost on restart (the persistent trail is the
        // per-card quality_loop_reopened events in each timeline.jsonl).
        registrations.AddSingleton<MergeAuditLog>();
        registrations.AddSingleton<MergeCandidateFinder>();
        registrations.AddSingleton<MergeService>();
        registrations.AddSingleton<AcceptanceEvidenceDetector>();
        registrations.AddSingleton<AuditRunStore>();
        registrations.AddSingleton<CompletedLaneAuditService>();
        registrations.AddSingleton<DeliveryClaimSweep>();
        registrations.AddSingleton<FixtureMigrationService>();
        registrations.AddSingleton<TaskSessionLog>();
        registrations.AddSingleton<TimelineLog>();

        // T2b (ASS-1740): the single per-task read layer. Loads all raw sources
        // (detail, session-events, cli-output, timeline ledger) once and projects the
        // run timeline + meshed ledger so the /runs and /timeline views stop
        // re-parsing the same files independently.
        registrations.AddSingleton<TaskReader>();
        registrations.AddSingleton<CardDeliveryReader>();
        registrations.AddSingleton<CardConnectionsReader>();
        registrations.AddSingleton<CardFiguresReader>();
        registrations.AddSingleton<CardConditionStore>();
        registrations.AddSingleton<CardTeamReader>();
        registrations.AddSingleton<TaskProvenanceService>();
        // AGT-5318: provenance and branch reclaim of a lane move run after the
        // answer, from durable files, in move order.
        registrations.AddSingleton<TaskMoveFollowUpQueue>();
        registrations.AddSingleton<TaskMoveFollowUpHandler>();
        registrationOrder.Add(495, () => registrations.AddHostedService<TaskMoveFollowUpWorker>());
        registrations.AddSingleton<BoardMergeStatusService>();
        registrations.AddSingleton<TaskIntegrationStatusService>();
        registrations.AddSingleton<TaskIntegrationRecoveryService>();
        registrations.AddSingleton<SupersededCommitSweep>();
        registrations.AddSingleton<RemoteTokenReceiptService>();
        registrations.AddSingleton<RemoteCompletionAttributionSweep>();
        registrations.AddSingleton<TaskListGitProjectionCache>();
        registrations.AddSingleton<TaskTransitionService>();
        // AGT-3564: Human Review acceptance readiness (a dry run of the completion checks).
        registrations.AddSingleton<AcceptanceReadinessService>();
        registrations.AddSingleton<DecisionCardService>();
        registrations.AddSingleton<AgentStudio.DecisionRecords.StudioVersionCapture>();
        registrations.AddSingleton<AgentStudio.DecisionRecords.StudioDecisionStore>();
        registrations.AddSingleton<AgentStudio.DecisionRecords.StudioDesignReferrals>();
        registrations.AddSingleton<AgentStudio.DecisionRecords.StudioVersionReader>();
        registrations.AddSingleton<AgentStudio.DecisionRecords.StudioDecisionCostService>();

        // Decision cards, apply step and creation paths (Dossier decision-cards D3=C, D5=A).
        registrations.AddSingleton<DecisionApplyService>();
        registrations.AddSingleton<DecisionCardRequests>();
        registrations.AddSingleton<DecisionReminderSweep>();
        registrationOrder.Add(450, () => registrations.AddHostedService<DecisionReminderSweepHostedService>());
        registrationOrder.Add(455, () => registrations.AddHostedService<AgentStudio.DecisionRecords.StudioVersionFacts>());
        registrations.AddSingleton<DeliveryChainReconciler>();
        registrationOrder.Add(470, () => registrations.AddHostedService(sp => sp.GetRequiredService<DeliveryChainReconciler>()));
        registrations.AddSingleton<IBatchMoveItemExecutor, BatchMoveItemExecutor>();
        registrations.AddSingleton<BatchMoveJobCoordinator>();
        if (!publicDemoExecutionProfile)
            registrationOrder.Add(480, () => registrations.AddHostedService(sp => sp.GetRequiredService<BatchMoveJobCoordinator>()));
        // Out-of-band task completion (docs/concepts/out-of-band-task-completion.md §3):
        // reconciles a task finished outside the runner in one atomic call.
        registrations.AddSingleton<ExternalCompletionService>();
        registrations.AddSingleton<TaskWatcherService>();
        // Cycle 1: in-memory snapshot of all jobs across watch paths. Reads from
        // TaskScannerService.ScanAllJobsRaw on miss, invalidated by TaskWatcherService
        // events and by mutation services. Host startup binds it to
        // TaskScannerService through SetIndexCache for existing ScanAllJobs callers.
        registrations.AddSingleton<TaskIndexCache>();
        registrationOrder.Add(490, () => registrations.AddHostedService<TaskIndexCacheDiagnosticsService>());

        // Board card enrichment shared by the board routes and the persisted board
        // (Git facts S5): the persister writes the slim cards of each published
        // generation to board-summaries.db, and a cold board read answers from them
        // marked restored instead of waiting for the first workspace scan.
        registrations.AddSingleton<BoardCardProjector>();
        registrations.AddSingleton<BoardSummaryStore>();
        registrations.AddSingleton<RestoredBoard>();
        registrations.AddSingleton<BoardSummaryPersister>();
        registrationOrder.Add(520, () => registrations.AddHostedService(provider => provider.GetRequiredService<BoardSummaryPersister>()));
        // Board read model on the Task Server (pipeline delivery target M1 and M2,
        // decision D7 A-B). Board:Source selects workspace, task-server-shadow or
        // task-server; the worker mirrors the task index and compares off the request path.
        registrations.AddSingleton<BoardSourceSettings>();
        registrations.AddSingleton<BoardShadowLedger>();
        registrations.AddSingleton<TaskServerBoardClient>();
        registrations.AddSingleton<TaskServerBoardReader>();
        registrations.AddSingleton<TaskServerBoardSource>();
        registrations.AddSingleton<BoardShadowWorker>();
        registrationOrder.Add(530, () => registrations.AddHostedService(provider => provider.GetRequiredService<BoardShadowWorker>()));
        registrationOrder.Add(540, () => TaskServerBoardClient.AddTaskServerBoardClient(registrations, hostConfiguration));
        // Task-folder artefacts in the Task Server (AGT-3320, migration M3 and M6,
        // decision D9 A). TaskArtifacts:Source selects workspace, task-server-shadow
        // or task-server: the mirror copies task files off the request path, release
        // card attribution reads the Task Server, and in task-server mode the
        // workspace repository is the Task Server's export, never committed here.
        registrations.AddSingleton<TaskArtifactsSourceSettings>();
        registrations.AddSingleton<TaskFileMirrorWorker>();
        registrationOrder.Add(550, () => registrations.AddHostedService(provider => provider.GetRequiredService<TaskFileMirrorWorker>()));
        registrations.AddSingleton<JobStatsMetadataCache>();
        // AGT-2703: conditional board reads. TaskSidecarGeneration counts the watcher
        // events the task index deliberately drops, and BoardReadSignatureSource folds
        // it together with the other board inputs into the ETag the two board reads
        // answer If-None-Match with. The watcher binding lives further down, next to
        // the other watcher wiring.
        registrations.AddSingleton<TaskSidecarGeneration>();
        registrations.AddSingleton<BoardReadSignatureSource>();
        registrations.AddSingleton<BoardReadConcurrencyGate>();
        registrations.AddSingleton<TitleGenerationService>();

        // AGT-4660: receipts of remote coding attempts that ended without a completion.
        if (!publicDemoExecutionProfile)
            registrationOrder.Add(670, () => registrations.AddHostedService<RemoteAttemptReceiptSweep>());
        registrations.AddSingleton<ITaskCoreRuntime, TaskCoreRuntime>();
        registrations.AddSingleton<TaskLiveStatusProjection>();

        // AGT-4727: the brief check on every entry into Ready. The entry hook writes a
        // pending record only while the worker runs; BriefCheck:Enabled=false turns
        // the check off on this host.
        registrations.AddSingleton<BriefCheckEntry>();
        registrations.AddSingleton<BriefCheckRunner>();
        registrations.AddSingleton<CardStewardCheck>();
        registrations.AddSingleton<BriefCheckService>();
        registrationOrder.Add(910, () => registrations.AddSingleton<IAiOperatorEffect, BriefCheckRoutingEffect>());
        if (!publicDemoExecutionProfile)
            registrationOrder.Add(920, () => registrations.AddHostedService(sp => sp.GetRequiredService<BriefCheckService>()));
        registrations.AddSingleton<ShortBriefRequests>();
        if (!publicDemoExecutionProfile)
            registrationOrder.Add(925, () => registrations.AddHostedService<CardShortVersionWorker>());
        registrations.AddSingleton<AcceptedIntegrationInventorySweep>();
        registrations.AddSingleton<HistoricalIntegrationVerificationSweep>();
        registrations.AddSingleton<IntegrationGenerationReconcileSweep>();
        registrations.AddSingleton<AcceptanceVerdictRunner>();
        registrations.AddSingleton(sp => new AcceptanceTeamDecisions(
            sp.GetRequiredService<TaskScannerService>(), sp.GetRequiredService<TaskIntegrationStatusService>(),
            sp.GetRequiredService<TaskTransitionService>(), sp.GetRequiredService<AcceptanceReadinessService>(),
            sp.GetRequiredService<AgentStudio.Runner.TaskRunnerService>(), sp.GetRequiredService<AgentStudio.Registry.ProjectRegistry>(),
            sp.GetRequiredService<AgentStudio.TeamMembers.TeamDefinitionReader>(),
            sp.GetRequiredService<AgentStudio.TeamMembers.TeamMemberActivationStore>(),
            sp.GetRequiredService<AgentStudio.DecisionRecords.StudioDecisionStore>(),
            sp.GetRequiredService<AgentStudio.TeamMembers.TeamDecisionCoordinator>(),
            sp.GetRequiredService<AcceptanceVerdictRunner>(), sp.GetService<AttemptAuthorityService>(),
            sp.GetRequiredService<AgentStudio.Security.AccessSecurityStore>(), sp.GetRequiredService<TimelineLog>(),
            sp.GetRequiredService<CardConditionStore>(), sp.GetRequiredService<PipelineExecutionLog>(), sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<AcceptanceTeamDecisions>>()));
        registrations.AddSingleton<AcceptanceRailHostedService>();
        if (!publicDemoExecutionProfile)
            registrationOrder.Add(1120, () => registrations.AddHostedService(sp => sp.GetRequiredService<AcceptanceRailHostedService>()));
        if (!publicDemoExecutionProfile)
            registrationOrder.Add(1130, () => registrations.AddHostedService<AcceptanceCandidateObserver>());

        // AGT-3011: the fix-round, gate-triage and salvage sweeps that used to run from
        // an operator shell loop. One supervised tick, the shared per-card round
        // budget, per-project pause in project settings, projection next to pipeline
        // health. The failure-continuation service is shared with the failure panel.
        registrations.AddSingleton<TaskFailureContinuationService>();
        registrationOrder.Add(1360, () => registrations.AddSingleton<IOperatorDecisionFactSource, ArchiveRequestFactSource>());
        registrations.AddSingleton<AcceptanceDispositionAdapter>();

        // AGT-2492 Wiedervorlage sweep. Parked cards carry a machine-readable blocker;
        // this re-checks those conditions so a card whose infrastructure precondition
        // was cleared is reported instead of sitting unnoticed (AGT-2220 lost four days
        // exactly that way). The AI Operator decides a bounded watchdog recall.
        registrations.AddSingleton<IParkedBlockerProbe>(sp =>
            new ParkedBlockerProbe(sp.GetService<AgentStudio.Git.GitService>(),
                sp.GetService<AgentStudio.Review.AttemptAuthorityService>()));
        registrations.AddSingleton<ParkedCardRecallSweep>();
        registrationOrder.Add(1530, () => registrations.AddHostedService<ParkedCardRecallSweepHostedService>());
        // AGT-2818: the pickup lanes get the same treatment the parked lane got. A card
        // the pickup gate skips is held, not queued, and the sweep names the existing
        // backlog of silently held cards once at boot. Report-only as well: it never
        // releases a gate and never drops an edge.
        registrations.AddSingleton<PickupHoldSweep>();
        registrationOrder.Add(1590, () => registrations.AddHostedService(sp => sp.GetRequiredService<TaskWatcherService>()));
    }
}
