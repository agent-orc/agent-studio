using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.Deploy;
using AgentStudio.Registry;
using AgentStudio.TeamMembers;
using AgentStudio.TestSupport;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-5140: the Release manager works from its project's
/// <c>.agents/deploy/RELEASE.md</c>: the file is in its grounds (context) and
/// in the source refs its run receipt records; without the file the page
/// shows the hint and the grounds carry no knowledge and no error.
/// </summary>
public sealed partial class TeamMemberEndpointsOccurrenceTests : TeamMemberEndpointsTests
{
    [Fact]
    [Trait("Category", "Guard")]
    public void Studio_deploy_knowledge_has_all_required_sections()
    {
        var knowledge = ReleaseKnowledgeFile.Read("agent-studio", RepositoryRoot.Find());

        Assert.True(knowledge.Exists);
        Assert.Null(knowledge.Error);
        Assert.Null(knowledge.Hint);
        Assert.Empty(knowledge.MissingSections);
        Assert.Null(ReleaseKnowledgeFile.Refusal(knowledge.Content));
        Assert.Contains("K3", knowledge.Content);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Release_manager_reads_the_projects_deploy_knowledge_and_names_itself_on_deploy_runs()
    {
        using var factory = BuildFactory();
        using var owner = await OwnerClientAsync(factory);
        var services = factory.Services;
        var projects = services.GetRequiredService<ProjectRegistry>();
        var project = SetNotesRepository(projects, RegisterAlpha(factory));
        var knowledgeRoute = $"/api/projects/{project.Id}/deploy/release-knowledge";

        // Without the file: the hint, no error, and no knowledge in the grounds.
        var absent = await ReadOk(owner.GetAsync(knowledgeRoute));
        Assert.False(absent.GetProperty("exists").GetBoolean());
        Assert.Equal(ReleaseKnowledgeFile.MissingHint, absent.GetProperty("hint").GetString());
        Assert.Equal(JsonValueKind.Null, absent.GetProperty("error").ValueKind);

        var member = await CreateNoteTeamMember(owner, $"/api/workspaces/{project.WorkspaceId}/team-members/instances",
            new(ReleaseManagerRole.Id, new(TeamMemberPlaces.Project, project.Id)));
        Assert.Equal([project.Id], member.Scope.Projects);
        Assert.Contains(ReleaseManagerRole.StartDeploy, member.Operations);
        var occurrences = services.GetRequiredService<TeamMemberOccurrenceService>();
        var now = _clock.GetUtcNow().UtcDateTime;
        var receipt = new TeamMemberOccurrenceReceipt("release-occurrence", project.WorkspaceId, member.TeamMemberId,
            ReleaseManagerRole.Id, member.DescriptorRevision, now, now, TeamMemberOccurrenceStates.Admitted, null, [], null);
        var empty = occurrences.BuildGrounds(receipt, member, now);
        Assert.Null(empty.DeployKnowledge);
        Assert.DoesNotContain(empty.Sources, source => source.Kind == ReleaseManagerRole.KnowledgeSourceKind);

        // The Owner creates the file on the member page; Studio commits it to the repository.
        var text = ReleaseKnowledgeFile.Template().Replace("## How to deploy\n", "## How to deploy\n\nRun the Studio deploy.\n");
        using (var invalid = await owner.PutAsJsonAsync(knowledgeRoute, new { content = " " }))
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        var created = await ReadOk(owner.PutAsJsonAsync(knowledgeRoute, new { content = text }));
        Assert.True(created.GetProperty("exists").GetBoolean());
        Assert.Empty(created.GetProperty("missingSections").EnumerateArray());
        Assert.Matches("^[0-9a-f]{40}$", created.GetProperty("commitSha").GetString()!);
        Assert.Equal(text, File.ReadAllText(Path.Combine(project.RepositoryPath!, ReleaseKnowledgeFile.Path)));
        Assert.Empty(GitNotes(project, "status --porcelain").Trim());
        using (var stale = await owner.PutAsJsonAsync(knowledgeRoute, new { content = text + "\nMore.\n", expectedDigest = "sha256:old" }))
            Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);

        var read = await ReadOk(owner.GetAsync(knowledgeRoute));
        Assert.Equal(text, read.GetProperty("content").GetString());
        Assert.Equal(created.GetProperty("digest").GetString(), read.GetProperty("digest").GetString());

        // With the file: it is a source of the member's grounds, so the run receipt lists its ref.
        var grounds = occurrences.BuildGrounds(receipt, member, now);
        var source = Assert.Single(grounds.Sources, row => row.Kind == ReleaseManagerRole.KnowledgeSourceKind);
        Assert.Equal(("deploy-knowledge:" + project.Id, ReleaseKnowledgeFile.Path, ReleaseManagerRole.KnowledgeArea),
            (source.Ref, source.DocumentPath, source.Area));
        var knowledge = Assert.Single(grounds.DeployKnowledge!);
        Assert.Equal((text, ReleaseKnowledgeFile.Digest(text), false), (knowledge.Content, knowledge.Digest, knowledge.Truncated));
        Assert.Contains("Run the Studio deploy.", TeamMemberOccurrenceService.PromptGrounds(grounds));

        // Deploy runs name the project's Release manager, the acting one first.
        var responsible = services.GetRequiredService<IDeployResponsibleMembers>();
        var expected = new DeployResponsibleMember(member.InstanceId!, member.DisplayName ?? member.Name ?? member.Descriptor.Title);
        Assert.Equal(expected, responsible.Resolve(project.Id, new DeployActor("owner", true)));
        Assert.Equal(expected, responsible.Resolve(project.DisplayName, new DeployActor("team member", false)
        {
            TeamMemberWorkspaceId = project.WorkspaceId, TeamMemberId = member.InstanceId,
        }));
        Assert.Null(responsible.Resolve("unknown-project", new DeployActor("owner", true)));
    }
}
