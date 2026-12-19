using AgentStudio.DecisionRecords;
using AgentStudio.StudioData;

namespace AgentStudio.TeamMembers;

/// <summary>
/// AGT-4977: which team relations and decision rights a change leaves without a holder, and
/// which fixed limits of the existing team checks a retirement would violate.
/// </summary>
internal static class ChangeImpactTeams
{
    /// <summary>Relation kinds whose holder serves the other end; the other end loses it.</summary>
    private static readonly string[] Served =
        [TeamRelation.ReportsTo, TeamRelation.EscalatesTo, TeamRelation.SecondOpinionFor, TeamRelation.DecidesDisputesOf];

    /// <summary>The team files of one workspace in a snapshot: the workspace team and its project teams.</summary>
    internal static IReadOnlyList<(TeamScope Scope, TeamDefinition Definition)> Teams(StudioDataSnapshot snapshot, string workspace)
    {
        var teams = new List<(TeamScope, TeamDefinition)>();
        foreach (var (path, content) in snapshot.Files.OrderBy(file => file.Key, StringComparer.Ordinal))
        {
            if (TeamScope.FromPath(path) is not { } scope || scope.WorkspaceId != workspace || scope.Path != path) continue;
            try { teams.Add((scope, TeamDefinition.Parse(content))); }
            // The repository validates team files on write; an invalid one has no relations to show.
            catch (System.Text.Json.JsonException error) { AgentStudio.Shared.SilentCatch.Note(error, "Change preview skipped an invalid team file."); }
        }
        return teams;
    }

    internal static string TeamId(TeamScope scope) => StudioVersionIdentity.TeamId(scope);

    /// <summary>The holder end of a relation: the destination of reporting, escalation, information and handoff, the giver of second opinions and dispute decisions.</summary>
    internal static string Holder(TeamRelation relation) =>
        relation.Kind is TeamRelation.SecondOpinionFor or TeamRelation.DecidesDisputesOf ? relation.From : relation.To;

    internal static string Subject(TeamRelation relation) =>
        relation.Kind is TeamRelation.SecondOpinionFor or TeamRelation.DecidesDisputesOf ? relation.To : relation.From;

    /// <summary>Handles that name this member in decision rights; a renamed member keeps its old handles.</summary>
    internal static IReadOnlySet<string> Handles(TeamMemberActivationV1 member) =>
        member.PreviousHandles.Prepend(member.Handle).OfType<string>().ToHashSet(StringComparer.Ordinal);

    /// <summary>The team as the editor leaves it when a member is removed: its relations and rights go with it.</summary>
    internal static TeamDefinition Without(TeamDefinition team, string id, IReadOnlySet<string> handles) => team with
    {
        Members = team.Members.Where(member => member != id).ToArray(),
        Relations = team.Relations.Where(relation => relation.From != id && relation.To != id).ToArray(),
        Rights = team.Rights.Where(right => !handles.Contains(right.Holder)).ToArray(),
    };

    /// <summary>Relations and rights this member holds in a team, as the member leaving would leave them.</summary>
    internal static IEnumerable<StudioChangeRelation> Unheld(TeamScope scope, TeamDefinition team, string id,
        IReadOnlySet<string> handles, Func<string, string> name)
    {
        foreach (var relation in team.Relations.Where(relation => Holder(relation) == id && Subject(relation) != id))
            yield return Relation(scope, relation, name);
        foreach (var right in team.Rights.Where(right => handles.Contains(right.Holder)))
            yield return new("decision-right", id, right.DecisionKind, TeamId(scope),
                $"{name(id)} holds {right.DecisionKind} ({right.Right}); the decision would fall back to the Owner.");
    }

    /// <summary>
    /// Holders a published team edit takes away: a member that had a holder of a serving
    /// relation and has none in the draft, relations whose recipient left, and rights whose
    /// holder left without a new holder of that decision.
    /// </summary>
    internal static IEnumerable<StudioChangeRelation> Unheld(TeamScope scope, TeamDefinition? current, TeamDefinition draft,
        Func<string, string> name)
    {
        if (current is null) yield break;
        var remaining = draft.Members.ToHashSet(StringComparer.Ordinal);
        foreach (var relation in current.Relations.Where(relation => remaining.Contains(Subject(relation))))
        {
            var held = Served.Contains(relation.Kind)
                ? draft.Relations.Any(next => next.Kind == relation.Kind && Subject(next) == Subject(relation))
                : remaining.Contains(relation.To) || relation.IsWorkspaceEscalation;
            if (!held) yield return Relation(scope, relation, name);
        }
        foreach (var right in current.Rights.Where(right => right.Holder != TeamDecisionRight.Owner))
            if (!draft.Rights.Any(next => next.DecisionKind == right.DecisionKind))
                yield return new("decision-right", right.Holder, right.DecisionKind, TeamId(scope),
                    $"{right.Holder} holds {right.DecisionKind} ({right.Right}); the decision would fall back to the Owner.");
    }

    private static StudioChangeRelation Relation(TeamScope scope, TeamRelation relation, Func<string, string> name)
    {
        var (holder, subject) = (Holder(relation), Subject(relation));
        var text = relation.Kind switch
        {
            TeamRelation.ReportsTo => $"{name(subject)} reports to {name(holder)}; {name(subject)} would report to no one.",
            TeamRelation.EscalatesTo => $"{name(subject)} escalates to {name(holder)}; {name(subject)} would have no escalation destination.",
            TeamRelation.SecondOpinionFor => $"{name(holder)} gives second opinions for {name(subject)}; {name(subject)} would have no second-opinion giver.",
            TeamRelation.DecidesDisputesOf => $"{name(holder)} decides disputes of {name(subject)}; {name(subject)} would have no dispute decider.",
            TeamRelation.Informs => $"{name(subject)} informs {name(holder)} ({relation.What}); it would reach no one.",
            _ => $"{name(subject)} hands off to {name(holder)}; the handoff would reach no one.",
        };
        return new(relation.Kind, holder, subject, TeamId(scope), text);
    }

    /// <summary>
    /// AGT-4984: the team files a retirement with handover leaves. A team that lists the member
    /// loses it, and each relation it holds and each decision right goes to the chosen holder or
    /// is left empty. A team that only points at the member (a workspace escalation) changes
    /// only where a holder is chosen; a relation left without one stays for the fixed-limit check.
    /// A relation or right without an explicit choice goes to the successor, if there is one.
    /// </summary>
    internal static IReadOnlyDictionary<TeamScope, TeamDefinition> Handover(StudioDataSnapshot snapshot,
        TeamMemberActivationV1 member, string workspace, TeamMemberHandover? handover,
        IReadOnlyDictionary<string, TeamMemberActivationV1> members)
    {
        var id = member.InstanceId ?? member.TeamMemberId;
        var handles = Handles(member);
        var planned = new Dictionary<TeamScope, TeamDefinition>();
        foreach (var (scope, team) in Teams(snapshot, workspace))
        {
            var listed = team.Members.Contains(id);
            if (!listed && !team.Relations.Any(relation => relation.From == id || relation.To == id)
                && !team.Rights.Any(right => handles.Contains(right.Holder))) continue;
            string? Next(string kind, string subject) => handover?.Relations?.FirstOrDefault(choice =>
                choice.Team == TeamId(scope) && choice.Kind == kind && choice.Subject == subject) is { } choice
                ? choice.NewHolder : handover?.Successor;
            var relations = new List<TeamRelation>();
            foreach (var relation in team.Relations)
            {
                if (relation.From != id && relation.To != id) { relations.Add(relation); continue; }
                if (Holder(relation) != id || Subject(relation) == id)
                {
                    if (!listed) relations.Add(relation);
                    continue;
                }
                var next = Next(relation.Kind, Subject(relation));
                if (next is null || next == Subject(relation))
                {
                    if (!listed) relations.Add(relation);
                    continue;
                }
                var moved = relation.Kind is TeamRelation.SecondOpinionFor or TeamRelation.DecidesDisputesOf
                    ? relation with { From = next } : relation with { To = next };
                if (!relations.Contains(moved) && !team.Relations.Contains(moved)) relations.Add(moved);
            }
            var rights = new List<TeamDecisionRight>();
            foreach (var right in team.Rights)
            {
                if (!handles.Contains(right.Holder)) { rights.Add(right); continue; }
                var next = Next("decision-right", right.DecisionKind);
                if (next is not null && members.GetValueOrDefault(next)?.Handle is { } handle)
                {
                    var moved = right with { Holder = handle };
                    if (!rights.Contains(moved) && !team.Rights.Contains(moved)) rights.Add(moved);
                }
                else if (!listed) rights.Add(right);
            }
            var left = team with
            {
                Members = listed ? team.Members.Where(entry => entry != id).ToArray() : team.Members,
                Relations = relations, Rights = rights,
            };
            if (Json(left) != Json(team)) planned[scope] = left;
        }
        return planned;
    }

    /// <summary>
    /// Fixed-limit violations a retirement adds: the existing team checks run on every team the
    /// handover changes, as <see cref="Handover"/> leaves it; a workspace team check includes
    /// its project teams. Errors already present before the retirement are not the retirement's.
    /// </summary>
    internal static IReadOnlyList<StudioChangeLimit> RetirementLimits(TeamDefinitionEditor editor, StudioDataSnapshot snapshot,
        TeamMemberActivationV1 member, string workspace, TeamMemberHandover? handover,
        IReadOnlyDictionary<string, TeamMemberActivationV1> members)
    {
        var planned = Handover(snapshot, member, workspace, handover, members);
        var after = After(snapshot, planned);
        var limits = new List<StudioChangeLimit>();
        foreach (var (scope, team) in planned)
        {
            var before = editor.Issues(scope, TeamDefinitionEditor.Definition(snapshot, scope)!, snapshot)
                .Where(TeamDefinitionValidator.IsError).Select(issue => (issue.Code, issue.Message)).ToHashSet();
            limits.AddRange(editor.Issues(scope, team, after)
                .Where(issue => TeamDefinitionValidator.IsError(issue) && !before.Contains((issue.Code, issue.Message)))
                .Select(issue => new StudioChangeLimit(issue.Code, issue.Message, issue.MemberIds)));
        }
        return limits.DistinctBy(limit => (limit.Code, limit.Message)).ToArray();
    }

    /// <summary>The snapshot with the planned team files written.</summary>
    internal static StudioDataSnapshot After(StudioDataSnapshot snapshot, IReadOnlyDictionary<TeamScope, TeamDefinition> planned)
    {
        var files = snapshot.Files.ToDictionary(StringComparer.Ordinal);
        foreach (var (scope, team) in planned) files[scope.Path] = Json(team);
        return new(snapshot.CommitSha, files);
    }

    internal static string Json(TeamDefinition team) => System.Text.Json.JsonSerializer.Serialize(team, TeamDefinition.Json);
}
