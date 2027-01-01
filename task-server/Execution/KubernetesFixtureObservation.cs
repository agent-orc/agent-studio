namespace AgentStudio.TaskServer.Execution;

internal static class KubernetesFixtureObservation
{
    public static string? Failure(FixtureJob job, IReadOnlyList<FixturePod> pods, FixturePod? granted,
        bool schedulingExpired, bool activeExpired)
    {
        if (job.Deleting || granted?.Deleting == true) return "executor-lost: granted backend is being deleted";
        // A replacement may never acquire the authority of an evicted or lost Pod.
        var failed = granted ?? pods.FirstOrDefault(p => p.Phase is "Failed" or "Unknown"
            || p.Reason is "InvalidRuntimeClass" or "RuntimeClassNotFound" or "NodeLost" or "Evicted");
        if (failed?.Reason is "Evicted" or "NodeLost" or "Shutdown" or "InvalidRuntimeClass" or "RuntimeClassNotFound")
            return "executor-lost: " + failed.Reason;
        if (failed?.Phase is "Failed" or "Unknown")
            return "executor-lost: Pod " + failed.Phase + " " + failed.Reason;
        if (job.Condition is "Failed" or "FailureTarget") return "executor-lost: Job " + job.Reason;
        if (activeExpired && job.Condition != "Complete") return "executor-lost: active deadline exceeded";
        if (granted is null && schedulingExpired && job.Condition != "Complete")
            return "executor-lost: Pending scheduling or start grant deadline exceeded";
        return null;
    }
}
