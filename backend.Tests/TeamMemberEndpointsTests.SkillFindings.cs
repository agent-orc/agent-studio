using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.DecisionRecords;
using AgentStudio.Runner;
using AgentStudio.Shared;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.Tasks;
using AgentStudio.TeamMembers;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5267: review findings that name a skill reach its owner role as a proposed revision card.</summary>
public sealed partial class TeamMemberEndpointsSteeringTests : TeamMemberEndpointsTests
{
    [Fact]
    public async Task Skill_findings_appear_under_their_version_and_propose_a_revision_card_through_the_task_api()
    {
        using var factory = BuildFactory();
        using var owner = await OwnerClientAsync(factory);
        owner.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        var project = RegisterAlpha(factory);
        factory.Services.GetRequiredService<TaskStateMachine>().EnsureStateFoldersAndMigrate();
        var store = factory.Services.GetRequiredService<StudioDecisionStore>();
        var now = _clock.GetUtcNow();
        var digest = "sha256:" + new string('b', 64);
        store.StartRun(StudioRunIds.Review(project.DisplayName, "finding-card", "review-1:code-quality"),
            [new(StudioVersionKinds.Skill, "studio/dotnet", digest) { Number = "1.0.0" }], now.UtcDateTime);
        var packages = RunSkillSelector.InstalledPackages().Select(package => package.Sidecar).ToArray();

        var reply = string.Join('\n',
            """REVIEW_FINDING {"subject":"backend/X.cs Save","contract":"Writes are atomic","violation":"The skill advises File.WriteAllText for state files","evidence":"backend/X.cs:12","skillId":"studio/dotnet","skillSection":"Durable writes"}""",
            """REVIEW_FINDING {"subject":"backend/X.cs Load","contract":"Reads tolerate absence","violation":"Missing file throws","evidence":"backend/X.cs:20","skillId":"studio/angular"}""",
            """REVIEW_FINDING {"subject":"backend/X.cs Load","contract":"Reads tolerate absence","violation":"Ordinary finding","evidence":"backend/X.cs:21"}""",
            "[[ASPECT_VERDICT: status=concerns; summary=One skill section misleads.]]");
        var verdict = ReviewFindingIdentity.ReadReply(new ReviewVerdictDto("code-quality", "concerns", "", "s"), reply);
        Assert.Equal(2, verdict.SkillFindings!.Count);
        // A finding naming a skill the aspect never received is dropped; a repeated report adds nothing.
        Assert.Equal(1, store.RecordReviewSkillFindings(project.DisplayName, "finding-card", "ALP-7", "review-1",
            "code-quality", verdict.SkillFindings, now));
        Assert.Equal(0, store.RecordReviewSkillFindings(project.DisplayName, "finding-card", "ALP-7", "review-1",
            "code-quality", verdict.SkillFindings, now));

        var route = $"/api/workspaces/{project.WorkspaceId}/skills/studio/dotnet";
        var detail = JsonSerializer.Deserialize<SkillLibraryDetail>(
            (await ReadOk(owner.GetAsync(route))).GetRawText(), SkillJson)!;
        var version = Assert.Single(detail.Findings);
        Assert.Equal("1.0.0", version.Version);
        Assert.Equal([digest], version.Digests);
        var finding = Assert.Single(version.Findings);
        Assert.Equal((project.Id, "ALP-7", "code-quality", "Durable writes"),
            (finding.ProjectId, finding.CardKey, finding.Aspect, finding.Section));
        var angular = JsonSerializer.Deserialize<SkillLibraryDetail>(
            (await ReadOk(owner.GetAsync($"/api/workspaces/{project.WorkspaceId}/skills/studio/angular"))).GetRawText(), SkillJson)!;
        Assert.Empty(angular.Findings);

        using (var none = await owner.GetAsync(route + "/revision-proposal?version=2.0.0"))
        {
            Assert.Equal(HttpStatusCode.NotFound, none.StatusCode);
            Assert.Equal("no-skill-findings", (await Body(none)).GetProperty("error").GetString());
        }
        using (var unknown = await owner.GetAsync(
            $"/api/workspaces/{project.WorkspaceId}/skills/studio/unknown/revision-proposal?version=1.0.0"))
        {
            Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
            Assert.Equal("unknown-skill", (await Body(unknown)).GetProperty("error").GetString());
        }
        var proposal = JsonSerializer.Deserialize<SkillRevisionProposal>(
            (await ReadOk(owner.GetAsync(route + "/revision-proposal?version=1.0.0"))).GetRawText(), SkillJson)!;
        Assert.Equal(("studio/dotnet", "1.0.0", "quality-lead", 1), (proposal.SkillId, proposal.Version, proposal.OwnerRoleId, proposal.Findings));
        Assert.Equal(project.Id, proposal.Projects[0].Id);
        Assert.Contains("studio/dotnet", proposal.Title);

        using var created = await owner.PostAsJsonAsync("/api/tasks", new
        {
            title = proposal.Title, summary = proposal.Summary, promptMarkdown = proposal.PromptMarkdown,
            watchPath = proposal.Projects[0].Id, targetState = TaskStates.Backlog, kind = "task", mode = "coding",
        });
        created.EnsureSuccessStatusCode();
        var jobId = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
        var card = factory.Services.GetRequiredService<TaskScannerService>().FindJob(jobId, project.StorageLocation)!;
        var brief = await File.ReadAllTextAsync(Path.Combine(card.FolderPath, "prompt.md"));
        Assert.Contains("`studio/dotnet`", brief);
        Assert.Contains("Version with findings: 1.0.0", brief);
        Assert.Contains("Owner role: `quality-lead`", brief);
        Assert.Contains("The skill advises File.WriteAllText for state files", brief);
        Assert.Contains("Durable writes", brief);
        Assert.Equal(packages, RunSkillSelector.InstalledPackages().Select(package => package.Sidecar));
    }
}
