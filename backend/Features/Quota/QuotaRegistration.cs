namespace AgentStudio.Quota;

internal static class QuotaRegistration
{
    internal static void AddQuota(this IServiceCollection registrations, IConfiguration hostConfiguration)
    {
        registrations.AddSingleton<WorkspaceQuotaService>();
        registrations.AddSingleton<RunnerSignInRegistry>();
        registrations.AddSingleton(new AgentStudio.TaskServer.Contracts.HostQuotaCoordinator(
            hostConfiguration.GetValue<int?>("Quota:TtlSeconds")
            ?? AgentStudio.TaskServer.Contracts.HostQuotaCoordinator.DefaultTtlSeconds));
    }
}
