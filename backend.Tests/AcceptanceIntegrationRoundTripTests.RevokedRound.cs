using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.Integration;
using AgentStudio.DecisionRecords;
using AgentStudio.Review;
using AgentStudio.TeamMembers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

// AGT-5876: an operator takes back a queued integration round whose delivery
// is already on develop, and the card returns to Human Review as integrated.
public sealed partial class AcceptanceIntegrationRoundTripTests
{
    private sealed record QueuedRound(Deps Deps, string DeliverySha, string? IntegrationSha);

    [Theory]
    [Trait("Category", "MachineBound")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RevokedRound_OfAnIntegratedDelivery_ReturnsToHumanReviewAsIntegrated(bool queuedFromAutoReview)
    {
        var round = await QueueRoundAsync(integrated: true, queuedFromAutoReview);
        var (decisions, decision) = await OpenDesignDecisionAsync(round);
        var decisionBefore = JsonSerializer.Serialize(decisions.Read(decision));
        using var factory = RoundHost();

        using var moved = await MoveAsync(factory, TaskStates.HumanReview, "revoke");

        Assert.True(moved.StatusCode == HttpStatusCode.OK, await moved.Content.ReadAsStringAsync());
        AssertTakenBack(round);
        Assert.Equal(decisionBefore, JsonSerializer.Serialize(decisions.Read(decision)));
    }

    [Theory]
    [Trait("Category", "MachineBound")]
    [InlineData(TaskStates.Preparation)]
    [InlineData(TaskStates.AutoReview)]
    public async Task RevokedRound_TakenBackBeforeTheRepairExisted_IsRepairedByTheMoveToHumanReview(string lane)
    {
        var round = await QueueRoundAsync(integrated: true);
        LeaveReadyWithoutRepair(round.Deps, lane);
        // The state the operator saw: the failed second attempt hides the publication.
        var hidden = round.Deps.Integration.BuildForCompletion(Current(round.Deps));
        Assert.Equal(IntegrationStatuses.ConflictSkipped, hidden.Status);
        Assert.Contains("Net-change replay conflicted", hidden.Detail);
        using var factory = RoundHost();

        using var moved = await MoveAsync(factory, TaskStates.HumanReview, runIntent: null);

        Assert.True(moved.StatusCode == HttpStatusCode.OK, await moved.Content.ReadAsStringAsync());
        AssertTakenBack(round);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task RevokedRound_TheGenerationOfTheIntegrationCommitDecidesConflictSkipped()
    {
        var round = await QueueRoundAsync(integrated: true);
        LeaveReadyWithoutRepair(round.Deps, TaskStates.AutoReview);
        var folder = Current(round.Deps).FolderPath;
        string Status() => round.Deps.Integration.BuildForCompletion(Current(round.Deps)).Status;

        // Without the follow-up, the recorded conflict and the next-attempt mark the status stays wrong.
        foreach (var name in RoundFiles) File.Delete(Path.Combine(folder, name));
        Assert.True(round.Deps.Mutations.ResolvePendingSupersessionOnFolder(folder, _ => true).MarkedCommits > 0);
        Assert.Equal(IntegrationStatuses.ConflictSkipped, Status());

        Assert.True(round.Deps.Mutations.AdoptPublishedGenerationOnFolder(folder));
        Assert.Equal(IntegrationStatuses.Integrated, Status());
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task RevokedRound_BatchMoveToPreparation_TakesTheRoundBackOnce()
    {
        var round = await QueueRoundAsync(integrated: true);
        using var factory = RoundHost();
        var transitions = factory.Services.GetRequiredService<TaskTransitionService>();

        var prepared = await transitions.MoveBatchItemAsync(
            new() { JobId = Slug, WatchPath = _watchPath, TargetState = TaskStates.Preparation, RunIntent = "revoke" });
        Assert.True(prepared.Status == "moved", prepared.Message);
        AssertTakenBack(round, TaskStates.Preparation);
        var reviewed = await transitions.MoveBatchItemAsync(
            new() { JobId = Slug, WatchPath = _watchPath, TargetState = TaskStates.HumanReview });

        Assert.True(reviewed.Status == "moved", reviewed.Message);
        AssertTakenBack(round);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task RevokedRound_OfADeliveryOutsideDevelop_IsStillRefusedAndKeepsItsRecords()
    {
        var round = await QueueRoundAsync(integrated: false);
        var before = RoundRecords(round.Deps);
        using var factory = RoundHost();

        using var moved = await MoveAsync(factory, TaskStates.HumanReview, "revoke");

        Assert.Equal(HttpStatusCode.Conflict, moved.StatusCode);
        Assert.Contains("integration-", await moved.Content.ReadAsStringAsync());
        Assert.Equal(TaskStates.Ready, Current(round.Deps).State);
        Assert.Equal(before, RoundRecords(round.Deps));
        Assert.DoesNotContain(round.Deps.Timeline.ReadAll(Current(round.Deps).FolderPath),
            row => row.Kind == TimelineEventKinds.IntegrationRoundTakenBack);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task RevokedRound_WithAnAgentRunSinceItWasQueued_KeepsItsRecords()
    {
        var round = await QueueRoundAsync(integrated: true);
        Assert.Equal(MoveJobStatus.Success, round.Deps.States.MoveJob(Slug, TaskStates.Progress, _watchPath).Status);
        LeaveReadyWithoutRepair(round.Deps, TaskStates.Preparation);
        var before = RoundRecords(round.Deps);
        using var factory = RoundHost();

        using var moved = await MoveAsync(factory, TaskStates.HumanReview, "revoke");

        Assert.Equal(HttpStatusCode.Conflict, moved.StatusCode);
        Assert.Equal(before, RoundRecords(round.Deps));
        Assert.DoesNotContain(round.Deps.Timeline.ReadAll(Current(round.Deps).FolderPath),
            row => row.Kind == TimelineEventKinds.IntegrationRoundTakenBack);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task RevokedRound_KeepsAFollowUpTheOperatorSavedAfterTheRound()
    {
        var round = await QueueRoundAsync(integrated: true);
        Assert.NotNull(round.Deps.Mutations.SavePendingIntent(Slug, ContinueModes.Steer, "Operator follow-up",
            reason: "operator", activeJobId: null, watchPath: _watchPath));
        using var factory = RoundHost();

        using var moved = await MoveAsync(factory, TaskStates.HumanReview, "revoke");

        Assert.True(moved.StatusCode == HttpStatusCode.OK, await moved.Content.ReadAsStringAsync());
        Assert.Equal("Operator follow-up", Current(round.Deps).PendingIntent?.Prompt);
        Assert.Equal(IntegrationStatuses.Integrated, round.Deps.Integration.BuildForCompletion(Current(round.Deps)).Status);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task RevokedRound_InterruptedTakeBack_KeepsTheCardInReadyAndCompletesOnRetry()
    {
        var round = await QueueRoundAsync(integrated: true);
        var receipt = Path.Combine(Current(round.Deps).FolderPath, "integration-conflict-recovery.json");
        var content = File.ReadAllText(receipt);
        File.WriteAllText(receipt, "{");
        using var factory = RoundHost();

        using var failed = await MoveAsync(factory, TaskStates.HumanReview, "revoke");
        Assert.False(failed.IsSuccessStatusCode);
        Assert.Contains("the recorded conflict", await failed.Content.ReadAsStringAsync());
        Assert.Equal(TaskStates.Ready, Current(round.Deps).State);
        File.WriteAllText(receipt, content);
        using var retried = await MoveAsync(factory, TaskStates.HumanReview, "revoke");

        Assert.True(retried.StatusCode == HttpStatusCode.OK, await retried.Content.ReadAsStringAsync());
        AssertTakenBack(round);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task RevokedRound_ADamagedReviewSubjectCopyDoesNotBlockTheMove()
    {
        var round = await QueueRoundAsync(integrated: true);
        var folder = Current(round.Deps).FolderPath;
        File.WriteAllText(ReviewSubjectStore.PathFor(folder) + ".invalidated", "{");
        using var factory = RoundHost();

        using var moved = await MoveAsync(factory, TaskStates.HumanReview, "revoke");

        Assert.True(moved.StatusCode == HttpStatusCode.OK, await moved.Content.ReadAsStringAsync());
        Assert.Equal(IntegrationStatuses.Integrated, round.Deps.Integration.BuildForCompletion(Current(round.Deps)).Status);
    }

    private void AssertTakenBack(QueuedRound round, string lane = TaskStates.HumanReview)
    {
        var card = Current(round.Deps);
        Assert.Equal(lane, card.State);
        var status = round.Deps.Integration.BuildForCompletion(card);
        Assert.True(status.Status == IntegrationStatuses.Integrated, status.Detail);
        Assert.Contains(round.IntegrationSha![..7], status.Detail);
        var taken = Assert.Single(round.Deps.Timeline.ReadAll(card.FolderPath),
            row => row.Kind == TimelineEventKinds.IntegrationRoundTakenBack);
        Assert.Equal(round.IntegrationSha, taken.Details!["integrationSha"]);
        Assert.Contains(round.IntegrationSha!, taken.Summary);
        Assert.Null(card.PendingIntent);
        Assert.DoesNotContain(card.Commits, TaskCommitSupersession.IsReplacementPending);
        Assert.Equal(round.DeliverySha, ReviewSubjectStore.Read(card.FolderPath)?.ResultSha);
        foreach (var name in RoundFiles) Assert.False(File.Exists(Path.Combine(card.FolderPath, name)), name);
    }

    private static readonly string[] RoundFiles =
    [
        "pending-intent.json", "integration-conflict-recovery.json",
        ContinuationBaseStore.FileName, SessionContinuationLedgerStore.DeltaFileName,
    ];

    private string RoundRecords(Deps deps)
    {
        var card = Current(deps);
        Assert.Contains(card.Commits, TaskCommitSupersession.IsReplacementPending);
        return string.Join("\n", RoundFiles.Select(name => File.ReadAllText(Path.Combine(card.FolderPath, name))))
            + JsonSerializer.Serialize(card.Commits);
    }

    private TaskInfo Current(Deps deps)
    {
        deps.Scanner.InvalidateCache();
        return deps.Scanner.FindJob(Slug, _watchPath)!;
    }

    // The fixture's state machine has no integration services, so its move
    // writes what the operator's earlier move with runIntent: revoke wrote.
    private void LeaveReadyWithoutRepair(Deps deps, string lane)
    {
        Assert.Equal(MoveJobStatus.Success,
            deps.States.MoveJob(Slug, TaskStates.Preparation, _watchPath, cause: "human:owner").Status);
        if (lane != TaskStates.Preparation)
            Assert.Equal(MoveJobStatus.Success, deps.States.MoveJob(Slug, lane, _watchPath, cause: "human:owner").Status);
    }

    /// <summary>
    /// A delivery of two runs with a merge in its history, integrated as one net
    /// change, then a second integration that conflicts and queues a round.
    /// </summary>
    private async Task<QueuedRound> QueueRoundAsync(bool integrated, bool fromAutoReview = true)
    {
        void Write(string name, string text, string message)
        {
            File.WriteAllText(Path.Combine(_repo, name), text);
            RunGit(_repo, "add", "-A");
            RunGit(_repo, "commit", "-q", "-m", message);
        }
        RunGit(_repo, "checkout", "-q", "-b", "side", "origin/develop");
        Write("side.txt", "side\n", $"feat({TaskKey}): side");
        RunGit(_repo, "checkout", "-q", "-b", "delivery-work", "origin/develop");
        Write("feature.txt", "first run\n", $"feat({TaskKey}): first run");
        var earlier = Git(_repo, "rev-parse", "HEAD").Out.Trim();
        RunGit(_repo, "merge", "-q", "--no-ff", "-m", $"feat({TaskKey}): merge side", "side");
        Write("feature.txt", "second run\n", $"feat({TaskKey}): second run");
        var delivery = Git(_repo, "rev-parse", "HEAD").Out.Trim();
        RunGit(_repo, "push", "-q", "origin", $"HEAD:refs/heads/{DeliveryRef}");
        RunGit(_repo, "checkout", "-q", "main");
        PublishLaterCommit("advance.txt");

        var gate = new CountingBuildTestGateRunner();
        var deps = Build(delivery, gateRunner: gate, canonicalRepository: true);
        var card = EmptyReviewedChain(deps);
        var subject = ReviewSubjectStore.Read(card.FolderPath)!;
        TaskCommitInfo Attributed(string sha) => new()
            { Sha = sha, ShortSha = sha[..8], Repository = _origin, Branch = DeliveryRef, FilesChanged = 1, Files = ["feature.txt"] };
        Assert.True(deps.Mutations.SetRemoteCommitAttributionOnFolder(
            card.FolderPath, "run-earlier", "agent-runner-01", earlier, [Attributed(earlier)]));
        Assert.True(deps.Mutations.SetRemoteCommitAttributionOnFolder(
            card.FolderPath, subject.RunAttemptId, "agent-runner-01", delivery, [Attributed(delivery)]));

        string? integrationSha = null;
        if (integrated)
        {
            var first = await RunAttributionAsync(deps, Current(deps), gate, delivery);
            Assert.True(first.Outcome == MergeIntoIntegrationOutcome.MergedAfterRebase, first.Error);
            integrationSha = first.MergedSha;
            RunGit(_repo, "push", "-q", "origin", $"{integrationSha}:refs/heads/develop");
            RunGit(_repo, "fetch", "-q", "origin");
        }
        RunGit(_repo, "checkout", "-q", "-B", "later", "origin/develop");
        Write("feature.txt", "later on develop\n", "later edit");
        RunGit(_repo, "push", "-q", "origin", "HEAD:refs/heads/develop");
        RunGit(_repo, "fetch", "-q", "origin");
        RunGit(_repo, "checkout", "-q", "main");
        var second = await RunAttributionAsync(deps, Current(deps), gate, delivery);
        Assert.Equal(MergeIntoIntegrationOutcome.AgentRoundRequired, second.Outcome);

        var request = new RemoteDeliveryIntegrationRequest(Project, Slug, Current(deps).FolderPath, _watchPath, "develop",
            IntegrationStrategies.DirectMerge, PipelineTypes.Task, DateTimeOffset.UnixEpoch, ReviewedResultSha: delivery);
        Assert.Null(new IntegrationConflictRecovery(_ => null, (_, _, _) => false, _ => [], _ => []).Record(request, second));
        if (fromAutoReview)
        {
            Assert.Equal(MoveJobStatus.Success, deps.States.MoveJob(Slug, TaskStates.AutoReview, _watchPath).Status);
            var started = await new IntegrationAgentRoundService(deps.Scanner, deps.Mutations, deps.States, deps.Timeline,
                NullLogger<IntegrationAgentRoundService>.Instance).TryStartAsync(
                    request with { JobFolderPath = Current(deps).FolderPath }, second);
            Assert.True(started.Started, started.Reason);
        }
        else
        {
            var queued = new TaskIntegrationRecoveryService(deps.Scanner, deps.Mutations, deps.States, deps.Timeline,
                NullLogger<TaskIntegrationRecoveryService>.Instance).Queue(Current(deps),
                    deps.Integration.BuildForCompletion(Current(deps)), AcceptedIntegrationFailureCodes.MergeConflict,
                    TaskIntegrationRecoveryService.AcceptanceRailSource);
            Assert.True(queued.Queued, queued.Error);
        }
        Assert.Equal(TaskStates.Ready, Current(deps).State);
        return new(deps, delivery, integrationSha);
    }

    private async Task<(StudioDecisionStore Store, string Id)> OpenDesignDecisionAsync(QueuedRound round)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskRepository"] = _tempDir,
            ["DesignReviewDecisions:Mode"] = "Active",
        }).Build();
        var projects = new ProjectRegistry(config, NullLogger<ProjectRegistry>.Instance);
        var store = new StudioDecisionStore(config, projects);
        var clock = new FakeTimeProvider(new DateTimeOffset(VerificationFixtureAtUtc));
        var decisions = new DesignReviewDecisions(store, new TeamDecisionCoordinator(store, null!, clock),
            projects, clock, config, null!);
        var record = await decisions.DecideAsync(Current(round.Deps), new DesignDecisionGrounds(
            DesignReviewDecisions.ReviewUi, round.DeliverySha, false, "DR-23",
            [new("DR-23", "Corner scale")], [], [], null), () => round.DeliverySha, _ => [], default);
        Assert.Equal(StudioDecisionStatuses.Open, record.Status);
        return (store, record.Id);
    }

    private Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> RoundHost()
        => new TestHostFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = _tempDir,
                ["WatchPaths:0:Name"] = Project,
                ["WatchPaths:0:Path"] = _watchPath,
                ["WatchPaths:0:RootPath"] = _repo,
                ["WatchPaths:0:RepositoryPath"] = _repo,
            }));
            builder.ConfigureTestServices(services => services.RemoveAll<IHostedService>());
        });

    private async Task<HttpResponseMessage> MoveAsync(
        Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> factory, string targetState, string? runIntent)
    {
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        return await client.PostAsJsonAsync(
            $"/api/tasks/{Slug}/move?watchPath={Uri.EscapeDataString(_watchPath)}", new { targetState, runIntent });
    }
}
