extern alias Runner;

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using AgentStudio.Deploy;
using AgentStudio.Pipeline;
using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

public sealed class TestQuarantineEndpointsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "quarantine-endpoints-" + Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 11, 26, 12, 0, 0, TimeSpan.Zero));

    [Fact]
    public async Task Networked_runner_is_project_bound_and_still_needs_lifecycle_evidence()
    {
        using var factory = new TestHostFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            { ["TaskRepository"] = _root, ["Security:Profile"] = "networked", ["AllowedHosts"] = "studio.test" }));
            builder.ConfigureTestServices(services =>
            {
                TestHostFactory.RemoveBackgroundHostedServices(services);
                services.Replace(ServiceDescriptor.Singleton(new PostMergeRunStore(Path.Combine(_root, "post-merge"))));
                services.Replace(ServiceDescriptor.Singleton<TimeProvider>(_clock));
                services.Replace(ServiceDescriptor.Singleton(sp => new PostMergeIncidentService(
                    sp.GetRequiredService<PostMergeRunStore>(), sp.GetRequiredService<TaskMutationService>(),
                    sp.GetRequiredService<TaskScannerService>(), sp.GetRequiredService<TaskStateMachine>(),
                    _clock, sp.GetRequiredService<ILogger<PostMergeIncidentService>>(),
                    sp.GetRequiredService<TestQuarantineStore>(), containsRepair: (_, _, _) => true)));
            });
        });
        var services = factory.Services;
        var registry = services.GetRequiredService<ProjectRegistry>();
        var store = services.GetRequiredService<TestQuarantineStore>();
        var runs = services.GetRequiredService<PostMergeRunStore>();
        var security = services.GetRequiredService<AccessSecurityStore>();
        var now = _clock.GetUtcNow();
        var (one, entry) = Seed("alpha");
        var (two, foreignEntry) = Seed("beta");
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://studio.test") });
        UseRunner("bound", [RunnerScopes.Claim, RunnerScopes.Completion]);
        var allowed = $"/api/projects/{one.ShortCode}/test-quarantines";
        var foreign = $"/api/projects/{two.Id}/test-quarantines";
        var foreignState = JsonContentSnapshot(store.Read(two.Id));
        var foreignRuns = JsonContentSnapshot(runs.Read(two.Id));
        var lift = new LiftTestQuarantineRequest(["first", "second"]);
        var start = new StartTestQuarantineRequest(entry.Test, entry.Card, entry.Kind, entry.IncidentFingerprint);
        var foreignStart = new StartTestQuarantineRequest(foreignEntry.Test, foreignEntry.Card, foreignEntry.Kind,
            foreignEntry.IncidentFingerprint, RunId: "first");

        using (var response = await client.GetAsync(foreign))
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        using (var response = await client.PostAsJsonAsync(foreign + "/start", foreignStart))
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        using (var response = await client.PostAsync($"{foreign}/{foreignEntry.Id}/renew", null))
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        using (var response = await client.PostAsJsonAsync($"{foreign}/{foreignEntry.Id}/lift", lift))
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(foreignState, JsonContentSnapshot(store.Read(two.Id)));
        Assert.Equal(foreignRuns, JsonContentSnapshot(runs.Read(two.Id)));

        Assert.Equal(entry.Id, Assert.Single((await client.GetFromJsonAsync<ProjectTestQuarantine[]>(allowed))!).Id);
        UseRunner("claim-only", [RunnerScopes.Claim]);
        using (var response = await client.PostAsJsonAsync($"{allowed}/{entry.Id}/lift", lift))
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        UseRunner("completion-only", [RunnerScopes.Completion]);
        using (var response = await client.GetAsync(allowed))
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        using (var response = await client.PostAsJsonAsync(allowed + "/start", start))
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using (var response = await client.PostAsync($"{allowed}/{entry.Id}/renew", null))
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        using (var response = await client.PostAsJsonAsync($"{allowed}/{entry.Id}/lift", new LiftTestQuarantineRequest(["second"])))
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        // A reason does not replace the evidence of the last two covering runs.
        using (var response = await client.PostAsJsonAsync($"{allowed}/{entry.Id}/lift", new { reason = "The repair is integrated." }))
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Null(Assert.Single(store.Read(one.Id).Entries).LiftedAtUtc);
        using (var response = await client.PostAsJsonAsync($"{allowed}/{entry.Id}/lift", lift))
            response.EnsureSuccessStatusCode();
        var lifted = Assert.Single(store.Read(one.Id).Entries);
        Assert.Equal(lift.EvidenceRunIds, lifted.LiftEvidence);
        Assert.Null(lifted.LiftReason);

        void UseRunner(string name, string[] scopes)
        {
            var credential = security.EnrollRunner(security.CreateEnrollment(
                new RunnerEnrollmentRequest(name, scopes, null, null, [one.Id])).Code);
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", credential.Secret);
        }

        (ProjectRecord Project, ProjectTestQuarantine Entry) Seed(string name)
        {
            var path = Path.Combine(_root, name);
            Directory.CreateDirectory(path);
            var project = registry.EnsureProjectForStorage(path, name, DefaultWorkspace.Id, _clock);
            var expires = now.AddDays(1);
            var entry = store.Start(project.Id, new("held-test", "Tests.Flaky", "repair", DateOnly.FromDateTime(expires.UtcDateTime),
                null, null, "held", "owner", now, expires, "fingerprint", [], []), []);
            foreach (var (id, tip, finished) in new[] { ("first", new string('a', 40), now), ("second", new string('b', 40), now.AddMinutes(1)) })
            {
                var running = new PostMergeRunRecord(id, name, "window", tip, null, null, null, 1,
                    ["test"], [], "running", finished, null);
                Assert.NotNull(runs.Record(project.Id, running));
                Assert.NotNull(runs.Record(project.Id, running with
                {
                    Status = "green", FinishedAtUtc = finished, Verdicts = [new("test", 0, false)],
                    TestVerdicts = [new(entry.Test, "suite", "routine",
                        [new(PostMergeRunPhases.Initial, PostMergeTestResults.Pass, null, tip)], PostMergeClassificationHints.Flaky)],
                }));
            }
            return (project, entry);
        }

        static string JsonContentSnapshot<T>(T state) => System.Text.Json.JsonSerializer.Serialize(state);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Union_counts_mutations_audit_and_release_hold_share_the_same_store()
    {
        using var factory = new TestHostFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            { ["TaskRepository"] = _root, ["Security:Profile"] = "local", ["AllowedHosts"] = "*" }));
            builder.ConfigureTestServices(services =>
            {
                TestHostFactory.RemoveBackgroundHostedServices(services);
                services.Replace(ServiceDescriptor.Singleton(new PostMergeRunStore(Path.Combine(_root, "post-merge"))));
                services.Replace(ServiceDescriptor.Singleton<TimeProvider>(_clock));
            });
        });
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        var registry = factory.Services.GetRequiredService<ProjectRegistry>();
        var tasks = Path.Combine(_root, "tasks");
        Directory.CreateDirectory(tasks);
        var project = registry.EnsureProjectForStorage(tasks, "demo", DefaultWorkspace.Id, _clock);
        var role = await client.GetFromJsonAsync<System.Text.Json.JsonElement>("/api/projects/demo/line-guardian/role");
        Assert.Equal("guardian", role.GetProperty("role").GetProperty("kind").GetString());
        var guardian = await client.GetFromJsonAsync<AgentStudio.TeamMembers.GuardianProjectState>("/api/projects/demo/line-guardian");
        Assert.False(guardian!.Live);
        using (var early = await client.PutAsJsonAsync("/api/projects/demo/line-guardian/mode",
            new AgentStudio.TeamMembers.GuardianModeRequest(true)))
            Assert.Equal(HttpStatusCode.Conflict, early.StatusCode);
        factory.Services.GetRequiredService<AgentStudio.TeamMembers.LineGuardianStore>()
            .SetLive(project.Id, false, "owner", true, _clock.GetUtcNow().AddDays(-7));
        (await client.PutAsJsonAsync("/api/projects/demo/line-guardian/mode",
            new AgentStudio.TeamMembers.GuardianModeRequest(true))).EnsureSuccessStatusCode();
        Assert.True((await client.GetFromJsonAsync<AgentStudio.TeamMembers.GuardianProjectState>("/api/projects/demo/line-guardian"))!.Live);
        (await client.PutAsJsonAsync("/api/projects/demo/line-guardian/mode",
            new AgentStudio.TeamMembers.GuardianModeRequest(false))).EnsureSuccessStatusCode();
        var review = await client.GetFromJsonAsync<AgentStudio.TeamMembers.GuardianReview>("/api/projects/demo/line-guardian/review");
        Assert.Equal("guardian-v1", review!.Template);
        Assert.Equal(6, review.Criteria.Count);
        Assert.True(review.ShadowWeekComplete);
        using (var invalid = await client.PutAsJsonAsync("/api/projects/demo/line-guardian/review/weights", new Dictionary<string, double>()))
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        var weights = AgentStudio.TeamMembers.GuardianReviewProjection.DefaultWeights.ToDictionary(p => p.Key, p => p.Value);
        weights["false-blames"] = 30;
        (await client.PutAsJsonAsync("/api/projects/demo/line-guardian/review/weights", weights)).EnsureSuccessStatusCode();
        review = await client.GetFromJsonAsync<AgentStudio.TeamMembers.GuardianReview>("/api/projects/demo/line-guardian/review");
        Assert.Equal(30, review!.Criteria.Single(c => c.Id == "false-blames").Weight);
        (await client.PostAsJsonAsync("/api/projects/demo/line-guardian/review/evidence",
            new AgentStudio.TeamMembers.GuardianReviewEvidence("http-proof", "fixture", _clock.GetUtcNow(), "false-blame", "receipt:http-proof")))
            .EnsureSuccessStatusCode();
        Assert.Equal("http-proof", Assert.Single((await client.GetFromJsonAsync<AgentStudio.TeamMembers.GuardianProjectState>(
            "/api/projects/demo/line-guardian"))!.ReviewEvidence).Id);
        var mutations = factory.Services.GetRequiredService<TaskMutationService>();
        var card = mutations.CreateJob(new AgentStudio.Shared.CreateTaskRequest
            { Project = project.Id, Title = "Repair", TargetState = TaskStates.Preparation })!;
        using var started = await client.PostAsJsonAsync("/api/projects/demo/test-quarantines/start",
            new StartTestQuarantineRequest("Tests.Fails", card, "held", "fingerprint", ["backend/Features/Pipeline"]));
        started.EnsureSuccessStatusCode();
        var entry = (await started.Content.ReadFromJsonAsync<ProjectTestQuarantine>())!;
        var summary = Assert.Single((await client.GetFromJsonAsync<DevelopStateSummary[]>("/api/develop-states"))!, row => row.Project == "demo");
        Assert.Equal(1, summary.QuarantinedCount);
        Assert.Equal(1, summary.HeldCount);
        var state = await client.GetFromJsonAsync<PostMergeProjectState>("/api/runner/post-merge/projects/demo");
        Assert.Equal(entry.Id, Assert.Single(state!.Quarantines).Id);
        Assert.Equal(entry.Id, Assert.Single(state.Holds).QuarantineId);
        var repo = Path.Combine(_root, "hold-repository");
        Directory.CreateDirectory(repo);
        async Task Git(params string[] args)
        {
            var result = await Runner::AgentRunner.ProcessRunner.RunAsync("git", args, repo, ct: CancellationToken.None);
            Assert.True(result.Success, result.StdErr);
        }
        await Git("init", "-q", "-b", "develop");
        await Git("config", "user.name", "Test");
        await Git("config", "user.email", "test@example.invalid");
        File.WriteAllText(Path.Combine(repo, "base.txt"), "base");
        await Git("add", ".");
        await Git("commit", "-qm", "base");
        await Git("checkout", "-qb", "delivery");
        Directory.CreateDirectory(Path.Combine(repo, "backend", "Features", "Pipeline"));
        File.WriteAllText(Path.Combine(repo, "backend", "Features", "Pipeline", "Changed.cs"), "changed");
        await Git("add", ".");
        await Git("commit", "-qm", "delivery");
        var local = factory.Services.GetRequiredService<MergeIntoDevelopRunner>();
        var blocked = local.QuarantineHoldReason("demo", "ordinary", tasks, repo, "develop", "delivery");
        Assert.Contains(entry.Id, blocked);
        Assert.Contains("Tests.Fails", blocked);
        Assert.Contains("backend/Features/Pipeline", blocked);
        Assert.Null(local.QuarantineHoldReason("demo", card, tasks, repo, "develop", "delivery"));
        var deliverySha = (await Runner::AgentRunner.ProcessRunner.RunAsync("git", ["rev-parse", "delivery"], repo,
            ct: CancellationToken.None)).StdOut.Trim();
        var queued = new RemoteDeliveryIntegrationRequest("demo", "ordinary", tasks, repo, "develop",
            IntegrationStrategies.DirectMerge, PipelineTypes.Task, _clock.GetUtcNow(), ReviewedResultSha: deliverySha);
        Assert.Contains("Tests.Fails", local.QueuedQuarantineHoldReason(queued));
        Assert.Null(local.QueuedQuarantineHoldReason(queued with { JobId = card }));
        var priority = local.ReadQueuePriorityFacts("demo")!;
        Assert.Contains(priority.ActiveQuarantines, hold => hold.RepairCardId == card);
        await Git("checkout", "-qb", "unrelated", "develop");
        Directory.CreateDirectory(Path.Combine(repo, "frontend"));
        File.WriteAllText(Path.Combine(repo, "frontend", "safe.ts"), "safe");
        await Git("add", ".");
        await Git("commit", "-qm", "unrelated");
        Assert.Null(local.QuarantineHoldReason("demo", "ordinary", tasks, repo, "develop", "unrelated"));
        var unrelatedSha = (await Runner::AgentRunner.ProcessRunner.RunAsync("git", ["rev-parse", "unrelated"], repo,
            ct: CancellationToken.None)).StdOut.Trim();
        Assert.Null(local.QueuedQuarantineHoldReason(queued with { ReviewedResultSha = unrelatedSha }));
        var release = factory.Services.GetRequiredService<DeployService>().CreateRelease("demo", "image", new string('a', 40), "owner");
        Assert.Equal(DeployOutcomeKind.Conflict, release.Kind);
        Assert.Equal("test-quarantine-held", release.Reason);
        using (var refused = await client.PostAsJsonAsync($"/api/projects/demo/test-quarantines/{entry.Id}/renew", new { }))
            Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        factory.Services.GetRequiredService<TaskStateMachine>().MoveJob(card, TaskStates.Progress, tasks);
        _clock.Advance(TimeSpan.FromHours(24));
        (await client.PostAsJsonAsync($"/api/projects/demo/test-quarantines/{entry.Id}/renew", new { })).EnsureSuccessStatusCode();
        using (var refused = await client.PostAsJsonAsync($"/api/projects/demo/test-quarantines/{entry.Id}/renew", new { }))
            Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        (await client.PostAsJsonAsync($"/api/projects/demo/test-quarantines/{entry.Id}/lift", new LiftTestQuarantineRequest())).EnsureSuccessStatusCode();
        var lifted = Assert.Single((await client.GetFromJsonAsync<ProjectTestQuarantine[]>("/api/projects/demo/test-quarantines"))!);
        Assert.Equal("owner", lifted.LiftedBy);
        Assert.NotNull(lifted.ResolvedOn);
        Assert.Empty((await client.GetFromJsonAsync<PostMergeProjectState>("/api/runner/post-merge/projects/demo"))!.Quarantines);
        Assert.Equal(["start", "renew", "lift"], factory.Services.GetRequiredService<TestQuarantineStore>().Read(project.Id).Audit.Select(row => row.Operation));
        (await client.PostAsJsonAsync("/api/projects/demo/test-quarantines/start",
            new StartTestQuarantineRequest("Tests.Flaky", card, "report-only", "flaky"))).EnsureSuccessStatusCode();
        var reportOnlyRelease = factory.Services.GetRequiredService<DeployService>().CreateRelease("demo", "image", new string('a', 40), "owner");
        Assert.NotEqual("test-quarantine-held", reportOnlyRelease.Reason);
        Assert.NotEqual("develop-red", reportOnlyRelease.Reason);
    }

    [Fact]
    public async Task Owner_sees_the_waiting_cards_and_ends_the_hold_with_a_stored_reason()
    {
        using var factory = new TestHostFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            { ["TaskRepository"] = _root, ["Security:Profile"] = "local", ["AllowedHosts"] = "*" }));
            builder.ConfigureTestServices(services =>
            {
                TestHostFactory.RemoveBackgroundHostedServices(services);
                services.Replace(ServiceDescriptor.Singleton(new PostMergeRunStore(Path.Combine(_root, "post-merge"))));
                services.Replace(ServiceDescriptor.Singleton<TimeProvider>(_clock));
            });
        });
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        var tasks = Path.Combine(_root, "tasks");
        Directory.CreateDirectory(tasks);
        var project = factory.Services.GetRequiredService<ProjectRegistry>()
            .EnsureProjectForStorage(tasks, "demo", DefaultWorkspace.Id, _clock);
        var mutations = factory.Services.GetRequiredService<TaskMutationService>();
        string Create(string title, string lane) => mutations.CreateJob(new AgentStudio.Shared.CreateTaskRequest
            { Project = project.Id, Title = title, TargetState = lane })!;
        var repair = Create("Repair", TaskStates.Preparation);
        var blocked = Create("Blocked by the hold", TaskStates.Backlog);
        var pathless = Create("Paths unavailable", TaskStates.Backlog);
        var foreign = Create("Blocked by another hold", TaskStates.Backlog);
        var now = _clock.GetUtcNow();
        var store = factory.Services.GetRequiredService<TestQuarantineStore>();
        var hold = store.Start(project.Id, new("hold-1", "Tests.Nightly", repair, DateOnly.FromDateTime(now.AddDays(1).UtcDateTime),
            null, null, "held", "system", now, now.AddDays(1), "fingerprint", [], ["backend/Features/Gates"]), []);
        string Block(ProjectTestQuarantine entry) => AgentStudio.OrchestrationDecisions.HoldScopePolicy.IntegrationBlock(
            ["backend/Features/Gates/Changed.cs"], AgentStudio.OrchestrationDecisions.HoldScopePolicy.ActiveHolds([entry], now), "card")!;
        factory.Services.GetRequiredService<AgentStudio.Integration.DeliveryIntegrationQueueBoard>().Publish("demo",
        [
            new(blocked, "waiting", now) { WaitReason = Block(hold) },
            new(pathless, "waiting", now) { WaitReason = "Active quarantine hold: delivery merge-base paths are unavailable. "
                + $"Waiting for Tests.Other repair other, Tests.Nightly repair {repair}." },
            new(foreign, "waiting", now) { WaitReason = Block(hold with { Id = "hold-12", Test = "Tests.NightlyOther" }) },
            new("unheld", "waiting", now),
        ]);

        var scanner = factory.Services.GetRequiredService<TaskScannerService>();
        string Key(string id) => scanner.FindJob(id, tasks)!.Key ?? id;
        var listed = Assert.Single((await client.GetFromJsonAsync<System.Text.Json.JsonElement[]>("/api/projects/demo/test-quarantines"))!);
        Assert.Equal("Tests.Nightly", listed.GetProperty("test").GetString());
        Assert.Equal(Key(repair), listed.GetProperty("repairCard").GetProperty("key").GetString());
        Assert.Equal(TaskStates.Preparation, listed.GetProperty("repairCard").GetProperty("lane").GetString());
        Assert.Equal([Key(blocked), Key(pathless)],
            listed.GetProperty("waitingCards").EnumerateArray().Select(card => card.GetProperty("key").GetString()));

        var lift = $"/api/projects/demo/test-quarantines/{hold.Id}/lift";
        using (var refused = await client.PostAsJsonAsync(lift, new { reason = new string('x', 281) }))
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Null(Assert.Single(store.Read(project.Id).Entries).LiftedAtUtc);

        _clock.Advance(TimeSpan.FromMinutes(5));
        (await client.PostAsJsonAsync(lift, new { reason = " The repair is integrated. " })).EnsureSuccessStatusCode();
        var state = new TestQuarantineStore(Path.Combine(_root, "test-quarantines")).Read(project.Id);
        foreach (var stored in new[] { Assert.Single(state.Entries), state.Audit.Last().After })
        {
            Assert.Equal("The repair is integrated.", stored.LiftReason);
            Assert.Equal("owner", stored.LiftedBy);
            Assert.Equal(_clock.GetUtcNow(), stored.LiftedAtUtc);
        }
        listed = Assert.Single((await client.GetFromJsonAsync<System.Text.Json.JsonElement[]>("/api/projects/demo/test-quarantines"))!);
        Assert.Empty(listed.GetProperty("waitingCards").EnumerateArray());
    }

    [Fact]
    public void Runner_and_service_account_principals_cannot_lift_without_evidence_as_owner()
    {
        var context = new DefaultHttpContext();
        Assert.True(TestQuarantineEndpoints.Owner(context));
        context.Items[AccessSecurityMiddleware.RunnerPrincipalItem] = new RunnerPrincipal("runner", "runner", "credential", new HashSet<string>());
        Assert.False(TestQuarantineEndpoints.Owner(context));
    }

    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }
}
