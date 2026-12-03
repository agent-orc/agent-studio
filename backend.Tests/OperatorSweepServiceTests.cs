using System.Text.Json;
using AgentStudio.Registry;
using AgentStudio.Runner;
using AgentStudio.Shared;
using AgentStudio.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-3011: the operator sweep service against the real scanner, attempt
/// authority, project settings, timeline, and decision journal. Only the side
/// effects (moving a card, queueing a run) are faked, so the assertions are
/// about what the service decided and what it durably recorded.
/// </summary>
public sealed class OperatorSweepServiceTests : IDisposable
{
    private const string Project = "Fixture";
    private const string OtherProject = "Neighbour";
    private readonly string _root;
    private readonly string _watchPath;
    private readonly string _otherWatchPath;
    private readonly FakeTimeProvider _clock = new(DateTimeOffset.Parse("2026-10-04T12:00:00Z"));

    public OperatorSweepServiceTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "operator-sweeps-" + Guid.NewGuid().ToString("N"));
        _watchPath = Path.Combine(_root, "project-store");
        _otherWatchPath = Path.Combine(_root, "neighbour-store");
        foreach (var state in TaskStates.All)
        {
            Directory.CreateDirectory(Path.Combine(_watchPath, state));
            Directory.CreateDirectory(Path.Combine(_otherWatchPath, state));
        }
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    /// <summary>
    /// AGT-3056: the sweep's fix round continues on the delivery the review
    /// graded. The round carries the reviewed fenced result ref as its base,
    /// its prompt says where it starts, and the timeline records the base.
    /// </summary>
    [Fact]
    public async Task FreshProductFailure_FixRound_ContinuesOnTheReviewedResult()
    {
        var stack = Build();
        SeedCard(stack, "AGT-9101", Sha('a'));
        var resultRef = AgentStudio.TaskServer.Contracts.FencedGitRefs.ImmutableResult("run-reviewed", 2, Sha('a'));
        SettleReview(stack, "AGT-9101", Sha('a'), ReviewTerminalOutcome.ProductFailure, resultRef: resultRef);

        await stack.Service.RunOnceAsync();

        var round = Assert.Single(stack.Actions.FixRounds);
        Assert.Equal(resultRef, round.Base!.Ref);
        Assert.Equal(Sha('a'), round.Base.CommitSha);
        Assert.Equal(ReviewFixRoundBase.Reason, round.Base.Reason);
        Assert.Equal(round.ReviewAttemptId, round.Base.AttemptId);
        Assert.Equal(_clock.GetUtcNow().UtcDateTime, round.Base.SavedAtUtc);
        Assert.Contains(ReviewFixRoundBase.PromptSentence(true), round.FollowUp, StringComparison.Ordinal);
        Assert.DoesNotContain(Sha('a'), round.FollowUp, StringComparison.Ordinal);
        var recorded = Assert.Single(
            stack.Timeline.ReadAll(stack.Scanner.FindJob("AGT-9101", _watchPath)!.FolderPath),
            entry => entry.Kind == TimelineEventKinds.ContinuationBaseRecorded);
        Assert.Equal(ReviewFixRoundBase.SourceOperatorSweep, recorded.Details!["source"]);
        Assert.Equal(resultRef, recorded.Details["ref"]);
    }

    [Fact]
    public async Task FreshProductFailure_FixRound_FallsBackToTheCardsReviewSubjectRef()
    {
        var stack = Build();
        SeedCard(stack, "AGT-9102", Sha('b'));
        SettleReview(stack, "AGT-9102", Sha('b'), ReviewTerminalOutcome.ProductFailure);

        await stack.Service.RunOnceAsync();

        Assert.Equal("refs/heads/task/AGT-9102", Assert.Single(stack.Actions.FixRounds).Base!.Ref);
    }

    [Fact]
    public async Task FreshProductFailure_OpensOneFixRound_AndChargesTheSharedBudget()
    {
        var stack = Build();
        SeedCard(stack, "AGT-9001", Sha('a'));
        SettleReview(stack, "AGT-9001", Sha('a'), ReviewTerminalOutcome.ProductFailure);

        var report = await stack.Service.RunOnceAsync();

        Assert.Equal(1, report.Acted);
        var call = Assert.Single(stack.Actions.FixRounds);
        Assert.Contains("automatic round 1 of 4", call.FollowUp);
        var journal = ReviewDecisionLog.ReadAll(_root, Project);
        var reissue = Assert.Single(journal, record => record.Kind == ReviewDecisionKind.Reissue);
        Assert.Equal("operator-sweep:fix-rounds", reissue.FailureKind);
        var receipt = Assert.Single(Receipts(stack, "AGT-9001"));
        Assert.Equal(OperatorSweepKinds.FixRounds, receipt.Details![OperatorSweepTriggers.ReceiptSweepKey]);
        Assert.Equal("1", receipt.Details["roundsUsed"]);

        // Same review again on the next tick: the receipt makes it idempotent.
        var second = await stack.Service.RunOnceAsync();
        Assert.Equal(0, second.Acted);
        Assert.Single(stack.Actions.FixRounds);
        var card = Assert.Single(stack.Service.Project(Project).Cards);
        Assert.Equal(OperatorSweepReasons.AlreadyHandled, Assert.Single(card.Decisions).Reason);
        Assert.Equal(3, card.RoundsRemaining);
    }

    [Fact]
    public async Task ActiveReviewLease_IsNeverRaced()
    {
        var stack = Build();
        SeedCard(stack, "AGT-9002", Sha('b'));
        SettleReview(stack, "AGT-9002", Sha('b'), ReviewTerminalOutcome.ProductFailure);
        // A newer review for the same delivery holds a live lease, the state the
        // lease-authority races of the night-shift scripts came from.
        var taskKey = TaskKey(stack, "AGT-9002");
        var run = stack.Authority.GetTaskProjection(taskKey).CurrentRunAttempt!;
        var review = stack.Authority.CreateReviewAttempt(new CreateReviewAttemptRequest(
            taskKey, "PROJ-001", Sha('b'), run.AttemptId, "requirements", "policy", [], "review-create-leased"))
            .ReviewAttempt!;
        var leased = stack.Authority.ClaimReview(review.AttemptId, "reviewer", "review-host", 600, "review-claim-leased");
        Assert.Equal(AttemptLifecycleState.Leased, leased.ReviewAttempt!.State);

        var report = await stack.Service.RunOnceAsync();

        Assert.Equal(0, report.Acted);
        Assert.Empty(stack.Actions.FixRounds);
        Assert.DoesNotContain(ReviewDecisionLog.ReadAll(_root, Project), record => record.Kind == ReviewDecisionKind.Reissue);
        Assert.Empty(Receipts(stack, "AGT-9002"));
    }

    [Fact]
    public async Task PendingReviewAttempt_AlsoBlocksTheSweep()
    {
        var stack = Build();
        SeedCard(stack, "AGT-9003", Sha('c'));
        SettleReview(stack, "AGT-9003", Sha('c'), ReviewTerminalOutcome.ProductFailure);
        var taskKey = TaskKey(stack, "AGT-9003");
        var run = stack.Authority.GetTaskProjection(taskKey).CurrentRunAttempt!;
        stack.Authority.CreateReviewAttempt(new CreateReviewAttemptRequest(
            taskKey, "PROJ-001", Sha('c'), run.AttemptId, "requirements", "policy", [], "review-create-pending"));

        var facts = new OperatorSweepGuardFacts(false, true, HasActiveReview(stack, taskKey), false, new(0, 4));
        var decision = OperatorSweepPolicy.Decide(
            OperatorSweepKinds.FixRounds, new OperatorSweepTrigger("review:x", false), facts);

        Assert.Equal(OperatorSweepReasons.ActiveReviewAttempt, decision.Reason);
        await stack.Service.RunOnceAsync();
        Assert.Empty(stack.Actions.FixRounds);
    }

    [Fact]
    public async Task Budget_IsSharedWithTheOrchestrator_AndNotResetByARequeueOrASweep()
    {
        var stack = Build();
        var folder = SeedCard(stack, "AGT-9004", Sha('d'));
        // Two orchestrator reissues, an operator requeue (new epoch), one more
        // orchestrator reissue: the lifetime count and card budget both see
        // three spent rounds despite the epoch change.
        AppendOrchestratorReissue("AGT-9004");
        AppendOrchestratorReissue("AGT-9004");
        var requeue = new OperatorReviewRequeueService(_root, NullLogger<OperatorReviewRequeueService>.Instance);
        requeue.Apply(folder, "AGT-9004", Project, TaskStates.HumanReview, TaskStates.Ready, "retry", "human");
        AppendOrchestratorReissue("AGT-9004", epoch: 1);
        Assert.Equal(3, ReviewDecisionOrchestrator.CountReissuesInCurrentChain(
            ReviewDecisionLog.ReadAll(_root, Project), "AGT-9004"));
        SettleReview(stack, "AGT-9004", Sha('d'), ReviewTerminalOutcome.ProductFailure, suffix: "1");

        var first = await stack.Service.RunOnceAsync();

        Assert.Equal(1, first.Acted);
        Assert.Contains("automatic round 4 of 4", Assert.Single(stack.Actions.FixRounds).FollowUp);
        // The orchestrator counts the sweep's round in its own budget.
        Assert.Equal(4, ReviewDecisionOrchestrator.CountReissuesInCurrentChain(
            ReviewDecisionLog.ReadAll(_root, Project), "AGT-9004"));

        // Another operator requeue opens a new epoch; the card budget stays spent.
        requeue.Apply(folder, "AGT-9004", Project, TaskStates.HumanReview, TaskStates.Ready, "again", "human");
        SettleReview(stack, "AGT-9004", Sha('d'), ReviewTerminalOutcome.ProductFailure, suffix: "2");

        var second = await stack.Service.RunOnceAsync();

        Assert.Equal(0, second.Acted);
        Assert.Equal(1, second.WaitingForPerson);
        Assert.Single(stack.Actions.FixRounds);
        var projection = stack.Service.Project(Project);
        var waiting = Assert.Single(projection.WaitingForPerson);
        Assert.Equal(OperatorSweepReasons.BudgetExhausted, waiting.Reason);
        Assert.Equal(0, Assert.Single(projection.Cards).RoundsRemaining);
    }

    [Fact]
    public async Task Fix_sweep_holds_the_product_failure_that_spent_the_delivered_review_budget()
    {
        const string id = "AGT-9103";
        var stack = Build();
        var folder = SeedCard(stack, id, Sha('d'));
        SettleReview(stack, id, Sha('d'), ReviewTerminalOutcome.ProductFailure);
        var review = stack.Authority.GetTaskProjection(TaskKey(stack, id)).CurrentReviewAttempt!;
        var payload = new StagePayload(
            ReviewOutcome: "ProductFailure", ReviewAttemptId: review.AttemptId,
            Verdicts: [new("code-quality", "block", "quality:concerns", "The retry drops the error.")],
            DeliveredRounds: new([new("prior-review", ["documentation-impact"], [])]),
            MaximumDeliveredRounds: 2);
        var decision = StageDecisionPolicy.Review(id, 0, payload).Transition!;
        Assert.Equal(TransitionAction.DegradeWithFollowUp, decision.Action);
        Assert.True(stack.Timeline.Append(folder, TimelineEventKinds.ReviewFollowUpRouted,
            TimelineActors.System, "Review findings routed to a follow-up.", details: new()
            {
                ["reviewAttemptId"] = review.AttemptId,
                ["orchestrationRunId"] = "engine-run",
                ["reason"] = decision.Reason,
            }));

        var tick = await stack.Service.RunOnceAsync();

        Assert.Equal(1, tick.WaitingForPerson);
        Assert.Empty(stack.Actions.FixRounds);
        Assert.Empty(Receipts(stack, id));
        var waiting = Assert.Single(stack.Service.Project(Project).WaitingForPerson);
        Assert.Equal(OperatorSweepReasons.BudgetExhausted, waiting.Reason);
        Assert.Equal(decision.Reason, waiting.Detail);
    }

    [Fact]
    public async Task PausedSweep_StaysPausedAcrossARestart()
    {
        var stack = Build();
        stack.Service.SetPaused(Project, OperatorSweepKinds.FixRounds, true, "human:ops", "investigating AGT-9005");
        SeedCard(stack, "AGT-9005", Sha('e'));
        SettleReview(stack, "AGT-9005", Sha('e'), ReviewTerminalOutcome.ProductFailure);

        // A new process: fresh settings service, fresh sweep service, same workspace.
        var restarted = Build();
        var report = await restarted.Service.RunOnceAsync();

        Assert.Equal(0, report.Acted);
        Assert.Empty(restarted.Actions.FixRounds);
        var projection = restarted.Service.Project(Project);
        var status = Assert.Single(projection.Sweeps, sweep => sweep.Sweep == OperatorSweepKinds.FixRounds);
        Assert.True(status.Paused);
        Assert.Equal("human:ops", status.PausedBy);
        Assert.Equal("investigating AGT-9005", status.PauseReason);
        Assert.Equal(OperatorSweepReasons.Paused, Assert.Single(Assert.Single(projection.Cards).Decisions).Reason);

        restarted.Service.SetPaused(Project, OperatorSweepKinds.FixRounds, false, "human:ops", null);
        var resumed = await Build().Service.RunOnceAsync();
        Assert.Equal(1, resumed.Acted);
    }

    [Fact]
    public async Task FailedTick_DoesNotStopTheNextTick()
    {
        var stack = Build();
        SeedCard(stack, "AGT-9006", Sha('f'));
        SettleReview(stack, "AGT-9006", Sha('f'), ReviewTerminalOutcome.ProductFailure);
        stack.GateFacts.Throw = true;

        var failed = await stack.Service.RunOnceAsync();

        Assert.Equal(1, failed.Failed);
        Assert.Contains("integration projection unavailable", failed.Error);
        Assert.Empty(stack.Actions.FixRounds);
        Assert.Equal(OperatorSweepReasons.EvaluationFailed,
            Assert.Single(Assert.Single(stack.Service.Project(Project).Cards).Decisions).Reason);
        var alarm = stack.Service.Project(Project);
        Assert.Equal(OperatorSweepHealthPolicy.Alarm, alarm.Status);
        Assert.All(alarm.Sweeps, sweep => Assert.Contains("integration projection unavailable", sweep.LastRunError));

        stack.GateFacts.Throw = false;
        var next = await stack.Service.RunOnceAsync();

        Assert.Equal(1, next.Acted);
        Assert.Null(next.Error);
        Assert.Equal(OperatorSweepHealthPolicy.Healthy, stack.Service.Project(Project).Status);
        Assert.Single(stack.Actions.FixRounds);
    }

    [Fact]
    public async Task CardFailureAndCounters_StayInTheirOwnProject()
    {
        var stack = Build();
        SeedCard(stack, "AGT-9011", Sha('5'));
        SettleReview(stack, "AGT-9011", Sha('5'), ReviewTerminalOutcome.ProductFailure);
        SeedCard(stack, "AGT-9012", Sha('6'), project: OtherProject);
        SettleReview(stack, "AGT-9012", Sha('6'), ReviewTerminalOutcome.ProductFailure);
        stack.GateFacts.ThrowFor.Add("AGT-9012");

        var report = await stack.Service.RunOnceAsync();

        Assert.Equal(1, report.Acted);
        Assert.Equal(1, report.Failed);
        var healthy = stack.Service.Project(Project);
        Assert.Equal(OperatorSweepHealthPolicy.Healthy, healthy.Status);
        Assert.All(healthy.Sweeps, sweep => Assert.Null(sweep.LastRunError));
        Assert.Equal(1, Assert.Single(healthy.Sweeps, sweep => sweep.Sweep == OperatorSweepKinds.FixRounds).LastActed);
        var alarm = stack.Service.Project(OtherProject);
        Assert.Equal(OperatorSweepHealthPolicy.Alarm, alarm.Status);
        Assert.All(alarm.Sweeps, sweep => Assert.Contains("AGT-9012", sweep.LastRunError));
        Assert.All(alarm.Sweeps, sweep => Assert.Equal(0, sweep.LastActed));

        // The neighbour's card recovers; its alarm clears and the first
        // project's counters reflect only its own (now idempotent) card.
        stack.GateFacts.ThrowFor.Clear();
        await stack.Service.RunOnceAsync();

        Assert.Equal(OperatorSweepHealthPolicy.Healthy, stack.Service.Project(OtherProject).Status);
        Assert.Equal(1, Assert.Single(stack.Service.Project(OtherProject).Sweeps,
            sweep => sweep.Sweep == OperatorSweepKinds.FixRounds).LastActed);
        Assert.Equal(0, Assert.Single(stack.Service.Project(Project).Sweeps,
            sweep => sweep.Sweep == OperatorSweepKinds.FixRounds).LastActed);
    }

    [Fact]
    public async Task HostedLoop_KeepsTickingAfterATickThrows()
    {
        var runner = new ScriptedRunner();
        var hosted = new OperatorSweepHostedService(Build().Scanner, runner,
            NullLogger<OperatorSweepHostedService>.Instance);

        await hosted.StartAsync(CancellationToken.None);
        var reached = await runner.ReachedThirdTick.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await hosted.StopAsync(CancellationToken.None);

        Assert.True(reached);
        Assert.True(runner.Calls >= 3);
    }

    [Fact]
    public async Task HostedLoop_WaitsForTheFirstIndexPublicationBeforeItsFirstTick()
    {
        // A tick reads the task index synchronously; before the first
        // publication that read held a pool worker until the first scan ended.
        var stack = Build();
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        stack.Scanner.SetIndexCache(new TaskIndexCache(stack.Scanner, NullLogger<TaskIndexCache>.Instance,
            new ConfigurationBuilder().Build(), () =>
            {
                entered.Set();
                release.Wait();
                return stack.Scanner.ScanAllJobsRaw();
            }));
        var runner = new ScriptedRunner();
        var hosted = new OperatorSweepHostedService(stack.Scanner, runner,
            NullLogger<OperatorSweepHostedService>.Instance);

        await hosted.StartAsync(CancellationToken.None);
        try
        {
            // Nothing else reads the index: the loop itself asked for the first publication.
            Assert.True(entered.Wait(TimeSpan.FromSeconds(10)), "the loop did not wait for the first publication");
            Assert.Equal(0, runner.Calls);
        }
        finally { release.Set(); }

        var reached = await runner.ReachedThirdTick.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await hosted.StopAsync(CancellationToken.None);
        Assert.True(reached);
    }

    [Fact]
    public async Task RefusedAction_IsRetriedAndChargesNothing()
    {
        var stack = Build();
        SeedCard(stack, "AGT-9007", Sha('1'));
        SettleReview(stack, "AGT-9007", Sha('1'), ReviewTerminalOutcome.ProductFailure);
        stack.Actions.Refuse = true;

        var refused = await stack.Service.RunOnceAsync();

        Assert.Equal(0, refused.Acted);
        Assert.Empty(Receipts(stack, "AGT-9007"));
        Assert.Empty(ReviewDecisionLog.ReadAll(_root, Project));
        Assert.Equal(OperatorSweepReasons.ActionFailed,
            Assert.Single(Assert.Single(stack.Service.Project(Project).Cards).Decisions).Reason);

        stack.Actions.Refuse = false;
        Assert.Equal(1, (await stack.Service.RunOnceAsync()).Acted);
    }

    [Fact]
    public async Task Salvage_ContinuesAnEscalatedTimeoutOnce()
    {
        var stack = Build();
        var folder = SeedCard(stack, "AGT-9008", Sha('2'), TaskStates.Escalated);
        stack.Timeline.Append(folder, TimelineEventKinds.AgentRunFinished, TimelineActors.Agent, "remote run unknown",
            runId: "run-9008", details: new Dictionary<string, string>
            {
                ["status"] = "unknown",
                ["runAttemptId"] = "run-9008",
                ["salvageBranch"] = "salvage/AGT-9008",
                ["salvageCommitSha"] = Sha('3'),
                ["reason"] = "Timeout",
            });

        Assert.Equal(1, (await stack.Service.RunOnceAsync()).Acted);
        Assert.Equal(0, (await stack.Service.RunOnceAsync()).Acted);

        var salvage = Assert.Single(stack.Actions.Salvages);
        Assert.Equal(Sha('3'), salvage.Salvage.CommitSha);
        Assert.Equal(OperatorSweepKinds.Salvage, Assert.Single(Receipts(stack, "AGT-9008")).Details![OperatorSweepTriggers.ReceiptSweepKey]);
    }

    [Fact]
    public async Task GateTriage_QueuesAProductGateFailure_AndLeavesEnvironmentFailuresToTheLadder()
    {
        var stack = Build();
        SeedCard(stack, "AGT-9009", Sha('4'));
        SeedCard(stack, "AGT-9010", Sha('5'));
        stack.GateFacts.Failures["AGT-9009"] = new OperatorSweepGateFailure(
            Sha('4'), IntegrationGateJournal.PreDevelopBuildGateStep, AcceptedIntegrationFailureCodes.BuildGateFailed,
            "2 tests failed", null, false, AgentStudio.TaskServer.Contracts.RunFailureClass.Product);
        stack.GateFacts.Failures["AGT-9010"] = new OperatorSweepGateFailure(
            Sha('5'), IntegrationGateJournal.PreDevelopBuildGateStep, AcceptedIntegrationFailureCodes.GateEnvironmentFailure,
            "node version mismatch", null, true, AgentStudio.TaskServer.Contracts.RunFailureClass.Infrastructure);

        var report = await stack.Service.RunOnceAsync();

        Assert.Equal(1, report.Acted);
        Assert.Equal("AGT-9009", Assert.Single(stack.Actions.GateContinuations).Id);
        var held = Assert.Single(stack.Service.Project(Project).Cards, card => card.JobId == "AGT-9010");
        Assert.Equal(OperatorSweepReasons.EnvironmentFailure, Assert.Single(held.Decisions).Reason);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Tick_OverManyHumanReviewCards_CapturesTheRepositoryConfigAtMostOnce()
    {
        // AGT-3083: gate triage reads the integration projection of every
        // Human Review card, one lookup each. With the shared origin store a
        // whole tick costs at most one Git configuration capture.
        var repo = Path.Combine(_root, "repo");
        Directory.CreateDirectory(repo);
        RunGit(repo, "init", "-q", "-b", "develop");
        RunGit(repo, "config", "user.email", "test@example.com");
        RunGit(repo, "config", "user.name", "Operator Sweep Test");
        RunGit(repo, "remote", "add", "origin", "https://example.invalid/sweep.git");
        File.WriteAllText(Path.Combine(repo, "base.txt"), "base\n");
        RunGit(repo, "add", "-A");
        RunGit(repo, "commit", "-q", "-m", "seed");
        var sha = RunGit(repo, "rev-parse", "HEAD");
        var captures = 0;
        var store = new GitOriginStore(root =>
        {
            Interlocked.Increment(ref captures);
            return GitConfigSignature.Capture(root);
        });
        var stack = Build(repo, store);
        for (var i = 0; i < 8; i++) SeedCard(stack, $"AGT-95{i:00}", sha, attributedCommit: sha);

        var first = await stack.Service.RunOnceAsync();
        var second = await stack.Service.RunOnceAsync();

        Assert.Equal(8, first.Cards);
        Assert.Equal(0, first.Failed);
        Assert.Equal(0, second.Failed);
        Assert.True(Volatile.Read(ref captures) <= 1, $"expected at most one capture, got {captures}");
    }

    private Stack Build(string? repository = null, GitOriginStore? originStore = null)
    {
        var values = new Dictionary<string, string?>
        {
            ["WatchPaths:0:Name"] = Project,
            ["WatchPaths:0:Path"] = _watchPath,
            ["WatchPaths:1:Name"] = OtherProject,
            ["WatchPaths:1:Path"] = _otherWatchPath,
            ["TaskRepository"] = _root,
        };
        if (repository is not null)
        {
            values["WatchPaths:0:RootPath"] = repository;
            values["WatchPaths:0:RepositoryPath"] = repository;
        }
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var scanner = new TaskScannerService(
            configuration,
            NullLogger<TaskScannerService>.Instance,
            new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, configuration));
        var timeline = new TimelineLog(NullLogger<TimelineLog>.Instance);
        var settings = new ProjectSettingsService(NullLogger<ProjectSettingsService>.Instance, configuration);
        var authority = new AttemptAuthorityService(configuration, NullLogger<AttemptAuthorityService>.Instance);
        var actions = new FakeActions();
        var gateFacts = new FakeGateFacts();
        IOperatorSweepGateFacts readGateFacts = gateFacts;
        if (repository is not null)
        {
            settings.SetIntegrationBranch(Project, "develop");
            var pipeline = new PipelineExecutionLog(TokenTestServices.Pricing(), NullLogger<PipelineExecutionLog>.Instance);
            readGateFacts = new OperatorSweepGateFacts(
                new TaskIntegrationStatusService(
                    new GitService(NullLogger<GitService>.Instance, scanner, configuration),
                    settings, pipeline, NullLogger<TaskIntegrationStatusService>.Instance,
                    originStore: originStore),
                pipeline);
        }
        var service = new OperatorSweepService(
            scanner, authority, settings, timeline, readGateFacts, actions, configuration,
            NullLogger<OperatorSweepService>.Instance,
            _clock);
        return new Stack(scanner, timeline, authority, actions, gateFacts, service);
    }

    private string SeedCard(
        Stack stack, string id, string deliverySha, string state = TaskStates.HumanReview, string project = Project,
        string? attributedCommit = null)
    {
        var watchPath = project == OtherProject ? _otherWatchPath : _watchPath;
        var folder = Path.Combine(watchPath, state, id);
        Directory.CreateDirectory(folder);
        File.WriteAllText(
            Path.Combine(folder, "task.json"),
            JsonSerializer.Serialize(
                new
                {
                    id,
                    key = id,
                    title = id,
                    state,
                    order = 1,
                    agent = "codex",
                    cliType = "codex",
                    mode = TaskModes.Coding,
                    projectName = project,
                    ownerClientId = DefaultClientIdentity.Id,
                    commits = attributedCommit is null ? null : new[]
                    {
                        new
                        {
                            sha = attributedCommit,
                            shortSha = attributedCommit[..8],
                            message = "delivery",
                            filesChanged = 1,
                            files = Array.Empty<object>(),
                            at = _clock.GetUtcNow(),
                            attribution = "automatic",
                            confidence = 1,
                        },
                    },
                },
                new JsonSerializerOptions(JsonSerializerDefaults.Web)
                {
                    WriteIndented = true,
                    DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
                }));
        File.WriteAllText(Path.Combine(folder, "prompt.md"), $"Implement {id}.\n");
        ReviewSubjectStore.Write(folder, new ReviewSubjectRecord
        {
            TaskKey = id,
            RunAttemptId = "run-" + id,
            AttemptChainId = "chain-" + id,
            Project = project,
            Repository = _root,
            ResultSha = deliverySha,
            ResultRef = "refs/heads/task/" + id,
            CompletedAtUtc = _clock.GetUtcNow().AddHours(-1),
        });
        stack.Scanner.InvalidateCache();
        return folder;
    }

    private static void SettleReview(
        Stack stack, string id, string deliverySha, ReviewTerminalOutcome outcome, string suffix = "",
        string? resultRef = null)
    {
        var taskKey = TaskKey(stack, id);
        var run = stack.Authority.GetTaskProjection(taskKey).CurrentRunAttempt;
        if (run is null)
        {
            run = stack.Authority.AcquireRun(taskKey, "PROJ-001", null, "runner", "host", 600, "run-create-" + id).RunAttempt!;
            stack.Authority.SettleRun(new SettleRunAttemptRequest
            {
                Write = new AttemptWriteReference(run.AttemptId, run.LastFence, run.AuthorityEpoch, "run-complete-" + id),
                Outcome = "done",
                ResultSha = deliverySha,
            });
        }
        var key = id + suffix;
        var review = stack.Authority.CreateReviewAttempt(new CreateReviewAttemptRequest(
            taskKey, "PROJ-001", deliverySha, run.AttemptId, "requirements", "policy", [], "review-create-" + key,
            ResultRef: resultRef))
            .ReviewAttempt!;
        var claimed = stack.Authority.ClaimReview(review.AttemptId, "reviewer", "review-host", 600, "review-claim-" + key)
            .ReviewAttempt!;
        var settled = stack.Authority.SettleReview(new SettleReviewAttemptRequest(
            new AttemptWriteReference(claimed.AttemptId, claimed.LastFence, claimed.AuthorityEpoch, "review-settle-" + key),
            deliverySha,
            outcome));
        Assert.Equal(AttemptWriteStatus.Accepted, settled.Status);
    }

    private void AppendOrchestratorReissue(string jobId, int epoch = 0)
        => ReviewDecisionLog.Append(_root, new ReviewDecisionRecord(
            _clock.GetUtcNow().UtcDateTime, jobId, Project, ReviewDecisionKind.Reissue, "aspect block", "p", "r", "f")
        {
            AttemptEpoch = epoch,
        });

    private static bool HasActiveReview(Stack stack, string taskKey)
        => stack.Authority.GetTaskProjection(taskKey).ReviewAttempts
            .Any(attempt => attempt.State is AttemptLifecycleState.Pending or AttemptLifecycleState.Leased);

    private static string TaskKey(Stack stack, string id)
    {
        var job = stack.Scanner.FindJob(id, null)!;
        return job.Key ?? job.TaskKey;
    }

    private IReadOnlyList<TimelineEvent> Receipts(Stack stack, string id)
        => stack.Timeline.ReadAll(stack.Scanner.FindJob(id, _watchPath)!.FolderPath)
            .Where(entry => entry.Kind == TimelineEventKinds.OperatorSweepRoundStarted)
            .ToList();

    private static string Sha(char c) => new(c, 40);

    private static string RunGit(string workingDirectory, params string[] args)
    {
        var start = new System.Diagnostics.ProcessStartInfo("git")
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = System.Diagnostics.Process.Start(start)!;
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"git {string.Join(' ', args)} failed: {error}");
        return output.Trim();
    }

    private sealed record Stack(
        TaskScannerService Scanner,
        TimelineLog Timeline,
        AttemptAuthorityService Authority,
        FakeActions Actions,
        FakeGateFacts GateFacts,
        OperatorSweepService Service);

    private sealed class FakeActions : IOperatorSweepActions
    {
        public bool Refuse { get; set; }
        public List<OperatorSweepFixRound> FixRounds { get; } = [];
        public List<TaskInfo> GateContinuations { get; } = [];
        public List<OperatorSweepSalvageFacts> Salvages { get; } = [];

        public Task<OperatorSweepActionResult> OpenFixRoundAsync(TaskInfo job, OperatorSweepFixRound round, CancellationToken ct)
        {
            if (Refuse) return Task.FromResult(new OperatorSweepActionResult(false, "move refused"));
            FixRounds.Add(round);
            return Task.FromResult(new OperatorSweepActionResult(true, "fix round opened"));
        }

        public Task<OperatorSweepActionResult> ContinueGateFailureAsync(TaskInfo job, string subjectKey, CancellationToken ct)
        {
            GateContinuations.Add(job);
            return Task.FromResult(new OperatorSweepActionResult(true, "gate continuation queued"));
        }

        public Task<OperatorSweepActionResult> ContinueSalvageAsync(TaskInfo job, OperatorSweepSalvageFacts salvage, CancellationToken ct)
        {
            Salvages.Add(salvage);
            return Task.FromResult(new OperatorSweepActionResult(true, "salvage continued"));
        }
    }

    private sealed class FakeGateFacts : IOperatorSweepGateFacts
    {
        public bool Throw { get; set; }
        public HashSet<string> ThrowFor { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, OperatorSweepGateFailure> Failures { get; } = new(StringComparer.Ordinal);

        public OperatorSweepGateFailure? Read(TaskInfo job)
        {
            if (Throw || ThrowFor.Contains(job.Id)) throw new IOException("integration projection unavailable");
            return Failures.GetValueOrDefault(job.Id);
        }
    }

    private sealed class ScriptedRunner : IOperatorSweepRunner
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);
        public TaskCompletionSource<bool> ReachedThirdTick { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public OperatorSweepOptions Options { get; } =
            new(true, TimeSpan.FromMilliseconds(20), TimeSpan.Zero, CardRoundBudget.DefaultRoundsPerCard);

        public Task<OperatorSweepTickReport> RunOnceAsync(CancellationToken ct = default)
        {
            var call = Interlocked.Increment(ref _calls);
            if (call >= 3) ReachedThirdTick.TrySetResult(true);
            if (call == 1) throw new InvalidOperationException("first tick fails");
            return Task.FromResult(new OperatorSweepTickReport(default, default, 0, 0, 0, 0, 0,
                call == 2 ? "scanner unavailable" : null));
        }
    }
}
