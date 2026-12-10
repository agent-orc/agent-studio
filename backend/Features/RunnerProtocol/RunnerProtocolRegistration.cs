namespace AgentStudio.RunnerProtocol;

internal static class RunnerProtocolRegistration
{
    internal static void AddRunnerProtocol(this IServiceCollection registrations)
    {
        registrations.AddSingleton<IntegrationLeaseService>();
        registrations.AddSingleton(sp => new RunLeaseService(
            sp.GetRequiredService<ILogger<RunLeaseService>>(),
            sp.GetRequiredService<AttemptAuthorityService>(), utcNow: null,
            sp.GetRequiredService<AgentStudio.Integration.IntegrationConflictOwnership>()));
    }
}
