namespace AgentStudio.Orchestrator;

internal static class OrchestratorRegistration
{
    internal static void AddOrchestrator(
        this IServiceCollection registrations,
        bool publicDemoExecutionProfile,
        StartupServiceRegistrationOrder registrationOrder)
    {
        registrations.AddSingleton<LocalOrchestratorChatPersistence>();
        registrations.AddSingleton<TaskServerOrchestratorChatPersistence>();
        registrations.AddSingleton<IOrchestratorChatPersistence>(sp =>
            TaskServerPlaneProxy.IsConfigured(sp.GetRequiredService<IConfiguration>())
                ? sp.GetRequiredService<TaskServerOrchestratorChatPersistence>()
                : sp.GetRequiredService<LocalOrchestratorChatPersistence>());
        registrations.AddSingleton<OrchestratorContextDigestService>();
        registrations.AddSingleton<OrchestratorTaskPromptContextComposer>();
        registrations.AddSingleton<OrchestratorContextFocusResolver>();
        registrations.AddSingleton<OrchestratorWorkbenchPromptContextComposer>();
        registrations.AddSingleton<OrchestratorSessionRegistry>();
        if (!publicDemoExecutionProfile)
            registrationOrder.Add(300, () => registrations.AddHostedService<OrchestratorChatLegacyMigrationHostedService>());
        registrations.AddSingleton<OrchestratorTurnService>();
    }
}
