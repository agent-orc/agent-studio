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
    public void QueuedJobAfterRestart_BindsItsRunAndRefusesAnUnlinkedDigest()
    {
        var (deploy, environments, store) = Build();
        var commit = Head();
        var release = CreateRelease(deploy, Artifact('a'), commit);
        StripPersistedReleaseIds();
        var restarted = RestartEnvironments();

        var claimed = restarted.Claim("stage-host", requireVerifiedRelease: true)!;
        Assert.Equal(release.Id, claimed.ReleaseId);
        Assert.Equal(release.Id, restarted.FindClaimedJob("demo", claimed.Id, claimed.LeaseToken!)!.ReleaseId);
        Assert.Equal(release.Id, restarted.Read("demo")!.Jobs.Single().ReleaseId);

        Assert.True(restarted.Report("demo", claimed.Id, new(claimed.LeaseToken!, false, "deploy-step-failed"),
            requireVerifiedRelease: true));
        deploy.SyncAfterHostCall("demo");
        var retry = CreateRelease(deploy, Artifact('a'), commit);
        Assert.Equal(release.Id, retry.Id);
        StripPersistedReleaseIds();
        var queued = environments.Read("demo")!.Jobs.Last(item => item.Status == "queued");
        store.SaveDeployments("demo", store.ReadDeployments("demo").Where(item => item.JobId != queued.Id).ToArray());

        restarted = RestartEnvironments();
        Assert.Null(restarted.Claim("stage-host", requireVerifiedRelease: true));
        var refused = restarted.Read("demo")!.Jobs.Single(item => item.Id == queued.Id);
        Assert.Equal(("failed", "artifact-unverified"), (refused.Status, refused.Evidence));
        Assert.Null(refused.LeaseToken);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public void Federated_claim_keeps_the_verified_release_and_records_safe_refusal()
    {
        var (deploy, environments, store) = Build();
        const string prefix = "WorkloadIdentity:Targets:cluster:";
        var configuration = _configuration!;
        configuration[prefix + "CredentialMode"] = "federated";
        configuration[prefix + "Kind"] = "kubernetes";
        configuration[prefix + "Project"] = "demo";
        configuration[prefix + "Environment"] = "stage";
        configuration[prefix + "Audiences:0"] = "stage-deploy";
        configuration[prefix + "ClusterUrl"] = "https://cluster.test";
        configuration[prefix + "Namespace"] = "apps";
        configuration[prefix + "Deployment"] = "workload";
        configuration[prefix + "Container"] = "web";

        var release = CreateRelease(deploy, Artifact('a'), Head());
        Assert.Null(environments.Claim("stage-host", requireVerifiedRelease: true));
        var job = environments.Claim("stage-host", requireVerifiedRelease: true,
            federatedDeployCapability: FederatedDeployCredentials.Capability)!;
        Assert.Equal((release.Id, Artifact('a'), "cluster"), (job.ReleaseId, job.Artifact, job.FederationTarget?.Id));
        Assert.True(environments.Report("demo", job.Id, new(job.LeaseToken!, false, "federation-token-refused"),
            requireVerifiedRelease: true));
        deploy.SyncAfterHostCall("demo");
        var failed = Assert.Single(store.ReadDeployments("demo"), item => item.EnvironmentId == "stage");
        Assert.Equal("federation-token-refused", failed.Evidence);
    }

    [Fact]
    public void RunHostClaim_SkipsJobsOfProjectsTheHostIsNotBoundTo()
    {
        var (deploy, environments, _) = Build();
        CreateRelease(deploy, Artifact('a'), Head());

        Assert.Null(environments.Claim("stage-host", requireVerifiedRelease: true, project => project == "other"));
        Assert.Equal("queued", environments.Read("demo")!.Jobs.Single().Status);
        var claimed = environments.Claim("stage-host", requireVerifiedRelease: true, project => project == "demo");
        Assert.Equal("demo", claimed!.Project);
    }

    [Fact]
    public void AutomaticRollbackAfterRestart_BindsTheHealthySourceReleaseAndChecksProvenance()
    {
        var (deploy, environments, _) = Build();
        var first = CreateRelease(deploy, Artifact('a'), Head());
        var healthy = environments.Claim("stage-host", requireVerifiedRelease: true)!;
        Assert.True(environments.Report("demo", healthy.Id, new(healthy.LeaseToken!, true, "health-ok"),
            requireVerifiedRelease: true));
        deploy.SyncAfterHostCall("demo");

        var secondCommit = Commit("second");
        CreateRelease(deploy, Artifact('b'), secondCommit);
        var failed = environments.Claim("stage-host", requireVerifiedRelease: true)!;
        var advancing = new ProjectEnvironmentService(_configuration!, _scanner!, _git!, _settings!,
            new AdvancingTimeProvider(_clock, TimeSpan.FromSeconds(1)),
            new ReleaseArtifactRegistry(_configuration!), new DeployStore(_configuration!));
        Assert.True(advancing.Report("demo", failed.Id, new(failed.LeaseToken!, false, "deploy-step-failed"),
            requireVerifiedRelease: true));
        var queuedRollback = environments.Read("demo")!.Jobs.Last();
        Assert.Equal(failed.Id, queuedRollback.RollbackOfJobId);
        Assert.True(queuedRollback.CreatedAt > environments.Read("demo")!.Jobs.Single(item => item.Id == failed.Id).FinishedAt);
        // The queue has durably written the automatic rollback, but the run
        // reconciler has not yet adopted it when the process restarts.
        StripPersistedReleaseIds();
        var restarted = RestartEnvironments();
        var rollback = restarted.Claim("stage-host", requireVerifiedRelease: true)!;
        Assert.True(rollback.IsRollback);
        Assert.Equal(first.Id, rollback.ReleaseId);
        Assert.Equal(first.Id, restarted.FindClaimedJob("demo", rollback.Id, rollback.LeaseToken!)!.ReleaseId);

        var provenanceFile = Directory.GetFiles(Path.Combine(_root, "workspace", "release-registry", "records"),
            "*.json", SearchOption.AllDirectories).Single(file => file.Contains(first.CommitSha, StringComparison.Ordinal));
        File.Delete(provenanceFile);
        Assert.Null(restarted.FindClaimedJob("demo", rollback.Id, rollback.LeaseToken!));
        Assert.False(restarted.Report("demo", rollback.Id, new(rollback.LeaseToken!, true, "health-ok"),
            requireVerifiedRelease: true));
        Assert.Equal("artifact-unverified", restarted.Read("demo")!.Jobs.Single(item => item.Id == rollback.Id).Evidence);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Claim_VerifiesOnlyTheSelectedHostsJob(bool otherHostClaimed)
    {
        var (deploy, environments, _) = Build();
        var first = CreateRelease(deploy, Artifact('a'), Head());
        var stage = environments.Claim("stage-host", requireVerifiedRelease: true)!;
        Assert.True(environments.Report("demo", stage.Id, new(stage.LeaseToken!, true, "health-ok"),
            requireVerifiedRelease: true));
        deploy.SyncAfterHostCall("demo");
        var waiting = deploy.Deployments("demo", "production")!.Single(item => item.ReleaseId == first.Id);
        Assert.Equal(DeployOutcomeKind.Ok, deploy.Approve("demo", waiting.Id, Owner).Kind);
        var second = CreateRelease(deploy, Artifact('b'), Commit("second"));
        var registry = new FaultingRegistry(_configuration!);
        var claimant = EnvironmentsWithRegistry(registry);
        var other = claimant.Read("demo")!.Jobs.Single(item => item.ReleaseId == second.Id);
        if (otherHostClaimed)
        {
            var claim = claimant.Claim("stage-host", requireVerifiedRelease: true)!;
            Assert.Equal(other.Id, claim.Id);
        }
        registry.UnavailableArtifact = Artifact('b');
        registry.Calls.Clear();

        var production = claimant.Claim("prod-host", requireVerifiedRelease: true)!;

        Assert.Equal((first.Id, Artifact('a')), (production.ReleaseId, production.Artifact));
        Assert.DoesNotContain(Artifact('b'), registry.Calls);
        var untouched = claimant.Read("demo")!.Jobs.Single(item => item.Id == other.Id);
        Assert.Equal(otherHostClaimed ? "claimed" : "queued", untouched.Status);
        Assert.Null(untouched.Evidence);
    }

    [Fact]
    public void TransientRegistryRead_KeepsClaimAndReportRetryable()
    {
        var (deploy, _, _) = Build();
        CreateRelease(deploy, Artifact('a'), Head());
        var registry = new FaultingRegistry(_configuration!) { UnavailableArtifact = Artifact('a') };
        var claimant = EnvironmentsWithRegistry(registry);

        Assert.Null(claimant.Claim("stage-host", requireVerifiedRelease: true));
        Assert.Equal("queued", claimant.Read("demo")!.Jobs.Single().Status);
        registry.UnavailableArtifact = null;
        var job = claimant.Claim("stage-host", requireVerifiedRelease: true)!;
        registry.UnavailableArtifact = Artifact('a');
        Assert.Null(claimant.FindClaimedJob("demo", job.Id, job.LeaseToken!, requireVerifiedRelease: true));
        Assert.False(claimant.Report("demo", job.Id, new(job.LeaseToken!, true, "health-ok"),
            requireVerifiedRelease: true));
        Assert.Equal("claimed", claimant.Read("demo")!.Jobs.Single().Status);
        registry.UnavailableArtifact = null;
        Assert.NotNull(claimant.FindClaimedJob("demo", job.Id, job.LeaseToken!, requireVerifiedRelease: true));
        Assert.True(claimant.Report("demo", job.Id, new(job.LeaseToken!, true, "health-ok"),
            requireVerifiedRelease: true));
    }

    [Fact]
    public void RegistryRecordReadError_IsRetryableButMissingRecordIsUnverified()
    {
        var (deploy, environments, _) = Build();
        var release = CreateRelease(deploy, Artifact('a'), Head());
        var record = Directory.GetFiles(Path.Combine(_root, "workspace", "release-registry", "records"),
            "*.json", SearchOption.AllDirectories).Single();
        var backup = record + ".backup";
        File.Move(record, backup);
        Directory.CreateDirectory(record);
        try
        {
            Assert.Null(environments.Claim("stage-host", requireVerifiedRelease: true));
            Assert.Equal("queued", environments.Read("demo")!.Jobs.Single().Status);
            Assert.Throws<UnauthorizedAccessException>(() => new ReleaseArtifactRegistry(_configuration!)
                .VerifiedForDeployment("demo", release.CommitSha, Artifact('a'), "container"));
        }
        finally
        {
            Directory.Delete(record);
            File.Move(backup, record);
        }
        var claimed = environments.Claim("stage-host", requireVerifiedRelease: true)!;
        Assert.Equal(release.Id, claimed.ReleaseId);
        Assert.True(environments.Report("demo", claimed.Id, new(claimed.LeaseToken!, true, "health-ok"),
            requireVerifiedRelease: true));
    }

    [Fact]
    public void RetryableFirstRelease_PreservesEnvironmentOrderAndAllowsOtherEnvironment()
    {
        var (deploy, environments, _) = Build();
        WriteProduction(host: "stage-host", destination: "8082");
        var first = CreateRelease(deploy, Artifact('a'), Commit("shared-host"));
        var stage = environments.Claim("stage-host", requireVerifiedRelease: true)!;
        Assert.True(environments.Report("demo", stage.Id, new(stage.LeaseToken!, true, "health-ok"),
            requireVerifiedRelease: true));
        deploy.SyncAfterHostCall("demo");
        var second = CreateRelease(deploy, Artifact('b'), Commit("second"));
        var third = CreateRelease(deploy, Artifact('c'), Commit("third"));
        var production = deploy.Deployments("demo", "production")!.Single(item => item.ReleaseId == first.Id);
        Assert.Equal(DeployOutcomeKind.Ok, deploy.Approve("demo", production.Id, Owner).Kind);
        var registry = new FaultingRegistry(_configuration!) { UnavailableArtifact = Artifact('b') };
        var claimant = EnvironmentsWithRegistry(registry);

        var unrelated = claimant.Claim("stage-host", requireVerifiedRelease: true)!;
        Assert.Equal("production", unrelated.EnvironmentId);
        Assert.Equal(first.Id, unrelated.ReleaseId);
        Assert.DoesNotContain(Artifact('c'), registry.Calls);
        Assert.Equal([second.Id, third.Id], claimant.Read("demo")!.Jobs
            .Where(item => item.EnvironmentId == "stage" && item.Status == "queued")
            .Select(item => item.ReleaseId));
        Assert.True(claimant.Report("demo", unrelated.Id, new(unrelated.LeaseToken!, true, "health-ok"),
            requireVerifiedRelease: true));
        Assert.Null(claimant.Claim("stage-host", requireVerifiedRelease: true));
        registry.UnavailableArtifact = null;
        Assert.Equal(second.Id, claimant.Claim("stage-host", requireVerifiedRelease: true)!.ReleaseId);
    }

    private sealed class AdvancingTimeProvider(FakeTimeProvider clock, TimeSpan step) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow()
        {
            var now = clock.GetUtcNow();
            clock.Advance(step);
            return now;
        }
    }

    private ProjectEnvironmentService EnvironmentsWithRegistry(ReleaseArtifactRegistry registry)
        => new(_configuration!, _scanner!, _git!, _settings!, _clock, registry, new DeployStore(_configuration!));

    private sealed class FaultingRegistry(IConfiguration configuration) : ReleaseArtifactRegistry(configuration)
    {
        public string? UnavailableArtifact { get; set; }
        public List<string> Calls { get; } = [];

        public override RegisteredArtifact? VerifiedForDeployment(string project, string commit, string artifact,
            string template)
        {
            Calls.Add(artifact);
            if (artifact == UnavailableArtifact) throw new IOException("Transient registry read failure.");
            return base.VerifiedForDeployment(project, commit, artifact, template);
        }
    }

    [Fact]
    public void Host_step_log_validates_claim_step_content_and_rate()
    {
        var (deploy, environments, store) = Build();
        WriteSshProjectYml();
        CreateRelease(deploy, Artifact('a'), Commit("ssh-definition"));
        var job = environments.Claim("stage-host")!;
        const string step = "deploy[0]:container";

        Assert.False(deploy.AppendHostStepLog("demo", job.Id, new("wrong", step, "message")));
        Assert.False(deploy.AppendHostStepLog("demo", job.Id, new(job.LeaseToken!, "health", "message")));
        Assert.False(deploy.AppendHostStepLog("demo", job.Id, new(job.LeaseToken!, step, "bad\nline")));
        Assert.False(deploy.AppendHostStepLog("demo", job.Id, new(job.LeaseToken!, step, new string('x', 513))));
        for (var i = 0; i < 30; i++)
            Assert.True(deploy.AppendHostStepLog("demo", job.Id, new(job.LeaseToken!, step, "line " + i)));
        Assert.False(deploy.AppendHostStepLog("demo", job.Id, new(job.LeaseToken!, step, "overflow")));
        Assert.Equal(30, store.ReadLog("demo", job.Id).Count(item => item.Step == step));
    }
}
