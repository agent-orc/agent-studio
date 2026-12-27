namespace AgentStudio.Improvements;

internal static class ImprovementsRegistration
{
    internal static void AddImprovements(
        this IServiceCollection registrations,
        IConfiguration hostConfiguration,
        IHostEnvironment hostEnvironment,
        bool underTestHost,
        bool publicDemoExecutionProfile,
        StartupServiceRegistrationOrder registrationOrder)
    {
        registrations.AddSingleton(_ => new ImprovementLossStore(BatchGateStorageRoot.ForInstance(
            hostEnvironment.ContentRootPath, hostConfiguration["TaskRepository"], "improvement-losses")));
        registrations.AddSingleton<ImprovementLossService>();
        registrations.AddSingleton<ImprovementLiveTimes>();
        registrations.AddSingleton<ImprovementEffectService>();
        if (!publicDemoExecutionProfile && !underTestHost)
            registrationOrder.Add(285, () => registrations.AddHostedService<ImprovementLossRecorder>());
    }
}
