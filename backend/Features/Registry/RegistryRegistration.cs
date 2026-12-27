namespace AgentStudio.Registry;

internal static class RegistryRegistration
{
    internal static void AddRegistry(this IServiceCollection registrations, StartupServiceRegistrationOrder registrationOrder)
    {
        registrations.AddSingleton<LocalFirstRunRepositoryProbe>();
        registrations.AddSingleton<LocalFirstRunGitSetup>();
        registrations.AddSingleton<ProjectRepositoryAccess>();
        registrations.AddSingleton<ProjectServerCheckoutService>();

        // F45a: workspace / project registries + jobKey resolver. Additive layer;
        // not yet load-bearing for the existing lane-folder code paths (F45c).
        registrations.AddSingleton<WorkspaceRegistry>();
        registrations.AddSingleton<ProjectRegistry>();
        registrations.AddSingleton<ProjectCreationService>();
        registrationOrder.Add(220, () =>
        {
            registrations.AddHttpClient("github-project-provisioning", client => client.Timeout = TimeSpan.FromSeconds(30))
                .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
        });
        registrations.AddSingleton<IProvisioningCredentialSource,
            SecretProvisioningCredentialSource>();
        registrations.AddSingleton<IProjectRepositoryAppCoverage,
            ProjectRepositoryAppCoverage>();
        registrations.AddSingleton<IProjectRepositoryCheckout,
            GitProjectRepositoryCheckout>();
        registrations.AddSingleton<IProjectRepositoryProvisioner,
            GitHubProjectRepositoryProvisioner>();
        registrations.AddSingleton<ComponentRoutingService>();
        // AGT-1812: per-workspace default settings store + the two-tier orchestrator
        // resolver (project override -> workspace default -> platform constant default).
        registrations.AddSingleton<WorkspaceSettingsService>();
        registrations.AddSingleton<OrchestratorDefaultsProvider>();
    }
}
