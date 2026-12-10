namespace AgentStudio.Readiness;

internal static class ReadinessRegistration
{
    internal static void AddReadiness(this IServiceCollection registrations, StartupServiceRegistrationOrder registrationOrder)
    {
        // AGT-3412: the readiness report of the operations page and the move tool.
        registrations.AddSingleton<IReadinessGit, ProcessReadinessGit>();
        registrations.AddSingleton<ReadinessGitFacts>();
        registrations.AddSingleton<ServerReadinessCollector>();
        registrations.AddSingleton(sp => new ServerReadinessMonitor(
            sp.GetRequiredService<ServerReadinessCollector>().CollectAsync,
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<ServerReadinessMonitor>>()));
        registrationOrder.Add(1020, () => registrations.AddHostedService(sp => sp.GetRequiredService<ServerReadinessMonitor>()));
    }
}
