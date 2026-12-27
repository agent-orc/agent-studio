using System.Text.Json;
using AgentStudio.Security;
using AgentStudio.StudioData;
using Microsoft.Extensions.FileSystemGlobbing;

namespace AgentStudio.TeamMembers;

internal sealed record TeamEscalationStep(string Id, TeamScope? Team);

internal sealed record TeamResolution(string MemberId, string TeamVersion, string SnapshotVersion,
    string? WorkspaceTeamVersion, string? ReportsTo, IReadOnlyList<TeamEscalationStep> EscalationPath,
    string? SecondOpinionGiver, string? DisputeDecider, TeamDecisionRight Right, IReadOnlyList<TeamDefinitionIssue> Warnings);

internal sealed class TeamDefinitionReader(StudioDataRepository data, TeamMemberActivationStore activations)
{
    internal string? MemberHandle(string workspace, string member) => activations.FindByRecordKey(workspace, member)?.Handle;

    internal TeamResolution Resolve(TeamScope scope, string memberId, string decisionKind, bool refreshRemote = false)
    {
        if (string.IsNullOrWhiteSpace(memberId) || !TeamDefinitionValidator.IsDecisionKind(decisionKind))
            throw new SecurityOperationException(400, "invalid-team-resolution", "A team member ID and a decision kind are required.");

        var (sha, team, workspaceTeam) = ReadTeam(scope, refreshRemote);
        if (!team.Members.Contains(memberId, StringComparer.Ordinal))
            throw new SecurityOperationException(404, "team-definition-member-not-found", "This team member is missing from the team definition.");

        return Resolve(scope, memberId, decisionKind, sha, team, workspaceTeam);
    }

    internal IReadOnlySet<string> GrantedOperations(TeamScope scope, string memberId)
    {
        var (_, team, workspaceTeam) = ReadTeam(scope, refreshRemote: false);
        if (!team.Members.Contains(memberId, StringComparer.Ordinal))
            throw new SecurityOperationException(404, "team-definition-member-not-found", "This team member is missing from the team definition.");

        var checks = Check(team, TeamDefinitionValidator.Members(activations, scope.WorkspaceId), workspaceTeam);
        return team.Rights.Where(right => checks.Holders.GetValueOrDefault(right.Holder) == memberId)
            .Select(right => right.DecisionKind).ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>
    /// The members <paramref name="memberId"/> hands off to by a <c>hands-off-to</c> relation of the
    /// published team file. A team without a readable definition has no relations.
    /// </summary>
    internal IReadOnlySet<string> HandoffTargets(TeamScope scope, string memberId)
    {
        try
        {
            var (_, team, _) = ReadTeam(scope, refreshRemote: false);
            return team.Relations.Where(relation => relation?.Kind == TeamRelation.HandsOffTo && relation.From == memberId)
                .Select(relation => relation.To).ToHashSet(StringComparer.Ordinal);
        }
        catch (Exception ex) when (ex is JsonException or SecurityOperationException { Code: "team-definition-not-found" })
        {
            return new HashSet<string>(StringComparer.Ordinal);
        }
    }

    internal TeamResolution? ResolveDecisionHolder(TeamScope scope, string decisionKind)
    {
        try
        {
            var (sha, team, workspaceTeam) = ReadTeam(scope, refreshRemote: false);
            var members = TeamDefinitionValidator.Members(activations, scope.WorkspaceId);
            if (decisionKind == OperatorOperationIds.CardAcceptance
                && TeamDefinitionValidator.CheckStructure(scope, team).FirstOrDefault(TeamDefinitionValidator.IsError) is { } error)
                throw new SecurityOperationException(409, "team-definition-invalid", TeamDefinitionValidator.Named(error, members).Message);
            var checks = Check(team, members, workspaceTeam);
            var holders = team.Rights.Where(right => right.DecisionKind == decisionKind)
                .Select(right => checks.Holders.GetValueOrDefault(right.Holder))
                .OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
            var ownerReserved = decisionKind == OperatorOperationIds.CardAcceptance
                && team.Rights.Any(right => right.DecisionKind == decisionKind && right.Holder == TeamDecisionRight.Owner);
            if (holders.Length == 1 && !ownerReserved)
                return Resolve(scope, holders[0], decisionKind, sha, team, workspaceTeam);
            var owner = TeamDecisionRight.Owner;
            return new(owner, data.FileVersion(scope.Path, sha), sha, null, null, [new(owner, null)], null, null,
                new(decisionKind, TeamDecisionRight.OwnerOnly, owner, scope), checks.Issues);
        }
        catch (SecurityOperationException ex) when (ex.Code == "team-definition-not-found")
        {
            return null;
        }
    }

    private TeamResolution Resolve(TeamScope scope, string memberId, string decisionKind,
        string sha, TeamDefinition team, TeamDefinition? workspaceTeam)
    {
        var workspace = scope.Workspace;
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

        return new(memberId, data.FileVersion(scope.Path, sha), sha, workspaceVersion,
            team.Relations.FirstOrDefault(relation => relation.Kind == TeamRelation.ReportsTo && relation.From == memberId)?.To,
            escalation,
            team.Relations.FirstOrDefault(relation => relation.Kind == TeamRelation.SecondOpinionFor && relation.To == memberId)?.From,
            team.Relations.FirstOrDefault(relation => relation.Kind == TeamRelation.DecidesDisputesOf && relation.To == memberId)?.From,
            right, warnings);
    }

    internal string? ResolvePathOwner(TeamScope scope, string repositoryPath, bool refreshRemote = false)
    {
        if (repositoryPath.Contains('\\') || repositoryPath.Contains('\0')
            || repositoryPath.Split('/').Any(segment => segment is "" or "." or ".."))
            throw new SecurityOperationException(400, "invalid-repository-path", "Provide a repository-relative file path with forward slashes.");

        var (_, team, workspaceTeam) = ReadTeam(scope, refreshRemote);
        var checks = Check(team, TeamDefinitionValidator.Members(activations, scope.WorkspaceId), workspaceTeam);
        var owners = team.Rights
            .Where(right => right.Right is TeamDecisionRight.Alone or TeamDecisionRight.WithSecondOpinion
                && OperatorOperationCatalog.Find(right.DecisionKind)?.TeamDecision is { Paths.Count: > 0 } decision
                && decision.Paths.Any(pattern => new Matcher(StringComparison.Ordinal).AddInclude(pattern).Match(repositoryPath).HasMatches))
            .Select(right => checks.Holders[right.Holder])
            .Distinct(StringComparer.Ordinal)
            .Take(2)
            .ToArray();

        if (owners.Length > 1)
            throw new SecurityOperationException(409, "team-path-owner-ambiguous", "More than one team member holds a decision right for this path.");
        return owners.FirstOrDefault();
    }

    private (string Sha, TeamDefinition Team, TeamDefinition? WorkspaceTeam) ReadTeam(TeamScope scope, bool refreshRemote)
    {
        var snapshot = data.ReadSnapshot(refreshRemote);
        if (snapshot.CommitSha is not { } sha || !snapshot.Files.TryGetValue(scope.Path, out var content))
            throw new SecurityOperationException(404, "team-definition-not-found", "This team has no published definition.");

        var workspaceTeam = scope.ProjectId is not null && snapshot.Files.TryGetValue(scope.Workspace.Path, out var workspaceContent)
            ? TeamDefinition.Parse(workspaceContent) : null;
        return (sha, TeamDefinition.Parse(content), workspaceTeam);
    }

    private static TeamDefinitionValidator.MemberChecks Check(TeamDefinition team,
        IReadOnlyDictionary<string, TeamMemberActivationV1> members, TeamDefinition? workspace)
    {
        var checks = TeamDefinitionValidator.CheckMembers(team, members, workspace);
        checks = checks with { Issues = checks.Issues.Select(issue => TeamDefinitionValidator.Named(issue, members)).ToArray() };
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
