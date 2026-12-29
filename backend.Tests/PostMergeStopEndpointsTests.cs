using System.Net;
using System.Net.Http.Json;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.Pipeline;
using AgentStudio.Clients;
using AgentStudio.Projects;
using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.TaskServer.Contracts;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-4760: environment-fault receipts, the owner lift and the run-again request over HTTP.</summary>
public sealed class PostMergeStopEndpointsTests : IDisposable
{
    private const string Runs = "/api/runner/post-merge/projects/one/runs";
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 6, 20, 30, 0, TimeSpan.Zero));
    private readonly string _root = Path.Combine(Path.GetTempPath(), "post-merge-stop-" + Guid.NewGuid().ToString("N"));
    private readonly string _tip = new('2', 40);

    [Fact]
    public async Task A_red_receipt_without_the_envelope_is_stored_inconclusive_and_its_replay_still_matches()
    {
        await using var factory = Factory();
        using var client = Client(factory);
        var terminal = await PostRed(client, "envelope-missing", PostMergeEnvironmentFaultPolicy.UnavailableEnvelope);
        using (var replay = await client.PostAsJsonAsync(Runs, terminal)) replay.EnsureSuccessStatusCode();

        var state = await client.GetFromJsonAsync<PostMergeProjectState>("/api/runner/post-merge/projects/one");
        var stored = state!.Runs.Single(run => run.Id == "envelope-missing");
        Assert.Equal("inconclusive", stored.Status);
        Assert.False(stored.FingerprintMatchesReference);
        Assert.StartsWith("Environment fault", stored.Reason);
        Assert.Null(state.LineStop);
        Assert.NotEqual("red", state.DevelopState);
    }

    [Fact]
    public async Task A_red_receipt_stored_before_the_envelope_rule_replays_idempotently()
    {
        await using var factory = Factory();
        using var client = Client(factory);
        var store = factory.Services.GetRequiredService<PostMergeRunStore>();
        var project = factory.Services.GetRequiredService<ProjectRegistry>().FindByIdOrDisplayName("one")!;
        var now = _clock.GetUtcNow();
        var envelope = new PostMergeEnvelopeFingerprint("0123456789abcdef", "fedcba9876543210",
            PostMergeEnvironmentFaultPolicy.UnavailableEnvelope, null, 3, "10.0.100", "backend-base=1", 0.2, 0.4);
        var running = new PostMergeRunRecord("before-upgrade", "one", "window", _tip, null, now, now, 1, ["dotnet test"], [],
            "running", now, null) { Envelope = envelope };
        var red = running with { Status = "red", FinishedAtUtc = now.AddMinutes(1), Verdicts = [new("dotnet test", 1, false)] };
        // The older server stored the red receipt as it arrived.
        Assert.NotNull(store.Record(project.Id, running));
        Assert.NotNull(store.Record(project.Id, red));

        using var replay = await client.PostAsJsonAsync(Runs, red);
        Assert.True(replay.IsSuccessStatusCode, await replay.Content.ReadAsStringAsync());
        Assert.Equal("red", store.Read(project.Id).Runs.Single(run => run.Id == red.Id).Status);
    }

    [Fact]
    public async Task The_owner_lifts_a_stop_and_requests_a_fresh_run_of_the_current_tip()
    {
        await using var factory = Factory();
        using var client = Client(factory);
        await PostRed(client, "worker-red", "worker");
        var stopped = await client.GetFromJsonAsync<PostMergeProjectState>("/api/runner/post-merge/projects/one");
        Assert.NotNull(stopped!.LineStop);
        var lift = PostMergeStopEndpoints.LiftPath("one");

        using (var missing = await client.PostAsJsonAsync(lift, new PostMergeStopLiftRequest(" ")))
            Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        using (var lifted = await client.PostAsJsonAsync(lift, new PostMergeStopLiftRequest("Envelope canary red on kori-coding")))
        {
            Assert.True(lifted.IsSuccessStatusCode, await lifted.Content.ReadAsStringAsync());
            var record = await lifted.Content.ReadFromJsonAsync<PostMergeStopLift>();
            Assert.Equal("worker-red", record!.RunId);
            Assert.Equal("Envelope canary red on kori-coding", record.Reason);
        }
        var state = await client.GetFromJsonAsync<PostMergeProjectState>("/api/runner/post-merge/projects/one");
        Assert.Null(state!.LineStop);
        Assert.Equal(_tip, state.FreshRun!.TipSha);
        Assert.Equal("worker-red", state.FreshRun.LiftedRunId);
        var audit = factory.Services.GetRequiredService<ControlPlaneAuditLog>();
        Assert.Single(audit.ReadNewest(entry => entry.Operation == OperatorOperationIds.PostMergeStopLift
            && entry.Outcome == "lifted" && entry.Target == stopped.Project, 10));
        using (var again = await client.PostAsJsonAsync(lift, new PostMergeStopLiftRequest("again")))
        {
            Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
            Assert.Contains("develop-not-stopped", await again.Content.ReadAsStringAsync());
        }

        using var fresh = await client.PostAsJsonAsync("/api/projects/one/develop-check/fresh-run", new PostMergeFreshRunBody("Measure again"));
        Assert.True(fresh.IsSuccessStatusCode, await fresh.Content.ReadAsStringAsync());
        Assert.Equal("Measure again", (await fresh.Content.ReadFromJsonAsync<PostMergeFreshRunRequest>())!.Reason);
    }

    [Fact]
    public void An_operator_token_alone_cannot_lift_but_may_ask_for_a_fresh_run()
    {
        var lift = OperatorOperationCatalog.ResolveWrite("POST", "/api/projects/{}/develop-check/lift-environment-stop")!;
        Assert.Equal((OperatorOperationIds.PostMergeStopLift, OperatorTier.T2),
            (lift.OperationId, OperatorOperationCatalog.Find(lift.OperationId)!.Tier));
        Assert.Equal(OperatorPolicyReasons.ApprovalRequired,
            OperatorPolicy.TierGate(OperatorOperationCatalog.Find(lift.OperationId))!.Reason);
        var fresh = OperatorOperationCatalog.ResolveWrite("POST", "/api/projects/{}/develop-check/fresh-run")!;
        Assert.Equal(OperatorTier.T1, OperatorOperationCatalog.Find(fresh.OperationId)!.Tier);
    }

    [Fact]
    public async Task Container_failure_stops_develop_through_the_run_endpoint()
    {
        await using var factory = Factory();
        using var client = Client(factory);
        await PostRed(client, "container-red", "container");
        var state = await client.GetFromJsonAsync<PostMergeProjectState>("/api/runner/post-merge/projects/one");
        Assert.Equal("red", Assert.Single(state!.Runs).Status);
        Assert.Equal("container", Assert.Single(state.Runs).Envelope!.CgroupKind);
    }

    private async Task<PostMergeRunRecord> PostRed(HttpClient client, string id, string cgroupKind)
    {
        var now = _clock.GetUtcNow();
        const string command = "dotnet test backend.Tests/OrchestratorApi.Tests.csproj --no-build";
        var envelope = new PostMergeEnvelopeFingerprint("0123456789abcdef", "fedcba9876543210", cgroupKind,
            cgroupKind == "worker" ? "300000 100000" : null, 3, "10.0.100", "backend-base=1", 0.2, 0.4);
        var running = new PostMergeRunRecord(id, "one", "window", _tip, null, now, now, 1, [command], [],
            "running", now, null) { Envelope = envelope };
        (await client.PostAsJsonAsync(Runs, running)).EnsureSuccessStatusCode();
        const string test = "OrchestratorApi.Tests.DemoTests.Fails";
        var terminal = running with
        {
            Status = "red", FinishedAtUtc = now.AddMinutes(2),
            Verdicts = [new(command, 1, false, "Failed " + test, [test])],
            TestVerdicts = [new(test, "backend-base", "base",
                [new(PostMergeRunPhases.Initial, PostMergeTestResults.Fail, null, _tip),
                 new(PostMergeRunPhases.Repeat, PostMergeTestResults.Fail, 10, _tip)], PostMergeClassificationHints.Ambiguous)],
            Failure = new("fingerprint-" + id, [test], "Failed " + test, [], [], null, false, false),
        };
        (await client.PostAsJsonAsync(Runs, terminal)).EnsureSuccessStatusCode();
        return terminal;
    }

    private WebApplicationFactory<Program> Factory()
    {
        var factory = new TestHostFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = _root, ["Security:Profile"] = "local", ["AllowedHosts"] = "*",
            }));
            builder.ConfigureServices(services =>
            {
                TestHostFactory.RemoveBackgroundHostedServices(services);
                services.Replace(ServiceDescriptor.Singleton(new PostMergeRunStore(Path.Combine(_root, "post-merge"))));
                services.Replace(ServiceDescriptor.Singleton<TimeProvider>(_clock));
            });
        });
        var path = Directory.CreateDirectory(Path.Combine(_root, "one")).FullName;
        factory.Services.GetRequiredService<ProjectRegistry>().EnsureProjectForStorage(path, "one", DefaultWorkspace.Id, _clock);
        factory.Services.GetRequiredService<ProjectSettingsService>().SetTestingStrategy("one", TestingStrategies.Fast);
        return factory;
    }

    private static HttpClient Client(WebApplicationFactory<Program> factory)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", DefaultClientIdentity.Id);
        return client;
    }

    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }
}
