using System.Diagnostics;
using CodexCliRelease = AgentStudio.TaskServer.Contracts.CodexCliRelease;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

using Xunit;

namespace AgentStudio.Tests;

public partial class ReviewDecisionOrchestratorTests
{
    [Fact]
    public async Task StaleWithVerdict_LateAcceptCannotUndoNewerEscalation()
    {
        const string slug = "late-accept";
        SeedResolvedReviewCardPastGrace(slug);
        var escalation = new ReviewDecisionRecord(DateTime.UnixEpoch.AddMinutes(1), slug, Project,
            ReviewDecisionKind.Escalate, "Current blocker", "", "", "");
        ReviewDecisionLog.Append(_workspace, escalation);
        ReviewDecisionLog.Append(_workspace, escalation with
        {
            CreatedAt = escalation.CreatedAt.AddMinutes(-1),
            Kind = ReviewDecisionKind.AcceptAsDone,
            Reason = "Earlier assessment",
        });

        await BuildOrchestrator(cliResponse: "").TickOnceAsync(_workspace, CancellationToken.None);

        Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.Escalated, slug)));
    }

    [Theory]
    [InlineData(ReviewDecisionKind.Reissue, TaskStates.Ready)]
    [InlineData(ReviewDecisionKind.Escalate, TaskStates.Escalated)]
    [InlineData(ReviewDecisionKind.AcceptAsDone, TaskStates.HumanReview)]
    public async Task StaleWithVerdict_BackfillsDueLaneMove_ForEachVerdictType(
        ReviewDecisionKind verdict, string expectedLane)
    {
        // The move-after-verdict bug: the verdict path resolved the agent
        // sentinel (its [orchestrator]/[supervisor] follow-up line) then
        // warned-but-continued on a failed MoveJob, leaving the card parked in
        // 4-auto-review WITH a journalled verdict. Every other guard skips it
        // (sentinel resolved; IsStaleWithoutVerdict only covers the no-verdict
        // case), so it hangs. The backfill nudges the due move after the grace
        // window: reissue -> 2-ready, escalate -> 5e-escalated, accept -> 5-human-review.
        var slug = $"stuck-{verdict}".ToLowerInvariant();
        SeedResolvedReviewCardPastGrace(slug);
        ReviewDecisionLog.Append(_workspace, new ReviewDecisionRecord(
            CreatedAt: DateTime.UtcNow.AddMinutes(-25),
            JobId: slug,
            Project: Project,
            Kind: verdict,
            Reason: "verdict recorded but the lane move never completed",
            Prompt: "(seed)",
            Response: "(seed)",
            FollowUp: string.Empty));

        var calls = 0;
        var orchestrator = BuildOrchestrator(
            cliResponse: "[[ORCHESTRATOR_DECISION: action=reissue; reason=should not run]]",
            onCall: () => calls++);

        await orchestrator.TickOnceAsync(_workspace, CancellationToken.None);

        // Deterministic backfill: no fast-model call.
        Assert.Equal(0, calls);
        Assert.True(Directory.Exists(Path.Combine(_watchPath, expectedLane, slug)));
        Assert.False(Directory.Exists(Path.Combine(_watchPath, TaskStates.AutoReview, slug)));

        // Idempotent: the backfill performs only the move, it does not append a
        // second verdict record (the original is the source of truth).
        var records = ReviewDecisionLog.ReadAll(_workspace, Project);
        Assert.Single(records);
        Assert.Equal(verdict, records[0].Kind);
    }

    [Fact]
    public async Task StaleWithVerdict_DoesNotFire_BeforeGraceWindow()
    {
        // A card that has only just had its verdict recorded (log mtime fresh)
        // must NOT be force-moved: a verdict path may still be completing its own
        // move on the same tick. Only a card stuck past the grace window is stale.
        SeedResolvedReviewCardPastGrace("fresh-verdict");
        // Re-stamp the log to "now" so the grace window has not elapsed.
        File.SetLastWriteTimeUtc(TaskPathLog(TaskStates.AutoReview, "fresh-verdict"), DateTime.UtcNow);
        ReviewDecisionLog.Append(_workspace, new ReviewDecisionRecord(
            CreatedAt: DateTime.UtcNow,
            JobId: "fresh-verdict",
            Project: Project,
            Kind: ReviewDecisionKind.Escalate,
            Reason: "just recorded",
            Prompt: "(seed)",
            Response: "(seed)",
            FollowUp: string.Empty));

        var orchestrator = BuildOrchestrator(cliResponse: "[[ORCHESTRATOR_DECISION: action=reissue; reason=noop]]");
        await orchestrator.TickOnceAsync(_workspace, CancellationToken.None);

        // Untouched: still in 4-auto-review (the grace window protects it).
        Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.AutoReview, "fresh-verdict")));
        Assert.False(Directory.Exists(Path.Combine(_watchPath, TaskStates.HumanReview, "fresh-verdict")));
    }

    [Fact]
    public async Task StaleWithVerdict_SkippedVerdict_IsNotForceMoved()
    {
        // A Skipped record (no decision sentinel parsed) does NOT resolve the
        // agent sentinel, so the normal sentinel path re-processes the card. The
        // backfill must not treat Skipped as a due move and yank it out of lane.
        SeedResolvedReviewCardPastGrace("skipped-card");
        ReviewDecisionLog.Append(_workspace, new ReviewDecisionRecord(
            CreatedAt: DateTime.UtcNow.AddMinutes(-25),
            JobId: "skipped-card",
            Project: Project,
            Kind: ReviewDecisionKind.Skipped,
            Reason: "no sentinel parsed",
            Prompt: "(seed)",
            Response: "(seed)",
            FollowUp: string.Empty));

        var orchestrator = BuildOrchestrator(cliResponse: "[[ORCHESTRATOR_DECISION: action=reissue; reason=noop]]");
        await orchestrator.TickOnceAsync(_workspace, CancellationToken.None);

        Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.AutoReview, "skipped-card")));
        Assert.False(Directory.Exists(Path.Combine(_watchPath, TaskStates.Ready, "skipped-card")));
        Assert.False(Directory.Exists(Path.Combine(_watchPath, TaskStates.HumanReview, "skipped-card")));
    }

    [Fact]
    public async Task UnworkedCardWithNoCoreRun_BouncesToReady_NotArchive()
    {
        // ASS-693 / ASS-716: a planning run placed follow-up tasks directly in
        // 4-auto-review. A card that never ran a core agent run (no
        // cli-output.log) has nothing to review; left there, a sweep wiped it to
        // 7-archive unworked. The sweep-guard bounces it to 2-ready instead -
        // deterministically, with no fast-model call - so the pickup loop runs it.
        var calls = 0;
        SeedReviewJobWithoutCoreRun("unworked-subtask");
        var orchestrator = BuildOrchestrator(cliResponse: "", onCall: () => calls++);

        await orchestrator.TickOnceAsync(_workspace, CancellationToken.None);

        Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.Ready, "unworked-subtask")));
        Assert.False(Directory.Exists(Path.Combine(_watchPath, TaskStates.AutoReview, "unworked-subtask")));
        Assert.False(Directory.Exists(Path.Combine(_watchPath, TaskStates.Archive, "unworked-subtask")));

        // Deterministic bounce: no fast-model decision call was made.
        Assert.Equal(0, calls);

        // An operator-facing note explains the bounce on the moved card.
        var log = ReadCliLog(TaskStates.Ready, "unworked-subtask");
        Assert.Contains("no core run", log);

        var record = ReadOnlyDecisionRecord();
        Assert.Equal(ReviewDecisionKind.Reissue, record.Kind);
        Assert.Equal("unworked-subtask", record.JobId);
    }

    [Fact]
    public async Task UnworkedCardBounce_IsIdempotent_AcrossTicks()
    {
        // Re-bill safety: a successful bounce takes the card out of
        // 4-auto-review, so a second tick finds nothing to do.
        SeedReviewJobWithoutCoreRun("unworked-once");
        var orchestrator = BuildOrchestrator(cliResponse: "");

        await orchestrator.TickOnceAsync(_workspace, CancellationToken.None);
        await orchestrator.TickOnceAsync(_workspace, CancellationToken.None);

        Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.Ready, "unworked-once")));
        Assert.False(Directory.Exists(Path.Combine(_watchPath, TaskStates.AutoReview, "unworked-once")));
        Assert.Single(ReviewDecisionLog.ReadAll(_workspace, Project));
    }

    [Fact]
    public async Task StaleWithVerdict_BackfillIsIdempotent_AcrossTicks()
    {
        // Re-bill safety / move-retry semantics: the backfill appends no new
        // verdict record and a successful move takes the card out of the lane,
        // so a second tick is a clean no-op. The same guard is what retries the
        // move on a later tick when an earlier move did not stick (move-lock).
        SeedResolvedReviewCardPastGrace("idempotent-stuck");
        ReviewDecisionLog.Append(_workspace, new ReviewDecisionRecord(
            CreatedAt: DateTime.UtcNow.AddMinutes(-25),
            JobId: "idempotent-stuck",
            Project: Project,
            Kind: ReviewDecisionKind.Escalate,
            Reason: "verdict recorded but the lane move never completed",
            Prompt: "(seed)",
            Response: "(seed)",
            FollowUp: string.Empty));

        var orchestrator = BuildOrchestrator(cliResponse: "[[ORCHESTRATOR_DECISION: action=reissue; reason=noop]]");

        await orchestrator.TickOnceAsync(_workspace, CancellationToken.None);
        await orchestrator.TickOnceAsync(_workspace, CancellationToken.None);

        // Moved exactly once to 5e-escalated; second tick finds nothing to do.
        Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.Escalated, "idempotent-stuck")));
        Assert.False(Directory.Exists(Path.Combine(_watchPath, TaskStates.AutoReview, "idempotent-stuck")));

        // No new verdict records were appended by the backfill (only the seed).
        var records = ReviewDecisionLog.ReadAll(_workspace, Project);
        Assert.Single(records);
    }

    [Fact]
    public async Task BootSweep_ProcessesPreExistingAutoReviewItem_Immediately()
    {
        // The audit case: a BLOCKED job that landed in 4-auto-review while
        // the backend was offline and is now stuck. The boot sweep
        // (one-shot call to TickOnceAsync before the recurring loop
        // starts) must pick it up on the very first tick rather than
        // waiting for the 30-second interval.
        SeedReviewJobWithBlocked("audit-stuck-blocked", "awaiting user input");

        var orchestrator = BuildOrchestrator(cliResponse: "");

        await orchestrator.TickOnceAsync(_workspace, CancellationToken.None);

        var record = ReadOnlyDecisionRecord();
        Assert.Equal(ReviewDecisionKind.Escalate, record.Kind);
        Assert.Equal("audit-stuck-blocked", record.JobId);
    }

    [Fact]
    public void BuildOrchestratorVerdictLookup_ReturnsLatestKindPerJob()
    {
        // Two journal entries for the same job: the latest one wins.
        ReviewDecisionLog.Append(_workspace, new ReviewDecisionRecord(
            CreatedAt: DateTime.UtcNow.AddMinutes(-5),
            JobId: "job-a", Project: Project,
            Kind: ReviewDecisionKind.Reissue,
            Reason: "first try", Prompt: "p", Response: "r", FollowUp: "f"));
        ReviewDecisionLog.Append(_workspace, new ReviewDecisionRecord(
            CreatedAt: DateTime.UtcNow,
            JobId: "job-a", Project: Project,
            Kind: ReviewDecisionKind.Escalate,
            Reason: "gave up", Prompt: "p", Response: "r", FollowUp: ""));
        // A separate job with one acceptAsDone record.
        ReviewDecisionLog.Append(_workspace, new ReviewDecisionRecord(
            CreatedAt: DateTime.UtcNow,
            JobId: "job-b", Project: Project,
            Kind: ReviewDecisionKind.AcceptAsDone,
            Reason: "looks good", Prompt: "p", Response: "r", FollowUp: ""));

        var jobs = new[]
        {
            new TaskInfo { Id = "job-a", TaskKey = $"{_watchPath}::job-a", ProjectName = Project, WatchPath = _watchPath, State = TaskStates.HumanReview },
            new TaskInfo { Id = "job-b", TaskKey = $"{_watchPath}::job-b", ProjectName = Project, WatchPath = _watchPath, State = TaskStates.HumanReview },
            new TaskInfo { Id = "job-c", TaskKey = $"{_watchPath}::job-c", ProjectName = Project, WatchPath = _watchPath, State = TaskStates.AutoReview },
        };
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["TaskRepository"] = _workspace })
            .Build();

        var lookup = TaskEndpointHelpers.BuildOrchestratorVerdictLookup(jobs, config);

        Assert.Equal("escalate", lookup[$"{_watchPath}::job-a"]);
        Assert.Equal("accept",   lookup[$"{_watchPath}::job-b"]);
        Assert.False(lookup.ContainsKey($"{_watchPath}::job-c"));
    }

    [Fact]
    public void BuildOrchestratorVerdictLookup_DropsVerdictOlderThanLatestClaim()
    {
        var oldDecisionAt = DateTime.UtcNow.AddMinutes(-5);
        var newClaimAt = DateTime.UtcNow.AddMinutes(-1);
        ReviewDecisionLog.Append(_workspace, new ReviewDecisionRecord(
            CreatedAt: oldDecisionAt,
            JobId: "job-a", Project: Project,
            Kind: ReviewDecisionKind.Escalate,
            Reason: "old cycle", Prompt: "p", Response: "r", FollowUp: ""));

        var job = new TaskInfo
        {
            Id = "job-a",
            TaskKey = $"{_watchPath}::job-a",
            ProjectName = Project,
            WatchPath = _watchPath,
            State = TaskStates.Progress,
            Provenance = new TaskProvenance
            {
                Transitions =
                [
                    new TaskProvenanceTransition { Lane = TaskStates.AutoReview, AtUtc = oldDecisionAt.AddMinutes(-1) },
                    new TaskProvenanceTransition { Lane = TaskStates.Progress, AtUtc = newClaimAt },
                ],
            },
        };
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["TaskRepository"] = _workspace })
            .Build();

        var lookup = TaskEndpointHelpers.BuildOrchestratorVerdictLookup([job], config);

        Assert.False(lookup.ContainsKey(job.TaskKey));
    }

    [Fact]
    public void CardProjection_DropsOutcomeIssueOlderThanLatestClaim()
    {
        var claimAt = DateTime.UtcNow;
        var stale = new TaskInfo
        {
            Id = "job-a",
            TaskKey = $"{_watchPath}::job-a",
            ProjectName = Project,
            WatchPath = _watchPath,
            State = TaskStates.Progress,
            OutcomeIssue = new TaskOutcomeIssue
            {
                Kind = "environment-blocker",
                LastSeenAt = claimAt.AddMinutes(-2),
            },
            Provenance = new TaskProvenance
            {
                Transitions =
                [
                    new TaskProvenanceTransition { Lane = TaskStates.Progress, AtUtc = claimAt },
                ],
            },
        };
        var current = stale with
        {
            OutcomeIssue = stale.OutcomeIssue with { LastSeenAt = claimAt.AddMinutes(1) },
        };

        Assert.True(TaskEndpointHelpers.IsOutcomeIssueFromSupersededAttempt(stale));
        Assert.False(TaskEndpointHelpers.IsOutcomeIssueFromSupersededAttempt(current));
    }

    [Fact]
    public void Backfill_AcceptedCleanCard_StripsStaleConcernTags()
    {
        // AC2 migration: a card already parked in 5-human-review carries stale
        // concern tags from before the reconcile fix. Its latest decision is a
        // clean accept (no concerns recorded) and no outcome issue -> the boot
        // sweep strips the concern chips but leaves the unrelated registry tag.
        SeedHumanReviewCard("backfill-clean", new[] { "requirement:concerns", "quality:concerns", "area-backend" });
        AppendAcceptDecision("backfill-clean", "Multi-aspect: all aspects pass");
        var orchestrator = BuildOrchestratorWithAspects(_ => string.Empty);

        orchestrator.BackfillStaleConcernTags(_workspace, CancellationToken.None);

        var tags = ReadJobTags(TaskStates.HumanReview, "backfill-clean");
        Assert.DoesNotContain(tags, t => t.EndsWith(":concerns", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("area-backend", tags);
    }

    [Fact]
    public void Backfill_AcceptWithConcerns_KeepsRecordedConcernsDropsStale()
    {
        // accept-with-concerns is legitimate: the decision recorded exactly
        // quality:concerns. The sweep must keep that and only strip the stale
        // requirement:concerns left over from an earlier pass.
        SeedHumanReviewCard("backfill-partial", new[] { "requirement:concerns", "quality:concerns" });
        AppendAcceptDecision("backfill-partial", "Multi-aspect: accept with concerns (quality:concerns)");
        var orchestrator = BuildOrchestratorWithAspects(_ => string.Empty);

        orchestrator.BackfillStaleConcernTags(_workspace, CancellationToken.None);

        var tags = ReadJobTags(TaskStates.HumanReview, "backfill-partial");
        Assert.Contains("quality:concerns", tags);
        Assert.DoesNotContain("requirement:concerns", tags);
    }

    [Fact]
    public void Backfill_AcceptCardWithActiveOutcomeIssue_PreservesConcernTags()
    {
        // Negative gate: an active runner-outcome issue (missing sentinel) means
        // something is still open, so the sweep must NOT touch the concern tags.
        SeedHumanReviewCard("backfill-outcome", new[] { "quality:concerns" });
        File.WriteAllText(
            Path.Combine(_watchPath, TaskStates.HumanReview, "backfill-outcome", "logs", "cli-output.log"),
            $"[12:00:00.000] [orchestrator] missing-terminal-sentinel{Environment.NewLine}");
        AppendAcceptDecision("backfill-outcome", "Multi-aspect: all aspects pass");
        var orchestrator = BuildOrchestratorWithAspects(_ => string.Empty);

        orchestrator.BackfillStaleConcernTags(_workspace, CancellationToken.None);

        var tags = ReadJobTags(TaskStates.HumanReview, "backfill-outcome");
        Assert.Contains("quality:concerns", tags);
    }

    [Fact]
    public void OutcomeBackfill_AcceptedHumanReviewCard_ClearsStaleClassifierUnknownChip()
    {
        // ASS-775: a 5-human-review card the orchestrator accepted still derives a
        // classifier-unknown chip because the accept note never reached the log.
        // The backfill writes a reconcile note so the read path drops the chip.
        SeedHumanReviewCardWithLog("accepted-stale",
            $"[09:10:00.000] [orchestrator] [classifier-unknown] could not classify the agent's reply{Environment.NewLine}");
        AppendAcceptDecision("accepted-stale", "all aspects pass");
        var orchestrator = BuildOrchestratorWithAspects(_ => string.Empty);

        Assert.Equal("classifier-unknown", OutcomeKind(TaskStates.HumanReview, "accepted-stale"));

        orchestrator.BackfillStaleAcceptedOutcomeIssues(_workspace, CancellationToken.None);

        var log = ReadCliLog(TaskStates.HumanReview, "accepted-stale");
        Assert.Contains("reconciled on accept", log, StringComparison.OrdinalIgnoreCase);
        Assert.Null(OutcomeKind(TaskStates.HumanReview, "accepted-stale"));
    }

    [Fact]
    public void OutcomeBackfill_IsIdempotent_AppendsReconcileNoteOnce()
    {
        SeedHumanReviewCardWithLog("idempotent-stale",
            $"[09:10:00.000] [orchestrator] [classifier-unknown] could not classify the agent's reply{Environment.NewLine}");
        AppendAcceptDecision("idempotent-stale", "all aspects pass");

        // The backfill runs once per boot. Use a fresh orchestrator for each
        // call so the second pass sees the first pass's appended note through a
        // cold scanner cache (TaskIndexCache is keyed on task.json mtime and does
        // not invalidate on a cli-output.log append within one process).
        BuildOrchestratorWithAspects(_ => string.Empty)
            .BackfillStaleAcceptedOutcomeIssues(_workspace, CancellationToken.None);
        BuildOrchestratorWithAspects(_ => string.Empty)
            .BackfillStaleAcceptedOutcomeIssues(_workspace, CancellationToken.None);

        var log = ReadCliLog(TaskStates.HumanReview, "idempotent-stale");
        var occurrences = log.Split("reconciled on accept", StringSplitOptions.None).Length - 1;
        Assert.Equal(1, occurrences);
    }

    [Fact]
    public void OutcomeBackfill_EscalatedCard_PreservesChip()
    {
        // A 5-human-review card whose latest verdict is NOT accept (here: a reissue
        // record, i.e. not accepted) must keep its outcome chip - the gate only
        // touches accepted cards.
        SeedHumanReviewCardWithLog("escalated-open",
            $"[09:10:00.000] [orchestrator] [classifier-unknown] could not classify the agent's reply{Environment.NewLine}");
        AppendReissueDecision("escalated-open", "needs another pass");
        var orchestrator = BuildOrchestratorWithAspects(_ => string.Empty);

        orchestrator.BackfillStaleAcceptedOutcomeIssues(_workspace, CancellationToken.None);

        var log = ReadCliLog(TaskStates.HumanReview, "escalated-open");
        Assert.DoesNotContain("reconciled on accept", log, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("classifier-unknown", OutcomeKind(TaskStates.HumanReview, "escalated-open"));
    }

    [Fact]
    public void OutcomeReconciliationRule_SuppressesContradictingWarnOnlyWhenAccepted()
    {
        var classifierUnknown = new TaskOutcomeIssue { Kind = "classifier-unknown", Severity = "Warn" };
        var blocker = new TaskOutcomeIssue { Kind = "environment-blocker", Severity = "High" };

        Assert.True(TaskOutcomeIssueReconciliation.IsVerdictContradicting(classifierUnknown));
        Assert.False(TaskOutcomeIssueReconciliation.IsVerdictContradicting(blocker));
        Assert.False(TaskOutcomeIssueReconciliation.IsVerdictContradicting(null));

        Assert.True(TaskOutcomeIssueReconciliation.ShouldSuppress(classifierUnknown, verdictAccepted: true));
        Assert.False(TaskOutcomeIssueReconciliation.ShouldSuppress(classifierUnknown, verdictAccepted: false));
        Assert.False(TaskOutcomeIssueReconciliation.ShouldSuppress(blocker, verdictAccepted: true));
    }
}
