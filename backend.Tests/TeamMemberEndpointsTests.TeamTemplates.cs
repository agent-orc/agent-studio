using System.Net;
using System.Net.Http.Json;
using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.StudioData;
using AgentStudio.TeamMembers;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

public sealed partial class TeamMemberEndpointsTeamChangeTests : TeamMemberEndpointsTests
{
    [Fact]
    public async Task Design_rights_clear_the_editor_warning_and_place_from_a_saved_template()
    {
        using var factory = BuildFactory();
        using var owner = await OwnerClientAsync(factory);
        var workspace = factory.Services.GetRequiredService<WorkspaceRegistry>().EnsureDefaultWorkspace(_clock);
        var project = RegisterAlpha(factory);
        var scope = new TeamScope(workspace.Id, project.Id);
        var route = $"/api/projects/{project.Id}/team";
        var design = await CreateNoteTeamMember(owner, $"/api/workspaces/{workspace.Id}/team-members/instances",
            new("design-lead", new(TeamMemberPlaces.Project, project.Id)));
        var draft = new TeamDefinition(1, [design.InstanceId!], [], []);
        var check = await Post<TeamEditorCheck>(route + "/check", draft);
        var warning = Assert.Single(check.Issues);
        Assert.Equal("warning", warning.Severity);
        Assert.Equal("design-rights-missing", warning.Code);
        Assert.Equal([design.InstanceId!], warning.MemberIds);
        Assert.Equal($"{design.DisplayName} (design lead) has no rights for design decisions yet.", warning.Message);
        Assert.DoesNotContain("prs_", warning.Message);

        // Every other check of the validator names the member as well.
        var twice = Assert.Single((await Post<TeamEditorCheck>(route + "/check", draft with { Members = [design.InstanceId!, design.InstanceId!] })).Issues,
            issue => issue.Code == "duplicate-member");
        Assert.Equal($"Team member '{design.DisplayName}' is listed more than once.", twice.Message);
        Assert.Equal([design.InstanceId!], twice.MemberIds);

        var kinds = new[] { OperatorOperationIds.DesignRuleChange, OperatorOperationIds.DesignReviewUi };
        var editor = await Post<TeamEditorState>(route + "/load", null);
        Assert.All(kinds, kind => Assert.Contains(editor.Operations, operation => operation.Id == kind && !operation.OwnerOnly));
        var rights = kinds.Select(kind => new TeamDecisionRight(kind, TeamDecisionRight.Alone, design.Handle!, scope)).ToArray();
        foreach (var right in rights)
            Assert.Empty((await Post<TeamEditorCheck>(route + "/check", draft with { Rights = [right] })).Issues);
        draft = draft with { Rights = rights };
        Assert.Empty((await Post<TeamEditorCheck>(route + "/check", draft)).Issues);
        Assert.Empty((await Post<TeamEditorCheck>(route + "/check", draft with { Members = [], Rights = [] })).Issues);

        var template = await Post<TeamTemplateRef>(route + "/templates/save", new TeamTemplateSave("Design team", Guid.NewGuid(), draft));
        _clock.Advance(TimeSpan.FromSeconds(30));
        await ReadOk(owner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
        var placement = await Post<TeamEditorPublication>($"/api/workspaces/{workspace.Id}/team-templates/place",
            new TeamTemplatePlacement(template, null, Guid.NewGuid()));
        Assert.NotNull(placement.Version);
        Assert.Empty(placement.Issues);
        var workspaceRoute = $"/api/workspaces/{workspace.Id}/team";
        var placed = await Post<TeamEditorState>(workspaceRoute + "/load", null);
        var memberId = Assert.Single(placed.Definition.Members);
        var member = Assert.Single(placed.Members, member => member.Id == memberId);
        Assert.Equal("design-lead", member.RoleId);
        Assert.All(kinds, kind => Assert.Contains(new TeamDecisionRight(kind, TeamDecisionRight.Alone, member.Handle, scope.Workspace),
            placed.Definition.Rights));
        Assert.Empty((await Post<TeamEditorCheck>(workspaceRoute + "/check", placed.Definition)).Issues);

        async Task<T> Post<T>(string path, object? body)
        {
            using var response = await owner.PostAsJsonAsync(path, body);
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
            return (await response.Content.ReadFromJsonAsync<T>())!;
        }
    }

    [Theory]
    [InlineData("shipped-software-product", 1, "Software product team",
        "product-manager developer design-lead review-lead quality-lead deployment-hosting card-steward")]
    [InlineData("shipped-website", 1, "Website team", "product-manager developer design-lead documentation-editor deployment-hosting")]
    [InlineData("shipped-operations-hosting", 1, "Operations and hosting team",
        "deployment-hosting operations-warden reliability-engineer fleet-operator security-officer")]
    [InlineData("shipped-research-concept", 1, "Research and concept team", "surveyor improvement-scout product-manager documentation-editor")]
    // AGT-5140: every starter team with Deployment and hosting gains the Release manager in version 2.
    [InlineData("shipped-software-product", 2, "Software product team",
        "product-manager developer design-lead review-lead quality-lead release-manager deployment-hosting card-steward")]
    [InlineData("shipped-website", 2, "Website team",
        "product-manager developer design-lead documentation-editor release-manager deployment-hosting")]
    [InlineData("shipped-operations-hosting", 2, "Operations and hosting team",
        "release-manager deployment-hosting operations-warden reliability-engineer fleet-operator security-officer")]
    [InlineData("shipped-software-product", 3, "Software product team",
        "product-manager developer design-lead review-lead quality-lead release-manager deployment-hosting card-steward")]
    [InlineData("shipped-solo-developer", 1, "Solo developer", "developer")]
    public async Task Shipped_templates_place_versioned_teams_and_can_be_saved_as_owner_templates(
        string id, int version, string name, string roleIds)
    {
        using var factory = BuildFactory();
        using var owner = await OwnerClientAsync(factory);
        var workspace = (await ReadOk(owner.PostAsJsonAsync("/api/workspaces", new { displayName = "Starter test" })))
            .GetProperty("id").GetString()!;
        // Allocate PROJ-001 so deployment placement exercises a destination other than PROJ-002.
        RegisterAlpha(factory);
        await ReadOk(owner.PostAsJsonAsync("/api/projects", new { workspaceId = workspace, displayName = "Empty project" }));
        var project = (await ReadOk(owner.PostAsJsonAsync("/api/projects", new { workspaceId = workspace, displayName = "New project" })))
            .GetProperty("id").GetString()!;
        var route = $"/api/projects/{project}/team";
        var catalogRoute = $"/api/workspaces/{workspace}/team-templates";
        var noChoice = await Post<TeamEditorState>(route + "/load", null);
        Assert.Null(noChoice.Version);
        Assert.Empty(noChoice.Definition.Members);
        Assert.Empty(noChoice.Members);

        var roles = roleIds.Split(' ');
        var roleCatalog = factory.Services.GetRequiredService<TeamMemberCatalogue>();
        var expectedTitles = roles.Select(role => Assert.IsType<TeamMemberCatalogueEntry>(roleCatalog.Find(role)).Descriptor.Title);
        var listing = await Post<TeamTemplateListing>(catalogRoute + "/list", null);
        Assert.Equal(9, listing.Templates.Count);
        Assert.All(listing.Templates, entry => Assert.True(entry.Shipped));
        var starter = Assert.Single(listing.Templates, entry => entry.Template == new TeamTemplateRef(id, version));
        Assert.Equal(name, starter.Name);
        Assert.False(string.IsNullOrWhiteSpace(starter.Purpose));
        Assert.Equal(expectedTitles, starter.Roles);

        var preview = await Post<TeamTemplatePreview>(route + "/templates/load", starter.Template);
        Assert.Equal(roles, preview.Members.Select(member => member.RoleId));
        var request = new TeamTemplatePlacement(starter.Template, project, Guid.NewGuid());
        using var refused = await owner.PostAsJsonAsync(catalogRoute + "/place", request);
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Null((await Post<TeamEditorState>(route + "/load", null)).Version);

        await ReadOk(owner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
        var placed = await Post<TeamEditorPublication>(catalogRoute + "/place", request);
        Assert.NotNull(placed.Version);
        Assert.Equal(placed.Version, (await Post<TeamEditorPublication>(catalogRoute + "/place", request)).Version);
        var active = await Post<TeamEditorState>(route + "/load", null);
        Assert.Equal(placed.Version, active.Version);
        Assert.Equal(roles, active.Definition.Members.Select(memberId => active.Members.Single(member => member.Id == memberId).RoleId));
        Assert.All(factory.Services.GetRequiredService<TeamMemberActivationStore>().Instances(workspace),
            member => Assert.Equal([project], member.Scope.Projects));
        var comparison = await Post<TeamTemplateChange[]>(catalogRoute + "/compare",
            new TeamTemplateCompare(starter.Template, null, new(workspace, project)));
        Assert.Empty(comparison);

        var copy = await Post<TeamTemplateRef>(route + "/templates/save", new TeamTemplateSave(name, Guid.NewGuid(), active.Definition));
        Assert.Equal(new TeamTemplateRef(TeamTemplate.IdFor(name), 1), copy);
        listing = await Post<TeamTemplateListing>(catalogRoute + "/list", null);
        Assert.True(Assert.Single(listing.Templates, entry => entry.Template == starter.Template).Shipped);
        var saved = Assert.Single(listing.Templates, entry => entry.Template == copy);
        Assert.False(saved.Shipped);
        Assert.Equal(starter.Purpose, saved.Purpose);
        Assert.Empty(await Post<TeamTemplateChange[]>(catalogRoute + "/compare", new TeamTemplateCompare(starter.Template, copy, null)));

        _clock.Advance(TimeSpan.FromSeconds(30));
        await ReadOk(owner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
        var workspaceTeam = await Post<TeamEditorPublication>(catalogRoute + "/place", new TeamTemplatePlacement(copy, null, Guid.NewGuid()));
        Assert.NotNull(workspaceTeam.Version);
        Assert.Empty(await Post<TeamTemplateChange[]>(catalogRoute + "/compare", new TeamTemplateCompare(copy, null, new(workspace))));

        async Task<T> Post<T>(string path, object? body)
        {
            using var response = await owner.PostAsJsonAsync(path, body);
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
            return (await response.Content.ReadFromJsonAsync<T>())!;
        }
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Team_templates_keep_settings_and_preferences_and_place_only_after_owner_verification()
    {
        using var factory = BuildFactory();
        using var owner = await OwnerClientAsync(factory);
        var projects = factory.Services.GetRequiredService<ProjectRegistry>();
        var source = SetNotesRepository(projects, RegisterAlpha(factory));
        var target = SetNotesRepository(projects, projects.EnsureProjectForStorage(
            Path.Combine(_workspace, "projects", "beta"), "Beta", source.WorkspaceId, _clock));
        var store = factory.Services.GetRequiredService<TeamMemberActivationStore>();
        var data = factory.Services.GetRequiredService<StudioDataRepository>();
        var catalog = $"/api/workspaces/{source.WorkspaceId}/team-templates";
        var teamMembers = $"/api/workspaces/{source.WorkspaceId}/team-members";
        var quality = await CreateNoteTeamMember(owner, teamMembers + "/instances",
            new("quality-lead", new(TeamMemberPlaces.Project, source.Id), Allowance: new(TokensPerWeek: 18_000)));
        var editor = await CreateNoteTeamMember(owner, teamMembers + "/instances",
            new("documentation-editor", new(TeamMemberPlaces.Project, source.Id)));
        var now = _clock.GetUtcNow().UtcDateTime;
        var preference = new TeamMemberNote("N-1", "owner-preference", "owner", DateOnly.FromDateTime(now), null, [],
            "Prefer short evidence summaries.");
        WriteGitNotes(source, quality,
            [preference, preference with { Id = "N-2", Kind = "lesson", Text = "Private project lesson." }]);
        var decision = factory.Services.GetRequiredService<TeamMemberItemStore>().Upsert(source.WorkspaceId,
            quality.TeamMemberId, quality.RoleId!, "template-test", new(TeamMemberItemKinds.Proposal, "Private decision",
                "Decision details", source.DisplayName, [], 2, 2, .5, "template-private"), 0, now);
        await ReadOk(owner.PostAsJsonAsync($"{teamMembers}/items/{decision.Id}/decision",
            new TeamMemberItemDecision("rejected", "Keep this in the original decision history.")));

        var scope = new TeamScope(source.WorkspaceId, source.Id);
        var firstDraft = new TeamDefinition(1, [quality.InstanceId!, editor.InstanceId!], [],
            [new("team-member.report.publish", TeamDecisionRight.UpwardOnly, quality.Handle!, scope)]);
        var secondDraft = firstDraft with
        {
            Relations = [new(TeamRelation.ReportsTo, editor.InstanceId!, quality.InstanceId!)],
            Rights = [firstDraft.Rights[0] with { Right = TeamDecisionRight.WithSecondOpinion }],
        };
        var route = $"/api/projects/{source.Id}/team/templates/save";
        var save = new TeamTemplateSave("Delivery", Guid.NewGuid(), firstDraft);
        var first = await Post<TeamTemplateRef>(route, save);
        Assert.Equal(first, await Post<TeamTemplateRef>(route, save));
        var second = await Post<TeamTemplateRef>(route, save with { SaveId = Guid.NewGuid(), Definition = secondDraft });
        Assert.Equal((first.Id, 1, 2), (second.Id, first.Version, second.Version));

        var content = data.Read(TeamTemplate.PathFor(second)).Content!;
        var template = TeamTemplate.Parse(content);
        var slot = Assert.Single(template.Shape.Members, member => member.RoleId == quality.RoleId);
        Assert.Equal(preference.Text, Assert.Single(slot.OwnerPreferences).Text);
        Assert.Equal(quality.Settings.Allowance, slot.Settings.Allowance);
        Assert.DoesNotContain("Private project lesson", content);
        Assert.DoesNotContain("Private decision", content);
        Assert.DoesNotContain(decision.Id, content);
        Assert.DoesNotContain(quality.InstanceId!, content);
        Assert.DoesNotContain(quality.Handle!, content);

        var changes = await Post<TeamTemplateChange[]>(catalog + "/compare", new TeamTemplateCompare(first, second, null));
        Assert.Collection(changes,
            change => Assert.Equal(("Relation", "Added", null, "reports-to"), (change.Category, change.Change, change.Before, change.After)),
            change => Assert.Equal(("Right", "Changed", "upward-only", "with-second-opinion"), (change.Category, change.Change, change.Before, change.After)));

        var targetRoute = $"/api/projects/{target.Id}/team";
        var preview = await Post<TeamTemplatePreview>(targetRoute + "/templates/load", second);
        Assert.Equal(2, preview.Definition.Members.Count);
        Assert.DoesNotContain(store.Instances(scope.WorkspaceId), member => member.Place?.Id == target.Id);

        var place = new TeamTemplatePlacement(second, target.Id, Guid.NewGuid());
        using var denied = await owner.PostAsJsonAsync(catalog + "/place", place);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Null(data.Read(new TeamScope(scope.WorkspaceId, target.Id).Path).Content);
        Assert.DoesNotContain(store.Instances(scope.WorkspaceId), member => member.Place?.Id == target.Id);

        var lockPath = Path.Combine(data.Root, ".git", "refs", "heads", "main.lock");
        File.WriteAllText(lockPath, "");
        try
        {
            await ReadOk(owner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
            using var interrupted = await owner.PostAsJsonAsync(catalog + "/place", place);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, interrupted.StatusCode);
            Assert.Null(data.Read(new TeamScope(scope.WorkspaceId, target.Id).Path).Content);
            Assert.DoesNotContain(store.Instances(scope.WorkspaceId), member => member.Place?.Id == target.Id);
        }
        finally { File.Delete(lockPath); }

        await ReadOk(owner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
        var placed = await Post<TeamEditorPublication>(catalog + "/place", place);
        Assert.Equal(placed.Version, (await Post<TeamEditorPublication>(catalog + "/place", place)).Version);
        var teamPath = new TeamScope(scope.WorkspaceId, target.Id).Path;
        Assert.Single(GitNotes(data.Root, $"log --format=%H -- {teamPath}").Split('\n', StringSplitOptions.RemoveEmptyEntries));
        var active = await Post<TeamEditorState>(targetRoute + "/load", null);
        Assert.Equal(placed.Version, active.Version);
        Assert.Equal(2, active.Definition.Members.Count);
        var placedQuality = Assert.Single(store.Instances(scope.WorkspaceId), member => member.Place?.Id == target.Id && member.RoleId == quality.RoleId);
        Assert.Equal("Quinn", placedQuality.Name);
        var notes = (await owner.GetFromJsonAsync<TeamMemberNoteView[]>($"{teamMembers}/instances/{placedQuality.InstanceId}/notes"))!;
        Assert.Equal(preference.Text, Assert.Single(notes).Note.Text);
        Assert.Empty(await Post<TeamTemplateChange[]>(catalog + "/compare",
            new TeamTemplateCompare(second, null, new(scope.WorkspaceId, target.Id))));
        var listing = await Post<TeamTemplateListing>(catalog + "/list", null);
        Assert.Equal("Beta", Assert.Single(Assert.Single(listing.Templates, entry => entry.Template == second).Runs).Name);


        var workspaceRoute = $"/api/workspaces/{scope.WorkspaceId}/team";
        var workspaceDraft = await Post<TeamTemplatePreview>(workspaceRoute + "/templates/load", second);
        var draft = new TeamTemplateDraft(second, workspaceDraft.Definition, null, workspaceDraft.PlanToken);
        var check = await Post<TeamEditorCheck>(workspaceRoute + "/templates/check", draft);
        Assert.DoesNotContain(check.Issues, TeamDefinitionValidator.IsError);
        await ReadOk(owner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
        var workspaceVersion = await Post<TeamEditorPublication>(workspaceRoute + "/templates/publish", draft);
        Assert.Equal(workspaceVersion.Version, (await Post<TeamEditorPublication>(workspaceRoute + "/templates/publish", draft)).Version);
        var workspaceQuality = Assert.Single(store.Instances(scope.WorkspaceId),
            member => member.RoleId == quality.RoleId && member.Place?.Kind == TeamMemberPlaces.Workspace);
        Assert.Equal(preference.Text, Assert.Single(factory.Services.GetRequiredService<TeamMemberNotesService>()
            .WorkspacePreferences(scope.WorkspaceId, workspaceQuality)).Note.Text);

        async Task<T> Post<T>(string path, object? body)
        {
            using var response = await owner.PostAsJsonAsync(path, body);
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
            return (await response.Content.ReadFromJsonAsync<T>())!;
        }
    }
}
