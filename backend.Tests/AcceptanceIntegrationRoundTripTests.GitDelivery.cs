extern alias EngineAssembly;

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using AgentStudio.TestSupport;
using AgentStudio.Watcher;
using Contract = AgentStudio.TaskServer.Contracts;
using EngineOperatorLoop = EngineAssembly::AgentStudio.OrchestratorEngine.AiOperatorDecisionLoop;

using Xunit;

namespace AgentStudio.Tests;

public sealed partial class AcceptanceIntegrationRoundTripTests
{
    [Fact]
    public async Task AcceptRemoteDelivery_UsesConfiguredPullRequestStrategy_AndReturnsToReview()
    {
        var deliverySha = PublishDelivery("pull-request.txt", "review handoff\n");
        var deps = Build(deliverySha, IntegrationStrategies.PullRequest);

        var outcome = await deps.Transitions.MoveAsync(Slug, TaskStates.Completed, _watchPath);

        Assert.Equal(MoveJobStatus.IntegrationFailed, outcome.Status);
        Assert.NotEqual(0, Git(_repo, "merge-base", "--is-ancestor", deliverySha, GitService.IntegrationLaneRef("develop")).Code);

        var reviewed = deps.Scanner.FindJob(Slug, _watchPath);
        Assert.NotNull(reviewed);
        Assert.Equal(TaskStates.HumanReview, reviewed!.State);
        Assert.Null(reviewed.Phase);
        Assert.Contains(reviewed.Tags, IntegrationStatuses.IsPendingTag);

        var mergeStep = deps.Pipeline.Read(reviewed.FolderPath)?.Steps.LastOrDefault(
            step => step.StepId == PipelineCatalogue.MergeIntoDevelopStepId);
        Assert.NotNull(mergeStep);
        Assert.Equal(PipelineStepStatus.Pending, mergeStep!.Status);

        var integration = deps.Integration.BuildLookup([reviewed])[reviewed.TaskKey];
        Assert.Equal(IntegrationStatuses.Pending, integration.Status);
        Assert.DoesNotContain(
            deps.Timeline.ReadAll(reviewed.FolderPath),
            entry => entry.Kind == TimelineEventKinds.IntegrationFailed);
    }

    [Fact]
    public async Task AcceptRemoteDelivery_WithConflict_LeavesVisibleConflictAndRecoveryHint()
    {
        var deliverySha = PublishDelivery("shared.txt", "delivery version\n");
        RunGit(_repo, "checkout", "-q", "-b", "develop", "origin/develop");
        File.WriteAllText(Path.Combine(_repo, "shared.txt"), "develop version\n");
        RunGit(_repo, "add", "shared.txt");
        RunGit(_repo, "commit", "-q", "-m", "develop edits shared");
        // AGT-2996: the integration lane follows origin, so the conflicting
        // develop commit must be published for the conflict to be real.
        RunGit(_repo, "push", "-q", "origin", "develop");
        var developBefore = Git(_repo, "rev-parse", "develop").Out.Trim();
        var deps = Build(deliverySha);
        var delivery = deps.Scanner.FindJob(Slug, _watchPath)!;
        var coordinator = new RemoteDeliveryIntegrationCoordinator(
            deps.Merge,
            deps.Scanner,
            deps.Provenance,
            deps.Pipeline,
            deps.Timeline,
            AgentRounds(deps),
            NullLogger<RemoteDeliveryIntegrationCoordinator>.Instance,
            deps.Authority);
        var immediate = await coordinator.EnqueueAsync(new RemoteDeliveryIntegrationRequest(
            Project,
            Slug,
            delivery.FolderPath,
            _watchPath,
            "develop",
            IntegrationStrategies.DirectMerge,
            PipelineTypes.Task,
            DateTimeOffset.UtcNow,
            // The card waits in Human Review. The queue takes a delivery from
            // there only as a retry that names this lane (AGT-5487).
            CatalogRetrySourceLane: TaskStates.HumanReview));
        Assert.Equal(MergeIntoIntegrationOutcome.AgentRoundRequired, immediate.Outcome);

        var outcome = await deps.Transitions.MoveAsync(Slug, TaskStates.Completed, _watchPath);

        Assert.Equal(MoveJobStatus.IntegrationFailed, outcome.Status);
        Assert.Equal(developBefore, Git(_repo, "rev-parse", "develop").Out.Trim());
        var reviewed = deps.Scanner.FindJob(Slug, _watchPath);
        Assert.NotNull(reviewed);
        Assert.Equal(TaskStates.HumanReview, reviewed!.State);
        Assert.Null(reviewed.Phase);
        Assert.Contains(
            reviewed.Tags,
            IntegrationStatuses.IsPendingTag);

        var mergeStep = deps.Pipeline.Read(reviewed.FolderPath)?.Steps.LastOrDefault(
            step => step.StepId == PipelineCatalogue.MergeIntoDevelopStepId);
        Assert.NotNull(mergeStep);
        Assert.Equal(PipelineStepStatus.Failed, mergeStep!.Status);
        Assert.Equal("agent-round-required", mergeStep.Verdict);
        Assert.Equal(
            AcceptedIntegrationFailureCodes.DeliveryAttributionAmbiguous,
            mergeStep.FailureCode);
        Assert.Contains("shared.txt", mergeStep.VerdictSummary);

        var integration = deps.Integration.BuildLookup([reviewed])[reviewed.TaskKey];
        Assert.Equal(IntegrationStatuses.ConflictSkipped, integration.Status);
        Assert.NotNull(integration.Failure?.ConflictReport);
        Assert.Equal(["shared.txt"], integration.Failure!.ConflictReport!.ConflictedFiles);
        Assert.StartsWith(
            "Merge into develop conflicted (direct merge, mechanical merge and rebase fallback all failed)",
            integration.Detail,
            StringComparison.Ordinal);
        Assert.Equal(3, integration.Detail!.Split('\n').Length);
        Assert.Contains("shared.txt", integration.Detail, StringComparison.Ordinal);
        Assert.DoesNotContain("hint:", integration.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            deps.Timeline.ReadAll(reviewed.FolderPath),
            entry => entry.Kind == TimelineEventKinds.IntegrationFailed);
    }

    [Fact]
    public async Task BackgroundAccept_DoesNotQueuePendingIntegration()
    {
        var deliverySha = PublishDelivery("background.txt", "remote work\n");
        var deps = Build(deliverySha, backgroundIntegration: true);

        var outcome = await deps.Transitions.MoveAsync(Slug, TaskStates.Completed, _watchPath);

        Assert.Equal(MoveJobStatus.IntegrationFailed, outcome.Status);
        var reviewed = deps.Scanner.FindJob(Slug, _watchPath);
        Assert.NotNull(reviewed);
        Assert.Equal(TaskStates.HumanReview, reviewed!.State);
        Assert.Null(reviewed.Phase);
        Assert.Contains(reviewed.Tags, IntegrationStatuses.IsPendingTag);
        Assert.DoesNotContain(
            deps.Timeline.ReadAll(reviewed.FolderPath),
            entry => entry.Kind == TimelineEventKinds.IntegrationPendingWarning);
        Assert.NotNull(deps.AcceptedQueue);
        Assert.False(deps.AcceptedQueue!.Reader.TryRead(out _));
    }

    [Fact]
    public async Task AcceptOutOfBandIntegratedCard_RequiresVerificationBeforeCompletion()
    {
        var deliverySha = PublishDelivery("out-of-band.txt", "already integrated\n");
        RunGit(_repo, "checkout", "-q", "-b", "develop", "origin/develop");
        RunGit(_repo, "merge", "-q", "--no-ff", "--no-edit", deliverySha);
        RunGit(_repo, "checkout", "-q", "main");
        var deps = Build(deliverySha, backgroundIntegration: true);

        var reviewed = deps.Scanner.FindJob(Slug, _watchPath)!;
        var statusBeforeAccept = deps.Integration.BuildLookup([reviewed])[reviewed.TaskKey];
        // AGT-2849: the out-of-band merge is local only, so it reads
        // merged-locally; the out-of-band merge still needs exact-tree gate
        // evidence before acceptance can complete the card.
        Assert.Equal(IntegrationStatuses.MergedLocally, statusBeforeAccept.Status);
        Assert.Equal(IntegrationVerificationStates.Unverified, statusBeforeAccept.Verification?.State);

        var accepted = await deps.Transitions.MoveAsync(Slug, TaskStates.Completed, _watchPath);

        Assert.Equal(MoveJobStatus.IntegrationFailed, accepted.Status);
        var stillReviewed = deps.Scanner.FindJob(Slug, _watchPath);
        Assert.NotNull(stillReviewed);
        Assert.Equal(TaskStates.HumanReview, stillReviewed!.State);
        Assert.False(deps.AcceptedQueue!.Reader.TryRead(out _));
        var mergeStep = deps.Pipeline.Read(stillReviewed.FolderPath)?.Steps.LastOrDefault(
            step => step.StepId == PipelineCatalogue.MergeIntoDevelopStepId);
        Assert.NotNull(mergeStep);
        Assert.Equal(PipelineStepStatus.Pending, mergeStep!.Status);
        Assert.DoesNotContain(
            deps.Timeline.ReadAll(stillReviewed.FolderPath),
            entry => entry.Kind == TimelineEventKinds.IntegrationSucceeded
                     && entry.Details?.GetValueOrDefault("outcome") == "AlreadyMerged");
    }

    [Fact]
    public async Task AcceptMainOnlyProject_WithoutExplicitIntegrationBranch_DoesNotIntegrate()
    {
        var deliverySha = PublishDelivery("main-only-delivery.txt", "remote work\n");
        RunGit(_repo, "push", "-q", "origin", "--delete", "develop");
        var gate = new CountingBuildTestGateRunner();
        var deps = Build(
            deliverySha,
            gateRunner: gate,
            configureIntegrationBranch: false,
            recordedIntegrationBranch: "refs/heads/develop");

        var reviewed = deps.Scanner.FindJob(Slug, _watchPath)!;
        var before = deps.Integration.BuildLookup([reviewed])[reviewed.TaskKey];
        Assert.Equal("main", before.IntegrationBranch);
        Assert.Equal(IntegrationStatuses.Pending, before.Status);

        var accepted = await deps.Transitions.MoveAsync(Slug, TaskStates.Completed, _watchPath);

        Assert.Equal(MoveJobStatus.IntegrationFailed, accepted.Status);
        Assert.NotEqual(0, Git(_repo, "merge-base", "--is-ancestor", deliverySha, "main").Code);
        Assert.Equal(0, gate.Invocations);
        var stillReviewed = deps.Scanner.FindJob(Slug, _watchPath)!;
        Assert.Equal(TaskStates.HumanReview, stillReviewed.State);
        var mergeStep = deps.Pipeline.Read(stillReviewed.FolderPath)?.Steps.LastOrDefault(
            step => step.StepId == PipelineCatalogue.MergeIntoDevelopStepId);
        Assert.NotNull(mergeStep);
        Assert.Equal(PipelineStepStatus.Pending, mergeStep!.Status);
    }

    [Fact]
    public async Task AcceptAlreadyIntegratedMainOnlyCard_RequiresVerificationBeforeCompletion()
    {
        var deliverySha = PublishDelivery("main-only-integrated.txt", "already integrated\n");
        RunGit(_repo, "merge", "-q", "--no-ff", "--no-edit", deliverySha);
        RunGit(_repo, "push", "-q", "origin", "--delete", "develop");
        var gate = new CountingBuildTestGateRunner();
        var deps = Build(
            deliverySha,
            backgroundIntegration: true,
            gateRunner: gate,
            configureIntegrationBranch: false,
            recordedIntegrationBranch: "refs/heads/develop");

        var reviewed = deps.Scanner.FindJob(Slug, _watchPath)!;
        var before = deps.Integration.BuildLookup([reviewed])[reviewed.TaskKey];
        // AGT-2849: merged into the local main, not pushed.
        Assert.Equal(IntegrationStatuses.MergedLocally, before.Status);
        Assert.Equal("main", before.IntegrationBranch);
        Assert.Equal(IntegrationVerificationStates.Unverified, before.Verification?.State);

        var accepted = await deps.Transitions.MoveAsync(Slug, TaskStates.Completed, _watchPath);

        Assert.Equal(MoveJobStatus.IntegrationFailed, accepted.Status);
        Assert.Equal(TaskStates.HumanReview, deps.Scanner.FindJob(Slug, _watchPath)?.State);
        Assert.False(deps.AcceptedQueue!.Reader.TryRead(out _));
        Assert.Equal(0, gate.Invocations);
        var mergeStep = deps.Pipeline.Read(
                deps.Scanner.FindJob(Slug, _watchPath)!.FolderPath)?.Steps.LastOrDefault(
            step => step.StepId == PipelineCatalogue.MergeIntoDevelopStepId);
        Assert.NotNull(mergeStep);
        Assert.Equal(PipelineStepStatus.Pending, mergeStep!.Status);
    }

    [Fact]
    public async Task AcceptOutOfBandIntegratedCard_WithStaleLocalIntegrationBranch_DoesNotFetchOrIntegrate()
    {
        var deliverySha = PublishDelivery("out-of-band-remote.txt", "already on origin\n");
        RunGit(_repo, "branch", "develop", "origin/develop");
        var staleLocalTip = Git(_repo, "rev-parse", "develop").Out.Trim();

        var integrator = Path.Combine(_tempDir, "integrator");
        RunGit(_tempDir, "clone", "-q", _origin, integrator);
        RunGit(integrator, "config", "user.email", "test@example.com");
        RunGit(integrator, "config", "user.name", "test");
        RunGit(integrator, "checkout", "-q", "-b", "develop", "origin/develop");
        RunGit(integrator, "merge", "-q", "--no-ff", "--no-edit", deliverySha);
        RunGit(integrator, "push", "-q", "origin", "develop");
        var remoteTip = Git(integrator, "rev-parse", "develop").Out.Trim();

        Assert.NotEqual(staleLocalTip, remoteTip);
        Assert.NotEqual(0, Git(_repo, "merge-base", "--is-ancestor", deliverySha, GitService.IntegrationLaneRef("develop")).Code);
        Assert.NotEqual(0, Git(_repo, "merge-base", "--is-ancestor", deliverySha, "origin/develop").Code);

        var gate = new CountingBuildTestGateRunner();
        var deps = Build(
            deliverySha,
            backgroundIntegration: true,
            gateRunner: gate);

        var accepted = await deps.Transitions.MoveAsync(Slug, TaskStates.Completed, _watchPath);

        Assert.Equal(MoveJobStatus.IntegrationFailed, accepted.Status);
        var stillReviewed = deps.Scanner.FindJob(Slug, _watchPath);
        Assert.NotNull(stillReviewed);
        Assert.Equal(TaskStates.HumanReview, stillReviewed!.State);
        Assert.False(deps.AcceptedQueue!.Reader.TryRead(out _));
        Assert.Equal(0, gate.Invocations);
        Assert.Equal(staleLocalTip, Git(_repo, "rev-parse", "develop").Out.Trim());
        Assert.NotEqual(remoteTip, Git(_repo, "rev-parse", "origin/develop").Out.Trim());
        var mergeStep = deps.Pipeline.Read(stillReviewed.FolderPath)?.Steps.LastOrDefault(
            step => step.StepId == PipelineCatalogue.MergeIntoDevelopStepId);
        Assert.NotNull(mergeStep);
        Assert.Equal(PipelineStepStatus.Pending, mergeStep!.Status);
    }

    [Fact]
    public async Task DivergedLane_SubjectlessLocalDeliveryPublishedToOrigin_StaysCompleted()
    {
        var deliverySha = PublishLocalDelivery("local-published.txt", "local delivery\n");
        var deps = Build(deliverySha, backgroundIntegration: true, writeReviewSubject: false);
        var reviewed = deps.Scanner.FindJob(Slug, _watchPath)!;
        Assert.Null(ReviewSubjectStore.Read(reviewed.FolderPath));
        var delivery = DeliveryRefResolver.Resolve(Slug, reviewed.FolderPath);
        Assert.Equal(DeliveryRefSource.LocalTaskFallback, delivery.Source);
        Assert.Null(delivery.ExpectedResultSha);
        File.WriteAllText(Path.Combine(reviewed.FolderPath, "status.md"), "# Status\n\n- Result: Success\n");
        Assert.Equal(MoveJobStatus.Success, deps.States.MoveJob(Slug, TaskStates.Completed, _watchPath).Status);

        RunGit(_repo, "checkout", "-q", "-b", "unpublished", "origin/develop");
        File.WriteAllText(Path.Combine(_repo, "unpublished.txt"), "another delivery\n");
        RunGit(_repo, "add", "-A");
        RunGit(_repo, "commit", "-q", "-m", "pending delivery");
        RunGit(_repo, "checkout", "-q", "-b", "lane-build", "origin/develop");
        RunGit(_repo, "merge", "-q", "--no-ff", "-m", "pending merge", "unpublished");
        var laneSha = Git(_repo, "rev-parse", "HEAD").Out.Trim();
        RunGit(_repo, "update-ref", GitService.IntegrationLaneRef("develop"), laneSha);
        RunGit(_repo, "checkout", "-q", "main");
        RunGit(_repo, "branch", "-D", "lane-build");

        RunGit(_repo, "checkout", "-q", "-b", "operator-candidate", "origin/develop");
        RunGit(_repo, "merge", "-q", "--no-ff", "-m", "published local delivery", deliverySha);
        RunGit(_repo, "push", "-q", "origin", "operator-candidate:develop");
        RunGit(_repo, "checkout", "-q", "main");

        var git = new GitService(NullLogger<GitService>.Instance, deps.Scanner, deps.Configuration);
        Assert.Equal(PublishedDeliveryContainment.Contained,
            git.CheckPublishedDelivery(_repo, "develop", deliverySha));
        var worker = new AcceptedIntegrationWorker(
            deps.AcceptedQueue!, deps.Merge, deps.Scanner, deps.Mutations, deps.Provenance,
            NullLogger<AcceptedIntegrationWorker>.Instance, deps.Transitions, deps.Timeline, git);
        var completed = deps.Scanner.FindJob(Slug, _watchPath)!;
        var result = await worker.ProcessAsync(new AcceptedIntegrationRequest(
            Project, Slug, completed.FolderPath, _watchPath, "develop", IntegrationStrategies.DirectMerge));

        Assert.Equal(AcceptedIntegrationFailureCodes.BranchSyncFailed, result.FailureCode);
        Assert.Equal(TaskStates.Completed, deps.Scanner.FindJob(Slug, _watchPath)!.State);
        Assert.Null(ReviewSubjectStore.Read(completed.FolderPath));
    }

    [Fact]
    public async Task Accept_WithDivergedLocalIntegrationBranch_DoesNotSynchronizeOrIntegrate()
    {
        var deliverySha = PublishDelivery("diverged-delivery.txt", "delivery\n");
        RunGit(_repo, "checkout", "-q", "-b", "develop", "origin/develop");
        File.WriteAllText(Path.Combine(_repo, "local-integration.txt"), "local\n");
        RunGit(_repo, "add", "-A");
        RunGit(_repo, "commit", "-q", "-m", "chore: local integration work");
        var localTip = Git(_repo, "rev-parse", "develop").Out.Trim();
        RunGit(_repo, "checkout", "-q", "main");

        var integrator = Path.Combine(_tempDir, "diverged-integrator");
        RunGit(_tempDir, "clone", "-q", _origin, integrator);
        RunGit(integrator, "config", "user.email", "test@example.com");
        RunGit(integrator, "config", "user.name", "test");
        RunGit(integrator, "checkout", "-q", "-b", "develop", "origin/develop");
        File.WriteAllText(Path.Combine(integrator, "remote-integration.txt"), "remote\n");
        RunGit(integrator, "add", "-A");
        RunGit(integrator, "commit", "-q", "-m", "chore: remote integration work");
        RunGit(integrator, "push", "-q", "origin", "develop");

        var gate = new CountingBuildTestGateRunner();
        var deps = Build(
            deliverySha,
            backgroundIntegration: true,
            gateRunner: gate);

        var accepted = await deps.Transitions.MoveAsync(Slug, TaskStates.Completed, _watchPath);

        Assert.Equal(MoveJobStatus.IntegrationFailed, accepted.Status);
        Assert.Contains("Acceptance does not integrate deliveries", accepted.Message, StringComparison.Ordinal);
        var apiResult = TaskEndpointHelpers.MoveResult(accepted);
        Assert.Equal(
            StatusCodes.Status409Conflict,
            Assert.IsAssignableFrom<IStatusCodeHttpResult>(apiResult).StatusCode);
        var reviewed = deps.Scanner.FindJob(Slug, _watchPath);
        Assert.NotNull(reviewed);
        Assert.Equal(TaskStates.HumanReview, reviewed!.State);
        Assert.Null(reviewed.Phase);
        Assert.False(deps.AcceptedQueue!.Reader.TryRead(out _));
        Assert.Equal(0, gate.Invocations);
        Assert.Equal(localTip, Git(_repo, "rev-parse", "develop").Out.Trim());

        var mergeStep = deps.Pipeline.Read(reviewed.FolderPath)?.Steps.LastOrDefault(
            step => step.StepId == PipelineCatalogue.MergeIntoDevelopStepId);
        Assert.NotNull(mergeStep);
        Assert.Equal(PipelineStepStatus.Pending, mergeStep!.Status);
        var integration = deps.Integration.BuildLookup([reviewed])[reviewed.TaskKey];
        Assert.Equal(IntegrationStatuses.Pending, integration.Status);
        Assert.DoesNotContain(
            deps.Timeline.ReadAll(reviewed.FolderPath),
            entry => entry.Kind == TimelineEventKinds.IntegrationFailed);
    }

    [Fact]
    public async Task AcceptedIntegrationWorker_Shutdown_DrainsActiveMergeGate()
    {
        var deliverySha = PublishDelivery("worker-drain.txt", "remote work\n");
        var gate = new BlockingBuildTestGateRunner(new BuildTestGateResult(
            BuildTestGateVerdict.Fail,
            1,
            20,
            "CS0103: the merge does not compile",
            "backend build exit 1",
            true,
            false));
        var deps = Build(
            deliverySha,
            backgroundIntegration: true,
            gateRunner: gate);
        var reviewed = deps.Scanner.FindJob(Slug, _watchPath)!;
        deps.Mutations.SetJobPhase(reviewed.FolderPath, LifecyclePhases.Integrating);
        Assert.True(deps.AcceptedQueue!.Enqueue(new AcceptedIntegrationRequest(
            Project,
            Slug,
            reviewed.FolderPath,
            _watchPath,
            "develop",
            IntegrationStrategies.DirectMerge)));

        var worker = new AcceptedIntegrationWorker(
            deps.AcceptedQueue!,
            deps.Merge,
            deps.Scanner,
            deps.Mutations,
            deps.Provenance,
            NullLogger<AcceptedIntegrationWorker>.Instance,
            deps.Transitions,
            deps.Timeline);
        await worker.StartAsync(CancellationToken.None);
        await gate.Entered.WaitAsync(AsyncTestDeadline);
        Assert.True(deps.Merge.IsMergeGateBusy);

        using var factory = new TestHostFactory()
            .WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Test");
                builder.ConfigureAppConfiguration((_, config) =>
                {
                    config.AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["TaskRepository"] = _tempDir,
                        ["WatchPaths:0:Name"] = Project,
                        ["WatchPaths:0:Path"] = _watchPath,
                        ["WatchPaths:0:RootPath"] = _repo,
                        ["WatchPaths:0:RepositoryPath"] = _repo,
                    });
                });
                builder.ConfigureTestServices(services =>
                {
                    services.RemoveAll<IHostedService>();
                    services.RemoveAll<MergeIntoDevelopRunner>();
                    services.AddSingleton(deps.Merge);
                });
            });
        using var client = factory.CreateClient();
        Assert.Equal("gate-busy", await client.GetStringAsync("/healthz/drain"));

        var stopTask = worker.StopAsync(CancellationToken.None);
        await Task.Delay(100);
        Assert.False(stopTask.IsCompleted);
        Assert.True(deps.Merge.IsMergeGateBusy);

        gate.Release();
        await stopTask.WaitAsync(AsyncTestDeadline);
        Assert.False(deps.Merge.IsMergeGateBusy);
        Assert.Equal("idle", await client.GetStringAsync("/healthz/drain"));

        var completed = deps.Scanner.FindJob(Slug, _watchPath);
        Assert.NotNull(completed);
        Assert.Equal(TaskStates.HumanReview, completed!.State);
        Assert.Null(completed.Phase);
        var mergeStep = deps.Pipeline.Read(completed.FolderPath)?.Steps.LastOrDefault(
            step => step.StepId == PipelineCatalogue.MergeIntoDevelopStepId);
        Assert.NotNull(mergeStep);
        Assert.Equal(PipelineStepStatus.Failed, mergeStep!.Status);
        Assert.Equal("gate-failed", mergeStep.Verdict);
        worker.Dispose();
    }

    [Fact]
    public async Task ConflictRecoveryAction_QueuesFocusedSteerRoundOnExistingDelivery()
    {
        var deliverySha = PublishDelivery("shared.txt", "delivery version\n");
        RunGit(_repo, "checkout", "-q", "-b", "develop", "origin/develop");
        File.WriteAllText(Path.Combine(_repo, "shared.txt"), "develop version\n");
        RunGit(_repo, "add", "shared.txt");
        RunGit(_repo, "commit", "-q", "-m", "develop edits shared");
        var deps = Build(deliverySha);

        var conflicted = deps.Scanner.FindJob(Slug, _watchPath)!;
        deps.Pipeline.RecordStep(conflicted.FolderPath, new PipelineStepExecution
        {
            StepId = PipelineCatalogue.MergeIntoDevelopStepId,
            Kind = StepKind.Tool,
            Status = PipelineStepStatus.Failed,
            Verdict = "conflict",
            VerdictSummary = "Conflicted: shared.txt.",
            Reason = "Merge conflict in one file; merge aborted.",
            FailureCode = AcceptedIntegrationFailureCodes.MergeConflict,
        });

        var accepted = await deps.Transitions.MoveAsync(Slug, TaskStates.Completed, _watchPath);
        Assert.Equal(MoveJobStatus.IntegrationFailed, accepted.Status);
        Assert.Equal(TaskStates.HumanReview, deps.Scanner.FindJob(Slug, _watchPath)?.State);

        using var factory = new TestHostFactory()
            .WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Test");
                builder.ConfigureAppConfiguration((_, config) =>
                {
                    config.AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["TaskRepository"] = _tempDir,
                        ["WatchPaths:0:Name"] = Project,
                        ["WatchPaths:0:Path"] = _watchPath,
                        ["WatchPaths:0:RootPath"] = _repo,
                        ["WatchPaths:0:RepositoryPath"] = _repo,
                    });
                });
                builder.ConfigureTestServices(services => services.RemoveAll<IHostedService>());
            });
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");

        using var response = await client.PostAsync(
            $"/api/tasks/{Slug}/integration/rebase?watchPath={Uri.EscapeDataString(_watchPath)}",
            content: null);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("queued", body.RootElement.GetProperty("status").GetString());
        Assert.Equal(ContinueModes.Steer, body.RootElement.GetProperty("mode").GetString());
        Assert.Equal(DeliveryRef, body.RootElement.GetProperty("deliveryRef").GetString());
        Assert.Equal("develop", body.RootElement.GetProperty("integrationBranch").GetString());

        var readyFolder = Path.Combine(_watchPath, TaskStates.Ready, Slug);
        Assert.True(Directory.Exists(readyFolder));
        var intent = JsonSerializer.Deserialize<PendingIntent>(
            File.ReadAllText(Path.Combine(readyFolder, "pending-intent.json")),
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.NotNull(intent);
        Assert.Equal(ContinueModes.Steer, intent!.Mode);
        Assert.Equal(AcceptedIntegrationFailureCodes.MergeConflict, intent.SavedReason);
        Assert.Contains(DeliveryRef, intent.Prompt, StringComparison.Ordinal);
        Assert.Contains("merging 'origin/develop'", intent.Prompt, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            TimelineEventKinds.IntegrationRecoveryQueued,
            File.ReadAllText(TaskPaths.TimelineLog(readyFolder)));
        using var readyJson = JsonDocument.Parse(
            File.ReadAllText(Path.Combine(readyFolder, "task.json")));
        var supersededCommit = readyJson.RootElement
            .GetProperty("commits")
            .EnumerateArray()
            .Single();
        Assert.Equal(
            TaskCommitSupersession.PendingAttempt,
            supersededCommit.GetProperty("supersededByAttempt").GetString());
    }

    [Fact]
    public async Task SourceNeedsRebaseRecovery_QueuesFocusedSteerRound()
    {
        var deliverySha = PublishDelivery("behind-main.txt", "delivery version\n");
        var deps = Build(deliverySha);
        var job = deps.Scanner.FindJob(Slug, _watchPath)!;
        deps.Pipeline.RecordStep(job.FolderPath, new PipelineStepExecution
        {
            StepId = PipelineCatalogue.MergeIntoDevelopStepId,
            Kind = StepKind.Tool,
            Status = PipelineStepStatus.Failed,
            Verdict = "error",
            Reason = "Release source 'origin/result' must be rebased onto 'develop' before the full-suite gate.",
            FailureCode = AcceptedIntegrationFailureCodes.SourceNeedsRebase,
        });

        using var factory = new TestHostFactory()
            .WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Test");
                builder.ConfigureAppConfiguration((_, config) =>
                {
                    config.AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["TaskRepository"] = _tempDir,
                        ["WatchPaths:0:Name"] = Project,
                        ["WatchPaths:0:Path"] = _watchPath,
                        ["WatchPaths:0:RootPath"] = _repo,
                        ["WatchPaths:0:RepositoryPath"] = _repo,
                    });
                });
                builder.ConfigureTestServices(services => services.RemoveAll<IHostedService>());
            });
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");

        using var response = await client.PostAsync(
            $"/api/tasks/{Slug}/integration/rebase?watchPath={Uri.EscapeDataString(_watchPath)}",
            content: null);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var readyFolder = Path.Combine(_watchPath, TaskStates.Ready, Slug);
        var intent = JsonSerializer.Deserialize<PendingIntent>(
            File.ReadAllText(Path.Combine(readyFolder, "pending-intent.json")),
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Equal(AcceptedIntegrationFailureCodes.SourceNeedsRebase, intent?.SavedReason);
        Assert.Contains("merging 'origin/develop'", intent?.Prompt, StringComparison.OrdinalIgnoreCase);
    }
}
