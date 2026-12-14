using System.Text.Json;
using AgentStudio.DecisionRecords;
using AgentStudio.Security;
using AgentStudio.StudioData;

namespace AgentStudio.TeamMembers;

internal sealed record TeamRetirementSnapshot(TeamDefinition? Definition, string MemberState, DateTime? PausedAt, DateTime? DeactivatedAt);

internal sealed class TeamRetirements(TeamMemberActivationStore activations, StudioDataRepository data, TeamChangeLog changes,
    AccessSecurityStore security, TeamDefinitionEditor editor)
{
    internal TeamMemberActivationV1 Retire(string workspace, string key, TeamMemberChangeRequest request, HumanPrincipal owner)
    {
        security.RequireTeamMemberOwner(owner);
        lock (changes.Gate)
        {
            var member = activations.FindByRecordKey(workspace, key);
            if (member is null) return activations.Retire(workspace, key, request, owner);
            var scope = new TeamScope(workspace, member.Place is { Kind: TeamMemberPlaces.Project } place ? place.Id : null);
            return Record(scope, member, TeamActor.Owner(owner), request.Reason,
                () => activations.Retire(workspace, key, request, owner));
        }
    }

    internal TeamMemberActivationV1 Retire(TeamScope scope, string id, TeamMemberChangeRequest request, TeamActor actor)
    {
        lock (changes.Gate)
        {
            var definition = TeamDefinitionEditor.Definition(data.ReadSnapshot(refreshRemote: true), scope);
            var members = TeamDefinitionValidator.Members(activations, scope.WorkspaceId);
            if (actor.MemberId is not null)
                TeamAuthority.Require(actor, definition, members, TeamAuthority.Edit);
            if (definition?.Members.Contains(id) != true || !members.TryGetValue(id, out var member))
                throw new SecurityOperationException(404, "team-member-not-found", "This member is missing from the team.");
            if (actor.MemberId == id)
                throw new SecurityOperationException(403, "team-edit-limits", "Only the Owner can retire the team top.");
            return Record(scope, member, actor, request.Reason,
                () => activations.RetireAuthorized(scope.WorkspaceId, id, request, actor.OwnerId,
                    actor.MemberId is null ? null : actor.Identity), definition);
        }
    }

    internal TeamMemberActivationV1 Record(TeamScope scope, TeamMemberActivationV1 member, TeamActor actor,
        string? reason, Func<TeamMemberActivationV1> retire, TeamDefinition? definition = null)
    {
        var id = member.InstanceId ?? member.TeamMemberId;
        if (reason?.Trim().Length > TeamMemberActivationStore.MaxReasonLength)
            throw new SecurityOperationException(400, "invalid-reason",
                $"A reason has at most {TeamMemberActivationStore.MaxReasonLength} characters.");
        var count = member.History.Count;
        var retired = member.State == TeamMemberStates.Retired;
        var identity = retired ? member.History.LastOrDefault()?.Actor
            : actor.MemberId is null ? actor.OwnerId : actor.Identity;
        var source = StudioDecisionWriter.Source("team-change", scope.WorkspaceId, "retire", id,
            (retired ? count : count + 1).ToString(System.Globalization.CultureInfo.InvariantCulture), identity);
        var snapshot = scope.WorkspaceId == InstallationModelWatch.ScopeId ? null
            : data.ReadSnapshot(refreshRemote: definition is null);
        // AGT-4977 (E55): only a fixed limit blocks; a relation left without a holder is shown, not refused.
        if (!retired && snapshot is not null
            && ChangeImpactTeams.RetirementLimits(editor, snapshot, member, scope.WorkspaceId) is [var limit, ..])
            throw new SecurityOperationException(422, "change-fixed-limit", limit.Message);
        definition ??= snapshot is null ? null : TeamDefinitionEditor.Definition(snapshot, scope);
        var intent = retired ? changes.Intent(source) : changes.Prepare(source, actor,
            new(scope.WorkspaceId, scope.ProjectId, "retire", Snapshot(definition, member), null,
                -changes.MemberCost(scope.WorkspaceId, member), id),
            $"Retire {member.Name}", TeamChangeLog.Reason(reason, "Retired the team member."));
        var result = retired ? member : retire();
        if (intent is not null)
            changes.Finish(source, intent, intent.Change with
            {
                After = Snapshot(definition, result), MemberHistoryCount = result.History.Count,
            });
        return result;
    }

    private static JsonElement Snapshot(TeamDefinition? definition, TeamMemberActivationV1 member) =>
        JsonSerializer.SerializeToElement(new TeamRetirementSnapshot(definition, member.State, member.PausedAt, member.DeactivatedAt),
            TeamDefinition.Json);
}
