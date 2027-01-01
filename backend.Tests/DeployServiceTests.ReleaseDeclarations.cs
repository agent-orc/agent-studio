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
    public void ChangedDeclarationAfterReleaseCreation_DoesNotChangeWhatTheReleaseDeploys()
    {
        var (deploy, environments, _) = Build();
        var r1 = CreateRelease(deploy, Artifact('a'), Head());
        // The working tree changes production after the release: a new host
        // and port, first uncommitted, then committed.
        WriteProduction(host: "new-host", destination: "9090");
        Report(deploy, environments, "stage-host", healthy: true);
        var r2 = CreateRelease(deploy, Artifact('b'), Commit("moved-production"));
        Assert.NotEqual(r1.ProcessVersion, r2.ProcessVersion);

        // r1 deploys its own declaration (port 8082) on the host production
        // declares now; the retired host never gets the job.
        var approval = deploy.Approve("demo",
            deploy.Deployments("demo", "production")!.Single(item => item.ReleaseId == r1.Id).Id, Owner);
        Assert.Equal(DeployOutcomeKind.Ok, approval.Kind);
        Assert.Null(environments.Claim("prod-host"));
        var old = environments.Claim("new-host")!;
        Assert.Equal((Artifact('a'), "8082"), (old.Artifact, old.Destination));
        Assert.Contains(deploy.Log("demo", approval.Value!.Id, null)!.Lines, line => line.Message
            == $"Release {r1.Version} declared deploy host prod-host; the environment now declares deploy host new-host, "
            + "so the run goes there with the release's declaration.");
        Assert.True(environments.Report("demo", old.Id, new(old.LeaseToken!, true, "health-ok")));
        deploy.SyncAfterHostCall("demo");

        // The newer release deploys its own snapshot.
        Report(deploy, environments, "stage-host", healthy: true);
        Assert.Equal(DeployOutcomeKind.Ok, deploy.Approve("demo", deploy.Deployments("demo", "production")!
            .Single(item => item.ReleaseId == r2.Id && item.State == DeploymentStates.AwaitingApproval).Id, Owner).Kind);
        var moved = environments.Claim("new-host")!;
        Assert.Equal((Artifact('b'), "9090"), (moved.Artifact, moved.Destination));
        Assert.True(environments.Report("demo", moved.Id, new(moved.LeaseToken!, true, "health-ok")));
        deploy.SyncAfterHostCall("demo");

        // A rollback repeats r1's snapshot, not the current declaration, on
        // the current host.
        Assert.Equal(DeployOutcomeKind.Ok, deploy.Rollback("demo", "production", approve: true, Owner).Kind);
        Assert.Null(environments.Claim("prod-host"));
        var rollback = environments.Claim("new-host")!;
        Assert.Equal((Artifact('a'), "8082", true), (rollback.Artifact, rollback.Destination, rollback.IsRollback));
    }

    [Fact]
    public void ReleasesInReverseCommitOrder_NeverMoveStagingOrProductionBack()
    {
        var (deploy, environments, store) = Build();
        var a = Head();
        var middle = Commit("middle");
        var b = Commit("second");
        var rA = CreateRelease(deploy, Artifact('a'), a);
        Report(deploy, environments, "stage-host", healthy: true);
        var rB = CreateRelease(deploy, Artifact('b'), b);
        Report(deploy, environments, "stage-host", healthy: true);

        // The gate run of an ancestor commit finishes after the run of b.
        WriteReleaseEvidence(Artifact('d'), middle);
        Assert.True(environments.RegisterGateArtifact("demo", Artifact('d'), middle));
        var late = deploy.CreateRelease("demo", Artifact('d'), middle, "release-gate");
        Assert.Equal(DeployOutcomeKind.Conflict, late.Kind);
        Assert.Contains("ancestor", late.Error);
        Assert.Equal(DeployRefusalReasons.Superseded, late.Reason);
        Assert.Equal([rA.Id, rB.Id], store.ReadReleases("demo").Select(item => item.Id));

        // Production takes the newest release, which closes the older
        // release's promotion.
        var waiting = deploy.Deployments("demo", "production")!.ToDictionary(item => item.ReleaseId, item => item.Id);
        Assert.Equal(DeployOutcomeKind.Ok, deploy.Approve("demo", waiting[rB.Id], Owner).Kind);
        Report(deploy, environments, "prod-host", healthy: true);
        Assert.Contains(environments.Read("demo")!.Promotions, item => item.Artifact == Artifact('a') && item.Status == "rejected");

        // Re-posting the older release after that does not queue Staging backwards.
        var repost = deploy.CreateRelease("demo", Artifact('a'), a, "release-gate");
        Assert.Equal(DeployOutcomeKind.Conflict, repost.Kind);
        Assert.Contains("Staging runs only the newest release", repost.Error);
        Assert.Equal(DeployRefusalReasons.Superseded, repost.Reason);
        Assert.Null(environments.Claim("stage-host"));
        Assert.Equal(2, deploy.Deployments("demo", "stage")!.Count);

        // Neither does anything else move production back to the older release.
        Assert.Equal(DeployOutcomeKind.Conflict, deploy.Approve("demo", waiting[rA.Id], Owner).Kind);
        Assert.Equal(DeployOutcomeKind.Conflict,
            deploy.RequestDeployment("demo", rA.Id, new("production", Approve: true), Owner).Kind);
        Assert.Equal(DeployOutcomeKind.Conflict, deploy.CreateRelease("demo", Artifact('d'), middle, "release-gate").Kind);
        Assert.Null(environments.Claim("stage-host"));
        Assert.Null(environments.Claim("prod-host"));
        Assert.All(deploy.Status("demo")!, status => Assert.Equal(rB.Id, status.CurrentRelease?.Id));

        // A rebuild of the newest commit is still a release.
        Assert.Equal(b, CreateRelease(deploy, Artifact('c'), b).CommitSha);
    }

    /// <summary>
    /// Two deploy requests for the same application: the release-gate script
    /// (or any caller) may repeat the exact same create-release call, such as
    /// after an HTTP retry. The repeat must not open a second Staging run for
    /// the same artifact; <see cref="ProjectEnvironmentService.QueueReleaseJob"/>
    /// refuses while its own promotion is still open.
    /// </summary>
    [Fact]
    public void RepeatingTheSameCreateReleaseCall_NeverQueuesStagingTwice()
    {
        var (deploy, environments, store) = Build();
        var commit = Head();
        var artifact = Artifact('a');
        WriteReleaseEvidence(artifact, commit);
        Assert.True(environments.RegisterGateArtifact("demo", artifact, commit));

        var first = deploy.CreateRelease("demo", artifact, commit, "release-gate");
        Assert.Equal(DeployOutcomeKind.Ok, first.Kind);
        var repeat = deploy.CreateRelease("demo", artifact, commit, "release-gate");

        Assert.Equal(first.Value!.Id, store.ReadReleases("demo").Single().Id);
        Assert.Single(deploy.Deployments("demo", "stage")!);
        Assert.NotEqual(DeployOutcomeKind.Ok, repeat.Kind);
    }

    /// <summary>
    /// Two deploy requests for the same application: a second request for a
    /// release that is already queued, running or awaiting approval in an
    /// environment is refused rather than starting a second run alongside it.
    /// </summary>
    [Fact]
    public void ASecondDeployRequestForTheSameReleaseAndEnvironment_IsRefusedWhileTheFirstIsStillActive()
    {
        var (deploy, environments, _) = Build();
        var release = CreateRelease(deploy, Artifact('a'), Head());
        Assert.Single(deploy.Deployments("demo", "stage")!);

        var second = deploy.RequestDeployment("demo", release.Id, new("stage"), Operator);

        Assert.Equal(DeployOutcomeKind.Conflict, second.Kind);
        Assert.Contains("already queued, running or awaiting approval", second.Error);
        Assert.Single(deploy.Deployments("demo", "stage")!);
    }

    [Fact]
    public void RollbackRoute_OnTheFirstRelease_RefusesUnverifiedArtifactFromBeforeReleases()
    {
        var (deploy, environments, _) = Build();
        var a = Head();
        // Production runs an artifact from before releases existed (AGT-3176 only).
        WriteReleaseEvidence(Artifact('a'), a);
        Assert.True(environments.RegisterGateArtifact("demo", Artifact('a'), a));
        Assert.True(environments.QueueRelease("demo", Artifact('a'), a));
        Report(deploy, environments, "stage-host", healthy: true);
        Assert.Equal(DeployOutcomeKind.Ok, deploy.DecidePromotion("demo", Artifact('a'), true, Owner).Kind);
        Report(deploy, environments, "prod-host", healthy: true);
        var r1 = CreateRelease(deploy, Artifact('b'), Commit("second"));
        DeployThroughProduction(deploy, environments, r1, Owner);
        Assert.Equal(DeployOutcomeKind.Conflict, deploy.Rollback("demo", "production", approve: true, Owner).Kind);

        // Production moved hosts meanwhile; the history rollback goes to the new one.
        WriteProduction(host: "new-host", destination: "8082");
        Assert.Equal(DeployOutcomeKind.Ok, deploy.RollbackEnvironment("demo", "production", Owner).Kind);
        var busy = deploy.RollbackEnvironment("demo", "production", Owner);
        Assert.Equal(DeployOutcomeKind.Conflict, busy.Kind);
        Assert.Contains("Wait until", busy.Error);
        Assert.Null(environments.Claim("prod-host"));
        Assert.Null(environments.Claim("new-host", requireVerifiedRelease: true));
        var refused = environments.Read("demo")!.Jobs.Last(item => item.IsRollback);
        Assert.Equal((Artifact('a'), "failed", "artifact-unverified"),
            (refused.Artifact, refused.Status, refused.Evidence));
        Assert.Null(refused.LeaseToken);
    }

    [Fact]
    public void RollbackRoute_AfterALifecycleRollbackToTheOldestRelease_IsAConflict_AndQueuesNothing()
    {
        var (deploy, environments, _) = Build();
        var r1 = CreateRelease(deploy, Artifact('a'), Head());
        DeployThroughProduction(deploy, environments, r1, Owner);
        var r2 = CreateRelease(deploy, Artifact('b'), Commit("second"));
        DeployThroughProduction(deploy, environments, r2, Owner);
        var rollback = deploy.Rollback("demo", "production", approve: true, Owner);
        Assert.Equal((r1.Id, DeploymentStates.Queued), (rollback.Value!.ReleaseId, rollback.Value.State));
        Report(deploy, environments, "prod-host", healthy: true);
        var runs = deploy.Deployments("demo", "production")!.Count;

        // The artifact history would pick r2's artifact, the release just left.
        var refused = deploy.RollbackEnvironment("demo", "production", Owner);
        Assert.Equal(DeployOutcomeKind.Conflict, refused.Kind);
        Assert.Contains("no previous release to roll back to", refused.Error);
        Assert.Null(environments.Claim("prod-host"));
        Assert.Equal(runs, deploy.Deployments("demo", "production")!.Count);
        var production = deploy.Status("demo")!.Single(item => item.Environment.Id == "production");
        Assert.Equal((r1.Id, r2.Id), (production.CurrentRelease?.Id, production.NewerRelease?.Id));
    }

    [Fact]
    public void Release_WhenGitCannotCompareItWithTheNewestRelease_IsRefused()
    {
        var (deploy, environments, store) = Build();
        var b = Commit("second");
        var r1 = CreateRelease(deploy, Artifact('a'), b);
        Report(deploy, environments, "stage-host", healthy: true);
        // An unrelated commit becomes the integration tip; the newest release's
        // commit object is then lost, so merge-base fails instead of answering.
        Git("checkout", "--orphan", "rewritten");
        var c = Commit("unrelated");
        Git("branch", "-f", "develop", c);
        DeleteLooseObject(b);

        WriteReleaseEvidence(Artifact('c'), c);
        Assert.True(environments.RegisterGateArtifact("demo", Artifact('c'), c));
        var refused = deploy.CreateRelease("demo", Artifact('c'), c, "release-gate");
        Assert.Equal(DeployOutcomeKind.Conflict, refused.Kind);
        Assert.Contains("Git could not compare", refused.Error);
        // Not superseded: the release driver must stop on this refusal.
        Assert.Null(refused.Reason);
        Assert.Equal([r1.Id], store.ReadReleases("demo").Select(item => item.Id));
        Assert.Null(environments.Claim("stage-host"));
    }

    [Theory]
    [InlineData("""{"name":"Production","kind":"production"}""")]
    [InlineData("""{"id":"production","name":"Production","kind":"production","targetHostId":"prod-host","template":"container","destination":"8082","healthUrl":"https://example/health","secretRefs":"DATABASE_URL"}""")]
    [InlineData("""{"id":"production","name":"Production","kind":"production","targetHostId":"prod-host","template":"container","destination":"8082","healthUrl":"https://example/health","approval":7}""")]
    public void Release_WithAMalformedCommittedDeclaration_IsInvalid(string production)
    {
        var (deploy, environments, store) = Build();
        File.WriteAllText(Path.Combine(_repo, "docs", "deployments", "environments", "production.json"), production);
        var malformed = Commit("malformed");
        // The working tree has moved on; only the committed snapshot is malformed.
        WriteProduction(host: "prod-host", destination: "8082");

        WriteReleaseEvidence(Artifact('a'), malformed);
        Assert.True(environments.RegisterGateArtifact("demo", Artifact('a'), malformed));
        var refused = deploy.CreateRelease("demo", Artifact('a'), malformed, "release-gate");
        Assert.Equal(DeployOutcomeKind.Invalid, refused.Kind);
        Assert.Contains("are invalid", refused.Error);
        Assert.Empty(store.ReadReleases("demo"));
    }

    [Fact]
    public void Release_WithAnUnreadableDeclaration_IsRefused_AndNoPartialSnapshotIsStored()
    {
        var (deploy, environments, store) = Build();
        // A file name git would quote without -z still reads.
        Git("mv", "docs/deployments/environments/production.json", "docs/deployments/environments/produktion-ä.json");
        var renamed = Commit("renamed");
        var r1 = CreateRelease(deploy, Artifact('a'), renamed);
        Assert.Equal(["stage", "production"], store.ReadReleaseRecords("demo").Single().Environments.Select(item => item.Id));
        Report(deploy, environments, "stage-host", healthy: true);

        File.WriteAllText(Path.Combine(_repo, "docs", "deployments", "environments", "other.json"), JsonSerializer.Serialize(new
        {
            id = "preview", name = "Preview", kind = "other", targetHostId = "preview-host", address = "https://preview",
            template = "container", destination = "8083", approval = "person",
        }));
        var broken = Commit("other-environment");
        DeleteLooseObject(Git("rev-parse", $"{broken}:docs/deployments/environments/other.json").Trim());

        WriteReleaseEvidence(Artifact('b'), broken);
        Assert.True(environments.RegisterGateArtifact("demo", Artifact('b'), broken));
        var refused = deploy.CreateRelease("demo", Artifact('b'), broken, "release-gate");
        Assert.Equal(DeployOutcomeKind.Conflict, refused.Kind);
        Assert.Contains("could not be read completely", refused.Error);
        Assert.Equal([r1.Id], store.ReadReleases("demo").Select(item => item.Id));
        Assert.Null(environments.Claim("stage-host"));
    }

    [Fact]
    public void Approve_AfterTheDeclarationWasRemoved_IsAConflict()
    {
        var (deploy, environments, _) = Build();
        CreateRelease(deploy, Artifact('a'), Head());
        Report(deploy, environments, "stage-host", healthy: true);
        var waiting = Assert.Single(deploy.Deployments("demo", "production")!);
        File.Delete(Path.Combine(_repo, "docs", "deployments", "environments", "production.json"));

        var refused = deploy.Approve("demo", waiting.Id, Owner);
        Assert.Equal(DeployOutcomeKind.Conflict, refused.Kind);
        Assert.Contains("no longer declared", refused.Error);
        Assert.Null(environments.Claim("prod-host"));
    }

    [Fact]
    public void Matrix_ListsProjectsWithTheirEnvironments()
    {
        var (deploy, environments, _) = Build();
        var release = CreateRelease(deploy, Artifact('a'), Head());
        Report(deploy, environments, "stage-host", healthy: true);

        var matrix = deploy.Matrix();
        Assert.Equal([EnvironmentKinds.Staging, EnvironmentKinds.Production], matrix.EnvironmentKinds);
        var row = Assert.Single(matrix.Projects);
        Assert.Equal("demo", row.ProjectId);
        Assert.Equal([release.Id, null], row.Statuses.Select(item => item.CurrentRelease?.Id));
        Assert.Equal(DeploymentStates.AwaitingApproval, row.Statuses[1].CurrentDeployment?.State);
        Assert.Equal(release.Id, row.Statuses[1].NewerRelease?.Id);
    }

    [Theory]
    [InlineData("""{"id":"production","name":"Production","kind":"production","targetHostId":"prod-host","address":"https://example","template":"container","destination":"8082","healthUrl":"https://example/health","secretRefs":"DATABASE_URL"}""")]
    [InlineData("""{"id":"production","name":"Production","kind":"production","targetHostId":"prod-host","address":"https://example","template":"container","destination":"8082","healthUrl":"https://example/health","containerPort":"8080"}""")]
    [InlineData("""{"id":"production","name":"Production","kind":"production","targetHostId":"prod-host","address":"https://example","template":"container","destination":"8082","healthUrl":"https://example/health","healthChecks":[{"id":7}]}""")]
    [InlineData("""["production"]""")]
    public void Matrix_WithAMalformedDeclaration_ReportsTheProjectInsteadOfFailing(string production)
    {
        var (deploy, _, _) = Build();
        File.WriteAllText(Path.Combine(_repo, "docs", "deployments", "environments", "production.json"), production);

        var row = Assert.Single(deploy.Matrix().Projects);
        Assert.Equal("demo", row.ProjectId);
        Assert.Empty(row.Statuses);
        Assert.Contains("production.json", row.Error);
    }

    [Fact]
    public void VariablesVersion_FollowsTheProjectYmlVariablesAtTheReleaseCommit()
    {
        var (deploy, environments, _) = Build();
        var r1 = CreateRelease(deploy, Artifact('a'), Head());
        Report(deploy, environments, "stage-host", healthy: true);
        WriteProjectYml("  - name: LOG_LEVEL\n    value: info\n");
        var r2 = CreateRelease(deploy, Artifact('b'), Commit("variables"));
        Report(deploy, environments, "stage-host", healthy: true);
        var r3 = CreateRelease(deploy, Artifact('c'), Commit("unrelated"));
        Report(deploy, environments, "stage-host", healthy: true);
        WriteProjectYml("  - name: LOG_LEVEL\n    value: debug\n");
        var r4 = CreateRelease(deploy, Artifact('d'), Commit("debug"));

        Assert.NotEqual(r1.VariablesVersion, r2.VariablesVersion);
        Assert.Equal(r2.VariablesVersion, r3.VariablesVersion);
        Assert.NotEqual(r2.VariablesVersion, r4.VariablesVersion);
    }

    [Fact]
    public void Hosted_data_binding_survives_release_job_reload()
    {
        var (deploy, environments, _) = Build();
        WriteTenantTargets();
        var path = Path.Combine(_repo, "docs", "deployments", "environments", "stage.json");
        var declaration = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        declaration["data"] = JsonSerializer.SerializeToNode(new
        {
            database = new { secretRef = "secret://demo/stage/DATABASE_URL", environmentVariable = "DATABASE_URL" },
            volumes = new[] { new { name = "uploads", mountPath = "/app/uploads" } },
        });
        File.WriteAllText(path, declaration.ToJsonString());
        var release = CreateRelease(deploy, Artifact('a'), Commit("hosted-data-tenant"));
        var stage = environments.Claim("stage-host", requireVerifiedRelease: true);
        Assert.NotNull(stage);
        Assert.Equal(release.Id, stage.ReleaseId);
        Assert.Contains("DATABASE_URL", stage.SecretRefs);
        Assert.Equal("uploads", Assert.Single(stage.Data.Volumes).Name);
    }

    [Fact]
    public void Release_creation_uses_committed_channel_rules_and_preserves_the_snapshot()
    {
        var (deploy, environments, store) = Build();
        WriteProjectYml("""
            lifecycles:
              standard:
                - phase: staging
                  automatic: true
                - phase: production
                  approval: [Owner]
                  requires: staging
              hotfix:
                - phase: staging
                  automatic: true
                - phase: production
                  automatic: true
                  requires: staging
            channels:
              - name: default
                lifecycle: standard
                default: true
              - name: hotfix
                lifecycle: hotfix
                branchPattern: refs/heads/hotfix/*
            variables:
              - name: DATABASE_URL
                secret: DATABASE_URL
                environments: [production]
              - name: LOG_LEVEL
                value: debug
                channels: [hotfix]
            """);
        var commit = Commit("channel-definition");
        var artifact = Artifact('a');
        WriteReleaseEvidence(artifact, commit);
        Assert.True(environments.RegisterGateArtifact("demo", artifact, commit));
        var refused = deploy.CreateRelease("demo", artifact, commit, "release-gate", branch: "refs/heads/main",
            requestedChannel: "hotfix");
        Assert.Equal(DeployOutcomeKind.Invalid, refused.Kind);
        Assert.Contains("branchPattern=refs/heads/hotfix/*", refused.Error);
        var created = deploy.CreateRelease("demo", artifact, commit, "release-gate",
            branch: "refs/heads/hotfix/urgent");
        Assert.Equal(DeployOutcomeKind.Ok, created.Kind);
        Assert.Equal("hotfix", created.Value!.Channel);
        Assert.Equal("staging", Assert.Single(store.ReadReleaseRecords("demo")).Lifecycle[1].Requires);
        Report(deploy, environments, "stage-host", healthy: true);
        Assert.Contains(deploy.Deployments("demo", "production")!, item => item.State == DeploymentStates.Queued);
    }

    [Fact]
    public void Schema_two_jobs_keep_snapshot_steps_and_automatic_rollback_uses_previous_artifact()
    {
        var (deploy, environments, _) = Build();
        WriteSshProjectYml();
        var first = CreateRelease(deploy, Artifact('a'), Commit("ssh-definition"));
        var firstJob = environments.Claim("stage-host")!;
        Assert.Equal("container", Assert.Single(firstJob.SshSteps).Step);
        Assert.True(environments.Report("demo", firstJob.Id, new(firstJob.LeaseToken!, true, "health-ok", Steps:
            [new("deploy[0]:container", true)])));
        deploy.SyncAfterHostCall("demo");

        var second = CreateRelease(deploy, Artifact('b'), Commit("new-release"));
        var secondJob = environments.Claim("stage-host")!;
        Assert.Equal(second.ArtifactDigests[0], secondJob.Artifact);
        Assert.True(environments.Report("demo", secondJob.Id, new(secondJob.LeaseToken!, false, "deploy-step-failed", Steps:
            [new("deploy[0]:container", false)])));
        deploy.SyncAfterHostCall("demo");

        var rollback = environments.Claim("stage-host")!;
        Assert.True(rollback.IsRollback);
        Assert.Equal(first.ArtifactDigests[0], rollback.Artifact);
        Assert.Equal(firstJob.SshSteps.Select(step => (step.Step, step.Target, step.ComposeFile, step.Service)),
            rollback.SshSteps.Select(step => (step.Step, step.Target, step.ComposeFile, step.Service)));
        var failed = deploy.Deployments("demo", "stage")!.First(item => item.ReleaseId == second.Id);
        Assert.Equal(DeploymentStates.Failed, failed.State);
        Assert.Equal(DeploymentStates.Failed, failed.Steps[0].State);
    }

    [Fact]
    public void Schema_two_rollback_after_a_host_move_runs_the_older_release_on_the_current_host()
    {
        // F8: the SSH target moved to the enrolled host ids after releases 1 and 2.
        var (deploy, environments, _) = Build();
        WriteSshProjectYml();
        Directory.Delete(Path.Combine(_repo, "docs", "deployments", "environments"), true);
        var r1 = CreateRelease(deploy, Artifact('a'), Commit("ssh-definition"));
        DeployThroughProduction(deploy, environments, r1, Owner);
        var yaml = Path.Combine(_repo, ".agent-studio", "project.yml");
        File.WriteAllText(yaml, File.ReadAllText(yaml)
            .Replace("target: stage-host", "target: stage-enrolled", StringComparison.Ordinal)
            .Replace("target: prod-host", "target: prod-enrolled", StringComparison.Ordinal));

        // Staging: the new release fails its health check, the automatic
        // rollback repeats release 1 on the new host.
        CreateRelease(deploy, Artifact('b'), Commit("enrolled-hosts"));
        Report(deploy, environments, "stage-enrolled", healthy: false, evidence: DeployEvidence.HealthFailed);
        Assert.Null(environments.Claim("stage-host"));
        AssertRunsOnCurrentHost(environments.Claim("stage-enrolled", requireVerifiedRelease: true),
            "stage-enrolled", Artifact('a'), "/srv/apps/demo/stage/compose.yml");
        deploy.SyncAfterHostCall("demo");
        var stageRollback = Assert.Single(deploy.Deployments("demo", "stage")!,
            item => item.Trigger == DeploymentTriggers.AutomaticRollback);
        Assert.Equal((r1.Id, DeploymentStates.Succeeded), (stageRollback.ReleaseId, stageRollback.State));
        Assert.Contains(deploy.Log("demo", stageRollback.Id, null)!.Lines, line => line.Message
            == $"Release {r1.Version} declared deploy host stage-host; the environment now declares deploy host "
            + "stage-enrolled, so the run goes there with the release's declaration.");

        // Production: release 3 passes Staging, fails health in Production and
        // rolls back to release 1, which Production last ran healthy.
        var r3 = CreateRelease(deploy, Artifact('c'), Commit("fix"));
        Report(deploy, environments, "stage-enrolled", healthy: true);
        var waiting = deploy.Deployments("demo", "production")!.Single(item =>
            item.ReleaseId == r3.Id && item.State == DeploymentStates.AwaitingApproval);
        Assert.Equal(DeployOutcomeKind.Ok, deploy.Approve("demo", waiting.Id, Owner).Kind);
        Report(deploy, environments, "prod-enrolled", healthy: false, evidence: DeployEvidence.HealthFailed);
        Assert.Null(environments.Claim("prod-host"));
        AssertRunsOnCurrentHost(environments.Claim("prod-enrolled", requireVerifiedRelease: true),
            "prod-enrolled", Artifact('a'), "/srv/apps/demo/production/compose.yml");
        deploy.SyncAfterHostCall("demo");
        var productionRollback = Assert.Single(deploy.Deployments("demo", "production")!,
            item => item.Trigger == DeploymentTriggers.AutomaticRollback);
        Assert.Equal((r1.Id, DeploymentStates.Succeeded), (productionRollback.ReleaseId, productionRollback.State));
        Assert.Equal(r1.Id, deploy.Status("demo")!.Single(item => item.Environment.Id == "production").CurrentRelease?.Id);

        void AssertRunsOnCurrentHost(DeployJob? job, string host, string artifact, string composeFile)
        {
            Assert.NotNull(job);
            Assert.Equal((host, artifact, true), (job.HostId, job.Artifact, job.IsRollback));
            var step = Assert.Single(job.SshSteps);
            Assert.Equal((host, composeFile, "demo"), (step.Target, step.ComposeFile, step.Service));
            Assert.True(environments.Report("demo", job.Id, ReportJob(job, healthy: true)));
        }
    }

    [Fact]
    public void Mixed_stage_json_and_generated_production_keep_lifecycle_order()
    {
        var (_, environments, _) = Build();
        WriteSshProjectYml();
        File.Delete(Path.Combine(_repo, "docs", "deployments", "environments", "production.json"));

        var declarations = environments.Declarations("demo")!;
        Assert.Equal(["stage", "production"], declarations.Select(item => item.Id));
        Assert.All(declarations, item => Assert.Equal("ssh-v2", item.Template));
        Assert.Equal(["stage", "production"], environments.Read("demo")!.Environments
            .Select(item => item.Declaration.Id));
    }

    [Fact]
    public void Schema_two_guided_health_retry_reexecutes_the_snapshot_steps()
    {
        var (deploy, environments, _) = Build(guidedStage: true);
        WriteSshProjectYml();
        var release = CreateRelease(deploy, Artifact('a'), Commit("guided-ssh"));
        Report(deploy, environments, "stage-host", healthy: false, evidence: DeployEvidence.HealthFailed);
        var waiting = Assert.Single(deploy.Deployments("demo", "stage")!);
        Assert.Equal(DeploymentStates.WaitingForIntervention, waiting.State);

        Assert.Equal(DeployOutcomeKind.Ok,
            deploy.DecideIntervention("demo", waiting.Id, new("retry"), Owner).Kind);
        var retry = environments.Claim("stage-host")!;
        Assert.Null(retry.RetryStep);
        Assert.Equal("container", Assert.Single(retry.SshSteps).Step);
        Assert.True(environments.Report("demo", retry.Id,
            new(retry.LeaseToken!, true, DeployEvidence.HealthOk, [new("deploy[0]:container", true)])));
        deploy.SyncAfterHostCall("demo");

        var complete = Assert.Single(deploy.Deployments("demo", "stage")!);
        Assert.Equal(release.Id, complete.ReleaseId);
        Assert.Equal(DeploymentStates.Succeeded, complete.State);
        Assert.Equal(DeploymentStates.Succeeded, complete.Steps[0].State);
    }

    [Fact]
    public void Schema_two_release_refuses_current_declaration_divergence()
    {
        var (deploy, _, _) = Build();
        WriteSshProjectYml();
        var commit = Commit("ssh-definition");
        WriteProduction(host: "different-host", destination: "8082");

        var result = deploy.CreateRelease("demo", Artifact('a'), commit, "release-gate");

        Assert.Equal(DeployOutcomeKind.Invalid, result.Kind);
        Assert.Contains("diverges", result.Error);
    }

    [Fact]
    public void Schema_two_release_runs_without_legacy_json_declarations()
    {
        var (deploy, environments, _) = Build();
        WriteSshProjectYml();
        Directory.Delete(Path.Combine(_repo, "docs", "deployments", "environments"), true);
        var commit = Commit("schema-two-only");

        var release = CreateRelease(deploy, Artifact('a'), commit);
        var job = environments.Claim("stage-host");

        Assert.NotNull(release);
        Assert.Equal("stage", job?.EnvironmentId);
        Assert.Equal("container", Assert.Single(job!.SshSteps).Step);
        Assert.Equal(["stage", "production"], environments.Declarations("demo")!.Select(item => item.Id));
    }
}
