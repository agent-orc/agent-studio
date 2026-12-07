using System.Text.Json;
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

    private static TaskInfo Task(Stack stack, SeededCard card)
    {
        stack.Scanner.InvalidateCache();
        return stack.Scanner.ScanAllJobsWithArchive().Single(task => task.Key == card.TaskKey);
    }

    private static RemoteReviewSettlementEntry Journal(Stack stack, SeededCard card, string attemptId)
    {
        var review = stack.Authority.GetReview(attemptId)!;
        var report = new Contract.ReviewReportRequest(
            "reviewer", "instance", "lease", review.LastFence, "review-settle-" + attemptId,
            "Pass", null, "All aspects passed.",
            new Contract.ReviewWorkspaceProofDto(review.Subject.RepositoryId, card.DeliverySha,
                card.DeliverySha, new string('a', 40), false, false, "workspace", "namespace"),
            new Contract.ReviewEnvironmentDto("review-host", "reviewer", "instance", "linux", "x64",
                "10.0", new Dictionary<string, string>(), new Dictionary<string, string>()),
            [], [], [], review.AuthorityEpoch);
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

    private Stack Build()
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
            mutations, transitions, timeline, configuration);
        return new Stack(scanner, authority, timeline, worker, reconciler,
            new ReviewProjectionService(timeline, settings));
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
