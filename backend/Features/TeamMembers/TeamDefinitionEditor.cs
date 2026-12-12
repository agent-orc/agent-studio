using System.Text.Json;
using AgentStudio.Security;
using AgentStudio.StudioData;

namespace AgentStudio.TeamMembers;

internal sealed record TeamEditorMember(string Id, string Name, string Handle, IReadOnlyList<string> PreviousHandles,
    string RoleId, string Role, string Revision, string State, TeamMemberPlace? Place, IReadOnlyList<string> Grantable);
internal sealed record TeamEditorRole(string Id, string Title, string Revision, int AvailableSlots);
internal sealed record TeamEditorOperation(string Id, string Title, bool OwnerOnly);
internal sealed record TeamEditorState(TeamScope Scope, string Owner, TeamDefinition Definition, string? Version,
    IReadOnlyList<TeamEditorMember> Members, IReadOnlyList<TeamEditorRole> Roles,
    IReadOnlyList<TeamEditorOperation> Operations, IReadOnlyList<string> WorkspaceMembers);
internal sealed record TeamEditorDraft(TeamDefinition Definition, string? BaseVersion);
internal sealed record TeamEditorCheck(IReadOnlyList<TeamDefinitionIssue> Issues);
internal sealed record TeamEditorPublication(string? Version, IReadOnlyList<TeamDefinitionIssue> Issues);

internal sealed class TeamDefinitionEditor(StudioDataRepository data, TeamMemberActivationStore activations)
{
    private static readonly TeamDefinition EmptyTeam = new(1, [], [], []);
    private static readonly TeamEditorOperation[] Operations = OperatorOperationCatalog.Operations
        .Select(operation => new TeamEditorOperation(operation.Id, operation.Title, !TeamDefinitionValidator.CanDelegate(operation.Id)))
        .Concat([
            new("dispatch.shadow.record", "Record a Shadow dispatch", false),
            new("team.hire", "Activate a team member", true),
            new("team.edit", "Publish a team version", true),
        ])
        .DistinctBy(operation => operation.Id)
        .OrderBy(operation => operation.Title, StringComparer.Ordinal).ToArray();

    internal TeamEditorState Load(TeamScope scope, StudioUser owner)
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
        return new(scope, owner.DisplayName, Definition(snapshot, scope) ?? EmptyTeam, Version(snapshot, scope),
            members, roles, Operations, scope.ProjectId is null ? [] : Definition(snapshot, scope.Workspace)?.Members ?? []);
    }

    internal static TeamEditorMember Member(TeamMemberActivationV1 member) =>
        new(member.InstanceId!, member.DisplayName!, member.Handle!, member.PreviousHandles, member.RoleId!,
            member.Descriptor.Title, member.DescriptorRevision, member.State, member.Place,
            TeamMemberAutonomy.Grantable(member.Descriptor, member.Attributes.Autonomy));

    internal TeamEditorCheck Check(TeamScope scope, TeamDefinition definition)
    {
        var snapshot = data.ReadSnapshot(refreshRemote: true);
        return new(Issues(scope, definition, snapshot));
    }

    internal TeamEditorPublication Publish(TeamScope scope, TeamEditorDraft draft, StudioUser owner)
    {
        var snapshot = data.ReadSnapshot(refreshRemote: true);
        var version = Version(snapshot, scope);
        var current = Definition(snapshot, scope);
        var issues = Issues(scope, draft.Definition, snapshot);
        if (issues.Any(TeamDefinitionValidator.IsError)) return new(version, issues);

        var content = JsonSerializer.Serialize(draft.Definition, TeamDefinition.Json);
        // A retry after an interrupted response returns the already active version.
        if (current is not null && content == JsonSerializer.Serialize(current, TeamDefinition.Json))
            return new(version, issues);
        if (draft.BaseVersion != version)
            throw new SecurityOperationException(409, "team-version-changed", "The active team version changed. Reload the team before publishing.");

        string? commit;
        try
        {
            var changes = new Dictionary<string, string?> { [scope.Path] = content };
            if (current is null && snapshot.Files.ContainsKey(TeamTemplateOrigin.PathFor(scope)))
                changes[TeamTemplateOrigin.PathFor(scope)] = null;
            commit = data.Write(snapshot.CommitSha, changes, StudioDataAuthor.For(owner), $"Publish team for {scope.ProjectId ?? scope.WorkspaceId}");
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
            if (latest.Files.GetValueOrDefault(scope.Path) == content) return new(latestVersion, issues);
            if (latestVersion != version)
                throw new SecurityOperationException(409, "team-version-changed", "The active team version changed. Reload the team before publishing.");
            throw new SecurityOperationException(409, "team-data-changed", "Studio data changed during publishing. Check the draft and try again.");
        }
        return new(commit, issues);
    }

    internal IReadOnlyList<TeamDefinitionIssue> Issues(TeamScope scope, TeamDefinition definition, StudioDataSnapshot snapshot,
        IReadOnlyList<TeamMemberActivationV1>? planned = null)
    {
        var issues = TeamDefinitionValidator.CheckStructure(scope, definition).ToList();
        if (definition.Members.Any(string.IsNullOrWhiteSpace) || definition.Relations.Any(relation => relation is null)
            || definition.Rights.Any(right => right is null)) return issues;
        var members = TeamDefinitionValidator.Members(activations, scope.WorkspaceId).Values
            .Concat(planned ?? []).ToDictionary(member => member.InstanceId!, StringComparer.Ordinal);
        var workspace = scope.ProjectId is null ? definition : Definition(snapshot, scope.Workspace);
        issues.AddRange(TeamDefinitionValidator.CheckMembers(definition, members, workspace).Issues);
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

    internal static TeamDefinition? Definition(StudioDataSnapshot snapshot, TeamScope scope) =>
        snapshot.Files.TryGetValue(scope.Path, out var content) ? TeamDefinition.Parse(content) : null;

    internal string? Version(StudioDataSnapshot snapshot, TeamScope scope) =>
        snapshot.CommitSha is { } sha && snapshot.Files.ContainsKey(scope.Path) ? data.FileVersion(scope.Path, sha) : null;
}
