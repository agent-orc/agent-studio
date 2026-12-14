using AgentStudio.Security;
using AgentStudio.StudioData;

namespace AgentStudio.TeamMembers;

internal sealed record TeamEscalationStep(string Id, TeamScope? Team);

internal sealed record TeamResolution(string MemberId, string TeamVersion, string SnapshotVersion,
    string? WorkspaceTeamVersion, string? ReportsTo, IReadOnlyList<TeamEscalationStep> EscalationPath,
    string? SecondOpinionGiver, string? DisputeDecider, TeamDecisionRight Right, IReadOnlyList<TeamDefinitionIssue> Warnings);

internal sealed class TeamDefinitionReader(StudioDataRepository data, TeamMemberActivationStore activations)
{
    internal TeamResolution Resolve(TeamScope scope, string memberId, string decisionKind, bool refreshRemote = false)
    {
        if (string.IsNullOrWhiteSpace(memberId) || !TeamDefinitionValidator.IsDecisionKind(decisionKind))
            throw new SecurityOperationException(400, "invalid-team-resolution", "A team member ID and a decision kind are required.");

        var snapshot = data.ReadSnapshot(refreshRemote);
        var path = scope.Path;
        if (snapshot.CommitSha is not { } sha || !snapshot.Files.TryGetValue(path, out var content))
            throw new SecurityOperationException(404, "team-definition-not-found", "This team has no published definition.");

        var team = TeamDefinition.Parse(content);
        if (!team.Members.Contains(memberId, StringComparer.Ordinal))
            throw new SecurityOperationException(404, "team-definition-member-not-found", "This team member is missing from the team definition.");

        var workspace = scope.Workspace;
        var workspaceTeam = scope.ProjectId is not null && snapshot.Files.TryGetValue(workspace.Path, out var workspaceContent)
            ? TeamDefinition.Parse(workspaceContent) : null;
        var members = TeamDefinitionValidator.Members(activations, scope.WorkspaceId);
        var checks = Check(team, members, workspaceTeam);
        var warnings = checks.Issues.ToList();

        var escalation = Escalation(scope, memberId, team, workspaceTeam);
        string? workspaceVersion = null;
        if (workspaceTeam is not null && escalation.Any(step => step.Team == workspace))
        {
            warnings.AddRange(Check(workspaceTeam, members, null).Issues);
            workspaceVersion = data.FileVersion(workspace.Path, sha);
        }

        var right = team.Rights.FirstOrDefault(entry => entry.DecisionKind == decisionKind
            && checks.Holders.GetValueOrDefault(entry.Holder) == memberId)
            ?? new TeamDecisionRight(decisionKind, TeamDecisionRight.OwnerOnly, TeamDecisionRight.Owner, scope);

        return new(memberId, data.FileVersion(path, sha), sha, workspaceVersion,
            team.Relations.FirstOrDefault(relation => relation.Kind == TeamRelation.ReportsTo && relation.From == memberId)?.To,
            escalation,
            team.Relations.FirstOrDefault(relation => relation.Kind == TeamRelation.SecondOpinionFor && relation.To == memberId)?.From,
            team.Relations.FirstOrDefault(relation => relation.Kind == TeamRelation.DecidesDisputesOf && relation.To == memberId)?.From,
            right, warnings);
    }

    private static TeamDefinitionValidator.MemberChecks Check(TeamDefinition team,
        IReadOnlyDictionary<string, TeamMemberActivationV1> members, TeamDefinition? workspace)
    {
        var checks = TeamDefinitionValidator.CheckMembers(team, members, workspace);
        if (checks.Issues.FirstOrDefault(TeamDefinitionValidator.IsError) is { } error)
            throw new SecurityOperationException(409, "team-definition-invalid", error.Message);
        return checks;
    }

    private static List<TeamEscalationStep> Escalation(TeamScope scope, string member, TeamDefinition team, TeamDefinition? workspace)
    {
        var path = new List<TeamEscalationStep>();
        var nextByMember = Escalations(team);
        while (nextByMember[member].FirstOrDefault() is { } next)
        {
            if (next.IsWorkspaceEscalation)
            {
                scope = scope.Workspace;
                nextByMember = Escalations(workspace!);
            }
            member = next.To;
            path.Add(new(member, scope));
        }
        path.Add(new(TeamDecisionRight.Owner, null));
        return path;
    }

    private static ILookup<string, TeamRelation> Escalations(TeamDefinition definition) =>
        definition.Relations.Where(relation => relation.Kind == TeamRelation.EscalatesTo)
            .ToLookup(relation => relation.From, StringComparer.Ordinal);
}
