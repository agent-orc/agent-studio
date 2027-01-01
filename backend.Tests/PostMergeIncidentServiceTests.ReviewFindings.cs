using AgentStudio.OrchestrationDecisions;
using AgentStudio.Pipeline;
using AgentStudio.Integration;
using AgentStudio.Registry;
using AgentStudio.Review;
using AgentStudio.Runner;
using AgentStudio.Tasks;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5621: a settled review that finds develop red opens the repair without a post-merge run.</summary>
public sealed partial class PostMergeIncidentServiceTests
{
    private const string RedGuardTest = "Demo.Tests.Guard";
    private const string ReasonsTest = "Demo.Tests.Reasons";

    [Fact]
    public async Task A_settled_review_with_two_red_develop_tests_opens_one_repair_card()
    {
        var demo = ReviewSetup();
        var review = await SettleReview(demo, "first", ReviewTerminalOutcome.IntegrationBranchDefect);

        var card = Assert.Single(Repairs(demo));
        Assert.Equal(TaskStates.Ready, card.State);
        Assert.Equal(card.Id, demo.Scanner.ScanAllJobs().Where(item => item.State == TaskStates.Ready).MinBy(item => item.Order)!.Id);
        Assert.Equal((CliTypes.Codex, ModelIds.Gpt62Sol, "medium"), (card.CliType, card.Model, card.ThinkingLevel));
        CardBriefAssert.HasSummaryAndSections(card);
        var brief = Brief(card);
        Assert.All(new[] { review, "dotnet test", demo.Compared, RedGuardTest, ReasonsTest }, value => Assert.Contains(value, brief));
        Assert.StartsWith("1. Repeat the named tests on the current tip of develop.",
            brief.Split("## Do")[1].TrimStart(), StringComparison.Ordinal);
        var incident = Assert.Single(Incidents(demo));
        Assert.Equal((card.Id, review), (incident.RepairCardId, incident.SourceReviewAttemptId));
        Assert.Equal([RedGuardTest, ReasonsTest], incident.FailingTests);
        // Only a post-merge run may stop develop or quarantine a test.
        Assert.Null(demo.Store.Read(demo.Project.Id).LineStop);
        Assert.Equal("green", demo.Store.Read(demo.Project.Id).DevelopState);
        Assert.Empty(demo.Service.ActiveQuarantines(demo.Project));
    }

    [Fact]
    public async Task The_same_review_and_a_second_review_with_the_same_tests_keep_one_repair_card()
    {
        var demo = ReviewSetup();
        var first = await SettleReview(demo, "first", ReviewTerminalOutcome.IntegrationBranchDefect);
        var brief = Brief(Assert.Single(Repairs(demo)));
        await SettleReview(demo, "first", ReviewTerminalOutcome.IntegrationBranchDefect, replay: first);
        Assert.Equal(brief, Brief(Assert.Single(Repairs(demo))));

        var second = await SettleReview(demo, "second", ReviewTerminalOutcome.IntegrationBranchDefect);
        await SettleReview(demo, "second", ReviewTerminalOutcome.IntegrationBranchDefect, replay: second);

        var card = Assert.Single(Repairs(demo));
        Assert.Equal(2, Brief(card).Split("Review: " + second).Length);
        var incident = Assert.Single(Incidents(demo));
        Assert.Equal([first, second], incident.ReviewEvidence.Select(item => item.ReviewAttemptId));
    }

    [Theory]
    [InlineData(ReviewTerminalOutcome.Pass)]
    [InlineData(ReviewTerminalOutcome.ProductFailure)]
    public async Task A_review_with_another_outcome_opens_no_repair_card(ReviewTerminalOutcome outcome)
    {
        var demo = ReviewSetup();
        await SettleReview(demo, "other", outcome);
        Assert.Empty(Repairs(demo));
        Assert.Empty(Incidents(demo));
    }

    [Fact]
    public async Task A_failed_handoff_keeps_the_evidence_and_stays_open_for_the_retry()
    {
        var demo = ReviewSetup();
        demo.History.Offline = true;
        var review = await SettleReview(demo, "offline", ReviewTerminalOutcome.IntegrationBranchDefect);
        var folder = demo.Scanner.ScanAllJobs().Single(card => card.Title == "offline").FolderPath;
        Assert.True(File.Exists(Path.Combine(folder, RemoteReviewReportEvidence.EvidenceFileName(review))));
        var waiting = RemoteReviewSettlementJournal.Read(folder, review).Entry!;
        Assert.Equal((false, 1, null), (waiting.EvidenceComplete, waiting.EvidenceFailures, waiting.RepairReason));
        Assert.Empty(Repairs(demo));

        demo.History.Offline = false;
        await SettleReview(demo, "offline", ReviewTerminalOutcome.IntegrationBranchDefect, replay: review);
        Assert.Single(Repairs(demo));
        Assert.True(RemoteReviewSettlementJournal.Read(folder, review).Entry!.EvidenceComplete);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_failed_handoff_of_a_superseded_review_stays_open_for_the_retry(bool duringProjection)
    {
        var demo = ReviewSetup();
        demo.History.Offline = true;
        if (duringProjection) demo.Worker.BeforeFencedProjection = () => Supersede(demo, "replaced");
        var review = await SettleReview(demo, "replaced", ReviewTerminalOutcome.IntegrationBranchDefect);
        demo.Worker.BeforeFencedProjection = null;
        var folder = demo.Scanner.ScanAllJobs().Single(card => card.Title == "replaced").FolderPath;
        var failures = 1;
        if (!duringProjection)
        {
            Supersede(demo, "replaced");
            await SettleReview(demo, "replaced", ReviewTerminalOutcome.IntegrationBranchDefect, replay: review);
            failures = 2;
        }
        var waiting = RemoteReviewSettlementJournal.Read(folder, review).Entry!;
        Assert.Equal((failures, null), (waiting.EvidenceFailures, waiting.RepairReason));
        Assert.Empty(Repairs(demo));

        demo.History.Offline = false;
        await SettleReview(demo, "replaced", ReviewTerminalOutcome.IntegrationBranchDefect, replay: review);
        Assert.Single(Repairs(demo));
    }

    [Fact]
    public async Task An_exhausted_handoff_names_its_own_reason()
    {
        var demo = ReviewSetup();
        demo.History.Offline = true;
        var review = await SettleReview(demo, "offline", ReviewTerminalOutcome.IntegrationBranchDefect);
        for (var retry = 0; retry < RemoteReviewEvidenceProjectionWorker.MaxRetries; retry++)
            await SettleReview(demo, "offline", ReviewTerminalOutcome.IntegrationBranchDefect, replay: review);

        var folder = demo.Scanner.ScanAllJobs().Single(card => card.Title == "offline").FolderPath;
        Assert.Equal("review-red-branch-report-exhausted", RemoteReviewSettlementJournal.Read(folder, review).Entry!.RepairReason);
        Assert.True(File.Exists(Path.Combine(folder, RemoteReviewReportEvidence.EvidenceFileName(review))));
    }

    [Fact]
    public void Evidence_goes_to_the_open_incident_of_a_post_merge_run()
    {
        var demo = ReviewSetup();
        Record(demo.Store, demo.Service, demo.Project, TypedRed(test: RedGuardTest));
        var card = Assert.Single(Repairs(demo));

        Report(demo, "review-1", [RedGuardTest]);

        Assert.Equal(card.Id, Assert.Single(Repairs(demo)).Id);
        Assert.Contains("Review: review-1", Brief(card));
        Assert.Equal("review-1", Assert.Single(Assert.Single(Incidents(demo)).ReviewEvidence).ReviewAttemptId);
    }

    [Fact]
    public void Evidence_goes_to_an_open_repair_card_without_an_incident_and_links_it()
    {
        var demo = ReviewSetup();
        Report(demo, "review-1", [RedGuardTest, ReasonsTest]);
        var card = Assert.Single(Repairs(demo));
        // The server stopped after it created the card and before it recorded the incident.
        demo.Store.UpdateIncidents(demo.Project.Id, _ => []);
        var brief = Brief(card);

        Report(demo, "review-1", [RedGuardTest, ReasonsTest]);

        Assert.Equal(card.Id, Assert.Single(Repairs(demo)).Id);
        Assert.Equal(brief, Brief(card));
        Assert.Equal(card.Id, Assert.Single(Incidents(demo)).RepairCardId);
        Report(demo, "review-2", [ReasonsTest]);
        Assert.Contains("Review: review-2", Brief(card));
    }

    [Fact]
    public void A_quarantined_test_opens_no_card()
    {
        var demo = ReviewSetup();
        var now = demo.Clock.GetUtcNow();
        Quarantines(demo.Store).Start(demo.Project.Id, new("q", RedGuardTest, "AGT-1", DateOnly.MaxValue, null, "flaky",
            "report-only", "owner", now, now.AddDays(7), "fp", [], []), []);
        Report(demo, "review-1", [RedGuardTest]);
        Assert.Empty(Repairs(demo));

        Report(demo, "review-2", [RedGuardTest, ReasonsTest]);
        Assert.Equal([ReasonsTest], Assert.Single(Incidents(demo)).FailingTests);
        Assert.DoesNotContain(RedGuardTest, Brief(Assert.Single(Repairs(demo))));
    }

    [Fact]
    public void A_compared_commit_outside_the_integration_branch_opens_no_card()
    {
        var demo = ReviewSetup();
        Report(demo, "review-1", [RedGuardTest], new string('d', 40));
        Assert.Empty(Repairs(demo));
        Assert.Empty(Incidents(demo));
    }

    [Theory]
    [InlineData(true, "backend-routine", false)]
    [InlineData(false, "backend-routine", true)]
    [InlineData(true, "other-suite", true)]
    public void A_later_run_that_passed_the_test_opens_no_card(bool containsCompared, string suite, bool opens)
    {
        var demo = ReviewSetup();
        var later = demo.History.Commit();
        var run = Green("later", demo.Clock.GetUtcNow(), suite) with { TipSha = containsCompared ? later : demo.Before };
        // The run of another suite never measured the review's command.
        if (suite == "other-suite")
            run = run with { Commands = ["npm test"], Verdicts = [new("npm test", 0, false)],
                SuiteSelection = new([suite], ["backend-routine"], [])
                { SuiteCommands = new Dictionary<string, string> { [suite] = "npm test", ["backend-routine"] = "dotnet test" } } };
        Record(demo.Store, demo.Service, demo.Project, run);
        Report(demo, "review-1", [RedGuardTest]);
        Assert.Equal(opens ? 1 : 0, Repairs(demo).Length);
    }

    [Fact]
    public void A_newer_red_run_outweighs_an_older_pass()
    {
        var demo = ReviewSetup();
        var later = demo.History.Commit();
        Record(demo.Store, demo.Service, demo.Project, Green("pass", Now) with { TipSha = later });
        demo.Clock.Advance(TimeSpan.FromMinutes(1));
        var red = Red() with { Id = "newer-red", TipSha = later, StartedAtUtc = Now.AddMinutes(1), FinishedAtUtc = Now.AddMinutes(1),
            Failure = Red().Failure! with { FailingTests = [RedGuardTest] }, SuiteSelection = Green("pass", Now).SuiteSelection };
        // The receipt is stored and its own repair is not applied yet.
        Assert.NotNull(demo.Store.Record(demo.Project.Id, red with { Status = "running", Verdicts = [], FinishedAtUtc = null }));
        Assert.NotNull(demo.Store.Record(demo.Project.Id, red));
        Report(demo, "review-1", [RedGuardTest]);
        Assert.Single(Repairs(demo));
    }

    [Theory]
    [InlineData(TaskStates.Completed)]
    [InlineData(TaskStates.Archive)]
    public void The_settled_repair_card_closes_its_incident(string lane)
    {
        var demo = ReviewSetup();
        Report(demo, "review-1", [RedGuardTest]);
        var card = Assert.Single(Repairs(demo));
        demo.Service.CloseCompletedReviewIncidents(demo.Project);
        Assert.Null(Assert.Single(Incidents(demo)).ResolvedAtUtc);

        Settle(demo, card.Id, lane);
        demo.Clock.Advance(TimeSpan.FromMinutes(5));
        demo.Service.CloseCompletedReviewIncidents(demo.Project);
        Assert.Equal(demo.Clock.GetUtcNow(), Assert.Single(Incidents(demo)).ResolvedAtUtc);

        // A replay of the settled review never opens a second card; a new red measurement does.
        Report(demo, "review-1", [RedGuardTest]);
        Assert.Single(Repairs(demo));
        Report(demo, "review-2", [RedGuardTest]);
        Assert.Equal(2, Repairs(demo).Length);
    }

    [Fact]
    public void A_review_that_compared_before_the_published_repair_opens_no_second_card()
    {
        var demo = ReviewSetup();
        Report(demo, "review-1", [RedGuardTest]);
        var card = Assert.Single(Repairs(demo));
        var repair = demo.History.Commit();
        Settle(demo, card.Id, TaskStates.Completed);
        IntegrationVerificationStore.Write(demo.Scanner.FindJob(card.Id, demo.Project.StorageLocation)!.FolderPath,
            new IntegrationVerificationRecord { Sha = repair });

        Report(demo, "review-2", [RedGuardTest]);
        Assert.Single(Repairs(demo));
        Report(demo, "review-3", [RedGuardTest], repair);
        Assert.Equal(2, Repairs(demo).Length);
    }

    [Fact]
    public void A_green_run_closes_the_incident_only_after_the_compared_commit()
    {
        var demo = ReviewSetup();
        Report(demo, "review-1", [RedGuardTest]);
        var card = Assert.Single(Repairs(demo));
        demo.Clock.Advance(TimeSpan.FromMinutes(1));
        Record(demo.Store, demo.Service, demo.Project, Green("old", demo.Clock.GetUtcNow()) with { TipSha = demo.Before });
        Assert.Null(Assert.Single(Incidents(demo)).ResolvedAtUtc);
        Assert.Equal(TaskStates.Ready, demo.Scanner.FindJob(card.Id, demo.Project.StorageLocation)!.State);

        demo.Clock.Advance(TimeSpan.FromMinutes(1));
        Record(demo.Store, demo.Service, demo.Project, Green("new", demo.Clock.GetUtcNow()) with { TipSha = demo.Compared });
        Assert.NotNull(Assert.Single(Incidents(demo)).ResolvedAtUtc);
        Assert.Equal(TaskStates.Archive, demo.Scanner.FindJob(card.Id, demo.Project.StorageLocation)!.State);
    }

    [Fact]
    public void A_later_post_merge_red_shares_the_repair_and_decides_about_the_stop()
    {
        var demo = ReviewSetup();
        Report(demo, "review-1", [RedGuardTest + "(value: 1)"]);
        var card = Assert.Single(Repairs(demo));
        var red = TypedRed(category: "base", test: RedGuardTest) with { TipSha = demo.Compared,
            Failure = Red().Failure! with { FailingTests = [RedGuardTest] } };
        red = red with { TestVerdicts = [red.TestVerdicts![0] with { Attempts =
            [new("initial", "fail", null, demo.Compared), new("repeat", "fail", 10, demo.Compared)] }] };
        Record(demo.Store, demo.Service, demo.Project, red);

        Assert.Equal(card.Id, Assert.Single(Repairs(demo)).Id);
        Assert.NotNull(demo.Store.Read(demo.Project.Id).LineStop);
        demo.Clock.Advance(TimeSpan.FromHours(2));
        demo.Service.AskOwnerWhenOverdue(demo.Project);
        Assert.Empty(Incidents(demo).Single(item => item.SourceReviewAttemptId is not null).OwnerQuestions);
    }

    [Fact]
    public void The_finding_names_only_the_tests_that_failed_on_the_compared_commit()
    {
        var report = ReviewReport("IntegrationBranchDefect", Tip, Tip, "key", 1, 1);
        report = report with
        {
            Commands = [report.Commands[0] with { PreExistingFailures = [ReasonsTest] }],
            Verdicts = [report.Verdicts[0] with { Summary = $"pre-existing failures: {ReasonsTest}; failed-tests={RedGuardTest}, {ReasonsTest}" }],
        };
        Assert.Equal([ReasonsTest], Assert.Single(IntegrationBranchRedFinding.FromReport(report)).FailingTests);
    }

    private sealed record ReviewDemo(ProjectRecord Project, FakeTimeProvider Clock, TaskScannerService Scanner,
        TaskMutationService Mutations, TaskStateMachine States, PostMergeRunStore Store, PostMergeIncidentService Service,
        AttemptAuthorityService Authority, RemoteReviewEvidenceProjectionWorker Worker, LinearHistory History,
        string Before, string Compared);

    /// <summary>A develop branch in memory; <c>IntegrationBranchHistoryTests</c> covers the Git reads.</summary>
    private sealed class LinearHistory : IIntegrationBranchHistory
    {
        private readonly List<string> _commits = [];
        public bool Offline { get; set; }

        public string Commit()
        {
            _commits.Add((_commits.Count + 1).ToString("x40"));
            return _commits[^1];
        }

        public string Branch(ProjectRecord project) => "develop";
        public bool IsPublished(ProjectRecord project, string commit, CancellationToken ct)
            => Offline ? throw new IOException("The remote is unreachable.") : _commits.Contains(commit);
        public bool? Contains(ProjectRecord project, string tip, string commit)
            => _commits.Contains(tip) && _commits.Contains(commit) ? _commits.IndexOf(tip) >= _commits.IndexOf(commit) : null;
    }

    private ReviewDemo ReviewSetup()
    {
        var (project, clock, scanner, mutations, states, store, _) = Setup();
        var history = new LinearHistory();
        var before = history.Commit();
        var compared = history.Commit();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskRepository"] = _root,
            ["WatchPaths:0:Name"] = "demo",
            ["WatchPaths:0:Path"] = project.StorageLocation,
            ["WatchPaths:0:RootPath"] = project.StorageLocation,
        }).Build();
        var authority = new AttemptAuthorityService(config, NullLogger<AttemptAuthorityService>.Instance);
        var service = new PostMergeIncidentService(store, mutations, scanner, states, clock,
            NullLogger<PostMergeIncidentService>.Instance, attempts: authority, history: history);
        var projector = new RemotePipelineReviewEvidenceProjector(TokenTestServices.Pricing(),
            new PipelineExecutionLog(TokenTestServices.Pricing(), NullLogger<PipelineExecutionLog>.Instance),
            new TimelineLog(NullLogger<TimelineLog>.Instance),
            new FileGenerationIndex(NullLogger<FileGenerationIndex>.Instance),
            new ProjectSettingsService(NullLogger<ProjectSettingsService>.Instance, config));
        var worker = new RemoteReviewEvidenceProjectionWorker(new RemoteReviewEvidenceProjectionQueue(), scanner, authority,
            projector, NullLogger<RemoteReviewEvidenceProjectionWorker>.Instance, incidents: service,
            projects: new ProjectRegistry(config, NullLogger<ProjectRegistry>.Instance))
        { RetryDelayOverride = _ => TimeSpan.FromHours(1) };
        return new(project, clock, scanner, mutations, states, store, service, authority, worker, history, before, compared);
    }

    /// <summary>
    /// Settles a review through the attempt authority and its journal, then runs the evidence worker
    /// that every settlement path and every replay hands the report to.
    /// </summary>
    private static async Task<string> SettleReview(ReviewDemo demo, string title, ReviewTerminalOutcome outcome,
        string? replay = null)
    {
        var card = demo.Scanner.ScanAllJobs().SingleOrDefault(item => item.Title == title);
        if (card is null)
        {
            var id = demo.Mutations.CreateJob(new AgentStudio.Shared.CreateTaskRequest
                { Project = demo.Project.Id, Title = title, TargetState = TaskStates.HumanReview })!;
            card = demo.Scanner.FindJob(id, demo.Project.StorageLocation)!;
        }
        var delivery = new string('b', 40);
        if (replay is null)
        {
            var run = demo.Authority.AcquireRun(card.TaskKey, "repo", null, "runner", "host", 60, "run-" + title).RunAttempt!;
            Assert.True(demo.Authority.SettleRun(new SettleRunAttemptRequest
            {
                Write = new AttemptWriteReference(run.AttemptId, run.LastFence, run.AuthorityEpoch, "done-" + title),
                Outcome = "done", ResultSha = delivery,
            }).Accepted);
            var created = demo.Authority.CreateReviewAttempt(new CreateReviewAttemptRequest(card.TaskKey, "repo", delivery,
                run.AttemptId, "req", "policy", [], "create-" + title)).ReviewAttempt!;
            var claimed = demo.Authority.ClaimReview(created.AttemptId, "reviewer", "host", 60, "claim-" + title).ReviewAttempt!;
            var report = ReviewReport(outcome.ToString(), delivery, demo.Compared, "settle-" + title,
                claimed.LastFence, claimed.AuthorityEpoch);
            RemoteReviewSettlementJournal.Write(card.FolderPath, new RemoteReviewSettlementEntry
            {
                AttemptId = claimed.AttemptId, TaskKey = card.TaskKey, IdempotencyKey = report.IdempotencyKey,
                ReportSha256 = RemoteReviewSettlementJournal.Hash(report), Report = report, ReceivedAtUtc = Now.UtcDateTime,
            });
            Assert.True(demo.Authority.SettleReview(new SettleReviewAttemptRequest(
                new AttemptWriteReference(claimed.AttemptId, claimed.LastFence, claimed.AuthorityEpoch, report.IdempotencyKey),
                delivery, outcome, Reason: report.Summary)).Accepted);
            replay = claimed.AttemptId;
        }
        var entry = RemoteReviewSettlementJournal.Read(card.FolderPath, replay).Entry!;
        // A server that stopped before it finished the evidence replays the report from the journal.
        RemoteReviewSettlementJournal.Write(card.FolderPath, entry with { EvidenceComplete = false });
        await demo.Worker.ProcessAsync(new RemoteReviewEvidenceProjectionRequest(replay, card.TaskKey,
            demo.Authority.GetReview(replay)!, entry.Report, RemoteReviewReportEvidence.EvidenceFileName(replay),
            entry.ReportSha256, Now.UtcDateTime, Now.UtcDateTime), CancellationToken.None);
        return replay;
    }

    private static void Supersede(ReviewDemo demo, string title)
    {
        var card = demo.Scanner.ScanAllJobs().Single(item => item.Title == title);
        var current = demo.Authority.GetTaskProjection(card.TaskKey).CurrentReviewAttempt!;
        Assert.True(demo.Authority.CreateReviewAttempt(new CreateReviewAttemptRequest(card.TaskKey, "repo",
            new string('b', 40), current.SourceRunAttemptId, "req", "policy", [], "supersede-" + title)).Accepted);
        Assert.NotEqual(current.AttemptId, demo.Authority.GetTaskProjection(card.TaskKey).CurrentReviewAttempt!.AttemptId);
    }

    /// <summary>Every outcome carries the same red-develop verdict, so only the outcome decides.</summary>
    private static ReviewReportRequest ReviewReport(string outcome, string delivery, string compared, string key,
        long fence, long epoch)
        => new("reviewer", "instance", "lease", fence, key, outcome, outcome, "Review finished.",
            new ReviewWorkspaceProofDto("repo", delivery, delivery, "tree", false, false, "workspace", "namespace",
                IntegrationRef: "refs/heads/develop", MergeBaseSha: compared, IntegrationTipSha: compared),
            new ReviewEnvironmentDto("host", "reviewer", "instance", "os", "arch", "runtime",
                new Dictionary<string, string>(), new Dictionary<string, string>()),
            [new ReviewCommandEvidenceDto("verify-2", "build-tests", "sh", ["-lc", "dotnet test"], delivery, delivery, "tree",
                Now.UtcDateTime, Now.UtcDateTime, 1, null, "a", "b", BaselineSha: compared)],
            [],
            [new ReviewVerdictDto("build-tests", "pass", "IntegrationBranchDefect",
                $"pre-existing failures: {RedGuardTest}, {ReasonsTest}; clean repeat found no new failures; "
                + $"failed-tests={RedGuardTest}, {ReasonsTest}; confidence=1.00; baseline={compared} (baseline executed in this attempt)",
                $"command:verify-2; baseline:{compared}", "none")], epoch);

    private static void Report(ReviewDemo demo, string review, string[] tests, string? compared = null)
        => demo.Service.ReportReviewFindings(demo.Project, review, "AGT-9",
            [new IntegrationBranchRedFinding("verify-2", "dotnet test", "develop", compared ?? demo.Compared, tests, null)]);

    private static TaskInfo[] Repairs(ReviewDemo demo) => demo.Scanner.ScanAllJobsWithArchive()
        .Where(card => card.CreationSource == HumanReviewEscalationCategories.PostMergeRepairCreationSource).ToArray();

    private static IReadOnlyList<PostMergeIncident> Incidents(ReviewDemo demo)
        => demo.Store.Read(demo.Project.Id).Incidents ?? [];

    private static string Brief(TaskInfo card)
        => File.ReadAllText(Path.Combine(card.FolderPath, "prompt.md")).ReplaceLineEndings("\n");

    private static void Settle(ReviewDemo demo, string card, string lane)
    {
        var moved = demo.States.MoveJob(card, lane, demo.Project.StorageLocation);
        Assert.True(moved.Status == MoveJobStatus.Success, moved.Message);
    }
}
