namespace AgentStudio.Publishing;

internal static class PublishingRegistration
{
    internal static void AddPublishing(this IServiceCollection registrations, StartupServiceRegistrationOrder registrationOrder)
    {
        // PUB-1: read-only publish-target derivation (repo facts -> Hub badges + task
        // chips). PublishTargetService derives + caches per project; TaskPublishableService
        // folds the per-task chip signal onto accepted cards (O(projects), no per-card git).
        registrations.AddSingleton<PublishTargetService>();
        registrations.AddSingleton<TaskPublishableService>();
        registrations.AddSingleton<GitHubPublishClient>();
        registrations.AddSingleton<PublishActionService>();
        registrations.AddSingleton<IPublishEnvironmentReconciler>(sp =>
            sp.GetRequiredService<PublishActionService>());
        registrationOrder.Add(340, () => registrations.AddHostedService<PublishEnvironmentReconciliationService>());
    }
}
