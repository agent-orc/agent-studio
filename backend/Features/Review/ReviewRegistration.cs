namespace AgentStudio.Review;

internal static class ReviewRegistration
{
    internal static void AddReview(
        this IServiceCollection registrations,
        IConfiguration hostConfiguration,
        IHostEnvironment hostEnvironment,
        bool publicDemoExecutionProfile,
        StartupServiceRegistrationOrder registrationOrder)
    {
        registrations.AddSingleton<ReviewObservationStore>();
        registrations.AddSingleton<ReviewBaselineService>();
        // AGT-3400 S4: shadow review packages. The package subjects live where review
        // claims land: the standalone Task Server when the v1 plane is proxied, else
        // the monolith's package store. The formation log stays on this instance.
        registrations.AddSingleton(sp => new ReviewPackageStore(
            AgentStudio.Gates.BatchGateStorageRoot.ForInstance(
                hostEnvironment.ContentRootPath, hostConfiguration["TaskRepository"], "review-packages"),
            sp.GetRequiredService<TimeProvider>()));
        registrations.AddSingleton<IReviewPackageAuthority>(sp =>
            TaskServerPlaneProxy.IsConfigured(sp.GetRequiredService<IConfiguration>())
                ? new TaskServerReviewPackageAuthority(() => sp
                    .GetRequiredService<IHttpClientFactory>().CreateClient(TaskServerPlaneProxy.ClientName))
                : new MonolithReviewPackageAuthority(
                    sp.GetRequiredService<ReviewPackageStore>()));
        registrations.AddSingleton<IReviewPackageDeliveryFacts,
            ReviewPackageDeliveryFacts>();
        registrations.AddSingleton<ReviewPackagePlanBuilder>();
        registrations.AddSingleton<ReviewPackageFormationService>();
        registrations.AddSingleton<ReviewPackageShadowReportService>();

        // AGT-2717: canonical read-time merge of local + remote review attempts.
        registrations.AddSingleton<ReviewProjectionService>();
        registrations.AddSingleton<CardIntegrationReader>();
        registrations.AddSingleton<CardTestsReader>();
        registrations.AddSingleton<CardStructureReader>();
        registrations.AddSingleton<AcceptanceHintReader>();
        registrations.AddSingleton<SummaryGenerationService>();
        // AGT-2850: a delivered remote result is acknowledged as soon as its artefacts
        // are durable. The Result summary is a retryable step behind that
        // acknowledgement, so a saturated host can no longer turn a finished run into a
        // requeued one. ResultSummaryRetryScheduler is the driver that makes an owed
        // summary real once the load throttle clears.
        registrations.AddSingleton<RemoteResultFinalizationService>();
        registrations.AddSingleton<ResultSummaryRetryScheduler>();
        if (!publicDemoExecutionProfile)
            registrationOrder.Add(560, () => registrations.AddHostedService(sp => sp.GetRequiredService<ResultSummaryRetryScheduler>()));

        // RM-3 / ADR-0060: the fenced task-run lease + this backend's runner identity
        // back the productive /api/runner/lease API (§8.2C), the prepared successor to
        // the disk-backed .pickup-lock.json guard.
        registrations.AddSingleton<AttemptAuthorityService>();
        // AGT-3109: build the archive index after startup so no card-detail read pays for it.
        registrationOrder.Add(570, () => registrations.AddHostedService<AttemptArchiveIndexWarmupService>());
        registrations.AddSingleton<V1ReviewExecutorRegistry>();
        registrations.AddV1ReviewPlaneHandlers();
        registrations.AddSingleton<ReviewClaimUnclaimableLog>();
        registrations.AddSingleton<ReviewHostPlacementLog>();
        registrations.AddSingleton<ReviewQueueEvidence>();
        registrations.AddSingleton<DesignVerdictRunner>();
        registrations.AddSingleton(sp => new DesignReviewDecisions(
            sp.GetRequiredService<AgentStudio.DecisionRecords.StudioDecisionStore>(),
            sp.GetRequiredService<AgentStudio.TeamMembers.TeamDecisionCoordinator>(),
            sp.GetRequiredService<AgentStudio.Registry.ProjectRegistry>(),
            sp.GetRequiredService<TimeProvider>(), hostConfiguration, sp.GetRequiredService<DesignVerdictRunner>()));
        if (!publicDemoExecutionProfile)
            registrations.AddHostedService(sp => sp.GetRequiredService<DesignReviewDecisions>());
        registrations.AddSingleton<AspectRunnerService>();
        registrations.AddSingleton<RemoteReviewPlanBuilder>();
        registrations.AddSingleton<CodeReviewStepService>();
        registrations.AddSingleton<ReviewDecisionOrchestrator>();

        // Shadow package formation records review candidates but owns no orchestration transition.
        if (!publicDemoExecutionProfile)
            registrationOrder.Add(880, () => registrations.AddHostedService<ReviewPackageFormationHostedService>());
    }
}
