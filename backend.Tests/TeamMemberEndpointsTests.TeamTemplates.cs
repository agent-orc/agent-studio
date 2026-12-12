using System.Net;
using System.Net.Http.Json;
using AgentStudio.Registry;
using AgentStudio.StudioData;
using AgentStudio.TeamMembers;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

public sealed partial class TeamMemberEndpointsTests
{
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
        Assert.Equal("Quality · Beta", placedQuality.DisplayName);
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
