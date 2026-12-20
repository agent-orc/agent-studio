using System.Text.Json.Nodes;
using AgentStudio.Deploy;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

public sealed partial class DeployServiceTests
{
    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task ReleaseChecksPersistBothResultsOnTheRunThatPublishedTheHostname()
    {
        var (deploy, environments, store) = Build();
        var path = Path.Combine(_repo, "docs", "deployments", "environments", "stage.json");
        var declaration = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        declaration["destination"] = "edge";
        declaration["address"] = "https://run-v1.omgai.dev";
        declaration["healthUrl"] = "https://run-v1.omgai.dev/health";
        declaration["domains"] = JsonNode.Parse("""["run-v1.omgai.dev"]""");
        declaration["edge"] = "cloudflare";
        declaration["healthPath"] = "/health";
        File.WriteAllText(path, declaration.ToJsonString());
        _settings!.SetRunTargetDomainSuffixes("demo", ["omgai.dev"]);
        var release = CreateRelease(deploy, Artifact('a'), Commit("edge-hosting"));
        var spec = Assert.Single(environments.DesiredState("stage-host").Environments);
        Assert.True(environments.Report("demo", spec.JobId!, new(spec.LeaseToken!, true, "health-ok",
            DeployedHostnames: spec.Domains)));
        var run = deploy.Deployments("demo", "stage")!.Single(item => item.ReleaseId == release.Id);
        Assert.Equal(["run-v1.omgai.dev"], run.DeployedHostnames);
        _configuration!["ReleaseChecks:BaseDomain"] = "omgai.dev";
        _configuration["ReleaseChecks:StudioHostname"] = "robert.omgai.dev";
        var runner = new StubReleaseCheckRunner();
        var service = new ReleaseCheckService(deploy, runner, _configuration!, _clock, NullLogger<ReleaseCheckService>.Instance);
        Assert.Equal(DeployOutcomeKind.Forbidden, (await service.RunAsync("demo", run.Id, "load-test",
            new("foreign.omgai.dev"), default)).Kind);
        Assert.Equal(DeployOutcomeKind.Invalid, (await service.RunAsync("demo", run.Id, "load-test",
            new("run-v1.omgai.dev", DurationSeconds: 181), default)).Kind);
        Assert.Equal(0, runner.Calls);
        var load = await service.RunAsync("demo", run.Id, "load-test", new("run-v1.omgai.dev", 2, 5, 15), default);
        Assert.Equal("passed", load.Value!.Outcome);
        var scan = await service.RunAsync("demo", run.Id, "security-scan", new("run-v1.omgai.dev"), default);
        Assert.Equal("failed", scan.Value!.Outcome);
        Assert.Equal(3, runner.Calls);
        var saved = Reopen().DeploymentById("demo", run.Id)!;
        Assert.Equal(2, saved.ReleaseChecks.Count);
        Assert.Equal(new LoadTestLimits(2, 5, 15), saved.ReleaseChecks[0].Load!.Limits);
        Assert.Equal(250, saved.ReleaseChecks[0].Load!.P95Milliseconds);
        Assert.Equal(1, saved.ReleaseChecks[1].Security!.High);
        Assert.True(saved.ReleaseChecks[1].Security!.SiblingProbe!.SessionPreserved);
        Assert.Equal(2, store.ReadDeployments("demo").Single(item => item.Id == run.Id).ReleaseChecks.Count);

        _configuration["ReleaseChecks:SshHost"] = "checks.example";
        var checkRunner = new GateReleaseCheckRunner(_configuration, (_, args, _, _, _, output) =>
        {
            Assert.Equal("checks.example", args[^2]);
            output?.Invoke("sensitive remote diagnostic");
            return Task.FromResult(args[^1].Contains("docker info", StringComparison.Ordinal) ? 71 : 0);
        });
        var unavailable = await new ReleaseCheckService(deploy, checkRunner, _configuration, _clock,
            NullLogger<ReleaseCheckService>.Instance).RunAsync("demo", run.Id, "load-test", new("run-v1.omgai.dev"), default);
        Assert.Equal("failed", unavailable.Value!.Outcome);
        Assert.Equal(ReleaseCheckHostException.DockerUnavailable, unavailable.Value.Error);
        Assert.Equal(ReleaseCheckHostException.DockerUnavailable,
            Reopen().DeploymentById("demo", run.Id)!.ReleaseChecks.Single(item => item.Kind == "load-test").Error);

        runner.OnLoad = () => Assert.NotNull(environments.QueueDeployment("demo",
            environments.Declarations("demo")!.Single(item => item.Id == "stage"), Artifact('b'), "operator", rollback: false));
        var stale = await service.RunAsync("demo", run.Id, "load-test", new("run-v1.omgai.dev", 2, 5, 15), default);
        Assert.Equal("failed", stale.Value!.Outcome);
        Assert.Contains("ownership", stale.Value.Error);
        Assert.Equal(DeployOutcomeKind.Conflict, (await service.RunAsync("demo", run.Id, "load-test",
            new("run-v1.omgai.dev"), default)).Kind);
    }

    private sealed class StubReleaseCheckRunner : IReleaseCheckRunner
    {
        public int Calls { get; private set; }
        public Action? OnLoad { get; set; }
        public Task<string> LoadAsync(string hostname, LoadTestLimits limits, CancellationToken ct)
        {
            Calls++;
            Assert.Equal("run-v1.omgai.dev", hostname);
            Assert.Equal(new LoadTestLimits(2, 5, 15), limits);
            OnLoad?.Invoke();
            return Task.FromResult("""{"p95Milliseconds":250,"errorRate":0.002,"requests":50,"droppedIterations":0}""");
        }
        public Task<string> ScanAsync(string hostname, CancellationToken ct)
        {
            Calls++;
            Assert.Equal("run-v1.omgai.dev", hostname);
            return Task.FromResult("""{"site":[{"@host":"run-v1.omgai.dev","alerts":[{"riskcode":"3","name":"High finding"}]}]}""");
        }
        public Task<SiblingProbeEvidence> ProbeAsync(string hostname, string studioHost, string domain, CancellationToken ct)
        {
            Calls++;
            Assert.Equal(("run-v1.omgai.dev", "robert.omgai.dev", "omgai.dev"), (hostname, studioHost, domain));
            return Task.FromResult(new SiblingProbeEvidence(true, true, true));
        }
    }
}
