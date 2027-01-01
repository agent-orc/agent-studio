namespace AgentStudio.Projects;

internal static class ProjectsRegistration
{
    internal static void AddProjects(
        this IServiceCollection registrations,
        IConfiguration hostConfiguration,
        IHostEnvironment hostEnvironment,
        bool publicDemoExecutionProfile,
        StartupServiceRegistrationOrder registrationOrder)
    {
        registrations.AddSingleton<EnvironmentFlowService>();
        registrations.AddSingleton<ProjectThroughputService>();
        registrations.AddSingleton<ProjectCycleTimeService>();
        registrations.AddSingleton<ProjectBugsService>();
        // AGT-4740: run-time breakdowns are computed once per attempt and kept in local state.
        registrations.AddSingleton(sp => new AgentStudio.Projects.RunTimeStore(
            AgentStudio.Gates.BatchGateStorageRoot.ForInstance(
                hostEnvironment.ContentRootPath, hostConfiguration["TaskRepository"], "run-time")));
        // AGT-5769: the tool-use digest is computed beside the run-time breakdown, in its own store.
        // RunTimeRecorder picks up both this store and SecretValueScrubber (registered in
        // SecretsRegistration) through its optional constructor parameters.
        registrations.AddSingleton(sp => new AgentStudio.Projects.ToolUseDigestStore(
            AgentStudio.Gates.BatchGateStorageRoot.ForInstance(
                hostEnvironment.ContentRootPath, hostConfiguration["TaskRepository"], "tool-use-digest"),
            sp.GetRequiredService<TimeProvider>()));
        registrations.AddSingleton(sp => new AgentStudio.TeamMembers.ToolUseFindingLedger(
            AgentStudio.Gates.BatchGateStorageRoot.ForInstance(
                hostEnvironment.ContentRootPath, hostConfiguration["TaskRepository"], "tool-use-findings"),
            sp.GetRequiredService<AgentStudio.Infrastructure.Persistence.IAtomicJsonFileWriter>()));
        registrations.AddSingleton<AgentStudio.Projects.RunTimeRecorder>();
        registrationOrder.Add(280, () => registrations.AddHostedService(sp => sp.GetRequiredService<AgentStudio.Projects.RunTimeRecorder>()));
        registrations.AddSingleton<AgentStudio.Projects.ProjectRunTimeService>();
        registrations.AddSingleton(sp => new DailyUseStore(
            AgentStudio.Gates.BatchGateStorageRoot.ForInstance(
                hostEnvironment.ContentRootPath, hostConfiguration["TaskRepository"], "daily-use"),
            sp.GetRequiredService<AgentStudio.Infrastructure.Persistence.IAtomicJsonFileWriter>()));
        if (!publicDemoExecutionProfile)
            registrationOrder.Add(281, () => registrations.AddHostedService<DailyUseWorker>());
        registrations.AddSingleton<ProjectVisualEvidenceService>();
        registrations.AddSingleton<ProjectDeploymentSummaryService>();
        registrations.AddSingleton<ProjectEnvironmentService>();
        registrations.AddSingleton<IHostedVolumeBackupEngine>(sp =>
            sp.GetRequiredService<IConfiguration>()["HostedData:LocalVolumeRoot"] is { Length: > 0 } root
                ? new LocalHostedVolumeBackupEngine(root, Path.Combine(
                    sp.GetRequiredService<IConfiguration>()["TaskRepository"] ?? throw new InvalidOperationException("TaskRepository is required."),
                    "hosted-volume-archives"), sp.GetRequiredService<ILogger<LocalHostedVolumeBackupEngine>>(),
                    sp.GetRequiredService<TimeProvider>())
                : new UnboundHostedVolumeBackupEngine());
        registrations.AddSingleton<HostedVolumeBackupService>();
        registrations.AddSingleton<ManagedDatabaseCredentials>();
        registrations.AddSingleton<ManagedDatabaseAlerts>();
        registrations.AddSingleton<ManagedDatabaseMetrics>();
        if (!publicDemoExecutionProfile && !hostEnvironment.IsEnvironment("Test") && !hostEnvironment.IsEnvironment("Testing"))
            registrationOrder.Add(350, () => registrations.AddHostedService<HostedVolumeBackupWorker>());
        if (hostConfiguration.GetValue<bool?>("Telemetry:Enabled") == false)
            registrations.AddSingleton<IOperationsTelemetryReader,
                UnavailableOperationsTelemetryReader>();
        else
            registrations.AddSingleton<IOperationsTelemetryReader,
                StoreOperationsTelemetryReader>();
        registrations.AddSingleton<ProjectOperationsService>();
        registrations.AddSingleton<ProjectPipelineDefinitionService>();
        // IP-14: environment health checks run here, in the control plane, not on the app host.
        registrationOrder.Add(420, () =>
        {
            registrations.AddHttpClient(NetworkHealthCheckProbe.HttpClientName, client =>
            {
                // The probe applies the per-check timeout on the injected clock.
                client.Timeout = Timeout.InfiniteTimeSpan;
                client.DefaultRequestHeaders.UserAgent.ParseAdd("AgentStudio-HealthCheck/1.0");
            }).ConfigurePrimaryHttpMessageHandler(services =>
                // Refuses loopback, link-local, metadata and (without the environment's opt-in) private addresses.
                services.GetRequiredService<HealthCheckConnector>().CreateHandler());
        });
        registrations.AddSingleton(_ => new HealthCheckConnector());
        registrations.AddSingleton<IHealthCheckProbe, NetworkHealthCheckProbe>();
        registrations.AddSingleton<HealthCheckStore>();
        registrations.AddSingleton<IncidentActions>();
        registrations.AddSingleton<TelemetryAlertReader>();
        registrations.AddSingleton<HealthAlerts>();
        registrations.AddSingleton<IHealthIncidentContext, HealthIncidentContextReader>();
        registrationOrder.Add(430, () =>
        {
            registrations.AddHttpClient(IncidentWebhookService.HttpClientName, client =>
            {
                client.Timeout = Timeout.InfiniteTimeSpan;
            }).ConfigurePrimaryHttpMessageHandler(services =>
                services.GetRequiredService<HealthCheckConnector>().CreateHandler());
        });
        registrations.AddSingleton<IncidentWebhookService>();
        registrations.AddSingleton<EnvironmentHealthService>();
        // Test hosts never probe the addresses their fixture declarations name.
        if (!publicDemoExecutionProfile && !hostEnvironment.IsEnvironment("Test") && !hostEnvironment.IsEnvironment("Testing"))
            registrationOrder.Add(440, () => registrations.AddHostedService<EnvironmentHealthWorker>());
        registrations.AddSingleton<ProjectDeploymentCompiler>();
        registrations.AddSingleton<ProjectSettingsService>();
        registrations.AddSingleton(sp => new StepRouteWriter(sp.GetRequiredService<ProjectSettingsService>(), project =>
        {
            if (AgentStudio.Host.TaskServerPlaneProxy.IsConfigured(sp.GetRequiredService<IConfiguration>())) return;
            ProjectSettingsEndpoints.ReplanQueuedReviewAttempts(project, sp.GetRequiredService<ProjectSettingsService>(),
                sp.GetRequiredService<AgentStudio.Registry.ProjectRegistry>(), sp.GetRequiredService<AgentStudio.Git.GitService>(),
                sp.GetRequiredService<AgentStudio.Review.RemoteReviewPlanBuilder>(),
                sp.GetRequiredService<AgentStudio.Runner.ReviewAttemptTaskLifecycleService>());
        }));
        registrations.AddSingleton<HostedGit.HostedGitRepository>();
        registrations.AddSingleton<ProjectRepositoryVisibility>();
        registrations.AddSingleton<ProjectRepositoryVisibilitySync>();
        if (!publicDemoExecutionProfile)
            registrationOrder.Add(1009, () => registrations.AddHostedService<SettingEffectRetry>());
        registrationOrder.Add(1010, () => registrations.AddHostedService(sp => sp.GetRequiredService<ProjectRepositoryVisibilitySync>()));
        registrations.AddSingleton<ProjectDefinitionProposalService>();
    }
}
