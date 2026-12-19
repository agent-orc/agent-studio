using System.Text.Json.Nodes;
using AgentStudio.Deploy;
using AgentStudio.Projects;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

public sealed partial class DeployServiceTests
{
    private static readonly DeployActor ClassOwner = new("owner", true, "Owner");

    private DeployService WithClassPolicy(ProjectEnvironmentService environments, DeployStore store,
        out HostedVolumeBackupService backups, out LocalHostedVolumeBackupEngine engine)
    {
        engine = new(Path.Combine(_root, "volumes"), Path.Combine(_root, "backups"));
        backups = new(_configuration!, environments, engine, _clock,
            NullLogger<HostedVolumeBackupService>.Instance);
        var evidence = new DeployClassEvidence(new ReleaseArtifactRegistry(_configuration!), backups, environments);
        return new(environments, store, _git!, _scanner!, _clock, NullLogger<DeployService>.Instance, null,
            classEvidence: evidence);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public void K1_hold_survives_restart_and_release_starts_automatically_after_hold_is_removed()
    {
        var (_, environments, store) = Build();
        var deploy = WithClassPolicy(environments, store, out _, out _);
        Assert.Equal(DeployOutcomeKind.Forbidden,
            deploy.SaveDeploySettings("demo", new("K1", true), Operator).Kind);
        Assert.Equal(DeployOutcomeKind.Invalid,
            deploy.SaveDeploySettings("demo", new("K4", true), ClassOwner).Kind);
        Assert.Equal(DeployOutcomeKind.Ok, deploy.SaveDeploySettings("demo", new("K1", true), ClassOwner).Kind);
        File.Delete(Path.Combine(_repo, "docs", "deployments", "environments", "stage.json"));
        var release = CreateRelease(deploy, Artifact('a'), Commit("Production only"));
        Assert.Null(environments.Claim("stage-host"));
        Assert.Null(environments.Claim("prod-host"));
        Assert.Empty(deploy.Deployments("demo", "production")!);
        Assert.Contains(deploy.Actions("demo", release.Id, ClassOwner)!, item =>
            item.EnvironmentId == "production" && !item.Allowed && item.Reason!.Contains("hold"));

        deploy = WithClassPolicy(environments, new DeployStore(_configuration!), out _, out _);
        Assert.True(deploy.DeploySettings("demo")!.HoldAutomatic);
        Assert.Equal(DeployOutcomeKind.Ok, deploy.SaveDeploySettings("demo", new("K1", false), ClassOwner).Kind);
        deploy.SyncAfterHostCall("demo");
        var run = Assert.Single(deploy.Deployments("demo", "production")!);
        Assert.Equal("K1", run.DeployClass);
        Assert.True(run.AutomaticApproval);
        Assert.Null(run.ApprovedBy);
        Assert.NotNull(environments.Claim("prod-host"));
        Assert.Equal(2, deploy.Audit("demo")!.Count(item => item.Action == "deploy-settings-changed"));
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public void K3_direct_release_requests_approval_even_without_stage_and_red_verdict_refuses()
    {
        var (_, environments, store) = Build();
        var deploy = WithClassPolicy(environments, store, out _, out _);
        Assert.Equal(DeployOutcomeKind.Ok, deploy.SaveDeploySettings("demo", new("K3", false), ClassOwner).Kind);
        File.Delete(Path.Combine(_repo, "docs", "deployments", "environments", "stage.json"));
        var commit = Commit("Production only");
        var artifact = Artifact('a');
        WriteReleaseEvidence(artifact, commit);
        Assert.True(environments.RegisterGateArtifact("demo", artifact, commit));
        var red = new AgentStudio.TaskServer.Contracts.ReleaseSuiteVerdict("demo", commit, new string('c', 64),
            "red", _clock.GetUtcNow());
        Assert.Equal(DeployOutcomeKind.Conflict, deploy.CreateRelease("demo", artifact, commit, "release-gate",
            preDeliveryVerdict: red).Kind);
        Assert.Empty(store.ReadReleaseRecords("demo"));
        var release = deploy.CreateRelease("demo", artifact, commit, "release-gate").Value!;
        var waiting = Assert.Single(deploy.Deployments("demo", "production")!);
        Assert.Equal(DeploymentStates.AwaitingApproval, waiting.State);
        Assert.Equal("K3", waiting.DeployClass);
        Assert.Equal(release.CommitSha, waiting.ApprovalRequest!.CommitSha);
        Assert.Null(environments.Claim("prod-host"));
        Assert.Equal(DeployOutcomeKind.Ok, deploy.Approve("demo", waiting.Id, ClassOwner).Kind);
        Assert.NotNull(environments.Claim("prod-host"));
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Default_K2_refuses_until_same_commit_stage_and_backup_then_owner_alone_approves()
    {
        var (_, environments, store) = Build();
        var deploy = WithClassPolicy(environments, store, out var backups, out var engine);
        var path = Path.Combine(_repo, "docs", "deployments", "environments", "production.json");
        var production = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        production["data"] = JsonNode.Parse("""{"volumes":[{"name":"uploads","mountPath":"/app/uploads"}]}""");
        File.WriteAllText(path, production.ToJsonString());
        var commit = Commit("declare uploads");
        Card("DEMO-1", commit);
        var release = CreateRelease(deploy, Artifact('b'), commit);
        Assert.Equal("K2", deploy.DeploySettings("demo")!.DeployClass);

        var missingStage = deploy.RequestDeployment("demo", release.Id, new("production"), ClassOwner);
        Assert.Equal(DeployOutcomeKind.Conflict, missingStage.Kind);
        Assert.Contains("Stage", missingStage.Error);
        Report(deploy, environments, "stage-host", healthy: true);
        var missingBackup = deploy.RequestDeployment("demo", release.Id, new("production"), ClassOwner);
        Assert.Equal(DeployOutcomeKind.Conflict, missingBackup.Kind);
        Assert.Contains("backup", missingBackup.Error);
        Assert.Null(environments.Claim("prod-host"));

        var volume = engine.VolumePath(new("demo", "production", "uploads"));
        Directory.CreateDirectory(volume);
        File.WriteAllText(Path.Combine(volume, "data.txt"), "test data");
        var backup = await backups.BackupAsync("demo", "production", "uploads", ClassOwner.Id, CancellationToken.None);
        deploy.SyncAfterHostCall("demo");
        var waiting = Assert.Single(deploy.Deployments("demo", "production")!);
        Assert.Equal(DeploymentStates.AwaitingApproval, waiting.State);
        Assert.Equal("K2", waiting.DeployClass);
        Assert.Equal(commit, waiting.ApprovalRequest!.CommitSha);
        Assert.Contains("DEMO-1", waiting.ApprovalRequest.CardKeys);
        Assert.Equal(backup.Id, Assert.Single(waiting.ApprovalRequest.Evidence.BackupIds));
        Assert.False(string.IsNullOrEmpty(waiting.ApprovalRequest.Evidence.StageRunId));
        Assert.Equal(DeployOutcomeKind.Forbidden, deploy.Approve("demo", waiting.Id, new("maintainer", true, "Maintainer")).Kind);
        Assert.Null(environments.Claim("prod-host"));
        var approved = deploy.Approve("demo", waiting.Id, ClassOwner);
        Assert.Equal(DeployOutcomeKind.Ok, approved.Kind);
        Assert.Equal(ClassOwner.Id, approved.Value!.ApprovedBy);
        Assert.NotNull(approved.Value.ApprovedAtUtc);
        Assert.NotNull(environments.Claim("prod-host"));
    }
}
