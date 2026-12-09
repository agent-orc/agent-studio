using System.Text.Json;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.Review;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Contract = AgentStudio.TaskServer.Contracts;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-4801: on 07.12.2026 the review projection of AGT-4744 listed no review
/// attempt while the attempt authority held two settled ones, so
/// <c>studio-op accept</c> refused with evidence-missing. ReviewReport ran in
/// Engine mode, and in that mode nothing wrote the attempt-named
/// <c>remote-review-grade-*.md</c> file the projection reads. The evidence
/// worker now writes that file in Engine mode, and the settlement reconciler
/// backfills it for reports settled before the fix. Neither touches the lane,
/// the timeline or the settlement journal the engine owns.
/// </summary>
public sealed class EngineReviewGradeEvidenceTests : IDisposable
{
    private const string Project = "Fixture";
    private static readonly DateTime ReceivedAt = new(2026, 12, 7, 10, 26, 35, DateTimeKind.Utc);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "engine-grade-evidence-" + Guid.NewGuid().ToString("N"));
    private readonly string _watchPath;

    public EngineReviewGradeEvidenceTests()
    {
        _watchPath = Path.Combine(_root, "project-store");
        foreach (var state in TaskStates.All)
            Directory.CreateDirectory(Path.Combine(_watchPath, state));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public async Task Engine_mode_evidence_worker_writes_the_grade_file_the_projection_reads()
    {
        var stack = Build();
        var card = Seed(stack, "worker");
        var attemptId = Assert.Single(card.ReviewAttemptIds);
        var entry = Journal(stack, card, attemptId);
        var timelineBefore = stack.Timeline.ReadAll(card.FolderPath).Count;

        await stack.Worker.ProcessAsync(new RemoteReviewEvidenceProjectionRequest(
            attemptId, card.TaskKey, stack.Authority.GetReview(attemptId)!, entry.Report,
            RemoteReviewReportEvidence.EvidenceFileName(attemptId), entry.ReportSha256,
            ReceivedAt, ReceivedAt), CancellationToken.None);

        Assert.True(File.Exists(Path.Combine(card.FolderPath, RemoteReviewReportEvidence.EvidenceFileName(attemptId))));
        var projection = stack.Projections.Read(Task(stack, card));
        Assert.Equal(attemptId, Assert.Single(projection.Attempts).AttemptId);
        Assert.Equal("Pass", projection.LatestOutcome);
        // The engine owns the shared projection: no timeline rows, journal still open.
        Assert.Equal(timelineBefore, stack.Timeline.ReadAll(card.FolderPath).Count);
        Assert.False(RemoteReviewSettlementJournal.Read(card.FolderPath, attemptId).Entry!.EvidenceComplete);
    }

    [Theory]
    [InlineData("ReviewInfra", "PlanCommitUnavailable", "Review plan commit a1 is unavailable.")]
    [InlineData(Contract.ReviewOutcomeKinds.DeliveryPredatesReviewPlan, null,
        "Review plan needs scripts/lint-repository.mjs, which this delivery predates; merge round sent.")]
    public async Task Early_worker_reason_survives_required_test_settlement_and_projection(
        string outcome, string? classification, string message)
    {
        var stack = Build();
        var card = Seed(stack, "early-worker");
        var attemptId = Assert.Single(card.ReviewAttemptIds);
        const string filter = "FullyQualifiedName~Example.RequiredTests.";
        var required = new Contract.ReviewCommandDto("verify-required", "build-tests", "sh",
            ["-lc", $"dotnet test --filter \"{filter}\""], RequiredTests: new(filter, ["Example.RequiredTests"]));
        var plan = new Contract.ReviewPlanDto([required], [required.Aspect], IntegrationRef: "develop");
        var entry = Journal(stack, card, attemptId, normalize: report =>
            ReviewMeasurementPolicy.NormalizeReport(report with
            {
                Outcome = outcome, FailureClassification = classification, Summary = message,
            }, plan));
        var persisted = RemoteReviewSettlementJournal.Read(card.FolderPath, attemptId).Entry!;

        await stack.Worker.ProcessAsync(new RemoteReviewEvidenceProjectionRequest(
            attemptId, card.TaskKey, stack.Authority.GetReview(attemptId)!, persisted.Report,
            RemoteReviewReportEvidence.EvidenceFileName(attemptId), entry.ReportSha256,
            ReceivedAt, ReceivedAt), CancellationToken.None);

        Assert.Equal(outcome, persisted.Report.Outcome);
        Assert.Equal(classification, persisted.Report.FailureClassification);
        Assert.StartsWith(message, persisted.Report.Summary, StringComparison.Ordinal);
        if (outcome == "ReviewInfra")
            Assert.Equal(Contract.ReviewRequiredTestPolicy.Incomplete, Assert.Single(persisted.Report.Verdicts).Classification);
        else
            Assert.Empty(persisted.Report.Verdicts);

        var attempt = Assert.Single(stack.Projections.Read(Task(stack, card)).Attempts);
        var projection = JsonSerializer.SerializeToElement(attempt, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.StartsWith(message, projection.GetProperty("summary").GetString(), StringComparison.Ordinal);
        Assert.Equal(classification, projection.GetProperty("failureClassification").GetString());
    }

    [Fact]
    public async Task Engine_mode_reconciler_backfills_every_accepted_attempt_once()
    {
        var stack = Build();
        var card = Seed(stack, "backfill", reviews: 2);
        foreach (var attemptId in card.ReviewAttemptIds) Journal(stack, card, attemptId);
        Assert.Empty(stack.Projections.Read(Task(stack, card)).Attempts);

        Assert.Equal(2, await stack.Reconciler.WriteMissingGradeEvidenceAsync());
        await stack.Reconciler.RunOnceAsync();

        var projection = stack.Projections.Read(Task(stack, card));
        Assert.Equal(card.ReviewAttemptIds.Reverse(), projection.Attempts.Select(attempt => attempt.AttemptId));
        Assert.Equal(2, projection.Rounds);
        Assert.Null(RemoteDeliverySettlementStore.Read(card.FolderPath));
        Assert.Empty(stack.Timeline.ReadAll(card.FolderPath));
        Assert.Equal(TaskStates.HumanReview, Task(stack, card).State);
        Assert.Equal(0, await stack.Reconciler.WriteMissingGradeEvidenceAsync());
    }

    [Fact]
    public async Task Reconciler_reads_rollout_state_once_per_pass_over_many_cards()
    {
        var store = new OrchestrationRolloutStore(new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["TaskRepository"] = _root }).Build());
        store.Switch("ReviewReport", "force-engine", "test", "Exercise Engine backfill");
        var probe = new RolloutPathProbe(_root);
        using var configuration = new ConfigurationRoot([probe]);
        var stack = Build(configuration);
        var cards = Enumerable.Range(1, 8).Select(index => Seed(stack, $"rollout-{index}")).ToArray();
        foreach (var card in cards) Journal(stack, card, Assert.Single(card.ReviewAttemptIds));

        await stack.Reconciler.RunOnceAsync();
        // The store checks TaskRepository and then uses it to form the file path.
        Assert.Equal(2, probe.RepositoryLookups);
        Assert.All(cards, card => Assert.Single(stack.Projections.Read(Task(stack, card)).Attempts));

        Assert.Equal(0, await stack.Reconciler.WriteMissingGradeEvidenceAsync());
        Assert.Equal(4, probe.RepositoryLookups);

        store.Switch("ReviewReport", "rollback", "test", "Exercise Monolith reconciliation");
        var reconciled = 0;
        stack.Reconciler.BeforeReconcile = () => reconciled++;
        await stack.Reconciler.RunOnceAsync();
        await stack.Reconciler.ResumePass;
        Assert.Equal(cards.Length, reconciled);
        Assert.Equal(6, probe.RepositoryLookups);
    }

    [Fact]
    public async Task Engine_mode_backfill_checks_a_new_generation_after_its_report_is_accepted()
    {
        var stack = Build();
        var card = Seed(stack, "next-generation");
        var initial = stack.Authority.GetReview(Assert.Single(card.ReviewAttemptIds))!;
        Journal(stack, card, initial.AttemptId);
        Assert.Equal(1, await stack.Reconciler.WriteMissingGradeEvidenceAsync());

        var next = stack.Authority.CreateReviewAttempt(new CreateReviewAttemptRequest(
            card.TaskKey, initial.Subject.RepositoryId, card.DeliverySha, initial.SourceRunAttemptId,
            "req", "policy", [], "create-next-review")).ReviewAttempt!;
        Assert.Equal(0, await stack.Reconciler.WriteMissingGradeEvidenceAsync());

        var claimed = stack.Authority.ClaimReview(
            next.AttemptId, "reviewer", "review-host", 60, "claim-next-review").ReviewAttempt!;
        Journal(stack, card, next.AttemptId);
        Assert.True(stack.Authority.SettleReview(new SettleReviewAttemptRequest(
            new AttemptWriteReference(claimed.AttemptId, claimed.LastFence, claimed.AuthorityEpoch,
                "review-settle-" + claimed.AttemptId),
            card.DeliverySha, ReviewTerminalOutcome.Pass, Reason: "All aspects passed.")).Accepted);

        Assert.Equal(1, await stack.Reconciler.WriteMissingGradeEvidenceAsync());
        Assert.Equal(2, stack.Projections.Read(Task(stack, card)).Attempts.Count);
    }

    [Fact]
    public async Task Engine_mode_backfill_skips_a_journal_the_authority_never_accepted()
    {
        var stack = Build();
        var card = Seed(stack, "unaccepted");
        var attemptId = Assert.Single(card.ReviewAttemptIds);
        RemoteReviewSettlementJournal.Write(card.FolderPath,
            Journal(stack, card, attemptId) with { IdempotencyKey = "never-accepted" });

        Assert.Equal(0, await stack.Reconciler.WriteMissingGradeEvidenceAsync());
        Assert.False(File.Exists(Path.Combine(card.FolderPath, RemoteReviewReportEvidence.EvidenceFileName(attemptId))));
    }

    /// <summary>
    /// AGT-4808: after Deploy 73 <c>studio-op accept AGT-4780</c> refused with
    /// "Build and tests failed" although every command of the passed review
    /// passed. One guard step matched no tests in its project and the runner
    /// recorded it <c>not-applicable</c> / <c>EmptyTestSelection</c>; the
    /// grade reader counted every non-pass build-tests row as failed. The
    /// settlement's <c>evidenceComplete: false</c> is the Engine-mode grade-only
    /// path and is not what the accept path reads.
    /// </summary>
    [Theory]
    [InlineData("pass", "passed")]
    [InlineData("block", "failed")]
    public async Task Engine_mode_review_with_an_empty_test_selection_step_projects_its_other_build_tests(
        string verify3Status, string expected)
    {
        var stack = Build();
        var card = Seed(stack, "empty-selection-" + verify3Status);
        var attemptId = Assert.Single(card.ReviewAttemptIds);
        var entry = Journal(stack, card, attemptId, Agt4780Verdicts(verify3Status));

        await stack.Worker.ProcessAsync(new RemoteReviewEvidenceProjectionRequest(
            attemptId, card.TaskKey, stack.Authority.GetReview(attemptId)!, entry.Report,
            RemoteReviewReportEvidence.EvidenceFileName(attemptId), entry.ReportSha256,
            ReceivedAt, ReceivedAt), CancellationToken.None);

        var attempt = Assert.Single(stack.Projections.Read(Task(stack, card)).Attempts);
        Assert.Equal(expected, attempt.BuildTestsResult);
        Assert.Contains("verify-7 selected no tests", attempt.BuildTestsReason);
        if (expected == "failed")
        {
            Assert.Contains("verify-3 failed", attempt.BuildTestsReason);
            Assert.DoesNotContain("verify-7 failed", attempt.BuildTestsReason);
        }
        Assert.False(RemoteReviewSettlementJournal.Read(card.FolderPath, attemptId).Entry!.EvidenceComplete);
    }

    [Fact]
    public async Task Engine_mode_review_whose_only_build_tests_step_selected_no_tests_is_not_proven()
    {
        var stack = Build();
        var card = Seed(stack, "only-empty-selection");
        var attemptId = Assert.Single(card.ReviewAttemptIds);
        var entry = Journal(stack, card, attemptId, Agt4780Verdicts("pass")
            .Where(verdict => verdict.Aspect != "build-tests" || verdict.Status == "not-applicable").ToList());

        await stack.Worker.ProcessAsync(new RemoteReviewEvidenceProjectionRequest(
            attemptId, card.TaskKey, stack.Authority.GetReview(attemptId)!, entry.Report,
            RemoteReviewReportEvidence.EvidenceFileName(attemptId), entry.ReportSha256,
            ReceivedAt, ReceivedAt), CancellationToken.None);

        var attempt = Assert.Single(stack.Projections.Read(Task(stack, card)).Attempts);
        Assert.Equal("not-proven", attempt.BuildTestsResult);
        Assert.Equal("No build-tests verdict ran tests: verify-7 selected no tests.", attempt.BuildTestsReason);
    }

    /// <summary>The verdicts of review_ce23beea756a41f4b1603502ff372484 (AGT-4780).</summary>
    private static IReadOnlyList<Contract.ReviewVerdictDto> Agt4780Verdicts(string verify3Status)
    {
        var verdicts = new List<Contract.ReviewVerdictDto>
        {
            new("tools-contract", "pass", "CommandPassed", "The tools contract holds.", "command:tools-contract"),
        };
        foreach (var step in new[] { 1, 2, 3, 4, 6, 7, 8, 9, 10, 11 })
        {
            verdicts.Add(step switch
            {
                3 when verify3Status != "pass" => new("build-tests", verify3Status, "CommandFailed",
                    "Command exited with code 1.", "command:verify-3"),
                7 => new("build-tests", "not-applicable", "EmptyTestSelection",
                    "No tests matched the filter `(Category!=MachineBound)&(FullyQualifiedName~.Architecture.|Category=Guard)`.",
                    "command:verify-7", "none"),
                _ => new("build-tests", "pass", "CommandPassed", "Command exited with code 0.", $"command:verify-{step}"),
            });
        }
        verdicts.Add(new("build-tests", "pass", "CommandPassed", "Command exited with code 0.",
            "command:verify-required-7be870d99f20f0949bd02007"));
        verdicts.Add(new("code-quality", "concerns", "QualityAdvisory", "Naming could be clearer."));
        verdicts.Add(new("requirement-fit", "pass", "Pass", "The card is met."));
        return verdicts;
    }

    private static TaskInfo Task(Stack stack, SeededCard card)
    {
        stack.Scanner.InvalidateCache();
        return stack.Scanner.ScanAllJobsWithArchive().Single(task => task.Key == card.TaskKey);
    }

    private static RemoteReviewSettlementEntry Journal(Stack stack, SeededCard card, string attemptId,
        IReadOnlyList<Contract.ReviewVerdictDto>? verdicts = null,
        Func<Contract.ReviewReportRequest, Contract.ReviewReportRequest>? normalize = null)
    {
        var review = stack.Authority.GetReview(attemptId)!;
        var report = new Contract.ReviewReportRequest(
            "reviewer", "instance", "lease", review.LastFence, "review-settle-" + attemptId,
            "Pass", null, "All aspects passed.",
            new Contract.ReviewWorkspaceProofDto(review.Subject.RepositoryId, card.DeliverySha,
                card.DeliverySha, new string('a', 40), false, false, "workspace", "namespace"),
            new Contract.ReviewEnvironmentDto("review-host", "reviewer", "instance", "linux", "x64",
                "10.0", new Dictionary<string, string>(), new Dictionary<string, string>()),
            [], [], verdicts ?? [], review.AuthorityEpoch);
        report = normalize?.Invoke(report) ?? report;
        var entry = new RemoteReviewSettlementEntry
        {
            AttemptId = attemptId,
            TaskKey = card.TaskKey,
            IdempotencyKey = report.IdempotencyKey,
            ReportSha256 = RemoteReviewSettlementJournal.Hash(report),
            Report = report,
            ReceivedAtUtc = ReceivedAt,
        };
        RemoteReviewSettlementJournal.Write(card.FolderPath, entry);
        return entry;
    }

    /// <summary>A Human Review card whose canonical review attempts all settled Pass.</summary>
    private SeededCard Seed(Stack stack, string id, int reviews = 1)
    {
        var taskKey = "AGT-" + id;
        var deliverySha = new string('b', 40);
        var folder = Path.Combine(_watchPath, TaskStates.HumanReview, id);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "task.json"), JsonSerializer.Serialize(new
        {
            id,
            key = taskKey,
            title = id,
            state = TaskStates.HumanReview,
            mode = TaskModes.Coding,
            projectName = Project,
            ownerClientId = DefaultClientIdentity.Id,
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        File.WriteAllText(Path.Combine(folder, "prompt.md"), $"Implement {id}.\n");

        var run = stack.Authority.AcquireRun(
            taskKey, "repo_" + id, null, "runner-a", "coding-host", 60, "run-" + id).RunAttempt!;
        Assert.True(stack.Authority.SettleRun(new SettleRunAttemptRequest
        {
            Write = new AttemptWriteReference(run.AttemptId, run.LastFence, run.AuthorityEpoch, "run-complete-" + id),
            Outcome = "done",
            ResultSha = deliverySha,
        }).Accepted);
        var attempts = new List<string>();
        for (var round = 0; round < reviews; round++)
        {
            var review = stack.Authority.CreateReviewAttempt(new CreateReviewAttemptRequest(
                taskKey, "repo_" + id, deliverySha, run.AttemptId, "req", "policy", [],
                $"review-create-{id}-{round}")).ReviewAttempt!;
            var claimed = stack.Authority.ClaimReview(
                review.AttemptId, "reviewer", "review-host", 60, $"review-claim-{id}-{round}").ReviewAttempt!;
            Assert.True(stack.Authority.SettleReview(new SettleReviewAttemptRequest(
                new AttemptWriteReference(claimed.AttemptId, claimed.LastFence, claimed.AuthorityEpoch,
                    "review-settle-" + claimed.AttemptId),
                deliverySha, ReviewTerminalOutcome.Pass, Reason: "All aspects passed.")).Accepted);
            attempts.Add(review.AttemptId);
        }
        return new SeededCard(taskKey, folder, deliverySha, attempts);
    }

    private Stack Build(IConfiguration? reconcilerConfiguration = null)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["WatchPaths:0:Name"] = Project,
            ["WatchPaths:0:Path"] = _watchPath,
            ["TaskRepository"] = _root,
            ["Orchestration:Transitions:ReviewReport"] = "Engine",
        }).Build();
        var scanner = new TaskScannerService(configuration, NullLogger<TaskScannerService>.Instance,
            new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, configuration));
        var settings = new ProjectSettingsService(NullLogger<ProjectSettingsService>.Instance, configuration);
        var git = new GitService(NullLogger<GitService>.Instance, scanner, configuration);
        var pipeline = new PipelineExecutionLog(TokenTestServices.Pricing(), NullLogger<PipelineExecutionLog>.Instance);
        var timeline = new TimelineLog(NullLogger<TimelineLog>.Instance);
        var authority = new AttemptAuthorityService(configuration, NullLogger<AttemptAuthorityService>.Instance);
        var integration = new TaskIntegrationStatusService(
            git, settings, pipeline, NullLogger<TaskIntegrationStatusService>.Instance);
        var states = new TaskStateMachine(scanner, NullLogger<TaskStateMachine>.Instance, timeline: timeline);
        var mutations = new TaskMutationService(scanner,
            new ClientIdentityStore(configuration, NullLogger<ClientIdentityStore>.Instance),
            new ProjectRegistry(configuration, NullLogger<ProjectRegistry>.Instance),
            new TaskChangeNotifier(NullLogger<TaskChangeNotifier>.Instance),
            NullLogger<TaskMutationService>.Instance);
        var transitions = new TaskTransitionService(scanner, states, mutations, git, settings,
            NullLogger<TaskTransitionService>.Instance, integrationStatus: integration, timeline: timeline,
            pipelineLog: pipeline, attemptAuthority: authority);
        // Engine mode never reaches the delivery resume; the reconciler only needs an instance.
        var resume = new AutoReviewDeliveryResumeService(scanner, authority, integration, settings,
            new RemoteDeliveryIntegrationCoordinator(
                _ => throw new InvalidOperationException("Engine mode must not integrate."),
                NullLogger<RemoteDeliveryIntegrationCoordinator>.Instance, configuration: configuration),
            transitions,
            new HumanReviewEscalation(states, transitions, _root, NullLogger<HumanReviewEscalation>.Instance, scanner),
            NullLogger<AutoReviewDeliveryResumeService>.Instance, configuration: configuration);
        var projector = new RemotePipelineReviewEvidenceProjector(TokenTestServices.Pricing(), pipeline, timeline,
            new FileGenerationIndex(NullLogger<FileGenerationIndex>.Instance), settings);
        var worker = new RemoteReviewEvidenceProjectionWorker(new RemoteReviewEvidenceProjectionQueue(), scanner,
            authority, projector, NullLogger<RemoteReviewEvidenceProjectionWorker>.Instance,
            configuration: configuration);
        var reconciler = new RemoteReviewSettlementReconciler(scanner, authority,
            new RemoteReviewEvidenceProjectionQueue(), resume, NullLogger<RemoteReviewSettlementReconciler>.Instance,
            mutations, transitions, timeline, reconcilerConfiguration ?? configuration);
        return new Stack(scanner, authority, timeline, worker, reconciler,
            new ReviewProjectionService(timeline, settings));
    }

    private sealed class RolloutPathProbe(string root) : ConfigurationProvider
    {
        public int RepositoryLookups { get; private set; }

        public override bool TryGet(string key, out string? value)
        {
            if (key != "TaskRepository") return base.TryGet(key, out value);
            RepositoryLookups++;
            value = root;
            return true;
        }
    }

    private sealed record Stack(
        TaskScannerService Scanner,
        AttemptAuthorityService Authority,
        TimelineLog Timeline,
        RemoteReviewEvidenceProjectionWorker Worker,
        RemoteReviewSettlementReconciler Reconciler,
        ReviewProjectionService Projections);

    private sealed record SeededCard(string TaskKey, string FolderPath, string DeliverySha, IReadOnlyList<string> ReviewAttemptIds);
}
