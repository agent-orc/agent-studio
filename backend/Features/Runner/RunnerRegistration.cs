using AgentStudio.DecisionRecords;
using AgentStudio.TeamMembers;

namespace AgentStudio.Runner;

internal static class RunnerRegistration
{
    internal static void AddRunner(
        this IServiceCollection registrations,
        IConfiguration hostConfiguration,
        bool publicDemoExecutionProfile,
        StartupServiceRegistrationOrder registrationOrder)
    {
        registrations.AddSingleton<IMonolithOrchestrationApplier, MonolithOrchestrationApplier>();
        registrations.AddSingleton<EngineBatchAdmission>();
        registrations.AddSingleton<OrchestrationRolloutStore>();
        registrations.AddSingleton<MonolithOrchestrationStore>();
        registrations.AddSingleton<OrchestratorDecisionStore>();
        registrations.AddSingleton<DecisionRuleVersionStore>();
        registrations.AddSingleton<DecisionGroundsCollector>();
        registrations.AddSingleton<ReviewInputDecisionGateway>();
        registrations.AddSingleton<ActiveChoiceAdmissionAdapter>();
        registrations.AddSingleton<IAiOperatorDecisionQueue, AiOperatorDecisionQueue>();
        registrations.AddSingleton<IAiOperatorTurnDispatcher, AiOperatorTurnDispatcher>();
        registrationOrder.Add(40, () => registrations.AddHostedService<MonolithOrchestrationRecoveryService>());
        // AGT-3060: reports whether the engine that a transition switched to Engine
        // waits for is live; see /healthz/orchestration-engine.
        registrations.AddSingleton<OrchestrationEngineReadiness>();
        registrationOrder.Add(50, () => registrations.AddHostedService<OrchestrationEngineReadinessService>());
        // AGT-3218: checks the first engine decisions after a profile switch and rolls
        // the profile back when an applied decision lacks its effect.
        registrations.AddSingleton<EngineApplierEffectProbe>();
        registrationOrder.Add(60, () => registrations.AddHostedService<EngineApplierCanaryService>());
        registrations.AddSingleton<ReviewCapabilityBlockerService>();
        registrationOrder.Add(70, () => registrations.AddHostedService(sp => sp.GetRequiredService<ReviewCapabilityBlockerService>()));
        registrations.AddSingleton<OrchestratorChatLog>();
        registrations.AddSingleton<OrchestratorLog>();
        registrations.AddSingleton<OrchestratorChat>();
        registrations.AddSingleton<RemoteChatWorkBroker>();
        registrations.AddSingleton<LocalChatUsageTracker>();
        registrations.AddSingleton(services =>
            new OrchestratorChatTurnGate(services.GetRequiredService<IConfiguration>()));
        registrations.AddSingleton<ChatActionStore>();
        registrations.AddSingleton<ChatActionService>();
        registrations.AddSingleton<ChatConfigurationChanges>();
        registrations.AddSingleton<ITeamChatDecisionCoordinator>(sp => sp.GetRequiredService<TeamDecisionCoordinator>());
        registrations.AddSingleton(sp => new ChatMemberProposals(sp.GetRequiredService<ITeamChatDecisionCoordinator>(),
            sp.GetRequiredService<ChatActionService>(), sp.GetRequiredService<StudioDecisionStore>(),
            sp.GetRequiredService<PeoplePartnerReviews>(), sp.GetRequiredService<ChatConfigurationChanges>(),
            sp.GetRequiredService<ChatOpinionService>));
        registrations.AddSingleton<ChatRecipientResolver>();
        registrations.AddSingleton(sp => new ChatHandovers(sp.GetRequiredService<ChatRecipientResolver>(),
            sp.GetRequiredService<TeamDefinitionReader>()));
        registrations.AddSingleton<ChatMemberGrounds>();
        registrations.AddSingleton<ChatSessionRuntime>();
        registrations.AddSingleton<OrchestratorChatService>();
        registrations.AddSingleton<OrchestratorChatFollowUpStore>();
        registrations.AddSingleton<OrchestratorChatTurnService>();
        registrations.AddSingleton(sp => new ChatOpinionService(sp.GetRequiredService<OrchestratorChatService>(),
            sp.GetRequiredService<OrchestratorChatTurnService>(), sp.GetRequiredService<ITeamChatDecisionCoordinator>(),
            sp.GetRequiredService<StudioDecisionStore>(), sp.GetRequiredService<TeamMemberActivationStore>(),
            sp.GetRequiredService<ProjectRegistry>(), sp.GetRequiredService<ChatActionService>(),
            sp.GetRequiredService<ITokenPricing>(), sp.GetRequiredService<ILogger<ChatOpinionService>>()));
        registrations.AddSingleton<ChatLookupEvidence>();
        registrations.AddSingleton<ChatLookupStore>();
        registrations.AddSingleton(sp => new ChatLookupService(sp.GetRequiredService<OrchestratorChatService>(),
            sp.GetRequiredService<OrchestratorChatTurnService>(), sp.GetRequiredService<ChatRecipientResolver>(),
            sp.GetRequiredService<ChatLookupEvidence>(), sp.GetRequiredService<ChatLookupStore>(),
            sp.GetRequiredService<ILogger<ChatLookupService>>()));
        registrations.AddSingleton<OrchestratorRunner>(sp => new OrchestratorRunner(
            sp.GetRequiredService<ILogger<OrchestratorRunner>>(),
            sp.GetService<CliUsageParserRegistry>(),
            sp.GetService<ICliModelRegistry>(),
            sp.GetService<CliOneShotRegistry>()));
        registrations.AddSingleton<OrchestratorSessionStore>();
        registrations.AddSingleton<GlobalOrchestratorSessionStore>();
        registrations.AddSingleton<GlobalOrchestratorBootstrap>();
        registrations.AddSingleton<WorkspaceSummaryService>();
        registrations.AddSingleton<AutoReviewPostProcessingQueue>();
        registrations.AddSingleton<IAutoReviewPostProcessingQueue>(sp =>
            sp.GetRequiredService<AutoReviewPostProcessingQueue>());
        registrations.AddSingleton<RemoteReviewEvidenceProjectionQueue>();
        // AGT-4740: the run-time report records each accepted review next to its evidence projection.
        registrations.AddSingleton<IRemoteReviewEvidenceProjectionQueue>(sp =>
            new AgentStudio.Projects.RunTimeReviewQueue(
                sp.GetRequiredService<RemoteReviewEvidenceProjectionQueue>(),
                sp.GetRequiredService<AgentStudio.Projects.RunTimeRecorder>()));
        registrations.AddSingleton<OperatorReviewRequeueService>();
        registrationOrder.Add(460, () => registrations.AddSingleton<IAiOperatorEffect>(sp => sp.GetRequiredService<DeliveryChainReconciler>()));
        registrations.AddSingleton<VisualQaService>();
        registrations.AddSingleton<IVisualQaService>(provider => provider.GetRequiredService<VisualQaService>());
        registrations.AddSingleton<PickupLockFile>();
        registrations.AddSingleton<ReviewAttemptTaskLifecycleService>();

        // AGT-4753: green review verification results, reused by later reviews of the same tree.
        registrations.AddSingleton<ReviewVerifyReceiptStore>();
        registrations.AddSingleton<RemoteDispatchRejectionStore>();
        registrations.AddSingleton<RemoteClaimDecisionLog>();
        registrations.AddSingleton<HostPreparationPauses>();
        registrations.AddSingleton<RemoteQueueStarvationWatchdog>();
        registrations.AddSingleton<AutoReviewQueueStagnationWatchdog>();
        registrations.AddSingleton<ReviewClaimStallRecovery>();
        registrations.AddSingleton<AdaptiveReviewParallelismAdvisor>();
        registrations.AddSingleton<CodingYieldAdvisor>();
        registrations.AddSingleton<ReviewInfrastructureRetryScheduler>();
        registrations.AddSingleton<ICauseWaitRelease, SchedulerCauseWaitRelease>();
        registrations.AddSingleton<ICauseWaitMarkerStore, FileCauseWaitMarkerStore>();
        registrations.AddSingleton<CauseBreakerService>();
        registrations.AddSingleton<CauseBreakerHostedService>();
        registrationOrder.Add(580, () => registrations.AddSingleton<IAiOperatorEffect>(sp => sp.GetRequiredService<CauseBreakerHostedService>()));
        registrations.AddSingleton(sp => StableReleaseIdentity.FromBuildIdentity(
            sp.GetRequiredService<BuildIdentity>()));
        registrations.AddSingleton<HostReleaseDriftWatchdog>();
        // AGT-4790: settles completions the server never acknowledged, and alarms on them.
        registrations.AddSingleton<PendingCompletionRecoveryService>();
        registrations.AddSingleton<CompletionPendingWatchdog>();
        if (!publicDemoExecutionProfile)
            registrationOrder.Add(590, () => registrations.AddHostedService(sp => sp.GetRequiredService<RemoteQueueStarvationWatchdog>()));
        if (!publicDemoExecutionProfile)
            registrationOrder.Add(600, () => registrations.AddHostedService(sp => sp.GetRequiredService<HostReleaseDriftWatchdog>()));
        if (!publicDemoExecutionProfile)
            registrationOrder.Add(610, () => registrations.AddHostedService(sp => sp.GetRequiredService<CompletionPendingWatchdog>()));
        if (!publicDemoExecutionProfile)
            registrationOrder.Add(620, () => registrations.AddHostedService(sp => sp.GetRequiredService<AutoReviewQueueStagnationWatchdog>()));
        if (!publicDemoExecutionProfile)
            registrationOrder.Add(630, () => registrations.AddHostedService(sp => sp.GetRequiredService<AdaptiveReviewParallelismAdvisor>()));
        if (!publicDemoExecutionProfile)
            registrationOrder.Add(640, () => registrations.AddHostedService(sp => sp.GetRequiredService<CodingYieldAdvisor>()));
        if (!publicDemoExecutionProfile)
            registrationOrder.Add(650, () => registrations.AddHostedService(sp => sp.GetRequiredService<ReviewInfrastructureRetryScheduler>()));
        if (!publicDemoExecutionProfile)
            registrationOrder.Add(660, () => registrations.AddHostedService(sp => sp.GetRequiredService<CauseBreakerHostedService>()));
        registrations.AddSingleton(sp => RunnerIdentity.Resolve(sp.GetRequiredService<IConfiguration>()));
        // ASS-1729: keep the host awake while >=1 agent run is active. Default ON;
        // disable via "KeepAwakeDuringRuns": false. Uses the Windows Power Request API
        // on Windows (visible under `powercfg /requests`, system-required only so the
        // display may still sleep); a no-op elsewhere. SystemRequired prevents the idle
        // sleep timer from firing mid-run; lid-close / manual sleep can still win, which
        // the sleep-aware watchdog handles on resume.
        registrations.AddSingleton<SystemKeepAwake>(sp =>
        {
            var cfg = sp.GetRequiredService<IConfiguration>();
            var enabled = cfg.GetValue("KeepAwakeDuringRuns", true);
            ISystemPowerRequest request =
                OperatingSystem.IsWindows() ? new WindowsPowerRequest() : new NoopPowerRequest();
            return new SystemKeepAwake(request, enabled);
        });
        registrations.AddSingleton<RunnerBindingReader>();
        registrations.AddSingleton<TaskRunnerService>();
        registrations.AddSingleton<CrashRecoveryDismissalStore>();
        registrations.AddSingleton<CrashRecoveryService>();
        // AGT-3060 (I18): background deciders collect facts and submit them to the AI
        // Operator. The OperatorDecision transition switch selects who decides: on
        // Monolith (default) the monolith decides in process through the shared
        // decision library; on Engine the Orchestrator Engine decides and each
        // registered effect applies the receipt through the existing keyed writers.
        registrations.AddSingleton<AiOperatorDecisionGateway>(sp => AiOperatorDecisionGateway.Deferred(
            sp.GetRequiredService<IConfiguration>(), sp.GetRequiredService<MonolithOrchestrationStore>));
        registrations.AddSingleton<StaleProgressArchiver>();
        registrationOrder.Add(680, () => registrations.AddSingleton<IAiOperatorEffect>(sp => sp.GetRequiredService<StaleProgressArchiver>()));
        // Run-Liveness Slice A: the phase-aware "no zombie survives 60s" monitor
        // (boot adoption scan + uptime sweep). See
        // docs/concepts/run-liveness-and-slot-semantics.md.
        registrations.AddSingleton<RunLivenessMonitor>();
        registrationOrder.Add(690, () => registrations.AddSingleton<IAiOperatorEffect>(sp => sp.GetRequiredService<RunLivenessMonitor>()));
        // Run-Liveness Slice B: the steer-timeout monitor - no steered / NeedsInput card
        // waits indefinitely. See docs/concepts/run-liveness-and-slot-semantics.md Rule 2.
        registrations.AddSingleton<ISteerTimeoutResolver, SteerTimeoutResolver>();
        registrations.AddSingleton<SteerTimeoutMonitor>();
        registrationOrder.Add(700, () => registrations.AddSingleton<IAiOperatorEffect>(sp => sp.GetRequiredService<SteerTimeoutMonitor>()));
        registrations.AddSingleton<PickupFailureLog>();
        registrations.AddSingleton<InfraHaltLog>();
        registrations.AddSingleton<CrossSlugInfraCircuitBreaker>();
        registrations.AddSingleton<ProviderLimitRegistry>();
        registrations.AddSingleton<HumanReviewEscalation>();
        registrations.AddSingleton<RunTimeoutContinuationService>();
        registrationOrder.Add(710, () => registrations.AddSingleton<IAiOperatorEffect, RunTimeoutSalvageEffect>());
        // AGT-2870: operator stops for remotely executed runs. The request is parked
        // here until the owning runner picks it up on its next lease renewal.
        registrations.AddSingleton<RemoteRunStopRequestStore>();
        registrations.AddSingleton<SteeringFeedbackProjection>();
        registrations.AddSingleton<OrchestratorFeedReader>();
        registrations.AddSingleton<ProviderRejectionContinuationService>();
        if (!TaskServerPlaneProxy.IsConfigured(hostConfiguration))
            registrations.AddSingleton<TaskServerCpuMonitor>();
        registrations.AddSingleton<SystemLoadThrottle>();
        registrations.AddSingleton<ILoadThrottleGate>(sp =>
            sp.GetRequiredService<SystemLoadThrottle>());
        registrationOrder.Add(750, () => registrations.AddHostedService(sp => sp.GetRequiredService<SystemLoadThrottle>()));
        registrations.AddSingleton<IGateExecutorDirectory>(sp =>
            sp.GetRequiredService<V1ReviewExecutorRegistry>());
        registrations.AddSingleton(sp => new MonolithGateStore(
            sp.GetRequiredService<IConfiguration>(), sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<IGateExecutorDirectory>(),
            sp.GetRequiredService<AgentStudio.Quota.WorkspaceQuotaService>(),
            sp.GetRequiredService<TaskScannerService>()));

        // DP-S8 (AGT-3171): post-work subjects live where host claims land, the
        // standalone Task Server. Without it PostWork:Mode stays off.
        registrations.AddSingleton(sp => new PostWorkSubjectCoordinator(
            sp.GetRequiredService<IConfiguration>(),
            sp.GetRequiredService<ILogger<PostWorkSubjectCoordinator>>(),
            TaskServerPlaneProxy.IsConfigured(sp.GetRequiredService<IConfiguration>())
                ? new TaskServerPostWorkAuthorityClient(() => sp
                    .GetRequiredService<IHttpClientFactory>().CreateClient(TaskServerPlaneProxy.ClientName))
                : null));
        registrations.AddSingleton<RemoteReviewChangeSizeMeter>();
        registrations.AddSingleton<RemotePipelineReviewEvidenceProjector>();

        // Intelligente Abbruch-Bewertung (ADR-0032): the post-abort LLM review step.
        // Forwarded into ProjectRunner via TaskRunnerService; default-OFF per project.
        registrations.AddSingleton<PostAbortReviewStepService>();
        registrations.AddSingleton<AutoReviewStatusSnapshot>();
        registrations.AddSingleton<ReportContentReviewService>();
        // AGT-3797: reviews report deliveries in Auto Review while the engine owns it.
        registrations.AddSingleton<EngineReportReviewService>();

        // Keep the review and delivery workers available for runtime profile rollback.
        if (!publicDemoExecutionProfile)
            registrationOrder.Add(870, () => registrations.AddOrchestrationExecutionLoops());

        // Orchestrator-intake (ready-orchestrator-intake-lane). Off by default per
        // project; see ProjectSettings.IntakeEnabled. The hosted service is cheap
        // (heuristic only, no LLM) and skips projects that have not opted in.
        registrations.AddSingleton<IntakeRunner>();
        registrationOrder.Add(890, () => registrations.AddSingleton<IAiOperatorEffect, IntakeRoutingEffect>());
        if (!publicDemoExecutionProfile)
            registrationOrder.Add(900, () => registrations.AddHostedService<IntakeHostedService>());

        // Keep host validation available for the trusted local profile. Networked and
        // public-demo profiles must never run delivered build commands in the API.
        registrations.AddSingleton<IBuildCommandRunner>(sp =>
            SecurityProfiles.IsLocal(sp.GetRequiredService<IConfiguration>())
                ? new ProcessBuildCommandRunner()
                : new RemoteRequiredBuildCommandRunner());
        registrations.AddSingleton<BuildProfileValidationService>();
        // Completed-job auto-push runs off the request path: TaskTransitionService
        // enqueues here on the move to 6-completed (instant), CompletedPushWorker
        // drains and performs the git push, CompletedPushBackstopHostedService is the
        // periodic safety net for missed / shutdown-dropped pushes.
        registrations.AddSingleton<CompletedPushQueue>();
        registrationOrder.Add(1040, () =>
        {
            if (!publicDemoExecutionProfile)
            {
                registrations.AddHostedService<CompletedPushWorker>();
                registrations.AddHostedService<CompletedPushBackstopHostedService>();
            }
        });
        registrationOrder.Add(1070, () => registrations.AddSingleton<IAiOperatorEffect>(sp => sp.GetRequiredService<AcceptanceRailHostedService>()));
        registrationOrder.Add(1080, () =>
        {
            registrations.AddSingleton<IAiOperatorEffect>(sp =>
                sp.GetRequiredService<AgentStudio.Gates.GateEnvironmentRetryService>());
        });
        registrations.AddSingleton<IOperatorSweepGateFacts, OperatorSweepGateFacts>();
        registrations.AddSingleton<IOperatorSweepActions, OperatorSweepActions>();
        registrations.AddSingleton<OperatorSweepService>();
        registrations.AddSingleton<IOperatorSweepRunner>(sp => sp.GetRequiredService<OperatorSweepService>());
        if (!publicDemoExecutionProfile)
            registrationOrder.Add(1150, () => registrations.AddHostedService<OperatorSweepHostedService>());
        registrations.AddSingleton<OverlapPredictionLedger>();
        registrations.AddSingleton<OverlapDispatchGuard>();
        registrationOrder.Add(1450, () => registrations.AddSingleton<IAiOperatorEffect>(sp => sp.GetRequiredService<AgentStudio.Watcher.StallInterventionEffect>()));

        // Periodic reap of orphaned CLI process trees (codex/node) that a finished or
        // crashed run left behind. Closes the days-long accumulation gap the startup
        // reaper alone cannot: those survivors hold job-folder handles and wedge the
        // next lane move with "file in use by another process".
        if (!publicDemoExecutionProfile)
            registrationOrder.Add(1470, () => registrations.AddHostedService<OrphanReaperHostedService>());

        // Runtime stale-progress sweep. The boot sweep handles already-stuck
        // 3-progress folders; this closes the gap where a folder crosses the resume
        // window while the backend stays up.
        if (!publicDemoExecutionProfile)
            registrationOrder.Add(1490, () => registrations.AddHostedService<StaleProgressSweepHostedService>());
        // Runtime run-liveness sweep (Run-Liveness Slice A). Demotes a 3-progress card
        // within the 60s budget when its owning run dies while the backend stays up;
        // the boot adoption scan handles stale cards already present at startup.
        if (!publicDemoExecutionProfile)
            registrationOrder.Add(1500, () => registrations.AddHostedService<RunLivenessMonitorHostedService>());
        // Runtime steer-timeout sweep (Run-Liveness Slice B). Resolves an unanswered
        // steer / NeedsInput wait (auto-answer from the task context, else a blocked
        // escalation) within timeout + one interval, so a steered card never hangs for
        // hours the way 2062/2067/2068 did on 2026-07-10.
        if (!publicDemoExecutionProfile)
            registrationOrder.Add(1510, () => registrations.AddHostedService<SteerTimeoutMonitorHostedService>());
        registrationOrder.Add(1520, () =>
        {
            registrations.AddSingleton<IAiOperatorEffect>(sp =>
                sp.GetRequiredService<AgentStudio.Tasks.ParkedCardRecallSweep>());
        });
        registrations.AddSingleton<PromptEnrichmentService>();
        registrations.AddSingleton<CardWritingGuide>();
        if (!publicDemoExecutionProfile)
            registrationOrder.Add(1600, () => registrations.AddHostedService(sp => sp.GetRequiredService<TaskRunnerService>()));
    }
}
