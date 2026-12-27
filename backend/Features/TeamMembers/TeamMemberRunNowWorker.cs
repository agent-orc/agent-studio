using AgentStudio.Registry;

namespace AgentStudio.TeamMembers;

/// <summary>
/// Plans accepted "Run now" requests within ten seconds (AGT-5409): one team member pass for the
/// workspace of the request, without the other parts of the Watcher, which keep their own rhythm.
/// Requests that arrive while a pass is due share it. An owner's request is planned even while the Watcher is off.
/// </summary>
internal sealed class TeamMemberRunNowWorker(TeamMemberSweepCoordinator sweeps, TeamMemberSchedulingService scheduling,
    TeamMemberOccurrenceService occurrences, WorkspaceRegistry workspaces, TimeProvider time,
    ILogger<TeamMemberRunNowWorker> logger) : BackgroundService
{
    /// <summary>How long the first request waits for others. The rest of the ten seconds is for the pass.</summary>
    internal static readonly TimeSpan Window = TimeSpan.FromSeconds(8);

    /// <summary>The number of workspace passes since the start.</summary>
    internal int Passes { get; private set; }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Requests from before a restart have no signal left.
        var due = workspaces.List().Any(workspace => scheduling.HasRunRequests(workspace.Id));
        while (due || await sweeps.RunRequested.WaitToReadAsync(stoppingToken))
        {
            due = false;
            await Task.Delay(Window, time, stoppingToken);
            while (sweeps.RunRequested.TryRead(out _)) { }
            foreach (var workspace in workspaces.List().Where(workspace => scheduling.HasRunRequests(workspace.Id)))
            {
                try
                {
                    var now = time.GetUtcNow().UtcDateTime;
                    var receipts = await sweeps.SweepAsync(now, [], stoppingToken, workspace.Id);
                    Passes++;
                    await occurrences.PublishRefusalsAsync(receipts, now, stoppingToken);
                }
                catch (Exception error) when (!stoppingToken.IsCancellationRequested)
                {
                    // A request that was not planned stays stored; the next pass of the Watcher plans it.
                    logger.LogWarning(error, "Run now pass failed in {Workspace}", workspace.Id);
                }
            }
        }
    }
}
