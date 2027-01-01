internal static class HostServiceRegistration
{
    internal static void AddHostServices(
        this IServiceCollection registrations,
        IConfiguration configuration,
        StartupServiceRegistrationOrder registrationOrder)
    {
        registrationOrder.Add(65, () => registrations.AddTaskServerPlaneProxy(configuration));
        registrations.AddMemoryCache(options => options.SizeLimit = 64 * 1024 * 1024);
        registrations.AddSingleton<OrchestratorContextHubBroadcaster>();
        registrations.AddSingleton<StructureHubBroadcaster>();

        registrations.AddHttpContextAccessor();
        registrationOrder.Add(1570, () => registrations.AddHostedService<HostQuotaSyncService>());
        registrations.AddSingleton<CodexRunsPerSignInSyncService>();
        registrationOrder.Add(1571, () => registrations.AddHostedService(
            services => services.GetRequiredService<CodexRunsPerSignInSyncService>()));

        // Bridges TaskChangeNotifier + TaskTransitionService move events onto TaskHub
        // (jobCreated / jobUpdated / jobMoved / jobDeleted / jobsReordered /
        // jobsBulkChanged). Resolved + move-source-attached during startup wiring
        // below so the notifier subscriptions are live before the first mutation.
        registrations.AddSingleton<TaskHubBroadcaster>();
        registrations.AddSingleton<WorkbenchHubBroadcaster>();
        registrations.AddSingleton<GitStateHubBroadcaster>();
    }
}
