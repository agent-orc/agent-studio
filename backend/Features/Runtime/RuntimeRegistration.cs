using AgentStudio.CliHosting.RuntimeAssets;


namespace AgentStudio.Runtime;

internal static class RuntimeRegistration
{
    internal static void AddRuntime(
        this IServiceCollection registrations,
        IConfiguration hostConfiguration,
        IHostEnvironment hostEnvironment)
    {
        // AGT-2826: the release this process runs is the reference every execution host
        // is compared against, so it is resolved once and shared by /api/system/version
        // and the host-release drift watchdog.
        registrations.AddSingleton(sp => BuildIdentity.Load(sp.GetRequiredService<IConfiguration>()));
        registrations.AddSingleton(sp => PublishedArtifactSha.Load(
            AppContext.BaseDirectory, sp.GetRequiredService<BuildIdentity>()));
        registrations.AddSingleton<ProductRuntimeEventStore>();
        registrations.AddSingleton(sp => new RuntimeAssetPublication(
            hostConfiguration["RuntimeCompatibility:ArtifactRoot"],
            AgentStudio.Gates.BatchGateStorageRoot.ForInstance(hostEnvironment.ContentRootPath,
                hostConfiguration["TaskRepository"], "runtime-compatibility-receipts"),
            ct => sp.GetRequiredService<AgentStudio.Integration.StudioRuntimeReaders>().ReadAsync(ct), typeof(Program).Assembly));
        registrations.AddSingleton<SkillReadinessService>();
    }
}
