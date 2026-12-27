extern alias Runner;

using System.Net;
using System.Text.Json;
using AgentStudio.Security;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;
using RunnerClient = Runner::AgentRunner.TaskServerClient;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-5420: the live server keeps the failure history itself when no
/// standalone Task Server is configured, and the review and the gate read it.
/// </summary>
public sealed class LocalFailureFingerprintTests : IDisposable
{
    // The runner client asks for the last 24 hours of its own wall clock, so
    // the server clock of these tests always runs ahead of it.
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2099, 1, 1, 8, 0, 0, TimeSpan.Zero));
    private readonly string _root = Path.Combine(Path.GetTempPath(), "failure-fingerprints-" + Guid.NewGuid().ToString("N"));

    public LocalFailureFingerprintTests() => Directory.CreateDirectory(_root);

    [Fact]
    public void Store_counts_events_and_keeps_one_per_report_key()
    {
        var store = Store();
        store.Record(Event("fp", "AGT-1", "report-1"));
        store.Record(Event("fp", "AGT-1", "report-1"));
        Assert.Equal(1, Assert.Single(store.Read("fp")).Count);

        _clock.Advance(TimeSpan.FromHours(1));
        store.Record(Event("fp", "AGT-2", "report-2") with { Executor = "host-b" });
        store.Record(Event("other", "AGT-3", "report-3"));

        var history = Assert.Single(store.Read("fp"));
        Assert.Equal(2, history.Count);
        Assert.Equal(["AGT-1", "AGT-2"], history.CardKeys);
        Assert.Equal(["host-a", "host-b"], history.Executors);
        Assert.Equal(TimeSpan.FromHours(1), history.LastSeen - history.FirstSeen);
        Assert.Equal(2, store.Read().Count);

        Assert.Throws<FailureFingerprintConflictException>(() => store.Record(Event("changed", "AGT-1", "report-1")));
        Assert.Throws<ArgumentException>(() => store.Record(Event(" ", "AGT-1", "report-4")));
        Assert.Empty(store.Read("changed"));
        Assert.Equal(["AGT-2"], Assert.Single(store.Read("fp", _clock.GetUtcNow().UtcDateTime)).CardKeys);
    }

    [Fact]
    public void Store_deletes_old_events_with_the_first_new_event_of_a_day()
    {
        Store().Record(Event("old", "AGT-1", "report-1"));
        _clock.Advance(TimeSpan.FromDays(30) - TimeSpan.FromHours(1));
        Store().Record(Event("kept", "AGT-1", "report-2"));
        Assert.Single(Store().Read("old"));

        // Past the retention on the same day: the clean-up already ran, also for a restarted server.
        _clock.Advance(TimeSpan.FromHours(2));
        Store().Record(Event("kept", "AGT-1", "report-3"));
        Assert.Single(Store().Read("old"));

        _clock.Advance(TimeSpan.FromDays(1));
        Store().Record(Event("kept", "AGT-1", "report-3"));
        Assert.Single(Store().Read("old"));
        Store().Record(Event("kept", "AGT-1", "report-4"));
        Assert.Empty(Store().Read("old"));
        Assert.Equal(3, Assert.Single(Store().Read("kept")).Count);
    }

    [Fact]
    public async Task Runner_reads_ids_and_only_the_cards_of_its_projects()
    {
        await using var factory = Factory();
        var alpha = Runner(factory, "alpha-host", "alpha");
        var beta = Runner(factory, "beta-host", "beta");
        var everywhere = Runner(factory, "all-host", RunnerProjectBinding.AllProjects);

        await alpha.RecordFailureFingerprintAsync(Event("fp", "card-one", "report-1"), default);
        var own = Assert.Single(await alpha.ReadFailureFingerprintsAsync("fp", default));
        Assert.Equal(1, own.Count);
        Assert.Equal(["card-one"], own.CardKeys);
        Assert.Equal(["AGT-1"], Assert.Single(factory.Services.GetRequiredService<FailureFingerprintStore>().Read("fp")).CardKeys);

        await beta.RecordFailureFingerprintAsync(Event("fp", "card-two", "report-2") with { Executor = "host-b" }, default);
        var filtered = Assert.Single(await alpha.ReadFailureFingerprintsAsync("fp", default));
        Assert.Equal(1, filtered.Count);
        Assert.Equal(["card-one"], filtered.CardKeys);
        Assert.Equal(["host-a"], filtered.Executors);

        var refused = await Assert.ThrowsAsync<Runner::AgentRunner.TaskServerException>(() =>
            alpha.RecordFailureFingerprintAsync(Event("fp", "card-two", "report-3"), default));
        Assert.Equal((int)HttpStatusCode.Forbidden, refused.StatusCode);
        var unknown = await Assert.ThrowsAsync<Runner::AgentRunner.TaskServerException>(() =>
            alpha.RecordFailureFingerprintAsync(Event("fp", "gone", "report-4"), default));
        Assert.Equal((int)HttpStatusCode.Forbidden, unknown.StatusCode);
        var conflict = await Assert.ThrowsAsync<Runner::AgentRunner.TaskServerException>(() =>
            alpha.RecordFailureFingerprintAsync(Event("changed", "card-one", "report-1"), default));
        Assert.Equal((int)HttpStatusCode.Conflict, conflict.StatusCode);

        // A card that no longer exists keeps its stored name.
        await everywhere.RecordFailureFingerprintAsync(Event("fp", "AGT-99", "report-5"), default);
        var all = Assert.Single(await everywhere.ReadFailureFingerprintsAsync("fp", default));
        Assert.Equal(3, all.Count);
        Assert.Equal(["card-one", "card-two", "AGT-99"], all.CardKeys);
        Assert.Equal(1, Assert.Single(await alpha.ReadFailureFingerprintsAsync("fp", default)).Count);
    }

    [Fact]
    public async Task Gate_key_and_runner_id_are_one_card()
    {
        await using var factory = Factory();
        var runner = Runner(factory, "alpha-host", "alpha");
        var counter = Assert.IsType<LocalGateFailureFingerprintCounter>(
            factory.Services.GetRequiredService<IGateFailureFingerprintCounter>());

        await runner.RecordFailureFingerprintAsync(Event("fp", "card-one", "review-1"), default);
        Assert.Equal(["AGT-1"], (await counter.RecordAndReadCardsAsync("fp", "AGT-1", "gate-1", default))!);

        var history = Assert.Single(await runner.ReadFailureFingerprintsAsync("fp", default));
        Assert.Equal(2, history.Count);
        Assert.Equal(["card-one"], history.CardKeys);

        // The counter leaves out what is older than its window, and an unreadable store never invents a cause.
        _clock.Advance(TaskServerGateFailureFingerprintCounter.CountingWindow + TimeSpan.FromMinutes(1));
        Assert.Equal(["BET-1"], (await counter.RecordAndReadCardsAsync("fp", "BET-1", "gate-2", default))!);
        SqliteConnection.ClearAllPools();
        File.WriteAllText(Path.Combine(_root, ".metadata", "failure-fingerprints", "events.sqlite"), new string('x', 4096));
        Assert.Null(await counter.RecordAndReadCardsAsync("fp", "AGT-1", "gate-3", default));
    }

    [Theory]
    [InlineData(null, typeof(LocalGateFailureFingerprintCounter))]
    [InlineData("https://task-server.test", typeof(TaskServerGateFailureFingerprintCounter))]
    public async Task Configured_base_address_selects_the_counter(string? baseUrl, Type expected)
    {
        await using var factory = Factory(baseUrl);
        Assert.IsType(expected, factory.Services.GetRequiredService<IGateFailureFingerprintCounter>());
        Assert.Equal(baseUrl is null, factory.Services.GetService<LocalFailureFingerprints>() is not null);
    }

    [Theory]
    [Trait("Category", "MachineBound")]
    [InlineData(true, DeliveryFailureDiagnosis.Intermittent)]
    [InlineData(false, DeliveryFailureDiagnosis.FirstOccurrence)]
    public async Task Review_recognises_a_test_that_failed_an_hour_ago(bool seenBefore, string expected)
    {
        if (OperatingSystem.IsWindows()) return;
        await using var factory = Factory();
        var client = Runner(factory, "alpha-host", "alpha");
        var (origin, sha) = SeedRepository();
        var marker = Path.Combine(_root, "runs");
        var command = new ReviewCommandDto("verify", "build-tests", "sh", ["-c",
            "if grep -q subject product.txt; then " +
            $"echo run >> '{marker}'; if [ \"$(wc -l < '{marker}')\" -eq 1 ]; then " +
            "echo 'not ok 1 - session timing'; exit 1; fi; fi; echo 'Total tests: 1'"], CompareToBaseline: true);
        var now = _clock.GetUtcNow().UtcDateTime;
        var subject = new AgentStudio.TaskServer.Contracts.ReviewSubjectDto("subject", "card-one", "run", RunnerClient.RepositoryIdentity(origin)!, origin, sha,
            "refs/heads/task/card", null, null, "coding-host", "policy",
            new([command], ["build-tests"], IntegrationRef: "refs/heads/main"), now);
        var lease = new ReviewLeaseDto("lease", "attempt", "subject", "alpha-host", "instance", "review-host", 1,
            now, now.AddMinutes(2), "active", "review-attempt", 26410);
        var options = new Runner::AgentRunner.RunnerOptions
        {
            ServerUrl = "http://localhost", RunnerId = "alpha-host", RunnerName = "alpha-host", Hostname = "review-host",
            BackendName = "review", Role = "review", WorkDir = Path.Combine(_root, "coding"),
            ReviewWorkDir = Path.Combine(_root, "review"), ReviewTempBase = Path.Combine(_root, "tmp"),
            BaseBranch = "main", TtlSeconds = 120, HeartbeatSeconds = 30,
        };
        var workspace = new Runner::AgentRunner.RemoteReviewWorkspace(options, subject, lease, _ => { },
            async fingerprint =>
            {
                if (seenBefore)
                {
                    await client.RecordFailureFingerprintAsync(Event(fingerprint, "card-one", "earlier"), default);
                    _clock.Advance(TimeSpan.FromHours(1));
                }
                return (await client.ReadFailureFingerprintsAsync(fingerprint, default)).FirstOrDefault();
            });
        await workspace.PrepareAsync(null!, default);

        var evidence = await workspace.ExecutePlanAsync(default);

        var candidate = Assert.Single(evidence.Commands, item => item.WorkspaceRole == "candidate");
        Assert.Equal(expected, candidate.Diagnosis?.Classification);
        Assert.DoesNotContain("fingerprint=unavailable", candidate.Diagnosis!.Evidence);
        Assert.Contains($"history-24h: other-cards=0; prior={(seenBefore ? 1 : 0)}", candidate.Diagnosis.Evidence);
    }

    [Fact]
    public async Task Gate_request_carries_the_history_and_the_diagnosis_is_recorded()
    {
        await using var factory = Factory();
        var fingerprints = factory.Services.GetRequiredService<LocalFailureFingerprints>();
        var store = factory.Services.GetRequiredService<FailureFingerprintStore>();
        const string fingerprint = "code:0123456789abcdef";
        store.Record(Event(fingerprint, "AGT-1", "earlier-own"));
        store.Record(Event(fingerprint, "BET-1", "earlier-other"));
        store.Record(Event("review:other", "BET-1", "review"));
        var transport = new RedTransport(fingerprint);
        var runner = new RemoteBuildTestGateRunner(transport, NullLogger<RemoteBuildTestGateRunner>.Instance,
            fingerprints: fingerprints);

        await runner.RunAsync(new BuildTestGateRequest(_root, new string('a', 40), "merge-gate")
        {
            JobId = "card-one", RequireExactSubject = true,
        }, null, null, PostStepMode.Fail, TimeSpan.FromMinutes(1), default);

        // The worker compares with the job id, so its own card must not count as another one.
        var sent = Assert.Single(transport.Request!.FailureHistory!);
        Assert.Equal(["card-one", "BET-1"], sent.CardKeys);
        Assert.Equal(2, sent.Count);
        var wire = JsonSerializer.Deserialize<BuildTestGateRequest>(
            JsonSerializer.Serialize(transport.Request, RemoteBuildTestGateRunner.Json), RemoteBuildTestGateRunner.Json);
        Assert.Equal(sent.CardKeys, Assert.Single(wire!.FailureHistory!).CardKeys);
        var recorded = Assert.Single(store.Read(fingerprint));
        Assert.Equal(3, recorded.Count);
        Assert.Equal(["AGT-1", "BET-1"], recorded.CardKeys);
    }

    private sealed class RedTransport(string fingerprint) : IRemoteGateTransport
    {
        public BuildTestGateRequest? Request { get; private set; }

        public Task<BuildTestGateResult> RunAsync(BuildTestGateRequest request, IReadOnlyList<string>? changedFiles,
            BuildProfile? profile, PostStepMode mode, TimeSpan timeout, CancellationToken ct)
        {
            Request = request;
            return Task.FromResult(new BuildTestGateResult(BuildTestGateVerdict.Fail, 1, 1, "", "red", false, false)
            {
                ExpectedSha = request.ExpectedSha, TestedSha = request.ExpectedSha, GateId = request.GateId,
                GateRunId = "run-1", FailureFingerprint = fingerprint, FailureKind = BuildTestGateFailureKind.Code,
                Diagnosis = new(DeliveryFailureDiagnosis.Product, 1, []),
            });
        }
    }

    private FailureFingerprintStore Store() => new(new ConfigurationBuilder().AddInMemoryCollection(
        new Dictionary<string, string?> { ["TaskRepository"] = _root }).Build(), _clock);

    private static RecordFailureFingerprintRequest Event(string fingerprint, string card, string report)
        => new(fingerprint, card, "host-a", "review", report);

    private WebApplicationFactory<Program> Factory(string? taskServer = null)
    {
        SeedCard("alpha", "card-one", "AGT-1");
        SeedCard("beta", "card-two", "BET-1");
        var factory = new TestHostFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            if (taskServer is not null) builder.UseSetting("TaskServer:BaseUrl", taskServer);
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = _root, ["Security:Profile"] = SecurityProfiles.Networked, ["AllowedHosts"] = "studio.test",
                ["WatchPaths:0:Name"] = "alpha", ["WatchPaths:0:Path"] = Path.Combine(_root, "alpha"),
                ["WatchPaths:0:RootPath"] = Path.Combine(_root, "alpha"),
                ["WatchPaths:1:Name"] = "beta", ["WatchPaths:1:Path"] = Path.Combine(_root, "beta"),
                ["WatchPaths:1:RootPath"] = Path.Combine(_root, "beta"),
            }));
            builder.ConfigureTestServices(services =>
            {
                TestHostFactory.RemoveBackgroundHostedServices(services);
                services.Replace(ServiceDescriptor.Singleton<TimeProvider>(_clock));
            });
        });
        factory.Services.GetRequiredService<TaskIndexCache>().ForceRefresh();
        return factory;
    }

    private void SeedCard(string project, string id, string key)
    {
        foreach (var state in TaskStates.All) Directory.CreateDirectory(Path.Combine(_root, project, state));
        var folder = Directory.CreateDirectory(Path.Combine(_root, project, TaskStates.AutoReview, id)).FullName;
        File.WriteAllText(Path.Combine(folder, "task.json"), JsonSerializer.Serialize(new
        {
            id, key, title = id, state = TaskStates.AutoReview, order = 1, agent = "codex",
        }));
        File.WriteAllText(Path.Combine(folder, "prompt.md"), "Brief");
    }

    private static RunnerClient Runner(WebApplicationFactory<Program> factory, string name, string project)
    {
        var security = factory.Services.GetRequiredService<AccessSecurityStore>();
        var enrolled = security.EnrollRunner(security.CreateEnrollment(
            new RunnerEnrollmentRequest(name, null, null, null, [project])).Code);
        var http = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://studio.test"), HandleCookies = false,
        });
        return new RunnerClient(http, enrolled.Runner.Id, authToken: enrolled.Secret);
    }

    private (string Origin, string Sha) SeedRepository()
    {
        var origin = Path.Combine(_root, "origin.git");
        var seed = Path.Combine(_root, "seed");
        Git(_root, "init", "-q", "--bare", origin);
        Git(_root, "init", "-q", "-b", "main", seed);
        File.WriteAllText(Path.Combine(seed, "product.txt"), "baseline\n");
        Git(seed, "add", ".");
        Git(seed, "commit", "-q", "-m", "baseline");
        Git(seed, "remote", "add", "origin", origin);
        Git(seed, "push", "-q", "origin", "main");
        Git(seed, "checkout", "-q", "-b", "task/card");
        File.WriteAllText(Path.Combine(seed, "product.txt"), "subject\n");
        Git(seed, "commit", "-q", "-am", "subject");
        Git(seed, "push", "-q", "origin", "task/card");
        return (origin, Git(seed, "rev-parse", "HEAD"));
    }

    private static string Git(string cwd, params string[] args)
    {
        var start = new System.Diagnostics.ProcessStartInfo("git")
        {
            WorkingDirectory = cwd, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
        };
        foreach (var arg in new[] { "-c", "user.name=Test", "-c", "user.email=test@example.invalid" }.Concat(args))
            start.ArgumentList.Add(arg);
        using var process = System.Diagnostics.Process.Start(start)!;
        var error = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, error.Result);
        return output.Trim();
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }
}
