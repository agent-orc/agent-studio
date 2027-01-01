namespace AgentStudio.TestRuns;

internal static class TestRunsRegistration
{
    internal static void AddTestRuns(this IServiceCollection registrations)
    {
        registrations.AddSingleton(sp => new FullCheckStore(Path.Combine(
            Gates.BatchGateStorageRoot.ForInstance(sp.GetRequiredService<IHostEnvironment>().ContentRootPath,
                sp.GetRequiredService<IConfiguration>()["TaskRepository"], "full-checks"), "history.sqlite"),
            sp.GetRequiredService<TimeProvider>()));
        registrations.AddSingleton<FullCheckRecorder>();
        registrations.AddSingleton<TestRunStore>();
        registrations.AddSingleton<TestRunService>();
    }
}
