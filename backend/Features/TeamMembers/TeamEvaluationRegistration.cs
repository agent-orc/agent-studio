namespace AgentStudio.TeamMembers;

/// <summary>
/// AGT-4965: team archive, figures per team version and the Organisation department.
/// AGT-4978: the effect of each watched change, measured before and after.
/// AGT-4979: the optional comparison run of a prompt or skill change.
/// AGT-4980: the Organisation department's expected effect, verdict and revert proposal.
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
        registrations.AddSingleton<ChangeEffectService>();
        registrations.AddSingleton<ChangeComparisonCases>();
        registrations.AddSingleton<IChangeComparisonModel, CliChangeComparisonModel>();
        registrations.AddSingleton<ChangeComparisonService>();
        registrations.AddSingleton<OrganisationChangeWatch>();
        if (!publicDemoExecutionProfile)
        {
            registrationOrder.Add(1438, () => registrations.AddHostedService<OrganisationWorker>());
            registrationOrder.Add(1439, () => registrations.AddHostedService<ChangeEffectWorker>());
        }
    }
}
