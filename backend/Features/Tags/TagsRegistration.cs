namespace AgentStudio.Tags;

internal static class TagsRegistration
{
    internal static void AddTags(
        this IServiceCollection registrations,
        IHostEnvironment hostEnvironment,
        bool publicDemoExecutionProfile,
        StartupServiceRegistrationOrder registrationOrder)
    {
        registrations.AddSingleton<TagRegistryService>();
        registrations.AddSingleton<ITagMaintenanceWorkspace, TagMaintenanceWorkspace>();
        registrations.AddSingleton<ITagMaintenanceSynthesis, TagMaintenanceSynthesis>();
        registrations.AddSingleton<ITagGoldenSetClassifier, TagGoldenSetClassifier>();
        registrations.AddSingleton<TagGoldenSetEvaluator>();
        registrations.AddSingleton<TagMaintenanceService>();
        registrations.AddSingleton<IAutoTagClassifier, AutoTagClassifier>();
        registrations.AddSingleton<AutoTaggingService>();
        registrations.AddSingleton<AutoTagCreationWorker>();
        registrations.AddSingleton<AutoTagBackfillQueue>();
        if (!hostEnvironment.IsEnvironment("Test") && !hostEnvironment.IsEnvironment("Testing"))
        {
            registrationOrder.Add(760, () =>
            {
                registrations.AddHostedService(sp => sp.GetRequiredService<AutoTagCreationWorker>());
                registrations.AddHostedService(sp => sp.GetRequiredService<AutoTagBackfillQueue>());
            });
        }
        if (!publicDemoExecutionProfile)
            registrationOrder.Add(770, () => registrations.AddHostedService<TagMaintenanceWorker>());

        // AGT-2803: the classification vocabulary. The areas registry merges the
        // product defaults with the project additions from the workspace project
        // settings; the glossary service owns the area's wiki page; the Dossier tag
        // writer is the descriptor's tags[] boundary.
        registrations.AddSingleton<AreaRegistryService>();
        registrations.AddSingleton<AreaGlossaryService>();
    }
}
