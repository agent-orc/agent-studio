using System.Text.Json.Nodes;
using AgentStudio.Deploy;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

public sealed partial class DeployServiceTests
{
    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Release_checks_require_the_deployed_hostname_and_persist_both_results()
    {
        var (deploy, environments, store) = Build();
        var stage = Path.Combine(_repo, "docs", "deployments", "environments", "stage.json");
        var declaration = JsonNode.Parse(File.ReadAllText(stage))!.AsObject();
        declaration["destination"] = "edge";
        declaration["domains"] = new JsonArray("stage.example.com", "foreign.example.org");
        File.WriteAllText(stage, declaration.ToJsonString());
        _settings!.SetRunTargetDomainSuffixes("demo", ["example.com"]);
        CreateRelease(deploy, Artifact('a'), Commit("edge deployment"));
        var spec = Assert.Single(environments.DesiredState("stage-host").Environments);
        Assert.Equal(["stage.example.com"], spec.Domains);
        Assert.True(environments.Report("demo", spec.JobId!, new(spec.LeaseToken!, true, "health-ok",
            DeployedHostnames: ["stage.example.com", "foreign.example.org", "other.example.com"])));
        deploy.SyncAfterHostCall("demo");
        var run = Assert.Single(deploy.Deployments("demo", "stage")!);
        Assert.Equal(["stage.example.com"], run.DeployedHostnames);
        var gate = new ScriptedReleaseCheckGate();
        var checks = new ReleaseCheckService(deploy, gate, _clock, NullLogger<ReleaseCheckService>.Instance);
        var foreign = await checks.RunAsync("demo", run.Id, "load-test", new("other.example.com"), default);
        Assert.Equal(DeployOutcomeKind.Forbidden, foreign.Kind);
        var refused = await checks.RunAsync("demo", run.Id, "security-scan", new("foreign.example.org"), default);
        Assert.Equal(DeployOutcomeKind.Forbidden, refused.Kind);
        var excessive = await checks.RunAsync("demo", run.Id, "load-test", new("stage.example.com", 26), default);
        Assert.Equal(DeployOutcomeKind.Invalid, excessive.Kind);
        Assert.Empty(gate.Calls);

        var load = await checks.RunAsync("demo", run.Id, "load-test", new("STAGE.EXAMPLE.COM", 4, 8, 15), default);
        Assert.Equal(DeployOutcomeKind.Ok, load.Kind);
        Assert.Equal("passed", load.Value!.Status);
        Assert.Equal(new LoadTestLimits(4, 8, 15), load.Value.LoadTest!.Limits);
        var scan = await checks.RunAsync("demo", run.Id, "security-scan", new("stage.example.com"), default);
        Assert.Equal(DeployOutcomeKind.Ok, scan.Kind);
        Assert.Equal("failed", scan.Value!.Status);
        Assert.Equal(1, scan.Value.SecurityScan!.High);
        Assert.Equal(2, gate.Calls.Count);
        Assert.All(gate.Calls, call => Assert.Equal("stage.example.com", call.Hostname));

        // Read from disk and through the same deployment details contract used by the drawer.
        var recorded = Assert.Single(store.ReadDeployments("demo"), item => item.Id == run.Id);
        Assert.Equal(2, recorded.ReleaseChecks.Count);
        var details = deploy.DeploymentById("demo", run.Id)!;
        Assert.Equal(2, details.ReleaseChecks.Count);
        Assert.Contains(details.ReleaseChecks, item => item.LoadTest?.P95Milliseconds == 320);
        Assert.Contains(details.ReleaseChecks, item => item.SecurityScan?.Findings.Single().Name == "High alert");
        Assert.All(details.ReleaseChecks, item => Assert.Contains("@sha256:", item.Image));

        gate.InvalidOutput = true;
        var error = await checks.RunAsync("demo", run.Id, "load-test", new("stage.example.com"), default);
        Assert.Equal(DeployOutcomeKind.Ok, error.Kind);
        Assert.Equal("error", error.Value!.Status);
        Assert.NotNull(error.Value.Error);
        var retried = deploy.DeploymentById("demo", run.Id)!;
        Assert.Equal(2, retried.ReleaseChecks.Count);
        Assert.Contains(retried.ReleaseChecks, item => item.Kind == "load-test" && item.Status == "error");
        Assert.Contains(retried.ReleaseChecks, item => item.Kind == "security-scan" && item.Status == "failed");
        Assert.Equal(new LoadTestLimits(25, 50, 180), gate.Calls.Last().Limits);
    }

    private sealed class ScriptedReleaseCheckGate : IReleaseCheckGate
    {
        public List<(string Kind, string Hostname, LoadTestLimits Limits)> Calls { get; } = [];
        public bool InvalidOutput { get; set; }

        public Task<string> RunAsync(string kind, string hostname, LoadTestLimits limits, CancellationToken ct)
        {
            Calls.Add((kind, hostname, limits));
            if (InvalidOutput) return Task.FromResult("{}");
            return Task.FromResult(kind == "load-test"
                ? """{"p95":320,"errorRate":0.002,"requests":120,"droppedIterations":0}"""
                : """{"alerts":[{"risk":"High","name":"High alert"}]}""");
        }
    }
}
