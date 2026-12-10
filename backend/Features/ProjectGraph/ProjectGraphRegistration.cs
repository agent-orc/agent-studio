namespace AgentStudio.ProjectGraph;

internal static class ProjectGraphRegistration
{
    internal static void AddProjectGraph(this IServiceCollection registrations)
    {
        registrations.AddSingleton<ProjectGraphDiscoveryService>();
    }
}
