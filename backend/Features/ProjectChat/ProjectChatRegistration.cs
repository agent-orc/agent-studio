namespace AgentStudio.ProjectChat;

internal static class ProjectChatRegistration
{
    internal static void AddProjectChat(this IServiceCollection registrations, StartupServiceRegistrationOrder registrationOrder)
    {
        registrations.AddSingleton<ProjectChatStore>();
        registrations.AddSingleton<ProjectChatIndex>();
        registrations.AddSingleton<ProjectChatMigration>();
        registrationOrder.Add(290, () => registrations.AddHostedService<ProjectChatStartupService>());
    }
}
