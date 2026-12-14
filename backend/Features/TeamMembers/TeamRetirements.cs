using System.Text.Json;
using AgentStudio.DecisionRecords;
using AgentStudio.Security;
using AgentStudio.StudioData;

namespace AgentStudio.TeamMembers;

internal sealed record TeamRetirementSnapshot(TeamDefinition? Definition, string MemberState, DateTime? PausedAt, DateTime? DeactivatedAt)
{
    /// <summary>The team files the retirement's handover rewrote (AGT-4984); absent on earlier records.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<TeamHandoverFile>? Handover { get; init; }

    /// <summary>The successor and relation choices the handover carries out; a retry resumes them.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public TeamMemberHandover? Plan { get; init; }
}

/// <summary>A retirement (AGT-4984): the reason, the successor or none, and a holder or none per listed relation.</summary>
internal sealed record TeamMemberRetireRequest(string? Reason = null, string? Successor = null,
    IReadOnlyList<TeamMemberRelationChoice>? Relations = null)
{
    internal TeamMemberChangeRequest Change => new(Reason);
    internal TeamMemberHandover Handover => new(string.IsNullOrWhiteSpace(Successor) ? null : Successor.Trim(), Relations)
        { AcceptedProposal = AcceptedProposal };

    /// <summary>The People partner proposal whose acceptance retires the member; its handover leaves it open.</summary>
    internal string? AcceptedProposal { get; init; }
}

internal sealed class TeamRetirements(TeamMemberActivationStore activations, StudioDataRepository data, TeamChangeLog changes,
    AccessSecurityStore security, TeamDefinitionEditor editor, TeamHandover handovers)
{
    internal TeamMemberActivationV1 Retire(string workspace, string key, TeamMemberRetireRequest request, HumanPrincipal owner)
    {
        security.RequireTeamMemberOwner(owner);
        lock (changes.Gate)
        {
            var member = activations.FindByRecordKey(workspace, key);
            if (member is null) return activations.Retire(workspace, key, request.Change, owner);
            var scope = new TeamScope(workspace, member.Place is { Kind: TeamMemberPlaces.Project } place ? place.Id : null);
            return Record(scope, member, TeamActor.Owner(owner), request.Reason,
                () => activations.Retire(workspace, key, request.Change, owner), handover: request.Handover);
        }
    }

    internal TeamMemberActivationV1 Retire(TeamScope scope, string id, TeamMemberRetireRequest request, TeamActor actor)
    {
        lock (changes.Gate)
        {
            var definition = TeamDefinitionEditor.Definition(data.ReadSnapshot(refreshRemote: true), scope);
            var members = TeamDefinitionValidator.Members(activations, scope.WorkspaceId);
            if (actor.MemberId is not null)
                TeamAuthority.Require(actor, definition, members, TeamAuthority.Edit);
            // AGT-4984: the handover takes a retiring member out of its team; a repeated or interrupted
            // retirement still finds it.
            if (!members.TryGetValue(id, out var member)
                || definition?.Members.Contains(id) != true && member.State != TeamMemberStates.Retired
                && changes.PendingRetirement(scope.WorkspaceId, id) is null)
                throw new SecurityOperationException(404, "team-member-not-found", "This member is missing from the team.");
            if (actor.MemberId == id)
                throw new SecurityOperationException(403, "team-edit-limits", "Only the Owner can retire the team top.");
            return Record(scope, member, actor, request.Reason,
                () => activations.RetireAuthorized(scope.WorkspaceId, id, request.Change, actor.OwnerId,
                    actor.MemberId is null ? null : actor.Identity), definition, request.Handover);
        }
    }

    /// <summary>
    /// Records a retirement as a team change. With a <paramref name="handover"/> (the retire
    /// routes, AGT-4984), the relations, goals and notes are handed over before the member is
    /// retired, and only a fixed limit left without a holder refuses it. Without one (a Shadow
    /// probation outcome) the team files stay as they are. A retirement interrupted after its
    /// record was prepared resumes that record and its planned handover, whoever retries it.
    /// </summary>
    internal TeamMemberActivationV1 Record(TeamScope scope, TeamMemberActivationV1 member, TeamActor actor,
        string? reason, Func<TeamMemberActivationV1> retire, TeamDefinition? definition = null, TeamMemberHandover? handover = null)
    {
        var id = member.InstanceId ?? member.TeamMemberId;
        if (reason?.Trim().Length > TeamMemberActivationStore.MaxReasonLength)
            throw new SecurityOperationException(400, "invalid-reason",
                $"A reason has at most {TeamMemberActivationStore.MaxReasonLength} characters.");
        var count = member.History.Count;
        var retired = member.State == TeamMemberStates.Retired;
        var identity = retired ? member.History.LastOrDefault()?.Actor
            : actor.MemberId is null ? actor.OwnerId : actor.Identity;
        var pending = retired ? null : changes.PendingRetirement(scope.WorkspaceId, id);
        var planned = pending?.Intent.Change.Before?.Deserialize<TeamRetirementSnapshot>(TeamDefinition.Json);
        var resumed = planned?.Plan is not null || planned?.Handover is not null;
        if (planned?.Plan is { } plan) handover = plan with { AcceptedProposal = handover?.AcceptedProposal };
        var source = pending?.Source ?? StudioDecisionWriter.Source("team-change", scope.WorkspaceId, "retire", id,
            (retired ? count : count + 1).ToString(System.Globalization.CultureInfo.InvariantCulture), identity);
        var snapshot = scope.WorkspaceId == InstallationModelWatch.ScopeId ? null
            : data.ReadSnapshot(refreshRemote: definition is null || handover is not null);
        var members = snapshot is null ? null : TeamDefinitionValidator.Members(activations, scope.WorkspaceId);
        IReadOnlyList<TeamHandoverFile>? files = resumed ? planned!.Handover ?? [] : null;
        // A resumed handover was checked before it began; the team files no longer list the member.
        if (!retired && !resumed && snapshot is not null)
        {
            if (handover is not null)
            {
                TeamHandover.Validate(snapshot, member, scope.WorkspaceId, handover, members!);
                TeamHandover.RequireGrants(snapshot, member, scope.WorkspaceId, handover, members!, actor);
            }
            // AGT-4977 (E55): only a fixed limit blocks; a relation left without a holder is shown, not refused.
            // AGT-4984: the limits are those of the teams as the handover leaves them.
            if (ChangeImpactTeams.RetirementLimits(editor, snapshot, member, scope.WorkspaceId, handover, members!) is [var limit, ..])
                throw new SecurityOperationException(422, "change-fixed-limit", limit.Message);
            if (handover is not null) files = TeamHandover.Files(snapshot, member, scope.WorkspaceId, handover, members!);
        }
        definition ??= snapshot is null ? null : TeamDefinitionEditor.Definition(snapshot, scope);
        var intent = retired ? changes.Intent(source) : changes.Prepare(source, actor,
            new(scope.WorkspaceId, scope.ProjectId, "retire", Snapshot(definition, member, files, handover), null,
                -changes.MemberCost(scope.WorkspaceId, member), id),
            $"Retire {member.Name}", TeamChangeLog.Reason(reason, "Retired the team member."));
        if (!retired && handover is not null && snapshot is not null)
        {
            // A retry after an interruption hands over the files planned by the first attempt.
            handovers.Run(member, scope.WorkspaceId, handover, files ?? [], actor);
        }
        var result = retired ? member : retire();
        if (intent is not null)
        {
            var after = files?.FirstOrDefault(file => file.Path == scope.Path) is { } own
                ? TeamDefinition.Parse(own.After) : definition;
            changes.Finish(source, intent, intent.Change with
            {
                After = Snapshot(after, result), MemberHistoryCount = result.History.Count,
            });
        }
        return result;
    }

    /// <summary>Undoing a retirement restores the member and the team files its handover rewrote.</summary>
    internal void Undo(StudioTeamChange change, TeamRetirementSnapshot? before, HumanPrincipal owner, string decisionId)
    {
        activations.UndoTeamChange(change.WorkspaceId, change.MemberId!, change.MemberHistoryCount!.Value, before,
            owner.User.Id, decisionId);
        if (before?.Handover is { Count: > 0 } files) handovers.Restore(files, TeamActor.Owner(owner));
    }

    private static JsonElement Snapshot(TeamDefinition? definition, TeamMemberActivationV1 member,
        IReadOnlyList<TeamHandoverFile>? handover = null, TeamMemberHandover? plan = null) =>
        JsonSerializer.SerializeToElement(new TeamRetirementSnapshot(definition, member.State, member.PausedAt, member.DeactivatedAt)
            { Handover = handover is { Count: > 0 } ? handover : null, Plan = plan is null ? null : plan with { AcceptedProposal = null } },
            TeamDefinition.Json);
}
