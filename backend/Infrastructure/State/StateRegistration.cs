namespace AgentStudio.Infrastructure.State;

internal static class StateRegistration
{
    internal static void AddState(this IServiceCollection registrations)
    {
        registrations.AddSingleton<AgentStudio.Infrastructure.State.SupervisorAdvisoryStore>();
        registrations.AddSingleton<AgentStudio.Infrastructure.State.SupervisorInterventionStore>();
    }
}
