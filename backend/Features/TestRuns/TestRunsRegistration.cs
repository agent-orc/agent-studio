namespace AgentStudio.TestRuns;

internal static class TestRunsRegistration
{
    internal static void AddTestRuns(this IServiceCollection registrations)
    {
        registrations.AddSingleton<TestRunStore>();
        registrations.AddSingleton<TestRunService>();
    }
}
