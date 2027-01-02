using System.Text.Json;
using System.Text.RegularExpressions;
using AgentStudio.Runner;
using AgentStudio.Security;
using AgentStudio.StudioData;

namespace AgentStudio.TeamMembers;

internal sealed partial class TeamDefinitionValidator(IServiceProvider services) : IStudioDataValidator
{
    public bool Matches(string path) => TeamScope.FromPath(path) is not null;

    public string? Error(string path, string content)
    {
        if (!path.EndsWith("/team.json", StringComparison.Ordinal)) return "The team file must be named team.json.";
        try
        {
            StudioDataRepository.CheckPath(path);
            return CheckStructure(TeamScope.FromPath(path)!, TeamDefinition.Parse(content)).FirstOrDefault(IsError)?.Message;
        }
        catch (IOException error) { return error.Message; }
        catch (JsonException error)
        {
            return $"Invalid team definition JSON. {error.Message}";
        }
    }

    public StudioDataValidationError? CandidateError(IReadOnlyDictionary<string, string> previous,
        IReadOnlyDictionary<string, string> candidate)
    {
        if (PortraitError(previous, candidate) is { } missing) return missing;
        var changed = candidate.Keys.Union(previous.Keys, StringComparer.Ordinal)
            .Where(path => Matches(path) && candidate.GetValueOrDefault(path) != previous.GetValueOrDefault(path))
            .Select(path => TeamScope.FromPath(path)!).ToHashSet();
        if (changed.Count == 0) return null;

        // The allow-list is configuration and can shrink later, so it checks only chat models this
        // commit sets. A snapshot load re-runs Error on every file and must not reject a published team.
        var chatModels = services.GetService<IConfiguration>() is { } config
            ? ChatModelAllowList.FromConfiguration(config) : ChatModelAllowList.Builtin;
        foreach (var scope in changed)
        {
            if (!candidate.TryGetValue(scope.Path, out var changedContent)) continue;
            var before = previous.TryGetValue(scope.Path, out var previousContent) ? TeamDefinition.Parse(previousContent) : null;
            if (CheckChatModels(TeamDefinition.Parse(changedContent), before, chatModels).FirstOrDefault() is { } chatIssue)
                return new(scope.Path, (services.GetService<TeamMemberActivationStore>() is { } store
                    ? Named(chatIssue, Members(store, scope.WorkspaceId, validatingCommit: true)) : chatIssue).Message);
        }

        var affected = candidate.Keys.Select(TeamScope.FromPath).OfType<TeamScope>()
            .Where(scope => changed.Contains(scope) || changed.Contains(scope.Workspace));
        foreach (var workspace in affected.GroupBy(scope => scope.Workspace))
        {
            // Activation uses notes backed by this repository. Resolve it only when a team needs validation.
            var activations = services.GetRequiredService<TeamMemberActivationStore>();
            var members = Members(activations, workspace.Key.WorkspaceId, validatingCommit: true);
            var workspaceTeam = candidate.TryGetValue(workspace.Key.Path, out var content) ? TeamDefinition.Parse(content) : null;
            foreach (var scope in workspace)
                if (CheckMembers(TeamDefinition.Parse(candidate[scope.Path]), members, workspaceTeam)
                    .Issues.FirstOrDefault(IsError) is { } issue)
                    return new(scope.Path, Named(issue, members).Message);
        }
        return null;
    }

    // A changed team needs its portraits, and a stored portrait stays while a team names it.
    private StudioDataValidationError? PortraitError(IReadOnlyDictionary<string, string> previous,
        IReadOnlyDictionary<string, string> candidate)
    {
        var removed = previous.Keys.Where(path => TeamPortrait.WorkspaceOf(path) is not null && !candidate.ContainsKey(path))
            .Select(TeamPortrait.WorkspaceOf).ToHashSet(StringComparer.Ordinal);
        foreach (var (path, content) in candidate)
            if (TeamScope.FromPath(path) is { } scope && (removed.Contains(scope.WorkspaceId) || previous.GetValueOrDefault(path) != content)
                && TeamPresentationPolicy.MissingPortraits(scope.WorkspaceId, TeamDefinition.Parse(content), candidate).FirstOrDefault() is { } issue)
                return new(path, (services.GetService<TeamMemberActivationStore>() is { } store
                    ? Named(issue, Members(store, scope.WorkspaceId, validatingCommit: true)) : issue).Message);
        return null;
    }

    // Read one activation snapshot for both team definitions. Handles remain reserved
    // after a rename, so an older version keeps referring to the original holder.
    internal static IReadOnlyDictionary<string, TeamMemberActivationV1> Members(TeamMemberActivationStore activations,
        string workspace, bool validatingCommit = false)
    {
        try
        {
            if (workspace == InstallationModelWatch.ScopeId) return new Dictionary<string, TeamMemberActivationV1>();
            var members = validatingCommit ? activations.InstancesForDataValidation(workspace) : activations.Instances(workspace);
            return members.ToDictionary(member => member.InstanceId!, StringComparer.Ordinal);
        }
        catch (SecurityOperationException error) when (error.Code == "workspace-not-found")
        {
            return new Dictionary<string, TeamMemberActivationV1>();
        }
    }

    internal static IReadOnlyList<TeamDefinitionIssue> CheckStructure(TeamScope scope, TeamDefinition team)
    {
        var issues = new List<TeamDefinitionIssue>();
        if (team.SchemaVersion != 1)
            issues.Add(ValidationError("schema-version", "The team definition schemaVersion must be 1."));
        if (team.WeeklyBudgetUsd is < 0)
            issues.Add(ValidationError("weekly-budget", "The weekly team budget must be zero or greater."));
        try { TeamMemberNamingStrategy.Parse(team.NamingStrategy); }
        catch (JsonException error) { issues.Add(ValidationError("naming-strategy", error.Message)); }
        var members = new HashSet<string>(StringComparer.Ordinal);
        foreach (var member in team.Members)
        {
            if (string.IsNullOrWhiteSpace(member))
                issues.Add(ValidationError("member-id-required", "Every team member needs an instance ID."));
            else if (!members.Add(member))
                issues.Add(ValidationError("duplicate-member", $"Team member '{member}' is listed more than once.", member));
        }

        foreach (var (member, settings) in team.MemberSettings ?? new Dictionary<string, TeamMemberSettings>())
        {
            if (string.IsNullOrWhiteSpace(member))
                issues.Add(ValidationError("member-settings-id", "Member settings need a team member instance ID."));
            else if (settings.Chat is { } chat && (string.IsNullOrWhiteSpace(chat.Cli) || string.IsNullOrWhiteSpace(chat.Model)))
                issues.Add(ValidationError("member-chat-model", $"The chat model of team member '{member}' needs a CLI and a model.", member));
        }

        issues.AddRange(TeamPresentationPolicy.CheckLimits(team));

        var relations = new List<TeamRelation>();
        foreach (var relation in team.Relations)
        {
            if (relation is null)
            {
                issues.Add(ValidationError("relation-required", "Every team relation must be an object."));
                continue;
            }
            var (kind, from, to, target, what, when) = relation;
            if (kind is not (TeamRelation.ReportsTo or TeamRelation.EscalatesTo or TeamRelation.SecondOpinionFor
                or TeamRelation.DecidesDisputesOf or TeamRelation.Informs or TeamRelation.HandsOffTo))
                issues.Add(ValidationError("relation-kind", $"Unknown relation '{kind}' from '{from}' to '{to}'.", from, to));
            if (target is not null && (!relation.IsWorkspaceEscalation || scope.ProjectId is null))
                issues.Add(ValidationError("relation-target-team", $"Relation from '{from}' to '{to}' cannot target team '{target}'.", from, to));
            if (!members.Contains(from) || (relation.IsWorkspaceEscalation ? string.IsNullOrWhiteSpace(to) : !members.Contains(to)))
                issues.Add(ValidationError("relation-member", $"Relation '{kind}' from '{from}' to '{to}' refers to an unlisted team member.", from, to));
            if (kind == TeamRelation.Informs ? what is not ("report" or "handoff" or "alarm") || string.IsNullOrWhiteSpace(when)
                : what is not null || when is not null)
                issues.Add(ValidationError("relation-communication", $"Relation '{kind}' from '{from}' to '{to}' has invalid communication fields.", from, to));
            relations.Add(relation);
        }

        foreach (var reports in relations.Where(relation => relation.Kind == TeamRelation.ReportsTo).GroupBy(relation => relation.From))
        {
            var managers = reports.Select(relation => relation.To).Distinct(StringComparer.Ordinal).ToArray();
            if (managers.Length > 1)
                issues.Add(ValidationError("multiple-reports-to", $"Team member '{reports.Key}' reports to more than one place ({string.Join(", ", managers)}).", [reports.Key, .. managers]));
        }
        CheckCycles(relations, TeamRelation.ReportsTo, issues);
        CheckCycles(relations, TeamRelation.EscalatesTo, issues);
        var opinions = relations.Where(relation => relation.Kind == TeamRelation.SecondOpinionFor)
            .Select(relation => (relation.From, relation.To)).ToHashSet();
        foreach (var dispute in relations.Where(relation => relation.Kind == TeamRelation.DecidesDisputesOf))
        {
            if (dispute.From == dispute.To)
                issues.Add(ValidationError("self-dispute", $"Team member '{dispute.From}' cannot decide its own disputes.", dispute.From));
            else if (opinions.Contains((dispute.From, dispute.To)))
                issues.Add(ValidationError("second-opinion-dispute", $"Team member '{dispute.From}' gives second opinions for '{dispute.To}' and cannot decide its disputes.", dispute.From, dispute.To));
        }

        foreach (var right in team.Rights)
        {
            if (right is null)
            {
                issues.Add(ValidationError("right-required", "Every decision right must be an object."));
                continue;
            }
            if (right.Team != scope || !IsDecisionKind(right.DecisionKind)
                || right.Holder != TeamDecisionRight.Owner && !TeamMemberNotesMarkdown.IsHandle(right.Holder)
                || right.Right is not (TeamDecisionRight.Alone or TeamDecisionRight.WithSecondOpinion
                    or TeamDecisionRight.UpwardOnly or TeamDecisionRight.OwnerOnly))
                issues.Add(ValidationError("right-format", $"Decision right '{right.DecisionKind}' for '{right.Holder}' has an invalid team, kind, holder or mode."));
            if (right.DecisionKind == OperatorOperationIds.CardAcceptance)
            {
                if (right.Mode is not (null or TeamDecisionRight.Shadow or TeamDecisionRight.Act)
                    || right.OwnerKeptCardKinds?.Any(string.IsNullOrWhiteSpace) == true
                    || right.Right is not (TeamDecisionRight.WithSecondOpinion or TeamDecisionRight.OwnerOnly))
                    issues.Add(ValidationError("acceptance-right-format", "Acceptance requires a second opinion or the Owner, a shadow or act mode, and nonempty card kind names."));
            }
            else if (right.Mode is not null || right.OwnerKeptCardKinds is not null)
                issues.Add(ValidationError("right-format", "Acceptance mode and owner-kept card kinds apply only to card.acceptance."));
        }
        return issues;
    }

    /// <summary>
    /// Member chat models this team sets that the chat model allow-list refuses (AGT-5166).
    /// A chat model unchanged since <paramref name="previous"/> was accepted before and stays.
    /// </summary>
    internal static IReadOnlyList<TeamDefinitionIssue> CheckChatModels(TeamDefinition team, TeamDefinition? previous,
        ChatModelAllowList chatModels)
    {
        var issues = new List<TeamDefinitionIssue>();
        foreach (var (member, settings) in team.MemberSettings ?? new Dictionary<string, TeamMemberSettings>())
        {
            if (settings.Chat is not { } chat || string.IsNullOrWhiteSpace(chat.Cli) || string.IsNullOrWhiteSpace(chat.Model)
                || previous?.MemberSettings?.GetValueOrDefault(member)?.Chat == chat) continue;
            if (ChatModelPolicy.Resolve(chatModels, chat.Cli, chat.Model, chat.Effort).Refusal is { } refusal)
                issues.Add(ValidationError("member-chat-model", $"The chat model of team member '{member}' is not allowed. {refusal}", member));
        }
        return issues;
    }

    internal sealed record MemberChecks(IReadOnlyDictionary<string, string> Holders, IReadOnlyList<TeamDefinitionIssue> Issues);

    internal static MemberChecks CheckMembers(TeamDefinition team,
        IReadOnlyDictionary<string, TeamMemberActivationV1> members, TeamDefinition? workspaceTeam)
    {
        var issues = new List<TeamDefinitionIssue>();
        var byHandle = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var id in team.Members)
        {
            if (!members.TryGetValue(id, out var member))
            {
                issues.Add(ValidationError("unknown-member", $"Team member '{id}' was not found in this workspace.", id));
                continue;
            }
            foreach (var handle in member.PreviousHandles.Prepend(member.Handle).OfType<string>())
                byHandle[handle] = id;
        }

        var workspaceMembers = workspaceTeam?.Members.ToHashSet(StringComparer.Ordinal);
        foreach (var relation in team.Relations.Where(relation => relation.IsWorkspaceEscalation))
            if (workspaceMembers?.Contains(relation.To) != true)
                issues.Add(ValidationError("workspace-escalation-member",
                    $"Team member '{relation.From}' escalates to '{relation.To}', who is missing from the workspace team.", relation.From, relation.To));

        var opinions = team.Relations.Where(relation => relation.Kind == TeamRelation.SecondOpinionFor)
            .Select(relation => relation.To).ToHashSet(StringComparer.Ordinal);
        var rights = new HashSet<(string Holder, string DecisionKind)>();
        var top = team.Top();
        foreach (var entry in team.Rights)
        {
            if (entry.Holder == TeamDecisionRight.Owner)
            {
                CheckRight(entry, TeamDecisionRight.Owner, null);
                continue;
            }
            if (byHandle.TryGetValue(entry.Holder, out var id))
                CheckRight(entry, id, members[id]);
            else
                issues.Add(ValidationError("unknown-holder", $"Decision right '{entry.DecisionKind}' names '{entry.Holder}', who is missing from this team."));
        }
        return new(byHandle, issues);

        void CheckRight(TeamDecisionRight entry, string id, TeamMemberActivationV1? member)
        {
            if (!rights.Add((id, entry.DecisionKind)))
                issues.Add(ValidationError("duplicate-right", $"'{entry.Holder}' has multiple rights for '{entry.DecisionKind}'.", id));
            if (entry.Right == TeamDecisionRight.OwnerOnly) return;
            if (TeamAuthority.IsDelegated(entry.DecisionKind))
            {
                if (member is null || id != top || entry.Right != TeamDecisionRight.Alone)
                    issues.Add(ValidationError("team-top-required", "Only the team top can hold a team hiring or editing grant.", id));
                return;
            }
            if (ReleaseManagerRole.ReleaseDecisions.Contains(entry.DecisionKind) && (member is null || !ReleaseManagerRole.Is(member)))
                issues.Add(ValidationError("role-limit", $"Only the Release manager may hold '{entry.DecisionKind}'.", id));
            else if (member is null || !CanDelegate(entry.DecisionKind))
                issues.Add(ValidationError("owner-only-operation", $"'{entry.Holder}' cannot hold '{entry.Right}' for the owner-only operation '{entry.DecisionKind}'.", id));
            else if (entry.Right is TeamDecisionRight.Alone or TeamDecisionRight.WithSecondOpinion
                && !Grantable(member).Contains(entry.DecisionKind))
                issues.Add(ValidationError("role-limit", $"'{entry.Holder}' ({id}) exceeds the Agent role limit for '{entry.DecisionKind}'.", id));
            if (entry.Right == TeamDecisionRight.WithSecondOpinion && !opinions.Contains(id))
                issues.Add(new("warning", "missing-second-opinion",
                    $"'{entry.Holder}' ({id}) needs a second-opinion giver for '{entry.DecisionKind}'.", id));
        }
    }

    internal static IReadOnlyList<string> Grantable(TeamMemberActivationV1 member)
    {
        var operations = TeamMemberAutonomy.Grantable(member.Descriptor, member.Attributes.Autonomy);
        if (!operations.Contains(OperatorOperationIds.TeamMemberDecisionRequest)) return operations;
        return ReleaseManagerRole.Is(member)
            ? [.. operations, OperatorOperationIds.CardAcceptance, .. ReleaseManagerRole.ReleaseDecisions]
            : [.. operations, OperatorOperationIds.CardAcceptance];
    }

    /// <summary>
    /// The issue as people read it: a member's name instead of its instance ID. <c>MemberIds</c> keeps the
    /// IDs. An ID that matches no member of the workspace has no name and stays as the only reference.
    /// </summary>
    internal static TeamDefinitionIssue Named(TeamDefinitionIssue issue,
        IReadOnlyDictionary<string, TeamMemberActivationV1> members) => issue with
        {
            Message = InstanceIdPattern().Replace(issue.Message, match =>
                members.GetValueOrDefault(match.Value) is { } member ? member.DisplayName ?? member.Descriptor.Title : match.Value),
        };

    internal static bool IsError(TeamDefinitionIssue issue) => issue.Severity == "error";

    internal static bool IsDecisionKind(string kind) => kind.Length <= 100 && DecisionKindPattern().IsMatch(kind);

    // Reuse the existing role-operation surface. Unknown and human-only operations
    // stay with the owner. The team editor validates its two grants separately.
    internal static bool CanDelegate(string kind) =>
        (TeamMemberAutonomy.AllOperations.Contains(kind) || OperatorOperationCatalog.ScopedTeamMemberOperations.Contains(kind))
            && OperatorOperationCatalog.Find(kind) is { Tier: OperatorTier.T0 or OperatorTier.T1 }
        || kind == "dispatch.shadow.record" || ReleaseManagerRole.ReleaseDecisions.Contains(kind);

    private static void CheckCycles(IReadOnlyList<TeamRelation> relations, string kind, List<TeamDefinitionIssue> issues)
    {
        var edges = relations.Where(relation => relation.Kind == kind && !relation.IsWorkspaceEscalation)
            .ToLookup(relation => relation.From, relation => relation.To, StringComparer.Ordinal);
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var active = new HashSet<string>(StringComparer.Ordinal);
        var path = new List<string>();
        var pending = new Stack<(string Id, bool Exit)>();
        foreach (var root in edges)
        {
            pending.Push((root.Key, false));
            while (pending.TryPop(out var frame))
            {
                if (frame.Exit)
                {
                    active.Remove(frame.Id);
                    path.RemoveAt(path.Count - 1);
                    continue;
                }
                if (active.Contains(frame.Id))
                {
                    var cycle = path.Skip(path.IndexOf(frame.Id)).ToArray();
                    issues.Add(ValidationError("hierarchy-cycle", $"The '{kind}' relations contain a cycle ({string.Join(" -> ", cycle.Append(frame.Id))}).", cycle));
                }
                if (!visited.Add(frame.Id)) continue;
                active.Add(frame.Id);
                path.Add(frame.Id);
                pending.Push((frame.Id, true));
                foreach (var next in edges[frame.Id].Reverse())
                    pending.Push((next, false));
            }
        }
    }

    private static TeamDefinitionIssue ValidationError(string code, string message, params string[] memberIds) => new("error", code, message, memberIds);

    [GeneratedRegex(@"\A[a-z][a-z0-9]*(?:[.-][a-z0-9]+)*\z")]
    private static partial Regex DecisionKindPattern();

    [GeneratedRegex(@"\bprs_[A-Za-z0-9_-]+")]
    private static partial Regex InstanceIdPattern();
}
