using System.Text.Json.Nodes;
using AgentStudio.Benchmarks;
using AgentStudio.Deploy;
using AgentStudio.Infrastructure.Persistence;
using AgentStudio.Projects;
using Xunit;

namespace AgentStudio.Tests;

public sealed partial class DeployServiceTests
{
    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Benchmark_release_queues_version_before_stage_and_promotes_only_green_release()
    {
        var id = Guid.NewGuid();
        var project = $"bench-{id:N}";
        var (deploy, environments, _) = Build(projectName: project, benchmark: true);
        var directory = Path.Combine(_repo, "docs", "deployments", "environments");
        var stagePath = Path.Combine(directory, "stage.json");
        var stage = JsonNode.Parse(File.ReadAllText(stagePath))!.AsObject();
        var stageHost = $"{project}.omgai.dev";
        var versionHost = $"{project}-v1.omgai.dev";
        stage["destination"] = "edge";
        stage["address"] = "https://" + stageHost;
        stage["healthUrl"] = "https://" + stageHost + "/health";
        stage["domains"] = new JsonArray(JsonValue.Create(stageHost));
        stage["edge"] = "cloudflare";
        stage["healthPath"] = "/health";
        File.WriteAllText(stagePath, stage.ToJsonString());
        var version = stage.DeepClone().AsObject();
        version["id"] = "version-1";
        version["name"] = "Version 1";
        version["kind"] = "other";
        version["order"] = 10;
        version["address"] = "https://" + versionHost;
        version["healthUrl"] = "https://" + versionHost + "/health";
        version["domains"] = new JsonArray(JsonValue.Create(versionHost));
        File.WriteAllText(Path.Combine(directory, "version-1.json"), version.ToJsonString());
        _settings!.SetRunTargetDomainSuffixes(project, [stageHost, versionHost]);

        var store = new BenchRunStore(_configuration!, new AtomicJsonFileWriter());
        var phases = BenchPhasePolicy.Create().ToArray();
        phases[0] = phases[0] with { State = "running", Triggered = true };
        var run = new BenchRun(id, new("kit", "main", "v1", new string('a', 64)), "commit", "static-web",
            new("pilot", "team", new Dictionary<string, BenchMemberSettings>()), 30_000_000, 6, project,
            BenchRunStates.Running, _clock.GetUtcNow(), _clock.GetUtcNow(), Phases: phases, BaseDomain: "omgai.dev");
        store.Write(run);
        var commit = Commit("benchmark environments");
        var artifact = Artifact('a');
        WriteReleaseEvidence(artifact, commit, project);
        Assert.True(environments.RegisterGateArtifact(project, artifact, commit));
        var result = deploy.CreateRelease(project, artifact, commit, "release-gate");
        Assert.True(result.Kind == DeployOutcomeKind.Ok, result.Error);
        var release = result.Value!;
        Assert.Equal("version-1", Assert.Single(deploy.Deployments(project, null)!).EnvironmentId);
        Assert.Equal(DeployOutcomeKind.Conflict, deploy.RequestDeployment(project, release.Id, new("stage"), Owner).Kind);
        Assert.Equal(DeployOutcomeKind.Conflict, deploy.RequestDeployment(project.ToUpperInvariant(), release.Id, new("stage"), Owner).Kind);

        var spec = Assert.Single(environments.DesiredState("stage-host").Environments.Where(item => item.JobId is not null));
        Assert.Equal([versionHost], spec.Domains);
        Assert.True(environments.Report(project, spec.JobId!, new(spec.LeaseToken!, true, "health-ok", DeployedHostnames: spec.Domains)));
        deploy.SyncAfterHostCall(project);
        Assert.Empty(deploy.Deployments(project, "stage")!);
        phases[0] = phases[0] with { State = "promoting", ReleaseId = release.Id, Commit = commit,
            DeploymentId = Assert.Single(deploy.Deployments(project, "version-1")!).Id, Hostname = versionHost,
            GateStartedAt = _clock.GetUtcNow() };
        store.Write(run with { Phases = phases });
        var probe = new ScriptedProbe(new HealthSample(_clock.GetUtcNow(), true, 10, 200, null));
        var effects = new BenchPhaseEffects(null!, null!, null!, deploy, environments, null!, null!, probe,
            store, null!, null!, null!, null!, _git!);
        var phase = phases[0];
        Assert.Null(await effects.PromoteAsync(run, phase, default));
        var promoted = Assert.Single(environments.DesiredState("stage-host").Environments.Where(item => item.JobId is not null));
        Assert.Equal([stageHost], promoted.Domains);
        Assert.Null(await effects.PromoteAsync(run, phase, default));
        Assert.Empty(probe.Probed);
        Assert.True(environments.Report(project, promoted.JobId!, new(promoted.LeaseToken!, true, "health-ok", DeployedHostnames: promoted.Domains)));
        deploy.SyncAfterHostCall(project);
        var deployment = Assert.Single(deploy.Deployments(project, "stage")!);
        Assert.Equal(DeploymentStates.Succeeded, deployment.State);
        Assert.Equal(DeploymentStates.Succeeded, Assert.Single(deploy.Deployments(project, "version-1")!).State);
        Assert.Equal(deployment.Id, await effects.PromoteAsync(run, phase, default));
        var kit = new VerifiedBenchKit("commit", "checksum", new Dictionary<string, string>
        {
            ["checks/probes.json"] = """
                [{"id":"home","path":"/"}, {"id":"progress","path":"/health","target":"stage","contains":"lesson"}]
                """,
        });
        var wrongOwner = Assert.Single(await effects.CheckStageAsync(run, phase, kit, phase.DeploymentId!, default));
        Assert.Equal("deployment-ownership", wrongOwner.Id);
        Assert.False(wrongOwner.Passed);
        Assert.Empty(probe.Probed);
        var resultCheck = Assert.Single(await effects.CheckStageAsync(run, phase, kit, deployment.Id, default));
        Assert.Equal("progress", resultCheck.Id);
        Assert.True(resultCheck.Passed);
        Assert.Equal($"https://{stageHost}/health", Assert.Single(probe.Probed).Url);
    }
}
