using System.Net;
using System.Net.Http.Json;
using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.TeamMembers;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

public sealed partial class TeamMemberEndpointsOccurrenceTests : TeamMemberEndpointsTests
{
    [Fact]
    public async Task Platform_can_only_be_placed_at_the_workspace_and_receives_proposal_grants()
    {
        using var factory = BuildFactory();
        using var owner = await OwnerClientAsync(factory);
        var project = RegisterAlpha(factory);
        var services = factory.Services;
        var projects = services.GetRequiredService<ProjectRegistry>();
        var infrastructureProject = projects.EnsureProjectForStorage(Path.Combine(_workspace, "projects", "agt"),
            "AGT", project.WorkspaceId, _clock);
        Assert.Equal("PROJ-002", infrastructureProject.Id);
        var collection = $"/api/workspaces/{project.WorkspaceId}/team-members/instances";

        using (var refused = await owner.PostAsJsonAsync(collection,
            new TeamMemberCreateRequest(PlatformRole.Id, new(TeamMemberPlaces.Project, project.Id))))
        {
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            Assert.Equal("team-member-place-not-allowed", (await Body(refused)).GetProperty("error").GetString());
        }

        var member = await CreateNoteTeamMember(owner, collection,
            new(PlatformRole.Id, new(TeamMemberPlaces.Workspace, project.WorkspaceId)));
        Assert.Equal(TeamMemberPlaces.Workspace, member.Place!.Kind);
        var security = services.GetRequiredService<AccessSecurityStore>();
        var principal = security.FindTeamMemberPrincipal(project.WorkspaceId, member.InstanceId!)!;
        var grant = Assert.Single(security.ListStandingGrants(principal.Id));
        Assert.Equal(OperatorOperationIds.TeamMemberPublish, grant.Operations);
        Assert.Equal(OperatorScopeKinds.Workspace, grant.Scope.Kind);

        var now = _clock.GetUtcNow().UtcDateTime;
        var occurrence = new TeamMemberOccurrenceReceipt("platform-occurrence", project.WorkspaceId, member.TeamMemberId,
            PlatformRole.Id, member.DescriptorRevision, now, now, TeamMemberOccurrenceStates.Admitted, null, [], null);
        var grounds = services.GetRequiredService<TeamMemberOccurrenceService>().BuildGrounds(occurrence, member, now);
        var finding = Assert.Single(grounds.Sources, source => source.Ref == PlatformRole.FirstFindingRef);
        Assert.Contains("Hochzi API", finding.Summary);
        Assert.Equal(PlatformRole.Area, finding.Area);
        Assert.False(finding.Measured);
    }
}
