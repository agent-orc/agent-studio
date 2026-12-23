using System.Net;
using System.Net.Http.Json;
using AgentStudio.Registry;
using AgentStudio.StudioData;
using AgentStudio.TeamMembers;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

public sealed partial class TeamMemberEndpointsTeamChangeTests : TeamMemberEndpointsTests
{
    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Team_editor_checks_publishes_and_protects_the_active_file_version()
    {
        using var factory = BuildFactory();
        using var owner = await OwnerClientAsync(factory);
        var workspace = factory.Services.GetRequiredService<WorkspaceRegistry>().EnsureDefaultWorkspace(_clock);
        var project = RegisterAlpha(factory);
        var scope = new TeamScope(workspace.Id, project.Id);
        var route = $"/api/projects/{project.Id}/team";
        var join = $"/api/workspaces/{workspace.Id}/team-members/instances";
        var cost = await CreateNoteTeamMember(owner, join, new("cost-controller", new(TeamMemberPlaces.Project, project.Id)));
        var lead = await CreateNoteTeamMember(owner, join, new("chief-of-staff", new(TeamMemberPlaces.Workspace, workspace.Id)));
        var initial = await Load();
        Assert.Null(initial.Version);
        Assert.Equal(scope, initial.Scope);
        Assert.Empty(initial.Definition.Members);
        Assert.Contains(initial.Operations, operation => operation.Id == "team.hire" && !operation.OwnerOnly);

        var valid = new TeamDefinition(1, [cost.InstanceId!, lead.InstanceId!],
            [new(TeamRelation.ReportsTo, cost.InstanceId!, lead.InstanceId!)],
            [new("team-member.report.publish", TeamDecisionRight.WithSecondOpinion, cost.Handle!, scope)]);
        var cycle = valid with { Relations = [.. valid.Relations, new(TeamRelation.ReportsTo, lead.InstanceId!, cost.InstanceId!)] };

        using var checkedCycle = await owner.PostAsJsonAsync(route + "/check", cycle);
        Assert.Equal(HttpStatusCode.OK, checkedCycle.StatusCode);
        var issue = Assert.Single((await checkedCycle.Content.ReadFromJsonAsync<TeamEditorCheck>())!.Issues, row => row.Code == "hierarchy-cycle");
        Assert.Equal("hierarchy-cycle", issue.Code);
        Assert.Equal(new[] { cost.InstanceId!, lead.InstanceId! }, issue.MemberIds);
        using var blocked = await owner.PostAsJsonAsync(route + "/publish", new TeamEditorDraft(cycle, null));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, blocked.StatusCode);
        var data = factory.Services.GetRequiredService<StudioDataRepository>();
        Assert.Null(data.ReadSnapshot(refreshRemote: false).CommitSha);

        var publication = await Publish(valid, null);
        Assert.Equal(40, publication.Version!.Length);
        Assert.Equal("missing-second-opinion", Assert.Single(publication.Issues).Code);
        Assert.Equal(initial.Owner, GitNotes(data.Root, "log -1 --format=%an").Trim());
        Assert.Equal(publication.Version, (await Publish(valid, null)).Version);

        var next = valid with { Relations = [.. valid.Relations, new(TeamRelation.SecondOpinionFor, lead.InstanceId!, cost.InstanceId!)] };
        var version = (await Publish(next, publication.Version)).Version;
        Assert.NotEqual(publication.Version, version);
        using var stale = await owner.PostAsJsonAsync(route + "/publish", new TeamEditorDraft(valid, publication.Version));
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        var active = await Load();
        Assert.Equal(version, active.Version);
        Assert.Equal(next.Relations, active.Definition.Relations);
        Assert.Equal(version, data.ReadSnapshot(refreshRemote: false).CommitSha);

        async Task<TeamEditorState> Load()
        {
            using var response = await owner.PostAsync(route + "/load", null);
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
            return (await response.Content.ReadFromJsonAsync<TeamEditorState>())!;
        }

        async Task<TeamEditorPublication> Publish(TeamDefinition definition, string? baseVersion)
        {
            using var response = await owner.PostAsJsonAsync(route + "/publish", new TeamEditorDraft(definition, baseVersion));
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
            return (await response.Content.ReadFromJsonAsync<TeamEditorPublication>())!;
        }
    }
}
