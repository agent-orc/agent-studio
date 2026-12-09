using System.Diagnostics;
using CodexCliRelease = AgentStudio.TaskServer.Contracts.CodexCliRelease;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

using Xunit;

namespace AgentStudio.Tests;

public partial class ReviewDecisionOrchestratorTests
{
    [Fact]
    public async Task TaskDone_AllAspectsPass_PromotesToHumanReview_WithoutConcernTags_AndWritesAspectMds()
    {
        SeedReviewJobWithDone("clean-job");
        var orchestrator = BuildOrchestratorWithAspects(
            aspectStub: _ => "[[ASPECT_VERDICT: status=pass; summary=ok]]\n[[TASK_DONE]]");

        await orchestrator.TickOnceAsync(_workspace, CancellationToken.None);

        // Lane: 4-auto-review -> 5-human-review (accept-as-done).
        Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.HumanReview, "clean-job")));
        Assert.False(Directory.Exists(Path.Combine(_watchPath, TaskStates.AutoReview, "clean-job")));

        // All four aspect MDs must exist with frontmatter status=pass.
        foreach (var aspect in new[] { "requirement-fit", "code-quality", "documentation-impact", "tests-and-evidence" })
        {
            var path = Path.Combine(_watchPath, TaskStates.HumanReview, "clean-job", $"aspect-{aspect}.md");
            Assert.True(File.Exists(path), $"missing aspect MD: {aspect}");
            Assert.Equal(AspectStatus.Pass, AspectVerdictParsing.ReadStatusFromReport(File.ReadAllText(path)));
        }

        // Job tags must NOT contain any *:concerns chips.
        var tags = ReadJobTags(TaskStates.HumanReview, "clean-job");
        Assert.DoesNotContain(tags, t => t.EndsWith(":concerns", StringComparison.OrdinalIgnoreCase));

        // Provenance: the orchestrator advanced this task toward Completed
        // (accept-as-done), so the orchestrator-moved tag must be stamped.
        Assert.Contains(ReviewDecisionOrchestrator.OrchestratorMovedTagId, tags);

        var outcomes = ReadPostProcessingOutcomes(TaskStates.HumanReview, "clean-job");
        Assert.Contains(outcomes, o => o.Outcome == PostProcessingOutcomes.PassToHumanReview);
        Assert.Contains(outcomes, o =>
            o.StepId == PipelineCatalogue.OrchestratorDecisionStepId &&
            o.Performer == PostProcessingPerformers.Orchestrator &&
            o.PerformerCliType == null);

        // Decision-journal records the accept-as-done with a multi-aspect reason.
        var record = ReadOnlyDecisionRecord();
        Assert.Equal(ReviewDecisionKind.AcceptAsDone, record.Kind);
        Assert.Contains("Multi-aspect", record.Reason);
    }

    [Fact]
    public async Task TaskDone_CleanPassWithoutLocalAdmission_PromotesAndRecordsAcceptDecision()
    {
        const string slug = "clean-pass-without-admission";
        SeedReviewJobWithDone(slug, withLocalDelivery: false);
        var pipeline = new PipelineExecutionLog(TokenTestServices.Pricing(), NullLogger<PipelineExecutionLog>.Instance);
        var orchestrator = BuildOrchestratorWithAspects(
            _ => "[[ASPECT_VERDICT: status=pass; summary=ok]]\n[[TASK_DONE]]", pipelineLog: pipeline);

        await orchestrator.TickOnceAsync(_workspace, CancellationToken.None);

        var promoted = Path.Combine(_watchPath, TaskStates.HumanReview, slug);
        Assert.True(Directory.Exists(promoted));
        Assert.False(File.Exists(Path.Combine(promoted, CompletionContentEvidence.LocalAdmissionFile)));
        var execution = pipeline.Read(promoted);
        Assert.NotNull(execution);
        var decision = Assert.Single(execution.Steps, step => step.StepId == PipelineCatalogue.OrchestratorDecisionStepId);
        Assert.Equal(PipelineStepStatus.Passed, decision.Status);
        Assert.Equal("accept", decision.Verdict);
    }

    [Fact]
    public async Task TaskDone_OneAspectConcerns_PromotesToHumanReview_AndAddsConcernsTag()
    {
        SeedReviewJobWithDone("concerns-job");
        var orchestrator = BuildOrchestratorWithAspects(aspectStub: aspect => aspect switch
        {
            "code-quality" => "[[ASPECT_VERDICT: status=concerns; classification=quality-advisory; summary=Duplicate helper is not used.]]\n[[TASK_DONE]]",
            _ => "[[ASPECT_VERDICT: status=pass; summary=ok]]\n[[TASK_DONE]]"
        });

        await orchestrator.TickOnceAsync(_workspace, CancellationToken.None);

        Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.HumanReview, "concerns-job")));

        var tags = ReadJobTags(TaskStates.HumanReview, "concerns-job");
        Assert.Contains("quality:concerns", tags);

        var outcomes = ReadPostProcessingOutcomes(TaskStates.HumanReview, "concerns-job");
        Assert.Contains(outcomes, o => o.Outcome == PostProcessingOutcomes.FindingsAdded);
        Assert.Contains(outcomes, o => o.Outcome == PostProcessingOutcomes.PassToHumanReview);

        // The aspect MD itself records the concern.
        var qualityMd = File.ReadAllText(Path.Combine(_watchPath, TaskStates.HumanReview, "concerns-job", "aspect-code-quality.md"));
        Assert.Equal(AspectStatus.Concerns, AspectVerdictParsing.ReadStatusFromReport(qualityMd));
        Assert.Contains("Duplicate helper is not used.", qualityMd);

        var record = ReadOnlyDecisionRecord();
        Assert.Equal(ReviewDecisionKind.AcceptAsDone, record.Kind);
        Assert.Contains("concerns", record.Reason);
    }

    [Fact]
    public async Task TaskDone_BlockAfterLifetimeBudgetSpent_AcceptsWithConcernsAndRaisesOneFollowUp()
    {
        // AGT-3008: the local path degrades a spent-budget code-quality block to
        // concerns. The finding moves to one linked follow-up card, so the
        // delivery reaches human review without another automatic fix round.
        // Seeded in the flat task store because the follow-up card lands there.
        var repository = SeedCitedReviewRepository("budget-spent", ReceiptPath);
        var orchestrator = BuildOrchestratorWithAspects(aspectStub: aspect => aspect switch
        {
            "code-quality" => ReceiptFailureVerdict,
            _ => "[[ASPECT_VERDICT: status=pass; summary=ok]]\n[[TASK_DONE]]"
        }, withTaskMutations: true, repository: repository);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskRepository"] = _workspace,
            ["WatchPaths:0:Name"] = Project,
            ["WatchPaths:0:Path"] = _watchPath,
            ["WatchPaths:0:RootPath"] = _watchPath,
        }).Build();
        var scanner = new TaskScannerService(config, NullLogger<TaskScannerService>.Instance,
            new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config));
        var sourceId = BuildTaskMutations(scanner, config).CreateJob(new AgentStudio.Shared.CreateTaskRequest
        {
            Id = "budget-spent",
            Title = "Budget spent",
            Agent = CliTypes.Claude,
            CliType = CliTypes.Claude,
            WatchPath = _watchPath,
            TargetState = TaskStates.AutoReview,
            PromptMarkdown = "Do the thing.",
        });
        var folder = Assert.IsType<TaskInfo>(scanner.FindJob(sourceId!, _watchPath)).FolderPath;
        Directory.CreateDirectory(Path.Combine(folder, "logs"));
        File.WriteAllText(Path.Combine(folder, "logs", "cli-output.log"),
            $"[12:00:00.000] [stdout] starting{Environment.NewLine}[12:00:01.000] [stdout] [[TASK_DONE]]{Environment.NewLine}");
        SeedLocalReviewDelivery(folder, repository);
        File.WriteAllText(Path.Combine(folder, ReviewRoundBudgetStore.FileName),
            System.Text.Json.JsonSerializer.Serialize(new ReviewRoundBudgetLedger(
                    Enumerable.Range(1, 3).Select(round =>
                        new DeliveredReviewRound($"review-{round}", ["code-quality"], [])).ToArray()),
                new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)));

        await orchestrator.TickOnceAsync(_workspace, CancellationToken.None);

        scanner.InvalidateCache();
        var source = Assert.IsType<TaskInfo>(scanner.FindJob(sourceId!, _watchPath));
        Assert.Equal(TaskStates.HumanReview, source.State);
        var record = ReadOnlyDecisionRecord();
        Assert.Equal(ReviewDecisionKind.AcceptAsDone, record.Kind);
        var qualityMd = File.ReadAllText(Path.Combine(source.FolderPath, "aspect-code-quality.md"));
        Assert.Equal(AspectStatus.Concerns, AspectVerdictParsing.ReadStatusFromReport(qualityMd));
        Assert.Contains("A write failure leaves the receipt marked complete", qualityMd);

        var ledger = ReviewRoundBudgetStore.Read(source.FolderPath);
        Assert.Equal(4, ledger.Delivered);
        var charged = ledger.Rounds[^1];
        Assert.Equal(["code-quality"], charged.DegradedAspects);
        Assert.Equal("code-quality", charged.SpentBy);
        var followUp = Assert.Single(scanner.ScanAllJobs(), task => task.CreationSource == "review-budget-follow-up");
        Assert.Equal(charged.FollowUpTaskKey, followUp.Key ?? followUp.Id);
        Assert.Equal(TaskStates.Ready, followUp.State);
        Assert.Contains(sourceId!, followUp.References?.FollowUpOf ?? []);
        Assert.Equal([charged.FollowUpTaskKey!], source.References?.RaisedFollowUps);
        Assert.Contains("A write failure leaves the receipt marked complete", File.ReadAllText(Path.Combine(followUp.FolderPath, "prompt.md")));
    }

    [Fact]
    public async Task TaskDone_ConcernsOnlyAfterCardBudgetSpent_AcceptsWithoutFollowUp()
    {
        // AGT-3054: a spent card budget only intervenes when the review would
        // open another round. A concern that opens no concern round keeps the
        // Pass, exactly like the Remote Review plane, and raises no follow-up.
        var (orchestrator, scanner, sourceId) = SpentCardBudgetDelivery("budget-concerns",
            aspect => aspect == "code-quality"
                ? "[[ASPECT_VERDICT: status=concerns; summary=Helper duplicated.]]\n[[TASK_DONE]]"
                : "[[ASPECT_VERDICT: status=pass; summary=ok]]\n[[TASK_DONE]]");

        await orchestrator.TickOnceAsync(_workspace, CancellationToken.None);

        scanner.InvalidateCache();
        var source = Assert.IsType<TaskInfo>(scanner.FindJob(sourceId, _watchPath));
        Assert.Equal(TaskStates.HumanReview, source.State);
        Assert.DoesNotContain(scanner.ScanAllJobs(), task => task.CreationSource == "review-budget-follow-up");
        Assert.Empty(ReviewRoundBudgetStore.Read(source.FolderPath).Rounds[^1].DegradedAspects);
        Assert.DoesNotContain(_timeline.ReadAll(source.FolderPath),
            item => item.Kind == TimelineEventKinds.CardRoundBudgetDisposition);
    }

    [Fact]
    public async Task TaskDone_NonTestBlockAfterCardBudgetSpent_AcceptsWithOneFollowUpAndReceipt()
    {
        var repository = SeedCitedReviewRepository("budget-code-block", ReceiptPath);
        var (orchestrator, scanner, sourceId) = SpentCardBudgetDelivery("budget-code-block",
            aspect => aspect == "code-quality"
                ? ReceiptFailureVerdict
                : "[[ASPECT_VERDICT: status=pass; summary=ok]]\n[[TASK_DONE]]", repository);

        await orchestrator.TickOnceAsync(_workspace, CancellationToken.None);

        scanner.InvalidateCache();
        var source = Assert.IsType<TaskInfo>(scanner.FindJob(sourceId, _watchPath));
        Assert.Equal(TaskStates.HumanReview, source.State);
        Assert.Equal(ReviewDecisionKind.AcceptAsDone, ReadOnlyDecisionRecord().Kind);
        var followUp = Assert.Single(scanner.ScanAllJobs(), task => task.CreationSource == "review-budget-follow-up");
        Assert.Contains(sourceId, followUp.References?.FollowUpOf ?? []);
        var receipt = Assert.Single(_timeline.ReadAll(source.FolderPath),
            item => item.Kind == TimelineEventKinds.CardRoundBudgetDisposition);
        Assert.Equal(nameof(CardRoundBudgetAction.DegradeToFollowUp), receipt.Details!["disposition"]);
        Assert.Equal("4", receipt.Details["roundsUsed"]);
        Assert.Equal("4", receipt.Details["roundsAllowed"]);
        Assert.Equal("code-quality", receipt.Details["blockingAspects"]);
    }

    [Fact]
    public async Task TaskDone_TestBlockAfterCardBudgetSpent_EscalatesWithReceipt()
    {
        var (orchestrator, scanner, sourceId) = SpentCardBudgetDelivery("budget-test-block",
            aspect => aspect == "tests-and-evidence"
                ? "[[ASPECT_VERDICT: status=block; summary=The new branch in backend/Other.cs has no test.; evidence_checked=backend/Other.cs and its corresponding tests; missing=A regression test for the new branch.]]\n[[TASK_DONE]]"
                : "[[ASPECT_VERDICT: status=pass; summary=ok]]\n[[TASK_DONE]]");

        await orchestrator.TickOnceAsync(_workspace, CancellationToken.None);

        scanner.InvalidateCache();
        var source = Assert.IsType<TaskInfo>(scanner.FindJob(sourceId, _watchPath));
        Assert.Equal(TaskStates.Escalated, source.State);
        Assert.DoesNotContain(scanner.ScanAllJobs(), task => task.CreationSource == "review-budget-follow-up");
        var receipt = Assert.Single(_timeline.ReadAll(source.FolderPath),
            item => item.Kind == TimelineEventKinds.OrchestratorEscalated);
        Assert.Equal("card-round-budget", receipt.Details!["cause"]);
        Assert.Equal(nameof(CardRoundBudgetAction.Escalate), receipt.Details["disposition"]);
        Assert.Equal("4", receipt.Details["roundsUsed"]);
        Assert.Equal("4", receipt.Details["roundsAllowed"]);
        Assert.Equal("tests-and-evidence", receipt.Details["blockingAspects"]);
    }

    /// <summary>
    /// A flat-store delivery in 4-auto-review whose card budget the Remote
    /// Review plane already spent: four journaled finding rounds on the timeline.
    /// </summary>
    private (ReviewDecisionOrchestrator Orchestrator, TaskScannerService Scanner, string SourceId)
        SpentCardBudgetDelivery(string id, Func<string, string> aspectStub, string? repository = null)
    {
        var orchestrator = BuildOrchestratorWithAspects(aspectStub, withTaskMutations: true, repository: repository);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskRepository"] = _workspace,
            ["WatchPaths:0:Name"] = Project,
            ["WatchPaths:0:Path"] = _watchPath,
            ["WatchPaths:0:RootPath"] = _watchPath,
        }).Build();
        var scanner = new TaskScannerService(config, NullLogger<TaskScannerService>.Instance,
            new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config));
        var sourceId = BuildTaskMutations(scanner, config).CreateJob(new AgentStudio.Shared.CreateTaskRequest
        {
            Id = id,
            Title = "Card budget spent",
            Agent = CliTypes.Claude,
            CliType = CliTypes.Claude,
            WatchPath = _watchPath,
            TargetState = TaskStates.AutoReview,
            PromptMarkdown = "Do the thing.",
        })!;
        var folder = Assert.IsType<TaskInfo>(scanner.FindJob(sourceId, _watchPath)).FolderPath;
        Directory.CreateDirectory(Path.Combine(folder, "logs"));
        File.WriteAllText(Path.Combine(folder, "logs", "cli-output.log"),
            $"[12:00:00.000] [stdout] starting{Environment.NewLine}[12:00:01.000] [stdout] [[TASK_DONE]]{Environment.NewLine}");
        SeedLocalReviewDelivery(folder, repository);
        for (var round = 1; round <= CardRoundBudget.DefaultRoundsPerCard; round++)
            _timeline.Append(folder, TimelineEventKinds.QualityLoopReopened, TimelineActors.QualityLoop,
                $"Seeded review finding round {round}.",
                details: new Dictionary<string, string>
                {
                    ["reviewAttemptId"] = $"review-seeded-{round}",
                    ["cause"] = "multi-aspect-block",
                });
        return (orchestrator, scanner, sourceId);
    }

    [Fact]
    public async Task TaskDone_PostProcessingEvidence_AttributesDeterministicDecisionWithoutInventedCli()
    {
        SeedReviewJobWithDone("codex-main-deterministic-post", agent: CliTypes.Codex);
        var orchestrator = BuildOrchestratorWithAspects(
            aspectStub: _ => "[[ASPECT_VERDICT: status=pass; summary=ok]]\n[[TASK_DONE]]");

        await orchestrator.TickOnceAsync(_workspace, CancellationToken.None);

        var taskJson = File.ReadAllText(Path.Combine(_watchPath, TaskStates.HumanReview, "codex-main-deterministic-post", "task.json"));
        Assert.Contains("\"agent\": \"codex\"", taskJson);

        var outcomes = ReadPostProcessingOutcomes(TaskStates.HumanReview, "codex-main-deterministic-post");
        Assert.Contains(outcomes, o =>
            o.Outcome == PostProcessingOutcomes.PassToHumanReview &&
            o.Performer == PostProcessingPerformers.Orchestrator &&
            o.PerformerCliType == null);
    }

    [Fact]
    public async Task TaskDone_FollowUpAllPass_RemovesStaleConcernTagsFromEarlierPass()
    {
        // Regression ("concern tags bleiben kleben"): an earlier auto-review
        // pass left requirement:concerns + quality:concerns on the card. A
        // later pass that now accepts cleanly must STRIP those stale concern
        // tags - merge-only left them stuck even though nothing is open.
        // Non-aspect tags (here a plain registry tag) must survive.
        SeedReviewJobWithDone("stale-concerns-job",
            initialTags: new[] { "requirement:concerns", "quality:concerns", "area-backend" });
        var orchestrator = BuildOrchestratorWithAspects(
            aspectStub: _ => "[[ASPECT_VERDICT: status=pass; summary=ok]]\n[[TASK_DONE]]");

        await orchestrator.TickOnceAsync(_workspace, CancellationToken.None);

        Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.HumanReview, "stale-concerns-job")));

        var tags = ReadJobTags(TaskStates.HumanReview, "stale-concerns-job");
        Assert.DoesNotContain(tags, t => t.EndsWith(":concerns", StringComparison.OrdinalIgnoreCase));
        // The unrelated registry tag and the orchestrator provenance tag stay.
        Assert.Contains("area-backend", tags);
        Assert.Contains(ReviewDecisionOrchestrator.OrchestratorMovedTagId, tags);
    }

    [Fact]
    public async Task TaskDone_FollowUpReducedConcerns_KeepsCurrentDropsStale()
    {
        // A later pass narrows the open concerns from two namespaces to one:
        // the now-clean requirement:concerns must drop while the still-open
        // quality:concerns is kept (reconcile, not blanket-strip).
        SeedReviewJobWithDone("reduced-concerns-job",
            initialTags: new[] { "requirement:concerns", "quality:concerns" });
        var orchestrator = BuildOrchestratorWithAspects(aspectStub: aspect => aspect switch
        {
            "code-quality" => "[[ASPECT_VERDICT: status=concerns; summary=Helper duplicated.]]\n[[TASK_DONE]]",
            _ => "[[ASPECT_VERDICT: status=pass; summary=ok]]\n[[TASK_DONE]]"
        });

        await orchestrator.TickOnceAsync(_workspace, CancellationToken.None);

        var tags = ReadJobTags(TaskStates.HumanReview, "reduced-concerns-job");
        Assert.Contains("quality:concerns", tags);
        Assert.DoesNotContain("requirement:concerns", tags);
    }

    [Fact]
    public async Task TaskDone_OneAspectBlocks_ReissuesToReadyTop_WithFollowUpFile()
    {
        SeedReviewJobWithDone("blocked-job");
        var orchestrator = BuildOrchestratorWithAspects(aspectStub: aspect => aspect switch
        {
            "requirement-fit" => "[[ASPECT_VERDICT: status=block; summary=Acceptance criterion 2 missing.; evidence_checked=Task prompt and delivery diff; missing=The implementation required by acceptance criterion 2.]]\n[[TASK_DONE]]",
            "code-quality" => "[[ASPECT_VERDICT: status=concerns; classification=quality-advisory; summary=Remove the redundant release argument.]]\n[[TASK_DONE]]",
            _ => "[[ASPECT_VERDICT: status=pass; summary=ok]]\n[[TASK_DONE]]"
        });

        await orchestrator.TickOnceAsync(_workspace, CancellationToken.None);

        // A blocking aspect parks the job in 2-ready at order 0 (never
        // straight to 3-progress - that's the race the lane-write rule
        // forbids).
        Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.Ready, "blocked-job")));
        Assert.False(Directory.Exists(Path.Combine(_watchPath, TaskStates.Progress, "blocked-job")));
        Assert.False(Directory.Exists(Path.Combine(_watchPath, TaskStates.AutoReview, "blocked-job")));
        Assert.False(Directory.Exists(Path.Combine(_watchPath, TaskStates.HumanReview, "blocked-job")));
        Assert.Equal(0, ReadJobOrder(TaskStates.Ready, "blocked-job"));

        // Follow-up file lists the per-aspect findings.
        var followUp = File.ReadAllText(Path.Combine(_watchPath, TaskStates.Ready, "blocked-job", "orchestrator-follow-up.md"));
        Assert.Contains("requirement-fit", followUp);
        Assert.Contains("Acceptance criterion 2 missing.", followUp);
        Assert.Contains("The implementation required by acceptance criterion 2.", followUp);
        Assert.DoesNotContain("redundant release argument", followUp);
        Assert.Contains("redundant release argument", File.ReadAllText(
            Path.Combine(_watchPath, TaskStates.Ready, "blocked-job", "aspect-code-quality.md")));

        // Aspect MDs travel with the folder to 2-ready.
        Assert.True(File.Exists(Path.Combine(_watchPath, TaskStates.Ready, "blocked-job", "aspect-requirement-fit.md")));

        var record = ReadOnlyDecisionRecord();
        Assert.Equal(ReviewDecisionKind.Reissue, record.Kind);
        Assert.Contains("Multi-aspect block", record.Reason);

        var outcomes = ReadPostProcessingOutcomes(TaskStates.Ready, "blocked-job");
        Assert.Contains(outcomes, o =>
            o.Outcome == PostProcessingOutcomes.NeedsFollowUpTask &&
            o.Performer == PostProcessingPerformers.Orchestrator &&
            o.PerformerCliType == null);
    }

    [Theory]
    [InlineData("Infra crash recovery loses pending state")]
    [InlineData("The product returns no parseable verdict when input is valid")]
    public async Task TaskDone_ProductBlockWithInfrastructureWords_ReissuesForCoding(string summary)
    {
        const string citedPath = "backend/Resume.cs";
        var repository = SeedCitedReviewRepository("product-block", citedPath);
        SeedReviewJobWithDone("product-block", repository: repository);
        var orchestrator = BuildOrchestratorWithAspects(aspect => aspect == "code-quality"
            ? $"[[ASPECT_VERDICT: status=block; classification=quality-confirmed; summary={summary}; evidence_checked={citedPath} ResumePending; missing=ResumePending drops the recorded result.]]\n[[TASK_DONE]]"
            : "[[ASPECT_VERDICT: status=pass; summary=ok]]\n[[TASK_DONE]]", repository: repository);

        await orchestrator.TickOnceAsync(_workspace, CancellationToken.None);

        var folder = Path.Combine(_watchPath, TaskStates.Ready, "product-block");
        Assert.True(Directory.Exists(folder));
        Assert.Equal(ReviewDecisionKind.Reissue, ReadOnlyDecisionRecord().Kind);
        Assert.Contains(summary, File.ReadAllText(Path.Combine(folder, "orchestrator-follow-up.md")));
        Assert.False(Directory.Exists(Path.Combine(_watchPath, TaskStates.Escalated, "product-block")));
    }

    [Fact]
    public async Task TaskDone_ExplicitUnparseableMarker_EscalatesWithoutCodingRound()
    {
        SeedReviewJobWithDone("unparseable-review");
        var calls = 0;
        var orchestrator = BuildOrchestratorWithAspects(aspect =>
        {
            if (aspect != "code-quality") return "[[ASPECT_VERDICT: status=pass; summary=ok]]\n[[TASK_DONE]]";
            calls++;
            return "Reviewer unavailable.";
        });

        await orchestrator.TickOnceAsync(_workspace, CancellationToken.None);

        Assert.Equal(2, calls);
        Assert.Equal(ReviewDecisionKind.Escalate, ReadOnlyDecisionRecord().Kind);
        var folder = Path.Combine(_watchPath, TaskStates.Escalated, "unparseable-review");
        Assert.Contains("review:unparseable", File.ReadAllText(Path.Combine(folder, "aspect-code-quality.md")));
        Assert.False(File.Exists(Path.Combine(folder, "orchestrator-follow-up.md")));
    }

    [Fact]
    public async Task TaskDone_AspectVerdictInfraCrash_EscalatesEnvironmental_WithoutBudgetBurn()
    {
        // AGT-2021: the reviewing CLI dies on both the run and the single
        // environmental retry, so no aspect produces a verdict. This is an
        // INFRASTRUCTURE crash, not the card's unfinished work. The card must be
        // escalated flagged environmental (InfraCrash), NEVER reissued or accepted,
        // and the escalation must NOT burn the reissue budget (an Escalate record,
        // never a Reissue).
        SeedReviewJobWithDone("infra-crash-job");
        var orchestrator = BuildOrchestratorWithAspects(aspectStub: _ => string.Empty);

        await orchestrator.TickOnceAsync(_workspace, CancellationToken.None);

        // Lane: moved to 5e-escalated, never accepted (5-human-review) or
        // reissued (2-ready).
        Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.Escalated, "infra-crash-job")));
        Assert.False(Directory.Exists(Path.Combine(_watchPath, TaskStates.AutoReview, "infra-crash-job")));
        Assert.False(Directory.Exists(Path.Combine(_watchPath, TaskStates.HumanReview, "infra-crash-job")));
        Assert.False(Directory.Exists(Path.Combine(_watchPath, TaskStates.Ready, "infra-crash-job")));

        // Decision journal: exactly one record, an Escalate (chain-ending, so no
        // budget is charged) - and crucially NOT a Reissue.
        var records = ReviewDecisionLog.ReadAll(_workspace, Project);
        var record = Assert.Single(records);
        Assert.Equal(ReviewDecisionKind.Escalate, record.Kind);
        Assert.DoesNotContain(records, r => r.Kind == ReviewDecisionKind.Reissue);
        Assert.Contains(ReviewDecisionOrchestrator.AspectInfraCrashReasonPrefix, record.Reason);
        // No reissue in the chain -> the card's reissue budget is untouched.
        Assert.Equal(0, ReviewDecisionOrchestrator.CountReissuesInCurrentChain(records, "infra-crash-job"));

        // Outcome evidence is a post-processing failure (infra), not a work
        // deficit reissue.
        var outcomes = ReadPostProcessingOutcomes(TaskStates.Escalated, "infra-crash-job");
        Assert.Contains(outcomes, o =>
            o.Outcome == PostProcessingOutcomes.FailedPostProcessing &&
            o.Performer == PostProcessingPerformers.Orchestrator &&
            o.PerformerCliType == null);

        // Timeline carries the environmental + InfraCrash flags.
        var events = ReadTimeline(TaskStates.Escalated, "infra-crash-job");
        var escalate = Assert.Single(
            events.Where(e => e.Kind == TimelineEventKinds.OrchestratorEscalated).ToList());
        Assert.Equal("true", escalate.Details?["environmental"]);
        Assert.Equal("InfraCrash", escalate.Details?["issueKind"]);
    }

    [Fact]
    public async Task TaskDone_AllAspectsPass_EmitsOrchestratorVerdictAcceptedTimelineEvent()
    {
        // ASS-566: the positive terminal of the completion loop must reach
        // the unified per-task ledger (ADR-0049) so the Overview/Timeline
        // surfaces can show "orchestrator accepted" without re-deriving it
        // from the decision journal.
        SeedReviewJobWithDone("accept-timeline");
        var orchestrator = BuildOrchestratorWithAspects(
            aspectStub: _ => "[[ASPECT_VERDICT: status=pass; summary=ok]]\n[[TASK_DONE]]");

        await orchestrator.TickOnceAsync(_workspace, CancellationToken.None);

        // The event lands in the POST-MOVE folder (5-human-review), so it
        // travels with the card.
        var events = ReadTimeline(TaskStates.HumanReview, "accept-timeline");
        var accept = Assert.Single(
            events.Where(e => e.Kind == TimelineEventKinds.OrchestratorVerdictAccepted).ToList());
        Assert.Equal(TimelineActors.Orchestrator, accept.Actor);
        Assert.Equal("accept", accept.Details?["verdict"]);
        // A clean accept never emits a reopen.
        Assert.DoesNotContain(events, e => e.Kind == TimelineEventKinds.QualityLoopReopened);
    }

    [Fact]
    public async Task TaskDone_OneAspectBlocks_EmitsQualityLoopReopenedTimelineEvent_WithGapAndAttempt()
    {
        // ASS-566: a "go again" verdict must be a first-class timeline event
        // carrying the gap (what was missing) and the attempt counter, so the
        // FE can render "Attempt N of M - reopened: <reason>".
        SeedReviewJobWithDone("reopen-timeline");
        var orchestrator = BuildOrchestratorWithAspects(aspectStub: aspect => aspect switch
        {
            "requirement-fit" => "[[ASPECT_VERDICT: status=block; summary=Acceptance criterion 2 missing.; evidence_checked=Task prompt and delivery diff; missing=The implementation required by acceptance criterion 2.]]\n[[TASK_DONE]]",
            _ => "[[ASPECT_VERDICT: status=pass; summary=ok]]\n[[TASK_DONE]]"
        });

        await orchestrator.TickOnceAsync(_workspace, CancellationToken.None);

        // Lands in the POST-MOVE folder (2-ready, where the reissue parks).
        var events = ReadTimeline(TaskStates.Ready, "reopen-timeline");
        var reopen = Assert.Single(
            events.Where(e => e.Kind == TimelineEventKinds.QualityLoopReopened).ToList());
        Assert.Equal(TimelineActors.QualityLoop, reopen.Actor);
        Assert.Equal("multi-aspect-block", reopen.Details?["cause"]);
        // First reopen: the initial run was attempt 1, so the upcoming attempt
        // is 2 of (budget 2 + 1) = 3.
        Assert.Equal("2", reopen.Details?["attempt"]);
        Assert.Equal("3", reopen.Details?["maxAttempts"]);
        // The specific gap is fed forward into the next attempt.
        Assert.Contains("Acceptance criterion 2 missing.", reopen.Details?["gap"]);
        Assert.DoesNotContain(events, e => e.Kind == TimelineEventKinds.OrchestratorVerdictAccepted);
    }

    [Fact]
    public async Task TaskDone_WithRunnerActiveClearedMarker_StillRunsAspects()
    {
        SeedReviewJobWithDone("marker-job", includeRunnerActiveClearedMarker: true);
        var calls = 0;
        var orchestrator = BuildOrchestratorWithAspects(aspectStub: _ =>
        {
            calls++;
            return "[[ASPECT_VERDICT: status=pass; summary=ok]]\n[[TASK_DONE]]";
        });

        await orchestrator.TickOnceAsync(_workspace, CancellationToken.None);

        Assert.Equal(5, calls);
        Assert.False(Directory.Exists(Path.Combine(_watchPath, TaskStates.AutoReview, "marker-job")));
        Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.HumanReview, "marker-job")));
    }

    [Fact]
    public async Task TaskDone_AspectPipelineDisabled_LeavesJobInAutoReview()
    {
        // Kill switch: an empty AspectRunners list disables the multi-aspect
        // pipeline and the orchestrator falls back to the legacy "do nothing
        // for clean DONE" behaviour.
        SeedReviewJobWithDone("pipeline-off");
        var calls = 0;
        var orchestrator = BuildOrchestratorWithAspects(
            aspectStub: _ => { calls++; return "[[ASPECT_VERDICT: status=pass; summary=ok]]\n[[TASK_DONE]]"; },
            aspectRunners: Array.Empty<string>());

        await orchestrator.TickOnceAsync(_workspace, CancellationToken.None);

        Assert.Equal(0, calls);
        Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.AutoReview, "pipeline-off")));
        Assert.False(File.Exists(ReviewDecisionLog.DecisionsFile(_workspace, Project)));
    }

    [Fact]
    public async Task TaskDone_OnceProcessed_DoesNotReprocessOnNextTick()
    {
        // The orchestrator appends an [orchestrator] line to cli-output.log
        // when it acts on the DONE; FindUnresolvedDone must then return null
        // so a second tick does not re-bill the aspect calls.
        SeedReviewJobWithDone("idempotent-job");
        var calls = 0;
        var orchestrator = BuildOrchestratorWithAspects(aspectStub: _ =>
        {
            calls++;
            return "[[ASPECT_VERDICT: status=pass; summary=ok]]\n[[TASK_DONE]]";
        });

        await orchestrator.TickOnceAsync(_workspace, CancellationToken.None);
        var firstCalls = calls;
        Assert.Equal(5, firstCalls);

        await orchestrator.TickOnceAsync(_workspace, CancellationToken.None);
        Assert.Equal(firstCalls, calls);
    }

    [Fact]
    public async Task OperatorRequeue_WithResolvedOldSentinel_ForcesFreshAspectAssessment()
    {
        const string slug = "operator-fresh-assessment";
        SeedResolvedReviewCardPastGrace(slug);
        // This failure text belongs to the consumed pre-requeue run. Without a
        // log freshness boundary the completion gate reissues immediately and
        // no aspect runs, reproducing the overnight ping-pong shape.
        File.AppendAllText(
            Path.Combine(_watchPath, TaskStates.AutoReview, slug, "logs", "cli-output.log"),
            $"[12:00:40.000] [stdout] Build FAILED before operator recovery.{Environment.NewLine}");
        for (var i = 0; i < 2; i++)
        {
            ReviewDecisionLog.Append(_workspace, new ReviewDecisionRecord(
                CreatedAt: DateTime.UtcNow.AddMinutes(-3 + i),
                JobId: slug,
                Project: Project,
                Kind: ReviewDecisionKind.Reissue,
                Reason: "old spent attempt",
                Prompt: string.Empty,
                Response: string.Empty,
                FollowUp: string.Empty)
            {
                AttemptEpoch = 0,
            });
        }
        ReviewDecisionLog.Append(_workspace, new ReviewDecisionRecord(
            CreatedAt: DateTime.UtcNow.AddMinutes(-1),
            JobId: slug,
            Project: Project,
            Kind: ReviewDecisionKind.Escalate,
            Reason: "old escalation",
            Prompt: string.Empty,
            Response: string.Empty,
            FollowUp: string.Empty)
        {
            AttemptEpoch = 0,
        });

        var requeueConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = _workspace,
            })
            .Build();
        var folder = Path.Combine(_watchPath, TaskStates.AutoReview, slug);
        new OperatorReviewRequeueService(
            requeueConfig,
            NullLogger<OperatorReviewRequeueService>.Instance,
            _timeline)
            .Apply(
                folder,
                slug,
                Project,
                TaskStates.Escalated,
                TaskStates.AutoReview,
                "Host recovered; run the complete assessment again.",
                TimelineActors.Human("operator@example.com"));

        SeedLocalReviewDelivery(folder);
        var calls = 0;
        var orchestrator = BuildOrchestratorWithAspects(aspectStub: _ =>
        {
            calls++;
            return "[[ASPECT_VERDICT: status=pass; summary=fresh pass]]\n[[TASK_DONE]]";
        });

        await orchestrator.TickOnceAsync(_workspace, CancellationToken.None);

        Assert.Equal(5, calls);
        var reviewedFolder = Path.Combine(_watchPath, TaskStates.HumanReview, slug);
        Assert.True(Directory.Exists(reviewedFolder));
        Assert.False(Directory.Exists(Path.Combine(_watchPath, TaskStates.AutoReview, slug)));
        Assert.All(
            new[] { "requirement-fit", "code-quality", "documentation-impact", "tests-and-evidence" },
            aspect => Assert.True(File.Exists(Path.Combine(reviewedFolder, $"aspect-{aspect}.md"))));

        var records = ReviewDecisionLog.ReadAll(_workspace, Project)
            .Where(r => r.JobId == slug)
            .ToList();
        Assert.Equal(ReviewDecisionKind.AcceptAsDone, records[^1].Kind);
        Assert.Equal(1, records[^1].AttemptEpoch);
        Assert.Equal(2, ReviewDecisionOrchestrator.CountReissuesInCurrentChain(records, slug));
    }
}
