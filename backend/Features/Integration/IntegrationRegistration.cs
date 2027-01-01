namespace AgentStudio.Integration;

internal static class IntegrationRegistration
{
    internal static void AddIntegration(
        this IServiceCollection registrations,
        bool publicDemoExecutionProfile,
        StartupServiceRegistrationOrder registrationOrder)
    {
        registrations.AddSingleton<ISteeringDeliveryDiff, GitSteeringDeliveryDiff>();
        registrations.AddSingleton<SteeringDeliveryScope>();
        registrations.AddSingleton<OperatorCandidateAuditRepair>();
        registrationOrder.Add(250, () => registrations.AddHostedService(sp => sp.GetRequiredService<OperatorCandidateAuditRepair>()));
        registrations.AddSingleton<PublishedGateEvidenceBackfill>();
        registrationOrder.Add(260, () => registrations.AddHostedService(sp => sp.GetRequiredService<PublishedGateEvidenceBackfill>()));
        registrations.AddSingleton<IntegrationConflictOwnership>();
        registrations.AddSingleton<ResultPushJournal>();
        registrations.AddSingleton<IEvidenceFlushAlarm>(sp =>
            sp.GetRequiredService<AgentStudio.Pipeline.PipelineHealthService>());
        // AGT-3095: artifact writes refused after settlement raise one alarm per runner.
        registrations.AddSingleton<IArtifactUploadAfterSettlementAlarm>(sp =>
            sp.GetRequiredService<AgentStudio.Pipeline.PipelineHealthService>());
        registrations.AddSingleton<IIntegrationLaneStallAlarm>(sp =>
            sp.GetRequiredService<AgentStudio.Pipeline.PipelineHealthService>());
        registrations.AddSingleton<DeliveryIntegrationQueueBoard>();
        registrations.AddSingleton<MergeIntoDevelopRunner>();
        registrations.AddSingleton<PostMergeRunStore>();
        registrations.AddSingleton<ProjectFaultRates>();
        registrations.AddSingleton<PostMergeGateScheduler>();
        registrations.AddSingleton<IIntegrationBranchHistory, GitIntegrationBranchHistory>();
        registrations.AddSingleton<PostMergeIncidentService>();
        registrations.AddSingleton<PostMergeModeService>();
        // AGT-3965: fast and balanced say visibly when develop gets no post-merge runs.
        registrations.AddSingleton<IDevelopCoverageGit, DevelopCoverageGit>();
        registrations.AddSingleton<PostMergeCoverageService>();
        if (!publicDemoExecutionProfile)
            registrationOrder.Add(810, () => registrations.AddHostedService<PostMergeCoverageRefresher>());
        registrations.AddSingleton<IManagedProjectArtifactCommitService,
            ManagedProjectArtifactCommitService>();
        registrations.AddSingleton<IntegrationBranchGateReporter>();
        registrations.AddSingleton<WorkspaceArtifactPushQueue>();
        if (!publicDemoExecutionProfile)
            registrationOrder.Add(840, () => registrations.AddHostedService<WorkspaceArtifactPushWorker>());
        registrations.AddSingleton<WorkspaceArtifactCommitService>();
        registrations.AddSingleton<WorkspaceRepositoryMaintenanceService>();
        if (!publicDemoExecutionProfile)
            registrationOrder.Add(850, () => registrations.AddHostedService<WorkspaceRepositoryMaintenanceWorker>());
        // Transition-Committer (WorkspaceEvidence): every successful lane transition
        // enqueues an evidence-commit wish (TaskStateMachine.EnqueueEvidence); the
        // worker debounces and commits the touched projects/<name> data paths per
        // workspace repo off the request path, plus a one-shot boot catch-up. Reuses
        // WorkspaceArtifactCommitService's git plumbing and (when Push=true) the
        // existing WorkspaceArtifactPushQueue.
        registrations.AddSingleton<WorkspaceEvidenceQueue>();
        registrations.AddSingleton<WorkspaceEvidenceBatcher>(sp =>
            new WorkspaceEvidenceBatcher(
                sp.GetRequiredService<WorkspaceArtifactCommitService>(),
                sp.GetRequiredService<IConfiguration>(),
                sp.GetRequiredService<ILoggerFactory>().CreateLogger("AgentStudio.Pipeline.WorkspaceEvidence"),
                sp.GetService<TimeProvider>(),
                sp.GetService<WorkspaceArtifactPushQueue>()));
        if (!publicDemoExecutionProfile)
            registrationOrder.Add(860, () => registrations.AddHostedService<WorkspaceEvidenceWorker>());
        registrations.AddSingleton<StudioRuntimeReaders>();
        if (!publicDemoExecutionProfile)
            registrationOrder.Add(930, () => registrations.AddHostedService<RuntimeCompatibilityStartupCheck>());

        // Accepted integration is a transactional two-stage background chain. Accept
        // keeps the card in Human Review with phase=integrating and enqueues merge +
        // gate here. Only successful integration moves it to Completed; failures return
        // it to ordinary Human Review with durable evidence. Both queues are latency
        // optimizations; the backstops recover from phase and pipeline facts. Remote
        // deliveries use the same merge runner before Human Review.
        registrations.AddSingleton<AcceptedIntegrationQueue>();
        if (!publicDemoExecutionProfile)
            registrationOrder.Add(1050, () => registrations.AddHostedService<AcceptedIntegrationWorker>());
        registrations.AddSingleton<IntegrationAgentRoundService>();
        registrations.AddSingleton<RemoteDeliveryIntegrationCoordinator>();
        registrations.AddSingleton<IntegrationPushQueue>();
        if (!publicDemoExecutionProfile)
            registrationOrder.Add(1060, () => registrations.AddHostedService<IntegrationPushWorker>());
        // The channel is intentionally in-memory. Durable phase and pipeline facts
        // recover both an interrupted accept transaction and a successful merge whose
        // queued origin push was dropped by restart.
        registrations.AddSingleton<AcceptedIntegrationBackstopHostedService>();

        // AGT-2849: a build gate that never reached a verdict left an un-gated merge on
        // the integration branch, and the next delivery merged on top of it. Startup
        // recovery rolls that branch back to the exact pre-merge tip (or resumes the
        // merge when a durable verdict for that exact SHA exists) before the merge gate
        // opens for new work, and hands the affected cards to the ladder above.
        // The hosted repair constructor closes the shared singleton's admission.
        // Merge and push await its repository completion signals; registration order
        // and yielding are not readiness guarantees.
        registrations.AddSingleton<InterruptedIntegrationGateRecoveryService>();
        // AGT-4239: Git-backed commit and attribution repairs run after the host has
        // started and keep only integration and push admission closed until they end.
        registrations.AddSingleton<StartupRepairAdmission>();
        if (!publicDemoExecutionProfile)
            registrationOrder.Add(1090, () => registrations.AddHostedService<InterruptedIntegrationGateRecoveryHostedService>());
        if (!publicDemoExecutionProfile)
        {
            registrationOrder.Add(1100, () =>
            {
                registrations.AddHostedService(sp =>
                    sp.GetRequiredService<AcceptedIntegrationBackstopHostedService>());
            });
        }
        if (!publicDemoExecutionProfile)
            registrationOrder.Add(1110, () => registrations.AddHostedService<IntegrationPushBackstopHostedService>());
    }
}
