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
    public async Task IntegrationTagMutation_NeverExposesTruncatedTaskJsonToConcurrentReader()
    {
        var folder = Path.Combine(_tempDir, "atomic-task-json");
        var path = Path.Combine(folder, "task.json");
        Directory.CreateDirectory(folder);
        File.WriteAllText(path, """{"id":"remote-delivery","tags":[]}""");

        var failures = new ConcurrentQueue<Exception>();
        using var started = new ManualResetEventSlim();
        var firstSuccessfulRead = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var successfulReadAfterWrites = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var reading = true;
        var writesCompleted = false;
        long successfulReads = 0;
        var reader = Task.Run(() =>
        {
            started.Set();
            while (Volatile.Read(ref reading))
            {
                try
                {
                    using var document = JsonDocument.Parse(File.ReadAllText(path));
                    Assert.Equal(Slug, document.RootElement.GetProperty("id").GetString());
                    Interlocked.Increment(ref successfulReads);
                    firstSuccessfulRead.TrySetResult();
                    if (Volatile.Read(ref writesCompleted))
                        successfulReadAfterWrites.TrySetResult();
                }
                catch (IOException ex) when (IsRetryableFileSharingViolation(ex))
                {
                    // Windows: a plain open that lands on the instant of the
                    // rename-with-replace can be refused with a sharing
                    // violation. That is OS behaviour, not a truncation: the
                    // invariant under test is that a reader that GETS the file
                    // never sees partial JSON, a foreign id, or a missing name.
                    // Only sharing/lock collisions retry; every other
                    // IOException (FileNotFound included) remains a failure.
                }
                catch (Exception ex)
                {
                    failures.Enqueue(ex);
                    if (!firstSuccessfulRead.TrySetException(ex))
                        successfulReadAfterWrites.TrySetException(ex);
                }
                // Consumer cadence: open, read, close, come back a moment later.
                // A reader re-opening the file back-to-back starves the single
                // rename on a saturated CPU and is not a pattern any task.json
                // consumer has.
                Thread.Sleep(1);
            }
        });
        started.Wait();
        try
        {
            await firstSuccessfulRead.Task.WaitAsync(AsyncTestDeadline);

            var tags = Enumerable.Range(0, 2_000).Select(i => $"integration:test-{i:D4}").ToArray();
            for (var i = 0; i < 100; i++)
            {
                TaskJsonFile.UpdateField(
                    folder,
                    "tags",
                    i % 2 == 0 ? tags : new[] { IntegrationStatuses.PendingTag },
                    NullLogger.Instance);
            }

            Volatile.Write(ref writesCompleted, true);
            await successfulReadAfterWrites.Task.WaitAsync(AsyncTestDeadline);
        }
        finally
        {
            Volatile.Write(ref reading, false);
            await reader.WaitAsync(AsyncTestDeadline);
        }

        Assert.Empty(failures);
        Assert.True(Interlocked.Read(ref successfulReads) >= 2);
        using var finalDocument = JsonDocument.Parse(File.ReadAllText(path));
        Assert.Equal(Slug, finalDocument.RootElement.GetProperty("id").GetString());
        Assert.Equal(
            [IntegrationStatuses.PendingTag],
            finalDocument.RootElement.GetProperty("tags")
                .EnumerateArray()
                .Select(tag => tag.GetString()));
    }

    [Fact]
    public async Task PersistedPendingPush_RecoversAutoReviewCard_WithAutoPushNever_AndReleasesBatch()
    {
        var deliverySha = PublishDelivery("pending-push-restart.txt", "approved delivery\n");
        var markerRoot = Path.Combine(_tempDir, "pending-pushes");
        var reservations = new BatchIntegrationReservationService(markerRoot);
        var lostQueue = new IntegrationPushQueue();
        var deps = Build(deliverySha, pushQueue: lostQueue,
            initialState: TaskStates.AutoReview, reservations: reservations);
        var folder = deps.Scanner.FindJob(Slug, _watchPath)!.FolderPath;
        var merged = await deps.Merge.RunAsync(Project, Slug, folder, _watchPath,
            "develop", CancellationToken.None, IntegrationStrategies.DirectMerge,
            PipelineTypes.Task);
        Assert.Equal(MergeIntoIntegrationOutcome.Merged, merged.Outcome);
        Assert.True(lostQueue.Reader.TryRead(out _));
        Assert.NotNull(reservations.GetWait(Project));

        var restarted = new BatchIntegrationReservationService(markerRoot);
        var waitingBatch = restarted.AcquireBatchAsync(Project, CancellationToken.None);
        Assert.False(waitingBatch.IsCompleted);
        var recoveredRunner = new MergeIntoDevelopRunner(
            new GitService(NullLogger<GitService>.Instance, deps.Scanner, deps.Configuration),
            deps.Pipeline, NullLogger<MergeIntoDevelopRunner>.Instance,
            batchReservations: restarted);
        var backstop = new IntegrationPushBackstopHostedService(deps.Scanner,
            deps.Settings, deps.Pipeline, recoveredRunner, deps.Configuration,
            NullLogger<IntegrationPushBackstopHostedService>.Instance,
            reservations: restarted);

        Assert.Equal(1, await backstop.RunOnceAsync());
        using var grant = await waitingBatch.WaitAsync(AsyncTestDeadline);
        Assert.Null(restarted.GetWait(Project));
        Assert.Equal(merged.MergedSha,
            Git(_origin, "-c", "safe.bareRepository=all", "rev-parse", "develop").Out.Trim());
        Assert.Equal(PipelineStepStatus.Passed, deps.Pipeline.Read(folder)!.Steps.Last(
            step => step.StepId == PipelineCatalogue.MergeIntoDevelopPushStepId).Status);
    }

    // Real Git repositories preserve the distinction between the lane, tracking ref and origin.
    [Fact, Trait("Category", "MachineBound")]
    public async Task LostPushReply_AfterLaneReset_RecoversExactPublicationFromOrigin()
    {
        var delivery = PublishDelivery("lost-reply.txt", "published before restart\n");
        var root = Path.Combine(_tempDir, "pending-pushes");
        var deps = Build(delivery, pushQueue: new IntegrationPushQueue(),
            initialState: TaskStates.AutoReview, reservations: new BatchIntegrationReservationService(root));
        var folder = deps.Scanner.FindJob(Slug, _watchPath)!.FolderPath;
        var before = Git(_repo, "rev-parse", "origin/develop").Out.Trim();
        var merge = await deps.Merge.RunAsync(Project, Slug, folder, _watchPath,
            "develop", CancellationToken.None, IntegrationStrategies.DirectMerge, PipelineTypes.Task);
        Assert.Equal(MergeIntoIntegrationOutcome.Merged, merge.Outcome);

        // Origin accepted the push before the worker could persist its reply.
        RunGit(_repo, "push", "-q", "origin", $"{merge.MergedSha}:refs/heads/develop");
        RunGit(_repo, "update-ref", GitService.IntegrationLaneRef("develop"), before);
        RunGit(_repo, "update-ref", "refs/remotes/origin/develop", before);
        var restarted = new BatchIntegrationReservationService(root);
        Assert.Equal(merge.MergedSha, restarted.GetWait(Project)?.ApprovedSha);
        var backstop = new IntegrationPushBackstopHostedService(deps.Scanner, deps.Settings,
            deps.Pipeline, deps.Merge, deps.Configuration, NullLogger<IntegrationPushBackstopHostedService>.Instance,
            reservations: restarted);

        Assert.Equal(1, await backstop.RunOnceAsync());
        var push = deps.Pipeline.Read(folder)!.Steps.Single(
            step => step.StepId == PipelineCatalogue.MergeIntoDevelopPushStepId);
        Assert.Equal(PipelineStepStatus.Passed, push.Status);
        Assert.Equal("already-remote", push.Verdict);
        Assert.Null(restarted.GetWait(Project));
        Assert.Equal(0, await backstop.RunOnceAsync());
        Assert.Equal(merge.MergedSha, Git(_origin, "-c", "safe.bareRepository=all", "rev-parse", "develop").Out.Trim());
    }

    [Theory, Trait("Category", "MachineBound")]
    [InlineData(PipelineStepStatus.Passed)]
    [InlineData(PipelineStepStatus.Skipped)]
    public async Task RestartAfterNewMerge_OlderPushOutcomeDoesNotHideTheNewApproval(PipelineStepStatus status)
    {
        var deps = Build(PublishDelivery("new-approval.txt", "new delivery\n"));
        var folder = deps.Scanner.FindJob(Slug, _watchPath)!.FolderPath;
        var earlier = VerificationFixtureAtUtc;
        deps.Pipeline.RecordStep(folder, new PipelineStepExecution
        {
            StepId = PipelineCatalogue.MergeIntoDevelopPushStepId,
            Kind = StepKind.Tool,
            Status = status,
            StartedAt = earlier,
            CompletedAt = earlier,
            Verdict = status == PipelineStepStatus.Passed ? "pushed" : "superseded",
        });
        var merge = await deps.Merge.RunAsync(Project, Slug, folder, _watchPath,
            "develop", CancellationToken.None, IntegrationStrategies.DirectMerge, PipelineTypes.Task);
        Assert.Equal(MergeIntoIntegrationOutcome.Merged, merge.Outcome);
        Assert.Equal(MoveJobStatus.Success, deps.States.MoveJob(Slug, TaskStates.Completed, _watchPath).Status);
        var backstop = new IntegrationPushBackstopHostedService(deps.Scanner, deps.Settings,
            deps.Pipeline, deps.Merge, deps.Configuration, NullLogger<IntegrationPushBackstopHostedService>.Instance);

        Assert.Equal(1, await backstop.RunOnceAsync());
        Assert.Equal(merge.MergedSha, Git(_origin, "-c", "safe.bareRepository=all", "rev-parse", "develop").Out.Trim());
        Assert.Equal(0, await backstop.RunOnceAsync());
    }

    [Fact]
    public async Task IntegrationPushQueue_DroppedByRestart_IsRecoveredFromDurablePipelineFacts()
    {
        var deliverySha = PublishDelivery("restart.txt", "survives restart\n");
        var deps = Build(deliverySha);
        var immediate = await deps.Merge.RunAsync(
            Project,
            Slug,
            deps.Scanner.FindJob(Slug, _watchPath)!.FolderPath,
            _watchPath,
            "develop",
            CancellationToken.None,
            IntegrationStrategies.DirectMerge,
            PipelineTypes.Task);
        Assert.Equal(MergeIntoIntegrationOutcome.Merged, immediate.Outcome);
        var mergedCard = deps.Scanner.FindJob(Slug, _watchPath)!;
        var mergedStatus = deps.Integration.BuildLookup([mergedCard])[mergedCard.TaskKey];
        Assert.Equal(IntegrationStatuses.MergedLocally, mergedStatus.Status);
        Assert.Equal(IntegrationVerificationStates.Verified, mergedStatus.Verification?.State);
        Assert.Equal(immediate.MergedSha, mergedStatus.Verification?.Sha);
        var accepted = await deps.Transitions.MoveAsync(Slug, TaskStates.Completed, _watchPath);
        Assert.Equal(MoveJobStatus.Success, accepted.Status);

        // AGT-2996: the merge sits on the Studio integration lane until pushed.
        var localDevelop = Git(_repo, "rev-parse", GitService.IntegrationLaneRef("develop")).Out.Trim();
        var remoteBefore = Git(_origin, "-c", "safe.bareRepository=all", "rev-parse", "develop").Out.Trim();
        Assert.NotEqual(localDevelop, remoteBefore);

        // Archiving must not erase the durable recovery fact. Production's
        // ScanAllJobs snapshot deliberately omits 7-archive, so the backstop
        // must use the archive-inclusive scanner.
        var archived = deps.States.MoveJob(Slug, TaskStates.Archive, _watchPath);
        Assert.Equal(MoveJobStatus.Success, archived.Status);

        var archivedFolder = deps.Scanner.FindJob(Slug, _watchPath)!.FolderPath;
        var mergeStep = deps.Pipeline.Read(archivedFolder)!.Steps.Single(
            step => step.StepId == PipelineCatalogue.MergeIntoDevelopStepId);
        Assert.Equal(localDevelop, mergeStep.ApprovedIntegrationSha);

        // A legacy or torn record with no exact approval cannot authorize the
        // backstop to publish whatever happens to be at the lane tip.
        deps.Pipeline.RecordStep(archivedFolder, mergeStep with { ApprovedIntegrationSha = null });
        var recoveredPipeline = new PipelineExecutionLog(TokenTestServices.Pricing(), NullLogger<PipelineExecutionLog>.Instance);
        var backstop = new IntegrationPushBackstopHostedService(
            deps.Scanner,
            deps.Settings,
            recoveredPipeline,
            deps.Merge,
            deps.Configuration,
            NullLogger<IntegrationPushBackstopHostedService>.Instance);
        Assert.Equal(0, await backstop.RunOnceAsync());
        Assert.Equal(remoteBefore, Git(_origin, "-c", "safe.bareRepository=all", "rev-parse", "develop").Out.Trim());
        deps.Pipeline.RecordStep(archivedFolder, mergeStep);

        // A later, unverified lane commit must not ride along with the earlier
        // card's approval, even when the backstop sees no in-memory busy gate.
        RunGit(_repo, "checkout", "-q", "-b", "unverified-tip", localDevelop);
        File.WriteAllText(Path.Combine(_repo, "unverified.txt"), "not gated\n");
        RunGit(_repo, "add", "unverified.txt");
        RunGit(_repo, "commit", "-q", "-m", "test: unverified lane tip");
        var unverifiedSha = Git(_repo, "rev-parse", "HEAD").Out.Trim();
        RunGit(_repo, "update-ref", GitService.IntegrationLaneRef("develop"), unverifiedSha);
        RunGit(_repo, "checkout", "-q", "main");
        RunGit(_repo, "branch", "-D", "unverified-tip");

        // Simulate a fresh backend process: the in-memory IntegrationPushQueue
        // is gone, but pipeline-execution.json still proves merge=Passed and
        // push=Pending. The startup backstop must re-drive the push.
        var recovered = await backstop.RunOnceAsync();

        Assert.Equal(1, recovered);
        var remoteAfter = Git(_origin, "-c", "safe.bareRepository=all", "rev-parse", "develop").Out.Trim();
        Assert.Equal(localDevelop, remoteAfter);
        Assert.NotEqual(unverifiedSha, remoteAfter);
        var pushStep = recoveredPipeline.Read(archivedFolder)!.Steps.Single(
            step => step.StepId == PipelineCatalogue.MergeIntoDevelopPushStepId);
        Assert.Equal(PipelineStepStatus.Passed, pushStep.Status);
        Assert.Equal("pushed", pushStep.Verdict);
    }

    [Fact, Trait("Category", "MachineBound")]
    public async Task SupersededPush_StaleTrackingRefCannotProvePublicationAfterOriginMoved()
    {
        var delivery = PublishDelivery("moved-origin.txt", "operator reverted the branch\n");
        var deps = Build(delivery);
        var folder = deps.Scanner.FindJob(Slug, _watchPath)!.FolderPath;
        var before = Git(_repo, "rev-parse", "origin/develop").Out.Trim();
        var merge = await deps.Merge.RunAsync(Project, Slug, folder, _watchPath,
            "develop", CancellationToken.None, IntegrationStrategies.DirectMerge, PipelineTypes.Task);
        Assert.Equal(MergeIntoIntegrationOutcome.Merged, merge.Outcome);
        Assert.Equal(MoveJobStatus.Success, deps.States.MoveJob(Slug, TaskStates.Completed, _watchPath).Status);
        RunGit(_repo, "update-ref", GitService.IntegrationLaneRef("develop"), before);
        RunGit(_repo, "push", "-q", "origin", $"{delivery}:refs/heads/develop");
        RunGit(_origin, "-c", "safe.bareRepository=all", "update-ref", "refs/heads/develop", before);
        Assert.Equal(delivery, Git(_repo, "rev-parse", "origin/develop").Out.Trim());
        var backstop = new IntegrationPushBackstopHostedService(deps.Scanner, deps.Settings,
            deps.Pipeline, deps.Merge, deps.Configuration, NullLogger<IntegrationPushBackstopHostedService>.Instance,
            new GitService(NullLogger<GitService>.Instance, deps.Scanner, deps.Configuration));

        Assert.Equal(0, await backstop.RunOnceAsync());
        var completed = deps.Scanner.FindJob(Slug, _watchPath)!;
        var push = deps.Pipeline.Read(completed.FolderPath)!.Steps.Single(
            step => step.StepId == PipelineCatalogue.MergeIntoDevelopPushStepId);
        Assert.Equal(PipelineStepStatus.Failed, push.Status);
        Assert.Equal(before, Git(_origin, "-c", "safe.bareRepository=all", "rev-parse", "develop").Out.Trim());
    }

    /// <summary>
    /// 17.10.2026 (AGT-3109): the approved merge result never reached the
    /// integration line, and the delivery reached origin/develop through an
    /// operator merge instead. The backstop retried the push every 15 minutes
    /// with <c>sha-not-on-branch</c>. Once origin carries every attributed
    /// delivery commit of the completed card, the push ends as a terminal skip.
    /// </summary>
    [Fact]
    public async Task IntegrationPushBackstop_ApprovedMergeOffTheLine_EndsAsSupersededOnceOriginCarriesTheDelivery()
    {
        var deliverySha = PublishDelivery("superseded-push.txt", "published by an operator merge\n");
        var deps = Build(deliverySha);
        var remoteBefore = Git(_origin, "-c", "safe.bareRepository=all", "rev-parse", "develop").Out.Trim();
        var merged = await deps.Merge.RunAsync(
            Project,
            Slug,
            deps.Scanner.FindJob(Slug, _watchPath)!.FolderPath,
            _watchPath,
            "develop",
            CancellationToken.None,
            IntegrationStrategies.DirectMerge,
            PipelineTypes.Task);
        Assert.Equal(MergeIntoIntegrationOutcome.Merged, merged.Outcome);
        Assert.Equal(MoveJobStatus.Success,
            (await deps.Transitions.MoveAsync(Slug, TaskStates.Completed, _watchPath)).Status);
        var folder = deps.Scanner.FindJob(Slug, _watchPath)!.FolderPath;
        var approved = deps.Pipeline.Read(folder)!.Steps.Single(
            step => step.StepId == PipelineCatalogue.MergeIntoDevelopStepId).ApprovedIntegrationSha;
        Assert.False(string.IsNullOrWhiteSpace(approved));
        // The approved merge result leaves the integration line, as after a gate rollback.
        RunGit(_repo, "update-ref", GitService.IntegrationLaneRef("develop"), remoteBefore);
        var backstop = new IntegrationPushBackstopHostedService(
            deps.Scanner,
            deps.Settings,
            deps.Pipeline,
            deps.Merge,
            deps.Configuration,
            NullLogger<IntegrationPushBackstopHostedService>.Instance,
            new GitService(NullLogger<GitService>.Instance, deps.Scanner, deps.Configuration));
        PipelineStepExecution PushStep() => deps.Pipeline.Read(folder)!.Steps.Single(
            step => step.StepId == PipelineCatalogue.MergeIntoDevelopPushStepId);

        // Without proof that origin carries the delivery, the push stays a failure to retry.
        Assert.Equal(0, await backstop.RunOnceAsync());
        Assert.Equal(PipelineStepStatus.Failed, PushStep().Status);

        // An operator merges the delivery under another merge commit.
        RunGit(_repo, "checkout", "-q", "--detach", "origin/develop");
        RunGit(_repo, "merge", "-q", "--no-ff", "-m", "Operator merge of the remote delivery", deliverySha);
        RunGit(_repo, "push", "-q", "origin", "HEAD:refs/heads/develop");
        RunGit(_repo, "fetch", "-q", "origin", "develop");
        RunGit(_repo, "checkout", "-q", "main");
        var operatorMerge = Git(_origin, "-c", "safe.bareRepository=all", "rev-parse", "develop").Out.Trim();
        Assert.NotEqual(approved, operatorMerge);

        Assert.Equal(0, await backstop.RunOnceAsync());
        var skipped = PushStep();
        Assert.Equal(PipelineStepStatus.Skipped, skipped.Status);
        Assert.Equal("superseded", skipped.Verdict);
        Assert.Contains("Terminal superseded", skipped.Reason);
        Assert.Contains(approved!, skipped.Reason);
        Assert.Equal(operatorMerge, Git(_origin, "-c", "safe.bareRepository=all", "rev-parse", "develop").Out.Trim());

        // The terminal skip ends the retries.
        Assert.Equal(0, await backstop.RunOnceAsync());
        Assert.Equal(skipped.CompletedAt, PushStep().CompletedAt);
    }

    [Fact]
    public void AcceptanceMerge_InterruptedByRestart_IsRecoveredFromCompletedLane()
    {
        var deliverySha = PublishDelivery("accept-restart.txt", "durable lane move\n");
        var deps = Build(deliverySha);

        // Simulate a process that durably moved the lane but stopped before
        // TaskTransitionService could run its post-move merge side effect.
        var moved = deps.States.MoveJob(Slug, TaskStates.Completed, _watchPath);
        Assert.Equal(MoveJobStatus.Success, moved.Status);
        Assert.NotEqual(0, Git(_repo, "merge-base", "--is-ancestor", deliverySha, GitService.IntegrationLaneRef("develop")).Code);

        var backstop = new AcceptedIntegrationBackstopHostedService(
            deps.Scanner,
            deps.Settings,
            deps.Merge,
            deps.Integration,
            deps.Mutations,
            deps.Configuration,
            NullLogger<AcceptedIntegrationBackstopHostedService>.Instance);
        var recovered = backstop.RunOnce();

        Assert.Equal(1, recovered);
        Assert.Equal(0, Git(_repo, "merge-base", "--is-ancestor", deliverySha, GitService.IntegrationLaneRef("develop")).Code);
        var completed = deps.Scanner.FindJob(Slug, _watchPath);
        Assert.NotNull(completed);
        Assert.DoesNotContain(
            completed!.Tags,
            IntegrationStatuses.IsPendingTag);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public void AcceptedAlert_ExternalRecordAppendConvergesOnNextRefreshDespiteStaleBoardCache()
    {
        var deliverySha = PublishDelivery("alert-refresh.txt", "stalled acceptance\n");
        var deps = Build(deliverySha);
        Assert.Equal(
            MoveJobStatus.Success,
            deps.States.MoveJob(Slug, TaskStates.Completed, _watchPath).Status);
        var completed = deps.Scanner.FindJob(Slug, _watchPath)!;
        var acceptedAt = DateTime.UtcNow.AddMinutes(-45);
        deps.Timeline.Append(completed.FolderPath, new TimelineEvent
        {
            Kind = TimelineEventKinds.IntegrationStarted,
            Actor = TimelineActors.System,
            Summary = "Acceptance integration started.",
            Ts = acceptedAt,
        });

        var cache = new TaskIndexCache(
            deps.Scanner,
            NullLogger<TaskIndexCache>.Instance,
            deps.Configuration);
        deps.Scanner.SetIndexCache(cache);
        Assert.Null(TaskIntegrationRecordDetector.LatestVerification(
            Assert.Single(deps.Scanner.ScanAllAutomationJobsWithArchive())));
        var backstop = new AcceptedIntegrationBackstopHostedService(
            deps.Scanner,
            deps.Settings,
            deps.Merge,
            deps.Integration,
            deps.Mutations,
            deps.Configuration,
            NullLogger<AcceptedIntegrationBackstopHostedService>.Instance,
            timeline: deps.Timeline,
            pipelineLog: deps.Pipeline);
        Assert.Equal(1, backstop.RefreshAlert(DateTime.UtcNow).StalledTaskCount);

        TaskJsonFile.UpdateFieldOrThrow(
            completed.FolderPath,
            "integrationRecords",
            new[]
            {
                new TaskIntegrationRecord
                {
                    Id = "operator-legacy-backfill-v1",
                    Version = 1,
                    Classification = IntegrationRecordClasses.NoAttributionLegacy,
                    RecordedAtUtc = DateTime.UtcNow,
                    AcceptedAtUtc = acceptedAt,
                    Evidence = "Legacy card predates commit attribution and has no surviving delivery evidence.",
                },
            });
        Assert.Null(TaskIntegrationRecordDetector.LatestVerification(
            Assert.Single(deps.Scanner.ScanAllAutomationJobsWithArchive())));

        var refreshed = backstop.RefreshAlert(DateTime.UtcNow.AddMinutes(15));

        Assert.False(refreshed.Active);
        Assert.Equal(0, refreshed.StalledTaskCount);
    }

    [Fact]
    public void LegacyTransactionalAcceptance_InterruptedByRestart_ResumesFromIntegratingReview()
    {
        var deliverySha = PublishDelivery("transactional-restart.txt", "durable integrating phase\n");
        var deps = Build(deliverySha, backgroundIntegration: true);
        var initial = deps.Scanner.FindJob(Slug, _watchPath)!;
        Assert.False(File.Exists(Path.Combine(initial.FolderPath, "status.md")));

        deps.Mutations.SetJobPhase(initial.FolderPath, LifecyclePhases.Integrating);
        var integrating = deps.Scanner.FindJob(Slug, _watchPath);
        Assert.NotNull(integrating);
        Assert.Equal(TaskStates.HumanReview, integrating!.State);
        Assert.Equal(LifecyclePhases.Integrating, integrating.Phase);
        Assert.NotEqual(0, Git(_repo, "merge-base", "--is-ancestor", deliverySha, GitService.IntegrationLaneRef("develop")).Code);

        // Simulate a restart that drops the volatile queue item. The durable
        // Human Review + integrating phase is the transaction recovery record.
        var backstop = new AcceptedIntegrationBackstopHostedService(
            deps.Scanner,
            deps.Settings,
            deps.Merge,
            deps.Integration,
            deps.Mutations,
            deps.Configuration,
            NullLogger<AcceptedIntegrationBackstopHostedService>.Instance,
            deps.Transitions,
            deps.Timeline);
        var recovered = backstop.RunOnce();

        Assert.Equal(1, recovered);
        Assert.Equal(0, Git(_repo, "merge-base", "--is-ancestor", deliverySha, GitService.IntegrationLaneRef("develop")).Code);
        var completed = deps.Scanner.FindJob(Slug, _watchPath);
        Assert.NotNull(completed);
        Assert.Equal(TaskStates.Completed, completed!.State);
        Assert.Null(completed.Phase);
        Assert.DoesNotContain(completed.Tags, IntegrationStatuses.IsPendingTag);
        Assert.Contains(
            deps.Timeline.ReadAll(completed.FolderPath),
            entry => entry.Kind == TimelineEventKinds.IntegrationSucceeded);
        var status = File.ReadAllText(Path.Combine(completed.FolderPath, "status.md"));
        Assert.Contains("<!-- agent-studio:result-scaffold -->", status);
        Assert.Contains("- Result: Success", status);
        Assert.Contains("- Integration: `merged-locally`", status);
    }

    [Fact]
    public void AcceptanceMerge_PassedStepWithoutGitPresence_IsRevalidated()
    {
        var deliverySha = PublishDelivery("lying-step.txt", "git truth wins\n");
        var deps = Build(deliverySha);

        var moved = deps.States.MoveJob(Slug, TaskStates.Completed, _watchPath);
        Assert.Equal(MoveJobStatus.Success, moved.Status);
        var completedBefore = deps.Scanner.FindJob(Slug, _watchPath);
        Assert.NotNull(completedBefore);
        Assert.NotEqual(0, Git(_repo, "merge-base", "--is-ancestor", deliverySha, GitService.IntegrationLaneRef("develop")).Code);

        // Reproduce the status contradiction from AGT-2424: the pipeline says
        // Passed while the reviewed ResultSha is not reachable from develop.
        deps.Pipeline.RecordStep(completedBefore!.FolderPath, new PipelineStepExecution
        {
            StepId = PipelineCatalogue.MergeIntoDevelopStepId,
            Kind = StepKind.Tool,
            Status = PipelineStepStatus.Passed,
            StartedAt = DateTime.UtcNow.AddSeconds(-1),
            CompletedAt = DateTime.UtcNow,
            Verdict = "merged",
            Reason = "stale success fixture",
        });

        var backstop = new AcceptedIntegrationBackstopHostedService(
            deps.Scanner,
            deps.Settings,
            deps.Merge,
            deps.Integration,
            deps.Mutations,
            deps.Configuration,
            NullLogger<AcceptedIntegrationBackstopHostedService>.Instance);
        var recovered = backstop.RunOnce();

        Assert.Equal(1, recovered);
        Assert.Equal(0, Git(_repo, "merge-base", "--is-ancestor", deliverySha, GitService.IntegrationLaneRef("develop")).Code);
        Assert.DoesNotContain(
            deps.Scanner.FindJob(Slug, _watchPath)!.Tags,
            IntegrationStatuses.IsPendingTag);
    }

    [Fact]
    public void AcceptanceMerge_LocalDeliveryWithoutReviewSubject_IsRecoveredFromCompletedLane()
    {
        var deliverySha = PublishLocalDelivery("local-restart.txt", "local delivery\n");
        var deps = Build(deliverySha, writeReviewSubject: false);

        var moved = deps.States.MoveJob(Slug, TaskStates.Completed, _watchPath);
        Assert.Equal(MoveJobStatus.Success, moved.Status);
        Assert.NotEqual(0, Git(_repo, "merge-base", "--is-ancestor", deliverySha, GitService.IntegrationLaneRef("develop")).Code);

        var backstop = new AcceptedIntegrationBackstopHostedService(
            deps.Scanner,
            deps.Settings,
            deps.Merge,
            deps.Integration,
            deps.Mutations,
            deps.Configuration,
            NullLogger<AcceptedIntegrationBackstopHostedService>.Instance);
        var recovered = backstop.RunOnce();

        Assert.Equal(1, recovered);
        Assert.Equal(0, Git(_repo, "merge-base", "--is-ancestor", deliverySha, GitService.IntegrationLaneRef("develop")).Code);
        Assert.Null(ReviewSubjectStore.Read(
            deps.Scanner.FindJob(Slug, _watchPath)!.FolderPath));
    }

    [Fact]
    public async Task AcceptanceMerge_LandedBeforeRestart_RecoversMissingRecordAndPush()
    {
        var deliverySha = PublishDelivery("merge-record-restart.txt", "local merge survived\n");
        var deps = Build(deliverySha);

        // Simulate the narrower crash window: the lane move and local git merge
        // landed, but the process stopped before MergeIntoDevelopRunner recorded
        // the durable merge step or enqueued the integration push.
        var moved = deps.States.MoveJob(Slug, TaskStates.Completed, _watchPath);
        Assert.Equal(MoveJobStatus.Success, moved.Status);
        // AGT-2996: integration merges land on the Studio-owned lane, never on
        // the checkout's develop, so the crash leaves the merge on the lane.
        RunGit(_repo, "checkout", "-q", "-b", "crash-merge", "origin/develop");
        RunGit(_repo, "merge", "-q", "--no-ff", "--no-edit", deliverySha);
        var localDevelop = Git(_repo, "rev-parse", "HEAD").Out.Trim();
        RunGit(_repo, "update-ref", GitService.IntegrationLaneRef("develop"), localDevelop);
        RunGit(_repo, "checkout", "-q", "main");
        RunGit(_repo, "branch", "-D", "crash-merge");
        var remoteBefore = Git(_origin, "-c", "safe.bareRepository=all", "rev-parse", "develop").Out.Trim();
        Assert.NotEqual(localDevelop, remoteBefore);
        var pendingMerge = deps.Pipeline.Read(Path.Combine(_watchPath, TaskStates.Completed, Slug))?.Steps.LastOrDefault(
            step => step.StepId == PipelineCatalogue.MergeIntoDevelopStepId);
        Assert.NotNull(pendingMerge);
        Assert.Equal(PipelineStepStatus.Pending, pendingMerge!.Status);

        var mergeBackstop = new AcceptedIntegrationBackstopHostedService(
            deps.Scanner,
            deps.Settings,
            deps.Merge,
            deps.Integration,
            deps.Mutations,
            deps.Configuration,
            NullLogger<AcceptedIntegrationBackstopHostedService>.Instance);
        var recoveredMerges = mergeBackstop.RunOnce();

        Assert.Equal(0, recoveredMerges);
        var completed = deps.Scanner.FindJob(Slug, _watchPath);
        Assert.NotNull(completed);
        var mergeStep = deps.Pipeline.Read(completed!.FolderPath)?.Steps.LastOrDefault(
            step => step.StepId == PipelineCatalogue.MergeIntoDevelopStepId);
        Assert.NotNull(mergeStep);
        Assert.Equal(PipelineStepStatus.Passed, mergeStep!.Status);
        Assert.Equal("already-merged", mergeStep.Verdict);

        var pushBackstop = new IntegrationPushBackstopHostedService(
            deps.Scanner,
            deps.Settings,
            deps.Pipeline,
            deps.Merge,
            deps.Configuration,
            NullLogger<IntegrationPushBackstopHostedService>.Instance);
        var recoveredPushes = await pushBackstop.RunOnceAsync();

        Assert.Equal(1, recoveredPushes);
        var remoteAfter = Git(_origin, "-c", "safe.bareRepository=all", "rev-parse", "develop").Out.Trim();
        Assert.Equal(localDevelop, remoteAfter);
        Assert.DoesNotContain(
            deps.Scanner.FindJob(Slug, _watchPath)!.Tags,
            IntegrationStatuses.IsPendingTag);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task AcceptanceMerge_LandedBeforeGateVerdict_BackstopWaitsForExactGateBeforePassingOrPush()
    {
        var deliverySha = PublishDelivery("merge-gate-restart.txt", "merge survived before gate verdict\n");
        var gate = new BlockingBuildTestGateRunner(new BuildTestGateResult(
            BuildTestGateVerdict.Ok,
            0,
            20,
            string.Empty,
            "recovery gate passed",
            true,
            false));
        var pushQueue = new IntegrationPushQueue();
        var deps = Build(deliverySha, gateRunner: gate, pushQueue: pushQueue);

        // Simulate a hard process death after the merge commit exists but before
        // the exact-SHA gate verdict, pipeline step, and push request are durable.
        var moved = deps.States.MoveJob(Slug, TaskStates.Completed, _watchPath);
        Assert.Equal(MoveJobStatus.Success, moved.Status);
        // AGT-2996: integration merges land on the Studio-owned lane, never on
        // the checkout's develop, so the crash leaves the merge on the lane.
        RunGit(_repo, "checkout", "-q", "-b", "crash-merge", "origin/develop");
        RunGit(_repo, "merge", "-q", "--no-ff", "--no-edit", deliverySha);
        var localDevelop = Git(_repo, "rev-parse", "HEAD").Out.Trim();
        RunGit(_repo, "update-ref", GitService.IntegrationLaneRef("develop"), localDevelop);
        RunGit(_repo, "checkout", "-q", "main");
        RunGit(_repo, "branch", "-D", "crash-merge");
        var remoteBefore = Git(_origin, "-c", "safe.bareRepository=all", "rev-parse", "develop").Out.Trim();
        Assert.NotEqual(localDevelop, remoteBefore);

        var mergeBackstop = new AcceptedIntegrationBackstopHostedService(
            deps.Scanner,
            deps.Settings,
            deps.Merge,
            deps.Integration,
            deps.Mutations,
            deps.Configuration,
            NullLogger<AcceptedIntegrationBackstopHostedService>.Instance);
        var recovery = Task.Run(() => mergeBackstop.RunOnce());

        await gate.Entered.WaitAsync(AsyncTestDeadline);
        Assert.NotNull(gate.Request);
        Assert.Equal(localDevelop, gate.Request!.ExpectedSha);

        var pending = deps.Scanner.FindJob(Slug, _watchPath);
        Assert.NotNull(pending);
        Assert.Contains(pending!.Tags, IntegrationStatuses.IsPendingTag);
        var pendingMerge = deps.Pipeline.Read(pending.FolderPath)?.Steps.LastOrDefault(
            step => step.StepId == PipelineCatalogue.MergeIntoDevelopStepId);
        Assert.NotNull(pendingMerge);
        Assert.Equal(PipelineStepStatus.Pending, pendingMerge!.Status);
        Assert.False(pushQueue.Reader.TryRead(out _));

        var pushBackstop = new IntegrationPushBackstopHostedService(
            deps.Scanner,
            deps.Settings,
            deps.Pipeline,
            deps.Merge,
            deps.Configuration,
            NullLogger<IntegrationPushBackstopHostedService>.Instance);
        Assert.Equal(0, await pushBackstop.RunOnceAsync());
        Assert.Equal(remoteBefore, Git(_origin, "-c", "safe.bareRepository=all", "rev-parse", "develop").Out.Trim());

        gate.Release();
        Assert.Equal(0, await recovery.WaitAsync(AsyncTestDeadline));

        var completed = deps.Scanner.FindJob(Slug, _watchPath);
        Assert.NotNull(completed);
        var passedMerge = deps.Pipeline.Read(completed!.FolderPath)?.Steps.LastOrDefault(
            step => step.StepId == PipelineCatalogue.MergeIntoDevelopStepId);
        Assert.NotNull(passedMerge);
        Assert.Equal(PipelineStepStatus.Passed, passedMerge!.Status);
        Assert.Equal("already-merged", passedMerge.Verdict);
        Assert.True(pushQueue.Reader.TryRead(out var pushRequest));
        Assert.Equal(localDevelop, pushRequest!.ApprovedSha);

        Assert.Equal(1, await pushBackstop.RunOnceAsync());
        Assert.Equal(localDevelop, Git(_origin, "-c", "safe.bareRepository=all", "rev-parse", "develop").Out.Trim());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "MachineBound")]
    public async Task Late_merge_gate_failure_after_completion_is_superseded(bool queueTimeout)
    {
        var deliverySha = PublishDelivery("late-gate.txt", "delivery\n");
        var gate = new BlockingBuildTestGateRunner(new BuildTestGateResult(
            BuildTestGateVerdict.Fail, queueTimeout ? null : 1, 20,
            queueTimeout ? "machine gate queue budget exceeded" : "dotnet test failed",
            queueTimeout ? "queue timeout" : "test failure", false, false)
        {
            FailureKind = queueTimeout ? BuildTestGateFailureKind.Timeout : BuildTestGateFailureKind.Code,
        });
        var deps = Build(deliverySha, gateRunner: gate, initialState: TaskStates.AutoReview);
        var card = deps.Scanner.FindJob(Slug, _watchPath)!;
        var clock = new FakeTimeProvider(new DateTimeOffset(VerificationFixtureAtUtc));
        var running = VerifyingRunner(deps, gate, clock).RunAsync(Project, Slug, card.FolderPath, _watchPath,
            "develop", CancellationToken.None);
        await gate.Entered.WaitAsync(AsyncTestDeadline);

        Assert.Equal(MoveJobStatus.Success, deps.States.MoveJob(Slug, TaskStates.HumanReview, _watchPath).Status);
        Assert.Equal(MoveJobStatus.Success, deps.States.MoveJob(Slug, TaskStates.Completed, _watchPath).Status);
        gate.Release();
        var result = await running.WaitAsync(AsyncTestDeadline);

        Assert.True(result.FailureCode == AcceptedIntegrationFailureCodes.StaleAttempt,
            $"Outcome={result.Outcome}; FailureCode={result.FailureCode ?? "none"}; Error={result.Error}");
        var completed = deps.Scanner.FindJob(Slug, _watchPath)!;
        Assert.Equal(TaskStates.Completed, completed.State);
        var receipt = Assert.Single(deps.Timeline.ReadAll(completed.FolderPath),
            item => item.Kind == "gate-result-superseded");
        Assert.Equal("Fail", receipt.Details!["verdict"]);
    }

    [Fact]
    public async Task Reconciler_pass_cancels_a_running_gate_of_an_integrated_card_without_a_tombstone()
    {
        var deliverySha = PublishDelivery("reconciler-gate.txt", "integrated delivery\n");
        RunGit(_repo, "push", "-q", "origin", $"{deliverySha}:refs/heads/develop");
        var deps = Build(deliverySha, guarded: true);
        var card = deps.Scanner.FindJob(Slug, _watchPath)!;
        Assert.Equal(IntegrationStatuses.Integrated, deps.Integration.BuildLookup([card])[card.TaskKey].Status);
        var registry = new TaskGateCancellationRegistry();
        var reconciler = new DeliveryChainReconciler(deps.Scanner, deps.Integration, deps.Transitions,
            deps.Configuration, NullLogger<DeliveryChainReconciler>.Instance, gateCancellation: registry);

        using var runningGate = new CancellationTokenSource();
        using (registry.Register(card.ProjectName, Slug, runningGate))
        {
            await reconciler.RunOnceAsync().WaitAsync(AsyncTestDeadline);
            Assert.True(runningGate.IsCancellationRequested);
        }

        Assert.False(registry.HasCompletionTombstone(card.ProjectName, Slug));
        using var fixRoundGate = new CancellationTokenSource();
        using (registry.Register(card.ProjectName, Slug, fixRoundGate))
            Assert.False(fixRoundGate.IsCancellationRequested);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Worker_keeps_a_completed_card_after_a_gate_failure_only_with_guarded_delivery(bool guarded)
    {
        var deliverySha = PublishDelivery("unguarded-gate.txt", "unpublished delivery\n");
        var gate = new CountingBuildTestGateRunner(BuildTestGateVerdict.Fail, "2 tests failed");
        var deps = Build(deliverySha, backgroundIntegration: true, gateRunner: gate, guarded: guarded);
        Assert.Equal(MoveJobStatus.Success, deps.States.MoveJob(Slug, TaskStates.Completed, _watchPath).Status);
        var completed = deps.Scanner.FindJob(Slug, _watchPath)!;
        var worker = new AcceptedIntegrationWorker(deps.AcceptedQueue!, VerifyingRunner(deps, gate),
            deps.Scanner, deps.Mutations, deps.Provenance,
            NullLogger<AcceptedIntegrationWorker>.Instance, deps.Transitions, deps.Timeline,
            new GitService(NullLogger<GitService>.Instance, deps.Scanner, deps.Configuration),
            timeProvider: new FakeTimeProvider(new DateTimeOffset(VerificationFixtureAtUtc)),
            configuration: deps.Configuration);

        var result = await worker.ProcessAsync(new AcceptedIntegrationRequest(
            Project, Slug, completed.FolderPath, _watchPath, "develop", IntegrationStrategies.DirectMerge))
            .WaitAsync(AsyncTestDeadline);

        Assert.False(result.Outcome.IsSuccessfulIntegration(), result.Error);
        Assert.Equal(guarded ? TaskStates.Completed : TaskStates.HumanReview,
            deps.Scanner.FindJob(Slug, _watchPath)!.State);
    }

    /// <summary>
    /// AGT-3002 - replay of the 2026-09-28 incident. An operator script pushed
    /// develop carrying a delivery whose only gate had failed, and the lane
    /// completed the card as AlreadyMerged. Containment alone never completes
    /// it. AGT-3103: origin/develop already carries the delivery, so the
    /// backstop's re-drive is a no-op integration. It runs no gate, records
    /// integrated-unverified with the containment SHA, and returns the card to
    /// Human Review. Plain acceptance is refused; an operator override is not.
    /// The unpublished-lane gate and its cause card are covered by
    /// <see cref="ContainedDeliveryCauseCardTests"/>.
    /// </summary>
    [Fact]
    public async Task Backstop_CompletedAlreadyMergedWithoutGateEvidence_ReturnsToReviewUnverifiedWithoutAGate()
    {
        var deliverySha = PublishDelivery("ungated.txt", "pushed by an operator script\n");
        RunGit(_repo, "push", "-q", "origin", $"{deliverySha}:refs/heads/develop");
        var gate = new CountingBuildTestGateRunner(BuildTestGateVerdict.Fail, "2 tests failed on the pushed tree");
        var deps = Build(deliverySha, gateRunner: gate);
        var completed = CompleteAsAlreadyMergedWithoutEvidence(deps);
        var before = deps.Integration.BuildLookup([completed])[completed.TaskKey];
        Assert.True(IntegrationStatuses.IsMerged(before.Status));
        Assert.Equal(IntegrationVerificationStates.Unverified, before.Verification?.State);
        Assert.False(IntegrationVerificationStates.PermitsCompletion(before.Verification));
        Assert.Equal(deliverySha, before.Verification?.Sha);
        Assert.Equal(AcceptedIntegrationRecoveryAction.Retry,
            deps.Integration.ResolveAcceptedIntegrationRecovery(completed, before).Action);

        var backstop = new AcceptedIntegrationBackstopHostedService(
            deps.Scanner,
            deps.Settings,
            VerifyingRunner(deps, gate),
            deps.Integration,
            deps.Mutations,
            deps.Configuration,
            NullLogger<AcceptedIntegrationBackstopHostedService>.Instance,
            deps.Transitions,
            deps.Timeline,
            deps.Pipeline,
            git: new GitService(NullLogger<GitService>.Instance, deps.Scanner, deps.Configuration));

        Assert.Equal(0, backstop.RunOnce());

        Assert.Equal(0, gate.Invocations);
        var reviewed = deps.Scanner.FindJob(Slug, _watchPath)!;
        Assert.Equal(TaskStates.HumanReview, reviewed.State);
        var verification = IntegrationVerificationStore.Read(reviewed.FolderPath);
        Assert.NotNull(verification);
        Assert.Equal(IntegrationVerificationStates.Unverified, verification!.State);
        Assert.Equal(deliverySha, verification.Sha);
        Assert.Equal(deliverySha, verification.ContainmentSha);
        Assert.Equal(IntegrationVerificationEvidence.None, verification.Evidence);
        Assert.Null(verification.GateVerdict);
        Assert.False(verification.GateFailed);
        var step = deps.Pipeline.Read(reviewed.FolderPath)!.Steps.Last(
            item => item.StepId == PipelineCatalogue.MergeIntoDevelopStepId);
        Assert.Equal("already-merged", step.Verdict);
        Assert.Contains($"Containment proven by {deliverySha[..7]}", step.Reason);
        Assert.Contains("integrated-unverified", step.Reason);
        Assert.Contains(
            deps.Timeline.ReadAll(reviewed.FolderPath),
            entry => entry.Kind == TimelineEventKinds.IntegrationVerificationRecorded
                     && entry.Details?.GetValueOrDefault("state") == IntegrationVerificationStates.Unverified
                     && entry.Details?.GetValueOrDefault("containmentSha") == deliverySha);

        var projected = deps.Integration.BuildLookup([reviewed])[reviewed.TaskKey];
        Assert.True(IntegrationStatuses.IsMerged(projected.Status));
        Assert.Equal(IntegrationVerificationStates.Unverified, projected.Verification?.State);
        Assert.False(projected.Verification!.GateFailed);

        // Back in Human Review the card is no longer a recovery candidate.
        backstop.RunOnce();
        Assert.Equal(0, gate.Invocations);
        Assert.Equal(TaskStates.HumanReview, deps.Scanner.FindJob(Slug, _watchPath)!.State);

        var refused = await deps.Transitions.MoveAsync(Slug, TaskStates.Completed, _watchPath);
        Assert.Equal(MoveJobStatus.IntegrationFailed, refused.Status);
        Assert.Contains("An owner can record a verification", refused.Message);
        var overridden = await deps.Transitions.MoveAsync(
            Slug,
            TaskStates.Completed,
            _watchPath,
            reason: "Operator repaired develop by hand and takes responsibility for the tree.",
            operatorOverride: true);
        Assert.Equal(MoveJobStatus.Success, overridden.Status);
    }

    /// <summary>
    /// AGT-3103 - the accepted-integration worker never completes a no-op
    /// integration that is still integrated-unverified. It returns the card to
    /// Human Review with the missing verification as the named outcome.
    /// </summary>
    [Fact]
    public async Task Worker_NoOpIntegrationWithoutGateEvidence_DoesNotCompleteTheCard()
    {
        var deliverySha = PublishDelivery("worker-unverified.txt", "pushed before the review settled\n");
        RunGit(_repo, "push", "-q", "origin", $"{deliverySha}:refs/heads/develop");
        var gate = new CountingBuildTestGateRunner(BuildTestGateVerdict.Fail, "must not run");
        var deps = Build(deliverySha, backgroundIntegration: true, gateRunner: gate);
        var reviewed = deps.Scanner.FindJob(Slug, _watchPath)!;
        File.WriteAllText(Path.Combine(reviewed.FolderPath, "status.md"), "# Status\n\n- Result: Success\n");
        Assert.Equal(MoveJobStatus.Success, deps.States.MoveJob(Slug, TaskStates.Completed, _watchPath).Status);
        var completed = deps.Scanner.FindJob(Slug, _watchPath)!;
        var git = new GitService(NullLogger<GitService>.Instance, deps.Scanner, deps.Configuration);
        var worker = new AcceptedIntegrationWorker(
            deps.AcceptedQueue!,
            VerifyingRunner(deps, gate),
            deps.Scanner,
            deps.Mutations,
            deps.Provenance,
            NullLogger<AcceptedIntegrationWorker>.Instance,
            deps.Transitions,
            deps.Timeline,
            git);

        var result = await worker.ProcessAsync(new AcceptedIntegrationRequest(
            Project,
            Slug,
            completed.FolderPath,
            _watchPath,
            "develop",
            IntegrationStrategies.DirectMerge));

        Assert.Equal(MergeIntoIntegrationOutcome.AlreadyMerged, result.Outcome);
        Assert.True(result.VerificationPending);
        Assert.Equal(deliverySha, result.ContainmentSha);
        Assert.Equal(0, gate.Invocations);
        var returned = deps.Scanner.FindJob(Slug, _watchPath)!;
        Assert.Equal(TaskStates.HumanReview, returned.State);
        Assert.Contains(
            $"- Outcome: `{MergeIntoDevelopRunner.IntegrationUnverifiedFailureCode}`",
            File.ReadAllText(Path.Combine(returned.FolderPath, "status.md")));
    }

    /// <summary>
    /// AGT-5338 - the lane's one gate on the published tip stopped without a
    /// verdict (a held test hit its timeout). The backstop used to replay the
    /// merge on every sweep. On the same tip it now leaves the card Completed,
    /// says so once on the card, and a restarted backstop neither replays nor
    /// repeats the message. A new tip asks for one new run.
    /// </summary>
    [Fact]
    [Trait("Category", "MachineBound")]
    public void Backstop_UnresolvedGateOnTheCurrentTip_WaitsForANewTipWithOneMessage()
    {
        var deliverySha = PublishDelivery("held-gate.txt", "gated once, the gate timed out\n");
        RunGit(_repo, "push", "-q", "origin", $"{deliverySha}:refs/heads/develop");
        var gate = new CountingBuildTestGateRunner();
        var deps = Build(deliverySha, gateRunner: gate);
        var completed = CompleteAsAlreadyMergedWithoutEvidence(deps);
        IntegrationVerificationStore.Write(completed.FolderPath, new IntegrationVerificationRecord
        {
            State = IntegrationVerificationStates.Unverified,
            Sha = deliverySha,
            IntegrationBranch = "develop",
            Evidence = IntegrationVerificationEvidence.GateRun,
            GateVerdict = nameof(BuildTestGateVerdict.Fail),
            GateFailed = false,
            Reason = $"The gate on the current branch tip {deliverySha[..7]} stopped before it reached a verdict (Timeout).",
        });
        AcceptedIntegrationBackstopHostedService Backstop() => new(
            deps.Scanner,
            deps.Settings,
            VerifyingRunner(deps, gate),
            deps.Integration,
            deps.Mutations,
            deps.Configuration,
            NullLogger<AcceptedIntegrationBackstopHostedService>.Instance,
            deps.Transitions,
            deps.Timeline,
            deps.Pipeline,
            git: new GitService(NullLogger<GitService>.Instance, deps.Scanner, deps.Configuration));
        AcceptedIntegrationRecoveryAction Recovery()
        {
            var job = deps.Scanner.FindJob(Slug, _watchPath)!;
            return deps.Integration.ResolveAcceptedIntegrationRecovery(job, deps.Integration.BuildLookup([job])[job.TaskKey]).Action;
        }
        Assert.Equal(AcceptedIntegrationRecoveryAction.AwaitBranchChange, Recovery());

        var backstop = Backstop();
        backstop.RunOnce();
        backstop.RunOnce();
        Backstop().RunOnce();

        // A replay would have returned the card to Human Review as a no-op
        // integration without evidence; it stays Completed and nothing ran.
        Assert.Equal(0, gate.Invocations);
        var waiting = deps.Scanner.FindJob(Slug, _watchPath)!;
        Assert.Equal(TaskStates.Completed, waiting.State);
        var message = Assert.Single(deps.Timeline.ReadAll(waiting.FolderPath),
            entry => entry.Kind == TimelineEventKinds.IntegrationRecoveryAwaitingBranchChange);
        Assert.Equal(deliverySha, message.Details?.GetValueOrDefault("sha"));
        Assert.Contains("runs again only when the branch advances", message.Summary);

        RunGit(_repo, "checkout", "-q", "--detach", deliverySha);
        File.WriteAllText(Path.Combine(_repo, "next-card.txt"), "another card\n");
        RunGit(_repo, "add", "-A");
        RunGit(_repo, "commit", "-q", "-m", "Integrate another card");
        RunGit(_repo, "push", "-q", "origin", "HEAD:refs/heads/develop");
        RunGit(_repo, "checkout", "-q", "main");
        RunGit(_repo, "fetch", "-q", "origin");

        Assert.Equal(AcceptedIntegrationRecoveryAction.Retry, Recovery());
    }

    [Fact]
    public void Backstop_CompletedAlreadyMergedWithStaleVerifiedRecord_StaysUnverifiedWithoutAGate()
    {
        var deliverySha = PublishDelivery("ungated-green.txt", "pushed by an operator script\n");
        RunGit(_repo, "push", "-q", "origin", $"{deliverySha}:refs/heads/develop");
        var gate = new CountingBuildTestGateRunner();
        var deps = Build(deliverySha, gateRunner: gate);
        CompleteAsAlreadyMergedWithoutEvidence(deps);
        var before = deps.Scanner.FindJob(Slug, _watchPath)!;
        Assert.Null(IntegrationVerificationStore.Read(before.FolderPath));
        IntegrationVerificationStore.Write(before.FolderPath, new IntegrationVerificationRecord
        {
            State = IntegrationVerificationStates.Verified,
            Sha = new string('a', 40),
            IntegrationBranch = "develop",
            Evidence = IntegrationVerificationEvidence.GateRun,
            GateVerdict = nameof(BuildTestGateVerdict.Ok),
            Reason = "A gate passed on an older integration tree.",
        });
        var stale = deps.Integration.BuildLookup([before])[before.TaskKey].Verification;
        Assert.Equal(IntegrationVerificationStates.Unverified, stale?.State);
        Assert.Equal(deliverySha, stale?.Sha);
        Assert.Contains("differs", stale?.Reason);
        Assert.False(IntegrationVerificationStates.PermitsCompletion(
            stale));
        Assert.Equal(AcceptedIntegrationRecoveryAction.Retry,
            deps.Integration.ResolveAcceptedIntegrationRecovery(before,
                deps.Integration.BuildLookup([before])[before.TaskKey]).Action);
        var backstop = new AcceptedIntegrationBackstopHostedService(
            deps.Scanner,
            deps.Settings,
            VerifyingRunner(deps, gate),
            deps.Integration,
            deps.Mutations,
            deps.Configuration,
            NullLogger<AcceptedIntegrationBackstopHostedService>.Instance,
            deps.Transitions,
            deps.Timeline,
            deps.Pipeline);

        backstop.RunOnce();
        backstop.RunOnce();

        // AGT-3103: a verdict for a tree the branch never carried proves
        // nothing, and the no-op re-drive produces no new evidence.
        Assert.Equal(0, gate.Invocations);
        var reviewed = deps.Scanner.FindJob(Slug, _watchPath)!;
        Assert.Equal(TaskStates.HumanReview, reviewed.State);
        var verification = IntegrationVerificationStore.Read(reviewed.FolderPath);
        Assert.Equal(IntegrationVerificationStates.Unverified, verification?.State);
        Assert.Equal(IntegrationVerificationEvidence.None, verification?.Evidence);
        Assert.Equal(deliverySha, verification?.Sha);
        var projected = deps.Integration.BuildLookup([reviewed])[reviewed.TaskKey];
        Assert.Equal(IntegrationVerificationStates.Unverified, projected.Verification?.State);
    }
}
