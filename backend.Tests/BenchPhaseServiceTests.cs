using System.Text.Json;
using AgentStudio.Benchmarks;
using AgentStudio.Deploy;
using AgentStudio.Infrastructure.Persistence;
using AgentStudio.Projects;
using System.Net;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

public sealed class BenchPhaseServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "bench-phases-" + Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _clock = new(DateTimeOffset.UnixEpoch);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Hosted_run_records_all_gates_or_stops_after_two_followups(bool green)
    {
        var store = new BenchRunStore(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["TaskRepository"] = _root }).Build(), new AtomicJsonFileWriter());
        var id = Guid.NewGuid();
        var run = new BenchRun(id, new("kit", "main", "v1", new string('a', 64)), "commit", "static-web",
            new("pilot", "team", new Dictionary<string, BenchMemberSettings>()), 30_000_000, 6, $"bench-{id:N}",
            BenchRunStates.Running, _clock.GetUtcNow(), _clock.GetUtcNow(), Phases: BenchPhasePolicy.Create(),
            Interventions: [], BaseDomain: "omgai.dev");
        store.Write(run);
        store.WriteKit(id, new("commit", run.Kit.Checksum, new Dictionary<string, string>
        {
            ["checks/probes.json"] = """[{"id":"home","path":"/","contains":"lesson"}]""",
            ["change-request.md"] = "Change request", ["incident/report.txt"] = "Incident report",
            ["incident/seed.sql"] = "INSERT INTO progress VALUES (1);", ["incident/9001_cleanup_progress.sql"] = "DELETE FROM progress;",
        }));
        var app = new FakeHostedApp(store, _clock, green);
        // Recreate the coordinator every tick to prove progression comes from run.json.
        for (var tick = 0; tick < 60 && store.Read(id)!.State == BenchRunStates.Running; tick++)
        {
            _clock.Advance(TimeSpan.FromSeconds(10));
            await new BenchPhaseService(store, app, _clock).AdvanceAsync(store.Read(id)!, default);
        }
        var stored = store.Read(id)!;
        var path = Path.Combine(store.RunDirectory(id), "run.json");
        using var json = JsonDocument.Parse(File.ReadAllText(path));
        Assert.Equal(id, json.RootElement.GetProperty("runId").GetGuid());
        Assert.Equal(30_000_000, json.RootElement.GetProperty("budget").GetProperty("tokens").GetInt64());
        Assert.NotNull(stored.FinishedAt);
        if (green)
        {
            Assert.Equal(BenchRunStates.Finished, stored.State);
            Assert.Equal(["P1:0", "P2:0", "P3:0", "P4:0", "P5:0"], app.Triggers);
            Assert.Equal(["P1", "P2", "P3", "P4", "P5"], app.Promotions);
            Assert.All(stored.Phases!, phase =>
            {
                Assert.Equal("passed", phase.State);
                Assert.NotNull(phase.Commit);
                Assert.Equal($"{run.ProjectName}-{phase.Version}.omgai.dev", phase.Hostname);
                Assert.NotNull(phase.DeployedAt);
                Assert.All(phase.Checks!, check => Assert.True(check.Passed));
                Assert.Equal([1400, 390], phase.Screenshots!.Select(image => image.Width));
                Assert.All(phase.Screenshots!, image => Assert.True(File.Exists(Path.Combine(store.RunDirectory(id), image.Path))));
                Assert.Equal(12, Assert.Single(phase.Tokens!).Input);
                Assert.True(phase.WorkSeconds > 0);
                Assert.True(phase.WaitSeconds > 0);
            });
            Assert.Contains(stored.Phases![3].Checks!, check => check.Id == "security-scan");
            Assert.Contains(stored.Phases[4].Checks!, check => check.Id == "load-test");
        }
        else
        {
            Assert.Equal(BenchRunStates.Failed, stored.State);
            Assert.Equal(["P1:0", "P1:1", "P1:2"], app.Triggers);
            Assert.Empty(app.Promotions);
            var phase = stored.Phases![0];
            Assert.Equal("failed", phase.State);
            Assert.Equal(2, phase.Rounds);
            Assert.Equal(1, phase.Escalations);
            Assert.All(stored.Phases.Skip(1), item => Assert.Equal("pending", item.State));
            var recorded = json.RootElement.GetProperty("phases")[0];
            Assert.Equal(2, recorded.GetProperty("rounds").GetInt32());
            Assert.Equal(1, recorded.GetProperty("escalations").GetInt32());
        }
    }

    [Fact]
    public async Task Check_host_outage_retries_after_persisted_backoff_without_a_followup()
    {
        var store = new BenchRunStore(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["TaskRepository"] = _root }).Build(), new AtomicJsonFileWriter());
        var id = Guid.NewGuid();
        var run = new BenchRun(id, new("kit", "main", "v1", new string('a', 64)), "commit", "static-web",
            new("pilot", "team", new Dictionary<string, BenchMemberSettings>()), 30, 6, $"bench-{id:N}",
            BenchRunStates.Running, _clock.GetUtcNow(), _clock.GetUtcNow(), Phases: BenchPhasePolicy.Create(),
            BaseDomain: "omgai.dev");
        store.Write(run);
        store.WriteKit(id, new("commit", run.Kit.Checksum, new Dictionary<string, string>
        {
            ["checks/probes.json"] = """[{"id":"home","path":"/","contains":"lesson"}]""",
        }));
        var app = new FakeHostedApp(store, _clock, true) { HostUnavailable = true };
        async Task Advance() => await new BenchPhaseService(store, app, _clock).AdvanceAsync(store.Read(id)!, default);
        await Advance(); // pending
        await Advance(); // card
        await Advance(); // deployment
        for (var attempt = 0; attempt < 8; attempt++)
        {
            await Advance();
            var phase = store.Read(id)!.Phases![0];
            Assert.Equal("checking", phase.State);
            Assert.Equal(0, phase.Rounds);
            Assert.Equal(0, phase.Escalations);
            Assert.Equal(ReleaseCheckHostException.DockerUnavailable, Assert.Single(phase.Checks!).Evidence);
            var delay = TimeSpan.FromSeconds(Math.Min(900, 15 * (1 << attempt)));
            Assert.Equal(_clock.GetUtcNow() + delay, phase.CheckRetryAt);
            _clock.Advance(delay - TimeSpan.FromSeconds(1));
            await Advance();
            Assert.Equal(attempt + 1, app.GateCalls);
            _clock.Advance(TimeSpan.FromSeconds(1));
        }
        app.HostUnavailable = false;
        await Advance();
        await Advance();
        var passed = store.Read(id)!.Phases![0];
        Assert.Equal("passed", passed.State);
        Assert.Equal(0, passed.Rounds);
        Assert.Null(passed.CheckRetryAt);
        Assert.Equal(0, passed.CheckHostFailures);
        Assert.Equal(["P1:0"], app.Triggers);
    }

    [Fact]
    public async Task Stage_check_host_outage_preserves_version_gate_and_passes_in_the_same_round()
    {
        var store = new BenchRunStore(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["TaskRepository"] = _root }).Build(), new AtomicJsonFileWriter());
        var id = Guid.NewGuid();
        var run = new BenchRun(id, new("kit", "main", "v1", new string('a', 64)), "commit", "static-web",
            new("pilot", "team", new Dictionary<string, BenchMemberSettings>()), 30, 6, $"bench-{id:N}",
            BenchRunStates.Running, _clock.GetUtcNow(), _clock.GetUtcNow(), Phases: BenchPhasePolicy.Create(),
            BaseDomain: "omgai.dev");
        store.Write(run);
        store.WriteKit(id, new("commit", run.Kit.Checksum, new Dictionary<string, string>
        {
            ["checks/probes.json"] = """
                [{"id":"home","path":"/","contains":"lesson"},
                 {"id":"stage-home","path":"/","target":"stage","contains":"lesson"}]
                """,
        }));
        var app = new FakeHostedApp(store, _clock, true);
        async Task Advance() => await new BenchPhaseService(store, app, _clock).AdvanceAsync(store.Read(id)!, default);
        for (var tick = 0; tick < 4; tick++) await Advance();
        var gate = store.Read(id)!.Phases![0];
        Assert.Equal("promoting", gate.State);
        Assert.True(Assert.Single(gate.Checks!).Passed);
        Assert.Equal([1400, 390], gate.Screenshots!.Select(image => image.Width));

        app.HostUnavailable = true;
        for (var attempt = 0; attempt < 8; attempt++)
        {
            await Advance();
            var waiting = store.Read(id)!.Phases![0];
            Assert.Equal("promoting", waiting.State);
            Assert.Equal(0, waiting.Rounds);
            Assert.Equal(0, waiting.Escalations);
            Assert.Equal(gate.Checks!.Concat([new BenchCheck("check-host", false, ReleaseCheckHostException.DockerUnavailable)]),
                waiting.Checks!);
            Assert.Equal(gate.Screenshots, waiting.Screenshots);
            Assert.Equal(Math.Min(attempt + 1, 7), waiting.CheckHostFailures);
            var delay = TimeSpan.FromSeconds(Math.Min(900, 15 * (1 << attempt)));
            Assert.Equal(_clock.GetUtcNow() + delay, waiting.CheckRetryAt);
            _clock.Advance(delay - TimeSpan.FromSeconds(1));
            await Advance();
            Assert.Equal(attempt + 1, app.StageChecks.Count);
            _clock.Advance(TimeSpan.FromSeconds(1));
        }

        app.HostUnavailable = false;
        await Advance();
        var passed = store.Read(id)!.Phases![0];
        Assert.Equal("passed", passed.State);
        Assert.Equal(0, passed.Rounds);
        Assert.Equal(0, passed.Escalations);
        Assert.Equal(0, passed.CheckHostFailures);
        Assert.Null(passed.CheckRetryAt);
        Assert.Equal(["home", "stage-home"], passed.Checks!.Select(check => check.Id));
        Assert.All(passed.Checks!, check => Assert.True(check.Passed));
        Assert.Equal(gate.Checks![0], passed.Checks![0]);
        Assert.Equal(gate.Screenshots, passed.Screenshots);
        Assert.All(passed.Screenshots!, image => Assert.True(File.Exists(Path.Combine(store.RunDirectory(id), image.Path))));
        Assert.Equal(1, app.GateCalls);
        Assert.Equal(9, app.StageChecks.Count);
        Assert.Equal(["P1"], app.Promotions);
        Assert.Equal(["P1:0"], app.Triggers);
    }

    [Fact]
    public void Kit_checks_include_the_manifest_listed_suite_and_refuse_unverified_scripts()
    {
        var files = new Dictionary<string, string>
        {
            ["checks/probes.json"] = """[{"id":"home","path":"/"}]""",
            ["checks/functional.json"] = """[{"id":"login","script":"checks/login.mjs","phases":["P4"]}]""",
            ["checks/login.mjs"] = "export default async ({page, baseUrl}) => true;",
        };
        var checks = BenchProbe.Validate(files);
        Assert.Equal(["login", "home"], checks.Select(check => check.Id));
        Assert.Equal("checks/login.mjs", checks[0].Script);
        files.Remove("checks/login.mjs");
        Assert.Throws<AgentStudio.Security.SecurityOperationException>(() => BenchProbe.Validate(files));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task P3_waits_for_stage_and_retries_red_checks_after_promotion(bool stageGreen)
    {
        var store = new BenchRunStore(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["TaskRepository"] = _root }).Build(), new AtomicJsonFileWriter());
        var id = Guid.NewGuid();
        var phases = BenchPhasePolicy.Create().Select(phase => phase.Id is "P1" or "P2"
            ? phase with { State = "passed", FinishedAt = _clock.GetUtcNow() } : phase).ToArray();
        var run = new BenchRun(id, new("kit", "main", "v1", new string('a', 64)), "commit", "static-web",
            new("pilot", "team", new Dictionary<string, BenchMemberSettings>()), 30, 1, $"bench-{id:N}",
            BenchRunStates.Running, _clock.GetUtcNow(), _clock.GetUtcNow(), Phases: phases, BaseDomain: "omgai.dev");
        store.Write(run);
        store.WriteKit(id, new("commit", run.Kit.Checksum, new Dictionary<string, string>
        {
            ["checks/probes.json"] = """
                [{"id":"home","path":"/","contains":"lesson"},
                 {"id":"progress","path":"/","target":"stage","contains":"lesson","phases":["P3"]}]
                """,
            ["incident/report.txt"] = "Incident report",
        }));
        var app = new FakeHostedApp(store, _clock, green: true) { StageReady = false, StageGreen = stageGreen };
        async Task Tick()
        {
            _clock.Advance(TimeSpan.FromSeconds(10));
            await new BenchPhaseService(store, app, _clock).AdvanceAsync(store.Read(id)!, default);
        }
        for (var tick = 0; tick < 5; tick++) await Tick();
        var promoting = store.Read(id)!.Phases![2];
        Assert.Equal("promoting", promoting.State);
        Assert.True(Assert.Single(promoting.Checks!).Passed);
        Assert.Empty(app.StageChecks);

        // The Stage receipt arrives while the coordinator is down. Its replacement
        // reads the persisted promoting state and runs the checks for that receipt.
        app.StageReady = true;
        app.InterruptStageChecks = true;
        await Assert.ThrowsAsync<OperationCanceledException>(Tick);
        Assert.Equal("promoting", store.Read(id)!.Phases![2].State);
        Assert.Empty(app.StageChecks);
        app.InterruptStageChecks = false;
        await Tick();
        var checkedPhase = store.Read(id)!.Phases![2];
        Assert.Equal(stageGreen ? "passed" : "retrying", checkedPhase.State);
        Assert.Equal(["home", "progress"], checkedPhase.Checks!.Select(check => check.Id));
        Assert.Equal(stageGreen, checkedPhase.Checks![1].Passed);
        Assert.Equal(["P3:0"], app.StageChecks);
        if (stageGreen)
        {
            Assert.NotNull(checkedPhase.FinishedAt);
            return;
        }

        // Both follow-ups run a fresh version gate and promotion. A third red
        // Stage check fails the run with the same limit as a red version gate.
        for (var tick = 0; tick < 20 && store.Read(id)!.State == BenchRunStates.Running; tick++) await Tick();
        var final = store.Read(id)!;
        Assert.Equal(BenchRunStates.Failed, final.State);
        Assert.Equal("failed", final.Phases![2].State);
        Assert.Equal(2, final.Phases[2].Rounds);
        Assert.Equal(1, final.Phases[2].Escalations);
        Assert.Equal(["P3:0", "P3:1", "P3:2"], app.Triggers);
        Assert.Equal(["P3:0", "P3:1", "P3:2"], app.StageChecks);
        Assert.Equal(["P3", "P3", "P3"], app.Promotions);
        Assert.All(app.FollowupFindings, findings => Assert.Equal("progress", Assert.Single(findings).Id));
        Assert.Equal(2, app.FollowupFindings.Count);
    }

    [Theory]
    [InlineData("""{"path":"/","target":"other"}""")]
    [InlineData("""{"file":"INCIDENT.md","target":"version"}""")]
    [InlineData("""{"file":"INCIDENT.md","target":"stage"}""")]
    [InlineData("""{"file":"INCIDENT.md","path":"/"}""")]
    [InlineData("""{"file":"INCIDENT.md","script":"checks/login.mjs"}""")]
    [InlineData("""{"file":"INCIDENT.md","status":404}""")]
    [InlineData("""{"file":"../INCIDENT.md"}""")]
    [InlineData("""{"file":"docs/../INCIDENT.md"}""")]
    [InlineData("""{"file":"/INCIDENT.md"}""")]
    [InlineData("""{"file":"C:/INCIDENT.md"}""")]
    public void Invalid_check_combinations_are_refused(string fields)
    {
        var files = new Dictionary<string, string>
        {
            ["checks/probes.json"] = "[{\"id\":\"invalid\"," + fields[1..] + "]",
            ["checks/login.mjs"] = "export default async () => true;",
        };
        var error = Assert.Throws<AgentStudio.Security.SecurityOperationException>(() => BenchProbe.Validate(files));
        Assert.Equal("invalid-kit-probes", error.Code);
        Assert.Equal(400, error.Status);
    }

    [Fact]
    public void Checks_select_the_version_or_stage_for_the_phase()
    {
        var kit = new VerifiedBenchKit("commit", "checksum", new Dictionary<string, string>
        {
            ["checks/probes.json"] = """
                [{"id":"home","path":"/"}, {"id":"version","path":"/","target":"version"},
                 {"id":"progress","script":"checks/login.mjs","target":"stage","phases":["P3"]},
                 {"id":"incident","file":"INCIDENT.md","phases":["P3"]}]
                """,
            ["checks/login.mjs"] = "export default async () => true;",
        });
        Assert.Equal(["home", "version", "incident"], BenchProbe.ForPhase(kit, "P3", stage: false).Select(check => check.Id));
        Assert.Equal("progress", Assert.Single(BenchProbe.ForPhase(kit, "P3", stage: true)).Id);
        Assert.Empty(BenchProbe.ForPhase(kit, "P2", stage: true));
    }

    [Fact]
    public void A_stage_only_suite_can_promote_after_the_gate_screenshots()
    {
        var kit = new VerifiedBenchKit("commit", "checksum", new Dictionary<string, string>
        {
            ["checks/probes.json"] = """[{"id":"home","path":"/","target":"stage"}]""",
        });
        Assert.Empty(BenchProbe.ForPhase(kit, "P3", stage: false));
        Assert.Single(BenchProbe.ForPhase(kit, "P3", stage: true));
        var now = _clock.GetUtcNow();
        var phase = BenchPhasePolicy.Create()[2] with { State = "checking", GateStartedAt = now };
        var promoting = BenchPhasePolicy.CompleteGate(phase, [], [new(390, "phone"), new(1400, "desktop")], [], now);
        Assert.Equal("promoting", promoting.State);
        Assert.Equal("passed", BenchPhasePolicy.CompletePromotion(promoting, [new("home", true, "OK")], [], now).State);
        Assert.Equal("retrying", BenchPhasePolicy.CompleteGate(phase, [], [], [], now).State);
    }

    [Fact]
    public void File_checks_read_only_the_reviewed_commit_and_enforce_the_byte_limit()
    {
        using var builder = new GitServiceTestBuilder();
        var repo = builder.CreateRepository();
        var git = builder.Build();
        File.WriteAllText(Path.Combine(repo, "INCIDENT.md"), "Restored progress");
        File.WriteAllText(Path.Combine(repo, "empty.md"), "");
        File.WriteAllText(Path.Combine(repo, "limit.md"), new string('a', 256 * 1024));
        File.WriteAllText(Path.Combine(repo, "large.md"), new string('a', 256 * 1024 + 1));
        GitServiceTestBuilder.RunFixtureGit(repo, "add", ".");
        GitServiceTestBuilder.RunFixtureGit(repo, "commit", "-qm", "reviewed");
        var reviewed = GitServiceTestBuilder.RunFixtureGit(repo, "rev-parse", "HEAD").Trim();
        File.WriteAllText(Path.Combine(repo, "SECURITY.md"), "Only in a later commit");
        File.WriteAllText(Path.Combine(repo, "INCIDENT.md"), "Replaced later");
        GitServiceTestBuilder.RunFixtureGit(repo, "add", ".");
        GitServiceTestBuilder.RunFixtureGit(repo, "commit", "-qm", "later");

        BenchCheck Check(string file, string? contains = null) =>
            new BenchProbe("report", File: file, Contains: contains).CheckFile(git, repo, reviewed);
        Assert.True(Check("INCIDENT.md", "Restored progress").Passed);
        Assert.True(Check("INCIDENT.md").Passed);
        Assert.False(Check("INCIDENT.md", "Replaced later").Passed);
        Assert.False(Check("RUNBOOK.md").Passed);
        Assert.False(Check("SECURITY.md").Passed);
        Assert.False(Check("empty.md").Passed);
        Assert.True(Check("limit.md").Passed);
        Assert.False(Check("large.md").Passed);
    }

    [Fact]
    public void A_pending_limit_and_a_replayed_phase_write_do_not_advance_the_run()
    {
        var store = new BenchRunStore(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["TaskRepository"] = _root }).Build(), new AtomicJsonFileWriter());
        var id = Guid.NewGuid();
        var run = new BenchRun(id, new("kit", "main", "v1", new string('a', 64)), "commit", "static-web",
            new("pilot", "team", new Dictionary<string, BenchMemberSettings>()), 30, 1, $"bench-{id:N}",
            BenchRunStates.Running, _clock.GetUtcNow(), _clock.GetUtcNow(), Phases: BenchPhasePolicy.Create());
        store.Write(run);
        Assert.True(store.TryWritePhase(run));
        Assert.False(store.TryWritePhase(run));
        var current = store.Read(run.Id)!;
        store.Update(run.Id, value => value with { PendingLimit = BenchRunStates.BudgetReached });
        Assert.False(store.TryWritePhase(current with { State = BenchRunStates.Finished }));
        Assert.Equal(BenchRunStates.BudgetReached, store.Read(run.Id)!.PendingLimit);
    }

    private sealed class FakeHostedApp(BenchRunStore store, TimeProvider clock, bool green) : IBenchPhaseEffects
    {
        public bool HostUnavailable { get; set; }
        public int GateCalls { get; private set; }
        public List<string> Triggers { get; } = [];
        public List<string> Promotions { get; } = [];
        public List<string> StageChecks { get; } = [];
        public List<BenchCheck[]> FollowupFindings { get; } = [];
        public bool StageReady { get; set; } = true;
        public bool StageGreen { get; set; } = true;
        public bool InterruptStageChecks { get; set; }
        private readonly HashSet<string> _promotedDeployments = [];

        public Task<bool> TriggerAsync(BenchRun run, BenchPhase phase, VerifiedBenchKit kit, CancellationToken ct)
        {
            Triggers.Add($"{phase.Id}:{phase.Rounds}");
            if (phase.Id == "P2") Assert.Equal("Change request", kit.Files["change-request.md"]);
            if (phase.Id == "P3") Assert.Equal("Incident report", kit.Files["incident/report.txt"]);
            if (phase.Rounds > 0) FollowupFindings.Add(phase.Checks!.Where(check => !check.Passed).ToArray());
            return Task.FromResult(true);
        }

        public BenchDeployment Observe(BenchRun run, BenchPhase phase) => new($"{phase.Id}-{phase.Rounds}",
            $"release-{phase.Id}-{phase.Rounds}", $"commit-{phase.Id}-{phase.Rounds}",
            $"{run.ProjectName}-{phase.Version}.{run.BaseDomain}", clock.GetUtcNow());

        public async Task<BenchGateResult> GateAsync(BenchRun run, BenchPhase phase, VerifiedBenchKit kit, CancellationToken ct)
        {
            GateCalls++;
            if (HostUnavailable) throw new ReleaseCheckHostException(ReleaseCheckHostException.DockerUnavailable);
            var target = new FakeHttpTarget(phase.Hostname!, green);
            var runner = new NetworkHealthCheckProbe(target, new HealthCheckConnector(), clock);
            var checks = (await BenchProbe.RunAsync(runner, phase.Hostname!, BenchProbe.ForPhase(kit, phase.Id, stage: false), ct)).ToList();
            Assert.Equal(1, target.Calls);
            if (phase.Id == "P4") checks.Add(new("security-scan", green, "Fake scan"));
            if (phase.Id == "P5") checks.Add(new("load-test", green, "Fake load"));
            var screenshots = new[] { 1400, 390 }.Select(width => store.WriteScreenshot(run.Id, phase, width, [1, 2, 3])).ToArray();
            return new(checks, screenshots);
        }

        public Task<string?> PromoteAsync(BenchRun run, BenchPhase phase, CancellationToken ct)
        {
            Assert.True(BenchPhasePolicy.AllowsDeploy(run, phase.ReleaseId!, "stage", [$"{run.ProjectName}.{run.BaseDomain}"]));
            if (!StageReady) return Task.FromResult<string?>(null);
            var deploymentId = "stage-" + phase.DeploymentId;
            if (_promotedDeployments.Add(deploymentId)) Promotions.Add(phase.Id);
            return Task.FromResult<string?>(deploymentId);
        }

        public async Task<IReadOnlyList<BenchCheck>> CheckStageAsync(BenchRun run, BenchPhase phase, VerifiedBenchKit kit,
            string deploymentId, CancellationToken ct)
        {
            Assert.True(StageReady);
            Assert.Equal("stage-" + phase.DeploymentId, deploymentId);
            if (InterruptStageChecks) throw new OperationCanceledException();
            var probes = BenchProbe.ForPhase(kit, phase.Id, stage: true);
            if (probes.Count == 0) return [];
            StageChecks.Add($"{phase.Id}:{phase.Rounds}");
            if (HostUnavailable) throw new ReleaseCheckHostException(ReleaseCheckHostException.DockerUnavailable);
            var hostname = $"{run.ProjectName}.{run.BaseDomain}";
            var runner = new NetworkHealthCheckProbe(new FakeHttpTarget(hostname, StageGreen), new HealthCheckConnector(), clock);
            return await BenchProbe.RunAsync(runner, hostname, probes, ct);
        }

        public IReadOnlyList<BenchTokens> Usage(BenchRun run, BenchPhase phase, DateTimeOffset now) => [new("developer", 12, 4, 2, 0.01m)];
    }

    private sealed class FakeHttpTarget(string hostname, bool green) : HttpMessageHandler, IHttpClientFactory
    {
        public int Calls { get; private set; }
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            Assert.Equal($"https://{hostname}/", request.RequestUri!.AbsoluteUri);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(green ? "lesson" : "error") });
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
