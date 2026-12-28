using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.StudioData;
using AgentStudio.TeamMembers;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

public sealed partial class TeamMemberEndpointsTeamChangeTests : TeamMemberEndpointsTests
{
    [Fact]
    public async Task Team_resolution_finds_the_published_owner_of_design_rule_paths()
    {
        using var factory = BuildFactory();
        using var owner = await OwnerClientAsync(factory);
        var workspace = factory.Services.GetRequiredService<WorkspaceRegistry>().EnsureDefaultWorkspace(_clock);
        var project = RegisterAlpha(factory);
        var scope = new TeamScope(workspace.Id, project.Id);
        var join = $"/api/workspaces/{workspace.Id}/team-members/instances";
        var design = await CreateNoteTeamMember(owner, join, new("design-lead", new(TeamMemberPlaces.Project, project.Id)));
        var reader = factory.Services.GetRequiredService<TeamDefinitionReader>();
        var data = factory.Services.GetRequiredService<StudioDataRepository>();
        var right = new TeamDecisionRight(OperatorOperationIds.DesignRuleChange, TeamDecisionRight.Alone, design.Handle!, scope);
        var team = new TeamDefinition(1, [design.InstanceId!], [], [right]);
        var version = Publish(null, team);
        const string rulesPath = "docs/quality/design/studio-design-rules.md";

        Assert.Equal(design.InstanceId, reader.ResolvePathOwner(scope, rulesPath));
        Assert.Equal(design.InstanceId, reader.ResolvePathOwner(scope, "docs/quality/design/references/example.md"));
        Assert.Null(reader.ResolvePathOwner(scope, "docs/quality/design-other/notes.md"));
        Assert.Equal("invalid-repository-path", Assert.Throws<SecurityOperationException>(
            () => reader.ResolvePathOwner(scope, "docs/quality/design/../notes.md")).Code);

        Publish(version, team with { Rights = [right with { DecisionKind = OperatorOperationIds.DesignReviewUi }] });
        Assert.Null(reader.ResolvePathOwner(scope, rulesPath));

        string Publish(string? parent, TeamDefinition definition) =>
            data.Write(parent, new Dictionary<string, string?> { [scope.Path] = JsonSerializer.Serialize(definition, TeamDefinition.Json) },
                StudioDataAuthor.Studio, "Test design rights");
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Team_resolution_reads_hand_commits_and_follows_the_workspace_escalation()
    {
        using var factory = BuildFactory();
        using var owner = await OwnerClientAsync(factory);
        var workspace = factory.Services.GetRequiredService<WorkspaceRegistry>().EnsureDefaultWorkspace(_clock);
        var project = RegisterAlpha(factory);
        var data = factory.Services.GetRequiredService<StudioDataRepository>();
        var join = $"/api/workspaces/{workspace.Id}/team-members/instances";
        var projectScope = new TeamScope(workspace.Id, project.Id);
        var projectPlace = new TeamMemberPlace(TeamMemberPlaces.Project, project.Id);
        var workspacePlace = new TeamMemberPlace(TeamMemberPlaces.Workspace, workspace.Id);
        var cost = await CreateNoteTeamMember(owner, join, new("cost-controller", projectPlace));
        var lead = await CreateNoteTeamMember(owner, join, new("chief-of-staff", workspacePlace));
        var steward = await CreateNoteTeamMember(owner, join, new("budget-steward", workspacePlace));
        var reviewer = await CreateNoteTeamMember(owner, join, new("cost-controller", workspacePlace));
        var costId = cost.InstanceId!;
        var leadId = lead.InstanceId!;
        var stewardId = steward.InstanceId!;
        var reviewerId = reviewer.InstanceId!;
        var projectRoute = $"/api/projects/{project.Id}/team/resolve";
        var workspaceRoute = $"/api/workspaces/{workspace.Id}/team/resolve";
        var request = new TeamDefinitionEndpoints.Request(costId, OperatorOperationIds.TeamMemberReportPublish);
        using (var missing = await owner.PostAsJsonAsync(projectRoute, request))
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.False(data.Exists);

        var workspaceTeam = new TeamDefinition(1, [leadId, stewardId],
            [new(TeamRelation.EscalatesTo, leadId, stewardId)], []);
        data.Read(projectScope.Path); // Initialize the bare checkout for the owner's first hand commit.
        WriteTeam(projectScope.Workspace, workspaceTeam);
        var workspaceVersion = GitNotes(data.Root, "rev-parse HEAD");
        var projectTeam = new TeamDefinition(1, [costId, leadId, stewardId, reviewerId],
            [
                new(TeamRelation.ReportsTo, costId, leadId),
                new(TeamRelation.EscalatesTo, costId, leadId),
                new(TeamRelation.EscalatesTo, leadId, leadId, "workspace"),
                new(TeamRelation.DecidesDisputesOf, stewardId, costId),
            ],
            [
                new(request.DecisionKind!, TeamDecisionRight.WithSecondOpinion, cost.Handle!, projectScope),
                new(OperatorOperationIds.CardRequeue, TeamDecisionRight.Alone, lead.Handle!, projectScope),
            ]);
        WriteTeam(projectScope, projectTeam);
        var projectVersion = GitNotes(data.Root, "rev-parse HEAD");
        var fromProject = await Resolve(owner, projectRoute, request);

        Assert.Equal(projectVersion, fromProject.TeamVersion);
        Assert.Equal(projectVersion, fromProject.SnapshotVersion);
        Assert.Equal(workspaceVersion, fromProject.WorkspaceTeamVersion);
        Assert.Equal(leadId, fromProject.ReportsTo);
        Assert.Equal(stewardId, fromProject.DisputeDecider);
        Assert.Null(fromProject.SecondOpinionGiver);
        Assert.Equal(projectTeam.Rights[0], fromProject.Right);
        Assert.Equal("missing-second-opinion", Assert.Single(fromProject.Warnings).Code);
        Assert.Equal(new TeamEscalationStep[]
        {
            new(leadId, projectScope), new(leadId, projectScope.Workspace),
            new(stewardId, projectScope.Workspace), new("owner", null),
        }, fromProject.EscalationPath);

        var fromWorkspace = await Resolve(owner, workspaceRoute, request with { MemberId = leadId, DecisionKind = "team.hire" });
        Assert.Equal(workspaceVersion, fromWorkspace.TeamVersion);
        Assert.Equal(projectVersion, fromWorkspace.SnapshotVersion);
        Assert.Null(fromWorkspace.WorkspaceTeamVersion);
        Assert.Equal(new TeamEscalationStep[] { new(stewardId, projectScope.Workspace), new("owner", null) }, fromWorkspace.EscalationPath);
        Assert.Equal(new TeamDecisionRight("team.hire", TeamDecisionRight.OwnerOnly, "owner", projectScope.Workspace), fromWorkspace.Right);

        var security = factory.Services.GetRequiredService<AccessSecurityStore>();
        var invitation = security.InviteUser(new InviteUserRequest("team.definition.viewer", "Team Viewer", "", null,
            [new IamGrantRequest(IamRoles.Viewer, IamScope.ForProject(project.Id))]));
        var viewer = security.AcceptInvitation(new AcceptInvitationRequest(invitation.Token, Password));
        using var scoped = factory.CreateClient(new WebApplicationFactoryClientOptions
        { BaseAddress = new Uri("https://studio.test"), HandleCookies = false });
        scoped.DefaultRequestHeaders.Add("Cookie", $"{AccessSecurityStore.SessionCookieName}={viewer.SessionToken}");
        scoped.DefaultRequestHeaders.Add("Origin", "https://studio.test");
        Assert.Equal(projectVersion, (await Resolve(scoped, projectRoute, request)).TeamVersion);
        using (var denied = await scoped.PostAsJsonAsync(workspaceRoute, request with { MemberId = leadId }))
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);

        var invalid = projectTeam with
        {
            Rights = [new("team.edit", TeamDecisionRight.Alone, cost.Handle!, projectScope)],
        };
        var blocked = Assert.ThrowsAny<IOException>(() => data.Write(projectVersion,
            new Dictionary<string, string?> { [projectScope.Path] = JsonSerializer.Serialize(invalid, TeamDefinition.Json) },
            StudioDataAuthor.Studio, "Test invalid update"));
        // AGT-4971 made team.edit grantable, but only to the team top.
        Assert.Contains("Only the team top can hold a team hiring or editing grant.", blocked.Message);
        Assert.Equal(projectVersion, GitNotes(data.Root, "rev-parse HEAD"));
        WriteTeam(projectScope, invalid);
        Assert.Equal(projectVersion, (await Resolve(owner, projectRoute, request)).TeamVersion);

        var changed = projectTeam with
        {
            Relations = [.. projectTeam.Relations.Skip(1), new(TeamRelation.ReportsTo, costId, stewardId),
                new(TeamRelation.SecondOpinionFor, reviewerId, costId)],
        };
        WriteTeam(projectScope, changed);
        var changedVersion = GitNotes(data.Root, "rev-parse HEAD");
        var newAnswer = await Resolve(owner, projectRoute, request);
        Assert.NotEqual(projectVersion, changedVersion);
        Assert.Equal(changedVersion, newAnswer.TeamVersion);
        Assert.Equal(stewardId, newAnswer.ReportsTo);
        Assert.Equal(reviewerId, newAnswer.SecondOpinionGiver);
        Assert.Empty(newAnswer.Warnings);

        var otherCommit = data.Write(changedVersion, new Dictionary<string, string?> { ["installation/unrelated.txt"] = "Example" },
            StudioDataAuthor.Studio, "Test unrelated change");
        var afterUnrelated = await Resolve(owner, projectRoute, request);
        Assert.Equal(otherCommit, afterUnrelated.SnapshotVersion);
        Assert.Equal(changedVersion, afterUnrelated.TeamVersion);

        WriteTeam(projectScope.Workspace, workspaceTeam with { Members = [stewardId], Relations = [] });
        var afterDeletingTarget = await Resolve(owner, projectRoute, request);
        Assert.Equal(otherCommit, afterDeletingTarget.SnapshotVersion);
        Assert.Equal(newAnswer.EscalationPath, afterDeletingTarget.EscalationPath.ToArray());

        await ReadOk(owner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
        await ReadOk(owner.PutAsJsonAsync($"/api/workspaces/{workspace.Id}/team-members/{leadId}/attributes",
            new TeamMemberAttributeChangeRequest(new(Autonomy: TeamMemberAutonomy.Propose))));
        using var roleChanged = await owner.PostAsJsonAsync(projectRoute,
            request with { MemberId = leadId, DecisionKind = OperatorOperationIds.CardRequeue });
        Assert.Equal(HttpStatusCode.Conflict, roleChanged.StatusCode);
        Assert.Contains(lead.Handle!, await roleChanged.Content.ReadAsStringAsync());

        void WriteTeam(TeamScope scope, TeamDefinition team) =>
            WriteDataByHand(data.Root, scope.Path, JsonSerializer.Serialize(team, TeamDefinition.Json));

        static async Task<TeamResolution> Resolve(HttpClient client, string path, TeamDefinitionEndpoints.Request query)
        {
            using var response = await client.PostAsJsonAsync(path, query);
            var body = await response.Content.ReadAsStringAsync();
            Assert.True(response.IsSuccessStatusCode, body);
            return JsonSerializer.Deserialize<TeamResolution>(body, TeamDefinition.Json)!;
        }
    }
}
