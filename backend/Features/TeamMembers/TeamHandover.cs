using AgentStudio.DecisionRecords;
using AgentStudio.Goals;
using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.StudioData;

namespace AgentStudio.TeamMembers;

/// <summary>A retirement's choices (AGT-4984): the successor, and a holder or none for each relation the preview listed.</summary>
internal sealed record TeamMemberHandover(string? Successor = null, IReadOnlyList<TeamMemberRelationChoice>? Relations = null)
{
    /// <summary>The proposal whose acceptance retires the member; the handover leaves it open for that acceptance.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    internal string? AcceptedProposal { get; init; }
}

/// <summary>
/// One relation or decision right the retiring member holds, as the change preview lists it in
/// <c>unheldRelations</c>: its team, kind and subject. <see cref="NewHolder"/> is the instance
/// that takes it over, or null to leave it empty.
/// </summary>
internal sealed record TeamMemberRelationChoice(string Team, string Kind, string Subject, string? NewHolder);

/// <summary>A team file a handover rewrote, with its content before and after, so an undo can restore it.</summary>
internal sealed record TeamHandoverFile(string Path, string? Before, string After);

/// <summary>What a retirement handed over (AGT-4984).</summary>
internal sealed record TeamHandoverResult(string? Successor, IReadOnlyList<TeamHandoverFile> Teams,
    IReadOnlyList<string> Goals, TeamMemberNotesHandover Notes, IReadOnlyList<string> WithdrawnProposals);

/// <summary>
/// AGT-4984 (owner decision X9): retirement with handover. The successor is another serving
/// member of the same Agent role in a team of the retiring member, or none. Notes go to the
/// successor or stay archived, owned goals go to the successor or the Owner, and each relation
/// and decision right the member holds is reassigned or left empty as chosen.
/// </summary>
internal sealed class TeamHandover(TeamMemberActivationStore activations, StudioDataRepository data, GoalService goals,
    TeamMemberNotesService notes, ProjectRegistry projects, StudioDecisionStore decisions, TimeProvider clock)
{
    internal static bool Serving(TeamMemberActivationV1 member) =>
        member.State is TeamMemberStates.Active or TeamMemberStates.Shadow or TeamMemberStates.Paused;

    /// <summary>The members that may succeed the retiring member.</summary>
    internal static IReadOnlyList<TeamMemberActivationV1> Successors(StudioDataSnapshot snapshot, TeamMemberActivationV1 member,
        string workspace, IReadOnlyDictionary<string, TeamMemberActivationV1> members)
    {
        var id = member.InstanceId ?? member.TeamMemberId;
        var teams = ChangeImpactTeams.Teams(snapshot, workspace);
        // A retry after the team files were rewritten no longer finds the member listed; any team then counts.
        var own = teams.Where(team => team.Definition.Members.Contains(id)).ToArray();
        var teamMates = (own.Length > 0 ? own : teams).SelectMany(team => team.Definition.Members).ToHashSet(StringComparer.Ordinal);
        return teamMates.Where(mate => mate != id).Select(mate => members.GetValueOrDefault(mate))
            .OfType<TeamMemberActivationV1>().Where(mate => Serving(mate) && mate.RoleId == member.RoleId)
            .OrderBy(mate => mate.Name, StringComparer.Ordinal).ToArray();
    }

    /// <summary>Refuses a successor or a new holder the handover cannot use.</summary>
    internal static void Validate(StudioDataSnapshot snapshot, TeamMemberActivationV1 member, string workspace,
        TeamMemberHandover handover, IReadOnlyDictionary<string, TeamMemberActivationV1> members)
    {
        var id = member.InstanceId ?? member.TeamMemberId;
        if (handover.Successor is { } successor && Successors(snapshot, member, workspace, members).All(mate => mate.InstanceId != successor))
            throw new SecurityOperationException(400, "invalid-handover",
                "The successor must be another serving member of the same Agent role in this member's team.");
        if ((handover.Relations ?? []).Any(choice => choice is null || choice.NewHolder is { } holder
                && (holder == id || !members.TryGetValue(holder, out var next) || !Serving(next))))
            throw new SecurityOperationException(400, "invalid-handover", "Each relation goes to a serving team member or is left empty.");
    }

    /// <summary>
    /// A team top retiring a member keeps the team editor's limits: it may hand a decision right
    /// only to a holder of a right it holds itself, and never a team grant.
    /// </summary>
    internal static void RequireGrants(StudioDataSnapshot snapshot, TeamMemberActivationV1 member, string workspace,
        TeamMemberHandover handover, IReadOnlyDictionary<string, TeamMemberActivationV1> members, TeamActor actor)
    {
        if (actor.MemberId is not { } id || !members.TryGetValue(id, out var top)) return;
        foreach (var (scope, team) in ChangeImpactTeams.Handover(snapshot, member, workspace, handover, members))
        {
            var current = TeamDefinitionEditor.Definition(snapshot, scope)!;
            if (team.Rights.Except(current.Rights).Any(entry => TeamAuthority.IsDelegated(entry.DecisionKind)
                    || entry.Right is not (TeamDecisionRight.OwnerOnly or TeamDecisionRight.UpwardOnly)
                    && !TeamAuthority.Holds(current, top, entry.DecisionKind)))
                throw new SecurityOperationException(403, "team-edit-limits",
                    "A team top can hand over only decision rights it holds itself.");
        }
    }

    /// <summary>The team files the handover writes, with their current content.</summary>
    internal static IReadOnlyList<TeamHandoverFile> Files(StudioDataSnapshot snapshot, TeamMemberActivationV1 member,
        string workspace, TeamMemberHandover handover, IReadOnlyDictionary<string, TeamMemberActivationV1> members) =>
        ChangeImpactTeams.Handover(snapshot, member, workspace, handover, members)
            .Select(team => new TeamHandoverFile(team.Key.Path, snapshot.Files.GetValueOrDefault(team.Key.Path),
                ChangeImpactTeams.Json(team.Value))).ToArray();

    /// <summary>
    /// Carries out the handover before the member is retired. Each step is repeatable: team files
    /// already rewritten plan no change, goals already moved and notes already copied are skipped.
    /// </summary>
    internal TeamHandoverResult Run(TeamMemberActivationV1 member, string workspace, TeamMemberHandover handover,
        IReadOnlyList<TeamHandoverFile> files, TeamActor actor)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var successor = handover.Successor is { } next ? activations.FindInstance(workspace, next) : null;
        var author = TeamDefinitionEditor.Author(actor);
        try
        {
            lock (data.Gate)
            {
                var snapshot = data.ReadSnapshot(refreshRemote: true);
                var pending = files.Where(file => snapshot.Files.GetValueOrDefault(file.Path) == file.Before).ToArray();
                if (pending.Length > 0)
                    data.Write(snapshot.CommitSha, pending.ToDictionary(file => file.Path, file => (string?)file.After, StringComparer.Ordinal),
                        author, $"Hand over the team relations of {member.Name}");
            }
            var reason = $"{member.Name} retired" + (successor is null ? "; the Owner holds the goal." : $"; {successor.Name} succeeds.");
            var moved = projects.List().Where(project => project.WorkspaceId == workspace && !project.Archived)
                .SelectMany(project => goals.HandOver(project, member, successor, actor.Identity, reason, author))
                .Select(goal => goal.Key).ToArray();
            var handed = notes.HandOver(member, successor, now);
            return new(successor?.InstanceId, files, moved, handed, Withdraw(member, handover.AcceptedProposal, now, actor));
        }
        catch (IOException error)
        {
            throw new SecurityOperationException(503, "handover-unavailable",
                $"The handover could not be completed: {error.Message} Retry the retirement.");
        }
    }

    /// <summary>Open People partner proposals about a retiring member have nothing left to change.</summary>
    private IReadOnlyList<string> Withdraw(TeamMemberActivationV1 member, string? accepted, DateTime now, TeamActor actor)
    {
        var withdrawn = decisions.List(StudioVersionKinds.TeamMember, member.InstanceId ?? member.TeamMemberId)
            .Where(record => record.Status == StudioDecisionStatuses.Open && record.Timeline[0].MemberProposal is not null
                && record.Id != accepted)
            .Select(record => record.Id).ToArray();
        foreach (var id in withdrawn)
            decisions.ResolveOpen(id, StudioDecisionWriter.Step("member-proposal-withdrawn", now, "withdrawn",
                $"{member.Name} retired.", actor.Identity, actor.Kind));
        return withdrawn;
    }

    /// <summary>An undone retirement restores each team file the handover rewrote and nobody changed since.</summary>
    internal void Restore(IReadOnlyList<TeamHandoverFile> files, TeamActor actor)
    {
        lock (data.Gate)
        {
            var snapshot = data.ReadSnapshot(refreshRemote: true);
            var restore = files.Where(file => snapshot.Files.GetValueOrDefault(file.Path) == file.After).ToArray();
            if (restore.Length == 0) return;
            data.Write(snapshot.CommitSha, restore.ToDictionary(file => file.Path, file => file.Before, StringComparer.Ordinal),
                TeamDefinitionEditor.Author(actor), "Restore team relations after an undone retirement");
        }
    }
}
