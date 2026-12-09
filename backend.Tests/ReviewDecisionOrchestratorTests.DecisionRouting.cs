using System.Diagnostics;
using CodexCliRelease = AgentStudio.TaskServer.Contracts.CodexCliRelease;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

using Xunit;

namespace AgentStudio.Tests;

// clock-independent: The dated reissue history is fixture data. The budget counts records regardless of their age.

public partial class ReviewDecisionOrchestratorTests
{
    [Fact]
    public async Task Reissue_LandsInReadyTop_NotProgress_AndJournalsRecord()
    {
        // Race-fix: the pre-fix path moved the reissue straight to
        // 3-progress while the runner-pickup tick observed an empty
        // lane and grabbed the next queued job. The reissue now parks
        // in 2-ready at order 0 so the runner picks it next without
        // displacing whoever is currently running.
        SeedReviewJobWithNeedsInput("fix-layout", "which column is primary?");
        var orchestrator = BuildOrchestrator(
            cliResponse: "[[ORCHESTRATOR_DECISION: action=reissue; reason=Roadmap names option A.]]\n[[TASK_DONE]]");

        await orchestrator.TickOnceAsync(_workspace, CancellationToken.None);

        Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.Ready, "fix-layout")));
        Assert.False(Directory.Exists(Path.Combine(_watchPath, TaskStates.Progress, "fix-layout")));
        Assert.False(Directory.Exists(Path.Combine(_watchPath, TaskStates.AutoReview, "fix-layout")));

        // Order 0 puts the reissue ahead of any fresh ready jobs that
        // typically use order >= 10.
        Assert.Equal(0, ReadJobOrder(TaskStates.Ready, "fix-layout"));

        // UI hint: reissue tag is stamped so the kanban can render the
        // card distinctly from a plain queued task.
        var tags = ReadJobTags(TaskStates.Ready, "fix-layout");
        Assert.Contains(ReviewDecisionOrchestrator.ReissueTagId, tags);

        var log = ReadCliLog(TaskStates.Ready, "fix-layout");
        Assert.Contains("[orchestrator]", log);
        Assert.Contains("[reissue]", log);
        Assert.Contains("Roadmap names option A.", log);

        var followUp = Path.Combine(_watchPath, TaskStates.Ready, "fix-layout", "orchestrator-follow-up.md");
        Assert.True(File.Exists(followUp));

        var record = ReadOnlyDecisionRecord();
        Assert.Equal(ReviewDecisionKind.Reissue, record.Kind);
        Assert.Equal("fix-layout", record.JobId);
        Assert.Contains("option A", record.Reason);
        Assert.False(string.IsNullOrEmpty(record.FollowUp));
    }

    [Fact]
    public async Task Monolith_review_scans_oversize_log_for_unresolved_sentinel()
    {
        const string slug = "large-log-needs-input";
        SeedReviewJobWithNeedsInput(slug, "which column is primary?");
        File.AppendAllText(TaskPathLog(TaskStates.AutoReview, slug),
            string.Concat(Enumerable.Repeat("[12:00:02.000] [stdout] ordinary output\n", 8_000)));

        await BuildOrchestrator(
            "[[ORCHESTRATOR_DECISION: action=reissue; reason=Use column A.]]\n[[TASK_DONE]]")
            .TickOnceAsync(_workspace, CancellationToken.None);

        Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.Ready, slug)));
        Assert.Equal(ReviewDecisionKind.Reissue, ReadOnlyDecisionRecord().Kind);
    }

    [Fact]
    public async Task Reissue_AfterOperatorRequeue_CannotExceedSharedCardBudget()
    {
        const string slug = "spent-card-budget";
        SeedReviewJobWithNeedsInput(slug, "which column is primary?");
        // The budget counts records, not their age; the history is dated data.
        var seededAt = new DateTime(2026, 10, 4, 12, 0, 0, DateTimeKind.Utc);
        for (var index = 0; index < CardRoundBudget.DefaultRoundsPerCard; index++)
            ReviewDecisionLog.Append(_workspace, new ReviewDecisionRecord(
                seededAt.AddMinutes(index), slug, Project,
                ReviewDecisionKind.Reissue, "prior automatic round", "(seed)", "(seed)", string.Empty));

        // A fresh operator epoch rotates evidence without replenishing the
        // card's lifetime allowance or automatic reissue count.
        ReviewDecisionLog.Append(_workspace, new ReviewDecisionRecord(
            seededAt.AddMinutes(CardRoundBudget.DefaultRoundsPerCard), slug, Project, ReviewDecisionKind.OperatorRequeue,
            "operator reopened the card", "(seed)", "(seed)", string.Empty)
        {
            AttemptEpoch = 1,
        });
        Assert.Equal(CardRoundBudget.DefaultRoundsPerCard, ReviewDecisionOrchestrator.CountReissuesInCurrentChain(
            ReviewDecisionLog.ReadAll(_workspace, Project), slug));

        await BuildOrchestrator("[[ORCHESTRATOR_DECISION: action=reissue; reason=try again]]")
            .TickOnceAsync(_workspace, CancellationToken.None);

        Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.Escalated, slug)));
        Assert.False(Directory.Exists(Path.Combine(_watchPath, TaskStates.Ready, slug)));
        var records = ReviewDecisionLog.ReadAll(_workspace, Project).Where(record => record.JobId == slug).ToArray();
        Assert.Equal(CardRoundBudget.DefaultRoundsPerCard,
            records.Count(record => record.Kind == ReviewDecisionKind.Reissue));
        Assert.Contains("Automatic round budget spent", records[^1].Reason);
        Assert.Equal(ReviewDecisionKind.Escalate, records[^1].Kind);
    }

    [Fact]
    public async Task Reissue_SecondNormalizedIdenticalPrompt_IsDiagnosisFirstAndTimelineRecordsGuard()
    {
        const string slug = "repeat-guard";
        const string question = "which column is primary?";
        const string decision =
            "[[ORCHESTRATOR_DECISION: action=reissue; reason=Roadmap names option A.]]\n[[TASK_DONE]]";
        SeedReviewJobWithNeedsInput(slug, question);

        await BuildOrchestrator(decision).TickOnceAsync(_workspace, CancellationToken.None);

        var readyFolder = Path.Combine(_watchPath, TaskStates.Ready, slug);
        var firstPrompt = File.ReadAllText(Path.Combine(readyFolder, "orchestrator-follow-up.md"));

        var reviewFolder = Path.Combine(_watchPath, TaskStates.AutoReview, slug);
        Directory.Move(readyFolder, reviewFolder);
        TaskJsonFile.UpdateField(
            reviewFolder, "state", TaskStates.AutoReview, NullLogger.Instance);
        File.AppendAllText(
            Path.Combine(reviewFolder, "logs", "cli-output.log"),
            $"[12:01:00.000] [stdout] [[TASK_NEEDS_INPUT: {question}]]{Environment.NewLine}");

        await BuildOrchestrator(decision).TickOnceAsync(_workspace, CancellationToken.None);

        var secondPrompt = File.ReadAllText(
            Path.Combine(readyFolder, "orchestrator-follow-up.md"));
        Assert.NotEqual(firstPrompt, secondPrompt);
        Assert.Contains("## Reissue repeat guard: diagnosis first", secondPrompt);
        Assert.Contains("Name the exact failed check, blocking aspect, or missing evidence", secondPrompt);

        var records = ReviewDecisionLog.ReadAll(_workspace, Project);
        Assert.Equal(2, records.Count);
        Assert.Contains("## Reissue repeat guard: diagnosis first", records[^1].FollowUp);

        var events = ReadTimeline(TaskStates.Ready, slug);
        var guard = Assert.Single(events, e =>
            e.Kind == TimelineEventKinds.OrchestratorSteered
            && e.Details?.GetValueOrDefault("cause") == "reissue-prompt-repeat-guard");
        Assert.Equal(TimelineActors.QualityLoop, guard.Actor);
        Assert.Equal("diagnosis-first-enrichment", guard.Details?["action"]);
        Assert.Equal("1", guard.Details?["matchingPriorPrompts"]);
    }

    [Fact]
    public async Task Reissue_WithAnotherJobActiveInProgress_DoesNotDisplaceIt()
    {
        // Regression for the 2026-05-11 race: while auto-review verdicts
        // run (~1.5 min for aspect runs), the runner-pickup tick can
        // observe an empty 3-progress and grab the next ready job. If
        // the verdict then routed the reissue into 3-progress directly,
        // both jobs ended up in the active lane and the running one was
        // silently parked. The fix routes reissues to 2-ready at order 0
        // so the lane invariant "at most one job in 3-progress" holds
        // across the entire verdict window.
        SeedProgressJob("currently-running");
        SeedReviewJobWithNeedsInput("reissued-task", "which column is primary?");

        var orchestrator = BuildOrchestrator(
            cliResponse: "[[ORCHESTRATOR_DECISION: action=reissue; reason=ok]]\n[[TASK_DONE]]");

        await orchestrator.TickOnceAsync(_workspace, CancellationToken.None);

        // Active job stays where it was; reissue lands in ready, not progress.
        Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.Progress, "currently-running")));
        Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.Ready, "reissued-task")));
        Assert.False(Directory.Exists(Path.Combine(_watchPath, TaskStates.Progress, "reissued-task")));

        // Order 0 means the runner picks the reissue as the very next
        // task once 'currently-running' finishes.
        Assert.Equal(0, ReadJobOrder(TaskStates.Ready, "reissued-task"));
    }

    [Fact]
    public async Task Canonical_remote_review_attempt_is_not_run_in_task_server_checkout()
    {
        const string slug = "remote-result";
        SeedReviewJobWithDone(slug);
        var authorityConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = _workspace,
            })
            .Build();
        var authority = new AttemptAuthorityService(
            authorityConfig, NullLogger<AttemptAuthorityService>.Instance);
        var run = authority.AcquireRun(
            slug, Project, null, "remote-runner", "remote-host", 60, "claim-remote").RunAttempt!;
        authority.SettleRun(new SettleRunAttemptRequest
        {
            Write = new AttemptWriteReference(
                run.AttemptId,
                run.LastFence,
                run.AuthorityEpoch,
                "complete-remote"),
            Outcome = "done",
            ResultSha = "589c462f",
        });
        var review = authority.CreateReviewAttempt(new CreateReviewAttemptRequest(
            slug, Project, "589c462f", run.AttemptId, "requirements", "policy", [], "create-review"));
        Assert.Equal(AttemptWriteStatus.Accepted, review.Status);

        var calls = 0;
        var orchestrator = BuildOrchestrator(
            cliResponse: "[[ORCHESTRATOR_DECISION: action=accept; reason=must not run locally.]]",
            onCall: () => calls++,
            attemptAuthority: authority);

        await orchestrator.TickOnceAsync(_workspace, CancellationToken.None);

        Assert.Equal(0, calls);
        Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.AutoReview, slug)));
        Assert.Empty(ReviewDecisionLog.ReadAll(_workspace, Project));
        Assert.Equal(review.AttemptId, authority.GetTaskProjection(slug).CurrentReviewAttempt!.AttemptId);
    }

    [Fact]
    public async Task Escalate_FlipsOriginalToEscalated_WritesSupervisorBanner_NoWrapperCard()
    {
        SeedReviewJobWithNeedsInput("auth-rewrite", "use OAuth or magic-link?");
        var orchestrator = BuildOrchestrator(
            cliResponse: "[[ORCHESTRATOR_DECISION: action=escalate; reason=Needs strategic call.]]",
            reviewCli: "custom-review-cli");

        await orchestrator.TickOnceAsync(_workspace, CancellationToken.None);

        // ADR-0049: an orchestrator that cannot decide unattended flips the
        // *original* card to 5e-escalated (the retired 1b-needs-human-review
        // lane is gone); the legacy auto-review folder must no longer hold the job.
        Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.Escalated, "auth-rewrite")));
        Assert.False(Directory.Exists(Path.Combine(_watchPath, TaskStates.AutoReview, "auth-rewrite")));

        var log = ReadCliLog(TaskStates.Escalated, "auth-rewrite");
        Assert.Contains("[supervisor]", log);
        Assert.Contains("[escalate]", log);
        Assert.Contains("strategic call", log);
        Assert.Contains(TaskStates.Escalated, log);

        // ADR-0049: no sibling human-decision-needed-<slug> wrapper card is
        // spawned - the wrapper-card pattern (ASS-30) is the bug this ADR ends.
        var intake = Path.Combine(_watchPath, TaskStates.Preparation, "human-decision-needed-auth-rewrite");
        Assert.False(Directory.Exists(intake));

        var record = ReadOnlyDecisionRecord();
        Assert.Equal(ReviewDecisionKind.Escalate, record.Kind);

        var outcomes = ReadPostProcessingOutcomes(TaskStates.Escalated, "auth-rewrite");
        Assert.Contains(outcomes, o =>
            o.Outcome == PostProcessingOutcomes.NeedsHumanInput &&
            o.Performer == PostProcessingPerformers.SupportingAgent &&
            o.PerformerCliType == "custom-review-cli");
    }

    [Fact]
    public async Task NeedsInput_MalformedDecision_EscalatesRatherThanAcceptingOrLooping()
    {
        SeedReviewJobWithNeedsInput("malformed-decision", "which provider should I use?");
        var calls = 0;
        var orchestrator = BuildOrchestrator(
            cliResponse: "I choose provider A, but forgot the required sentinel.",
            onCall: () => calls++);

        await orchestrator.TickOnceAsync(_workspace, CancellationToken.None);

        Assert.Equal(1, calls);
        Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.Escalated, "malformed-decision")));
        Assert.False(Directory.Exists(Path.Combine(_watchPath, TaskStates.AutoReview, "malformed-decision")));
        Assert.False(Directory.Exists(Path.Combine(_watchPath, TaskStates.Completed, "malformed-decision")));

        var log = ReadCliLog(TaskStates.Escalated, "malformed-decision");
        Assert.Contains("[supervisor]", log);
        Assert.Contains("no parseable [[ORCHESTRATOR_DECISION]]", log);

        var records = ReviewDecisionLog.ReadAll(_workspace, Project);
        Assert.Single(records);
        Assert.Equal(ReviewDecisionKind.Escalate, records[0].Kind);
        Assert.DoesNotContain(records, r => r.Kind == ReviewDecisionKind.AcceptAsDone);

        await orchestrator.TickOnceAsync(_workspace, CancellationToken.None);
        Assert.Equal(1, calls);
        Assert.Single(ReviewDecisionLog.ReadAll(_workspace, Project));
    }

    [Fact]
    public async Task AcceptAsDone_OperatorBannerLine_FiresOnlyAfterLaneMoveSucceeds()
    {
        // Regression for 2026-05-15: the operator saw "Orchestrator decided
        // accept" while the task was still in 3-progress (or 4-auto-review).
        // The orchestrator chat-log line that drives the workspace banner
        // (and the activity-log decision row) MUST land in the post-move
        // folder, never in 4-auto-review. We assert that here by spying on
        // the chat log and recording the TaskInfo.FolderPath at write time.
        SeedReviewJobWithNeedsInput("banner-timing", "anything?");
        var spy = new RecordingChatLog();
        var orchestrator = BuildOrchestrator(
            cliResponse: "[[ORCHESTRATOR_DECISION: action=accept-as-done; reason=Work matches contract.]]",
            chatLogOverride: spy);

        await orchestrator.TickOnceAsync(_workspace, CancellationToken.None);

        var decisionWrites = spy.Calls
            .Where(c => c.Kind == OrchestratorMessageKind.Decision)
            .ToList();
        Assert.NotEmpty(decisionWrites);
        foreach (var call in decisionWrites)
        {
            Assert.Contains(TaskStates.HumanReview, call.FolderPath);
            Assert.DoesNotContain(TaskStates.AutoReview, call.FolderPath);
        }
    }

    [Fact]
    public async Task AcceptAsDone_LaneMoveFails_NoBannerLineWritten_NoJournalRecord()
    {
        // The complementary half: if the lane move fails (we simulate by
        // placing a file where the destination directory would be),
        // no operator-facing decision line goes out and no journal entry
        // records the accept. The banner must not claim "moved to human
        // review" when the folder is still in 4-auto-review.
        SeedReviewJobWithNeedsInput("blocked-move", "anything?");
        // Pre-existing directories are deduped by MoveJob; a file at the
        // target path still forces the move to fail.
        File.WriteAllText(Path.Combine(_watchPath, TaskStates.HumanReview, "blocked-move"), "not a directory");

        var spy = new RecordingChatLog();
        var orchestrator = BuildOrchestrator(
            cliResponse: "[[ORCHESTRATOR_DECISION: action=accept-as-done; reason=Work matches contract.]]",
            chatLogOverride: spy);

        await orchestrator.TickOnceAsync(_workspace, CancellationToken.None);

        // Source folder must still be in 4-auto-review (move was blocked).
        Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.AutoReview, "blocked-move")));

        // No banner-worthy chat-log line went out.
        Assert.DoesNotContain(spy.Calls, c => c.Kind == OrchestratorMessageKind.Decision);

        // No accept recorded in the decision journal -> the next tick will
        // retry the move instead of leaving the operator with a misleading
        // "accepted" notification.
        Assert.False(File.Exists(ReviewDecisionLog.DecisionsFile(_workspace, Project)));
    }

    [Fact]
    public async Task AcceptAsDone_PromotesToHumanReview_NotDirectlyToCompleted_AndJournalsRecord()
    {
        SeedReviewJobWithNeedsInput("doc-edit", "should I add screenshots?");
        var orchestrator = BuildOrchestrator(
            cliResponse: "[[ORCHESTRATOR_DECISION: action=accept-as-done; reason=Work matches contract; question is courtesy.]]");

        await orchestrator.TickOnceAsync(_workspace, CancellationToken.None);

        // ADR-0025 contract: accept-as-done routes to 5-human-review,
        // never directly to 6-completed. The user always confirms.
        Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.HumanReview, "doc-edit")));
        Assert.False(Directory.Exists(Path.Combine(_watchPath, TaskStates.Completed, "doc-edit")));
        Assert.False(Directory.Exists(Path.Combine(_watchPath, TaskStates.AutoReview, "doc-edit")));

        // Provenance: the orchestrator advanced this task toward Completed
        // (accept-as-done), so the orchestrator-moved tag must be stamped.
        // A human accepting in the UI never stamps this tag.
        var tags = ReadJobTags(TaskStates.HumanReview, "doc-edit");
        Assert.Contains(ReviewDecisionOrchestrator.OrchestratorMovedTagId, tags);

        var log = ReadCliLog(TaskStates.HumanReview, "doc-edit");
        Assert.Contains("[orchestrator]", log);
        Assert.Contains("[decision]", log);
        // Operator-friendly copy includes the task title and the destination
        // lane in human terms (the slug-only form was the source of the
        // "container-displayin Agent" rendering bug).
        Assert.Contains("Auto-review accepted", log);
        Assert.Contains("doc-edit title", log);
        Assert.Contains("5-human-review", log);

        var record = ReadOnlyDecisionRecord();
        Assert.Equal(ReviewDecisionKind.AcceptAsDone, record.Kind);

        var outcomes = ReadPostProcessingOutcomes(TaskStates.HumanReview, "doc-edit");
        Assert.Contains(outcomes, o =>
            o.Outcome == PostProcessingOutcomes.PassToHumanReview &&
            o.Performer == PostProcessingPerformers.SupportingAgent &&
            o.PerformerCliType == CliTypes.Codex);
    }

    [Fact]
    public async Task DoesNotReprocess_OnceOrchestratorLineIsPresent()
    {
        SeedReviewJobWithNeedsInput("already-answered", "anything?");
        // Append an orchestrator follow-up so the parser treats the chain as resolved.
        var logPath = TaskPathLog(TaskStates.AutoReview, "already-answered");
        File.AppendAllText(logPath,
            $"\n[12:00:30.000] [orchestrator] [reissue] previously answered{Environment.NewLine}");

        var calls = 0;
        var orchestrator = BuildOrchestrator(cliResponse: "[[ORCHESTRATOR_DECISION: action=reissue; reason=should not run]]",
            onCall: () => calls++);

        await orchestrator.TickOnceAsync(_workspace, CancellationToken.None);

        Assert.Equal(0, calls);
        Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.AutoReview, "already-answered")));
        Assert.False(File.Exists(ReviewDecisionLog.DecisionsFile(_workspace, Project)));
    }

    [Fact]
    public async Task NoOp_WithRealPrompt_ReissuesWithSharpenedFraming_WithoutSpendingFastModel()
    {
        SeedReviewJobWithNoOp("flesh-out-readme",
            title: "Add product overview to README",
            promptBody: "# Add product overview\n\nWrite a clear two-paragraph product overview at the top of README.md describing the kanban board, the agent loop, and the watch-path model.\n");
        var calls = 0;
        var orchestrator = BuildOrchestrator(cliResponse: "", onCall: () => calls++);

        await orchestrator.TickOnceAsync(_workspace, CancellationToken.None);

        // No fast-model call should have been made.
        Assert.Equal(0, calls);

        Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.Ready, "flesh-out-readme")));
        Assert.False(Directory.Exists(Path.Combine(_watchPath, TaskStates.Progress, "flesh-out-readme")));
        Assert.False(Directory.Exists(Path.Combine(_watchPath, TaskStates.AutoReview, "flesh-out-readme")));
        Assert.Equal(0, ReadJobOrder(TaskStates.Ready, "flesh-out-readme"));

        var log = ReadCliLog(TaskStates.Ready, "flesh-out-readme");
        Assert.Contains("[orchestrator]", log);
        Assert.Contains("[reissue]", log);
        Assert.Contains("NOOP recovery", log);

        var followUpPath = Path.Combine(_watchPath, TaskStates.Ready, "flesh-out-readme", "orchestrator-follow-up.md");
        Assert.True(File.Exists(followUpPath));
        var followUp = File.ReadAllText(followUpPath);
        Assert.Contains("Do not reply 'task done'", followUp);
        Assert.Contains("Add product overview", followUp);

        var record = ReadOnlyDecisionRecord();
        Assert.Equal(ReviewDecisionKind.Reissue, record.Kind);
    }

    [Fact]
    public async Task NoOp_AfterNoProgressReissue_EscalatesToHumanReview()
    {
        SeedReviewJobWithDoubleNoProgressNoOp("double-noop",
            title: "Implement no-op recovery guard",
            promptBody: "# Implement guard\n\nAdd a deterministic guard for repeated Codex NOOP recovery loops.\n");

        ReviewDecisionLog.Append(_workspace, new ReviewDecisionRecord(
            CreatedAt: DateTime.UtcNow.AddMinutes(-2),
            JobId: "double-noop",
            Project: Project,
            Kind: ReviewDecisionKind.Reissue,
            Reason: "Agent emitted [[TASK_NOOP]] but the task description is real; reissuing with sharpened framing.",
            Prompt: "(deterministic NOOP branch)",
            Response: "(no fast-model call)",
            FollowUp: "(test seed)"));

        var calls = 0;
        var orchestrator = BuildOrchestrator(cliResponse: "", onCall: () => calls++);

        await orchestrator.TickOnceAsync(_workspace, CancellationToken.None);

        Assert.Equal(0, calls);
        Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.Escalated, "double-noop")));
        Assert.False(Directory.Exists(Path.Combine(_watchPath, TaskStates.Ready, "double-noop")));
        Assert.False(Directory.Exists(Path.Combine(_watchPath, TaskStates.AutoReview, "double-noop")));
        Assert.False(Directory.Exists(Path.Combine(_watchPath, TaskStates.Progress, "double-noop")));

        var log = ReadCliLog(TaskStates.Escalated, "double-noop");
        Assert.Contains("[supervisor]", log);
        Assert.Contains("[escalate]", log);
        Assert.Contains("Escalated: 2 consecutive NOOPs without progress", log);

        var records = ReviewDecisionLog.ReadAll(_workspace, Project);
        Assert.Equal(2, records.Count);
        Assert.Equal(ReviewDecisionKind.Escalate, records[^1].Kind);
        Assert.Contains("Escalated: 2 consecutive NOOPs without progress", records[^1].Reason);
    }

    [Fact]
    public async Task NoOp_WithEmptyPrompt_PromotesToHumanReview_NoWrapperCard()
    {
        SeedReviewJobWithNoOp("placeholder-task",
            title: "TODO: fill in",
            promptBody: "# TODO\n\nplaceholder\n");
        var calls = 0;
        var orchestrator = BuildOrchestrator(cliResponse: "", onCall: () => calls++);

        await orchestrator.TickOnceAsync(_workspace, CancellationToken.None);

        Assert.Equal(0, calls);

        Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.Escalated, "placeholder-task")));
        Assert.False(Directory.Exists(Path.Combine(_watchPath, TaskStates.AutoReview, "placeholder-task")));
        Assert.False(Directory.Exists(Path.Combine(_watchPath, TaskStates.Progress, "placeholder-task")));

        var log = ReadCliLog(TaskStates.Escalated, "placeholder-task");
        Assert.Contains("[supervisor]", log);
        Assert.Contains("[escalate]", log);
        Assert.Contains("empty or placeholder", log);

        // ADR-0049: escalation no longer spawns a human-decision-needed card.
        var intake = Path.Combine(_watchPath, TaskStates.Preparation, "human-decision-needed-placeholder-task");
        Assert.False(Directory.Exists(intake));

        var record = ReadOnlyDecisionRecord();
        Assert.Equal(ReviewDecisionKind.Escalate, record.Kind);
    }

    [Fact]
    public async Task NoOp_AfterReissueBudgetExhausted_EscalatesInsteadOfReissuing()
    {
        SeedReviewJobWithNoOp("repeated-noop",
            title: "Implement caching layer",
            promptBody: "# Implement caching\n\nAdd an LRU cache in front of the TaskScannerService.GetJobs call to avoid the O(N) disk scan on every poll.\n");

        // Pre-populate the journal with two prior reissues for this job
        // (default budget = 2). Any further reissue should escalate.
        for (var i = 0; i < 2; i++)
        {
            ReviewDecisionLog.Append(_workspace, new ReviewDecisionRecord(
                CreatedAt: DateTime.UtcNow.AddMinutes(-10 + i),
                JobId: "repeated-noop",
                Project: Project,
                Kind: ReviewDecisionKind.Reissue,
                Reason: "prior reissue",
                Prompt: "(test seed)",
                Response: "(test seed)",
                FollowUp: "(test seed)"));
        }

        var calls = 0;
        var orchestrator = BuildOrchestrator(cliResponse: "", onCall: () => calls++);

        await orchestrator.TickOnceAsync(_workspace, CancellationToken.None);

        Assert.Equal(0, calls);
        // Budget-exhausted NOOP must escalate to 5e-escalated.
        Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.Escalated, "repeated-noop")));
        Assert.False(Directory.Exists(Path.Combine(_watchPath, TaskStates.AutoReview, "repeated-noop")));
        Assert.False(Directory.Exists(Path.Combine(_watchPath, TaskStates.Progress, "repeated-noop")));

        // ADR-0049: no wrapper card is spawned for the escalation.
        var intake = Path.Combine(_watchPath, TaskStates.Preparation, "human-decision-needed-repeated-noop");
        Assert.False(Directory.Exists(intake));

        var log = ReadCliLog(TaskStates.Escalated, "repeated-noop");
        Assert.Contains("[supervisor]", log);
        Assert.Contains("[escalate]", log);
        Assert.Contains("prior orchestrator reissue", log);

        // Three records: two seed reissues, plus this tick's escalate.
        var records = ReviewDecisionLog.ReadAll(_workspace, Project);
        Assert.Equal(3, records.Count);
        Assert.Equal(ReviewDecisionKind.Escalate, records[^1].Kind);
    }

    [Theory]
    [InlineData(false, null, false)]
    [InlineData(true, null, true)]
    [InlineData(false, "high", true)]
    [InlineData(true, "high", false)]
    public async Task ReviewDecisionDispatchCarriesResolvedEffort(bool noCompletionSignal, string? pin, bool oneShot)
    {
        const string jobId = "decision-route";
        if (noCompletionSignal)
        {
            SeedReviewJobWithoutSentinel(jobId, "Add pagination",
                "# Add pagination\n\nSupport cursor-based navigation across task list pages.");
        }
        else
        {
            SeedReviewJobWithNeedsInput(jobId, "Which pagination scheme should I use?");
        }

        const string reply = "[[ORCHESTRATOR_DECISION: action=escalate; reason=Owner decision required.]]";
        var provider = new RecordingDecisionOneShot(reply);
        var orchestrator = BuildOrchestrator(reply,
            oneShots: oneShot ? new CliOneShotRegistry([provider]) : null, decisionEffort: pin);
        CliOneShotRequest? directRequest = null;
        orchestrator.CliRunner = (request, _) =>
        {
            directRequest = request;
            return Task.FromResult(reply);
        };

        await orchestrator.TickOnceAsync(_workspace, CancellationToken.None);

        var request = oneShot ? provider.Request : directRequest;
        Assert.NotNull(request);
        Assert.Equal(PipelineCatalogue.OrchestratorDecisionStepId, request.StepId);
        Assert.Equal(CliTypes.Codex, request.CliType);
        Assert.Equal(CodexCliRelease.Gpt62Sol, request.Model);
        Assert.Equal(pin ?? "medium", request.ThinkingLevel);
        Assert.Equal(ReviewDecisionKind.Escalate, ReadOnlyDecisionRecord().Kind);
    }

    [Fact]
    public async Task NoCompletionSignal_ModelAccept_FallsBackToDeterministicReissue()
    {
        // Requirement 4 (deterministic completion): a run landed in
        // 4-auto-review with NO terminal sentinel - only heuristic
        // "done"-ish prose. The fast-model fallback may choose reissue or
        // escalate, but it must not override the missing-sentinel gate with a
        // softer accept-as-done decision.
        SeedReviewJobWithoutSentinel("ghosted-completion",
            title: "Add pagination to the task list endpoint",
            promptBody: "# Add pagination\n\nAdd cursor-based pagination to GET /api/tasks so the kanban can lazy-load lanes with hundreds of cards.\n");

        var calls = 0;
        var orchestrator = BuildOrchestrator(
            cliResponse: "[[ORCHESTRATOR_DECISION: action=accept-as-done; reason=Implementation evidence is complete despite the missing sentinel.]]\n[[TASK_DONE]]",
            onCall: () => calls++);

        await orchestrator.TickOnceAsync(_workspace, CancellationToken.None);

        Assert.Equal(1, calls);
        Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.Ready, "ghosted-completion")));
        Assert.False(Directory.Exists(Path.Combine(_watchPath, TaskStates.AutoReview, "ghosted-completion")));
        Assert.False(Directory.Exists(Path.Combine(_watchPath, TaskStates.HumanReview, "ghosted-completion")));

        var log = ReadCliLog(TaskStates.Ready, "ghosted-completion");
        Assert.Contains("[orchestrator]", log);
        Assert.Contains("no completion signal", log);

        var record = ReadOnlyDecisionRecord();
        Assert.Equal(ReviewDecisionKind.Reissue, record.Kind);
        Assert.Equal("(deterministic no-completion-signal branch)", record.Prompt);
        Assert.Contains("terminal sentinel", record.Reason);
    }

    [Fact]
    public async Task NoCompletionSignal_MalformedFallback_ReissuesDemandingSentinel()
    {
        // The LLM fallback must not create a new dead-end when its own output
        // is malformed. Fall back to the deterministic reissue path and demand
        // a terminal sentinel from the run agent.
        SeedReviewJobWithoutSentinel("ghosted-malformed",
            title: "Add pagination to the task list endpoint",
            promptBody: "# Add pagination\n\nAdd cursor-based pagination to GET /api/tasks so the kanban can lazy-load lanes with hundreds of cards.\n",
            commits: new[] { ("abc1234", "feat: add cursor model"), ("def5678", "test: cover task pagination") });

        var calls = 0;
        var orchestrator = BuildOrchestrator(
            cliResponse: "I think this should be accepted, but I forgot the required decision sentinel.",
            onCall: () => calls++);

        await orchestrator.TickOnceAsync(_workspace, CancellationToken.None);

        Assert.Equal(1, calls);
        Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.Ready, "ghosted-malformed")));
        Assert.False(Directory.Exists(Path.Combine(_watchPath, TaskStates.AutoReview, "ghosted-malformed")));
        Assert.False(Directory.Exists(Path.Combine(_watchPath, TaskStates.HumanReview, "ghosted-malformed")));
        Assert.Equal(0, ReadJobOrder(TaskStates.Ready, "ghosted-malformed"));

        var followUpPath = Path.Combine(_watchPath, TaskStates.Ready, "ghosted-malformed", "orchestrator-follow-up.md");
        Assert.True(File.Exists(followUpPath));
        var followUp = File.ReadAllText(followUpPath);
        Assert.Contains("terminal sentinel", followUp);
        Assert.Contains("[[TASK_DONE]]", followUp);
        Assert.Contains("Commits already made for this task", followUp);
        Assert.Contains("abc1234 feat: add cursor model", followUp);
        Assert.Contains("def5678 test: cover task pagination", followUp);

        var historyDir = Path.Combine(_watchPath, TaskStates.Ready, "ghosted-malformed", "orchestrator-follow-up-history");
        var historyPath = Assert.Single(Directory.GetFiles(historyDir, "*.md"));
        var history = File.ReadAllText(historyPath);
        Assert.Contains("- priorCommits:", history);
        Assert.Contains("abc1234 feat: add cursor model", history);

        var record = ReadOnlyDecisionRecord();
        Assert.Equal(ReviewDecisionKind.Reissue, record.Kind);
        Assert.Equal("(deterministic no-completion-signal branch)", record.Prompt);
        Assert.Contains("abc1234 feat: add cursor model", record.FollowUp);
    }

    [Fact]
    public async Task NoCompletionSignal_AfterReissueBudgetExhausted_EscalatesNeverAcceptsAsDone()
    {
        // The acceptance criterion's terminating case: once the shared
        // reissue budget is spent and the deterministic signal still never
        // arrived, the orchestrator escalates to human review - it must
        // NEVER fall back to accept-as-done.
        SeedReviewJobWithoutSentinel("stubborn-no-signal",
            title: "Wire up the metrics exporter",
            promptBody: "# Metrics exporter\n\nExpose Prometheus counters for run starts, completions, and escalations from the orchestrator loop.\n");

        // Default budget = 2; two prior reissues exhaust it.
        AppendReissueDecision("stubborn-no-signal", "prior reissue 1");
        AppendReissueDecision("stubborn-no-signal", "prior reissue 2");

        var calls = 0;
        var orchestrator = BuildOrchestrator(cliResponse: "", onCall: () => calls++);

        await orchestrator.TickOnceAsync(_workspace, CancellationToken.None);

        Assert.Equal(0, calls);
        Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.Escalated, "stubborn-no-signal")));
        Assert.False(Directory.Exists(Path.Combine(_watchPath, TaskStates.AutoReview, "stubborn-no-signal")));
        Assert.False(Directory.Exists(Path.Combine(_watchPath, TaskStates.Ready, "stubborn-no-signal")));
        Assert.False(Directory.Exists(Path.Combine(_watchPath, TaskStates.Completed, "stubborn-no-signal")));

        var log = ReadCliLog(TaskStates.Escalated, "stubborn-no-signal");
        Assert.Contains("[supervisor]", log);
        Assert.Contains("[escalate]", log);
        Assert.Contains("deterministic completion signal", log);

        var records = ReviewDecisionLog.ReadAll(_workspace, Project);
        Assert.Equal(3, records.Count);
        Assert.Equal(ReviewDecisionKind.Escalate, records[^1].Kind);
        // Never accept-as-done on a missing deterministic signal.
        Assert.DoesNotContain(records, r => r.Kind == ReviewDecisionKind.AcceptAsDone);

        await orchestrator.TickOnceAsync(_workspace, CancellationToken.None);

        // The lane move is the idempotency guard: once in human review, a
        // later tick must not create another "needs your attention" intake or
        // append a duplicate escalation verdict.
        records = ReviewDecisionLog.ReadAll(_workspace, Project);
        Assert.Equal(3, records.Count);
        var intake = Path.Combine(_watchPath, TaskStates.Preparation, "human-decision-needed-stubborn-no-signal");
        Assert.False(Directory.Exists(intake));
    }

    [Fact]
    public async Task NoCompletionSignal_WithWithheldCommitCandidates_ParksWithGateAndCountInTheReason()
    {
        // AGT-2828 / WEB-21: the run ended without a sentinel because the commit
        // candidate gate withheld its finished delivery. Before this fix the card
        // landed in 5e-escalated with cause no-completion-signal and an EMPTY
        // parked reason - the operator had no way to know 14 files were waiting
        // uncommitted in the worktree.
        SeedReviewJobWithoutSentinel("withheld-evidence",
            title: "Capture board evidence",
            promptBody: "# Capture board evidence\n\nTake 12 screenshots of the kanban board in both themes and record them under the project's asset path.\n");
        AppendReissueDecision("withheld-evidence", "prior reissue 1");
        AppendReissueDecision("withheld-evidence", "prior reissue 2");

        var candidates = Enumerable.Range(1, 12)
            .Select(i => new WithheldCommitCandidate
            {
                Path = $"docs/assets/shot-{i:00}.png",
                Reason = "binary-surprise",
                SizeBytes = 2048,
                Binary = true,
            })
            .Append(new WithheldCommitCandidate { Path = "docs/report.md", Reason = "gate-warn" })
            .Append(new WithheldCommitCandidate { Path = "status.md", Reason = "gate-warn" })
            .ToArray();
        WithheldCommitCandidateStore.Write(
            Path.Combine(_watchPath, TaskStates.AutoReview, "withheld-evidence"),
            new WithheldCommitCandidateRecord
            {
                Decision = CommitGateDecisions.Warn,
                Operation = "worktree-run",
                TaskId = "withheld-evidence",
                Branch = "task/withheld-evidence",
                RepositoryRoot = _watchPath,
                InspectedAtUtc = DateTime.UtcNow,
                NothingCommitted = true,
                Candidates = candidates,
            });

        var orchestrator = BuildOrchestrator(cliResponse: "");
        await orchestrator.TickOnceAsync(_workspace, CancellationToken.None);

        var escalated = Path.Combine(_watchPath, TaskStates.Escalated, "withheld-evidence");
        Assert.True(Directory.Exists(escalated));

        // The parked marker the board reads: no longer an empty reason, and it
        // names the gate and the count.
        var parked = ParkedBlockerMarker.TryRead(escalated);
        Assert.NotNull(parked);
        Assert.Equal(HumanReviewEscalationCategories.NoCompletionSignal, parked!.BlockerType);
        Assert.Contains("commit candidate gate (warn) withheld 14 file(s)", parked.Reason, StringComparison.Ordinal);
        Assert.Contains("uncommitted", parked.Reason, StringComparison.Ordinal);

        // And the card says WHICH files, plus the action that lands them.
        var log = ReadCliLog(TaskStates.Escalated, "withheld-evidence");
        Assert.Contains("`docs/assets/shot-01.png` - binary-surprise", log);
        Assert.Contains("`docs/report.md`", log);
        Assert.Contains("/api/tasks/withheld-evidence/git/withheld-candidates/commit", log);

        var records = ReviewDecisionLog.ReadAll(_workspace, Project);
        Assert.Equal(ReviewDecisionKind.Escalate, records[^1].Kind);
        Assert.Contains("withheld 14 file(s)", records[^1].Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NoCompletionSignal_WithoutWithheldCandidates_StillCarriesItsOwnReasonIntoThePark()
    {
        // Negative guard for the same wiring: the park reason must be non-empty
        // and correctly typed even when no commit candidates were withheld, so
        // the fix cannot regress into "only gate parks are explainable".
        SeedReviewJobWithoutSentinel("plain-no-signal",
            title: "Wire up the metrics exporter",
            promptBody: "# Metrics exporter\n\nExpose Prometheus counters for run starts, completions, and escalations from the orchestrator loop.\n");
        AppendReissueDecision("plain-no-signal", "prior reissue 1");
        AppendReissueDecision("plain-no-signal", "prior reissue 2");

        var orchestrator = BuildOrchestrator(cliResponse: "");
        await orchestrator.TickOnceAsync(_workspace, CancellationToken.None);

        var parked = ParkedBlockerMarker.TryRead(
            Path.Combine(_watchPath, TaskStates.Escalated, "plain-no-signal"));
        Assert.NotNull(parked);
        Assert.Equal(HumanReviewEscalationCategories.NoCompletionSignal, parked!.BlockerType);
        Assert.False(string.IsNullOrWhiteSpace(parked.Reason));
        Assert.DoesNotContain("commit candidate gate", parked.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NoCompletionSignal_WithEmptyPrompt_EscalatesImmediately()
    {
        // A placeholder/empty prompt cannot be driven to a sentinel by
        // re-running, so escalate straight to human review rather than
        // burning the reissue budget.
        SeedReviewJobWithoutSentinel("empty-scope-no-signal",
            title: "TODO",
            promptBody: "# TODO\n");

        var calls = 0;
        var orchestrator = BuildOrchestrator(cliResponse: "", onCall: () => calls++);

        await orchestrator.TickOnceAsync(_workspace, CancellationToken.None);

        Assert.Equal(0, calls);
        Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.Escalated, "empty-scope-no-signal")));
        Assert.False(Directory.Exists(Path.Combine(_watchPath, TaskStates.Ready, "empty-scope-no-signal")));

        var record = ReadOnlyDecisionRecord();
        Assert.Equal(ReviewDecisionKind.Escalate, record.Kind);
    }

    [Fact]
    public async Task NoCompletionSignal_DoesNotReprocess_OnceEscalateLineIsPresent()
    {
        // Negative guard: a sentinel-less job the orchestrator already
        // escalated (a [supervisor] follow-up line is present, nothing ran
        // after it) must not be re-detected as a fresh no-signal case.
        SeedReviewJobWithoutSentinel("already-escalated-no-signal",
            title: "Refactor the watcher",
            promptBody: "# Refactor\n\nSplit the watch-path scanner into per-project workers so a slow project cannot stall the others.\n",
            includeRunnerActiveClearedMarker: false);
        var logPath = TaskPathLog(TaskStates.AutoReview, "already-escalated-no-signal");
        File.AppendAllText(logPath,
            $"[12:05:00.000] [supervisor] [escalate] Orchestrator could not obtain a deterministic completion signal.{Environment.NewLine}");

        var calls = 0;
        var orchestrator = BuildOrchestrator(cliResponse: "", onCall: () => calls++);

        await orchestrator.TickOnceAsync(_workspace, CancellationToken.None);

        Assert.Equal(0, calls);
        Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.AutoReview, "already-escalated-no-signal")));
        Assert.False(File.Exists(ReviewDecisionLog.DecisionsFile(_workspace, Project)));
    }

    [Fact]
    public async Task Blocked_PromotesToHumanReview_NoWrapperCard_WithoutSpendingFastModel()
    {
        SeedReviewJobWithBlocked("bug-commit-hangs", "awaiting user decision A/B/C");
        var calls = 0;
        var orchestrator = BuildOrchestrator(cliResponse: "", onCall: () => calls++);

        await orchestrator.TickOnceAsync(_workspace, CancellationToken.None);

        // BLOCKED is deterministic: no fast-model call.
        Assert.Equal(0, calls);

        Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.Escalated, "bug-commit-hangs")));
        Assert.False(Directory.Exists(Path.Combine(_watchPath, TaskStates.AutoReview, "bug-commit-hangs")));

        // ADR-0049: no human-decision-needed wrapper card is spawned.
        var intake = Path.Combine(_watchPath, TaskStates.Preparation, "human-decision-needed-bug-commit-hangs");
        Assert.False(Directory.Exists(intake));

        var log = ReadCliLog(TaskStates.Escalated, "bug-commit-hangs");
        Assert.Contains("[supervisor]", log);
        Assert.Contains("[escalate]", log);
        Assert.Contains("BLOCKED", log);

        var record = ReadOnlyDecisionRecord();
        Assert.Equal(ReviewDecisionKind.Escalate, record.Kind);
        Assert.Contains("awaiting user decision A/B/C", record.Reason);
    }

    [Fact]
    public async Task Blocked_PlaceholderReason_EscalatesWithLastAgentParagraph()
    {
        SeedReviewJobWithBlocked("missing-sdk", "<short reason>");
        var logPath = TaskPathLog(TaskStates.AutoReview, "missing-sdk");
        File.WriteAllText(logPath,
            $"[12:00:00.000] [stdout] The required Contoso SDK is unavailable from every configured feed.{Environment.NewLine}" +
            $"[12:00:01.000] [stdout] [[TASK_BLOCKED:<short reason>]]{Environment.NewLine}");
        var orchestrator = BuildOrchestrator(cliResponse: "");

        await orchestrator.TickOnceAsync(_workspace, CancellationToken.None);

        var record = ReadOnlyDecisionRecord();
        Assert.Equal(ReviewDecisionKind.Escalate, record.Kind);
        Assert.Contains("Contoso SDK is unavailable", record.Reason);
        Assert.DoesNotContain("<short reason>", record.Reason);
    }

    [Fact]
    public async Task Blocked_WithFork_RaisesDecisionCard_AndEscalatedCardWaitsOnIt()
    {
        // Decision cards live in the job-store layout, so the blocked card is
        // created there too instead of in the legacy lane folders.
        var (scanner, originId) = SeedJobStoreCardWithBlockedLog("Stable release gate",
            $"[12:00:00.000] [stdout] Should the Stable release ship with a lock file?{Environment.NewLine}" +
            $"[12:00:00.100] [stdout] - Option A: Keep the lock file. Reproducible installs (recommended).{Environment.NewLine}" +
            $"[12:00:00.200] [stdout] - Option B: Drop the lock file. Identity from the manifest.{Environment.NewLine}" +
            $"[12:00:01.000] [stdout] [[TASK_BLOCKED:choose-lockfile-strategy]]{Environment.NewLine}");
        var orchestrator = BuildOrchestrator(cliResponse: "", withDecisionRequests: true);

        await orchestrator.TickOnceAsync(_workspace, CancellationToken.None);

        var record = ReadOnlyDecisionRecord();
        Assert.Equal(ReviewDecisionKind.Escalate, record.Kind);
        Assert.StartsWith("decision card ", record.FollowUp);
        var decisionKey = record.FollowUp["decision card ".Length..];
        var decision = scanner.FindJob(decisionKey, _watchPath)!;
        Assert.Equal(TaskKinds.Decision, decision.Kind);
        Assert.Equal(TaskStates.Preparation, decision.State);
        Assert.Equal("Should the Stable release ship with a lock file?", decision.Decision!.Question);
        Assert.Equal(["a", "b"], decision.Decision.Options.Select(option => option.Id));
        Assert.Equal("Keep the lock file.", decision.Decision.Options[0].Label);
        Assert.Equal("a", decision.Decision.RecommendedOptionId);
        var origin = scanner.FindJob(originId, _watchPath)!;
        Assert.Equal(TaskStates.Escalated, origin.State);
        Assert.Equal([origin.Key ?? origin.Id], decision.Decision.AppliesTo);
        Assert.Contains(origin.References.DependsOn, edge => edge.Key == decisionKey);
    }

    private (TaskScannerService Scanner, string JobId) SeedJobStoreCardWithBlockedLog(string title, string log)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = _workspace,
                ["WatchPaths:0:Name"] = Project,
                ["WatchPaths:0:Path"] = _watchPath,
                ["WatchPaths:0:RootPath"] = _watchPath,
            }).Build();
        var scanner = new TaskScannerService(config, NullLogger<TaskScannerService>.Instance,
            new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config));
        var mutations = new TaskMutationService(scanner,
            new ClientIdentityStore(config, NullLogger<ClientIdentityStore>.Instance),
            new ProjectRegistry(config, NullLogger<ProjectRegistry>.Instance),
            new TaskChangeNotifier(NullLogger<TaskChangeNotifier>.Instance),
            NullLogger<TaskMutationService>.Instance);
        var jobId = mutations.CreateJob(new CreateTaskRequest
        {
            Title = title, WatchPath = _watchPath, TargetState = TaskStates.AutoReview,
            PromptMarkdown = "# Stable release gate\n\nShip the release contract.\n",
        })!;
        var folder = scanner.FindJob(jobId, _watchPath)!.FolderPath;
        Directory.CreateDirectory(Path.Combine(folder, "logs"));
        File.WriteAllText(TaskPaths.CliOutputLog(folder), log);
        return (scanner, jobId);
    }

    [Fact]
    public async Task Blocked_WithoutFork_KeepsTheProseEscalationOnly()
    {
        SeedReviewJobWithBlocked("no-fork", "missing-sdk");
        var orchestrator = BuildOrchestrator(cliResponse: "", withDecisionRequests: true);

        await orchestrator.TickOnceAsync(_workspace, CancellationToken.None);

        Assert.Equal(string.Empty, ReadOnlyDecisionRecord().FollowUp);
        Assert.DoesNotContain(Directory.EnumerateFiles(_watchPath, "task.json", SearchOption.AllDirectories),
            path => File.ReadAllText(path).Contains("\"kind\": \"decision\""));
    }

    [Fact]
    public async Task Blocked_DoesNotReprocess_OnceSupervisorEscalateLineIsPresent()
    {
        SeedReviewJobWithBlocked("already-escalated", "needs human");
        // Append a supervisor escalate so the parser treats the chain as resolved.
        var logPath = TaskPathLog(TaskStates.AutoReview, "already-escalated");
        File.AppendAllText(logPath,
            $"[12:00:30.000] [supervisor] [escalate] previously escalated{Environment.NewLine}");

        var calls = 0;
        var orchestrator = BuildOrchestrator(cliResponse: "", onCall: () => calls++);

        await orchestrator.TickOnceAsync(_workspace, CancellationToken.None);

        Assert.Equal(0, calls);
        Assert.False(File.Exists(ReviewDecisionLog.DecisionsFile(_workspace, Project)));
    }

    [Fact]
    public void IsPromptUsable_SeparatesRealPromptsFromPlaceholders()
    {
        // Heuristic guard: any future change to the placeholder rules
        // must keep these classifications stable so the NOOP branch logic
        // continues to route correctly.
        Assert.False(ReviewDecisionOrchestrator.IsPromptUsable("", "Real body with twenty plus characters of detail."));
        Assert.False(ReviewDecisionOrchestrator.IsPromptUsable("Real title", ""));
        Assert.False(ReviewDecisionOrchestrator.IsPromptUsable("TODO: fill in", "# TODO\n\nplaceholder\n"));
        Assert.False(ReviewDecisionOrchestrator.IsPromptUsable("Real title", "# Heading only\n"));
        Assert.True(ReviewDecisionOrchestrator.IsPromptUsable("Add caching layer",
            "# Add caching\n\nWrap GetJobs in an LRU cache to avoid the disk scan on every poll.\n"));
    }

    [Fact]
    public async Task NeedsInput_DecisionModelThrows_EscalatesWithReason()
    {
        const string slug = "decision-model-failed";
        SeedReviewJobWithNeedsInput(slug, "Choose a report format");
        var orchestrator = BuildOrchestrator("unused",
            onCall: () => throw new InvalidOperationException("model process exited 1"));

        await orchestrator.ProcessCardAsync(_workspace, Project, slug, _watchPath,
            CancellationToken.None);

        var moved = Path.Combine(_watchPath, TaskStates.Escalated, slug);
        Assert.True(Directory.Exists(moved));
        Assert.Contains("review-decision-model-threw", ReadOnlyDecisionRecord().Reason);
        Assert.Contains(_timeline.ReadAll(moved), evt => evt.Kind == TimelineEventKinds.OrchestratorEscalated);
    }

    [Fact]
    public async Task NeedsInput_DecisionModelThrows_AndEscalationMoveFails_RecordsTimelineReason()
    {
        const string slug = "decision-model-move-blocked";
        SeedReviewJobWithNeedsInput(slug, "Choose a report format");
        File.WriteAllText(Path.Combine(_watchPath, TaskStates.Escalated, slug), "occupied");
        var orchestrator = BuildOrchestrator("unused",
            onCall: () => throw new InvalidOperationException("model process exited 1"));

        await orchestrator.ProcessCardAsync(_workspace, Project, slug, _watchPath,
            CancellationToken.None);

        var original = Path.Combine(_watchPath, TaskStates.AutoReview, slug);
        Assert.True(Directory.Exists(original));
        Assert.Contains(_timeline.ReadAll(original), evt =>
            evt.Kind == TimelineEventKinds.PostStepFinished
            && evt.Summary.Contains("escalation could not move", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Escalate_EmitsOrchestratorEscalatedTimelineEvent()
    {
        // ASS-566: handing the wheel to a human is the third terminal of the
        // completion loop and must also be visible on the timeline.
        SeedReviewJobWithNeedsInput("escalate-timeline", "use OAuth or magic-link?");
        var orchestrator = BuildOrchestrator(
            cliResponse: "[[ORCHESTRATOR_DECISION: action=escalate; reason=Needs strategic call.]]");

        await orchestrator.TickOnceAsync(_workspace, CancellationToken.None);

        // ADR-0049: the escalate event travels with the original card, which
        // is now in 5e-escalated.
        var events = ReadTimeline(TaskStates.Escalated, "escalate-timeline");
        var escalate = Assert.Single(
            events.Where(e => e.Kind == TimelineEventKinds.OrchestratorEscalated).ToList());
        Assert.Equal(TimelineActors.Orchestrator, escalate.Actor);
        Assert.Equal("needs-input-escalate", escalate.Details?["cause"]);
        Assert.Contains("strategic call", escalate.Details?["reason"]);
    }
}
