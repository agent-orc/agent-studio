using AgentStudio.Git;
using AgentStudio.Registry;
using AgentStudio.Tasks;

namespace AgentStudio.StudioData;

internal static class StudioProjectDataRegistration
{
    /// <summary>AGT-4983: goals and rules for agents per project in the installation data repository.</summary>
    internal static void AddStudioProjectData(
        this IServiceCollection registrations,
        bool publicDemoExecutionProfile,
        StartupServiceRegistrationOrder registrationOrder)
    {
        registrations.AddSingleton<IStudioDataValidator, GoalDataValidator>();
        registrations.AddSingleton<IStudioDataValidator, RuleDataValidator>();
        registrations.AddSingleton<IStudioDataValidator, GoalsAndRulesMigrationValidator>();
        // AGT-5165: chat artifacts, one immutable version per folder, served from a read cache.
        registrations.AddSingleton<IStudioDataValidator, ChatArtifactMetaValidator>();
        registrations.AddSingleton(sp => new ChatArtifactStore(sp.GetRequiredService<StudioDataRepository>(),
            sp.GetRequiredService<ProjectRegistry>(), sp.GetRequiredService<ILogger<ChatArtifactStore>>()));
        registrations.AddSingleton(sp => new StudioProjectData(sp.GetRequiredService<StudioDataRepository>(),
            sp.GetRequiredService<ProjectRegistry>(), sp.GetRequiredService<TaskScannerService>(),
            sp.GetRequiredService<GitService>(), sp.GetRequiredService<ManagedRepositoryMutationService>(),
            sp.GetRequiredService<ILogger<StudioProjectData>>()));
        if (!publicDemoExecutionProfile)
            registrationOrder.Add(1437, () => registrations.AddHostedService<StudioProjectDataWorker>());
    }
}
