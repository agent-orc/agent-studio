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
    public void GuidedFailure_Pauses_AndRetrySucceedsWithOneRunAndAuditTrail()
    {
        var (deploy, environments, _) = Build(guidedStage: true);
        CreateRelease(deploy, Artifact('a'), Head());
        Report(deploy, environments, "stage-host", healthy: false);
        var waiting = Assert.Single(deploy.Deployments("demo", "stage")!);
        Assert.Equal(DeploymentStates.WaitingForIntervention, waiting.State);
        Assert.Equal(DeployStepNames.StartContainer, waiting.FailedStep);
        Assert.NotNull(waiting.InterventionExpiresAtUtc);
        Assert.Null(environments.Claim("stage-host"));
        Assert.Equal(DeploymentStates.WaitingForIntervention,
            deploy.Status("demo")![0].CurrentDeployment?.State);
        Assert.Contains(deploy.Log("demo", waiting.Id, null)!.Lines,
            line => line.Message.Contains("Waiting for intervention", StringComparison.Ordinal));
        Assert.Contains(deploy.Audit("demo")!, entry => entry.Action == "intervention-requested");

        var retried = deploy.DecideIntervention("demo", waiting.Id, new("retry"), Owner);
        Assert.Equal(DeployOutcomeKind.Ok, retried.Kind);
        Assert.Equal(DeploymentStates.Queued, retried.Value?.State);
        Report(deploy, environments, "stage-host", healthy: true);
        Assert.Equal(DeploymentStates.Succeeded, Assert.Single(deploy.Deployments("demo", "stage")!).State);
        Assert.Contains(deploy.Log("demo", waiting.Id, null)!.Lines,
            line => line.Message.Contains("Retry of", StringComparison.Ordinal));
        Assert.Contains(deploy.Audit("demo")!, entry => entry.Action == "intervention-retry" && entry.Actor == Owner.Id);
        Assert.Equal("pending", Assert.Single(environments.Read("demo")!.Promotions).Status);
    }

    [Fact]
    public void GuidedFailure_SkipRequiresReasonAndApprover_AndDoesNotPromoteSkippedRelease()
    {
        var (deploy, environments, _) = Build(guidedStage: true);
        CreateRelease(deploy, Artifact('a'), Head());
        Report(deploy, environments, "stage-host", healthy: false);
        var waiting = Assert.Single(deploy.Deployments("demo", "stage")!);
        Assert.Equal(DeployOutcomeKind.Forbidden,
            deploy.DecideIntervention("demo", waiting.Id, new("retry"), Operator).Kind);
        Assert.Equal(DeployOutcomeKind.Forbidden,
            deploy.DecideIntervention("demo", waiting.Id, new("abort"), Operator).Kind);
        Assert.Equal(DeployOutcomeKind.Invalid,
            deploy.DecideIntervention("demo", waiting.Id, new("skip", " "), Owner).Kind);
        Assert.Equal(DeployOutcomeKind.Forbidden,
            deploy.DecideIntervention("demo", waiting.Id, new("skip", "test"), Operator).Kind);

        var skipped = deploy.DecideIntervention("demo", waiting.Id, new("skip", "Known optional step"), Owner);
        Assert.Equal(DeployOutcomeKind.Ok, skipped.Kind);
        Assert.Equal(DeploymentStepStates.Skipped, skipped.Value?.Steps[0].State);
        Assert.Null(deploy.Status("demo")![0].CurrentRelease);
        Assert.Contains(deploy.Log("demo", waiting.Id, null)!.Lines,
            line => line.Message.Contains("Known optional step", StringComparison.Ordinal));
        Assert.Contains(deploy.Audit("demo")!, entry => entry.Action == "intervention-skip"
            && entry.Detail.Contains("Known optional step", StringComparison.Ordinal));
    }

    [Fact]
    public void GuidedFailure_HealthSkipKeepsReleaseCurrentAndPreviousReleaseAsRollbackTarget()
    {
        var (deploy, environments, _) = Build(guidedStage: true);
        var first = CreateRelease(deploy, Artifact('a'), Head());
        Report(deploy, environments, "stage-host", healthy: true);
        var second = CreateRelease(deploy, Artifact('b'), Commit("second"));
        Report(deploy, environments, "stage-host", healthy: false, evidence: DeployEvidence.HealthFailed);
        var waiting = deploy.Deployments("demo", "stage")!.First(item => item.ReleaseId == second.Id);
        Assert.Equal((DeploymentStates.WaitingForIntervention, DeployStepNames.Health),
            (waiting.State, waiting.FailedStep));

        Assert.Equal(DeployOutcomeKind.Ok,
            deploy.DecideIntervention("demo", waiting.Id, new("skip", "Health endpoint is optional"), Owner).Kind);
        Assert.Null(environments.Claim("stage-host"));
        var stage = deploy.Status("demo")!.Single(item => item.Environment.Id == "stage");
        Assert.Equal(second.Id, stage.CurrentRelease?.Id);
        Assert.Equal(EnvironmentHealth.Unhealthy, stage.Health);
        Assert.Equal((waiting.Id, "skip", Owner.Id), (stage.Intervention?.DeploymentId,
            stage.Intervention?.Decision, stage.Intervention?.DecidedBy));

        var rollback = deploy.Rollback("demo", "stage", approve: true, Owner);
        Assert.Equal(DeployOutcomeKind.Ok, rollback.Kind);
        Assert.Equal(first.Id, rollback.Value?.ReleaseId);
        Assert.Equal(Artifact('a'), environments.Claim("stage-host")?.Artifact);
    }

    [Fact]
    public void GuidedFailure_AbortResumesTheExistingRollbackRule()
    {
        var (deploy, environments, _) = Build(guidedStage: true);
        CreateRelease(deploy, Artifact('a'), Head());
        Report(deploy, environments, "stage-host", healthy: true);
        CreateRelease(deploy, Artifact('b'), Commit("second"));
        Report(deploy, environments, "stage-host", healthy: false);
        var waiting = deploy.Deployments("demo", "stage")!.First();
        Assert.Equal(DeploymentStates.WaitingForIntervention, waiting.State);
        Assert.Equal(DeployOutcomeKind.Forbidden, deploy.Cancel("demo", waiting.Id, Operator).Kind);
        Assert.Equal(DeployOutcomeKind.Ok,
            deploy.Cancel("demo", waiting.Id, Owner).Kind);
        Assert.Equal(DeploymentStates.Cancelled, deploy.DeploymentById("demo", waiting.Id)?.State);
        Assert.Equal(Artifact('a'), environments.Claim("stage-host")?.Artifact);
        Assert.Contains(deploy.Audit("demo")!, entry => entry.Action == "intervention-abort");
        Assert.Equal(("abort", Owner.Id),
            (deploy.Status("demo")![0].Intervention?.Decision, deploy.Status("demo")![0].Intervention?.DecidedBy));

    }

    [Fact]
    public void GuidedFailure_TimeoutFailsAndQueuesRollback()
    {
        var (deploy, environments, _) = Build(guidedStage: true);
        CreateRelease(deploy, Artifact('a'), Head());
        Report(deploy, environments, "stage-host", healthy: true);
        CreateRelease(deploy, Artifact('b'), Commit("second"));
        Report(deploy, environments, "stage-host", healthy: false);
        var timed = deploy.Deployments("demo", "stage")!.First();
        _clock.Advance(TimeSpan.FromMinutes(61));
        Assert.Equal(DeploymentStates.Failed, deploy.DeploymentById("demo", timed.Id)?.State);
        Assert.Contains(deploy.Audit("demo")!, entry => entry.Action == "intervention-expired");
        Assert.Contains(deploy.Log("demo", timed.Id, null)!.Lines,
            line => line.Message.Contains("timed out", StringComparison.Ordinal));
        Assert.Equal(Artifact('a'), environments.Claim("stage-host")?.Artifact);
    }

    [Fact]
    public void GuidedFailure_PerRunOverrideEnablesInterventionInProduction()
    {
        var (deploy, environments, _) = Build();
        CreateRelease(deploy, Artifact('a'), Head());
        Report(deploy, environments, "stage-host", healthy: true);
        var waiting = Assert.Single(deploy.Deployments("demo", "production")!);
        var started = deploy.Approve("demo", waiting.Id, Owner, guidedFailure: true);
        Assert.Equal(DeployOutcomeKind.Ok, started.Kind);
        Report(deploy, environments, "prod-host", healthy: false, evidence: DeployEvidence.HealthFailed);
        Assert.Equal(DeploymentStates.WaitingForIntervention,
            deploy.DeploymentById("demo", started.Value!.Id)?.State);
        Assert.Null(environments.Claim("prod-host"));
        Assert.Equal(DeployOutcomeKind.Ok,
            deploy.DecideIntervention("demo", started.Value.Id, new("retry"), Owner).Kind);
        var queued = deploy.DeploymentById("demo", started.Value.Id)!;
        Assert.Equal((DeploymentStates.Succeeded, DeploymentStepStates.Pending),
            (queued.Steps[1].State, queued.Steps[2].State));
        var retry = environments.Claim("prod-host")!;
        Assert.Equal(DeployStepNames.Health, retry.RetryStep);
        deploy.SyncAfterHostCall("demo");
        var running = deploy.DeploymentById("demo", started.Value.Id)!;
        Assert.Equal(DeploymentStates.Succeeded, running.Steps[1].State);
        Assert.True(environments.Report("demo", retry.Id, new(retry.LeaseToken!, true, DeployEvidence.HealthOk)));
        deploy.SyncAfterHostCall("demo");
        var complete = deploy.DeploymentById("demo", started.Value.Id)!;
        Assert.Equal((DeploymentStates.Succeeded, DeploymentStates.Succeeded, DeploymentStates.Succeeded),
            (complete.State, complete.Steps[1].State, complete.Steps[2].State));
        Assert.Contains(deploy.Log("demo", started.Value.Id, null)!.Lines,
            line => line.Message.Contains("Health check passed on retry", StringComparison.Ordinal));
    }

    [Fact]
    public void GuidedFailure_AutomaticProductionApprovalUsesTheReleaseSnapshot()
    {
        var (deploy, environments, store) = Build(guidedProduction: true);
        var release = CreateRelease(deploy, Artifact('a'), Head());
        Report(deploy, environments, "stage-host", healthy: true);
        var waiting = Assert.Single(deploy.Deployments("demo", "production")!);
        Assert.Equal(DeploymentStates.AwaitingApproval, waiting.State);
        Assert.True(Assert.Single(store.ReadDeployments("demo"), item => item.Id == waiting.Id).GuidedFailure);
        Assert.Equal(23, store.ReadDeployments("demo").Single(item => item.Id == waiting.Id).InterventionTimeoutMinutes);

        Assert.Equal(DeployOutcomeKind.Ok, deploy.Approve("demo", waiting.Id, Owner).Kind);
        Report(deploy, environments, "prod-host", healthy: false);
        var paused = deploy.DeploymentById("demo", waiting.Id)!;
        Assert.Equal(DeploymentStates.WaitingForIntervention, paused.State);
        Assert.Equal(_clock.GetUtcNow().UtcDateTime.AddMinutes(22), paused.InterventionExpiresAtUtc);
    }

    /// <summary>
    /// AGT-3987 (IN-15 of AGT-3886): the deploy fact of the decision stream is
    /// titled by project, environment and release, as the Deploy area names a
    /// run, never by the deploy job id.
    /// </summary>
    [Fact]
    public async Task Deploy_fact_is_titled_by_project_environment_and_release_not_job_id()
    {
        var (deploy, environments, store) = Build();
        var release = CreateRelease(deploy, Artifact('a'), Head());
        var jobId = Assert.Single(environments.Read("demo")!.Jobs).Id;
        var stageName = deploy.Status("demo")!.Single(item => item.Environment.Id == "stage").Environment.Name;
        Assert.Equal(new DeployJobLabel(stageName, release.Version), store.JobLabels("demo")[jobId]);

        await using var factory = LocalFactory();
        var services = factory.Services;
        var workspace = services.GetRequiredService<WorkspaceRegistry>().EnsureDefaultWorkspace(_clock);
        services.GetRequiredService<ProjectRegistry>().EnsureProjectForStorage(_watch, "demo", workspace.Id, _clock);
        var quota = services.GetRequiredService<AgentStudio.Quota.WorkspaceQuotaService>();
        quota.RecordDeployStart("demo", jobId, "stage");
        quota.RecordDeployEnd("demo", jobId);
        var source = services.GetServices<AgentStudio.Operator.IOperatorDecisionFactSource>()
            .OfType<AgentStudio.Operator.OperatorDeployFactSource>().Single();

        var fact = Assert.Single(source.Collect(_clock.GetUtcNow().UtcDateTime));
        Assert.Equal($"demo · {stageName} · {release.Version}", fact.Title);
        Assert.Null(fact.CardKey);
        Assert.DoesNotContain(jobId, fact.Title);
        Assert.Equal("demo · stage", AgentStudio.Operator.OperatorDeployFactSource.Title("demo", null, "stage"));
    }

    [Fact]
    public void GuidedFailure_RetryJobSavedBeforeRun_RestartAttachesTheOriginalRun()
    {
        var (deploy, environments, store) = Build(guidedStage: true);
        var release = CreateRelease(deploy, Artifact('a'), Head());
        Report(deploy, environments, "stage-host", healthy: false);
        var waiting = Assert.Single(deploy.Deployments("demo", "stage")!);
        var failedJobId = Assert.Single(environments.Read("demo")!.Jobs).Id;
        var target = store.ReadReleaseRecords("demo").Single(item => item.Release.Id == release.Id)
            .Environments.Single(item => item.Id == "stage");
        var retry = environments.QueueRetry("demo", target, Artifact('a'), Owner.Id, failedJobId, null)!;
        Assert.Equal(failedJobId, retry.RetryOfJobId);
        Assert.Single(store.ReadDeployments("demo"));
        Assert.Equal(DeploymentStates.WaitingForIntervention, store.ReadDeployments("demo")[0].State);

        var restarted = Reopen();
        var attached = Assert.Single(restarted.Deployments("demo", "stage")!);
        Assert.Equal((waiting.Id, retry.Id, DeploymentStates.Queued), (attached.Id,
            store.ReadDeployments("demo")[0].JobId, attached.State));
        Assert.Contains(restarted.Audit("demo")!, entry => entry.Action == "intervention-retry" && entry.Actor == Owner.Id);
        Assert.Contains(restarted.Log("demo", waiting.Id, null)!.Lines,
            line => line.Message.Contains("Retry of", StringComparison.Ordinal));
        Report(restarted, environments, "stage-host", healthy: true);
        Assert.Equal(DeploymentStates.Succeeded, Assert.Single(restarted.Deployments("demo", "stage")!).State);
        Assert.Equal("pending", Assert.Single(environments.Read("demo")!.Promotions).Status);
        Assert.Single(restarted.Deployments("demo", "stage")!);
    }

    [Fact]
    public void GuidedFailure_ManualRollbackCanPauseAndRetryAsRollback()
    {
        var (deploy, environments, _) = Build(guidedProduction: true);
        var first = CreateRelease(deploy, Artifact('a'), Head());
        DeployThroughProduction(deploy, environments, first, Owner);
        var second = CreateRelease(deploy, Artifact('b'), Commit("second"));
        DeployThroughProduction(deploy, environments, second, Owner);

        var rollback = deploy.Rollback("demo", "production", approve: true, Owner);
        Assert.Equal(DeployOutcomeKind.Ok, rollback.Kind);
        var originalJob = environments.Read("demo")!.Jobs.Last(item => item.EnvironmentId == "production");
        Assert.True(originalJob.IsRollback);
        Report(deploy, environments, "prod-host", healthy: false);
        Assert.Equal(DeploymentStates.WaitingForIntervention,
            deploy.DeploymentById("demo", rollback.Value!.Id)?.State);
        Assert.Equal(DeployOutcomeKind.Ok,
            deploy.DecideIntervention("demo", rollback.Value.Id, new("retry"), Owner).Kind);
        var retried = environments.Read("demo")!.Jobs.Last(item => item.EnvironmentId == "production");
        Assert.True(retried.IsRollback);
        Assert.Equal(originalJob.Id, retried.RetryOfJobId);
        Report(deploy, environments, "prod-host", healthy: true);
        var run = deploy.DeploymentById("demo", rollback.Value.Id)!;
        Assert.Equal((DeploymentTriggers.Rollback, DeploymentStates.Succeeded), (run.Trigger, run.State));
        Assert.Equal(first.Id, deploy.Status("demo")![1].CurrentRelease?.Id);
    }

    [Fact]
    public void GuidedFailure_OlderRunCannotRetryOrRollBackOverANewerJob()
    {
        var (deploy, environments, _) = Build(guidedStage: true);
        CreateRelease(deploy, Artifact('a'), Head());
        Report(deploy, environments, "stage-host", healthy: false);
        var older = Assert.Single(deploy.Deployments("demo", "stage")!);
        CreateRelease(deploy, Artifact('b'), Commit("second"));
        Report(deploy, environments, "stage-host", healthy: true);

        Assert.Equal(DeployOutcomeKind.Conflict,
            deploy.DecideIntervention("demo", older.Id, new("retry"), Owner).Kind);
        Assert.Equal(DeployOutcomeKind.Ok,
            deploy.DecideIntervention("demo", older.Id, new("abort"), Owner).Kind);
        Assert.Null(environments.Claim("stage-host"));
    }
}
