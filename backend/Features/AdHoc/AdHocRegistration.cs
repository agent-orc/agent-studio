namespace AgentStudio.AdHoc;

internal static class AdHocRegistration
{
    internal static void AddAdHoc(this IServiceCollection registrations)
    {
        registrations.AddSingleton<AdHocUsageRecorder>();
    }
}
