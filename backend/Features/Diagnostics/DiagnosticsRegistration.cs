namespace AgentStudio.Diagnostics;

internal static class DiagnosticsRegistration
{
    internal static void AddDiagnostics(this IServiceCollection registrations, bool publicDemoExecutionProfile,
        StartupServiceRegistrationOrder registrationOrder)
    {
        // AGT-3369: a timer tick that runs late is the API's own view of a GC pause
        // or a starved thread pool; Operations reads the stalls it records.
        registrations.AddSingleton<ApiStallDetector>();
        registrationOrder.Add(80, () => registrations.AddHostedService(sp => sp.GetRequiredService<ApiStallDetector>()));
        registrationOrder.Add(120, () => registrations.AddHostedService<LastSeenPersistenceService>());
        // AGT-4739: per-route call counts by caller class, seeded once from the audit log.
        registrations.AddSingleton<RouteUsageStore>();
        registrations.AddSingleton<RouteTemplateResolver>();
        registrations.AddSingleton<RouteUsageReportBuilder>();
        registrationOrder.Add(130, () => registrations.AddHostedService<RouteUsageService>());

        registrations.AddSingleton(sp => ApiLatencyOptions.FromConfiguration(sp.GetRequiredService<IConfiguration>()));
        registrations.AddSingleton<ApiLatencyStore>();
        registrations.AddSingleton<ApiLatencyMonitor>();
        registrationOrder.Add(511, () => registrations.AddHostedService(sp => sp.GetRequiredService<ApiLatencyMonitor>()));

        // AGT-3866: every disk-pressure consumer measures through this probe. The
        // process default is the real file system; test projects pin it at module load.
        registrations.AddSingleton<AgentStudio.TaskServer.Contracts.IHostFilesystemProbe>(
            _ => AgentStudio.TaskServer.Contracts.HostFilesystemProbes.Default);

        // AGT-4651: periodic census of the largest long-lived collections per owner,
        // so slow heap growth names its owner in the backend log.
        registrations.AddSingleton<MemoryFootprintCensus>();
        registrations.AddSingleton<MemoryFootprintCensusService>();
        registrationOrder.Add(500, () => registrations.AddHostedService(sp => sp.GetRequiredService<MemoryFootprintCensusService>()));
        // AGT-4744: warns at 70 % of the API's memory limit, before an OutOfMemoryException.
        registrations.AddSingleton<ApiMemoryMonitor>();
        // AGT-4798: the byte-budgeted caches the memory monitor reports (ApiMemory:CacheBudgets).
        registrations.AddSingleton<IApiBudgetedCache>(sp => sp.GetRequiredService<GitService>());
        registrations.AddSingleton<IApiBudgetedCache>(sp => sp.GetRequiredService<BoardReadConcurrencyGate>());
        registrations.AddSingleton<IApiBudgetedCache>(sp => sp.GetRequiredService<AgentStudio.Search.GlobalSearchIndexes>());
        registrationOrder.Add(510, () => registrations.AddHostedService(sp => sp.GetRequiredService<ApiMemoryMonitor>()));
        registrations.AddSingleton<RunnerEventJournal>();
        // AGT-5350: outage records of the Studio outage watch and Studio host service reports.
        registrations.AddSingleton<AgentStudio.Diagnostics.HostRecovery.HostRecoveryStore>();
        // AGT-5639: the speed of the main pages after each deploy of Studio.
        registrations.AddSingleton<AgentStudio.StudioData.IStudioDataValidator, PageSpeedDataValidator>();
        registrations.AddSingleton<PageSpeedHistory>();
        registrations.AddSingleton<IPageSpeedBrowser, CheckoutPageSpeedBrowser>();
        registrations.AddSingleton(sp => new PageSpeedService(sp.GetRequiredService<IConfiguration>(),
            sp.GetRequiredService<PageSpeedHistory>(), sp.GetRequiredService<IPageSpeedBrowser>(),
            () => sp.GetRequiredService<AgentStudio.Deploy.DeployRecordStore>().Records(),
            () => sp.GetRequiredService<TaskScannerService>().TryGetPublishedBoard()?.Live,
            () => sp.GetRequiredService<AgentStudio.Registry.ProjectRegistry>()
                .FindByIdOrDisplayName(sp.GetRequiredService<AgentStudio.Deploy.InstanceDeployService>().SourceProject)?.Id,
            sp.GetRequiredService<AgentStudio.Security.AccessSecurityStore>(), sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<PageSpeedService>>()));
        registrationOrder.Add(1405, () => registrations.AddSingleton<AgentStudio.Operator.IOperatorDecisionFactSource, PageSpeedFactSource>());
        if (!publicDemoExecutionProfile)
            registrationOrder.Add(1452, () => registrations.AddHostedService<PageSpeedWorker>());
        registrations.AddSingleton<FilesystemLayerSnapshotService>();
        registrations.AddSingleton(sp => new ArtifactUploadAfterSettlementSensor(
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<AgentStudio.Integration.IArtifactUploadAfterSettlementAlarm>(),
            sp.GetService<V1ReviewExecutorRegistry>()));
    }
}
