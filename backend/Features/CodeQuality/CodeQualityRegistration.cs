namespace AgentStudio.CodeQuality;

internal static class CodeQualityRegistration
{
    internal static void AddCodeQuality(this IServiceCollection registrations)
    {
        registrations.AddSingleton(sp => new CodeQualityStore(
            Gates.BatchGateStorageRoot.ForInstance(sp.GetRequiredService<IHostEnvironment>().ContentRootPath,
                sp.GetRequiredService<IConfiguration>()["TaskRepository"], "code-quality"),
            sp.GetRequiredService<TimeProvider>()));
        registrations.AddSingleton<CodeQualityService>();
    }
}
