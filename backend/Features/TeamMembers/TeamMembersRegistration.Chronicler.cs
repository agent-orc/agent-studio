namespace AgentStudio.TeamMembers;

internal static partial class TeamMembersRegistration
{
    // AGT-5025: the Chronicler proposes milestones; the team decides through the coordinator.
    private static void AddChronicler(this IServiceCollection registrations, bool publicDemoExecutionProfile,
        StartupServiceRegistrationOrder registrationOrder)
    {
        registrations.AddSingleton<IChroniclerTeam, ChroniclerTeam>();
        registrations.AddSingleton<IChroniclerTriggerSource, ChroniclerReleaseTriggers>();
        registrations.AddSingleton<IChroniclerTriggerSource, ChroniclerConceptTriggers>();
        registrations.AddSingleton<IChroniclerTriggerSource, ChroniclerGoalTriggers>();
        registrations.AddSingleton<Chronicler>();
        if (!publicDemoExecutionProfile)
            registrationOrder.Add(1445, () => registrations.AddHostedService<ChroniclerWorker>());
    }
}
