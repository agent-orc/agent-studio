using System.Text.Json;
using System.Security.Cryptography;
using System.Text;
using AgentStudio.DecisionRecords;
using AgentStudio.Security;
using AgentStudio.StudioData;

namespace AgentStudio.TeamMembers;

internal sealed record TeamEditorMember(string Id, string Name, string Handle, IReadOnlyList<string> PreviousHandles,
    string RoleId, string Role, string Revision, string State, TeamMemberPlace? Place, IReadOnlyList<string> Grantable);
internal sealed record TeamEditorRole(string Id, string Title, string Revision, int AvailableSlots);
internal sealed record TeamEditorOperation(string Id, string Title, bool OwnerOnly);
internal sealed record TeamEditorState(TeamScope Scope, string Owner, TeamDefinition Definition, string? Version,
    IReadOnlyList<TeamEditorMember> Members, IReadOnlyList<TeamEditorRole> Roles,
    IReadOnlyList<TeamEditorOperation> Operations, IReadOnlyList<string> WorkspaceMembers,
    TeamMemberNamingStrategy? InstallationNamingStrategy = null, bool PresentationWrite = false);
internal sealed record TeamEditorDraft(TeamDefinition Definition, string? BaseVersion, string? Reason = null);
internal sealed record TeamEditorCheck(IReadOnlyList<TeamDefinitionIssue> Issues);
internal sealed record TeamEditorPublication(string? Version, IReadOnlyList<TeamDefinitionIssue> Issues);

internal sealed class TeamDefinitionEditor(StudioDataRepository data, TeamMemberActivationStore activations, TeamChangeLog changes,
    IConfiguration configuration)
{
    private static readonly TeamDefinition EmptyTeam = new(1, [], [], []);
    private static readonly TeamEditorOperation[] Operations = OperatorOperationCatalog.Operations
        .Select(operation => new TeamEditorOperation(operation.Id, operation.Title, !TeamDefinitionValidator.CanDelegate(operation.Id)))
        .Concat([
            new("dispatch.shadow.record", "Record a Shadow dispatch", false),
            new(TeamAuthority.Hire, "Hire team members", false),
            new(TeamAuthority.Edit, "Publish team versions", false),
        ])
        .DistinctBy(operation => operation.Id)
        .OrderBy(operation => operation.Title, StringComparer.Ordinal).ToArray();

    internal TeamEditorState Load(TeamScope scope, StudioUser owner) => Load(scope, owner.DisplayName);

    internal TeamEditorState Load(TeamScope scope, string owner)
    {
        var snapshot = data.ReadSnapshot(refreshRemote: true);
        var catalogue = activations.List(scope.WorkspaceId);
        var members = catalogue.Instances.Select(Member).ToArray();
        var place = new TeamMemberPlace(scope.ProjectId is null ? TeamMemberPlaces.Workspace : TeamMemberPlaces.Project,
            scope.ProjectId ?? scope.WorkspaceId);
        var roles = catalogue.TeamMembers.Select(role => new TeamEditorRole(role.Id, role.Title, role.Revision,
            role.Id != SteeringPolicy.Id && role.Descriptor.AllowsPlace(place.Kind)
                ? Math.Max(0, (role.Descriptor.MaxPerPlace ?? 1) - members.Count(member =>
                    member.RoleId == role.Id && member.Place == place && member.State != TeamMemberStates.Retired))
                : 0)).OrderBy(role => role.Title, StringComparer.Ordinal).ToArray();
        return new(scope, owner, Definition(snapshot, scope) ?? EmptyTeam, Version(snapshot, scope),
            members, roles, Operations, scope.ProjectId is null ? [] : Definition(snapshot, scope.Workspace)?.Members ?? [],
            InstallationNaming(snapshot), WritesPresentation);
    }

    /// <summary>The last changes of the look and voice of a team, newest first (AGT-5550).</summary>
    internal TeamLookHistory LookHistory(TeamScope scope) => TeamLookHistory.Read(data, scope);

    // AGT-4985: the editor shows the installation default as the preselected strategy.
    private static TeamMemberNamingStrategy InstallationNaming(StudioDataSnapshot snapshot) =>
        snapshot.Files.TryGetValue(TeamMemberNamingSettings.Path, out var settings)
            ? TeamMemberNamingSettings.Parse(settings) ?? TeamMemberNamingStrategy.Default
            : TeamMemberNamingStrategy.Default;

    internal static TeamEditorMember Member(TeamMemberActivationV1 member) =>
        new(member.InstanceId!, member.DisplayName!, member.Handle!, member.PreviousHandles, member.RoleId!,
            member.Descriptor.Title, member.DescriptorRevision, member.State, member.Place,
            TeamDefinitionValidator.Grantable(member));

    internal TeamEditorCheck Check(TeamScope scope, TeamDefinition definition)
    {
        var snapshot = data.ReadSnapshot(refreshRemote: true);
        return new(Issues(scope, definition, snapshot));
    }

    internal TeamEditorPublication Publish(TeamScope scope, TeamEditorDraft draft, TeamActor actor)
    {
        lock (changes.Gate) return PublishLocked(scope, draft, actor);
    }

    private TeamEditorPublication PublishLocked(TeamScope scope, TeamEditorDraft draft, TeamActor actor)
    {
        var snapshot = data.ReadSnapshot(refreshRemote: true);
        var version = Version(snapshot, scope);
        var current = Definition(snapshot, scope);
        var issues = Issues(scope, draft.Definition, snapshot);
        var members = TeamDefinitionValidator.Members(activations, scope.WorkspaceId);
        if (actor.MemberId is not null) TeamAuthority.Require(actor, current, members, TeamAuthority.Edit);
        if (issues.Any(TeamDefinitionValidator.IsError)) return new(version, issues);
        if (actor.MemberId is not null) TeamAuthority.RequireEdit(actor, current, draft.Definition, members);

        var content = JsonSerializer.Serialize(draft.Definition, TeamDefinition.Json);
        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content)));
        var source = StudioDecisionWriter.Source("team-change", scope.Path, "edit", draft.BaseVersion, digest, actor.Identity);
        // A retry after an interrupted response returns the already active version.
        if (current is not null && content == JsonSerializer.Serialize(current, TeamDefinition.Json))
        {
            if (changes.Intent(source) is { } retry)
                changes.Finish(source, retry, retry.Change with { AfterVersion = version });
            return new(version, issues);
        }
        if (draft.BaseVersion != version)
            throw new SecurityOperationException(409, "team-version-changed", "The active team version changed. Reload the team before publishing.");

        var grantChanged = !((current?.Rights ?? []).Where(right => TeamAuthority.IsDelegated(right.DecisionKind)).ToHashSet()
            .SetEquals(draft.Definition.Rights.Where(right => TeamAuthority.IsDelegated(right.DecisionKind))));
        var target = scope.ProjectId ?? scope.WorkspaceId;
        var intent = changes.Prepare(source, actor,
            new(scope.WorkspaceId, scope.ProjectId, "edit", TeamChangeLog.Snapshot(current), TeamChangeLog.Snapshot(draft.Definition),
                changes.WeeklyCost(scope, draft.Definition, members) - changes.WeeklyCost(scope, current, members),
                BeforeVersion: version, PreviousTemplateOrigin: snapshot.Files.GetValueOrDefault(TeamTemplateOrigin.PathFor(scope))),
            grantChanged ? $"Change team grants for {target}" : $"Publish team for {target}",
            TeamChangeLog.Reason(draft.Reason, grantChanged ? "The Owner changed the team grants." : "Published a new team version."));
        string? commit;
        try
        {
            var files = new Dictionary<string, string?> { [scope.Path] = content };
            if (current is null && snapshot.Files.ContainsKey(TeamTemplateOrigin.PathFor(scope)))
                files[TeamTemplateOrigin.PathFor(scope)] = null;
            commit = data.Write(snapshot.CommitSha, files, Author(actor), $"Publish team for {target}");
        }
        catch (IOException)
        {
            var latest = data.ReadSnapshot(refreshRemote: false);
            if (latest.CommitSha == snapshot.CommitSha)
            {
                var currentIssues = Issues(scope, draft.Definition, latest);
                if (currentIssues.Any(TeamDefinitionValidator.IsError)) return new(version, currentIssues);
                throw;
            }
            var latestVersion = Version(latest, scope);
            if (latest.Files.GetValueOrDefault(scope.Path) == content)
            {
                changes.Finish(source, intent, intent.Change with { AfterVersion = latestVersion });
                return new(latestVersion, issues);
            }
            if (latestVersion != version)
                throw new SecurityOperationException(409, "team-version-changed", "The active team version changed. Reload the team before publishing.");
            throw new SecurityOperationException(409, "team-data-changed", "Studio data changed during publishing. Check the draft and try again.");
        }
        changes.Finish(source, intent, intent.Change with { AfterVersion = commit });
        return new(commit, issues);
    }

    internal void Restore(TeamScope scope, StudioTeamChange change, TeamActor actor)
    {
        var snapshot = data.ReadSnapshot(refreshRemote: true);
        var version = Version(snapshot, scope);
        var content = change.Before?.GetRawText();
        var origin = TeamTemplateOrigin.PathFor(scope);
        if (snapshot.Files.GetValueOrDefault(scope.Path) == content
            && snapshot.Files.GetValueOrDefault(origin) == change.PreviousTemplateOrigin) return;
        if (change.AfterVersion != version)
            throw new SecurityOperationException(409, "team-version-changed", "A later team version is active.");
        if (content is not null && !WritesPresentation && TeamPresentationPolicy.Adds(Definition(snapshot, scope), TeamDefinition.Parse(content)))
            throw new SecurityOperationException(409, "presentation-off", PresentationOff);
        data.Write(snapshot.CommitSha, new Dictionary<string, string?>
            { [scope.Path] = content, [origin] = change.PreviousTemplateOrigin },
            Author(actor), $"Restore team for {scope.ProjectId ?? scope.WorkspaceId}");
    }

    private const string PresentationOff =
        "This installation does not write look and voice yet. The operator turns on " + TeamPresentationPolicy.WriteSetting + ".";

    // Off by default: a Studio version without these fields refuses a team file that has them.
    private bool WritesPresentation => configuration.GetValue(TeamPresentationPolicy.WriteSetting, false);

    internal static StudioDataAuthor Author(TeamActor actor) => actor.Human is { } owner
        ? StudioDataAuthor.For(owner.User)
        : new(actor.Name, Uri.EscapeDataString(actor.MemberId!) + "@users.agent-studio.invalid");

    internal IReadOnlyList<TeamDefinitionIssue> Issues(TeamScope scope, TeamDefinition definition, StudioDataSnapshot snapshot,
        IReadOnlyList<TeamMemberActivationV1>? planned = null)
    {
        var members = TeamDefinitionValidator.Members(activations, scope.WorkspaceId).Values
            .Concat(planned ?? []).ToDictionary(member => member.InstanceId!, StringComparer.Ordinal);
        var issues = CollectIssues(scope, definition, snapshot, members);
        issues.AddRange(TeamPresentationPolicy.MissingPortraits(scope.WorkspaceId, definition, snapshot.Files));
        if (!WritesPresentation && TeamPresentationPolicy.Adds(Definition(snapshot, scope), definition))
            issues.Add(new("error", "presentation-off", PresentationOff));
        return issues
            .Select(issue => TeamDefinitionValidator.Named(issue, members)).ToArray();
    }

    private static List<TeamDefinitionIssue> CollectIssues(TeamScope scope, TeamDefinition definition, StudioDataSnapshot snapshot,
        Dictionary<string, TeamMemberActivationV1> members)
    {
        var issues = TeamDefinitionValidator.CheckStructure(scope, definition).ToList();
        if (definition.Members.Any(string.IsNullOrWhiteSpace) || definition.Relations.Any(relation => relation is null)
            || definition.Rights.Any(right => right is null)) return issues;
        var workspace = scope.ProjectId is null ? definition : Definition(snapshot, scope.Workspace);
        issues.AddRange(TeamDefinitionValidator.CheckMembers(definition, members, workspace).Issues);
        if (!definition.Rights.Any(right => right.DecisionKind is OperatorOperationIds.DesignRuleChange or OperatorOperationIds.DesignReviewUi))
            foreach (var id in definition.Members.Distinct(StringComparer.Ordinal))
                if (members.GetValueOrDefault(id) is { RoleId: "design-lead" } member)
                    issues.Add(new("warning", "design-rights-missing",
                        $"{NameWithRole(member)} has no rights for design decisions yet.", id));
        if (scope.ProjectId is not null) return issues;

        foreach (var (path, content) in snapshot.Files)
        {
            if (TeamScope.FromPath(path) is not { ProjectId: { } project } dependent || dependent.Workspace != scope) continue;
            var projectIssues = TeamDefinitionValidator.CheckMembers(TeamDefinition.Parse(content), members, workspace).Issues;
            issues.AddRange(projectIssues.Where(TeamDefinitionValidator.IsError)
                .Select(issue => issue with { Message = $"Project {project}: {issue.Message}" }));
        }
        return issues;
    }

    /// <summary>"Alex (design lead)"; a display name that already says the role stays alone.</summary>
    private static string NameWithRole(TeamMemberActivationV1 member)
    {
        var role = member.Descriptor.Title;
        var name = member.DisplayName ?? role;
        return name.Contains(role, StringComparison.OrdinalIgnoreCase) ? name
            : $"{name} ({char.ToLowerInvariant(role[0])}{role[1..]})";
    }

    internal static TeamDefinition? Definition(StudioDataSnapshot snapshot, TeamScope scope) =>
        snapshot.Files.TryGetValue(scope.Path, out var content) ? TeamDefinition.Parse(content) : null;

    internal string? Version(StudioDataSnapshot snapshot, TeamScope scope) =>
        snapshot.CommitSha is { } sha && snapshot.Files.ContainsKey(scope.Path) ? data.FileVersion(scope.Path, sha) : null;
}
