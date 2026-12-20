using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Benchmarks;

internal sealed class BenchLimitEnforcer(ProjectRegistry projects, TaskScannerService scanner, ITokenAggregator tokens,
    ProjectSettingsService settings, TaskRunnerService runners, TaskMutationService mutations, RunLeaseService leases)
{
    internal void Start(string project)
    {
        settings.SetExecutionSettings(project, PickupModes.Auto, null);
        runners.SetMode(project, "auto-continuous", "Benchmark run started");
    }

    internal void Pause(string project)
    {
        if (settings.Get(project).PickupMode != PickupModes.Paused)
            settings.SetExecutionSettings(project, PickupModes.Paused, null);
        if (runners.GetStatus().Projects.TryGetValue(project, out var status) && status.Mode != "paused" && status.PendingMode != "paused")
            runners.SetMode(project, "paused", "Benchmark run stopped");
    }

    internal string? Observe(BenchRun run, DateTimeOffset now, bool fresh = false)
    {
        if (run.State != BenchRunStates.Running || run.ProjectId is not { } id
            || projects.FindById(id) is not { Archived: false } project) return null;
        // A token source failure must not prevent a wall-clock stop.
        if (BenchLimitPolicy.Reached(run, now, 0) is { } timedOut) return timedOut;
        var usage = fresh ? tokens.FreshProjectSummary(project.DisplayName, project.StorageLocation)
            : tokens.ProjectSummary(project.DisplayName, project.StorageLocation);
        return BenchLimitPolicy.Reached(run, now, usage.LifetimeTotalTokens);
    }

    internal bool Apply(BenchRun run)
    {
        var reason = BenchLimitPolicy.HoldReason(run.PendingLimit ?? run.State);
        if (reason is null) return false;
        if (run.ProjectId is not { } id || projects.FindById(id) is not { Archived: false } project) return false;

        // Pause automatic dispatch before parking cards. The card admission lock
        // protects each write against concurrent claims. Retry interrupted holds.
        Pause(project.DisplayName);
        var complete = true;
        foreach (var card in scanner.ScanAutomationJobsWithArchive(project.StorageLocation)
                     .Where(card => card.State == TaskStates.Ready && card.OperatorPark?.Reason != reason))
        {
            var result = mutations.SetOperatorPark(card.Id, card.WatchPath, reason, "Benchmark",
                current => TaskCrudEndpoints.LiveRun(current, runners, leases), readyOnly: true);
            if (result.Status is OperatorParkStatus.WriteFailed or OperatorParkStatus.Busy or OperatorParkStatus.RunLive)
                complete = false;
        }
        return complete;
    }
}

internal sealed class BenchLimitWorker(BenchRunService runs, ILogger<BenchLimitWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        try
        {
            do
            {
                try { await runs.SweepAsync(stoppingToken); }
                catch (Exception error) when (!stoppingToken.IsCancellationRequested)
                {
                    logger.LogWarning("Benchmark sweep failed ({FailureType})", error.GetType().Name);
                }
            } while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        finally { await runs.DrainAsync(); }
    }
}
