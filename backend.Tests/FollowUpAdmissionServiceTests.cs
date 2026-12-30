using System.Text.Json;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

using AgentStudio.Runner;
using AgentStudio.DecisionRecords;
using AgentStudio.Tasks;

using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// End-to-end over a temp workspace for the follow-up admission contract
/// (AGT-2747): a user follow-up is never accepted with <c>started</c> and then
/// thrown away. Non-runnable cases persist the prompt as
/// <c>pending-intent.json</c> and answer <c>queued</c> after promotion to
/// <c>2-ready</c>, or <c>saved</c> if promotion fails; a run killed with a follow-up
/// writes it back before the process dies.
/// </summary>
public sealed class FollowUpAdmissionServiceTests : IDisposable
{
    private const string ProjectName = "demo";

    private readonly string _tempDir;
    private readonly string _workspaceRoot;
    private readonly string _watchPath;
    private readonly FakeTimeProvider _clock = new(DateTimeOffset.Parse("2026-10-13T08:30:00Z"));

    public FollowUpAdmissionServiceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "atp-followup-admission-" + Guid.NewGuid().ToString("N"));
        _workspaceRoot = Path.Combine(_tempDir, "workspace");
        _watchPath = Path.Combine(_workspaceRoot, "projects", ProjectName);
        Directory.CreateDirectory(_workspaceRoot);
        foreach (var state in TaskStates.All) Directory.CreateDirectory(Path.Combine(_watchPath, state));
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); }
        catch (Exception ex) { SilentCatch.Note(ex, "test teardown is best-effort"); }
    }

    [Fact]
    public async Task RecallAncestry_QueuesOnceAndRecordsEvidence_AcrossSweepInstances()
    {
        WriteRecallCard("recall", ParkedBlockerConditionKinds.GitAncestor);
        var harness = Build();
        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();

        await RecallSweep(harness, config).RunOnceAsync();
        await RecallSweep(harness, config).RunOnceAsync();

        var card = harness.Scanner.FindJob("recall", _watchPath)!;
        Assert.Equal(TaskStates.Ready, card.State);
        var intent = ReadIntent(card.FolderPath)!;
        Assert.Contains("git-ancestor", intent.Prompt);
        Assert.Contains("develop is contained", intent.Prompt);
        Assert.Contains(_clock.GetUtcNow().UtcDateTime.ToString("O"), intent.Prompt);
        var receipt = Assert.Single(harness.Timeline.ReadAll(card.FolderPath), row =>
            row.Actor == "studio-recall" && row.Details?.GetValueOrDefault("status") == "sent");
        Assert.Equal("A1", receipt.Details!["autonomy"]);
        Assert.Equal("git-ancestor", receipt.Details["conditionKind"]);
        Assert.Equal("develop is contained", receipt.Details["probeEvidence"]);
        Assert.Equal("start-continuation", receipt.Details["action"]);

        // Recreate the same park without its queued intent, as a recovery or
        // repair could do. The durable receipt still prevents a second round.
        var parkedFolder = Path.Combine(_watchPath, TaskStates.HumanReview, card.Id);
        Directory.Move(card.FolderPath, parkedFolder);
        File.Delete(Path.Combine(parkedFolder, "pending-intent.json"));
        WriteRecallCard(card.Id, ParkedBlockerConditionKinds.GitAncestor);
        harness.Scanner.InvalidateCache();
        await RecallSweep(harness, config).RunOnceAsync();
        Assert.Equal(TaskStates.HumanReview, harness.Scanner.FindJob(card.Id, _watchPath)!.State);
        Assert.Null(ReadIntent(parkedFolder));
        Assert.Single(harness.Timeline.ReadAll(parkedFolder), row =>
            row.Actor == "studio-recall" && row.Details?.GetValueOrDefault("status") == "sent");
    }

    [Fact]
    public async Task RecallSwitch_OffObserveThenAct_UsesLiveConfiguration()
    {
        WriteRecallCard("recall", ParkedBlockerConditionKinds.GitAncestor);
        var harness = Build();
        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        config["ParkedCards:AutoRecall"] = "off";
        var sweep = RecallSweep(harness, config);

        await sweep.RunOnceAsync();
        var parked = harness.Scanner.FindJob("recall", _watchPath)!;
        Assert.Empty(harness.Timeline.ReadAll(parked.FolderPath).Where(row => row.Actor == "studio-recall"));
        Assert.Null(ReadIntent(parked.FolderPath));

        config["ParkedCards:AutoRecall"] = "observe";
        await sweep.RunOnceAsync();
        await sweep.RunOnceAsync();
        Assert.Equal(TaskStates.HumanReview, harness.Scanner.FindJob("recall", _watchPath)!.State);
        var proposed = Assert.Single(harness.Timeline.ReadAll(parked.FolderPath), row => row.Actor == "studio-recall");
        Assert.Equal("would send", proposed.Details!["status"]);
        Assert.Null(ReadIntent(parked.FolderPath));

        config["ParkedCards:AutoRecall"] = "act";
        await sweep.RunOnceAsync();
        Assert.Equal(TaskStates.Ready, harness.Scanner.FindJob("recall", _watchPath)!.State);
    }

    [Theory]
    [InlineData("manual", "recallable", false, false)]
    [InlineData("git-ancestor", "undeterminable", false, false)]
    [InlineData("git-ancestor", "blocked", false, false)]
    [InlineData("git-ancestor", "recallable", true, false)]
    [InlineData("git-ancestor", "recallable", false, true)]
    public async Task RecallGuards_KeepTheCardParked(string kind, string status, bool ownerHold, bool activeRun)
    {
        WriteRecallCard("held", kind, ownerHold);
        var harness = Build();
        var card = harness.Scanner.FindJob("held", _watchPath)!;
        if (activeRun)
            Assert.NotNull(harness.Authority.AcquireRun(card.Key ?? card.TaskKey,
                "repo", null, "runner", "host", 600, "active-recall-run").RunAttempt);

        await RecallSweep(harness, new ConfigurationBuilder().Build(), status).RunOnceAsync();

        Assert.Equal(TaskStates.HumanReview, harness.Scanner.FindJob("held", _watchPath)!.State);
        Assert.Empty(harness.Timeline.ReadAll(card.FolderPath).Where(row => row.Actor == "studio-recall"));
        Assert.Null(ReadIntent(card.FolderPath));
    }

    [Fact]
    public async Task RecallGuard_OpenOwnerDecisionRecordPreventsDispatch()
    {
        WriteRecallCard("owner-held", ParkedBlockerConditionKinds.GitAncestor);
        var harness = Build();
        var card = harness.Scanner.FindJob("owner-held", _watchPath)!;
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskRepository"] = _workspaceRoot,
        }).Build();
        var registry = new ProjectRegistry(config, NullLogger<ProjectRegistry>.Instance);
        var ownerDecisions = new StudioDecisionStore(config, registry);
        Assert.NotNull(ownerDecisions.Create("test-owner-decision", ProjectName, "Choose the implementation",
            [new("a", "A"), new("b", "B")], new StudioDecisionPlaces { CardKeys = [card.Key ?? card.TaskKey] },
            new StudioDecisionStep("requested", _clock.GetUtcNow().UtcDateTime, StudioDecisionStatuses.Open,
                null, "Waiting for the owner.", [])));

        await new ParkedCardRecallSweep(harness.Scanner, new RecallProbe(ParkedBlockerStatuses.Recallable),
            NullLogger<ParkedCardRecallSweep>.Instance, harness.Timeline, clock: _clock, attempts: harness.Authority,
            decisions: AiOperatorDecisionGateway.ForTestHost(config), configuration: config, runner: harness.Service,
            ownerDecisions: ownerDecisions).RunOnceAsync();

        Assert.Equal(TaskStates.HumanReview, harness.Scanner.FindJob(card.Id, _watchPath)!.State);
        Assert.Null(ReadIntent(card.FolderPath));
        Assert.Empty(harness.Timeline.ReadAll(card.FolderPath).Where(row => row.Actor == "studio-recall"));
    }

    [Fact]
    public async Task RecallBudget_IsFivePerProjectInARollingHour()
    {
        for (var index = 0; index < 6; index++)
            WriteRecallCard($"recall-{index}", ParkedBlockerConditionKinds.GitAncestor);
        var harness = Build();
        var config = new ConfigurationBuilder().Build();
        await RecallSweep(harness, config).RunOnceAsync();
        Assert.Equal(5, harness.Scanner.ScanAllJobs().Count(card => card.State == TaskStates.Ready));

        // A fresh sweep instance must honor receipts from the prior pass.
        await RecallSweep(harness, config).RunOnceAsync();
        Assert.Equal(5, harness.Scanner.ScanAllJobs().Count(card => card.State == TaskStates.Ready));
        _clock.Advance(TimeSpan.FromHours(1));
        await RecallSweep(harness, config).RunOnceAsync();
        Assert.Equal(6, harness.Scanner.ScanAllJobs().Count(card => card.State == TaskStates.Ready));
    }

    private void WriteRecallCard(string slug, string kind, bool ownerHold = false)
    {
        WriteJob(slug, TaskStates.HumanReview);
        var folder = Path.Combine(_watchPath, TaskStates.HumanReview, slug);
        ParkedBlockerMarker.Write(folder, new ParkedBlockerRecord
        {
            Lane = TaskStates.HumanReview,
            BlockerType = HumanReviewEscalationCategories.ReviewSubjectUnmaterializable,
            ParkedAt = _clock.GetUtcNow().AddDays(-1).UtcDateTime,
            Condition = new ParkedBlockerCondition { Kind = kind, Description = "The branch contains develop." },
            Decision = ownerHold ? new ParkedDecisionRequest { Question = "Should we change scope?" } : null,
        });
    }

    private ParkedCardRecallSweep RecallSweep(Harness harness, IConfiguration config,
        string status = ParkedBlockerStatuses.Recallable)
        => new(harness.Scanner, new RecallProbe(status), NullLogger<ParkedCardRecallSweep>.Instance,
            harness.Timeline, clock: _clock, attempts: harness.Authority,
            decisions: AiOperatorDecisionGateway.ForTestHost(config), configuration: config, runner: harness.Service);

    private sealed class RecallProbe(string status) : IParkedBlockerProbe
    {
        public ParkedBlockerEvaluation Evaluate(ParkedBlockerCondition condition, ParkedBlockerContext context, DateTime now)
            => new() { Status = status, At = now, Detail = "develop is contained" };
    }

    [Fact]
    public async Task ContinueOnAutoReviewCard_IsQueued_WithPersistedIntentAtTopOfReady()
    {
        // The 2026-09-07 reproduction: AGT-2743 sat in 4-auto-review with a
        // pending delivery and the steer was answered 200 "started", then killed.
        WriteJob("steered", TaskStates.AutoReview, phase: LifecyclePhases.AwaitingReview);
        WriteJob("other-ready", TaskStates.Ready, order: 10);
        var harness = Build();

        var response = await harness.Service.ContinueJobAsync(
            "steered", "Please use a direct merge, not a squash.", _watchPath,
            cliTypeOverride: CliTypes.Codex, mode: ContinueModes.Steer);

        Assert.Equal("queued", response.Status);
        Assert.Equal(FollowUpQueueReasons.LaneNotRunnable, response.Queued!.Reason);
        Assert.Equal(TaskStates.AutoReview, response.Queued.PromotedFromState);
        Assert.Null(response.Execution);

        var readyFolder = Path.Combine(_watchPath, TaskStates.Ready, "steered");
        Assert.True(Directory.Exists(readyFolder), "the card must move to 2-ready so a run can pick it up");
        Assert.False(Directory.Exists(Path.Combine(_watchPath, TaskStates.AutoReview, "steered")));

        var intent = ReadIntent(readyFolder);
        Assert.NotNull(intent);
        Assert.Equal(ContinueModes.Steer, intent!.Mode);
        Assert.Contains("direct merge", intent.Prompt, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(FollowUpQueueReasons.LaneNotRunnable, intent.SavedReason);

        // Top of Ready: strictly ahead of the card that was already queued.
        harness.Scanner.InvalidateCache();
        var steered = harness.Scanner.FindJob("steered", _watchPath)!;
        var other = harness.Scanner.FindJob("other-ready", _watchPath)!;
        Assert.True(steered.Order < other.Order, $"steered order {steered.Order} must beat {other.Order}");

        Assert.Contains(TimelineEventKinds.FollowUpQueued, ReadTimelineKinds(readyFolder));
    }

    [Fact]
    public async Task ContinueOnEscalatedCard_WhenReadyMoveFails_ReturnsSavedIntent()
    {
        WriteJob("blocked", TaskStates.Escalated);
        File.WriteAllText(Path.Combine(_watchPath, TaskStates.Ready, "blocked"), "conflicting path");
        var harness = Build();

        var response = await harness.Service.ContinueJobAsync(
            "blocked", "Retry with the review findings.", _watchPath);

        Assert.Equal("saved", response.Status);
        Assert.Equal(FollowUpQueueReasons.LaneNotRunnable, response.Queued!.Reason);
        Assert.Null(response.Execution);
        var parkedFolder = Path.Combine(_watchPath, TaskStates.Escalated, "blocked");
        Assert.True(Directory.Exists(parkedFolder));
        Assert.Equal(FollowUpQueueReasons.LaneNotRunnable, ReadIntent(parkedFolder)!.SavedReason);
    }

    [Fact]
    public async Task ContinueOnRemoteConfiguredCard_IsQueued_WithoutALocalProcess()
    {
        WriteJob("remote-card", TaskStates.Progress, phase: LifecyclePhases.LoopWaiting);
        var harness = Build();
        harness.Settings.SetExecutionRunner(ProjectName, "agent-runner-01", remoteExecutionEnabled: true);

        var response = await harness.Service.ContinueJobAsync(
            "remote-card", "Keep the cardinality one-to-one.", _watchPath,
            mode: ContinueModes.Steer,
            reason: "Fix the multi-dependency classification.",
            triggeredBy: "desktop-client");

        Assert.Equal("queued", response.Status);
        Assert.Equal(FollowUpQueueReasons.RemoteExecution, response.Queued!.Reason);
        Assert.Null(response.Execution);

        var readyFolder = Path.Combine(_watchPath, TaskStates.Ready, "remote-card");
        var intent = ReadIntent(readyFolder);
        Assert.NotNull(intent);
        Assert.Equal(FollowUpQueueReasons.RemoteExecution, intent!.SavedReason);
        Assert.Equal("operator desktop-client", intent.TriggeredBy);
        Assert.Equal("Fix the multi-dependency classification.", intent.TriggerReason);

        var claimTrigger = LeaseEndpoints.BuildRemoteClaimTrigger(
            "task-owner", intent, 1, null, "runner-1", "run-2");
        Assert.Equal(RunTriggers.OperatorContinue, claimTrigger.Trigger);
        Assert.Equal("operator desktop-client", claimTrigger.TriggeredBy);
        Assert.Equal("Fix the multi-dependency classification.", claimTrigger.TriggerReason);
        Assert.Contains("Keep the cardinality one-to-one.", claimTrigger.TriggerSource, StringComparison.Ordinal);

        // The remote runner reads prompt.md when it claims the card, so the
        // follow-up has to be in there too.
        Assert.Contains("one-to-one", File.ReadAllText(Path.Combine(readyFolder, "prompt.md")), StringComparison.OrdinalIgnoreCase);

        // Nothing was handed to a local CLI.
        Assert.Null(harness.Router.Get(CliTypes.Claude).GetExecution(TaskIdentity.CreateKey(_watchPath, "remote-card")));
    }

    [Fact]
    public async Task ContinueOnCardWithDeliveryUnderReview_IsQueued()
    {
        // Still physically in 3-progress, but the auto-review worker owns it -
        // exactly the race that produced "active job moved out of 3-progress".
        WriteJob("post-processing", TaskStates.Progress, phase: LifecyclePhases.PostProcessingRunning);
        var harness = Build();

        var response = await harness.Service.ContinueJobAsync(
            "post-processing", "One more thing before you finish.", _watchPath);

        Assert.Equal("queued", response.Status);
        Assert.Equal(FollowUpQueueReasons.DeliveryUnderReview, response.Queued!.Reason);
        Assert.NotNull(ReadIntent(Path.Combine(_watchPath, TaskStates.Ready, "post-processing")));
    }

    [Theory]
    [InlineData(TaskStates.Ready, null)]
    [InlineData(TaskStates.Progress, null)]
    [InlineData(TaskStates.Ready, "high")]
    public async Task RunnableLanes_ReachTheRunner_InsteadOfTheAdmissionQueue(string lane, string? level)
    {
        // The admission must stay out of the way of the ordinary local path. To
        // prove the follow-up got past it without spawning a CLI on the test
        // host, the runner's only slot is occupied first: the refusal that comes
        // back is then the runner's busy check, not the lane guard.
        WriteJob("runnable", lane, phase: lane == TaskStates.Progress ? LifecyclePhases.ExecutionRunning : null);
        WriteJob("slot-hog", TaskStates.Progress, phase: LifecyclePhases.ExecutionRunning, order: 2);
        var harness = Build();
        ClaimRun(
            ResolveRunner(harness.Service), "slot-hog",
            Path.Combine(_watchPath, TaskStates.Progress, "slot-hog"),
            followup: null, mode: null);

        var response = await harness.Service.ContinueJobAsync(
            "runnable", "Carry on.", _watchPath,
            thinkingLevelOverride: level,
            reason: "Retry after the other task completes.",
            triggeredBy: "desktop-client");

        Assert.Equal("queued", response.Status);
        Assert.Equal(FollowUpQueueReasons.ProjectBusy, response.Queued!.Reason);
        var saved = ReadIntent(Path.Combine(_watchPath, TaskStates.Ready, "runnable"));
        Assert.NotNull(saved);
        Assert.Equal("operator desktop-client", saved!.TriggeredBy);
        Assert.Equal(level is not null, saved.UseCardRoute);
        Assert.Equal("Retry after the other task completes.", saved.TriggerReason);
    }

    [Fact]
    public void WatchdogStopDuringLocalFollowUp_PreservesTheIntentAndTheTimelineEvent()
    {
        const string slug = "killed-mid-steer";
        WriteJob(slug, TaskStates.Progress, phase: LifecyclePhases.ExecutionRunning);
        var harness = Build();
        var runner = ResolveRunner(harness.Service);
        var progressFolder = Path.Combine(_watchPath, TaskStates.Progress, slug);

        ClaimRun(runner, slug, progressFolder, "Do NOT squash the commits.", ContinueModes.Steer);

        // The exact call the lane watchdog makes when it finds the active job
        // outside 3-progress.
        var cleared = runner.ClearActiveJobIfMatches(
            slug, "active job moved out of 3-progress (now in 4-auto-review)");

        Assert.True(cleared);
        var intent = ReadIntent(progressFolder);
        Assert.NotNull(intent);
        Assert.Equal(ContinueModes.Steer, intent!.Mode);
        Assert.Contains("squash", intent.Prompt, StringComparison.OrdinalIgnoreCase);
        Assert.True(FollowUpQueueReasons.IsRunStopped(intent.SavedReason), intent.SavedReason);
        Assert.Contains("moved out of 3-progress", intent.SavedReason, StringComparison.Ordinal);
        Assert.Contains(TimelineEventKinds.FollowUpPreserved, ReadTimelineKinds(progressFolder));
    }

    [Fact]
    public void StopAfterTheCliExited_DoesNotResurrectAConsumedFollowUp()
    {
        // A run whose CLI already finished has delivered the follow-up. The
        // trailing lane move to 4-auto-review must not re-save it as pending.
        const string slug = "finished-run";
        WriteJob(slug, TaskStates.Progress, phase: LifecyclePhases.ExecutionRunning);
        var harness = Build();
        var runner = ResolveRunner(harness.Service);
        var progressFolder = Path.Combine(_watchPath, TaskStates.Progress, slug);

        var run = ClaimRun(runner, slug, progressFolder, "Already delivered.", ContinueModes.Continue);
        run.TryReleaseExecutionSlot();

        runner.ClearActiveJobIfMatches(slug, "active job moved out of 3-progress (now in 4-auto-review)");

        Assert.Null(ReadIntent(progressFolder));
    }

    [Fact]
    public void ClaimedFollowUp_IsStashedUntilMatchingWorkerStart_ThenRecordedInHistory()
    {
        const string slug = "remote-follow-up";
        WriteJob(slug, TaskStates.Ready);
        var harness = Build();
        const string prompt = "Use the already approved recovery branch.";
        var saved = harness.Mutations.SavePendingIntent(
            slug,
            ContinueModes.Steer,
            prompt,
            FollowUpQueueReasons.RemoteExecution,
            activeJobId: null,
            watchPath: _watchPath,
            author: "human:owner")!;
        var folder = Path.Combine(_watchPath, TaskStates.Ready, slug);

        var stashed = harness.Mutations.ReadAndStashPendingIntent(folder);

        Assert.Equal(saved.Prompt, stashed!.Prompt);
        Assert.False(File.Exists(Path.Combine(folder, "pending-intent.json")));
        Assert.True(File.Exists(Path.Combine(folder, "pending-intent.consumed.json")));
        Assert.Equal(
            PendingIntentAcknowledgeResult.HashMismatch,
            harness.Mutations.AcknowledgeStashedPendingIntent(folder, "wrong", "run-1"));

        var result = harness.Mutations.AcknowledgeStashedPendingIntent(
            folder,
            AgentStudio.TaskServer.Contracts.FollowUpPromptDigest.Compute(prompt),
            "run-1",
            source: "remote-heartbeat");

        Assert.Equal(PendingIntentAcknowledgeResult.Consumed, result);
        Assert.False(File.Exists(Path.Combine(folder, "pending-intent.consumed.json")));
        var receipt = Assert.Single(
            harness.Timeline.ReadAll(folder),
            row => row.Kind == TimelineEventKinds.FollowUpConsumed);
        Assert.Equal("run-1", receipt.RunId);
        Assert.Equal("steer", receipt.Details!["mode"]);
        Assert.Equal("human:owner", receipt.Details["author"]);
    }

    [Fact]
    public void FailedClaim_RollsStashedFollowUpBackToTheQueue()
    {
        const string slug = "failed-claim";
        WriteJob(slug, TaskStates.Ready);
        var harness = Build();
        var folder = Path.Combine(_watchPath, TaskStates.Ready, slug);
        harness.Mutations.SavePendingIntent(
            slug, ContinueModes.Continue, "Try this again.", "remote-claim",
            activeJobId: null, watchPath: _watchPath);

        Assert.NotNull(harness.Mutations.ReadAndStashPendingIntent(folder));
        harness.Mutations.RollbackStashedPendingIntent(folder);

        Assert.NotNull(ReadIntent(folder));
        Assert.False(File.Exists(Path.Combine(folder, "pending-intent.consumed.json")));
    }

    [Fact]
    public async Task PickupOverlappingSave_ReturnsReservedBytes_AndKeepsNewerSaveQueued()
    {
        const string slug = "pickup-save-race";
        WriteJob(slug, TaskStates.Ready);
        var harness = Build();
        var folder = Path.Combine(_watchPath, TaskStates.Ready, slug);
        Save("intent A");
        using var read = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        harness.Mutations.PendingIntentCheckpoint = stage =>
        {
            if (stage != "reservation-read") return;
            read.Set();
            Assert.True(resume.Wait(TimeSpan.FromSeconds(30)), "pickup was not released");
        };

        var pickup = Task.Run(() => harness.Mutations.ReadAndStashPendingIntent(folder));
        Task<PendingIntent?>? save = null;
        try
        {
            Assert.True(read.Wait(TimeSpan.FromSeconds(30)), "pickup did not reach its read barrier");
            using var saveStarted = new ManualResetEventSlim();
            save = Task.Run(() =>
            {
                saveStarted.Set();
                return Save("intent B");
            });
            Assert.True(saveStarted.Wait(TimeSpan.FromSeconds(30)));
            // Replay the historical read-A/save-B/rename schedule if pickup
            // does not hold the task gate. With the fix, B waits for release.
            if (Monitor.TryEnter(TaskJsonFile.SyncRoot(folder)))
            {
                Monitor.Exit(TaskJsonFile.SyncRoot(folder));
                Assert.NotNull(await save.WaitAsync(TimeSpan.FromSeconds(30)));
            }
        }
        finally
        {
            resume.Set();
            await pickup.WaitAsync(TimeSpan.FromSeconds(30));
            if (save is not null) await save.WaitAsync(TimeSpan.FromSeconds(30));
        }

        var returned = await pickup;
        Assert.Equal("intent A", returned!.Prompt);
        Assert.Equal(returned, harness.Mutations.ReadStashedPendingIntent(folder));
        Assert.Equal("intent B", ReadIntent(folder)!.Prompt);

        PendingIntent? Save(string prompt) => harness.Mutations.SavePendingIntent(
            slug, ContinueModes.Continue, prompt, "race", null, _watchPath);
    }

    [Fact]
    public async Task AcknowledgementOverlappingReservation_CannotDeleteNewerStash()
    {
        const string slug = "ack-reserve-race";
        WriteJob(slug, TaskStates.Ready);
        var harness = Build();
        var folder = Path.Combine(_watchPath, TaskStates.Ready, slug);
        Save("intent A");
        Assert.NotNull(harness.Mutations.ReadAndStashPendingIntent(folder));
        Save("intent B");
        using var read = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        harness.Mutations.PendingIntentCheckpoint = stage =>
        {
            if (stage != "acknowledgement-read") return;
            read.Set();
            Assert.True(resume.Wait(TimeSpan.FromSeconds(30)), "acknowledgement was not released");
        };
        var acknowledgement = Task.Run(() => harness.Mutations.AcknowledgeStashedPendingIntent(
            folder, AgentStudio.TaskServer.Contracts.FollowUpPromptDigest.Compute("intent A"), "run-A"));
        Task<PendingIntent?>? reservation = null;
        try
        {
            Assert.True(read.Wait(TimeSpan.FromSeconds(30)), "acknowledgement did not reach its read barrier");
            using var reservationStarted = new ManualResetEventSlim();
            reservation = Task.Run(() =>
            {
                reservationStarted.Set();
                return harness.Mutations.ReadAndStashPendingIntent(folder);
            });
            Assert.True(reservationStarted.Wait(TimeSpan.FromSeconds(30)));
            if (Monitor.TryEnter(TaskJsonFile.SyncRoot(folder)))
            {
                Monitor.Exit(TaskJsonFile.SyncRoot(folder));
                await reservation.WaitAsync(TimeSpan.FromSeconds(30));
            }
        }
        finally
        {
            resume.Set();
            await acknowledgement.WaitAsync(TimeSpan.FromSeconds(30));
            if (reservation is not null) await reservation.WaitAsync(TimeSpan.FromSeconds(30));
        }

        Assert.Equal(PendingIntentAcknowledgeResult.Consumed, await acknowledgement);
        Assert.Equal("intent B", (await reservation!)!.Prompt);
        Assert.Equal(await reservation!, harness.Mutations.ReadStashedPendingIntent(folder));

        void Save(string prompt) => Assert.NotNull(harness.Mutations.SavePendingIntent(
            slug, ContinueModes.Continue, prompt, "race", null, _watchPath));
    }

    [Fact]
    public void Restart_retries_failed_receipt_deletion_after_discard_without_replaying_the_round()
    {
        const string slug = "receipt-delete-retry";
        WriteJob(slug, TaskStates.Ready);
        var harness = Build();
        var folder = Path.Combine(_watchPath, TaskStates.Ready, slug);
        DeliveryFailureEvidence.Write(folder, "first failure");
        var prompt = DeliveryFailureEvidence.Append(folder, "Repair the test.");
        Assert.NotNull(harness.Mutations.SavePendingIntent(
            slug, ContinueModes.Continue, prompt, "gate", null, _watchPath));
        DeliveryFailureEvidence.RecordGate(folder,
            new(AgentStudio.Gates.BuildTestGateVerdict.Ok, 0, 10, "", "green", true, false));

        // A directory at the receipt location makes File.Delete fail even as root.
        var receipt = Path.Combine(folder, DeliveryFailureEvidence.RelativePath);
        File.Move(receipt, receipt + ".held");
        Directory.CreateDirectory(receipt);
        Assert.True(harness.Mutations.DiscardPendingIntent(folder));
        var restarted = Build();
        Assert.Contains(restarted.Transitions.ReconcilePendingIntents().Failures,
            item => item.Contains("gate-receipt-cleanup-failed", StringComparison.Ordinal));
        Assert.Null(ReadIntent(folder));

        Directory.Delete(receipt);
        File.Move(receipt + ".held", receipt);
        Assert.Empty(restarted.Transitions.ReconcilePendingIntents().Failures);
        Assert.False(File.Exists(receipt));
        DeliveryFailureEvidence.Write(folder, "new failure");
        Assert.Empty(restarted.Transitions.ReconcilePendingIntents().Failures);
        Assert.Equal("new failure", DeliveryFailureEvidence.Read(folder));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{")]
    public void Passing_gate_retains_receipt_until_an_unreadable_round_is_resolved(string content)
    {
        const string slug = "unreadable-round";
        WriteJob(slug, TaskStates.Ready);
        var harness = Build();
        var folder = Path.Combine(_watchPath, TaskStates.Ready, slug);
        DeliveryFailureEvidence.Write(folder, "retain this");
        var pending = Path.Combine(folder, "pending-intent.json");
        File.WriteAllText(pending, content);
        DeliveryFailureEvidence.RecordGate(folder,
            new(AgentStudio.Gates.BuildTestGateVerdict.Ok, 0, 10, "", "green", true, false));
        Assert.Equal("retain this", DeliveryFailureEvidence.Read(folder));

        File.Delete(pending);
        Assert.Empty(harness.Transitions.ReconcilePendingIntents().Failures);
        Assert.Null(DeliveryFailureEvidence.Read(folder));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Passing_gate_defers_cleanup_across_reservation_and_rollback_until_discard(bool newFailure)
    {
        const string slug = "receipt-delivery";
        WriteJob(slug, TaskStates.Ready);
        var harness = Build();
        var folder = Path.Combine(_watchPath, TaskStates.Ready, slug);
        DeliveryFailureEvidence.Write(folder, "first failure");
        var prompt = DeliveryFailureEvidence.Append(folder, "Fix the failing test.");
        Assert.NotNull(harness.Mutations.SavePendingIntent(
            slug, ContinueModes.Continue, prompt, "gate", null, _watchPath));
        Assert.NotNull(harness.Mutations.ReadAndStashPendingIntent(folder));
        DeliveryFailureEvidence.RecordGate(folder,
            new(AgentStudio.Gates.BuildTestGateVerdict.Ok, 0, 10, "", "green", true, false));
        Assert.Equal("first failure", DeliveryFailureEvidence.Read(folder));
        harness.Mutations.RollbackStashedPendingIntent(folder);
        Assert.Equal("first failure", DeliveryFailureEvidence.Read(folder));

        if (newFailure) DeliveryFailureEvidence.Write(folder, "second failure");
        Assert.True(harness.Mutations.DiscardPendingIntent(folder));
        Assert.Equal(newFailure ? "second failure" : null, DeliveryFailureEvidence.Read(folder));
    }

    [Fact]
    public void NewPickup_PreservesUnresolvedReservation_AndLatestQueuedSave()
    {
        const string slug = "reservation-owner";
        WriteJob(slug, TaskStates.Ready);
        var harness = Build();
        var folder = Path.Combine(_watchPath, TaskStates.Ready, slug);
        Save("intent A");
        var first = harness.Mutations.ReadAndStashPendingIntent(folder);
        Save("intent B");
        Save("intent C");

        Assert.Null(harness.Mutations.ReadAndStashPendingIntent(folder));
        Assert.Equal(first, harness.Mutations.ReadStashedPendingIntent(folder));
        Assert.Equal("intent C", ReadIntent(folder)!.Prompt);

        harness.Mutations.RollbackStashedPendingIntent(folder);
        Assert.Null(harness.Mutations.ReadStashedPendingIntent(folder));
        Assert.Equal("intent C", ReadIntent(folder)!.Prompt);

        void Save(string prompt) => Assert.NotNull(harness.Mutations.SavePendingIntent(
            slug, ContinueModes.Continue, prompt, "latest-wins", null, _watchPath));
    }

    [Theory]
    [InlineData("remote-worker-start-heartbeat")]
    [InlineData("startup-reconciliation")]
    public void OldAcknowledgement_WithIdenticalPrompt_CannotConsumeNewReservation(string source)
    {
        const string slug = "ack-replay";
        const string prompt = "Repeat the requested check.";
        WriteJob(slug, TaskStates.Ready);
        var harness = Build();
        var folder = Path.Combine(_watchPath, TaskStates.Ready, slug);
        var hash = AgentStudio.TaskServer.Contracts.FollowUpPromptDigest.Compute(prompt);
        Save();
        Assert.NotNull(harness.Mutations.ReadAndStashPendingIntent(folder));
        Assert.Equal(PendingIntentAcknowledgeResult.Consumed,
            harness.Mutations.AcknowledgeStashedPendingIntent(folder, hash, "old-run", source: source));
        Save();
        var newer = harness.Mutations.ReadAndStashPendingIntent(folder);

        Assert.Equal(PendingIntentAcknowledgeResult.AlreadyResolved,
            harness.Mutations.AcknowledgeStashedPendingIntent(folder, hash, "old-run", source: source));
        Assert.Equal(newer, harness.Mutations.ReadStashedPendingIntent(folder));
        Assert.Equal(PendingIntentAcknowledgeResult.Consumed,
            harness.Mutations.AcknowledgeStashedPendingIntent(folder, hash, "new-run", source: source));
        Assert.Equal(2, harness.Timeline.ReadAll(folder).Count(row => row.Kind == TimelineEventKinds.FollowUpConsumed));

        void Save() => Assert.NotNull(harness.Mutations.SavePendingIntent(
            slug, ContinueModes.Continue, prompt, "replay", null, _watchPath));
    }

    [Fact]
    public void AcknowledgementRetry_AfterReceiptBeforeDelete_RemovesOnlyItsRecordedIntent()
    {
        const string slug = "receipt-before-delete";
        const string prompt = "Deliver exactly once.";
        WriteJob(slug, TaskStates.Ready);
        var harness = Build();
        var folder = Path.Combine(_watchPath, TaskStates.Ready, slug);
        Assert.NotNull(harness.Mutations.SavePendingIntent(
            slug, ContinueModes.Continue, prompt, "retry", null, _watchPath));
        Assert.NotNull(harness.Mutations.ReadAndStashPendingIntent(folder));
        using var reserved = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "pending-intent.consumed.json")));
        var intentId = reserved.RootElement.GetProperty("intentId").GetString();
        harness.Mutations.PendingIntentCheckpoint = stage =>
        {
            if (stage == "acknowledgement-receipt") throw new IOException("Interrupted before stash deletion.");
        };
        var hash = AgentStudio.TaskServer.Contracts.FollowUpPromptDigest.Compute(prompt);
        Assert.Equal(PendingIntentAcknowledgeResult.InvalidStash,
            harness.Mutations.AcknowledgeStashedPendingIntent(folder, hash, "run-1"));
        Assert.NotNull(harness.Mutations.ReadStashedPendingIntent(folder));
        var receipt = Assert.Single(harness.Timeline.ReadAll(folder), row => row.Kind == TimelineEventKinds.FollowUpConsumed);
        Assert.False(string.IsNullOrWhiteSpace(intentId));
        Assert.Equal(intentId, receipt.Details!["intentId"]);

        harness.Mutations.PendingIntentCheckpoint = null;
        Assert.Equal(PendingIntentAcknowledgeResult.AlreadyResolved,
            harness.Mutations.AcknowledgeStashedPendingIntent(folder, hash, "run-1"));
        Assert.Null(harness.Mutations.ReadStashedPendingIntent(folder));
        Assert.Single(harness.Timeline.ReadAll(folder), row => row.Kind == TimelineEventKinds.FollowUpConsumed);
    }

    [Theory]
    [InlineData("local-process-start")]
    [InlineData("startup-reconciliation")]
    public void LocalContinuations_CanReuseSessionId_WithIdenticalPrompt(string secondSource)
    {
        const string slug = "reused-local-session";
        const string prompt = "Repeat the requested check.";
        WriteJob(slug, TaskStates.Ready);
        var harness = Build();
        var folder = Path.Combine(_watchPath, TaskStates.Ready, slug);
        for (var round = 0; round < 2; round++)
        {
            Assert.NotNull(harness.Mutations.SavePendingIntent(
                slug, ContinueModes.Continue, prompt, "local-continue", null, _watchPath));
            Assert.NotNull(harness.Mutations.ReadAndStashPendingIntent(folder));
            Assert.Equal(PendingIntentAcknowledgeResult.Consumed,
                harness.Mutations.AcknowledgeStashedPendingIntent(
                    folder, AgentStudio.TaskServer.Contracts.FollowUpPromptDigest.Compute(prompt),
                    "shared-session", source: round == 0 ? "local-process-start" : secondSource));
        }
        Assert.Equal(2, harness.Timeline.ReadAll(folder).Count(row => row.Kind == TimelineEventKinds.FollowUpConsumed));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{broken")]
    public void InvalidReservation_IsRestoredWithoutLosingQueuedBytes(string raw)
    {
        const string slug = "invalid-reservation";
        WriteJob(slug, TaskStates.Ready);
        var harness = Build();
        var folder = Path.Combine(_watchPath, TaskStates.Ready, slug);
        var canonical = Path.Combine(folder, "pending-intent.json");
        File.WriteAllText(canonical, raw);

        Assert.Null(harness.Mutations.ReadAndStashPendingIntent(folder));
        Assert.Equal(raw, File.ReadAllText(canonical));
        Assert.False(File.Exists(Path.Combine(folder, "pending-intent.consumed.json")));
    }

    [Fact]
    public void FailedAtomicSave_PreservesPreviouslyQueuedIntent()
    {
        const string slug = "failed-save";
        WriteJob(slug, TaskStates.Ready);
        var writer = new FailingPendingIntentWriter();
        var harness = Build(fileWriter: writer);
        var folder = Path.Combine(_watchPath, TaskStates.Ready, slug);
        Assert.NotNull(harness.Mutations.SavePendingIntent(
            slug, ContinueModes.Continue, "intent A", "save", null, _watchPath));
        writer.Fail = true;

        Assert.Null(harness.Mutations.SavePendingIntent(
            slug, ContinueModes.Continue, "intent B", "save", null, _watchPath));
        Assert.Equal("intent A", ReadIntent(folder)!.Prompt);
    }

    [Fact]
    public async Task Failed_round_publication_leaves_the_card_in_review_and_retry_publishes_the_route_with_the_prompt()
    {
        const string slug = "route-retry";
        WriteJob(slug, TaskStates.HumanReview);
        var folder = Path.Combine(_watchPath, TaskStates.HumanReview, slug);
        QuotaFallbackMarker.Write(folder, new QuotaFallbackRecord { CliType = CliTypes.Claude });
        var writer = new FailingPendingIntentWriter { Fail = true };
        var harness = Build(fileWriter: writer);
        Task<ContinueJobResponse> Continue() => harness.Service.ContinueJobAsync(slug, "Check the round.", _watchPath,
            cliTypeOverride: CliTypes.Codex, modelOverride: ModelIds.Gpt62Sol, thinkingLevelOverride: "high");

        var failure = await Assert.ThrowsAsync<TaskOperationException>(Continue);
        Assert.Equal(500, failure.Status);
        var published = Build().Scanner.FindJob(slug, _watchPath)!;
        Assert.Equal((CliTypes.Codex, ModelIds.Gpt62Sol, "high"),
            (published.CliType, published.Model, published.ThinkingLevel));
        Assert.NotNull(published.NextRoundRouteSetAt);
        Assert.Null(ReadIntent(folder));
        Assert.NotNull(QuotaFallbackMarker.TryRead(folder));
        Assert.False(Directory.Exists(Path.Combine(_watchPath, TaskStates.Ready, slug)));

        writer.Fail = false;
        Assert.Equal("queued", (await Continue()).Status);
        var ready = Path.Combine(_watchPath, TaskStates.Ready, slug);
        Assert.Null(QuotaFallbackMarker.TryRead(ready));
        var recovered = Build().Scanner.FindJob(slug, _watchPath)!;
        Assert.Equal((CliTypes.Codex, ModelIds.Gpt62Sol, "high"),
            (recovered.CliType, recovered.Model, recovered.ThinkingLevel));
        Assert.NotNull(recovered.NextRoundRouteSetAt);
        Assert.True(recovered.PendingIntent?.UseCardRoute);
        Assert.Equal("Check the round.", recovered.PendingIntent!.Prompt);
    }

    private sealed class FailingPendingIntentWriter : IAtomicJsonFileWriter
    {
        public bool Fail { get; set; }
        public void Write(string path, string content)
        {
            if (Fail && Path.GetFileName(path) == "pending-intent.json")
                throw new IOException("Injected pending-intent publication failure.");
            new AtomicJsonFileWriter().ReplaceExisting(path, content);
        }
    }

    [Fact]
    public async Task EnteringTerminalLane_SupersedesQueuedFollowUpIntoHistory()
    {
        const string slug = "completed-with-follow-up";
        WriteJob(slug, TaskStates.Ready);
        var harness = Build();
        harness.Mutations.SavePendingIntent(
            slug, ContinueModes.Continue, "This must not replay.", "operator-continue",
            activeJobId: null, watchPath: _watchPath);
        Assert.NotNull(harness.Mutations.ReadAndStashPendingIntent(
            Path.Combine(_watchPath, TaskStates.Ready, slug)));

        var moved = await harness.Transitions.MoveAsync(
            slug,
            TaskStates.Archive,
            _watchPath,
            suppressProductExecution: true);

        Assert.Equal(MoveJobStatus.Success, moved.Status);
        var folder = Path.Combine(_watchPath, TaskStates.Archive, slug);
        Assert.Null(ReadIntent(folder));
        var receipt = Assert.Single(
            harness.Timeline.ReadAll(folder),
            row => row.Kind == TimelineEventKinds.FollowUpSuperseded);
        Assert.Equal("superseded-by-completion", receipt.Details!["state"]);
    }

    [Fact]
    public async Task TerminalTransition_SupersedeFailureLeavesNonReplayableStashForReconciliation()
    {
        const string slug = "terminal-supersede-failure";
        WriteJob(slug, TaskStates.Ready);
        var harness = Build(supersedeFailuresBeforeSuccess: 2);
        harness.Mutations.SavePendingIntent(
            slug, ContinueModes.Continue, "Do not replay this prompt.", "operator-continue",
            activeJobId: null, watchPath: _watchPath);

        var failed = await harness.Transitions.MoveAsync(
            slug,
            TaskStates.Archive,
            _watchPath,
            suppressProductExecution: true);

        Assert.Equal(MoveJobStatus.PendingIntentSupersedeFailed, failed.Status);
        Assert.Contains("terminal transition landed", failed.Message, StringComparison.Ordinal);
        Assert.Equal(2, Assert.IsType<FailingSupersedeMutationService>(harness.Mutations).SupersedeCalls);
        var archivedFolder = Path.Combine(_watchPath, TaskStates.Archive, slug);
        Assert.Null(ReadIntent(archivedFolder));
        Assert.True(File.Exists(Path.Combine(archivedFolder, "pending-intent.consumed.json")));

        var retried = harness.Transitions.ReconcilePendingIntents();

        Assert.Equal(1, retried.Superseded);
        Assert.Null(ReadIntent(archivedFolder));
        Assert.False(File.Exists(Path.Combine(archivedFolder, "pending-intent.consumed.json")));
        Assert.Contains(
            harness.Timeline.ReadAll(archivedFolder),
            row => row.Kind == TimelineEventKinds.FollowUpSuperseded);
    }

    [Fact]
    public async Task RefusedTerminalMove_RestoresQueuedFollowUpWithoutCompletionReceipt()
    {
        const string slug = "refused-terminal-move";
        WriteJob(slug, TaskStates.Ready);
        var harness = Build();
        harness.Mutations.SavePendingIntent(
            slug, ContinueModes.Continue, "Still needed after the failed move.", "operator-continue",
            activeJobId: null, watchPath: _watchPath);
        var blockedTarget = Path.Combine(_watchPath, TaskStates.Archive, slug);
        File.WriteAllText(blockedTarget, "Occupied by a file.");

        var failed = await harness.Transitions.MoveAsync(
            slug, TaskStates.Archive, _watchPath, suppressProductExecution: true);

        Assert.Equal(MoveJobStatus.TargetFolderExists, failed.Status);
        var readyFolder = Path.Combine(_watchPath, TaskStates.Ready, slug);
        Assert.Equal("Still needed after the failed move.", ReadIntent(readyFolder)?.Prompt);
        Assert.False(File.Exists(Path.Combine(readyFolder, "pending-intent.consumed.json")));
        Assert.DoesNotContain(
            harness.Timeline.ReadAll(readyFolder),
            row => row.Kind == TimelineEventKinds.FollowUpSuperseded);

        File.Delete(blockedTarget);
        var retried = await harness.Transitions.MoveAsync(
            slug, TaskStates.Archive, _watchPath, suppressProductExecution: true);
        Assert.Equal(MoveJobStatus.Success, retried.Status);
        Assert.Null(ReadIntent(Path.Combine(_watchPath, TaskStates.Archive, slug)));
    }

    [Fact]
    public void StartupReconciliation_SupersedeFailureIsReportedAndLaterPassClearsIt()
    {
        const string slug = "reconciliation-supersede-failure";
        WriteJob(slug, TaskStates.Completed);
        var harness = Build(supersedeFailuresBeforeSuccess: 2);
        harness.Mutations.SavePendingIntent(
            slug, ContinueModes.Steer, "Already obsolete.", "operator-continue",
            activeJobId: null, watchPath: _watchPath);
        var folder = Path.Combine(_watchPath, TaskStates.Completed, slug);

        var failed = harness.Transitions.ReconcilePendingIntents();

        Assert.Equal(0, failed.Superseded);
        Assert.Contains(failed.Failures, item => item.Contains("pending-intent-supersede-failed", StringComparison.Ordinal));
        Assert.NotNull(ReadIntent(folder));

        var recovered = harness.Transitions.ReconcilePendingIntents();

        Assert.Equal(1, recovered.Superseded);
        Assert.Empty(recovered.Failures);
        Assert.Null(ReadIntent(folder));
        Assert.Contains(
            harness.Timeline.ReadAll(folder),
            row => row.Kind == TimelineEventKinds.FollowUpSuperseded);
    }

    [Theory]
    [InlineData("review")]
    [InlineData("lane_changed")]
    public void StartupReconciliation_UnrelatedLaterActivityLeavesIntentQueued(string eventKind)
    {
        WriteJob("queued", TaskStates.HumanReview);
        var harness = Build();
        var intent = harness.Mutations.SavePendingIntent(
            "queued", ContinueModes.Steer, "Still queued.", "remote-execution",
            activeJobId: null, watchPath: _watchPath)!;
        harness.Sessions.AppendSessionEvent(
            "queued",
            new SessionEvent
            {
                Ts = intent.SavedAt.AddSeconds(1),
                Kind = eventKind,
                Cli = "remote-runner",
                RunAttemptId = "unrelated-event",
                FinishedAt = intent.SavedAt.AddSeconds(2),
                Result = "done",
            },
            _watchPath);

        var outcome = harness.Transitions.ReconcilePendingIntents();

        Assert.Equal(1, outcome.Inspected);
        Assert.Equal(0, outcome.Delivered);
        Assert.Single(outcome.Undecided);
        Assert.Equal("Still queued.", ReadIntent(
            Path.Combine(_watchPath, TaskStates.HumanReview, "queued"))!.Prompt);
    }

    [Fact]
    public void StartupReconciliation_MatchingPromptHashConvertsIntentWithoutTerminalOutcome()
    {
        WriteJob("acknowledged", TaskStates.HumanReview);
        var harness = Build();
        var intent = harness.Mutations.SavePendingIntent(
            "acknowledged", ContinueModes.Steer, "Already delivered.", "remote-execution",
            activeJobId: null, watchPath: _watchPath)!;
        harness.Sessions.AppendSessionEvent(
            "acknowledged",
            new SessionEvent
            {
                Ts = intent.SavedAt.AddSeconds(1),
                Kind = "continue",
                Cli = "remote-runner",
                RunAttemptId = "run-acknowledged",
                StartedPromptSha256 = AgentStudio.TaskServer.Contracts.FollowUpPromptDigest.Compute(intent.Prompt),
            },
            _watchPath);

        var outcome = harness.Transitions.ReconcilePendingIntents();

        Assert.Equal(1, outcome.Inspected);
        Assert.Equal(1, outcome.Delivered);
        Assert.Empty(outcome.Undecided);
        Assert.Empty(outcome.Failures);
        var folder = Path.Combine(_watchPath, TaskStates.HumanReview, "acknowledged");
        Assert.Null(ReadIntent(folder));
        Assert.Contains(
            harness.Timeline.ReadAll(folder),
            row => row.Kind == TimelineEventKinds.FollowUpConsumed
                   && row.RunId == "run-acknowledged");
    }

    [Fact]
    public void StartupReconciliation_RetriesStashedIntentAfterConfirmedStartHistoryWriteFailure()
    {
        const string slug = "local-start-history-failure";
        WriteJob(slug, TaskStates.Progress);
        var harness = Build();
        var intent = harness.Mutations.SavePendingIntent(
            slug, ContinueModes.Steer, "Keep the approved change.", "project-busy",
            activeJobId: null, watchPath: _watchPath)!;
        var folder = Path.Combine(_watchPath, TaskStates.Progress, slug);
        var hash = AgentStudio.TaskServer.Contracts.FollowUpPromptDigest.Compute(intent.Prompt);
        Assert.NotNull(harness.Mutations.ReadAndStashPendingIntent(folder));
        Assert.True(harness.Sessions.AppendSessionEvent(slug, new SessionEvent
        {
            Ts = intent.SavedAt.AddSeconds(1),
            Kind = "continue",
            Cli = CliTypes.Claude,
            StartedPromptSha256 = hash,
        }, _watchPath));

        var timelinePath = TaskPaths.TimelineLog(folder);
        var originalTimeline = File.Exists(timelinePath) ? File.ReadAllText(timelinePath) : string.Empty;
        if (File.Exists(timelinePath)) File.Delete(timelinePath);
        Directory.CreateDirectory(timelinePath);
        Assert.Equal(PendingIntentAcknowledgeResult.HistoryWriteFailed,
            harness.Mutations.AcknowledgeStashedPendingIntent(folder, hash, "local-run"));

        var failed = harness.Transitions.ReconcilePendingIntents();
        Assert.Contains(failed.Failures, item => item.Contains("HistoryWriteFailed", StringComparison.Ordinal));
        Assert.True(File.Exists(Path.Combine(folder, "pending-intent.consumed.json")));

        Directory.Delete(timelinePath);
        File.WriteAllText(timelinePath, originalTimeline);
        var recovered = harness.Transitions.ReconcilePendingIntents();

        Assert.Equal(1, recovered.Delivered);
        Assert.Empty(recovered.Failures);
        Assert.False(File.Exists(Path.Combine(folder, "pending-intent.consumed.json")));
        Assert.Contains(harness.Timeline.ReadAll(folder), row =>
            row.Kind == TimelineEventKinds.FollowUpConsumed
            && row.Details!["promptSha256"] == hash);
    }

    [Fact]
    public void StartupReconciliation_StashedIntentWithoutConfirmedStartRemainsUndecided()
    {
        const string slug = "unstarted-stash";
        WriteJob(slug, TaskStates.Progress);
        var harness = Build();
        harness.Mutations.SavePendingIntent(
            slug, ContinueModes.Steer, "Still waiting for a worker.", "remote-execution",
            activeJobId: null, watchPath: _watchPath);
        var folder = Path.Combine(_watchPath, TaskStates.Progress, slug);
        Assert.NotNull(harness.Mutations.ReadAndStashPendingIntent(folder));

        var outcome = harness.Transitions.ReconcilePendingIntents();

        Assert.Equal(0, outcome.Delivered);
        Assert.Single(outcome.Undecided);
        Assert.True(File.Exists(Path.Combine(folder, "pending-intent.consumed.json")));
    }

    [Fact]
    public void StartupReconciliation_LegacyCodingRunWithTerminalOutcomeConvertsIntent()
    {
        WriteJob("legacy", TaskStates.HumanReview);
        var harness = Build();
        var intent = harness.Mutations.SavePendingIntent(
            "legacy", ContinueModes.Continue, "Legacy delivered prompt.", "remote-execution",
            activeJobId: null, watchPath: _watchPath)!;
        var startedAt = intent.SavedAt.AddSeconds(1);
        harness.Sessions.AppendSessionEvent(
            "legacy",
            new SessionEvent
            {
                Ts = startedAt,
                Kind = "start",
                Cli = "remote-runner",
                RunAttemptId = "run-legacy",
                FinishedAt = startedAt.AddMinutes(2),
                Result = "done",
                Status = "completed",
            },
            _watchPath);

        var outcome = harness.Transitions.ReconcilePendingIntents();

        Assert.Equal(1, outcome.Delivered);
        Assert.Empty(outcome.Undecided);
        Assert.Null(ReadIntent(Path.Combine(_watchPath, TaskStates.HumanReview, "legacy")));
    }

    [Fact]
    public void StartupReconciliation_PreStartClaimFailureLeavesIntentQueued()
    {
        WriteJob("pre-start-failure", TaskStates.HumanReview);
        var harness = Build();
        var intent = harness.Mutations.SavePendingIntent(
            "pre-start-failure", ContinueModes.Continue, "Retry after rollback.", "remote-execution",
            activeJobId: null, watchPath: _watchPath)!;
        harness.Sessions.AppendSessionEvent(
            "pre-start-failure",
            new SessionEvent
            {
                Ts = intent.SavedAt.AddSeconds(1),
                Kind = "start",
                Cli = "remote-runner",
                RunAttemptId = "run-never-started",
                Status = "claim-failed",
            },
            _watchPath);

        var outcome = harness.Transitions.ReconcilePendingIntents();

        Assert.Equal(0, outcome.Delivered);
        Assert.Single(outcome.Undecided);
        Assert.Equal("Retry after rollback.", ReadIntent(
            Path.Combine(_watchPath, TaskStates.HumanReview, "pre-start-failure"))!.Prompt);
    }

    /// <summary>
    /// AGT-3056: an operator continue after a ProductFailure is a fix round. The
    /// reviewed fenced result is written as the card's continuation base before
    /// the card reaches Ready, the claim hands it to the runner, and the queued
    /// prompt states where the round starts.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ContinueAfterProductFailure_QueuesAFixRound_OnTheReviewedResult(bool staleBase)
    {
        WriteJob("fix-me", TaskStates.HumanReview);
        var harness = Build();
        var (reviewAttemptId, resultRef, sha) = SeedSettledReview(harness, "fix-me", ReviewTerminalOutcome.ProductFailure);
        if (staleBase)
            Assert.True(ContinuationBaseStore.Save(Path.Combine(_watchPath, TaskStates.HumanReview, "fix-me"),
                ReviewFixRoundBase.Decide("rev_old", "refs/heads/retired", new string('b', 40),
                    _clock.GetUtcNow().UtcDateTime)!));
        harness.Settings.SetExecutionRunner(ProjectName, "agent-runner-01", remoteExecutionEnabled: true);

        var response = await harness.Service.ContinueJobAsync(
            "fix-me", "Address the review findings.", _watchPath, mode: ContinueModes.Extend);

        Assert.Equal("queued", response.Status);
        var readyFolder = Path.Combine(_watchPath, TaskStates.Ready, "fix-me");
        var claimed = ContinuationBaseStore.ConsumeForClaim(readyFolder)!;
        Assert.Equal(resultRef, claimed.Ref);
        Assert.Equal(sha, claimed.CommitSha);
        Assert.Equal(ReviewFixRoundBase.Reason, claimed.Reason);
        Assert.Equal(reviewAttemptId, claimed.AttemptId);
        Assert.Equal(_clock.GetUtcNow().UtcDateTime, claimed.SavedAtUtc);
        var intent = ReadIntent(readyFolder)!;
        Assert.StartsWith("Address the review findings.", intent.Prompt, StringComparison.Ordinal);
        Assert.Contains(ReviewFixRoundBase.PromptSentence(true), intent.Prompt, StringComparison.Ordinal);
        Assert.DoesNotContain(sha, intent.Prompt, StringComparison.Ordinal);
        var recorded = Assert.Single(harness.Timeline.ReadAll(readyFolder),
            row => row.Kind == TimelineEventKinds.ContinuationBaseRecorded);
        Assert.Equal(ReviewFixRoundBase.SourceOperatorContinue, recorded.Details!["source"]);
        Assert.Equal(resultRef, recorded.Details["ref"]);
    }

    /// <summary>
    /// AGT-3483: a continue round on a card with a recorded result ref starts
    /// from that ref without the prompt naming it. Before, this round started
    /// from the integration branch and lost the delivery the operator meant.
    /// </summary>
    [Theory]
    [InlineData(ContinueModes.Continue)]
    [InlineData(ContinueModes.Steer)]
    [InlineData(ContinueModes.Extend)]
    public async Task ContinueAfterAPassingReview_StartsFromTheLatestResultRef(string mode)
    {
        WriteJob("passed", TaskStates.HumanReview);
        var harness = Build();
        var (_, resultRef, sha) = SeedSettledReview(harness, "passed", ReviewTerminalOutcome.Pass);
        harness.Settings.SetExecutionRunner(ProjectName, "agent-runner-01", remoteExecutionEnabled: true);

        var response = await harness.Service.ContinueJobAsync(
            "passed", "Tighten the wording.", _watchPath, mode: mode, author: "human:operator");

        Assert.Equal("queued", response.Status);
        Assert.Equal(resultRef, response.Base!.Ref);
        Assert.Equal(sha, response.Base.Sha);
        Assert.Equal(ContinueRoundBaseSources.LatestResult, response.Base.Source);
        var readyFolder = Path.Combine(_watchPath, TaskStates.Ready, "passed");
        var claimed = ContinuationBaseStore.ConsumeForClaim(readyFolder)!;
        Assert.Equal(resultRef, claimed.Ref);
        Assert.Equal(sha, claimed.CommitSha);
        Assert.Equal(AgentStudio.TaskServer.Contracts.ContinuationBaseReasons.ContinueRoundResult, claimed.Reason);
        // A plain round keeps its prompt; only a fix round adds the base sentence.
        Assert.Equal("Tighten the wording.", ReadIntent(readyFolder)!.Prompt.Trim());
        var recorded = Assert.Single(harness.Timeline.ReadAll(readyFolder),
            row => row.Kind == TimelineEventKinds.ContinuationBaseRecorded);
        Assert.Equal("human:operator", recorded.Actor);
        Assert.Equal(sha, recorded.Details!["sha"]);
        Assert.Equal(ContinueRoundBaseSources.LatestResult, recorded.Details["base"]);
        Assert.Equal(mode, recorded.Details["mode"]);
    }

    [Fact]
    public async Task ContinueWithAnOlderResultRefOfTheCard_StartsFromThatRef()
    {
        WriteJob("two-results", TaskStates.HumanReview);
        var harness = Build();
        var older = SettleRunWithEnvelope(harness, "two-results", "older", new string('1', 40));
        _clock.Advance(TimeSpan.FromMinutes(5));
        var latest = SettleRunWithEnvelope(harness, "two-results", "latest", new string('2', 40));
        harness.Settings.SetExecutionRunner(ProjectName, "agent-runner-01", remoteExecutionEnabled: true);

        var response = await harness.Service.ContinueJobAsync(
            "two-results", "Start over from the first delivery.", _watchPath, baseRef: older.Ref);

        Assert.Equal("queued", response.Status);
        Assert.Equal(older.Ref, response.Base!.Ref);
        Assert.Equal(older.Sha, response.Base.Sha);
        Assert.Equal(ContinueRoundBaseSources.Explicit, response.Base.Source);
        Assert.NotEqual(latest.Ref, ContinuationBaseStore.Read(
            Path.Combine(_watchPath, TaskStates.Ready, "two-results"))!.Ref);
    }

    [Fact]
    public async Task ContinueWithARefTheCardDoesNotOwn_IsRefusedBeforeAnyWrite()
    {
        WriteJob("foreign-ref", TaskStates.HumanReview);
        var harness = Build();
        SeedSettledReview(harness, "foreign-ref", ReviewTerminalOutcome.Pass);
        harness.Settings.SetExecutionRunner(ProjectName, "agent-runner-01", remoteExecutionEnabled: true);
        var folder = Path.Combine(_watchPath, TaskStates.HumanReview, "foreign-ref");
        var promptBefore = File.ReadAllText(Path.Combine(folder, "prompt.md"));

        var refused = await Assert.ThrowsAsync<TaskOperationException>(() => harness.Service.ContinueJobAsync(
            "foreign-ref", "Continue from somewhere else.", _watchPath,
            modelOverride: "other-model", baseRef: "refs/heads/agent-studio/results/someone-else"));

        Assert.Equal(400, refused.Status);
        Assert.Equal(ContinueRoundBasePolicy.UnknownRefCode, refused.Code);
        Assert.True(Directory.Exists(folder), "a refused round must not move the card");
        Assert.Null(ReadIntent(folder));
        Assert.Null(ContinuationBaseStore.Read(folder));
        Assert.Equal(promptBefore, File.ReadAllText(Path.Combine(folder, "prompt.md")));
        Assert.DoesNotContain("other-model", File.ReadAllText(Path.Combine(folder, "task.json")), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExplicitRefForARoundThatJoinsALiveRun_IsRefused()
    {
        WriteJob("live-remote", TaskStates.Progress, phase: LifecyclePhases.LoopWaiting);
        var harness = Build();
        var delivered = SettleRunWithEnvelope(harness, "live-remote", "earlier", new string('3', 40));
        harness.Settings.SetExecutionRunner(ProjectName, "agent-runner-01", remoteExecutionEnabled: true);

        var refused = await Assert.ThrowsAsync<TaskOperationException>(() => harness.Service.ContinueJobAsync(
            "live-remote", "Steer it.", _watchPath, mode: ContinueModes.Steer, baseRef: delivered.Ref));
        Assert.Equal(409, refused.Status);
        Assert.Equal(ContinueRoundBasePolicy.NotClaimedCode, refused.Code);

        // Without a ref the steer joins the live run as before and names no base.
        var response = await harness.Service.ContinueJobAsync(
            "live-remote", "Steer it.", _watchPath, mode: ContinueModes.Steer);
        Assert.Equal("queued", response.Status);
        Assert.Null(response.Base);
        Assert.Null(ContinuationBaseStore.Read(Path.Combine(_watchPath, TaskStates.Ready, "live-remote")));
    }

    private (string Ref, string Sha) SettleRunWithEnvelope(Harness harness, string slug, string label, string sha)
    {
        var job = harness.Scanner.FindJob(slug, _watchPath)!;
        var taskKey = job.Key ?? job.TaskKey;
        var run = harness.Authority.AcquireRun(taskKey, "repo", null, "runner", "host", 600, $"run-{slug}-{label}").RunAttempt!;
        var resultRef = AgentStudio.TaskServer.Contracts.FencedGitRefs.ImmutableResult(run.AttemptId, run.LastFence, sha);
        var settled = harness.Authority.SettleRun(new SettleRunAttemptRequest
        {
            Write = new AttemptWriteReference(run.AttemptId, run.LastFence, run.AuthorityEpoch, $"run-done-{slug}-{label}"),
            Outcome = "done",
            ResultSha = sha,
            ResultEnvelope = new AgentStudio.TaskServer.Contracts.ImmutableResultEnvelope(
                "repo", run.AttemptId, new string('0', 40), sha, resultRef, null, new string('c', 64)),
        });
        Assert.True(settled.Accepted, settled.Message);
        return (resultRef, sha);
    }

    private (string ReviewAttemptId, string ResultRef, string Sha) SeedSettledReview(
        Harness harness, string slug, ReviewTerminalOutcome outcome)
    {
        var job = harness.Scanner.FindJob(slug, _watchPath)!;
        var taskKey = job.Key ?? job.TaskKey;
        var sha = new string('f', 40);
        var run = harness.Authority.AcquireRun(taskKey, "repo", null, "runner", "host", 600, "run-" + slug).RunAttempt!;
        Assert.True(harness.Authority.SettleRun(new SettleRunAttemptRequest
        {
            Write = new AttemptWriteReference(run.AttemptId, run.LastFence, run.AuthorityEpoch, "run-done-" + slug),
            Outcome = "done",
            ResultSha = sha,
        }).Accepted);
        var resultRef = AgentStudio.TaskServer.Contracts.FencedGitRefs.ImmutableResult(run.AttemptId, run.LastFence, sha);
        var review = harness.Authority.CreateReviewAttempt(new CreateReviewAttemptRequest(
            taskKey, "repo", sha, run.AttemptId, "requirements", "policy", [], "review-" + slug,
            ResultRef: resultRef)).ReviewAttempt!;
        var claimed = harness.Authority.ClaimReview(review.AttemptId, "reviewer", "review-host", 600, "claim-" + slug)
            .ReviewAttempt!;
        Assert.True(harness.Authority.SettleReview(new SettleReviewAttemptRequest(
            new AttemptWriteReference(claimed.AttemptId, claimed.LastFence, claimed.AuthorityEpoch, "settle-" + slug),
            sha, outcome)).Accepted);
        AgentStudio.Review.ReviewSubjectStore.Write(job.FolderPath, new AgentStudio.Review.ReviewSubjectRecord
        {
            TaskKey = taskKey,
            RunAttemptId = run.AttemptId,
            AttemptChainId = "chain-" + slug,
            Project = ProjectName,
            ResultSha = sha,
            ImmutableResultRef = resultRef,
            CompletedAtUtc = _clock.GetUtcNow(),
        });
        return (review.AttemptId, resultRef, sha);
    }

    // ── fixture ───────────────────────────────────────────────────────────────

    private sealed record Harness(
        TaskRunnerService Service,
        TaskScannerService Scanner,
        ProjectSettingsService Settings,
        CliRouter Router,
        TaskMutationService Mutations,
        TaskTransitionService Transitions,
        TaskSessionLog Sessions,
        TimelineLog Timeline,
        AttemptAuthorityService Authority);

    private Harness Build(int supersedeFailuresBeforeSuccess = 0, IAtomicJsonFileWriter? fileWriter = null)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["WatchPaths:0:Name"] = ProjectName,
            ["WatchPaths:0:Path"] = _watchPath,
            ["WatchPaths:0:RootPath"] = _workspaceRoot,
            ["WatchPaths:0:RepositoryPath"] = _workspaceRoot,
            ["TaskRepository"] = _workspaceRoot,
            ["Runner:Id"] = "test-backend@test-host",
            // The start window is only meaningful against a real spawn; these
            // tests assert the admission and the preservation instead.
            ["Runner:FollowUpStartWindowMs"] = "0",
        }).Build();

        var summary = new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config);
        var scanner = new TaskScannerService(config, NullLogger<TaskScannerService>.Instance, summary);
        var states = new TaskStateMachine(scanner, NullLogger<TaskStateMachine>.Instance);
        var sessions = new TaskSessionLog(scanner, NullLogger<TaskSessionLog>.Instance);
        var timeline = new TimelineLog(NullLogger<TimelineLog>.Instance);
        var authority = new AttemptAuthorityService(
            config, NullLogger<AttemptAuthorityService>.Instance, () => _clock.GetUtcNow().UtcDateTime);
        var clients = new ClientIdentityStore(config, NullLogger<ClientIdentityStore>.Instance);
        var projects = new ProjectRegistry(config, NullLogger<ProjectRegistry>.Instance);
        var notifier = new TaskChangeNotifier(NullLogger<TaskChangeNotifier>.Instance);
        TaskMutationService mutations = supersedeFailuresBeforeSuccess > 0
            ? new FailingSupersedeMutationService(
                scanner,
                clients,
                projects,
                notifier,
                timeline,
                supersedeFailuresBeforeSuccess)
            : new TaskMutationService(
                scanner,
                clients,
                projects,
                notifier,
                NullLogger<TaskMutationService>.Instance,
                timeline, fileWriter: fileWriter);
        var claude = GenericCliExecutionService.ForClaude(NullLogger<GenericCliExecutionService>.Instance, config);
        // These cases stop at the occupied runner slot, without executing a CLI.
        // Give the availability probe a version-capable, credential-free binary.
        claude.SetCliPath("dotnet");
        var codex = GenericCliExecutionService.ForCodex(
            NullLogger<GenericCliExecutionService>.Instance, config,
            new CodexModelDiscovery(NullLogger<CodexModelDiscovery>.Instance, config),
            new CliUsageParserRegistry([new CodexUsageParser()]),
            new CliModelRegistry());
        var antigravity = GenericCliExecutionService.ForAntigravity(NullLogger<GenericCliExecutionService>.Instance, config);
        var router = new CliRouter(claude, codex, antigravity);
        var prompts = new RuntimePromptService(config, NullLogger<RuntimePromptService>.Instance);
        var settings = new ProjectSettingsService(NullLogger<ProjectSettingsService>.Instance, config);
        var git = new GitService(NullLogger<GitService>.Instance, scanner, config, prompts);
        var transitions = new TaskTransitionService(
            scanner, states, mutations, git, settings, NullLogger<TaskTransitionService>.Instance,
            sessions: sessions);
        var chatLog = new OrchestratorChatLog(NullLogger<OrchestratorChatLog>.Instance);
        var orchestratorLog = new OrchestratorLog(NullLogger<OrchestratorLog>.Instance);
        var orchestratorRunner = new OrchestratorRunner(NullLogger<OrchestratorRunner>.Instance);
        var orchestratorSessions = new OrchestratorSessionStore(NullLogger<OrchestratorSessionStore>.Instance);
        var globalStore = new GlobalOrchestratorSessionStore(config, NullLogger<GlobalOrchestratorSessionStore>.Instance);
        var globalBoot = new GlobalOrchestratorBootstrap(
            NullLogger<GlobalOrchestratorBootstrap>.Instance, globalStore, orchestratorRunner, scanner, config);
        var quotaCache = new QuotaCacheStore(config, NullLogger<QuotaCacheStore>.Instance);
        var quota = new QuotaService(NullLogger<QuotaService>.Instance, [], config, quotaCache);
        var quotaCaps = new CliQuotaCapsService(NullLogger<CliQuotaCapsService>.Instance, config);
        var pickupFailures = new PickupFailureLog(config, NullLogger<PickupFailureLog>.Instance);
        var infraBreaker = new CrossSlugInfraCircuitBreaker(
            config, NullLogger<CrossSlugInfraCircuitBreaker>.Instance,
            new InfraHaltLog(config, NullLogger<InfraHaltLog>.Instance));
        var indexCache = new TaskIndexCache(scanner, NullLogger<TaskIndexCache>.Instance, config);
        scanner.SetIndexCache(indexCache);
        var taskAccess = new AgentStudio.TaskAccess.TaskAccessService(
            scanner, mutations, states, transitions, indexCache,
            NullLogger<AgentStudio.TaskAccess.TaskAccessService>.Instance);
        // A persisted orchestrator session makes ProjectRunner's boot a no-op,
        // so activating the runner never reaches for a real CLI.
        orchestratorSessions.Write(_watchPath, new OrchestratorSession(
            SessionId: "test-session",
            Model: "test-model",
            BootedAt: DateTime.UtcNow,
            BootPromptPreview: string.Empty,
            BootReplyPreview: string.Empty,
            CumulativeInputTokens: 0,
            CumulativeOutputTokens: 0,
            CumulativeCacheReadTokens: 0,
            CumulativeCacheCreationTokens: 0,
            Calls: 1,
            LastUsedAt: DateTime.UtcNow,
            LastError: null));

        var service = new TaskRunnerService(
            config, NullLogger<TaskRunnerService>.Instance, scanner, states, mutations, sessions,
            router, new ContextUsageParser(), summary, prompts, transitions, settings,
            quota, quotaCaps, chatLog, orchestratorLog, orchestratorRunner, orchestratorSessions,
            globalBoot, git, pickupFailures, infraBreaker, taskAccess,
            timeline: timeline,
            runnerIdentity: RunnerIdentity.Resolve(config),
            attemptAuthority: authority,
            time: _clock);

        Assert.True(service.EnsureRunner(scanner.GetWatchPaths().First()), "the test runner must activate");
        return new Harness(service, scanner, settings, router, mutations, transitions, sessions, timeline, authority);
    }

    private sealed class FailingSupersedeMutationService : TaskMutationService
    {
        private int _failuresRemaining;

        public FailingSupersedeMutationService(
            TaskScannerService scanner,
            ClientIdentityStore clients,
            ProjectRegistry projects,
            TaskChangeNotifier notifier,
            TimelineLog timeline,
            int failuresBeforeSuccess)
            : base(
                scanner,
                clients,
                projects,
                notifier,
                NullLogger<TaskMutationService>.Instance,
                timeline)
        {
            _failuresRemaining = failuresBeforeSuccess;
        }

        public int SupersedeCalls { get; private set; }

        public override bool SupersedePendingIntent(
            string jobFolder,
            string resolution = "superseded-by-completion",
            string? runId = null,
            string source = "terminal-transition")
        {
            SupersedeCalls++;
            if (_failuresRemaining > 0)
            {
                _failuresRemaining--;
                return false;
            }

            return base.SupersedePendingIntent(jobFolder, resolution, runId, source);
        }
    }

    private static ProjectRunner ResolveRunner(TaskRunnerService service)
    {
        var field = typeof(TaskRunnerService).GetField(
            "_runners", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var runners = (System.Collections.Concurrent.ConcurrentDictionary<string, ProjectRunner>)field.GetValue(service)!;
        return runners.Values.Single(runner => runner.ProjectName == ProjectName);
    }

    /// <summary>
    /// Puts the runner into the state a local follow-up run leaves behind: one
    /// claimed slot carrying the user's prompt and mode. Mirrors what
    /// <c>RunCliAsync</c> registers just before it spawns the CLI.
    /// </summary>
    private static ActiveRun ClaimRun(ProjectRunner runner, string jobId, string jobFolder, string? followup, string? mode)
    {
        var field = typeof(ProjectRunner).GetField(
            "_activeRuns", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var runs = (ActiveRuns)field.GetValue(runner)!;
        var run = new ActiveRun
        {
            JobId = jobId,
            JobFolder = jobFolder,
            CliType = CliTypes.Claude,
            Intent = RunIntent.UserContinue,
            Followup = followup,
            FollowupMode = mode,
        };
        Assert.True(runs.TryClaim(run));
        return run;
    }

    private void WriteJob(string slug, string state, string? phase = null, int order = 1)
    {
        var dir = Path.Combine(_watchPath, state, slug);
        Directory.CreateDirectory(dir);
        var phaseField = phase is null ? string.Empty : $@",""phase"":""{phase}""";
        File.WriteAllText(
            Path.Combine(dir, "task.json"),
            $@"{{""id"":""{slug}"",""title"":""{slug}"",""state"":""{state}"",""order"":{order},""agent"":""claude""{phaseField}}}");
        File.WriteAllText(Path.Combine(dir, "prompt.md"), $"# {slug}\n\nOriginal task.\n");
    }

    private static PendingIntent? ReadIntent(string jobFolder)
    {
        var path = Path.Combine(jobFolder, "pending-intent.json");
        return File.Exists(path)
            ? JsonSerializer.Deserialize<PendingIntent>(
                File.ReadAllText(path), new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            : null;
    }

    private static IReadOnlyList<string> ReadTimelineKinds(string jobFolder)
    {
        var path = Path.Combine(jobFolder, "logs", "timeline.jsonl");
        if (!File.Exists(path)) return [];
        return File.ReadAllLines(path)
            .Where(line => !string.IsNullOrWhiteSpace(line))
            .Select(line => JsonDocument.Parse(line).RootElement.GetProperty("kind").GetString() ?? string.Empty)
            .ToList();
    }
}
