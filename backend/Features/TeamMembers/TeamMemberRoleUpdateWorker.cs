using AgentStudio.Management;
using AgentStudio.Registry;

namespace AgentStudio.TeamMembers;

/// <summary>
/// AGT-5654: at the start of Studio every live member takes over a newer role revision that changes
/// only knowledge. The role catalogue is part of the assembly, so it changes only with a deploy and
/// each change comes with a start. A team that could not be read or saved is tried again.
/// </summary>
internal sealed class TeamMemberRoleUpdateWorker(TeamMemberActivationStore activations, WorkspaceRegistry workspaces,
    BackupWritePause backupPause, TimeProvider time, ILogger<TeamMemberRoleUpdateWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var done = new HashSet<string>(StringComparer.Ordinal);
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1), time);
        do
        {
            using var admission = await backupPause.EnterAsync(TimeSpan.Zero, stoppingToken);
            if (admission is not null && Update(done, stoppingToken)) return;
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private bool Update(HashSet<string> done, CancellationToken stoppingToken)
    {
        try
        {
            var complete = true;
            foreach (var team in workspaces.List().Select(workspace => workspace.Id).Append(InstallationModelWatch.ScopeId)
                         .Distinct(StringComparer.Ordinal).Where(team => !done.Contains(team)).ToArray())
            {
                stoppingToken.ThrowIfCancellationRequested();
                complete &= UpdateTeam(team, done);
            }
            return complete;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(error, "The workspaces could not be read, so no team member took over a newer role revision yet.");
            return false;
        }
    }

    private bool UpdateTeam(string team, HashSet<string> done)
    {
        try
        {
            foreach (var member in activations.TakeOverKnowledge(team))
                logger.LogInformation("Team member {Member} of {Team} took over role revision {Revision}.",
                    member.InstanceId ?? member.TeamMemberId, team, member.DescriptorRevision);
            done.Add(team);
            return true;
        }
        catch (Exception error)
        {
            logger.LogWarning(error, "The members of {Team} could not take over a newer role revision. Studio tries again.", team);
            return false;
        }
    }
}
