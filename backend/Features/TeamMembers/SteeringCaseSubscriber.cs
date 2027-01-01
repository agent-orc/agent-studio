using AgentStudio.Registry;

namespace AgentStudio.TeamMembers;

/// <summary>
/// Reconciles the Steering case-to-card path for every workspace on start
/// and every five minutes. Each pass repeats the restart recovery, so a card
/// or update interrupted by a restart settles on the next pass.
/// </summary>
internal sealed class SteeringCaseSubscriber(WorkspaceRegistry workspaces, SteeringCaseCards cards, TimeProvider clock,
    ILogger<SteeringCaseSubscriber> logger) : BackgroundService
{
    internal static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval, clock);
        do
        {
            foreach (var workspace in workspaces.List())
            {
                try { await cards.ReconcileAsync(workspace.Id, stoppingToken); }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    logger.LogWarning(error, "Steering case reconciliation failed for workspace {WorkspaceId}", workspace.Id);
                }
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
