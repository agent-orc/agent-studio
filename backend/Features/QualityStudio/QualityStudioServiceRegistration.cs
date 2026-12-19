namespace AgentStudio.QualityStudio;

internal static class QualityStudioServiceRegistration
{
    internal static void AddQualityStudio(this IServiceCollection registrations, StartupServiceRegistrationOrder registrationOrder)
    {
        registrations.AddSingleton<QualityReleaseRangeVerdictClient>();
        registrationOrder.Add(960, () =>
        {
            registrations.AddHttpClient<QualityStudioRegistrationService>(client =>
                client.Timeout = TimeSpan.FromSeconds(8));
        });
        registrations.AddSingleton<QualityStudioRegistrationReconciler>();
        registrationOrder.Add(970, () => registrations.AddHostedService(sp => sp.GetRequiredService<QualityStudioRegistrationReconciler>()));
        registrations.AddSingleton<QualityStudioConnectionStore>();
        registrationOrder.Add(980, () => registrations.AddHttpClient("quality-studio-integration", client => client.Timeout = TimeSpan.FromSeconds(3)));
        registrations.AddSingleton<QualityStudioRevokeOutbox>();
        registrationOrder.Add(990, () => registrations.AddHostedService(sp => sp.GetRequiredService<QualityStudioRevokeOutbox>()));
        registrations.AddSingleton<QualityChangeReviewOutbox>();
        registrationOrder.Add(1000, () => registrations.AddHostedService(sp => sp.GetRequiredService<QualityChangeReviewOutbox>()));
    }
}
