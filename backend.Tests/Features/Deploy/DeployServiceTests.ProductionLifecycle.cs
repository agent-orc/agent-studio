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
    public void Production_WaitsForApproval_ByOwnerOrMaintainerOnly()
    {
        var (deploy, environments, _) = Build();
        var release = CreateRelease(deploy, Artifact('a'), Head());

        // Production before staging succeeded breaks the lifecycle.
        var early = deploy.RequestDeployment("demo", release.Id, new("production", Approve: true), Owner);
        Assert.Equal(DeployOutcomeKind.Conflict, early.Kind);

        Report(deploy, environments, "stage-host", healthy: true);
        var waiting = Assert.Single(deploy.Deployments("demo", "production")!);
        Assert.Equal(DeploymentStates.AwaitingApproval, waiting.State);
        Assert.Equal(DeployStepNames.Approval, waiting.Steps[0].Name);
        Assert.Null(environments.Claim("prod-host"));

        var refused = deploy.Approve("demo", waiting.Id, Operator);
        Assert.Equal(DeployOutcomeKind.Forbidden, refused.Kind);
        Assert.Contains("Owner or Maintainer", refused.Error);
        Assert.Null(environments.Claim("prod-host"));

        var approved = deploy.Approve("demo", waiting.Id, Owner);
        Assert.Equal(DeployOutcomeKind.Ok, approved.Kind);
        Assert.Equal((DeploymentStates.Queued, "owner"), (approved.Value!.State, approved.Value.ApprovedBy));
        Assert.Equal("production-queued", environments.Read("demo")!.Promotions.Single().Status);
        Report(deploy, environments, "prod-host", healthy: true);

        var production = deploy.Status("demo")!.Single(item => item.Environment.Kind == EnvironmentKinds.Production);
        Assert.Equal(release.Id, production.CurrentRelease?.Id);
        Assert.Equal(EnvironmentHealth.Healthy, production.Health);
        Assert.Null(production.NewerRelease);
        var run = production.CurrentDeployment!;
        Assert.Equal(DeploymentStates.Succeeded, run.State);
        Assert.Equal([DeployStepNames.Approval, DeployStepNames.StartContainer, DeployStepNames.Health],
            run.Steps.Select(step => step.Name));
        Assert.All(run.Steps, step => Assert.Equal(DeploymentStates.Succeeded, step.State));
        Assert.Equal($"/api/projects/demo/deploy/deployments/{run.Id}/log?step=health", run.Steps[2].LogRef);
        var log = deploy.Log("demo", run.Id, null)!.Lines;
        Assert.Contains(log, line => line.Step == DeployStepNames.Approval && line.Message == "Approved by owner.");
        Assert.Contains(log, line => line.Step == DeployStepNames.Health && line.Message.Contains("health-ok"));
    }

    [Fact]
    public void Reject_ClosesTheWaitingRunAndThePromotion()
    {
        var (deploy, environments, _) = Build();
        CreateRelease(deploy, Artifact('a'), Head());
        Report(deploy, environments, "stage-host", healthy: true);
        var waiting = Assert.Single(deploy.Deployments("demo", "production")!);

        Assert.Equal(DeployOutcomeKind.Forbidden, deploy.Reject("demo", waiting.Id, Operator).Kind);
        var rejected = deploy.Reject("demo", waiting.Id, Owner);
        Assert.Equal(DeploymentStates.Cancelled, rejected.Value!.State);
        Assert.Equal("rejected", environments.Read("demo")!.Promotions.Single().Status);
        Assert.Null(environments.Claim("prod-host"));
        // Read again: the closed promotion does not ask for approval twice.
        Assert.Single(deploy.Deployments("demo", "production")!);
    }

    [Fact]
    public void StagingDeployByAPerson_AfterTheAutomaticRunFailed_AsksForTheSameProductionApproval()
    {
        var (deploy, environments, _) = Build();
        var release = CreateRelease(deploy, Artifact('a'), Head());
        Report(deploy, environments, "stage-host", healthy: false);
        Assert.Equal("failed", environments.Read("demo")!.Promotions.Single().Status);

        // The retry after the secret fix (F7): a person deploys the release to Staging again.
        var retry = deploy.RequestDeployment("demo", release.Id, new("stage"), Operator);
        Assert.Equal(DeploymentStates.Queued, retry.Value!.State);
        Report(deploy, environments, "stage-host", healthy: true);

        var promotion = environments.Read("demo")!.Promotions.Last();
        Assert.Equal(("pending", release.Id), (promotion.Status, promotion.ReleaseId));
        var waiting = Assert.Single(deploy.Deployments("demo", "production")!);
        Assert.Equal((DeploymentStates.AwaitingApproval, release.Id, DeploymentReconciler.LifecycleActor),
            (waiting.State, waiting.ReleaseId, waiting.RequestedBy));
        Assert.Contains(deploy.Audit("demo")!, entry => entry.Action == "approval-requested" && entry.DeploymentId == waiting.Id);

        Assert.Equal(DeploymentStates.Queued, deploy.Approve("demo", waiting.Id, Owner).Value!.State);
        Assert.Equal("production-queued", environments.Read("demo")!.Promotions.Last().Status);
        Report(deploy, environments, "prod-host", healthy: true);
        Assert.Equal(release.Id, deploy.Status("demo")!.Single(item => item.Environment.Id == "production").CurrentRelease?.Id);
    }

    [Fact]
    public void StagingRedeployByAPerson_ReopensAnExpiredApproval_ButNotForTheReleaseProductionRuns()
    {
        var (deploy, environments, _) = Build();
        var release = CreateRelease(deploy, Artifact('a'), Head());
        Report(deploy, environments, "stage-host", healthy: true);
        _clock.Advance(TimeSpan.FromHours(25));
        var expired = Assert.Single(deploy.Deployments("demo", "production")!);
        Assert.Equal(DeploymentStates.Cancelled, expired.State);

        Assert.Equal(DeployOutcomeKind.Ok, deploy.Redeploy("demo", "stage", approve: false, Operator).Kind);
        Report(deploy, environments, "stage-host", healthy: true);
        var waiting = deploy.Deployments("demo", "production")!.Single(item => item.State == DeploymentStates.AwaitingApproval);
        Assert.Equal(release.Id, waiting.ReleaseId);
        Assert.Equal(DeployOutcomeKind.Ok, deploy.Approve("demo", waiting.Id, Owner).Kind);
        Report(deploy, environments, "prod-host", healthy: true);

        // Production runs the release now: a Staging redeploy asks for nothing.
        var promotions = environments.Read("demo")!.Promotions.Count;
        Assert.Equal(DeployOutcomeKind.Ok, deploy.Redeploy("demo", "stage", approve: false, Operator).Kind);
        Report(deploy, environments, "stage-host", healthy: true);
        Assert.Equal(promotions, environments.Read("demo")!.Promotions.Count);
        Assert.DoesNotContain(deploy.Deployments("demo", "production")!, item => item.State == DeploymentStates.AwaitingApproval);
    }

    [Fact]
    public void Actions_FollowTheLifecycle_AndNameEachRefusal()
    {
        var (deploy, environments, _) = Build();
        var release = CreateRelease(deploy, Artifact('a'), Head());
        Assert.Null(deploy.Actions("demo", "unknown-release", Owner));

        // Staging runs the automatic job; Production waits for Staging.
        var queued = deploy.Actions("demo", release.Id, Operator)!;
        var stage = queued.Single(item => item.EnvironmentId == "stage");
        Assert.Equal((DeployActionKinds.Deploy, false), (stage.Action, stage.Allowed));
        Assert.Contains("already queued", stage.Reason);
        var production = queued.Single(item => item.EnvironmentId == "production");
        Assert.False(production.Allowed);
        Assert.Contains("requires a successful deployment", production.Reason);

        Report(deploy, environments, "stage-host", healthy: false);
        var cards = deploy.Actions("demo", null, Operator)!;
        Assert.Equal((true, false, release.Id), cards.Where(item => item.EnvironmentId == "stage")
            .Select(item => (item.Allowed, item.NeedsApproval, item.ReleaseId)).Single());
        Assert.Contains("requires a successful deployment", cards.Single(item => item.EnvironmentId == "production").Reason);

        Assert.Equal(DeployOutcomeKind.Ok, deploy.RequestDeployment("demo", release.Id, new("stage"), Operator).Kind);
        DeployThroughProduction(deploy, environments, release, Owner);

        // Production runs the release: a redeploy, direct for the approver, a request for everybody else.
        var forOwner = deploy.Actions("demo", null, Owner)!.Single(item => item.EnvironmentId == "production");
        Assert.Equal((DeployActionKinds.Redeploy, true, false), (forOwner.Action, forOwner.Allowed, forOwner.NeedsApproval));
        var forOperator = deploy.Actions("demo", release.Id, Operator)!.Single(item => item.EnvironmentId == "production");
        Assert.Equal((DeployActionKinds.Redeploy, true, true), (forOperator.Action, forOperator.Allowed, forOperator.NeedsApproval));
        Assert.Equal(DeploymentStates.AwaitingApproval,
            deploy.Redeploy("demo", "production", approve: false, Operator).Value!.State);
        var pending = deploy.Actions("demo", null, Owner)!.Single(item => item.EnvironmentId == "production");
        Assert.False(pending.Allowed);
        Assert.Contains("awaiting approval", pending.Reason);
    }

    [Fact]
    public void Rollback_SkipsAReleaseThatHadAProductionIncidentWhileRunning()
    {
        var (_, environments, store) = Build();
        var healthStore = new HealthCheckStore(_configuration!);
        var deploy = new DeployService(environments, store, _git!, _scanner!, _clock,
            NullLogger<DeployService>.Instance, null, health: healthStore);
        var r1 = CreateRelease(deploy, Artifact('a'), Head());
        DeployThroughProduction(deploy, environments, r1, Owner);
        var r2 = CreateRelease(deploy, Artifact('b'), Commit("second"));
        DeployThroughProduction(deploy, environments, r2, Owner);
        // r2 passed the deploy-time health step, then failed its health check while it ran.
        _clock.Advance(TimeSpan.FromMinutes(10));
        healthStore.Save("demo", Incident("production", _clock.GetUtcNow(), "HTTP 502"));
        Assert.Equal(r1.Id, deploy.Status("demo")!.Single(item => item.Environment.Id == "production").RollbackTarget?.Release.Id);
        _clock.Advance(TimeSpan.FromMinutes(10));
        healthStore.Save("demo", new ProjectHealthState());
        var r3 = CreateRelease(deploy, Artifact('c'), Commit("third"));
        DeployThroughProduction(deploy, environments, r3, Owner);

        var target = deploy.Status("demo")!.Single(item => item.Environment.Id == "production").RollbackTarget!;
        Assert.Equal(r1.Id, target.Release.Id);
        Assert.Equal([r2.Version], target.SkippedVersions);
        Assert.Equal(ReleaseRuntimeHealthPolicy.Unknown, target.RuntimeHealth);
        // The F14 secret preflight checks the release the rollback runs, not the skipped one.
        Assert.Equal(r1.Id, deploy.SecretDemandForEnvironment("demo", "production", rollback: true)?.ReleaseId);
        var rollback = deploy.Rollback("demo", "production", approve: true, Owner);
        Assert.Equal((DeploymentStates.Queued, r1.Id), (rollback.Value!.State, rollback.Value.ReleaseId));
        Assert.Equal(Artifact('a'), environments.Claim("prod-host")!.Artifact);
    }

    [Fact]
    public void Rollback_ToTheOnlyOlderRelease_WithAnIncident_NeedsExplicitAcceptance()
    {
        var (_, environments, store) = Build();
        var healthStore = new HealthCheckStore(_configuration!);
        var deploy = new DeployService(environments, store, _git!, _scanner!, _clock,
            NullLogger<DeployService>.Instance, null, health: healthStore);
        var r1 = CreateRelease(deploy, Artifact('a'), Head());
        DeployThroughProduction(deploy, environments, r1, Owner);
        _clock.Advance(TimeSpan.FromMinutes(10));
        healthStore.Save("demo", Incident("production", _clock.GetUtcNow(), "connection refused"));
        Assert.NotNull(deploy.Status("demo"));
        healthStore.Save("demo", new ProjectHealthState());
        var r2 = CreateRelease(deploy, Artifact('b'), Commit("second"));
        DeployThroughProduction(deploy, environments, r2, Owner);

        var target = deploy.Status("demo")!.Single(item => item.Environment.Id == "production").RollbackTarget!;
        Assert.Equal((r1.Id, ReleaseRuntimeHealthPolicy.Incident), (target.Release.Id, target.RuntimeHealth));
        Assert.Contains("connection refused", target.Incident?.Detail);
        var refused = deploy.Rollback("demo", "production", approve: true, Owner);
        Assert.Equal(DeployOutcomeKind.Conflict, refused.Kind);
        Assert.Contains(r1.Version, refused.Error);
        // The older route no longer rolls back to it silently either.
        Assert.Equal(DeployOutcomeKind.Conflict, deploy.RollbackEnvironment("demo", "production", Owner).Kind);
        Assert.Null(environments.Claim("prod-host"));

        var accepted = deploy.Rollback("demo", "production", approve: true, Owner, acceptIncidentTarget: true);
        Assert.Equal((DeploymentStates.Queued, r1.Id), (accepted.Value!.State, accepted.Value.ReleaseId));
    }

    private static ProjectHealthState Incident(string environmentId, DateTimeOffset startedAt, string error)
    {
        var state = new ProjectHealthState();
        state.Checks[HealthCheckStore.Key(environmentId, "http")] = new HealthCheckState
        {
            OpenIncident = new HealthIncident("incident-1", environmentId, "http", startedAt, error, 3),
        };
        return state;
    }

    [Fact]
    public void Redeploy_AndRollbackToThePreviousRelease()
    {
        var (deploy, environments, _) = Build();
        var r1 = CreateRelease(deploy, Artifact('a'), Head());
        DeployThroughProduction(deploy, environments, r1, Owner);
        var r2 = CreateRelease(deploy, Artifact('b'), Commit("second"));
        DeployThroughProduction(deploy, environments, r2, Owner);

        // A production rollback by a non-approver waits for approval.
        var requested = deploy.Rollback("demo", "production", approve: false, Operator);
        Assert.Equal(DeploymentStates.AwaitingApproval, requested.Value!.State);
        Assert.Equal((r1.Id, DeploymentTriggers.Rollback), (requested.Value.ReleaseId, requested.Value.Trigger));
        Assert.Equal(DeployOutcomeKind.Conflict, deploy.Rollback("demo", "production", approve: true, Owner).Kind);
        var approved = deploy.Approve("demo", requested.Value.Id, Owner);
        Assert.Equal(DeploymentStates.Queued, approved.Value!.State);
        var job = environments.Claim("prod-host")!;
        Assert.True(job.IsRollback);
        Assert.Equal(Artifact('a'), job.Artifact);
        Assert.True(environments.Report("demo", job.Id, new(job.LeaseToken!, true, "health-ok")));
        deploy.SyncAfterHostCall("demo");

        var production = deploy.Status("demo")!.Single(item => item.Environment.Id == "production");
        Assert.Equal(r1.Id, production.CurrentRelease?.Id);
        Assert.Equal(r2.Id, production.NewerRelease?.Id);
        Assert.Equal(DeployOutcomeKind.Conflict, deploy.Rollback("demo", "production", approve: true, Owner).Kind);

        // Staging redeploys its current release without approval.
        var redeploy = deploy.Redeploy("demo", "stage", approve: false, Operator);
        Assert.Equal((DeploymentStates.Queued, r2.Id, DeploymentTriggers.Redeploy),
            (redeploy.Value!.State, redeploy.Value.ReleaseId, redeploy.Value.Trigger));
        Assert.Equal(DeployOutcomeKind.Conflict, deploy.Redeploy("demo", "stage", approve: false, Operator).Kind);
        Assert.Equal(Artifact('b'), environments.Claim("stage-host")!.Artifact);
    }

    [Fact]
    public void Rollback_started_during_an_incident_links_its_result_to_the_card()
    {
        var (deploy, environments, store) = Build();
        var first = CreateRelease(deploy, Artifact('a'), Head());
        DeployThroughProduction(deploy, environments, first, Owner);
        var second = CreateRelease(deploy, Artifact('b'), Commit("second"));
        DeployThroughProduction(deploy, environments, second, Owner);
        var (actions, card, timeline) = OpenIncident("production");
        var linked = new DeployService(environments, store, _git!, _scanner!, _clock,
            NullLogger<DeployService>.Instance, null, incidentActions: actions);

        var rollback = linked.Rollback("demo", "production", approve: true, Owner).Value!;
        var record = store.ReadDeployments("demo").Single(item => item.Id == rollback.Id);
        Assert.Equal(("incident-production", card.Id), (record.IncidentId, record.IncidentCardId));
        var job = environments.Claim("prod-host")!;
        Assert.True(environments.Report("demo", job.Id, new(job.LeaseToken!, true, "health-ok")));
        linked.SyncAfterHostCall("demo");
        Assert.Equal("incident-production", store.ReadDeployments("demo")
            .Single(item => item.Id == rollback.Id).IncidentId);
        Assert.Contains(timeline.ReadAll(card.FolderPath), entry => entry.Summary.Contains("rollback")
            && entry.Summary.Contains("succeeded") && entry.Summary.Contains(first.Version)
            && entry.Actor == Owner.Id);
    }

    [Fact]
    public void ProductionFailureCards_ListCardsSinceTheLastHealthyRelease_AndTitleFailedRollbacks()
    {
        // F15: release 2 never reached Production, release 3 failed its health
        // check there and the automatic rollback to release 1 failed as well.
        var (_, environments, store) = Build();
        var deploy = WithFailureCards(environments, store);
        var first = Head();
        Card("DEMO-1", first);
        var r1 = CreateRelease(deploy, Artifact('a'), first);
        DeployThroughProduction(deploy, environments, r1, Owner);
        var second = Commit("second");
        Card("DEMO-2", second);
        CreateRelease(deploy, Artifact('b'), second);
        Report(deploy, environments, "stage-host", healthy: true);
        var third = Commit("third");
        Card("DEMO-3", third);
        var r3 = CreateRelease(deploy, Artifact('c'), third);
        Report(deploy, environments, "stage-host", healthy: true);
        var waiting = deploy.Deployments("demo", "production")!.First(item =>
            item.ReleaseId == r3.Id && item.State == DeploymentStates.AwaitingApproval);
        Assert.Equal(DeployOutcomeKind.Ok, deploy.Approve("demo", waiting.Id, Owner).Kind);
        Report(deploy, environments, "prod-host", healthy: false, evidence: DeployEvidence.HealthFailed);
        var rollback = environments.Claim("prod-host")!;
        Assert.True(rollback.IsRollback);
        Assert.True(environments.Report("demo", rollback.Id, ReportJob(rollback, healthy: false)));
        deploy.SyncAfterHostCall("demo");

        var failures = _scanner!.ScanWatchPathRaw(_watch)
            .Where(item => item.Id.StartsWith("production-deploy-failed-", StringComparison.Ordinal))
            .ToDictionary(item => item.Id, StringComparer.Ordinal);
        Assert.Equal(2, failures.Count);
        var deployCard = failures["production-deploy-failed-" + waiting.Id];
        Assert.Equal($"Investigate Production deployment of release {r3.Version}", deployCard.Title);
        var deployPrompt = File.ReadAllText(Path.Combine(deployCard.FolderPath, "prompt.md"));
        Assert.Contains($"Last healthy release in Production: {r1.Version}", deployPrompt);
        Assert.Contains($"Cards added since {r1.Version}: DEMO-2, DEMO-3", deployPrompt);
        var rollbackCard = failures["production-deploy-failed-" + rollback.Id];
        Assert.Equal($"Rollback to release {r1.Version} failed in Production", rollbackCard.Title);
        Assert.Contains($"Failure card: `production-deploy-failed-{waiting.Id}`",
            File.ReadAllText(Path.Combine(rollbackCard.FolderPath, "prompt.md")));
    }

    [Fact]
    public void Cancel_StopsQueuedWork_AndAbortsWorkTheHostRuns()
    {
        var (deploy, environments, _) = Build();
        var release = CreateRelease(deploy, Artifact('a'), Head());
        var staging = Assert.Single(deploy.Deployments("demo", "stage")!);
        var cancelled = deploy.Cancel("demo", staging.Id, Operator);
        Assert.Equal(DeployOutcomeKind.Ok, cancelled.Kind);
        Assert.Equal(DeploymentStates.Cancelled, cancelled.Value!.State);
        Assert.All(cancelled.Value.Steps, step => Assert.Equal(DeploymentStates.Cancelled, step.State));
        Assert.Null(environments.Claim("stage-host"));
        Assert.Equal("cancelled", environments.Read("demo")!.Promotions.Single().Status);
        Assert.Equal(DeployOutcomeKind.Conflict, deploy.Cancel("demo", staging.Id, Operator).Kind);

        // The cancelled release can start again. Once a host claims it, a
        // cancel aborts the run and revokes the host's lease.
        Assert.Equal(release.Id, CreateRelease(deploy, Artifact('a'), release.CommitSha).Id);
        var job = environments.Claim("stage-host")!;
        Assert.Equal("stage", job.EnvironmentId);
        var running = deploy.Deployments("demo", "stage")!.First();
        Assert.Equal(DeploymentStates.Running, running.State);
        var aborted = deploy.Cancel("demo", running.Id, Operator);
        Assert.Equal(DeployOutcomeKind.Ok, aborted.Kind);
        Assert.Equal(DeploymentStates.Cancelled, aborted.Value!.State);
        Assert.False(environments.Report("demo", job.Id, new(job.LeaseToken!, true, "health-ok")));
        Assert.Contains(deploy.Log("demo", running.Id, null)!.Lines,
            line => line.Message == "Aborted by operator while deploy host stage-host was running it.");
        Assert.Equal("deployment-aborted", deploy.Audit("demo")![0].Action);
        Assert.Equal(EnvironmentHealth.Unhealthy, deploy.Status("demo")![0].Health);
    }

    [Fact]
    public void EveryChange_LeavesAnAuditEntry()
    {
        var (deploy, environments, _) = Build();
        var release = CreateRelease(deploy, Artifact('a'), Head());
        DeployThroughProduction(deploy, environments, release, Owner);
        var waiting = deploy.Redeploy("demo", "production", approve: false, Operator).Value!;
        deploy.Cancel("demo", waiting.Id, Operator);

        var actions = deploy.Audit("demo")!.Reverse().Select(item => (item.Action, item.Actor)).ToArray();
        Assert.Equal(
            [
                ("release-created", "release-gate"),
                ("deployment-queued", "release-gate"),
                ("deployment-started", "stage-host"),
                ("deployment-succeeded", "stage-host"),
                ("approval-requested", DeploymentReconciler.LifecycleActor),
                ("deployment-approved", "owner"),
                ("deployment-started", "prod-host"),
                ("deployment-succeeded", "prod-host"),
                ("approval-requested", "operator"),
                ("deployment-cancelled", "operator"),
            ],
            actions);
    }

    [Fact]
    public void TwoReleasesWaitingForProduction_ApprovingTheNewer_SupersedesTheOlder()
    {
        var (deploy, environments, _) = Build();
        var r1 = CreateRelease(deploy, Artifact('a'), Head());
        Report(deploy, environments, "stage-host", healthy: true);
        var r2 = CreateRelease(deploy, Artifact('b'), Commit("second"));
        Report(deploy, environments, "stage-host", healthy: true);
        var waiting = deploy.Deployments("demo", "production")!;
        Assert.Equal([r2.Id, r1.Id], waiting.Select(item => item.ReleaseId));
        Assert.All(waiting, item => Assert.Equal(DeploymentStates.AwaitingApproval, item.State));

        Assert.Equal(DeployOutcomeKind.Ok, deploy.Approve("demo", waiting[0].Id, Owner).Kind);
        var older = deploy.DeploymentById("demo", waiting[1].Id)!;
        Assert.Equal(DeploymentStates.Cancelled, older.State);
        Assert.Contains(deploy.Log("demo", older.Id, null)!.Lines,
            line => line.Message == $"Superseded by release {r2.Version} (deploy) queued by owner.");
        Assert.Contains(environments.Read("demo")!.Promotions, item => item.Artifact == Artifact('a') && item.Status == "rejected");

        // Neither the deploy route nor the AGT-3176 promotion route brings the older release back.
        Assert.Equal(DeployOutcomeKind.Conflict, deploy.Approve("demo", older.Id, Owner).Kind);
        Assert.Equal(DeployOutcomeKind.Conflict, deploy.DecidePromotion("demo", Artifact('a'), true, Owner).Kind);
        var queued = environments.Claim("prod-host")!;
        Assert.Equal(Artifact('b'), queued.Artifact);
        Assert.True(environments.Report("demo", queued.Id, new(queued.LeaseToken!, true, "health-ok")));
        var backwards = deploy.RequestDeployment("demo", r1.Id, new("production", Approve: true), Owner);
        Assert.Equal(DeployOutcomeKind.Conflict, backwards.Kind);
        Assert.Contains("Use rollback", backwards.Error);
        Assert.Equal(r2.Id, deploy.Status("demo")!.Single(item => item.Environment.Id == "production").CurrentRelease?.Id);
        Assert.Null(environments.Claim("prod-host"));
    }

    [Fact]
    public void TwoReleasesWaitingForProduction_ApprovingTheOlder_HoldsTheNewerUntilItFinished()
    {
        var (deploy, environments, _) = Build();
        var r1 = CreateRelease(deploy, Artifact('a'), Head());
        Report(deploy, environments, "stage-host", healthy: true);
        var r2 = CreateRelease(deploy, Artifact('b'), Commit("second"));
        Report(deploy, environments, "stage-host", healthy: true);
        var waiting = deploy.Deployments("demo", "production")!.ToDictionary(item => item.ReleaseId, item => item.Id);

        Assert.Equal(DeployOutcomeKind.Ok, deploy.Approve("demo", waiting[r1.Id], Owner).Kind);
        Assert.Equal(DeploymentStates.AwaitingApproval, deploy.DeploymentById("demo", waiting[r2.Id])!.State);
        var refused = deploy.Approve("demo", waiting[r2.Id], Owner);
        Assert.Equal(DeployOutcomeKind.Conflict, refused.Kind);
        Assert.Contains("Wait until", refused.Error);
        Assert.Equal(DeployOutcomeKind.Conflict, deploy.DecidePromotion("demo", Artifact('b'), true, Owner).Kind);

        Report(deploy, environments, "prod-host", healthy: true);
        Assert.Equal(DeployOutcomeKind.Ok, deploy.DecidePromotion("demo", Artifact('b'), true, Owner).Kind);
        Report(deploy, environments, "prod-host", healthy: true);
        var production = deploy.Status("demo")!.Single(item => item.Environment.Id == "production");
        Assert.Equal(r2.Id, production.CurrentRelease?.Id);
        Assert.Equal([DeploymentStates.Succeeded, DeploymentStates.Succeeded],
            deploy.Deployments("demo", "production")!.Select(item => item.State));
    }

    [Fact]
    public void LostHost_FailsTheRunAfterItsClaimExpires_AndLogsEachReclaim()
    {
        var (deploy, environments, _) = Build();
        var release = CreateRelease(deploy, Artifact('a'), Head());
        var first = environments.Claim("stage-host")!;
        deploy.SyncAfterHostCall("demo");
        var run = Assert.Single(deploy.Deployments("demo", "stage")!);
        Assert.Equal(DeploymentStates.Running, run.State);

        // Within the lease the host gets no second job; after it, the
        // restarted host claims its own job again with a new lease.
        _clock.Advance(TimeSpan.FromMinutes(4));
        Assert.Null(environments.Claim("stage-host"));
        _clock.Advance(TimeSpan.FromMinutes(2));
        var second = environments.Claim("stage-host")!;
        deploy.SyncAfterHostCall("demo");
        Assert.Equal((first.Id, 2), (second.Id, second.Claims));
        Assert.False(environments.Report("demo", first.Id, new(first.LeaseToken!, true, "health-ok")));
        Assert.Contains(deploy.Log("demo", run.Id, null)!.Lines,
            line => line.Message == "Deploy host stage-host claimed the job again after its lease expired (claim 2).");
        Assert.Contains(deploy.Audit("demo")!, item => item.Action == "deployment-reclaimed");

        _clock.Advance(ProjectEnvironmentService.HostLostAfter);
        run = Assert.Single(deploy.Deployments("demo", "stage")!);
        Assert.Equal(DeploymentStates.Failed, run.State);
        Assert.Equal(_clock.GetUtcNow().UtcDateTime, run.FinishedAtUtc);
        Assert.Contains(deploy.Log("demo", run.Id, null)!.Lines, line => line.Message.Contains("host-lost"));
        Assert.Equal(EnvironmentHealth.Unhealthy, deploy.Status("demo")![0].Health);
        Assert.False(environments.Report("demo", second.Id, new(second.LeaseToken!, true, "health-ok")));
        Assert.Null(environments.Claim("stage-host"));
        Assert.Equal("failed", environments.Read("demo")!.Promotions.Single().Status);

        // The environment is free again: the release can start over.
        Assert.Equal(release.Id, CreateRelease(deploy, Artifact('a'), release.CommitSha).Id);
        Assert.NotEqual(first.Id, environments.Claim("stage-host")!.Id);
    }

    [Fact]
    public void FailedDeploy_WithANewerJobQueued_GetsNoAutomaticRollbackBehindIt()
    {
        var (deploy, environments, _) = Build();
        CreateRelease(deploy, Artifact('a'), Head());
        Report(deploy, environments, "stage-host", healthy: true);
        CreateRelease(deploy, Artifact('b'), Commit("second"));
        var r3 = CreateRelease(deploy, Artifact('c'), Commit("third"));

        Report(deploy, environments, "stage-host", healthy: false);
        var next = environments.Claim("stage-host")!;
        Assert.Equal((Artifact('c'), false), (next.Artifact, next.IsRollback));
        Assert.True(environments.Report("demo", next.Id, new(next.LeaseToken!, true, "health-ok")));
        Assert.Null(environments.Claim("stage-host"));
        Assert.Equal(r3.Id, deploy.Status("demo")![0].CurrentRelease?.Id);
    }

    [Fact]
    public void ReportAfterTheLease_RequiresAReclaimedToken()
    {
        var (deploy, environments, _) = Build();
        CreateRelease(deploy, Artifact('a'), Head());
        var job = environments.Claim("stage-host")!;
        _clock.Advance(TimeSpan.FromMinutes(8));
        var reclaimed = environments.Claim("stage-host")!;
        Assert.Equal(job.Id, reclaimed.Id);
        Assert.NotEqual(job.LeaseToken, reclaimed.LeaseToken);
        Assert.False(environments.Report("demo", job.Id, new(job.LeaseToken!, true, "health-ok")));
        Assert.True(environments.Report("demo", reclaimed.Id, new(reclaimed.LeaseToken!, true, "health-ok")));
        deploy.SyncAfterHostCall("demo");
        Assert.Equal(DeploymentStates.Succeeded, deploy.Deployments("demo", "stage")!.Single().State);
    }

    [Fact]
    public void RunningProductionDeployment_IsAbortedOnlyByAnApprover()
    {
        var (deploy, environments, _) = Build();
        CreateRelease(deploy, Artifact('a'), Head());
        Report(deploy, environments, "stage-host", healthy: true);
        var waiting = Assert.Single(deploy.Deployments("demo", "production")!);

        // Closing the pending promotion is an approval decision.
        Assert.Equal(DeployOutcomeKind.Forbidden, deploy.Cancel("demo", waiting.Id, Operator).Kind);
        Assert.Equal("pending", environments.Read("demo")!.Promotions.Single().Status);
        Assert.Equal(DeployOutcomeKind.Ok, deploy.Approve("demo", waiting.Id, Owner).Kind);
        var job = environments.Claim("prod-host")!;
        deploy.SyncAfterHostCall("demo");

        var refused = deploy.Cancel("demo", waiting.Id, Operator);
        Assert.Equal(DeployOutcomeKind.Forbidden, refused.Kind);
        Assert.Contains("Aborting a running Production deployment", refused.Error);
        var aborted = deploy.Cancel("demo", waiting.Id, Owner);
        Assert.Equal(DeploymentStates.Cancelled, aborted.Value!.State);
        Assert.False(environments.Report("demo", job.Id, new(job.LeaseToken!, true, "health-ok")));
        Assert.Equal("cancelled", environments.Read("demo")!.Promotions.Single().Status);
        Assert.Null(environments.Claim("prod-host"));
    }
}
