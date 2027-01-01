using AgentStudio.Registry;

namespace AgentStudio.Goals;

/// <summary>
/// AGT-5558: the goal file and its page lie in two repositories, so a page move can fail, or the
/// host can stop, after the goal commit. This worker repeats the missed moves from the goal history.
/// </summary>
internal sealed class GoalPageReconciler(GoalService goals, ProjectRegistry projects, TaskScannerService scanner,
    TimeProvider clock, ILogger<GoalPageReconciler> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await scanner.WaitForFirstPublicationAsync(stoppingToken);
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(5), clock);
        do
        {
            foreach (var project in projects.List().Where(project => !project.Archived))
            {
                stoppingToken.ThrowIfCancellationRequested();
                try { goals.ReconcilePages(project.Id); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning(ex, "Could not reconcile the goal pages of {Project}.", project.Id);
                }
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
