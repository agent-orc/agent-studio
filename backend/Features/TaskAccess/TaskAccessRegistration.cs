namespace AgentStudio.TaskAccess;

internal static class TaskAccessRegistration
{
    internal static void AddTaskAccess(this IServiceCollection registrations)
    {
        // TaskAccess layer (ADR-0024 phase 2-4): the typed façade in front of
        // TaskScannerService / TaskMutationService / TaskStateMachine /
        // TaskTransitionService. Outside callers (endpoints, runner, supervisor)
        // resolve ITaskAccess so the lane-folder shape stays inside this layer.
        registrations.AddSingleton<TaskAccessService>();
        registrations.AddSingleton<ITaskAccess>(sp =>
            sp.GetRequiredService<TaskAccessService>());
        registrations.AddSingleton<ITaskAccessHost>(sp =>
            sp.GetRequiredService<TaskAccessService>());
    }
}
