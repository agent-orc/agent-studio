namespace AgentStudio.Wiki;

internal static class WikiRegistration
{
    internal static void AddWiki(this IServiceCollection registrations)
    {
        registrations.AddSingleton<WikiMaintenancePostStepRunner>();
        registrations.AddSingleton<WikiLearningsPostStepRunner>();
        // Opt-in AGENTS.md <-> wiki designated-topics sync (AGT-1782): keeps the
        // designated-topic pointers consistent and collects each topic's current state.
        // Injected into the review orchestrator; default-OFF per project.
        registrations.AddSingleton<AgentsWikiSyncPostStepRunner>();
        registrations.AddSingleton<WikiTaskCrossReferenceService>();
    }
}
