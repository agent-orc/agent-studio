using AgentStudio.Registry;

namespace AgentStudio.Personas;

internal sealed class PersonaNotesWorker(
    ProjectRegistry projects, PersonaActivationStore activations, PersonaNotesService notes,
    TimeProvider time, ILogger<PersonaNotesWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(15), time);
        do
        {
            foreach (var workspace in projects.List().Where(project => !project.Archived).GroupBy(project => project.WorkspaceId))
            {
                var team = activations.Instances(workspace.Key).Where(activation => activation.Place?.Kind == PersonaPlaces.Project).ToLookup(
                    activation => activation.Place!.Id, StringComparer.Ordinal);
                foreach (var project in workspace)
                {
                    if (stoppingToken.IsCancellationRequested) return;
                    if (!team.Contains(project.Id)) continue;
                    try { notes.Maintain(project, team[project.Id].ToArray(), time.GetUtcNow().UtcDateTime); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        logger.LogWarning(ex, "Could not maintain persona notes for project {Project}", project.Id);
                    }
                }
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
