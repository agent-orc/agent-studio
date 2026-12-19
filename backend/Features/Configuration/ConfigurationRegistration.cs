namespace AgentStudio.Configuration;

internal static class ConfigurationRegistration
{
    internal static void AddConfiguration(this IServiceCollection registrations)
    {
        registrations.AddSingleton<OrchestratorConfigService>();
        registrations.AddSingleton<WorkspaceManagementService>();
    }
}
