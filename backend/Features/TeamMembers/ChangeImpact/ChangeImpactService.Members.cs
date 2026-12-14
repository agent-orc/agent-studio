using AgentStudio.Cli;
using AgentStudio.DecisionRecords;
using AgentStudio.Goals;
using AgentStudio.Security;
using AgentStudio.Shared;
using AgentStudio.StudioData;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.TeamMembers;

/// <summary>AGT-4977: previews of team member settings, retirements, role adoptions, team publications and hires.</summary>
internal sealed partial class ChangeImpactService
{
    internal const string Measured = "measured";
    internal const string HireEstimate = "hire-estimate";
    internal const string Allowance = "allowance";
    internal const string PriceUnknown = "price-unknown";
    internal const string TeamCost = "team";
    internal const string InactiveMember = "inactive";

    /// <summary>
    /// A team member settings change (model category), role adoption or retirement. Its users
    /// are the relations it is part of, the goals it owns and the decision rights it holds.
    /// </summary>
    private StudioChangePreview Member(string workspace, string id, ChangePreviewProposal change)
    {
        var member = activations.FindInstance(workspace, id) ?? throw NotFound();
        id = member.InstanceId ?? member.TeamMemberId;
        var action = change.Action ?? Settings;
        var snapshot = data.Exists ? data.ReadSnapshot(refreshRemote: false) : StudioDataSnapshot.Empty;
        var teams = ChangeImpactTeams.Teams(snapshot, workspace);
        var members = Instances(workspace).ToDictionary(row => row.InstanceId ?? row.TeamMemberId, StringComparer.Ordinal);
        string Named(string key) => Name(members.GetValueOrDefault(key), key);
        var handles = ChangeImpactTeams.Handles(member);
        var preview = Empty(StudioVersionKinds.TeamMember, id, action) with
        {
            UsedBy = MemberUses(workspace, member, teams, handles, Named),
            OpenCards = Cards(workspace, member),
            RunningDecisions = Running(decisions.List(StudioVersionKinds.TeamMember, id)),
        };
        if (action == Retire && member.State != TeamMemberStates.Retired)
            TeamHandover.Validate(snapshot, member, workspace, change.Handover, members);
        return action switch
        {
            Retire => preview with
            {
                UnheldRelations = teams.SelectMany(team => ChangeImpactTeams.Unheld(team.Scope, team.Definition, id, handles, Named)).ToArray(),
                WeeklyCost = RetireCost(workspace, member),
                Violations = member.State == TeamMemberStates.Retired ? []
                    : ChangeImpactTeams.RetirementLimits(editor, snapshot, member, workspace, change.Handover, members),
                Successors = TeamHandover.Successors(snapshot, member, workspace, members)
                    .Select(mate => new StudioChangeUser(StudioVersionKinds.TeamMember, mate.InstanceId!, Named(mate.InstanceId!),
                        mate.Descriptor.Title)).ToArray(),
            },
            Adopt => preview with { WeeklyCost = AdoptCost(workspace, member) },
            Settings => preview with { WeeklyCost = SettingsCost(workspace, member, change) },
            _ => throw Invalid("A team member change is settings, adopt or retire."),
        };
    }

    private IReadOnlyList<StudioChangeUser> MemberUses(string workspace, TeamMemberActivationV1 member,
        IReadOnlyList<(TeamScope Scope, TeamDefinition Definition)> teams, IReadOnlySet<string> handles, Func<string, string> name)
    {
        var id = member.InstanceId ?? member.TeamMemberId;
        var users = new List<StudioChangeUser>();
        foreach (var (scope, team) in teams)
        {
            var place = scope.ProjectId ?? "workspace team";
            foreach (var relation in team.Relations.Where(relation => relation.From == id || relation.To == id))
                users.Add(new("relation", $"{relation.Kind}:{relation.From}:{relation.To}",
                    $"{name(relation.From)} {relation.Kind.Replace('-', ' ')} {name(relation.To)}", place));
            foreach (var right in team.Rights.Where(right => handles.Contains(right.Holder)))
                users.Add(new("decision-right", right.DecisionKind, right.DecisionKind, $"{right.Right} · {place}"));
        }
        foreach (var project in projects.List().Where(project => project.WorkspaceId == workspace && !project.Archived))
        {
            GoalList? list;
            try { list = goals.List(project.Id); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { continue; }
            foreach (var goal in list?.Items.Where(goal => goal.OwnerInstanceId == id) ?? [])
                users.Add(new(StudioVersionKinds.Goal, project.Id + ":" + goal.Key, goal.Title, $"Owner · {goal.Key}"));
        }
        return users;
    }

    /// <summary>
    /// Open cards the member claimed (promoted from its items or created by its sessions) and
    /// cards that wait on it (a pending Card steward brief hold).
    /// </summary>
    private IReadOnlyList<StudioChangeCard> Cards(string workspace, TeamMemberActivationV1 member)
    {
        var id = member.InstanceId ?? member.TeamMemberId;
        var inWorkspace = projects.List().Where(project => project.WorkspaceId == workspace).ToArray();
        var promoted = items.List(workspace).Where(item => (item.InstanceId ?? item.TeamMemberId) == id
            && item.PromotedTaskKey is { Length: > 0 }).Select(item => item.PromotedTaskKey!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var waiting = decisions.PendingBriefHolds().Where(hold => hold.InstanceId == id && hold.TaskId is not null)
            .Select(hold => hold.TaskId!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var creator = TeamMemberDataNames.LegacyIdPrefix + member.TeamMemberId + "/";
        var cards = new List<StudioChangeCard>();
        foreach (var card in scanner.ScanAllJobs())
        {
            if (card.State is TaskStates.Completed or TaskStates.Archive) continue;
            var project = inWorkspace.FirstOrDefault(row => ProjectAccessAuthorization.Matches(row, card.ProjectName));
            if (project is null) continue;
            var key = card.TaskKey is { Length: > 0 } taskKey ? taskKey : card.Id;
            if (waiting.Contains(card.Id) || waiting.Contains(key))
                cards.Add(new(project.Id, key, card.Title, card.State, "waiting"));
            else if (promoted.Contains(card.Id) || promoted.Contains(key)
                || card.CreatedBy.StartsWith(creator, StringComparison.Ordinal))
                cards.Add(new(project.Id, key, card.Title, card.State, "claimed"));
        }
        return cards;
    }

    /// <summary>What <see cref="TeamChangeLog.MemberCost"/> rests on: the hire estimate, measured spend, or nothing yet.</summary>
    private static string CostBasis(TeamMemberActivationV1 member, decimal cost) =>
        member.Hiring is not null ? HireEstimate : cost > 0 ? Measured : Allowance;

    private static bool Inactive(TeamMemberActivationV1 member) =>
        member.State is TeamMemberStates.Retired or TeamMemberStates.Inactive;

    private StudioChangeCost RetireCost(string workspace, TeamMemberActivationV1 member)
    {
        if (Inactive(member)) return new(0, 0, InactiveMember);
        var weekly = changes.MemberCost(workspace, member);
        return new(weekly, 0, CostBasis(member, weekly));
    }

    /// <summary>
    /// A model category change scales the weekly cost by the list price of the model the
    /// category routes to. A hired member keeps the model of its hire, so its cost stays.
    /// </summary>
    private StudioChangeCost SettingsCost(string workspace, TeamMemberActivationV1 member, ChangePreviewProposal change)
    {
        if (change.ModelCategory is { } requested && !TeamMemberModelCategory.IsValid(requested))
            throw Invalid($"Unknown model category '{requested}'.");
        var role = member.Descriptor.Model.CapabilityClass ?? TeamMemberModelCategory.Default;
        var current = member.Settings.Attributes?.ModelCategory ?? role;
        var next = change.ResetModelCategory ? role : change.ModelCategory ?? current;
        var thinking = member.Descriptor.Model.Thinking;
        return Cost(workspace, member, (current, thinking), (next, thinking));
    }

    /// <summary>Adopting a new Agent role revision can change the model category and thinking level the role sets.</summary>
    private StudioChangeCost AdoptCost(string workspace, TeamMemberActivationV1 member)
    {
        var entry = activations.List(workspace).TeamMembers.FirstOrDefault(row => row.Id == member.RoleId);
        var saved = member.Settings.Attributes?.ModelCategory;
        var before = (saved ?? member.Descriptor.Model.CapabilityClass ?? TeamMemberModelCategory.Default,
            member.Descriptor.Model.Thinking);
        var after = entry is null ? before
            : (saved ?? entry.Descriptor.Model.CapabilityClass ?? TeamMemberModelCategory.Default, entry.Descriptor.Model.Thinking);
        return Cost(workspace, member, before, after);
    }

    private StudioChangeCost Cost(string workspace, TeamMemberActivationV1 member, (string Category, string Thinking) before,
        (string Category, string Thinking) after)
    {
        if (Inactive(member)) return new(0, 0, InactiveMember);
        var weekly = changes.MemberCost(workspace, member);
        var basis = CostBasis(member, weekly);
        if (member.Hiring is not null || before == after) return new(weekly, weekly, basis);
        var (old, next) = (Price(before), Price(after));
        if (old is not > 0 || next is null) return new(weekly, weekly, PriceUnknown);
        if (basis == Allowance)
        {
            // No measured spend yet: the weekly token allowance at the list price, input and output averaged.
            var millions = member.Allowance.TokensPerWeek / 1_000_000m;
            return new(Round(millions * old.Value / 2), Round(millions * next.Value / 2), Allowance);
        }
        return new(weekly, Round(weekly * next.Value / old.Value), basis);
    }

    private decimal? Price((string Category, string Thinking) model) =>
        TeamMemberModelCategory.Rank(model.Category, model.Thinking, Now, pricing, null).FirstOrDefault()?.PricePerMillion;

    private static decimal Round(decimal value) => decimal.Round(value, 4);

    /// <summary>
    /// A team publication: relations and rights the draft leaves without a holder, the cards
    /// and decisions of members it removes, the team's weekly cost before and after, and the
    /// fixed-limit errors of the editor check. A hire adds the candidate's estimated cost.
    /// </summary>
    private StudioChangePreview Team(string id, ChangePreviewProposal change)
    {
        var scope = StudioVersionIdentity.TeamScopeOf(id) is { } found && workspaces.Find(found.WorkspaceId) is not null
            ? new TeamScope(found.WorkspaceId, found.ProjectId) : throw Invalid("A team id is '<workspace>' or '<workspace>:<project>'.");
        var snapshot = data.ReadSnapshot(refreshRemote: false);
        var current = TeamDefinitionEditor.Definition(snapshot, scope);
        var members = TeamDefinitionValidator.Members(activations, scope.WorkspaceId);
        string Named(string key) => Name(members.GetValueOrDefault(key), key);
        var before = changes.WeeklyCost(scope, current, members);
        var action = change.Action ?? Publish;
        var users = (current?.Members ?? []).Select(member => new StudioChangeUser(StudioVersionKinds.TeamMember, member,
            Named(member), members.GetValueOrDefault(member)?.Descriptor.Title)).ToList();
        if (scope.ProjectId is null)
            users.AddRange(ChangeImpactTeams.Teams(snapshot, scope.WorkspaceId).Where(team => team.Scope.ProjectId is not null)
                .Select(team => new StudioChangeUser(StudioVersionKinds.Team, ChangeImpactTeams.TeamId(team.Scope),
                    team.Scope.ProjectId!, "Project team")));
        var preview = Empty(StudioVersionKinds.Team, ChangeImpactTeams.TeamId(scope), action) with { UsedBy = users };
        if (action == Hire)
        {
            if (change.ShortlistId is not { Length: > 0 } shortlist || change.Candidate is not { Length: > 0 } candidate)
                throw Invalid("A hire preview names the shortlist and the candidate.");
            var (list, chosen) = hiring.Select(scope, new HiringSelection(shortlist, candidate));
            return preview with
            {
                WeeklyCost = new(before, before + chosen.WeeklyUsd, "candidate-estimate"),
                Violations = chosen.WeeklyUsd > list.Answers.WeeklyBudgetUsd
                    ? [new("hiring-budget-exceeded", "This candidate's estimated weekly cost exceeds the budget.", [])]
                    : [],
            };
        }
        if (action != Publish) throw Invalid("A team change is publish or hire.");
        if (change.Definition is not { ValueKind: System.Text.Json.JsonValueKind.Object } raw)
            throw Invalid("A team preview needs the draft definition.");
        var draft = TeamDefinition.Parse(raw.GetRawText());
        var removed = (current?.Members ?? []).Except(draft.Members, StringComparer.Ordinal)
            .Select(member => members.GetValueOrDefault(member)).OfType<TeamMemberActivationV1>().ToArray();
        return preview with
        {
            UnheldRelations = ChangeImpactTeams.Unheld(scope, current, draft, Named).ToArray(),
            OpenCards = removed.SelectMany(member => Cards(scope.WorkspaceId, member)).ToArray(),
            RunningDecisions = Running(removed.SelectMany(member =>
                decisions.List(StudioVersionKinds.TeamMember, member.InstanceId ?? member.TeamMemberId))),
            WeeklyCost = new(before, changes.WeeklyCost(scope, draft, members), TeamCost),
            Violations = change.TemplateDraft ? [] : editor.Issues(scope, draft, snapshot).Where(TeamDefinitionValidator.IsError)
                .Select(issue => new StudioChangeLimit(issue.Code, issue.Message, issue.MemberIds)).ToArray(),
        };
    }
}
