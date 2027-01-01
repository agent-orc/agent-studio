namespace AgentStudio.Milestones;

internal static class MilestonesRegistration
{
    internal static void AddMilestones(this IServiceCollection registrations)
    {
        registrations.AddSingleton<MilestoneStore>();
        registrations.AddSingleton<IMilestoneCardUsage, MilestoneCardUsage>();
        registrations.AddSingleton<MilestoneService>();
        registrations.AddSingleton<AgentStudio.Goals.IGoalChronicle, MilestoneGoalChronicle>();
    }
}
