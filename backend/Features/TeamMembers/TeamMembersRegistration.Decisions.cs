using AgentStudio.DecisionRecords;

namespace AgentStudio.TeamMembers;

internal static partial class TeamMembersRegistration
{
    // AGT-4982: decision flow in the team, read from the team file.
    private static void AddTeamDecisions(this IServiceCollection registrations) =>
        registrations.AddSingleton(sp => new TeamDecisionCoordinator(sp.GetRequiredService<StudioDecisionStore>(),
            sp.GetRequiredService<TeamDefinitionReader>(), sp.GetRequiredService<TimeProvider>(),
            sp.GetService<Func<AgentStudio.Cli.DistributionRoundService>>()));
}
