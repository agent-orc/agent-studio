namespace AgentStudio.GitHubApp;

internal static class GitHubAppRegistration
{
    internal static void AddGitHubApp(this IServiceCollection registrations, StartupServiceRegistrationOrder registrationOrder)
    {
        // Redirects stay off: a followed request would lose or leak its App identity.
        registrationOrder.Add(150, () =>
        {
            registrations.AddHttpClient("github-app", client => client.Timeout = TimeSpan.FromSeconds(20))
                .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
        });
        registrations.AddSingleton<AgentStudio.TaskServer.Contracts.GitHubApp.IGitHubAppVault>(sp =>
            new SecretProviderGitHubAppVault(
                sp.GetRequiredService<ISecretProvider>(), sp.GetRequiredService<AccessSecurityStore>().SecurityFolder));
        registrations.AddSingleton<AgentStudio.TaskServer.Contracts.GitHubApp.IRegisteredRepositoryCatalog,
            ProjectRegistryRepositoryCatalog>();
        registrations.AddSingleton(sp => new AgentStudio.TaskServer.Contracts.GitHubApp.HostedRepositoryCredentials(
            sp.GetRequiredService<IConfiguration>()["HostedGit:BaseUrl"],
            sp.GetRequiredService<IConfiguration>()["HostedGit:KeyFile"], sp.GetRequiredService<TimeProvider>(), createKey: true));
        registrations.AddSingleton(sp => new AgentStudio.TaskServer.Contracts.GitHubApp.GitHubAppBroker(
            new AgentStudio.TaskServer.Contracts.GitHubApp.GitHubAppClient(
                sp.GetRequiredService<IHttpClientFactory>().CreateClient("github-app"), sp.GetRequiredService<TimeProvider>()),
            sp.GetRequiredService<AgentStudio.TaskServer.Contracts.GitHubApp.IGitHubAppVault>(),
            sp.GetRequiredService<AgentStudio.TaskServer.Contracts.GitHubApp.IRegisteredRepositoryCatalog>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<AgentStudio.TaskServer.Contracts.GitHubApp.HostedRepositoryCredentials>()));
        registrations.AddSingleton(sp => new GitHubAppHostKeys(
            sp.GetRequiredService<AccessSecurityStore>().SecurityFolder));
        registrations.AddSingleton<ICredentialLifecycleNotifier, CredentialLifecycleNotifier>();
        registrations.AddSingleton(sp => new CredentialLifecycleMonitor(
            Path.Combine(sp.GetRequiredService<AccessSecurityStore>().SecurityFolder, "credential-lifecycle.json"),
            sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ICredentialLifecycleNotifier>()));
        registrations.AddSingleton(sp => new GitHubOperationReceiptStore(
            Path.Combine(sp.GetRequiredService<AccessSecurityStore>().SecurityFolder, "github-operation-receipts.json"),
            sp.GetRequiredService<TimeProvider>()));
        registrations.AddSingleton<CredentialInventoryService>();
        // Credential workers start before Git-using workers. Integration waits
        // for the first App tokens without blocking host startup.
        registrationOrder.Add(160, () => registrations.AddHostedService<CredentialLifecycleHostedService>());
        registrations.AddSingleton<GitHubAppHostCredentialReadiness>();
        registrationOrder.Add(170, () => registrations.AddHostedService<GitHubAppHostCredentialService>());
    }
}
