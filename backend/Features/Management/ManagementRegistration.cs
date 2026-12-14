namespace AgentStudio.Management;

internal static class ManagementRegistration
{
    internal static void AddManagement(
        this IServiceCollection registrations,
        IHostEnvironment hostEnvironment,
        bool underTestHost,
        StartupServiceRegistrationOrder registrationOrder)
    {
        registrations.AddSingleton<ManagementService>();
        // AGT-3574: scheduled, encrypted installation backups with an off-host copy.
        registrations.AddSingleton<BackupWritePause>();
        registrations.AddSingleton<StudioBackupService>();
        registrationOrder.Add(180, () => registrations.AddHttpClient("studio-backup-target", client => client.Timeout = Timeout.InfiniteTimeSpan));
        if (!underTestHost && !hostEnvironment.IsEnvironment("Test") && !hostEnvironment.IsEnvironment("Testing"))
            registrationOrder.Add(190, () => registrations.AddHostedService<BackupHostedService>());
        registrations.AddSingleton<IProviderAuthProvisioner, SshProviderAuthProvisioner>();
        registrations.AddSingleton<IRunnerLinkProcessLauncher, RunnerLinkProcessLauncher>();
        registrations.AddSingleton<IRunnerLinkAudit, RunnerLinkAudit>();
        registrations.AddSingleton<LinkSupervisor>();
        registrationOrder.Add(200, () => registrations.AddHostedService(sp => sp.GetRequiredService<LinkSupervisor>()));
        registrations.AddSingleton<ICodexDeviceAuthTransport, SshCodexDeviceAuthTransport>();
        registrations.AddSingleton<IClaudeDeviceAuthTransport, SshClaudeDeviceAuthTransport>();
        registrations.AddSingleton<IProviderSignInAudit, ProviderSignInOperatorFeed>();
        registrations.AddSingleton<IProviderRenewalJournal, ProviderRenewalTaskServerJournal>();
        registrations.AddSingleton<CodexSignInCoordinator>();
        registrations.AddSingleton<ClaudeSignInCoordinator>();
        registrations.AddSingleton<MigrationStateStore>();
        registrations.AddSingleton<AgentStudio.TaskServer.Diagnostics.ManagedCpuSampler>();
        registrationOrder.Add(310, () => registrations.AddHttpClient("structure-registry", client => client.Timeout = TimeSpan.FromSeconds(10)));
        registrations.AddSingleton<StructureLibraryService>();
        // AGT-3954: the structure projection is cached and refreshed in the background;
        // requests and hub subscribers read it, hosts are never asked per request.
        registrations.AddSingleton<StructurePlacementSource>();
        registrations.AddSingleton<StudioSelfObserver>();
        registrations.AddSingleton<StructureDataLocationService>();
        registrations.AddSingleton<StructureHistoryBuffer>();
        registrations.AddSingleton<StructureRuntimeSampler>();
        registrations.AddSingleton<StructureReportCache>();
        registrations.AddSingleton<StructureSnapshotService>();
        registrationOrder.Add(320, () => registrations.AddHostedService(sp => sp.GetRequiredService<StructureSnapshotService>()));
        registrationOrder.Add(330, () => registrations.AddHostedService<StructureRegistryRefreshService>());
        registrations.AddSingleton<ProviderRejectionFleetService>();
    }
}
