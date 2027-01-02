using AgentStudio.DecisionRecords;
using AgentStudio.Operator;
using AgentStudio.Registry;
using AgentStudio.Security;

namespace AgentStudio.TeamMembers;

/// <summary>AGT-5391: reads whether the team of a workspace stands still. Starts and renews nothing.</summary>
internal sealed class TeamStandstillReader(TeamStandingReader standings, TeamMemberActivationStore activations,
    TeamMemberSchedulingService scheduling, AccessSecurityStore security, WorkspaceRegistry workspaces,
    WorkspaceSettingsService settings, TimeProvider clock)
{
    /// <summary>Null when no case applies or the workspace is gone.</summary>
    internal TeamStandstill? Read(string workspaceId)
    {
        if (workspaces.Find(workspaceId) is not { } workspace) return null;
        var now = clock.GetUtcNow().UtcDateTime;
        // The operator stop is no reason of a member: an ended permission still needs its renewal.
        var (members, facts) = standings.Facts(workspace.Id, now);
        var standing = TeamStandingPolicy.Evaluate(facts, operatorStop: false, now).Members
            .ToDictionary(member => member.InstanceId, StringComparer.Ordinal);
        var permissions = facts.ToDictionary(member => member.InstanceId, member => member.Permission, StringComparer.Ordinal);
        var serving = members.Where(member => member.State is TeamMemberStates.Active or TeamMemberStates.Shadow
                && standing[member.InstanceId!].StopReason != TeamStopReasons.NotOnboarded)
            .Select(member => new TeamStandstillMember(member.InstanceId!, TeamStandingReader.Name(member),
                standing[member.InstanceId!], permissions[member.InstanceId!], Sessions(workspace.Id, member))).ToArray();
        var zone = TeamMemberSchedulingService.WorkspaceZone(settings, workspace.Id);
        var (cases, since) = TeamStandstillPolicy.Evaluate(serving, now, zone);
        if (cases.Count == 0) return null;
        // A session of a member that left the team since still counts as the last one of the team.
        var last = activations.Instances(workspace.Id).SelectMany(member => Sessions(workspace.Id, member))
            .Where(session => session.Completed).Max(session => (DateTime?)session.AtUtc);
        return new(workspace.Id, workspace.DisplayName, cases, since, last, TeamStandstillPolicy.LastCompleted(last, now, zone),
            security.TeamGrants(workspace.Id, []).Duration);
    }

    /// <summary>The same with the right of this person.</summary>
    internal TeamStandstill? Read(HttpContext context, string workspaceId)
        => Read(workspaceId) is { } standstill ? standstill with { CanRenew = CanRenew(context) } : null;

    internal bool CanRenew(AccessViewer viewer) => StudioDecisionContext.Owner(viewer, security) is not null;

    internal OperatorDecisionFact? Fact(string workspaceId)
        => Read(workspaceId) is not { } standstill ? null
            // Another case is a new occurrence, so a dismissed item returns when more goes wrong.
            : new OperatorDecisionFact(OperatorDecisionTypes.TeamStandstill,
                string.Join("|", OperatorDecisionTypes.TeamStandstill, standstill.WorkspaceId,
                    string.Join("+", standstill.Cases.Select(row => row.Kind))), null, null,
                string.Join("\n", [.. standstill.Cases.Select(row => row.Text), standstill.LastCompletedText]),
                standstill.SinceUtc, [new("Team page", TeamPage(standstill))], Title: "The team stands still")
            {
                TeamStandstill = standstill,
                Due = standstill.Cases.Select(row => row.EndsAtUtc).OfType<DateTime>().FirstOrDefault() is { Ticks: > 0 } end
                    ? DecisionDue.TeamPermission(end) : null,
            };

    private static string TeamPage(TeamStandstill standstill)
        => $"/workspace/team?tab=people&workspace={Uri.EscapeDataString(standstill.WorkspaceId)}";

    /// <summary>
    /// The sessions that started and ended. Most members record them in the ledger; a member that works on
    /// the server, such as the Card steward, leaves only its log.
    /// </summary>
    private IReadOnlyList<TeamSessionEnd> Sessions(string workspaceId, TeamMemberActivationV1 member)
    {
        var (log, ledger) = scheduling.ProfileRecords(workspaceId, member);
        var known = ledger.Select(row => row.Key).ToHashSet(StringComparer.Ordinal);
        return ledger.Where(row => row.ClaimedAtUtc is not null && IsEnd(row.State))
            .Select(row => new TeamSessionEnd(row.FinishedAtUtc ?? row.ClaimedAtUtc!.Value, row.State == TeamMemberOccurrenceStates.Completed, row.Reason))
            .Concat(log.Select(entry => entry.Event).Where(run => run.Kind == "run-end" && IsEnd(run.State) && !known.Contains(run.OccurrenceKey))
                .Select(run => new TeamSessionEnd(run.AtUtc, run.State == TeamMemberOccurrenceStates.Completed, run.Reason)))
            .ToArray();
    }

    private static bool IsEnd(string state) => state is TeamMemberOccurrenceStates.Completed or TeamMemberOccurrenceStates.Failed;
}

/// <summary>At most one item per workspace whose team stands still; it clears when no case applies any more.</summary>
internal sealed class TeamStandstillFactSource(TeamStandstillReader standstills, WorkspaceRegistry workspaces) : IOperatorDecisionFactSource
{
    public IReadOnlyList<string> Types { get; } = [OperatorDecisionTypes.TeamStandstill];

    public IReadOnlyList<OperatorDecisionFact> Collect(DateTime nowUtc)
        => workspaces.List().Select(workspace => standstills.Fact(workspace.Id)).OfType<OperatorDecisionFact>().ToArray();
}
