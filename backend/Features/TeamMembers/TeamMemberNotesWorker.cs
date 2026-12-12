using AgentStudio.Management;
using AgentStudio.Registry;

namespace AgentStudio.TeamMembers;

internal sealed class TeamMemberNotesWorker(
    ProjectRegistry projects, TeamMemberActivationStore activations, TeamMemberNotesService notes,
    BackupWritePause backupPause, TimeProvider time, ILogger<TeamMemberNotesWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var nextMaintenance = DateTimeOffset.MinValue;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10), time);
        do
        {
            using var admission = await backupPause.EnterAsync(TimeSpan.Zero, stoppingToken);
            if (admission is null) continue;
            try
            {
                var now = time.GetUtcNow();
                if (now < nextMaintenance)
                {
                    notes.RefreshPublished();
                    continue;
                }

                nextMaintenance = now.AddMinutes(1);
                notes.RefreshPublished();
                var work = new List<(ProjectRecord, IReadOnlyList<TeamMemberActivationV1>)>();
                foreach (var workspace in projects.List().Where(project => !project.Archived).GroupBy(project => project.WorkspaceId))
                {
                    var members = activations.Instances(workspace.Key).Where(activation => activation.Place?.Kind == TeamMemberPlaces.Project)
                        .ToLookup(activation => activation.Place!.Id, StringComparer.Ordinal);
                    work.AddRange(workspace.Select(project => (project,
                        (IReadOnlyList<TeamMemberActivationV1>)members[project.Id].ToArray())));
                }
                notes.Maintain(work, now.UtcDateTime);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(error, "Could not refresh the Studio data repository or publish team member notes.");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
