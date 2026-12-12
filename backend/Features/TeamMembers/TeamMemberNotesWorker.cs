using AgentStudio.Registry;

namespace AgentStudio.TeamMembers;

internal sealed class TeamMemberNotesWorker(
    ProjectRegistry projects, TeamMemberActivationStore activations, TeamMemberNotesService notes,
    TimeProvider time, ILogger<TeamMemberNotesWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(15), time);
        do
        {
            foreach (var workspace in projects.List().Where(project => !project.Archived).GroupBy(project => project.WorkspaceId))
            {
                var team = activations.Instances(workspace.Key).Where(activation => activation.Place?.Kind == TeamMemberPlaces.Project).ToLookup(
                    activation => activation.Place!.Id, StringComparer.Ordinal);
                foreach (var project in workspace)
                {
                    if (stoppingToken.IsCancellationRequested) return;
                    if (!team.Contains(project.Id)) continue;
                    try { notes.Maintain(project, team[project.Id].ToArray(), time.GetUtcNow().UtcDateTime); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        logger.LogWarning(ex, "Could not maintain team member notes for project {Project}", project.Id);
                    }
                }
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
