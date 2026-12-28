using System.Globalization;
using AgentStudio.Milestones;
using AgentStudio.Operator;
using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.TeamMembers;

/// <summary>
/// Finds each member's last completed run and hands it to the security store, which moves the deadline of
/// a grant without an end date or pauses it (AGT-5466). Most members record their runs in the scheduling
/// ledger. The members that work on the server without a session leave their results in their own stores.
/// </summary>
public sealed class TeamGrantReview
{
    private readonly AccessSecurityStore _security;
    private readonly TeamMemberActivationStore _activations;
    private readonly TeamMemberSchedulingService _scheduling;
    private readonly TeamMemberReportStore _reports;
    private readonly SteeringCaseLedger _steering;
    private readonly MilestoneStore _milestones;
    private readonly HiringStore _hiring;
    private readonly ProjectRegistry _projects;

    internal TeamGrantReview(AccessSecurityStore security, TeamMemberActivationStore activations,
        TeamMemberSchedulingService scheduling, TeamMemberReportStore reports, SteeringCaseLedger steering,
        MilestoneStore milestones, HiringStore hiring, ProjectRegistry projects)
    {
        _security = security;
        _activations = activations;
        _scheduling = scheduling;
        _reports = reports;
        _steering = steering;
        _milestones = milestones;
        _hiring = hiring;
        _projects = projects;
    }

    /// <summary>The members whose standing grants a team renewal covers.</summary>
    internal static IReadOnlyList<string> ServingMembers(IEnumerable<TeamMemberActivationV1> instances) => instances
        .Where(instance => instance.State is not (TeamMemberStates.Inactive or TeamMemberStates.Retired))
        .Select(instance => instance.InstanceId!).ToList();

    internal void Run(string workspaceId)
    {
        if (!_security.HasTeamGrantsToReview(workspaceId)) return;
        _security.ReviewTeamGrants(workspaceId, _activations.Instances(workspaceId)
            .Where(member => member.State is not (TeamMemberStates.Inactive or TeamMemberStates.Retired))
            .ToDictionary(member => member.InstanceId!, member => LastCompletedRun(workspaceId, member), StringComparer.Ordinal));
    }

    internal DateTime? LastCompletedRun(string workspaceId, TeamMemberActivationV1 member)
    {
        var (log, ledger) = _scheduling.ProfileRecords(workspaceId, member);
        var runs = ledger.Where(row => row.State == TeamMemberOccurrenceStates.Completed).Select(row => row.FinishedAtUtc)
            .Concat(log.Where(entry => entry.Event is { Kind: "run-end", State: TeamMemberOccurrenceStates.Completed })
                .Select(entry => (DateTime?)entry.Event.AtUtc));
        return runs.Concat(ServerRuns(workspaceId, member)).Max();
    }

    private IEnumerable<DateTime?> ServerRuns(string workspaceId, TeamMemberActivationV1 member)
    {
        if (member.Steering is not null)
            return _steering.Read(workspaceId).Decisions.Select(decision => (DateTime?)decision.AtUtc);
        if (ChroniclerRole.Is(member))
            return _projects.List().Where(project => project.WorkspaceId == workspaceId)
                .SelectMany(project => _milestones.List(project.DisplayName))
                .Where(milestone => milestone.ProposedBy == member.InstanceId).Select(milestone => (DateTime?)milestone.CreatedAt);
        if (OrganisationDepartment.Is(member))
            return _reports.List(workspaceId).Where(report => member.OwnsRecord(report.TeamMemberId, report.InstanceId))
                .Select(report => (DateTime?)MonthEnd(report.PublishedAtUtc));
        return (member.RoleId ?? member.Descriptor.Id) == PeoplePartner.RoleId
            ? _hiring.LatestReviews(workspaceId).Select(review => (DateTime?)MonthEnd(review.AtUtc)) : [];
    }

    // One run covers its calendar month: the next one is due up to 31 days later, after the idle limit.
    private static DateTime MonthEnd(DateTime at) => new DateTime(at.Year, at.Month, 1, 0, 0, 0, DateTimeKind.Utc).AddMonths(1);
}

/// <summary>
/// Announces the end of a workspace's dated team rights three days ahead; a renewal clears it. In the last
/// 24 hours the standstill item (AGT-5391) announces the same end, so this one makes way for it.
/// </summary>
internal sealed class TeamGrantEndFactSource(AccessSecurityStore security, WorkspaceRegistry workspaces,
    TeamStandstillReader standstills) : IOperatorDecisionFactSource
{
    public IReadOnlyList<string> Types { get; } = [OperatorDecisionTypes.TeamRightsEnding];

    public IReadOnlyList<OperatorDecisionFact> Collect(DateTime nowUtc)
        => security.TeamGrantsEndingWithin(TeamGrantPolicy.EndNotice).Select(ending =>
        {
            if (workspaces.Find(ending.WorkspaceId) is not { } workspace
                || standstills.Read(workspace.Id)?.Cases.Any(row => row.Kind == TeamStandstillKinds.PermissionEnding) == true) return null;
            var end = ending.EndsAtUtc;
            var members = ending.Members == 1 ? "1 team member" : $"{ending.Members} team members";
            return new OperatorDecisionFact(OperatorDecisionTypes.TeamRightsEnding,
                $"{OperatorDecisionTypes.TeamRightsEnding}|{workspace.Id}|{end:O}", null, null,
                string.Create(CultureInfo.InvariantCulture,
                    $"The rights of {members} in {workspace.DisplayName} end on {end:d MMMM yyyy, HH:mm} UTC. Without them no member starts. Renew them on the team page or choose a longer duration there."),
                end - TeamGrantPolicy.EndNotice,
                [new("Team page", $"/workspace/team?tab=manage&workspace={Uri.EscapeDataString(workspace.Id)}")],
                Title: string.Create(CultureInfo.InvariantCulture, $"Team rights end on {end:d MMMM}")) { Due = DecisionDue.TeamPermission(end) };
        }).OfType<OperatorDecisionFact>().ToArray();
}
