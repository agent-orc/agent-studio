using AgentStudio.Registry;
using AgentStudio.Runner;
using AgentStudio.RunnerProtocol;
using AgentStudio.Tasks;
using AgentStudio.Tokens;

namespace AgentStudio.Bench;

internal sealed class BenchRunLimits(BenchRunStore store, BenchRunService runs, ProjectRegistry projects,
    TaskScannerService scanner, ITokenAggregator tokens, TaskMutationService mutations,
    TaskRunnerService runners, RunLeaseService leases, ProjectSettingsService settings, TimeProvider clock, ILogger<BenchRunLimits> logger)
{
    internal void Sweep(CancellationToken ct)
    {
        foreach (var run in store.List())
        {
            ct.ThrowIfCancellationRequested();
            try { Enforce(run); }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Benchmark limit check failed for {RunId}", run.Id);
            }
        }
    }

    private void Enforce(BenchRun run)
    {
        if (runs.IsCreating(run.Id)) return;
        // The list may have been captured just before a creation finished.
        run = store.Find(run.Id) ?? run;
        var now = clock.GetUtcNow();
        var project = run.ProjectId is { } id ? projects.FindById(id)
            : projects.List().FirstOrDefault(item => item.DisplayName == run.ProjectName);
        if (run.State == BenchRunStates.Created)
        {
            run = run with { State = BenchRunStates.Failed, EndedAt = now, ProjectId = project?.Id,
                Failure = "Benchmark setup was interrupted." };
            store.Save(run);
        }
        var entry = project is { Archived: false }
            ? scanner.GetWatchPaths().FirstOrDefault(item => WatchPathComparison.PathsEqual(item.Path, project.StorageLocation))
            : null;

        if (run.State == BenchRunStates.Running)
        {
            var reached = BenchRunStates.Limit(run, 0, now);
            if (reached is null && entry is not null)
                reached = BenchRunStates.Limit(run, tokens.FreshProjectSummary(entry.Name, entry.Path, now.UtcDateTime).LifetimeTotalTokens, now);
            if (reached is not null)
            {
                run = run with { State = reached, EndedAt = now };
                // The limit is latched before attempting card writes, so a failed park
                // or restart cannot forget that the budget has been exhausted.
                store.Save(run);
                logger.LogInformation("Benchmark {RunId} reached {Limit}", run.Id, reached);
            }
        }

        if (entry is null) return;
        var reason = BenchRunStates.HoldReason(run.State);
        if (reason is null && run.State != BenchRunStates.Failed) return;
        // Drain automatic pickup using the existing project mode control.
        // The runner defers the mode change until live runs finish.
        if (ProjectExecutionPolicy.ResolvePickupMode(settings.Get(entry.Name)) != PickupModes.Paused)
        {
            settings.SetExecutionSettings(entry.Name, PickupModes.Paused, null);
        }
        var status = runners.GetPublishedStatus().Projects.GetValueOrDefault(entry.Name);
        if (status is { Mode: not "paused", PendingMode: not "paused" })
            runners.RequestModeChange(entry.Name, "paused", reason ?? "benchmark setup failed");

        if (reason is null) return;
        foreach (var card in scanner.ScanAllAutomationJobs().Where(card =>
            WatchPathComparison.PathsEqual(card.WatchPath, entry.Path) && card.State == TaskStates.Ready && card.OperatorPark?.Reason != reason))
        {
            var result = mutations.SetOperatorPark(card.Id, entry.Path, reason, "benchmark",
                current => current.State != TaskStates.Ready ? "card left Ready" : TaskCrudEndpoints.LiveRun(current, runners, leases));
            if (result.Status is OperatorParkStatus.WriteFailed)
                logger.LogWarning("Could not park benchmark card {CardKey} for {RunId}", card.Key, run.Id);
        }
    }
}

internal sealed class BenchRunWorker(BenchRunLimits limits, ILogger<BenchRunWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try { limits.Sweep(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { logger.LogError(ex, "Benchmark limit sweep failed."); }
        }
    }
}
