namespace AgentStudio.Projection;

internal static class ProjectionRegistration
{
    internal static void AddProjection(
        this IServiceCollection registrations,
        IConfiguration hostConfiguration,
        StartupServiceRegistrationOrder registrationOrder)
    {
        var projectionCacheSize = int.TryParse(hostConfiguration["ConversationProjection:CacheSize"], out var pcs) ? pcs : 50;
        registrations.AddSingleton(new ConversationCache(projectionCacheSize));
        registrations.AddSingleton<IConversationEventSource, CliOutputSource>();
        registrations.AddSingleton<IConversationEventSource, OrchestratorSource>();
        registrations.AddSingleton<IConversationEventSource, AutoReviewSource>();
        registrations.AddSingleton<IConversationEventSource, RunnerEventSource>();
        registrations.AddSingleton<IConversationEventSource, SystemEventSource>();
        registrations.AddSingleton<ConversationProjector>();
        registrations.AddSingleton<SourceWatcher>();
        registrationOrder.Add(1610, () => registrations.AddHostedService(sp => sp.GetRequiredService<SourceWatcher>()));
    }
}
