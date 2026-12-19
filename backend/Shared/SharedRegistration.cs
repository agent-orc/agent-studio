namespace AgentStudio.Shared;

internal static class SharedRegistration
{
    internal static void AddShared(this IServiceCollection registrations)
    {
        registrations.AddSingleton<AgentStudio.Shared.ITaskScanner>(sp => sp.GetRequiredService<TaskScannerService>());

        // AGT-4796: one byte budget for the parsed timeline and orchestrator journal tails.
        registrations.AddSingleton<AgentStudio.Shared.AppendOnlyLogCache>();
    }
}
