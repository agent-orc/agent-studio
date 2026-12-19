using AgentStudio.Registry;
using AgentStudio.StudioData;

namespace AgentStudio.TeamMembers;

internal sealed class PeoplePartnerWorker(PeoplePartner partner, PeoplePartnerReviews reviews, HiringStore store,
    StudioDataRepository data, WorkspaceRegistry workspaces, TimeProvider clock, ILogger<PeoplePartnerWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!store.Available) return;
        var recovered = false;
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(5), clock);
        do
        {
            try
            {
                if (!recovered)
                {
                    store.InterruptTrials();
                    recovered = true;
                }
                var snapshot = data.ReadSnapshot(refreshRemote: false);
                foreach (var workspace in workspaces.List())
                {
                    var scope = new TeamScope(workspace.Id);
                    foreach (var team in partner.Projects(scope).Select(project => new TeamScope(workspace.Id, project.Id)).Prepend(scope))
                    {
                        if (store.ScanDue(team, partner.Now - TeamMemberDescriptorValidator.ReportPeriod(partner.Role.Cadence)))
                            partner.Scan(team, TeamDefinitionEditor.Definition(snapshot, team) ?? new(1, [], [], []));
                    }
                    // AGT-4984: the monthly review of every active member that has none this month.
                    try { reviews.RunDue(workspace.Id, snapshot); }
                    catch (Exception error) when (error is IOException or Microsoft.Data.Sqlite.SqliteException
                        or AgentStudio.Security.SecurityOperationException)
                    {
                        logger.LogWarning(error, "People partner could not hold the monthly reviews of {Workspace}.", workspace.Id);
                    }
                }
            }
            catch (Exception error) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(error, "People partner could not inspect team coverage.");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
