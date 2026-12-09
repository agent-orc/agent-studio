namespace AgentStudio.Secrets;

internal static class SecretsRegistration
{
    internal static void AddSecrets(this IServiceCollection registrations, StartupServiceRegistrationOrder registrationOrder)
    {
        registrations.AddSingleton<IKeyEncryptionKeySource, ConfiguredKeyEncryptionKeySource>();
        registrationOrder.Add(140, () =>
        {
            registrations.AddHttpClient("secret-external", client => client.Timeout = TimeSpan.FromSeconds(10))
                .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
        });
        registrations.AddSingleton<BuiltInSecretStore>();
        registrations.AddSingleton<SecretBackendSettings>();
        registrations.AddSingleton<ScopedSecretStore>();
        registrations.AddSingleton<ISecretStore>(sp => sp.GetRequiredService<ScopedSecretStore>());
        registrations.AddSingleton<SecretAuditLog>();
        registrations.AddSingleton<SecretValueScrubber>();
        registrations.AddSingleton<ISecretProvider, SecretProvider>();
        registrations.AddSingleton<SecretProjectKeys>();
        registrations.AddSingleton<ProjectSecretBindings>();
        registrations.AddSingleton<ISecretWorkloadLeases, SecretWorkloadLeases>();
    }
}
