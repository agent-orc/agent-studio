using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentStudio.Deploy;
using AgentStudio.Git;
using AgentStudio.Pipeline;
using AgentStudio.Projects;
using AgentStudio.Secrets;
using AgentStudio.Security;
using AgentStudio.TaskServer.Contracts;
using CreateTaskRequest = AgentStudio.Shared.CreateTaskRequest;
using AgentStudio.TestSupport;
using AgentStudio.Tasks;
using AgentStudio.Registry;
using AgentStudio.Runner;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

public sealed partial class DeployServiceTests
{
    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Routes_ServeTheSharedContract()
    {
        Build();
        WriteTenantTargets();
        WriteProjectYml("tenants:\n  - name: acme\n    tags: [premium]\n    environments: [staging, production]\n");
        Commit("tenant-definition");
        var older = Head();
        var commit = Commit("second");
        Card("DEMO-1", commit, title: "Faster page loading");
        WriteReleaseEvidence(Artifact('a'), commit);
        WriteReleaseEvidence(Artifact('b'), older);
        await using var factory = new TestHostFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.UseSetting("TaskRepository", Path.Combine(_root, "workspace"));
            builder.UseSetting("Deploy:ReleaseEvidenceRoot", Path.Combine(_root, "release-evidence"));
            builder.UseSetting("WatchPaths:0:Name", "demo");
            builder.UseSetting("WatchPaths:0:Path", _watch);
            builder.UseSetting("WatchPaths:0:RootPath", _repo);
            builder.UseSetting("WatchPaths:0:RepositoryPath", _repo);
            builder.UseSetting("ReviewDecisionOrchestrator:Enabled", "false");
            builder.UseSetting("Logging:BackendFile:LogDirectory", Path.Combine(_root, "logs"));
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(_clock);
                TestHostFactory.RemoveBackgroundHostedServices(services);
                services.RemoveAll<AgentStudio.Integration.PostMergeRunStore>();
                services.AddSingleton(new AgentStudio.Integration.PostMergeRunStore(Path.Combine(_root, "post-merge")));
                services.RemoveAll<AgentStudio.Gates.TestQuarantineStore>();
                services.AddSingleton(new AgentStudio.Gates.TestQuarantineStore(Path.Combine(_root, "test-quarantines")));
            });
        });
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        using var railDefaults = JsonDocument.Parse(await client.GetStringAsync("/api/projects/demo/acceptance-rail"));
        Assert.False(railDefaults.RootElement.GetProperty("enabled").GetBoolean());
        Assert.False(railDefaults.RootElement.TryGetProperty("dailyCap", out _));
        Assert.False(railDefaults.RootElement.GetProperty("canEdit").GetBoolean());
        using var railForbidden = await client.PutAsJsonAsync("/api/projects/demo/acceptance-rail", new { enabled = true });
        Assert.Equal(HttpStatusCode.Forbidden, railForbidden.StatusCode);
        var password = $"test-{Guid.NewGuid():N}!";
        using var bootstrap = await client.PostAsJsonAsync("/api/auth/bootstrap", new
        {
            username = "local.owner", password, displayName = "Local Owner",
        });
        bootstrap.EnsureSuccessStatusCode();
        var auth = await bootstrap.Content.ReadFromJsonAsync<AuthStatusResponse>();
        client.DefaultRequestHeaders.Add("X-CSRF-Token", auth!.CsrfToken);
        using var railInvalid = await client.PutAsJsonAsync("/api/projects/demo/acceptance-rail", new { dailyCap = 3 });
        Assert.Equal(HttpStatusCode.BadRequest, railInvalid.StatusCode);
        using var railSaved = await client.PutAsJsonAsync("/api/projects/demo/acceptance-rail", new { enabled = true });
        railSaved.EnsureSuccessStatusCode();
        using var railUpdated = JsonDocument.Parse(await client.GetStringAsync("/api/projects/demo/acceptance-rail"));
        Assert.True(railUpdated.RootElement.GetProperty("canEdit").GetBoolean());
        Assert.True(railUpdated.RootElement.GetProperty("enabled").GetBoolean());
        Assert.False(railUpdated.RootElement.TryGetProperty("dailyCap", out _));
        using var legacy = await client.PutAsJsonAsync("/api/projects/demo/acceptance-rail", new { enabled = false, dailyCap = 0 });
        legacy.EnsureSuccessStatusCode();
        using var disabled = JsonDocument.Parse(await legacy.Content.ReadAsStringAsync());
        Assert.False(disabled.RootElement.GetProperty("enabled").GetBoolean());
        Assert.False(disabled.RootElement.TryGetProperty("dailyCap", out _));
        using var defaults = JsonDocument.Parse(await client.GetStringAsync("/api/projects/demo/deploy/settings"));
        Assert.Equal("K2", defaults.RootElement.GetProperty("deployClass").GetString());
        Assert.True(factory.Services.GetRequiredService<ProjectEnvironmentService>()
            .RegisterGateArtifact("demo", Artifact('a'), commit));

        using var unknownChannel = await client.PostAsJsonAsync("/api/projects/demo/environments/releases",
            new ReleaseArtifactRequest(Artifact('a'), commit, Channel: "hotfix"));
        Assert.Equal(HttpStatusCode.BadRequest, unknownChannel.StatusCode);
        Assert.Contains("Channel 'hotfix' is not declared", await unknownChannel.Content.ReadAsStringAsync());

        using var created = await client.PostAsJsonAsync("/api/projects/demo/environments/releases",
            new ReleaseArtifactRequest(Artifact('a'), commit));
        Assert.Equal(HttpStatusCode.Accepted, created.StatusCode);
        var releaseId = JsonDocument.Parse(await created.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetString();
        // An ancestor commit after a newer release is a conflict with the stored releases.
        Assert.True(factory.Services.GetRequiredService<ProjectEnvironmentService>()
            .RegisterGateArtifact("demo", Artifact('b'), older));
        using var backwards = await client.PostAsJsonAsync("/api/projects/demo/environments/releases",
            new ReleaseArtifactRequest(Artifact('b'), older));
        Assert.Equal(HttpStatusCode.Conflict, backwards.StatusCode);
        using (var refusal = JsonDocument.Parse(await backwards.Content.ReadAsStringAsync()))
        {
            Assert.Contains("ancestor", refusal.RootElement.GetProperty("error").GetString());
            Assert.Equal("superseded", refusal.RootElement.GetProperty("reason").GetString());
        }

        using var status = JsonDocument.Parse(await client.GetStringAsync("/api/projects/demo/deploy/status"));
        using var tenants = JsonDocument.Parse(await client.GetStringAsync("/api/projects/demo/deploy/tenants"));
        Assert.Equal("acme", tenants.RootElement[0].GetProperty("name").GetString());
        using var tenantStatus = JsonDocument.Parse(await client.GetStringAsync("/api/projects/demo/deploy/status?tenant=acme"));
        Assert.Equal("acme", tenantStatus.RootElement[0].GetProperty("tenant").GetString());
        var staging = status.RootElement[0];
        Assert.Equal("staging", staging.GetProperty("environment").GetProperty("kind").GetString());
        Assert.Equal(0, staging.GetProperty("environment").GetProperty("order").GetInt32());
        Assert.Equal(JsonValueKind.Null, staging.GetProperty("currentRelease").ValueKind);
        using var releasePage = JsonDocument.Parse(await client.GetStringAsync("/api/projects/demo/deploy/releases/page?offset=0&limit=1"));
        Assert.Equal(1, releasePage.RootElement.GetProperty("total").GetInt32());
        Assert.Single(releasePage.RootElement.GetProperty("items").EnumerateArray());
        using var selectedPage = JsonDocument.Parse(await client.GetStringAsync(
            $"/api/projects/demo/deploy/releases/{releaseId}/page?limit=1"));
        Assert.Equal(0, selectedPage.RootElement.GetProperty("offset").GetInt32());
        Assert.Equal(releaseId, selectedPage.RootElement.GetProperty("items")[0].GetProperty("id").GetString());
        Assert.Equal("default", releasePage.RootElement.GetProperty("items")[0].GetProperty("channel").GetString());
        using var runPage = JsonDocument.Parse(await client.GetStringAsync(
            "/api/projects/demo/deploy/deployments/page?environmentId=stage&state=queued&offset=0&limit=1"));
        Assert.Equal(1, runPage.RootElement.GetProperty("total").GetInt32());
        Assert.Equal("queued", runPage.RootElement.GetProperty("items")[0].GetProperty("state").GetString());
        Assert.Equal(releaseId, staging.GetProperty("newerRelease").GetProperty("id").GetString());
        Assert.Equal("unknown", staging.GetProperty("health").GetString());
        var run = staging.GetProperty("currentDeployment");
        Assert.Equal(JsonValueKind.Null, run.GetProperty("tenant").ValueKind);
        Assert.Equal("queued", run.GetProperty("state").GetString());
        foreach (var name in new[] { "id", "releaseId", "environmentId", "startedAtUtc", "finishedAtUtc", "approvedBy", "steps" })
            Assert.True(run.TryGetProperty(name, out _), name);
        Assert.True(staging.TryGetProperty("cardsSinceLastDeploy", out _));

        using var release = JsonDocument.Parse(await client.GetStringAsync($"/api/projects/demo/deploy/releases/{releaseId}"));
        foreach (var name in new[] { "id", "projectId", "version", "commitSha", "artifactDigests", "processVersion",
                     "variablesVersion", "cardKeys", "createdAtUtc", "channel" })
            Assert.True(release.RootElement.GetProperty("release").TryGetProperty(name, out _), name);

        using var notes = JsonDocument.Parse(await client.GetStringAsync(
            $"/api/projects/demo/deploy/releases/{releaseId}/notes"));
        Assert.Equal("Faster page loading", notes.RootElement.GetProperty("notes")[0].GetProperty("text").GetString());
        using var cards = JsonDocument.Parse(await client.GetStringAsync("/api/projects/demo/deploy/cards"));
        Assert.Equal("DEMO-1", cards.RootElement[0].GetProperty("cardKey").GetString());
        Assert.Equal("not-deployed", cards.RootElement[0].GetProperty("environments")[1]
            .GetProperty("state").GetString());

        var deploymentId = run.GetProperty("id").GetString();
        using var approve = await client.PostAsync($"/api/projects/demo/deploy/deployments/{deploymentId}/approve", null);
        Assert.Equal(HttpStatusCode.Conflict, approve.StatusCode);
        using var unknown = await client.PostAsJsonAsync("/api/projects/demo/deploy/releases/missing/deployments",
            new DeploymentRequest("stage"));
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        using var wrongTenant = await client.PostAsJsonAsync($"/api/projects/demo/deploy/releases/{releaseId}/deployments",
            new DeploymentRequest("stage") { Tenant = "missing" });
        Assert.Equal(HttpStatusCode.BadRequest, wrongTenant.StatusCode);
        using var matrix = JsonDocument.Parse(await client.GetStringAsync("/api/deploy/matrix"));
        Assert.Equal("demo", matrix.RootElement.GetProperty("projects")[0].GetProperty("projectId").GetString());
        Assert.Equal(2, matrix.RootElement.GetProperty("projects")[0].GetProperty("tenantStatuses").GetArrayLength());
        using var filteredRuns = JsonDocument.Parse(await client.GetStringAsync("/api/projects/demo/deploy/deployments?tenant=acme"));
        Assert.Empty(filteredRuns.RootElement.EnumerateArray());
        using var log = JsonDocument.Parse(await client.GetStringAsync(
            $"/api/projects/demo/deploy/deployments/{run.GetProperty("id").GetString()}/log"));
        Assert.Contains(log.RootElement.GetProperty("lines").EnumerateArray(), line =>
            line.GetProperty("message").GetString()!.Contains("queued for Stage", StringComparison.Ordinal));

        // Production approval needs a signed-in Owner or Maintainer, also on
        // the local profile: a caller without a session, such as a coding
        // agent, is refused on the deploy and the AGT-3176 routes.
        var hosts = factory.Services.GetRequiredService<ProjectEnvironmentService>();
        var service = factory.Services.GetRequiredService<DeployService>();
        var stage = hosts.Claim("stage-host")!;
        var security = factory.Services.GetRequiredService<AccessSecurityStore>();
        // F6: the artifact route checks host identity on every profile; the enrollment name maps the job's host.
        var enrollment = security.CreateEnrollment(new RunnerEnrollmentRequest("stage-host",
            [RunnerScopes.Deploy], null, null));
        var credential = security.EnrollRunner(enrollment.Code);
        using var host = factory.CreateClient();
        var artifactUrl = $"/api/deploy/jobs/demo/{stage.Id}/artifact";
        using var unauthenticatedRequest = new HttpRequestMessage(HttpMethod.Get, artifactUrl);
        unauthenticatedRequest.Headers.Add("X-Deploy-Lease", stage.LeaseToken);
        using var unauthenticated = await host.SendAsync(unauthenticatedRequest);
        Assert.Equal(HttpStatusCode.Forbidden, unauthenticated.StatusCode);
        using var unauthenticatedContentRequest = new HttpRequestMessage(HttpMethod.Get, artifactUrl + "?content=1");
        unauthenticatedContentRequest.Headers.Add("X-Deploy-Lease", stage.LeaseToken);
        using var unauthenticatedContent = await host.SendAsync(unauthenticatedContentRequest);
        Assert.Equal(HttpStatusCode.Forbidden, unauthenticatedContent.StatusCode);
        var releaseCredential = security.EnrollRunner(security.CreateEnrollment(new RunnerEnrollmentRequest(
            "builder-only", [RunnerScopes.Release], null, null)).Code);
        host.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue(
            "Bearer", releaseCredential.Secret);
        using var wrongScopeRequest = new HttpRequestMessage(HttpMethod.Get, artifactUrl);
        wrongScopeRequest.Headers.Add("X-Deploy-Lease", stage.LeaseToken);
        using var wrongScope = await host.SendAsync(wrongScopeRequest);
        Assert.Equal(HttpStatusCode.Forbidden, wrongScope.StatusCode);
        using var wrongScopeContentRequest = new HttpRequestMessage(HttpMethod.Get, artifactUrl + "?content=1");
        wrongScopeContentRequest.Headers.Add("X-Deploy-Lease", stage.LeaseToken);
        using var wrongScopeContent = await host.SendAsync(wrongScopeContentRequest);
        Assert.Equal(HttpStatusCode.Forbidden, wrongScopeContent.StatusCode);
        host.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue(
            "Bearer", credential.Secret);
        using var withoutLease = await host.GetAsync(artifactUrl);
        Assert.Equal(HttpStatusCode.Forbidden, withoutLease.StatusCode);
        using var artifactRequest = new HttpRequestMessage(HttpMethod.Get, artifactUrl);
        artifactRequest.Headers.Add("X-Deploy-Lease", stage.LeaseToken);
        using var verified = await host.SendAsync(artifactRequest);
        Assert.Equal(HttpStatusCode.OK, verified.StatusCode);
        using (var provenance = JsonDocument.Parse(await verified.Content.ReadAsStringAsync()))
        {
            Assert.Equal("demo", provenance.RootElement.GetProperty("project").GetString());
            Assert.Equal(commit, provenance.RootElement.GetProperty("commit").GetString());
            Assert.Equal("release/test-gate", provenance.RootElement.GetProperty("gateRunId").GetString());
            Assert.Equal("container", provenance.RootElement.GetProperty("template").GetString());
            Assert.Equal(new string('a', 64), provenance.RootElement.GetProperty("digest").GetString());
        }
        Assert.Equal(releaseId, stage.ReleaseId);
        var otherCommit = Commit("reuse-digest");
        WriteReleaseEvidence(Artifact('a'), otherCommit);
        Assert.True(hosts.RegisterGateArtifact("demo", Artifact('a'), otherCommit));
        var store = factory.Services.GetRequiredService<DeployStore>();
        var original = Assert.Single(store.ReadReleaseRecords("demo"));
        Assert.True(store.AppendRelease("demo", new ReleaseRecord(
            original.Release with { Id = "ffffffffffff", CommitSha = otherCommit }, original.Environments)).Created);
        using var reusedDigestRequest = new HttpRequestMessage(HttpMethod.Get, artifactUrl);
        reusedDigestRequest.Headers.Add("X-Deploy-Lease", stage.LeaseToken);
        using var reusedDigest = await host.SendAsync(reusedDigestRequest);
        Assert.Equal(HttpStatusCode.OK, reusedDigest.StatusCode);
        using (var provenance = JsonDocument.Parse(await reusedDigest.Content.ReadAsStringAsync()))
            Assert.Equal(commit, provenance.RootElement.GetProperty("commit").GetString());
        File.Delete(Path.Combine(_root, "workspace", "deployments", "projects", "demo", "releases",
            "ffffffffffff.json"));
        var provenanceFile = Directory.GetFiles(Path.Combine(_root, "workspace", "release-registry", "records"),
            "*.json", SearchOption.AllDirectories).Single(file => file.Contains(commit, StringComparison.Ordinal));
        var provenanceBytes = File.ReadAllBytes(provenanceFile);
        File.Delete(provenanceFile);
        using var unverifiedRequest = new HttpRequestMessage(HttpMethod.Get, artifactUrl);
        unverifiedRequest.Headers.Add("X-Deploy-Lease", stage.LeaseToken);
        using var unverified = await host.SendAsync(unverifiedRequest);
        Assert.Equal(HttpStatusCode.Forbidden, unverified.StatusCode);
        File.WriteAllBytes(provenanceFile, provenanceBytes);
        File.Move(provenanceFile, provenanceFile + ".backup");
        Directory.CreateDirectory(provenanceFile);
        try
        {
            using var retryRequest = new HttpRequestMessage(HttpMethod.Get, artifactUrl);
            retryRequest.Headers.Add("X-Deploy-Lease", stage.LeaseToken);
            using var retry = await host.SendAsync(retryRequest);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, retry.StatusCode);
            Assert.Equal("claimed", hosts.Read("demo")!.Jobs.Single(item => item.Id == stage.Id).Status);
        }
        finally
        {
            Directory.Delete(provenanceFile);
            File.Move(provenanceFile + ".backup", provenanceFile);
        }
        using var saved = await client.PutAsJsonAsync("/api/projects/demo/deploy/settings", new DeploySettingsRequest("K3", false));
        saved.EnsureSuccessStatusCode();
        Assert.Contains(factory.Services.GetRequiredService<DeployStore>().ReadAudit("demo", 20),
            entry => entry.Action == "deploy-settings-changed" && entry.Actor == auth.User!.Id);
        Assert.True(hosts.Report("demo", stage.Id, ReportJob(stage, healthy: true)));
        service.SyncAfterHostCall("demo");
        var production = Assert.Single(service.Deployments("demo", "production")!);
        Assert.Equal("K3", production.DeployClass);
        Assert.Equal(commit, production.ApprovalRequest!.CommitSha);
        Assert.Contains("DEMO-1", production.ApprovalRequest.CardKeys);
        using var agent = factory.CreateClient();
        agent.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        using var refused = await agent.PostAsync($"/api/projects/demo/deploy/deployments/{production.Id}/approve", null);
        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
        Assert.Contains("Sign in again to approve", await refused.Content.ReadAsStringAsync());
        var sessionCookie = Assert.Single(bootstrap.Headers.GetValues("Set-Cookie"), cookie =>
            cookie.StartsWith(AccessSecurityStore.InsecureSessionCookieName + "=", StringComparison.Ordinal)).Split(';')[0];
        using var missingProof = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        using var missingProofRequest = new HttpRequestMessage(HttpMethod.Post,
            $"/api/projects/demo/deploy/deployments/{production.Id}/approve");
        missingProofRequest.Headers.Add("X-Client-Id", "local-default");
        missingProofRequest.Headers.Add("Cookie", sessionCookie);
        using var proofRefusal = await missingProof.SendAsync(missingProofRequest);
        Assert.Equal(HttpStatusCode.Unauthorized, proofRefusal.StatusCode);
        Assert.Contains("Sign in again to approve", await proofRefusal.Content.ReadAsStringAsync());
        using var refusedPromotion = await agent.PostAsJsonAsync("/api/projects/demo/environments/promotions/approve",
            new PromotionDecisionRequest(Artifact('a')));
        Assert.Equal(HttpStatusCode.Forbidden, refusedPromotion.StatusCode);
        // F14: the approval names the unbound DATABASE_URL and is refused until the approver confirms it.
        using var unbound = await client.PostAsJsonAsync($"/api/projects/demo/deploy/deployments/{production.Id}/approve",
            new DeploymentApprovalRequest(GuidedFailure: true));
        Assert.Equal(HttpStatusCode.Conflict, unbound.StatusCode);
        using (var gap = JsonDocument.Parse(await unbound.Content.ReadAsStringAsync()))
        {
            Assert.Equal(DeploySecretReadiness.MissingReason, gap.RootElement.GetProperty("reason").GetString());
            Assert.Equal("DATABASE_URL", gap.RootElement.GetProperty("missing")[0].GetProperty("name").GetString());
        }
        Assert.Equal(DeploymentStates.AwaitingApproval, service.DeploymentById("demo", production.Id)!.State);
        using (var readiness = JsonDocument.Parse(await client.GetStringAsync("/api/projects/demo/deploy/secret-readiness")))
            Assert.Contains(readiness.RootElement.GetProperty("environments").EnumerateArray(), item =>
                item.GetProperty("environmentId").GetString() == "production" && !item.GetProperty("ready").GetBoolean());
        using var approved = await client.PostAsJsonAsync($"/api/projects/demo/deploy/deployments/{production.Id}/approve",
            new DeploymentApprovalRequest(GuidedFailure: true, ConfirmMissingSecrets: true));
        Assert.Equal(HttpStatusCode.OK, approved.StatusCode);
        Assert.Equal(auth.User!.Id, service.DeploymentById("demo", production.Id)!.ApprovedBy);
        var productionJob = hosts.Claim("prod-host")!;
        Assert.True(hosts.Report("demo", productionJob.Id,
            new(productionJob.LeaseToken!, false, DeployEvidence.HealthFailed)));
        service.SyncAfterHostCall("demo");
        Assert.Equal(DeploymentStates.WaitingForIntervention, service.DeploymentById("demo", production.Id)!.State);
        using var unauthorizedIntervention = await agent.PostAsJsonAsync(
            $"/api/projects/demo/deploy/deployments/{production.Id}/intervention",
            new InterventionDecisionRequest("skip", "Optional health check"));
        Assert.Equal(HttpStatusCode.Forbidden, unauthorizedIntervention.StatusCode);
        using var aborted = await client.PostAsJsonAsync(
            $"/api/projects/demo/deploy/deployments/{production.Id}/intervention",
            new InterventionDecisionRequest("abort", "Health check failed"));
        Assert.Equal(HttpStatusCode.OK, aborted.StatusCode);
        Assert.Contains(service.Audit("demo")!, entry => entry.Action == "intervention-abort"
            && entry.Actor == auth.User.Id);
        service.SyncAfterHostCall("demo");
        var failures = factory.Services.GetRequiredService<TaskScannerService>().ScanAllJobsRaw()
            .Where(item => item.Id == "production-deploy-failed-" + production.Id).ToArray();
        var failure = Assert.Single(failures);
        Assert.Equal("bug", failure.TaskType);
        Assert.Contains(releaseId!, File.ReadAllText(Path.Combine(failure.FolderPath, "prompt.md")));
    }

    [Theory]
    [InlineData("networked")]
    [InlineData("local")]
    [Trait("Category", "MachineBound")]
    public async Task ArtifactRoute_RequiresDeployCredentialAndReturnsDigest(string profile)
    {
        Build();
        await using var factory = new TestHostFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.UseSetting("TaskRepository", Path.Combine(_root, "workspace"));
            builder.UseSetting("Deploy:ReleaseEvidenceRoot", Path.Combine(_root, "release-evidence"));
            builder.UseSetting("WatchPaths:0:Name", "demo");
            builder.UseSetting("WatchPaths:0:Path", _watch);
            builder.UseSetting("WatchPaths:0:RootPath", _repo);
            builder.UseSetting("WatchPaths:0:RepositoryPath", _repo);
            builder.UseSetting("Security:Profile", profile);
            builder.UseSetting("AllowedHosts", "studio.test");
            builder.UseSetting("Logging:BackendFile:LogDirectory", Path.Combine(_root, "logs"));
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(_clock);
                TestHostFactory.RemoveBackgroundHostedServices(services);
                services.RemoveAll<AgentStudio.Integration.PostMergeRunStore>();
                services.AddSingleton(new AgentStudio.Integration.PostMergeRunStore(Path.Combine(_root, "post-merge")));
                services.RemoveAll<AgentStudio.Gates.TestQuarantineStore>();
                services.AddSingleton(new AgentStudio.Gates.TestQuarantineStore(Path.Combine(_root, "test-quarantines")));
            });
        });
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        { BaseAddress = new Uri("https://studio.test") });
        var security = factory.Services.GetRequiredService<AccessSecurityStore>();
        var deployCredential = security.EnrollRunner(security.CreateEnrollment(new RunnerEnrollmentRequest(
            "stage-deploy", [RunnerScopes.Deploy], null, null)).Code);
        var releaseCredential = security.EnrollRunner(security.CreateEnrollment(new RunnerEnrollmentRequest(
            "builder-only", [RunnerScopes.Release], null, null)).Code);
        var stagePath = Path.Combine(_repo, "docs", "deployments", "environments", "stage.json");
        var declaration = JsonNode.Parse(File.ReadAllText(stagePath))!;
        declaration["targetHostId"] = deployCredential.Runner.Id;
        File.WriteAllText(stagePath, declaration.ToJsonString());
        var commit = Commit("networked-deploy-host");
        WriteReleaseEvidence(Artifact('a'), commit);
        var environments = factory.Services.GetRequiredService<ProjectEnvironmentService>();
        Assert.True(environments.RegisterGateArtifact("demo", Artifact('a'), commit));
        var created = factory.Services.GetRequiredService<DeployService>()
            .CreateRelease("demo", Artifact('a'), commit, "release-gate");
        Assert.Equal(DeployOutcomeKind.Ok, created.Kind);
        var job = environments.Claim(deployCredential.Runner.Id, requireVerifiedRelease: true)!;
        var url = $"/api/deploy/jobs/demo/{job.Id}/artifact";

        using var missingRequest = new HttpRequestMessage(HttpMethod.Get, url);
        missingRequest.Headers.Add("X-Deploy-Lease", job.LeaseToken);
        using var missing = await client.SendAsync(missingRequest);
        Assert.Equal(profile == "networked" ? HttpStatusCode.Unauthorized : HttpStatusCode.Forbidden,
            missing.StatusCode);

        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue(
            "Bearer", releaseCredential.Secret);
        using var wrongScopeRequest = new HttpRequestMessage(HttpMethod.Get, url);
        wrongScopeRequest.Headers.Add("X-Deploy-Lease", job.LeaseToken);
        using var wrongScope = await client.SendAsync(wrongScopeRequest);
        Assert.Equal(HttpStatusCode.Forbidden, wrongScope.StatusCode);

        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue(
            "Bearer", deployCredential.Secret);
        using var validRequest = new HttpRequestMessage(HttpMethod.Get, url);
        validRequest.Headers.Add("X-Deploy-Lease", job.LeaseToken);
        using var valid = await client.SendAsync(validRequest);
        Assert.Equal(HttpStatusCode.OK, valid.StatusCode);
        using var provenance = JsonDocument.Parse(await valid.Content.ReadAsStringAsync());
        Assert.Equal(new string('a', 64), provenance.RootElement.GetProperty("digest").GetString());
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task NetworkedArtifactRoute_RequiresDeployCredentialAndReturnsDigest()
    {
        Build();
        await using var factory = new TestHostFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.UseSetting("TaskRepository", Path.Combine(_root, "workspace"));
            builder.UseSetting("Deploy:ReleaseEvidenceRoot", Path.Combine(_root, "release-evidence"));
            builder.UseSetting("WatchPaths:0:Name", "demo");
            builder.UseSetting("WatchPaths:0:Path", _watch);
            builder.UseSetting("WatchPaths:0:RootPath", _repo);
            builder.UseSetting("WatchPaths:0:RepositoryPath", _repo);
            builder.UseSetting("Security:Profile", "networked");
            builder.UseSetting("AllowedHosts", "studio.test");
            builder.UseSetting("Logging:BackendFile:LogDirectory", Path.Combine(_root, "logs"));
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(_clock);
                TestHostFactory.RemoveBackgroundHostedServices(services);
                services.RemoveAll<AgentStudio.Integration.PostMergeRunStore>();
                services.AddSingleton(new AgentStudio.Integration.PostMergeRunStore(Path.Combine(_root, "post-merge")));
                services.RemoveAll<AgentStudio.Gates.TestQuarantineStore>();
                services.AddSingleton(new AgentStudio.Gates.TestQuarantineStore(Path.Combine(_root, "test-quarantines")));
            });
        });
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        { BaseAddress = new Uri("https://studio.test") });
        var security = factory.Services.GetRequiredService<AccessSecurityStore>();
        var deployCredential = security.EnrollRunner(security.CreateEnrollment(new RunnerEnrollmentRequest(
            "stage-deploy", [RunnerScopes.Deploy], null, null)).Code);
        var releaseCredential = security.EnrollRunner(security.CreateEnrollment(new RunnerEnrollmentRequest(
            "builder-only", [RunnerScopes.Release], null, null)).Code);
        var stagePath = Path.Combine(_repo, "docs", "deployments", "environments", "stage.json");
        var declaration = JsonNode.Parse(File.ReadAllText(stagePath))!;
        declaration["targetHostId"] = deployCredential.Runner.Id;
        File.WriteAllText(stagePath, declaration.ToJsonString());
        var commit = Commit("networked-deploy-host");
        WriteReleaseEvidence(Artifact('a'), commit);
        var environments = factory.Services.GetRequiredService<ProjectEnvironmentService>();
        Assert.True(environments.RegisterGateArtifact("demo", Artifact('a'), commit));
        var created = factory.Services.GetRequiredService<DeployService>()
            .CreateRelease("demo", Artifact('a'), commit, "release-gate");
        Assert.True(created.Kind == DeployOutcomeKind.Ok, created.Error);
        var job = environments.Claim(deployCredential.Runner.Id, requireVerifiedRelease: true)!;
        var url = $"/api/deploy/jobs/demo/{job.Id}/artifact";

        using var missingRequest = new HttpRequestMessage(HttpMethod.Get, url);
        missingRequest.Headers.Add("X-Deploy-Lease", job.LeaseToken);
        using var missing = await client.SendAsync(missingRequest);
        Assert.Equal(HttpStatusCode.Unauthorized, missing.StatusCode);

        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue(
            "Bearer", releaseCredential.Secret);
        using var wrongScopeRequest = new HttpRequestMessage(HttpMethod.Get, url);
        wrongScopeRequest.Headers.Add("X-Deploy-Lease", job.LeaseToken);
        using var wrongScope = await client.SendAsync(wrongScopeRequest);
        Assert.Equal(HttpStatusCode.Forbidden, wrongScope.StatusCode);

        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue(
            "Bearer", deployCredential.Secret);
        using var validRequest = new HttpRequestMessage(HttpMethod.Get, url);
        validRequest.Headers.Add("X-Deploy-Lease", job.LeaseToken);
        using var valid = await client.SendAsync(validRequest);
        Assert.Equal(HttpStatusCode.OK, valid.StatusCode);
        using var provenance = JsonDocument.Parse(await valid.Content.ReadAsStringAsync());
        Assert.Equal(new string('a', 64), provenance.RootElement.GetProperty("digest").GetString());
    }

    [Theory]
    [InlineData("approve")]
    [InlineData("reject")]
    [Trait("Category", "MachineBound")]
    public async Task PromotionRoute_DecidesOnlyThePendingRegistryDigest(string action)
    {
        Build();
        var artifact = Artifact('a');
        var commit = Head();
        WriteReleaseEvidence(artifact, commit);
        await using var factory = new TestHostFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.UseSetting("TaskRepository", Path.Combine(_root, "workspace"));
            builder.UseSetting("Deploy:ReleaseEvidenceRoot", Path.Combine(_root, "release-evidence"));
            builder.UseSetting("WatchPaths:0:Name", "demo");
            builder.UseSetting("WatchPaths:0:Path", _watch);
            builder.UseSetting("WatchPaths:0:RootPath", _repo);
            builder.UseSetting("WatchPaths:0:RepositoryPath", _repo);
            builder.UseSetting("ReviewDecisionOrchestrator:Enabled", "false");
            builder.UseSetting("Logging:BackendFile:LogDirectory", Path.Combine(_root, "logs"));
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(_clock);
                TestHostFactory.RemoveBackgroundHostedServices(services);
                services.RemoveAll<AgentStudio.Integration.PostMergeRunStore>();
                services.AddSingleton(new AgentStudio.Integration.PostMergeRunStore(Path.Combine(_root, "post-merge")));
                services.RemoveAll<AgentStudio.Gates.TestQuarantineStore>();
                services.AddSingleton(new AgentStudio.Gates.TestQuarantineStore(Path.Combine(_root, "test-quarantines")));
            });
        });
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        using var bootstrap = await client.PostAsJsonAsync("/api/auth/bootstrap", new
        {
            username = "local.owner", password = $"test-{Guid.NewGuid():N}!", displayName = "Local Owner",
        });
        bootstrap.EnsureSuccessStatusCode();
        var auth = await bootstrap.Content.ReadFromJsonAsync<AuthStatusResponse>();
        client.DefaultRequestHeaders.Add("X-CSRF-Token", auth!.CsrfToken);

        var hosts = factory.Services.GetRequiredService<ProjectEnvironmentService>();
        var deploy = factory.Services.GetRequiredService<DeployService>();
        Assert.True(hosts.RegisterGateArtifact("demo", artifact, commit));
        using var release = await client.PostAsJsonAsync("/api/projects/demo/environments/releases",
            new ReleaseArtifactRequest(artifact, commit));
        Assert.Equal(HttpStatusCode.Accepted, release.StatusCode);
        var stage = hosts.Claim("stage-host")!;
        using var settings = await client.PutAsJsonAsync("/api/projects/demo/deploy/settings", new DeploySettingsRequest("K3", false));
        settings.EnsureSuccessStatusCode();
        Assert.True(hosts.Report("demo", stage.Id, new(stage.LeaseToken!, true, "health-ok")));
        deploy.SyncAfterHostCall("demo");
        Assert.Equal("pending", Assert.Single(hosts.Read("demo")!.Promotions).Status);

        var route = $"/api/projects/demo/environments/promotions/{action}";
        using var wrong = await client.PostAsJsonAsync(route, new PromotionDecisionRequest(Artifact('b')));
        Assert.Equal(HttpStatusCode.Conflict, wrong.StatusCode);
        Assert.Equal("pending", Assert.Single(hosts.Read("demo")!.Promotions).Status);

        if (action == "approve")
        {
            // F14: Production declares DATABASE_URL and nothing binds it.
            using var unbound = await client.PostAsJsonAsync(route, new PromotionDecisionRequest(artifact));
            Assert.Equal(HttpStatusCode.Conflict, unbound.StatusCode);
            Assert.Contains("DATABASE_URL", await unbound.Content.ReadAsStringAsync());
            Assert.Equal("pending", Assert.Single(hosts.Read("demo")!.Promotions).Status);
        }
        using var decision = await client.PostAsJsonAsync(route,
            new PromotionDecisionRequest(artifact, ConfirmMissingSecrets: true));
        Assert.Equal(HttpStatusCode.OK, decision.StatusCode);
        Assert.Equal(action == "approve" ? "production-queued" : "rejected",
            Assert.Single(hosts.Read("demo")!.Promotions).Status);
        var production = hosts.Claim("prod-host");
        if (action == "approve") Assert.Equal(artifact, production!.Artifact);
        else Assert.Null(production);
    }
}
