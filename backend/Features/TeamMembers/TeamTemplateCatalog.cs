using System.Globalization;
using System.Text.Json;
using AgentStudio.DecisionRecords;
using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.StudioData;

namespace AgentStudio.TeamMembers;

internal sealed record TeamTemplateSave(string Name, Guid SaveId, TeamDefinition Definition, TeamTemplateRef? Source = null, string? PlanToken = null);
internal sealed record TeamTemplateDraft(TeamTemplateRef Template, TeamDefinition Definition, string? BaseVersion, string PlanToken);
internal sealed record TeamTemplatePreview(TeamDefinition Definition, IReadOnlyList<TeamEditorMember> Members, string PlanToken);
internal sealed record TeamTemplatePlacement(TeamTemplateRef Template, string? ProjectId, Guid PlacementId);
internal sealed record TeamTemplateCompare(TeamTemplateRef Before, TeamTemplateRef? After, TeamScope? Place);
internal sealed record TeamTemplatePlace(string? ProjectId, string Name, string? Version);
internal sealed record TeamTemplateEntry(TeamTemplateRef Template, string Name, IReadOnlyList<string> Roles, IReadOnlyList<TeamTemplatePlace> Runs)
{
    public bool Shipped { get; init; }
    public string? Purpose { get; init; }

    /// <summary>Stored figures of the current versions of the teams placed from this template (AGT-4965).</summary>
    public IReadOnlyList<TeamFigureValue> Figures { get; init; } = [];
}
internal sealed record TeamTemplateListing(IReadOnlyList<TeamTemplateEntry> Templates, IReadOnlyList<TeamTemplatePlace> Places);

internal sealed class TeamTemplateCatalog(StudioDataRepository data, TeamMemberActivationStore activations,
    TeamDefinitionEditor editor, TeamMemberNotesService notes, ProjectRegistry projects, WorkspaceRegistry workspaces,
    TeamChangeLog changeLog, TeamArchiveStore archive)
{
    internal TeamTemplateListing List(string workspace)
    {
        var snapshot = data.ReadSnapshot(refreshRemote: true);
        var places = projects.List().Where(project => project.WorkspaceId == workspace && !project.Archived)
            .Select(project => new TeamTemplatePlace(project.Id, project.DisplayName, editor.Version(snapshot, new(workspace, project.Id))))
            .Prepend(new(null, workspaces.Find(workspace)!.DisplayName, editor.Version(snapshot, new(workspace)))).ToArray();
        var runs = places.Select(place => (Place: place, Origin: Origin(snapshot, new(workspace, place.ProjectId))))
            .Where(item => item.Place.Version is not null && item.Origin is not null).ToLookup(item => item.Origin!.Template);
        var templates = snapshot.Files.Where(pair => pair.Key.StartsWith(TeamTemplate.Root, StringComparison.Ordinal))
            .Select(pair => TeamTemplate.Parse(pair.Value)).Concat(ShippedTeamTemplates.Versions)
            .OrderBy(template => template.Name, StringComparer.OrdinalIgnoreCase)
            .ThenByDescending(template => template.Version).ThenBy(template => template.Id, StringComparer.Ordinal)
            .Select(template => new TeamTemplateEntry(template.Reference, template.Name,
                template.Shape.Members.Select(member => member.Role).ToArray(), runs[template.Reference].Select(item => item.Place).ToArray())
            {
                Shipped = ShippedTeamTemplates.Find(template.Reference) is not null,
                Purpose = template.Purpose,
                Figures = TeamFigures.Combine(runs[template.Reference].Select(item => StoredFigures(workspace, item.Place))),
            }).ToArray();
        return new(templates, places);
    }

    internal TeamTemplateRef Save(TeamScope scope, TeamTemplateSave request, StudioUser owner)
    {
        var name = request.Name.Trim();
        if (!TeamTemplateValidator.ValidName(name) || request.SaveId == Guid.Empty)
            throw Refusal(400, "invalid-template-save", "Enter a template name of 1 to 100 characters and provide a save ID.");
        var snapshot = data.ReadSnapshot(refreshRemote: true);
        var id = TeamTemplate.IdFor(name);
        var versions = snapshot.Files.Where(pair => pair.Key.StartsWith(TeamTemplate.Root + id + "/", StringComparison.Ordinal))
            .Select(pair => TeamTemplate.Parse(pair.Value)).ToArray();
        if (versions.FirstOrDefault(template => template.SaveId == request.SaveId) is { } saved) return saved.Reference;
        var source = request.Source is { } reference ? Read(snapshot, reference) : null;
        var origin = Origin(snapshot, scope);
        var shape = source is null
            ? Capture(scope, request.Definition, snapshot, [], origin)
            : WithDraftPlan(scope, source, owner, request.PlanToken, plan =>
                Capture(scope, request.Definition, snapshot, plan.Values.ToArray(), PlanOrigin(source, plan, request.Definition)));
        var basis = source ?? (origin is null ? null : Read(snapshot, origin.Template));
        var template = new TeamTemplate(1, id, versions.Select(item => item.Version).DefaultIfEmpty().Max() + 1,
            name, request.SaveId, shape, basis?.Purpose);
        data.Write(snapshot.CommitSha, new Dictionary<string, string?>
        {
            [TeamTemplate.PathFor(template.Reference)] = JsonSerializer.Serialize(template, TeamDefinition.Json),
        }, StudioDataAuthor.For(owner), $"Save team template {name} v{template.Version}");
        return template.Reference;
    }

    internal TeamTemplatePreview Preview(TeamScope scope, TeamTemplateRef reference, StudioUser owner)
    {
        var snapshot = data.ReadSnapshot(refreshRemote: true);
        var template = Read(snapshot, reference);
        return activations.WithTemplatePlan(scope, template.Shape.Members, owner, plan =>
            new TeamTemplatePreview(Bind(scope, snapshot, template, plan), plan.Values.Select(TeamDefinitionEditor.Member).ToArray(), PlanToken(plan)));
    }

    internal TeamEditorCheck Check(TeamScope scope, TeamTemplateDraft draft, StudioUser owner)
    {
        var snapshot = data.ReadSnapshot(refreshRemote: true);
        var template = Read(snapshot, draft.Template);
        return WithDraftPlan(scope, template, owner, draft.PlanToken, plan =>
            new TeamEditorCheck(CheckDraft(scope, snapshot, draft.Definition, Selected(plan, draft.Definition))));
    }

    internal TeamEditorPublication Publish(TeamScope scope, TeamTemplateDraft draft, HumanPrincipal owner)
    {
        lock (changeLog.Gate) return PublishDraft(scope, draft, owner);
    }

    private TeamEditorPublication PublishDraft(TeamScope scope, TeamTemplateDraft draft, HumanPrincipal owner)
    {
        var snapshot = data.ReadSnapshot(refreshRemote: true);
        var template = Read(snapshot, draft.Template);
        var version = editor.Version(snapshot, scope);
        var active = TeamDefinitionEditor.Definition(snapshot, scope);
        if (active is not null && Origin(snapshot, scope)?.Template == draft.Template &&
            JsonSerializer.Serialize(active, TeamDefinition.Json) == JsonSerializer.Serialize(draft.Definition, TeamDefinition.Json))
        {
            activations.Instances(scope.WorkspaceId); // Finish a committed activation after an interrupted response.
            FinishChange(scope, template, draft.BaseVersion, null, draft.Definition, version);
            return new(version, editor.Issues(scope, active, snapshot));
        }
        if (version != draft.BaseVersion)
            throw Refusal(409, "team-version-changed", "The active team version changed. Reload the team before publishing.");
        return WithDraftPlan(scope, template, owner.User, draft.PlanToken, plan =>
            Publish(scope, snapshot, template, draft.Definition, plan, owner, null));
    }

    internal TeamEditorPublication Place(string workspace, TeamTemplatePlacement request, HumanPrincipal owner)
    {
        lock (changeLog.Gate) return PlaceLocked(workspace, request, owner);
    }

    internal TeamTemplate ResolveBenchmarkTemplate(TeamTemplateRef reference) =>
        Read(data.ReadSnapshot(refreshRemote: true), reference);

    internal TeamEditorPublication PlaceBenchmark(string workspace, TeamTemplatePlacement request, HumanPrincipal actor,
        IReadOnlyDictionary<string, AgentStudio.Benchmarks.BenchMemberSettings> members, string grantOwner)
    {
        lock (changeLog.Gate) return PlaceLocked(workspace, request, actor, members, grantOwner);
    }

    internal IReadOnlyDictionary<string, string> BenchmarkMemberIds(string workspace, string project, Guid placementId)
    {
        var origin = Origin(data.ReadSnapshot(refreshRemote: false), new(workspace, project));
        if (origin?.PlacementId != placementId) throw new InvalidOperationException("Benchmark team placement is not recorded.");
        return origin.Members;
    }

    private TeamEditorPublication PlaceLocked(string workspace, TeamTemplatePlacement request, HumanPrincipal owner,
        IReadOnlyDictionary<string, AgentStudio.Benchmarks.BenchMemberSettings>? benchmark = null, string? grantOwner = null)
    {
        if (request.PlacementId == Guid.Empty)
            throw Refusal(400, "invalid-template-placement", "A placement ID is required.");
        var scope = Scope(workspace, request.ProjectId);
        var snapshot = data.ReadSnapshot(refreshRemote: true);
        var template = Read(snapshot, request.Template);
        if (editor.Version(snapshot, scope) is { } version)
        {
            var origin = Origin(snapshot, scope);
            if (origin?.Template == request.Template && origin.PlacementId == request.PlacementId)
            {
                activations.Instances(workspace);
                FinishChange(scope, template, null, request.PlacementId, TeamDefinitionEditor.Definition(snapshot, scope)!, version);
                return new(data.FileVersion(TeamTemplateOrigin.PathFor(scope), snapshot.CommitSha!), []);
            }
            throw Refusal(409, "team-version-exists", "This place already has a published team. Open its editor to make changes.");
        }
        return activations.WithTemplatePlan(scope, template.Shape.Members, owner.User, plan =>
            Publish(scope, snapshot, template, Bind(scope, snapshot, template, plan), plan, owner, request.PlacementId, benchmark is not null), benchmark, grantOwner,
            template.Shape.Rights.Where(right => right.DecisionKind == OperatorOperationIds.CardPlan && right.Right == TeamDecisionRight.Alone)
                .Select(right => right.Holder).ToHashSet(StringComparer.Ordinal));
    }

    internal IReadOnlyList<TeamTemplateChange> Compare(string workspace, TeamTemplateCompare request)
    {
        if ((request.After is null) == (request.Place is null))
            throw Refusal(400, "invalid-template-comparison", "Choose one template version or one published team to compare.");
        var snapshot = data.ReadSnapshot(refreshRemote: true);
        var before = Read(snapshot, request.Before).Shape;
        if (request.After is { } after) return TeamTemplateComparison.Compare(before, Read(snapshot, after).Shape);
        if (request.Place!.WorkspaceId != workspace)
            throw Refusal(404, "team-scope-not-found", "The team place was not found in this workspace.");
        var scope = Scope(workspace, request.Place.ProjectId);
        var team = TeamDefinitionEditor.Definition(snapshot, scope)
            ?? throw Refusal(404, "team-definition-not-found", "This place has no published team.");
        return TeamTemplateComparison.Compare(before, Capture(scope, team, snapshot, [], Origin(snapshot, scope), comparing: true));
    }

    private T WithDraftPlan<T>(TeamScope scope, TeamTemplate template, StudioUser owner, string? token,
        Func<IReadOnlyDictionary<string, TeamMemberActivationV1>, T> action) =>
        activations.WithTemplatePlan(scope, template.Shape.Members, owner, plan =>
        {
            if (PlanToken(plan) != token)
                throw Refusal(409, "team-template-draft-changed", "Team member availability changed. Load the template again.");
            return action(plan);
        });

    private static string PlanToken(IReadOnlyDictionary<string, TeamMemberActivationV1> plan) =>
        Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            plan.Values.Select(member => new { member.InstanceId, member.Name, member.Handle, member.DescriptorDigest }), TeamDefinition.Json)));

    private TeamEditorPublication Publish(TeamScope scope, StudioDataSnapshot snapshot, TeamTemplate template,
        TeamDefinition definition, IReadOnlyDictionary<string, TeamMemberActivationV1> plan, HumanPrincipal owner, Guid? placementId, bool benchmarkAuthorized = false)
    {
        var selected = Selected(plan, definition);
        var issues = CheckDraft(scope, snapshot, definition, selected);
        if (issues.Any(TeamDefinitionValidator.IsError)) return new(editor.Version(snapshot, scope), issues);

        var origin = PlanOrigin(template, plan, definition) with { PlacementId = placementId };
        var before = TeamDefinitionEditor.Definition(snapshot, scope);
        var version = editor.Version(snapshot, scope);
        var changes = new Dictionary<string, string?>
        {
            [scope.Path] = JsonSerializer.Serialize(definition, TeamDefinition.Json),
            [TeamTemplateOrigin.PathFor(scope)] = JsonSerializer.Serialize(origin, TeamDefinition.Json),
        };
        foreach (var slot in template.Shape.Members.Where(slot => origin.Members.ContainsKey(slot.Id) && slot.OwnerPreferences.Count > 0))
        {
            var member = plan[slot.Id];
            var path = scope.ProjectId is { } project ? TeamMemberNotesData.PathFor(scope.WorkspaceId, project, member.Handle!)
                : TeamMemberNotesData.WorkspacePreferences(scope.WorkspaceId, member.InstanceId!);
            if (snapshot.Files.ContainsKey(path))
                throw Refusal(409, "team-template-preferences-exist", "The new team member's preference file is already in use.");
            changes[path] = TeamMemberNotesMarkdown.Render(slot.OwnerPreferences.Select(preference => preference.Note));
        }
        var reason = $"Publish team from {template.Name} v{template.Version}";
        var members = TeamDefinitionValidator.Members(activations, scope.WorkspaceId);
        var source = ChangeSource(scope, template, version, placementId, definition);
        var intent = changeLog.Prepare(source, TeamActor.Owner(owner), new(scope.WorkspaceId, scope.ProjectId, "edit",
            TeamChangeLog.Snapshot(before), TeamChangeLog.Snapshot(definition),
            changeLog.WeeklyCost(scope, definition, members) - changeLog.WeeklyCost(scope, before, members),
            BeforeVersion: version, PreviousTemplateOrigin: snapshot.Files.GetValueOrDefault(TeamTemplateOrigin.PathFor(scope))),
            $"Publish team for {scope.ProjectId ?? scope.WorkspaceId}", reason);
        var commit = activations.PublishTemplatePlan(scope.WorkspaceId, selected, owner, data, snapshot, changes, reason, benchmarkAuthorized);
        var published = data.FileVersion(scope.Path, commit!);
        changeLog.Finish(source, intent, intent.Change with { AfterVersion = published });
        return new(published, issues);
    }

    private void FinishChange(TeamScope scope, TeamTemplate template, string? baseVersion, Guid? placementId,
        TeamDefinition definition, string? version)
    {
        var source = ChangeSource(scope, template, baseVersion, placementId, definition);
        if (changeLog.Intent(source) is { } retry)
            changeLog.Finish(source, retry, retry.Change with { AfterVersion = version });
    }

    private static string ChangeSource(TeamScope scope, TeamTemplate template, string? version, Guid? placementId,
        TeamDefinition definition) => StudioDecisionWriter.Source("team-change", scope.Path, "template",
            template.Id, template.Version.ToString(System.Globalization.CultureInfo.InvariantCulture), version,
            placementId?.ToString("D"), Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                JsonSerializer.SerializeToUtf8Bytes(definition, TeamDefinition.Json))));

    private IReadOnlyList<TeamDefinitionIssue> CheckDraft(TeamScope scope, StudioDataSnapshot snapshot, TeamDefinition definition,
        IReadOnlyList<TeamMemberActivationV1> selected)
    {
        var issues = editor.Issues(scope, definition, snapshot, selected);
        if (issues.Any(TeamDefinitionValidator.IsError)) return issues;
        try { activations.ValidateTemplatePlan(scope.WorkspaceId, selected); }
        catch (SecurityOperationException error)
        {
            return [.. issues, new("error", error.Code, error.Message, selected.Select(member => member.InstanceId!).ToArray())];
        }
        return issues;
    }

    private TeamTemplateShape Capture(TeamScope scope, TeamDefinition definition, StudioDataSnapshot snapshot,
        IReadOnlyList<TeamMemberActivationV1> planned, TeamTemplateOrigin? origin, bool comparing = false)
    {
        if (!comparing && editor.Issues(scope, definition, snapshot, planned).FirstOrDefault(TeamDefinitionValidator.IsError) is { } issue)
            throw Refusal(422, issue.Code, issue.Message);
        var members = TeamDefinitionValidator.Members(activations, scope.WorkspaceId).Values.Concat(planned)
            .ToDictionary(member => member.InstanceId!, StringComparer.Ordinal);
        var ids = SlotIds(definition.Members, members, origin);
        var workspace = TeamDefinitionEditor.Definition(snapshot, scope.Workspace);
        var external = SlotIds(workspace?.Members ?? [], members, Origin(snapshot, scope.Workspace));
        var holders = definition.Members.Where(members.ContainsKey).Select(id => members[id])
            .SelectMany(member => member.PreviousHandles.Prepend(member.Handle!).Select(handle => (handle, id: ids[member.InstanceId!])))
            .ToDictionary(item => item.handle, item => item.id, StringComparer.Ordinal);
        var inherited = origin is null || planned.Count == 0 ? null
            : Read(snapshot, origin.Template).Shape.Members.ToDictionary(member => member.Id);
        var slots = definition.Members.Select(id =>
        {
            if (!members.TryGetValue(id, out var member))
                return new TeamTemplateMember(ids[id], "unavailable", "Unavailable team member", new(null, null, null), []);
            var settings = member.Settings;
            // Implicit project bindings are recreated at the destination. Explicit workspace
            // filters cannot be copied to another place without changing their meaning.
            if (!comparing && member.Place?.Kind == TeamMemberPlaces.Workspace && settings.Scope?.Projects is not null)
                throw Refusal(422, "team-template-project-scope", "Remove explicit project filters from workspace team members before saving a portable template.");
            var portableScope = settings.Scope is { } bound ? bound with { Projects = null } : null;
            if (portableScope is { Areas: null, ExcludedPaths: null, Hosts: null }) portableScope = null;
            settings = settings with { Scope = portableScope };
            var preferences = planned.Any(activation => activation.InstanceId == id)
                ? inherited?.GetValueOrDefault(ids[id])?.OwnerPreferences ?? []
                : Preferences(scope.WorkspaceId, member);
            return new TeamTemplateMember(ids[id], member.RoleId!, member.Descriptor.Title, settings, preferences);
        }).ToArray();
        var relations = definition.Relations.Select(relation => relation with
        {
            From = ids.GetValueOrDefault(relation.From, relation.From),
            To = (relation.IsWorkspaceEscalation ? external : ids).GetValueOrDefault(relation.To, relation.To),
        }).ToArray();
        var rights = definition.Rights.Where(right => !TeamAuthority.IsDelegated(right.DecisionKind))
            .Select(right => new TeamTemplateRight(holders.GetValueOrDefault(right.Holder, right.Holder),
            right.DecisionKind, right.Right, right.Mode, right.OwnerKeptCardKinds)).ToArray();
        return new(slots, relations, rights);
    }

    private IReadOnlyList<TeamTemplatePreference> Preferences(string workspace, TeamMemberActivationV1 member) =>
        (member.Place?.Kind == TeamMemberPlaces.Project && notes.IsAvailable(member) ? notes.Read(member)
            : member.Place?.Kind == TeamMemberPlaces.Workspace ? notes.WorkspacePreferences(workspace, member) : [])
        .Where(row => row.Note.Kind == TeamMemberNote.OwnerPreference).Select(row => TeamTemplatePreference.FromNote(row.Note)).ToArray();

    private TeamDefinition Bind(TeamScope scope, StudioDataSnapshot snapshot, TeamTemplate template,
        IReadOnlyDictionary<string, TeamMemberActivationV1> plan)
    {
        var workspaceTeam = TeamDefinitionEditor.Definition(snapshot, scope.Workspace);
        var members = TeamDefinitionValidator.Members(activations, scope.WorkspaceId);
        var external = scope.ProjectId is null ? plan.ToDictionary(pair => pair.Key, pair => pair.Value.InstanceId!)
            : SlotIds(workspaceTeam?.Members ?? [], members, Origin(snapshot, scope.Workspace))
                .ToDictionary(pair => pair.Value, pair => pair.Key);
        return new(1, template.Shape.Members.Select(slot => plan[slot.Id].InstanceId!).ToArray(),
            template.Shape.Relations.Select(relation => relation with
            {
                From = plan[relation.From].InstanceId!,
                To = relation.IsWorkspaceEscalation ? external.GetValueOrDefault(relation.To, relation.To) : plan[relation.To].InstanceId!,
                TargetTeam = scope.ProjectId is null ? null : relation.TargetTeam,
            }).ToArray(),
            template.Shape.Rights.Select(right => new TeamDecisionRight(right.DecisionKind, right.Right,
                right.Holder == TeamDecisionRight.Owner ? TeamDecisionRight.Owner : plan[right.Holder].Handle!, scope, right.Mode, right.OwnerKeptCardKinds)).ToArray(),
            TeamDefinitionEditor.Definition(snapshot, scope)?.NamingStrategy,
            TeamDefinitionEditor.Definition(snapshot, scope)?.WeeklyBudgetUsd);
    }

    private static Dictionary<string, string> SlotIds(IReadOnlyList<string> ids,
        IReadOnlyDictionary<string, TeamMemberActivationV1> members, TeamTemplateOrigin? origin)
    {
        var existing = origin?.Members.ToDictionary(pair => pair.Value, pair => pair.Key);
        var reserved = existing?.Values.ToHashSet(StringComparer.Ordinal) ?? [];
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var id in ids)
        {
            if (existing?.TryGetValue(id, out var slot) != true)
            {
                var role = members.GetValueOrDefault(id)?.RoleId ?? "unavailable";
                var order = 1;
                do { slot = role + ":" + (order++).ToString(CultureInfo.InvariantCulture); }
                while (!reserved.Add(slot));
            }
            result.Add(id, slot!);
        }
        return result;
    }

    private static TeamTemplateOrigin PlanOrigin(TeamTemplate source, IReadOnlyDictionary<string, TeamMemberActivationV1> plan,
        TeamDefinition definition) => new(source.Reference, plan.Where(pair => definition.Members.Contains(pair.Value.InstanceId!))
            .ToDictionary(pair => pair.Key, pair => pair.Value.InstanceId!), null);

    private static TeamMemberActivationV1[] Selected(IReadOnlyDictionary<string, TeamMemberActivationV1> plan, TeamDefinition definition) =>
        plan.Values.Where(member => definition.Members.Contains(member.InstanceId!)).ToArray();

    private TeamScope Scope(string workspace, string? project)
    {
        if (project is not null && (projects.FindById(project) is not { Archived: false } row || row.Id != project || row.WorkspaceId != workspace))
            throw Refusal(404, "team-scope-not-found", "The team place was not found in this workspace.");
        return new(workspace, project);
    }

    /// <summary>Figures the team archive keeps for the place's current version; none when the archive cannot be read.</summary>
    private IReadOnlyList<TeamFigureValue> StoredFigures(string workspace, TeamTemplatePlace place)
    {
        try
        {
            return archive.Totals(DecisionRecords.StudioVersionIdentity.TeamId(new(workspace, place.ProjectId))).Totals
                .GetValueOrDefault(place.Version!) ?? [];
        }
        catch (Microsoft.Data.Sqlite.SqliteException)
        {
            return [];
        }
    }

    internal static TeamTemplateOrigin? Origin(StudioDataSnapshot snapshot, TeamScope scope) =>
        snapshot.Files.TryGetValue(TeamTemplateOrigin.PathFor(scope), out var content) ? TeamTemplateOrigin.Parse(content) : null;

    private static TeamTemplate Read(StudioDataSnapshot snapshot, TeamTemplateRef reference) =>
        ShippedTeamTemplates.Find(reference) ??
        (reference.Id.Length == 24 && reference.Id.All(Uri.IsHexDigit) && reference.Version > 0 &&
        snapshot.Files.TryGetValue(TeamTemplate.PathFor(reference), out var content) ? TeamTemplate.Parse(content)
            : throw Refusal(404, "team-template-not-found", "The template version was not found."));

    private static SecurityOperationException Refusal(int status, string code, string message) => new(status, code, message);
}
