namespace AgentStudio.Magazine;

internal static class MagazineRegistration
{
    internal static void AddMagazine(
        this IServiceCollection registrations,
        bool underTestHost,
        bool publicDemoExecutionProfile,
        StartupServiceRegistrationOrder registrationOrder)
    {
        registrations.AddSingleton<WeeklyIssueStore>();
        registrations.AddSingleton<WeeklyIssueEditor>();
        registrations.AddSingleton(sp => new DailyLeadArticle(
            sp.GetRequiredService<MagazineStore>(), sp.GetRequiredService<OperatorCoordinationStore>(),
            sp.GetRequiredService<ProjectRegistry>(), sp.GetRequiredService<DecisionDeskPersonSteps>(),
            sp.GetRequiredService<ILogger<DailyLeadArticle>>()));
        registrations.AddSingleton<WeeklyIssueService>();
        registrations.AddSingleton<PresenterDeckStore>();
        registrations.AddSingleton<PresenterDeckEditor>();
        registrations.AddSingleton<PresenterDeckService>();

        // MAG-1: magazine articles and their revisions under <TaskRepository>/.magazine.
        registrations.AddSingleton<MagazineStore>();
        registrations.AddSingleton<ModelCallUsageReports>();
        registrationOrder.Add(1200, () => registrations.AddHostedService(sp => sp.GetRequiredService<ModelCallUsageReports>()));
        registrations.AddSingleton<MagazineReadStateStore>();
        registrations.AddSingleton<MagazineOwnerNotifications>();
        registrations.AddSingleton<AcceptedResearchArticlePublisher>();
        if (!publicDemoExecutionProfile && !underTestHost)
            registrationOrder.Add(1210, () => registrations.AddHostedService<AcceptedResearchPublicationRecovery>());
    }
}
