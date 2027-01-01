namespace AgentStudio.Operator;

internal static class OperatorRegistration
{
    internal static void AddOperator(
        this IServiceCollection registrations,
        IConfiguration hostConfiguration,
        bool publicDemoExecutionProfile,
        StartupServiceRegistrationOrder registrationOrder)
    {
        registrations.AddSingleton<BatchTriageReader>();
        registrations.AddSingleton<DeployPreflightService>();

        // Operator agent level OP-2: the decision stream publishes facts the
        // sources below already hold as typed events, and keeps the installation's
        // one watcher lease. It moves no card; transition rules stay in
        // orchestration-decisions.
        registrations.AddSingleton(sp => OperatorDecisionOptions.FromConfiguration(sp.GetRequiredService<IConfiguration>()));
        registrations.AddSingleton<OperatorCoordinationStore>();
        registrationOrder.Add(1180, () => registrations.AddOperatorAdmission(hostConfiguration));
        registrationOrder.Add(1190, () =>
        {
            registrations.AddHostedService(sp => new AgentStudio.TaskServer.OperatorCaseRetentionService(
                () => sp.GetRequiredService<OperatorCoordinationStore>().LocalOperatorCases,
                sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ILogger<AgentStudio.TaskServer.OperatorCaseRetentionService>>()));
        });
        registrations.AddSingleton(sp => new OperatorDecisionLog(
            OperatorDecisionOptions.Folder(sp.GetRequiredService<IConfiguration>()),
            sp.GetRequiredService<OperatorDecisionOptions>().Retention, sp.GetRequiredService<TimeProvider>(),
            sp.GetService<ILogger<OperatorDecisionLog>>(), sp.GetRequiredService<DecisionRecords.StudioDecisionStore>()));
        registrations.AddSingleton(sp => new WatcherLeaseService(
            OperatorDecisionOptions.Folder(sp.GetRequiredService<IConfiguration>()),
            sp.GetRequiredService<OperatorDecisionOptions>(), sp.GetRequiredService<OperatorDecisionLog>(),
            sp.GetRequiredService<ControlPlaneAuditLog>(), sp.GetRequiredService<TimeProvider>(),
            sp.GetService<ILogger<WatcherLeaseService>>()));
        registrationOrder.Add(1220, () => registrations.AddSingleton<IOperatorDecisionFactSource, OperatorHostModelFactSource>());
        registrations.AddSingleton<CapacityIdleTracker>();
        registrations.AddSingleton<CodingCapacityService>();
        registrations.AddSingleton<CodingCapacityWaitReader>();
        registrationOrder.Add(1230, () => registrations.AddSingleton<IOperatorDecisionFactSource>(sp => sp.GetRequiredService<CodingCapacityService>()));
        // AGT-5469: the green-deploy release runs in the sweep of the publisher below.
        registrations.AddSingleton<GreenDeployReleases>();
        registrationOrder.Add(1235, () =>
        {
            registrations.AddSingleton<IAiOperatorEffect, GreenDeployReleaseEffect>();
            registrations.AddSingleton<IOperatorDecisionFactSource>(sp => new PendingReleaseFactSource(
                () => sp.GetRequiredService<TaskScannerService>().TryGetPublishedBoard(),
                targets => sp.GetRequiredService<TaskListGitProjectionCache>().ReadDependencyIntegration(targets),
                project => sp.GetRequiredService<ProjectSettingsService>().Get(project).IntegrationBranch,
                card => sp.GetRequiredService<TimelineLog>().ReadAll(card.FolderPath)
                    .LastOrDefault(row => row.Kind == TimelineEventKinds.LaneChanged
                        && row.Details?.GetValueOrDefault("to") == TaskStates.Completed)?.Ts,
                card => sp.GetRequiredService<GreenDeployReleases>().HoldReason(card)));
        });
        registrationOrder.Add(1240, () =>
        {
            registrations.AddSingleton<IOperatorDecisionFactSource>(sp => new OperatorOverlapFactSource(
                sp.GetRequiredService<OverlapDispatchGuard>(), sp.GetRequiredService<TaskScannerService>(),
                sp.GetRequiredService<ProjectSettingsService>()));
        });
        registrationOrder.Add(1250, () =>
        {
            registrations.AddSingleton<IOperatorDecisionFactSource>(sp => new OperatorTaskFactSource(
                () => sp.GetRequiredService<TaskScannerService>().TryGetPublishedBoard()?.Live,
                task => sp.GetRequiredService<TaskRunnerService>().GetQuotaFallbackForJob(task.Id, task.ProjectName)
                    ?? task.QuotaFallback));
        });
        registrationOrder.Add(1260, () =>
        {
            registrations.AddSingleton<IOperatorDecisionFactSource>(sp => new OperatorReviewRetryFactSource(
                () => sp.GetRequiredService<AttemptAuthorityService>().ScheduledReviewInfrastructureRetries(),
                () => sp.GetRequiredService<ReviewInfrastructureRetryScheduler>().TickFailed,
                sp.GetRequiredService<IConfiguration>()));
        });
        registrationOrder.Add(1270, () =>
        {
            registrations.AddSingleton<IOperatorDecisionFactSource>(sp => new OperatorWatcherCaseFactSource(
                sp.GetRequiredService<AgentStudio.Watcher.WatcherCaseStore>(), sp.GetRequiredService<IConfiguration>()["TaskRepository"]));
        });
        registrationOrder.Add(1280, () =>
        {
            registrations.AddSingleton<IOperatorDecisionFactSource>(sp => new OperatorBatchGateFactSource(
                sp.GetRequiredService<AgentStudio.Gates.BatchGateStore>(),
                sp.GetRequiredService<AgentStudio.Gates.BatchGatePilotService>()));
        });
        registrationOrder.Add(1290, () =>
        {
            registrations.AddSingleton<IOperatorDecisionFactSource>(sp => new OperatorPendingPushFactSource(
                sp.GetRequiredService<AgentStudio.Gates.BatchIntegrationReservationService>(),
                // The card key comes from the published board, like the task facts
                // above, so a sweep never refreshes the task index.
                jobId => sp.GetRequiredService<TaskScannerService>().TryGetPublishedBoard()?.Live is { } live
                    && TaskScannerService.FindMatches(live, jobId, null) is [var task, ..]
                    ? OperatorDecisionFacts.CardKey(task) : null));
        });
        registrationOrder.Add(1300, () =>
        {
            registrations.AddSingleton<IOperatorDecisionFactSource>(sp => new OperatorBlockedPublicationFactSource(
                () => sp.GetRequiredService<TaskScannerService>().TryGetPublishedBoard()?.Live,
                task => sp.GetRequiredService<AgentStudio.Pipeline.PipelineExecutionLog>().Read(task.FolderPath)?.Steps
                    .LastOrDefault(step => step.StepId == AgentStudio.Pipeline.PipelineCatalogue.MergeIntoDevelopStepId)));
        });
        registrationOrder.Add(1310, () =>
        {
            registrations.AddSingleton<IOperatorDecisionFactSource>(sp => new OperatorProviderLimitFactSource(
                sp.GetRequiredService<ProviderLimitRegistry>(), sp.GetRequiredService<AgentStudio.Cli.ModelSelectionLedger>(),
                sp.GetRequiredService<AgentStudio.Cli.QuotaService>()));
        });
        registrationOrder.Add(1320, () =>
        {
            registrations.AddSingleton<IOperatorDecisionFactSource>(sp => new OperatorGateHostFactSource(
                sp.GetRequiredService<AgentStudio.Gates.GateHostOutageMonitor>(),
                sp.GetRequiredService<AgentStudio.Gates.BatchGateStore>()));
        });
        registrationOrder.Add(1330, () => registrations.AddSingleton<IOperatorDecisionFactSource, OperatorIntegrationConflictHoldFactSource>());
        registrationOrder.Add(1340, () => registrations.AddSingleton<IOperatorDecisionFactSource, OperatorReviewHostDriftFactSource>());
        registrationOrder.Add(1345, () => registrations.AddSingleton<IOperatorDecisionFactSource, OperatorProviderSignInFactSource>());
        registrationOrder.Add(1350, () => registrations.AddSingleton<IOperatorDecisionFactSource, OperatorHostDiskFactSource>());
        registrationOrder.Add(1355, () => registrations.AddSingleton<IOperatorDecisionFactSource, OperatorServerCheckoutFactSource>());
        registrations.AddSingleton<OperatorPressureReader>();
        registrations.AddSingleton<OperatorNowReader>();
        registrations.AddSingleton<OperatorCardBriefReader>();
        // Resolved per read: the deploy fact titles a job by the Deploy area's names (AGT-3987).
        registrationOrder.Add(1370, () =>
        {
            registrations.AddSingleton<IOperatorDecisionFactSource>(sp => new OperatorDeployFactSource(
                sp.GetRequiredService<AgentStudio.Quota.WorkspaceQuotaService>(), sp.GetRequiredService<ProjectRegistry>(),
                project => sp.GetRequiredService<AgentStudio.Deploy.DeployStore>().JobLabels(project)));
        });
        registrationOrder.Add(1380, () =>
        {
            registrations.AddSingleton<IOperatorDecisionFactSource>(sp => new OperatorPostMergeCoverageFactSource(
                () => sp.GetRequiredService<AgentStudio.Integration.PostMergeCoverageService>().Missing()));
        });
        registrationOrder.Add(1390, () =>
        {
            registrations.AddSingleton<IOperatorDecisionFactSource>(sp => new OperatorPostMergeRedIncidentFactSource(
                () => sp.GetRequiredService<ProjectRegistry>().List().Where(project => !project.Archived)
                    .Select(project => (project.DisplayName,
                        sp.GetRequiredService<AgentStudio.Integration.PostMergeRunStore>().Read(project.Id))),
                (project, cardId) => sp.GetRequiredService<TaskScannerService>().TryGetPublishedBoard()?.Live is { } live
                    && TaskScannerService.FindMatches(live.Where(task => string.Equals(task.ProjectName, project,
                        StringComparison.OrdinalIgnoreCase)), cardId, null) is [var task, ..]
                    ? OperatorDecisionFacts.CardKey(task) : null,
                () => sp.GetRequiredService<ProjectRegistry>().List().Where(project => !project.Archived)
                    .Select(project => (project.DisplayName, sp.GetRequiredService<AgentStudio.TeamMembers.LineGuardianStore>().Read(project.Id))),
                cardState: (project, cardId) => sp.GetRequiredService<TaskScannerService>().TryGetPublishedBoard()?.Live is { } live
                    && TaskScannerService.FindMatches(live.Where(task => string.Equals(task.ProjectName, project,
                        StringComparison.OrdinalIgnoreCase)), cardId, null) is [var task, ..] ? task.State : null,
                boardReady: () => sp.GetRequiredService<TaskScannerService>().TryGetPublishedBoard() is not null));
        });
        registrationOrder.Add(1400, () =>
        {
            registrations.AddSingleton<IOperatorDecisionFactSource>(sp => new OperatorEnvironmentIncidentFactSource(
                sp.GetRequiredService<HealthCheckStore>(),
                () => sp.GetRequiredService<TaskScannerService>().GetWatchPaths().Select(path => path.Name),
                (project, cardId) => sp.GetRequiredService<EnvironmentHealthService>().CardKey(project, cardId)));
        });
        registrations.AddSingleton<OperatorAttentionDismissals>();
        registrations.AddSingleton<OperatorAttentionReadModel>();
        registrations.AddSingleton<DecisionDeskReadModel>();
        registrations.AddSingleton<DecisionBriefList>();
        registrations.AddSingleton<SubAppReviews>();
        registrations.AddSingleton<DecisionDeskPersonSteps>();
        registrations.AddSingleton<DecisionDeskGapTransfer>();
        registrations.AddSingleton<DecisionDeskReceiptStore>();
        registrations.AddSingleton<DecisionDeskJournal>();
        registrations.AddSingleton<DecisionDeskActions>();
        registrations.AddSingleton<OperatorDecisionPublisher>();
        if (!publicDemoExecutionProfile)
            registrationOrder.Add(1410, () => registrations.AddHostedService(sp => sp.GetRequiredService<OperatorDecisionPublisher>()));
        registrations.AddSingleton<ProjectBriefStore>();
        registrations.AddSingleton<ProjectBriefReader>();
        registrations.AddSingleton<ProjectBriefCollector>();
        if (!publicDemoExecutionProfile)
            registrationOrder.Add(1417, () => registrations.AddHostedService<ProjectBriefWorker>());
        registrations.AddSingleton<ServerBackupSource>();
        registrations.AddSingleton<ServerHistoryStore>();
        registrations.AddSingleton<ServersBriefReader>();
        registrations.AddSingleton<ServerHistoryCollector>();
        if (!publicDemoExecutionProfile)
            registrationOrder.Add(1418, () => registrations.AddHostedService<ServerHistoryWorker>());
        registrations.AddOperatorPush(publicDemoExecutionProfile, registrationOrder);
    }
}
