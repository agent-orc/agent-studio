namespace AgentStudio.Git;

internal static class GitRegistration
{
    internal static void AddGit(
        this IServiceCollection registrations,
        bool publicDemoExecutionProfile,
        StartupServiceRegistrationOrder registrationOrder)
    {
        // AGT-3318: card-open provenance and source file history read the derived
        // source facts on the Task Server; SourceFacts:ReadMode=legacy rolls back.
        registrations.AddSingleton<ISourceFactsReader,
            TaskServerSourceFactsReader>();
        registrations.AddSingleton<ProjectGitGraphService>();
        // AGT-2202: honest git-derived integration verdict for accepted cards (is the
        // work actually in develop?). Batched + cached per repo like BoardMergeStatusService.
        // AGT-3083: one process-wide Git origin per repository root, published by the
        // Git state index and read by every integration lookup.
        registrations.AddSingleton<GitOriginStore>();

        // AGT-3000: clears git locks left by dead git processes before a server-owned write.
        registrations.AddSingleton<GitStaleLockGuard>();
        registrations.AddSingleton<IntegrationWorktreeStartupLockSweep>();
        // AGT-3337: removes ref locks a killed fetch left behind, before a fetch and after a timeout.
        registrations.AddSingleton<GitRefLockJanitor>();
        registrations.AddSingleton<GitService>();
        registrations.AddSingleton<ServerCheckoutFollower>();
        if (!publicDemoExecutionProfile)
            registrationOrder.Add(945, () => registrations.AddHostedService(sp => sp.GetRequiredService<ServerCheckoutFollower>()));
        // AGT-4853 slice git-read: the read-only repository queries behind the facade.
        registrations.AddSingleton(sp => sp.GetRequiredService<GitService>().Reader);
        registrations.AddSingleton<GitMaintenanceService>();
        if (!publicDemoExecutionProfile)
            registrationOrder.Add(955, () => registrations.AddHostedService(sp => sp.GetRequiredService<GitMaintenanceService>()));
        // AGT-2832: the Studio-owned worktree every delivery is merged in, so a dirty
        // developer checkout can no longer refuse an integration.
        registrations.AddSingleton<IntegrationWorktreeProvider>();
        if (!publicDemoExecutionProfile)
            registrationOrder.Add(940, () => registrations.AddHostedService<GitInventoryRefreshHostedService>());
        // AGT-2726: one background Git-derived-state index per repository, change-
        // driven (ref-file watcher + Task Server events) with a debounce and a slow
        // periodic sweep as a safety net. Request paths (tasks/list, tasks/grouped,
        // git/inventory) only ever read this service's last snapshot through
        // TaskListGitProjectionCache and GitService.GetProjectInventory.
        // AGT-3322: the durable Git fact store (git-facts.db); the indexer is its only writer.
        registrations.AddSingleton<GitFactStore>();
        // AGT-3323 (Git facts S3): reachability per target ref, shared by card
        // classification, provenance and the integration view; card reads join the
        // facts the indexer publishes through GitCardFactReader and never start Git.
        registrations.AddSingleton<GitReachabilityIndex>();
        registrations.AddSingleton<GitCardFactReader>();
        registrations.AddSingleton<GitStateIndexService>();
        if (!publicDemoExecutionProfile)
            registrationOrder.Add(950, () => registrations.AddHostedService(sp => sp.GetRequiredService<GitStateIndexService>()));
        registrations.AddSingleton<ProjectIntegrationViewService>();
        registrations.AddSingleton<GitCleanupService>();
        registrations.AddSingleton<BranchRetentionEvidenceWriter>();
        registrations.AddSingleton<GitBranchRetentionService>();
        registrations.AddSingleton<ArchivedResultRefPruner>();
        // AGT-2794 stale-branch sweep: the all-namespace classification, report, and
        // operator-confirmed reclamation that the event-driven path cannot reach.
        registrations.AddSingleton<BranchSweepReportStore>();
        registrations.AddSingleton<BranchSweepService>();
        // Event-driven counterpart to the periodic sweep above: fired from the
        // integration, archive, and promotion transitions (RemoteDeliveryIntegrationCoordinator
        // for live deliveries plus the legacy AcceptedIntegrationWorker, TaskTransitionService,
        // and the /api/git/branch-reclaim/promotion endpoint).
        // Same GitRetention:Enabled settings gate as GitBranchRetentionHostedService.
        registrations.AddSingleton<BranchReclaimTriggerService>();
        if (!publicDemoExecutionProfile)
            registrationOrder.Add(1030, () => registrations.AddHostedService<GitBranchRetentionHostedService>());
        registrations.AddSingleton<ManagedRepositoryMutationService>();
        registrations.AddSingleton<AgentStudio.TaskServer.Contracts.RunnerGitSetupStore>();
    }
}
