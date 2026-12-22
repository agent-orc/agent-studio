using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.Deploy;
using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.TeamMembers;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

public sealed partial class TeamMemberEndpointsOccurrenceTests : TeamMemberEndpointsTests
{
    [Fact]
    public async Task Deployment_hosting_starts_active_with_an_AGT_scoped_proposal_grant()
    {
        const string role = "deployment-hosting";
        string path;
        string instanceId;
        using (var factory = BuildFactory())
        using (var owner = await OwnerClientAsync(factory))
        {
            var workspace = await ReadOk(owner.PostAsJsonAsync("/api/workspaces", new { displayName = "AGT" }));
            var workspaceId = workspace.GetProperty("id").GetString()!;
            var otherProject = RegisterAlpha(factory);
            var services = factory.Services;
            var projects = services.GetRequiredService<ProjectRegistry>();
            var repository = Path.Combine(_workspace, "agt-repository");
            var dossier = Path.Combine(repository, "docs", "operations", "deployment-story");
            Directory.CreateDirectory(Path.Combine(repository, ".git"));
            Directory.CreateDirectory(dossier);
            File.WriteAllText(Path.Combine(dossier, "index.html"), "<h1>Deployment story</h1>");
            var project = projects.EnsureProjectForStorage(Path.Combine(_workspace, "projects", "agt"), "AGT", workspaceId, _clock);
            projects.SetRepositoryPath(project.Id, repository);
            Assert.Equal("PROJ-002", project.Id);
            path = $"/api/workspaces/{workspaceId}/team-members";
            var entry = FindRole(await ReadOk(owner.GetAsync(path)));
            Assert.True(entry.GetProperty("startsActive").GetBoolean());
            Assert.Equal(JsonValueKind.Null, entry.GetProperty("activation").ValueKind);

            using var refused = await owner.PostAsJsonAsync($"{path}/{role}/activate", new { });
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
            Assert.Equal("step-up-required", (await Body(refused)).GetProperty("error").GetString());
            await ReadOk(owner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
            var activation = await ReadOk(owner.PostAsJsonAsync($"{path}/{role}/activate", new { }));
            Assert.Equal("active", activation.GetProperty("state").GetString());
            instanceId = activation.GetProperty("instanceId").GetString()!;

            var security = services.GetRequiredService<AccessSecurityStore>();
            var principal = security.FindTeamMemberPrincipal(workspaceId, instanceId)!;
            Assert.Equal(["PROJ-002"], principal.TeamMemberProjects);
            var grant = Assert.Single(security.ListStandingGrants(principal.Id));
            Assert.Equal(OperatorTier.T1, grant.Tier);
            Assert.Equal(OperatorScopeKinds.Workspace, grant.Scope.Kind);
            Assert.Equal(["PROJ-002"], grant.Scope.Projects);
            Assert.Equal(OperatorOperationIds.TeamMemberPublish, grant.Operations);

            var now = _clock.GetUtcNow();
            await ReadOk(owner.PostAsJsonAsync("/api/operations/deploy-records", new DeployRecordReport
            {
                Id = "studio-deploy",
                ToCommit = new string('a', 40),
                StartedAtUtc = now.AddMinutes(-3),
                EndedAtUtc = now.AddMinutes(-1),
                Outcome = "rolled-back",
            }));
            var stored = services.GetRequiredService<TeamMemberActivationStore>().FindInstance(workspaceId, instanceId)!;
            var occurrences = services.GetRequiredService<TeamMemberOccurrenceService>();
            var receipt = new TeamMemberOccurrenceReceipt("occurrence", workspaceId, role, role, stored.DescriptorRevision,
                now.UtcDateTime, now.UtcDateTime, TeamMemberOccurrenceStates.Admitted, null, [], null);
            var grounds = occurrences.BuildGrounds(receipt, stored, now.UtcDateTime);
            var deploy = Assert.Single(grounds.Sources, source => source.Ref == "deploy-record:studio-deploy");
            Assert.Equal(project.DisplayName, deploy.Project);
            Assert.Contains("120 seconds. Rollbacks: 1.", deploy.Summary);
            Assert.Contains(grounds.Sources, source => source.Ref == "dossier:deployment-story");
            var repair = new TeamMemberItemDraftV1(TeamMemberItemKinds.Proposal,
                "Investigate the Studio rollback", "The last Studio deploy rolled back.", project.DisplayName,
                [new TeamMemberEvidenceV1(deploy.Ref, Measured: true)], 3, 3, 0.9, "studio-deploy:repair",
                DraftCard: true, Area: "deploy.history", DossierKey: "deployment-story", DossierSection: "evidence",
                DraftTitle: "Investigate the Studio rollback", DraftPrompt: "Review the deploy record and propose a repair.");
            Assert.Null(TeamMemberOutputValidator.Validate(new([repair]), grounds, stored, [], [], [], now.UtcDateTime));
            Assert.Empty(occurrences.BuildGrounds(receipt with { WorkspaceId = otherProject.WorkspaceId }, stored,
                now.UtcDateTime).Sources);
        }

        using var restarted = BuildFactory(bootstrapOwner: false);
        using var reader = await OwnerClientAsync(restarted);
        var saved = FindRole(await ReadOk(reader.GetAsync(path))).GetProperty("activation");
        Assert.Equal(instanceId, saved.GetProperty("instanceId").GetString());
        Assert.Equal("active", saved.GetProperty("state").GetString());

        static JsonElement FindRole(JsonElement list) => Assert.Single(list.GetProperty("teamMembers").EnumerateArray(),
            entry => entry.GetProperty("id").GetString() == role);
    }
}
