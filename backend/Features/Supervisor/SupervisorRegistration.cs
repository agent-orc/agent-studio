namespace AgentStudio.Supervisor;

internal static class SupervisorRegistration
{
    internal static void AddSupervisor(
        this IServiceCollection registrations,
        bool publicDemoExecutionProfile,
        StartupServiceRegistrationOrder registrationOrder)
    {
        registrations.AddSingleton<ProjectObservationService>();
        registrations.AddSingleton<SupervisorInterventionService>();
        registrationOrder.Add(780, () =>
        {
            if (!publicDemoExecutionProfile)
            {
                registrations.AddHostedService<HardHealthCheckHostedService>();
                registrations.AddHostedService<SoftReasoningHostedService>();
                registrations.AddHostedService<AutoInterventionHostedService>();
                registrations.AddHostedService<MetaCycleHostedService>();
                registrations.AddHostedService<OrchestratorPrepHostedService>();
                registrations.AddHostedService<ChatNoteHostedService>();
            }
        });
    }
}
