namespace AgentStudio.TeamMembers;

/// <summary>
/// AGT-4965: team archive, figures per team version and the Organisation department.
/// Kept apart from <see cref="TeamMembersRegistration"/> so feature additions do not
/// pile onto one registry file (scripts/registry-hotspots.py).
/// </summary>
internal static class TeamEvaluationRegistration
{
    internal static void AddTeamEvaluation(
        this IServiceCollection registrations,
        bool publicDemoExecutionProfile,
        StartupServiceRegistrationOrder registrationOrder)
    {
        registrations.AddSingleton<TeamArchiveStore>();
        registrations.AddSingleton<TeamEvaluationService>();
        registrations.AddSingleton<OrganisationDepartment>();
        if (!publicDemoExecutionProfile)
            registrationOrder.Add(1438, () => registrations.AddHostedService<OrganisationWorker>());
    }
}
