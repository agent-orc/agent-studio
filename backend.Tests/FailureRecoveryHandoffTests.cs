using System.Text.Json;
using AgentStudio.Operator;
using AgentStudio.Security;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.Infrastructure.Persistence;
using AgentStudio.TeamMembers;
using AgentStudio.Pipeline;
using AgentStudio.Prompts;
using AgentStudio.Registry;
using AgentStudio.Runner;
using AgentStudio.Shared;
using AgentStudio.Tasks;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

public sealed class FailureRecoveryHandoffTests : IDisposable
{
    private const string Sha = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string Ref = "refs/heads/results/recovery";
    private const string Test = "Fixture.Tests.NamedFailure";
    private string _cardKey = string.Empty;
    private const string Actor = "fixture-operator";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "failure-recovery-" + Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 11, 27, 22, 30, 0, TimeSpan.Zero));
    private readonly IConfiguration _config;
    private readonly ProjectRecord _project;
    private readonly ProjectRegistry _registry;
    private readonly TaskScannerService _scanner;
    private readonly TaskMutationService _mutations;
    private readonly TaskStateMachine _states;
    private readonly TaskFailureContinuationService _continuations;
    private readonly ReportContentReviewService _reviews;
    private readonly PostMergeRunStore _postMerge;
    private readonly PostMergeIncidentService _guardian;
    private readonly LineGuardianStore _guardianStore;
    private readonly AttemptAuthorityService _attempts = new(NullLogger<AttemptAuthorityService>.Instance);
    private readonly OperatorCoordinationStore _attention;
    private readonly BatchGateStore _batch;
    private readonly TimelineLog _timeline = new(NullLogger<TimelineLog>.Instance);
    private readonly IntegrationLeaseService _integration = new(NullLogger<IntegrationLeaseService>.Instance);
    private OperatorFamilyScope Scope => new(_project.WorkspaceId, _project.Id);
    private int _reviewCalls;
    private CancellationTokenSource? _interrupt;

    public FailureRecoveryHandoffTests()
    {
        var path = Path.Combine(_root, "recovery");
        Directory.CreateDirectory(path);
        _config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskRepository"] = _root,
            ["WatchPaths:0:Name"] = "recovery",
            ["WatchPaths:0:Path"] = path,
            ["WatchPaths:0:RootPath"] = path,
        }).Build();
        _registry = new(_config, NullLogger<ProjectRegistry>.Instance);
        _project = _registry.EnsureProjectForStorage(path, "recovery", DefaultWorkspace.Id, _clock);
        _scanner = new(_config, NullLogger<TaskScannerService>.Instance,
            new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, _config));
        _mutations = new(_scanner, new ClientIdentityStore(_config, NullLogger<ClientIdentityStore>.Instance), _registry,
            new TaskChangeNotifier(NullLogger<TaskChangeNotifier>.Instance), NullLogger<TaskMutationService>.Instance, _timeline);
        _states = new(_scanner, NullLogger<TaskStateMachine>.Instance, timeline: _timeline);
        var settings = new ProjectSettingsService(NullLogger<ProjectSettingsService>.Instance, _config);
        var prompts = new RuntimePromptService(_config, NullLogger<RuntimePromptService>.Instance);
        var runner = new TaskRunnerService(_config, NullLogger<TaskRunnerService>.Instance, _scanner, _states, _mutations,
            sessions: null!, router: null!, contextUsageParser: null!, summaryService: null!, prompts,
            transitions: null!, settings, quotaService: null!, quotaCaps: null!, chatLog: null!, orchestratorLog: null!,
            orchestratorRunner: null!, orchestratorSessions: null!, globalOrchestrator: null!, git: null!,
            pickupFailures: null!, infraBreaker: null!, taskAccess: null!, timeline: _timeline, attemptAuthority: _attempts);
        _continuations = new(_scanner, null!, null!, null!, runner, _timeline);
        var aspects = new AspectRunnerService(prompts, NullLogger<AspectRunnerService>.Instance)
        {
            VerdictRetryBackoff = _ => TimeSpan.Zero,
            CliRunner = (_, _, _, _, _, _) =>
            {
                if (_interrupt is { } stop) { _interrupt = null; stop.Cancel(); stop.Token.ThrowIfCancellationRequested(); }
                _reviewCalls++;
                return Task.FromResult("""
                    Checked results/report.html.
                    [[ASPECT_VERDICT: status=pass; summary=Report answers the brief; evidence_checked=results/report.html; missing=none]]
                    [[TASK_DONE]]
                    """);
            },
        };
        _reviews = new(aspects, _config, settings, _attempts, _timeline);
        _attention = new(_config, _clock);
        _batch = new(Path.Combine(_root, "batch"));
        _postMerge = new(Path.Combine(_root, "post-merge"));
        _guardianStore = new(Path.Combine(_root, "guardian"));
        _guardian = new(_postMerge, _mutations, _scanner, _states, _clock,
            NullLogger<PostMergeIncidentService>.Instance, guardian: _guardianStore, attempts: _attempts);
    }

    [Fact]
    public async Task Attention_conflict_preserves_the_report_and_a_current_receipt_reviews_it_once()
    {
        var card = SetupCard(TaskModes.Research);
        var report = Path.Combine(card.FolderPath, "results", "report.html");
        Directory.CreateDirectory(Path.GetDirectoryName(report)!);
        const string content = "<html><body><h1>Recovery evidence</h1><p>The lease renews.</p></body></html>";
        File.WriteAllText(report, content);
        var run = Acquire(card);
        Settle(run);
        var observed = Request(card, run, FailureRecoveryKind.ReportReview, run.AttemptId);
        Assert.NotNull(_attention.Acquire(card.TaskKey, "other-operator", owner: true));

        var conflict = await Handoff().ObserveAsync(Scope, observed, Actor, default);
        Assert.Equal("attention-lease-required", conflict.Reason);
        Assert.Equal(conflict, await Handoff().ObserveAsync(Scope, observed, Actor, default));
        Assert.Equal(0, _reviewCalls);

        Assert.NotNull(_attention.Acquire(card.TaskKey, Actor, owner: true));
        var reviewed = await Handoff().ObserveAsync(Scope, observed with { Receipt = "review-retry" }, Actor, default);
        Assert.True(reviewed.Status == "reviewed", reviewed.Reason);
        Assert.Equal(conflict.Key, reviewed.Key);
        Assert.Equal(reviewed, await Handoff().ObserveAsync(Scope, observed, Actor, default));
        Assert.Equal(1, _reviewCalls);
        Assert.Equal(content, File.ReadAllText(report));
        Assert.Equal(TaskStates.HumanReview, Current().State);
        Assert.Null(Current().PendingIntent);
    }

    [Fact]
    public async Task Named_red_links_the_guardian_repair_and_withdrawal_requests_owner_compensation()
    {
        var card = SetupCard(TaskModes.Coding);
        var run = Acquire(card);
        Settle(run);
        var at = _clock.GetUtcNow();
        var red = new PostMergeRunRecord("red-receipt", _project.Id, "window", Sha, null, at, at, 1,
            ["dotnet test"], [new("dotnet test", 1, false, "Named assertion failed.", [Test])], "red", at, at,
            Failure: new("red", [Test], "Named assertion failed.", [], [], null, false, false));
        _postMerge.Record(_project.Id, red with { Status = "running", FinishedAtUtc = null });
        _postMerge.Record(_project.Id, red);
        _guardian.Apply(_project, red);
        var repair = Assert.Single(_postMerge.Read(_project.Id).Incidents!).RepairCardId;
        var request = Request(card, run, FailureRecoveryKind.DevelopRed, red.Id);

        var missing = await Handoff().ObserveAsync(Scope, request with { Evidence = request.Evidence with { Test = null } }, Actor, default);
        Assert.Equal("evidence-requested", missing.Status);
        var linked = await Handoff().ObserveAsync(Scope, request with { Receipt = "named-receipt" }, Actor, default);
        Assert.Equal("repair-linked", linked.Status);
        Assert.Equal(repair, linked.Reference);
        Assert.Equal(linked, await Handoff().ObserveAsync(Scope, request, Actor, default));
        Assert.Equal(2, _scanner.ScanAllJobs().Count);
        var withdrawn = Handoff().Withdraw(Scope, linked.Key);
        Assert.Equal("compensation-requested", withdrawn.Status);
        Assert.Equal(withdrawn, Handoff().Withdraw(Scope, linked.Key));
        var handoff = Assert.Single(_guardianStore.Read(_project.Id).RecoveryHandoffs);
        Assert.Equal("REC-2", handoff.Dependency);
        Assert.Equal(red.Id, handoff.EvidenceRun);
        Assert.Equal(repair, _scanner.FindJob(repair, _project.StorageLocation)!.Id);
        Assert.Single(_guardianStore.Read(_project.Id).OwnerItems);
    }

    [Fact]
    public async Task A_confirmed_red_without_a_repair_creates_one_scoped_draft()
    {
        var card = SetupCard(TaskModes.Coding);
        var run = Acquire(card);
        Settle(run);
        var at = _clock.GetUtcNow();
        var red = new PostMergeRunRecord("typed-red", _project.Id, "window", Sha, null, at, at, 1,
            ["dotnet test"], [new("dotnet test", 1, false, "Named assertion failed.", [Test])], "red", at, at)
        {
            TestVerdicts = [new(Test, "suite", "base",
                [new(PostMergeRunPhases.Repeat, PostMergeTestResults.Fail, 10, Sha)], "regression")],
        };
        _postMerge.Record(_project.Id, red with { Status = "running", FinishedAtUtc = null });
        Assert.NotNull(_postMerge.Record(_project.Id, red));
        _guardianStore.Evaluate(_project.Id, red, new(Test, "suite", RedTestCategory.Base),
            new(RedTestClassification.Regression, null, []), at);

        var request = Request(card, run, FailureRecoveryKind.DevelopRed, red.Id);
        var linked = await Handoff().ObserveAsync(Scope, request, Actor, default);
        Assert.Equal("repair-linked", linked.Status);
        Assert.Equal(linked, await Handoff().ObserveAsync(Scope, request with { Receipt = "same-red-again" }, Actor, default));
        var draft = _scanner.FindJob(linked.Reference!, _project.StorageLocation)!;
        Assert.Equal(TaskStates.Preparation, draft.State);
        var prompt = File.ReadAllText(Path.Combine(draft.FolderPath, "prompt.md"));
        Assert.Contains(Test, prompt);
        Assert.Contains("dotnet test", prompt);
        Assert.Contains(Sha, prompt);
        Assert.Equal("withdrawn", Handoff().Withdraw(Scope, linked.Key).Status);
        Assert.Equal(TaskStates.Preparation, _scanner.FindJob(draft.Id, _project.StorageLocation)!.State);
        Assert.Equal(2, _scanner.ScanAllJobs().Count);
    }

    [Fact]
    public async Task Pending_feedback_can_be_withdrawn_before_settlement()
    {
        var card = SetupCard(TaskModes.Coding);
        var run = Acquire(card);
        var request = Request(card, run, FailureRecoveryKind.Coding, Ref);
        var pending = await Handoff().ObserveAsync(Scope, request, Actor, default);
        var withdrawn = Handoff().Withdraw(Scope, pending.Key);
        Settle(run);
        Assert.Equal("withdrawn", withdrawn.Status);
        Assert.Equal(withdrawn, await Handoff().ObserveAsync(Scope, request, Actor, default));
        Assert.Null(Current().PendingIntent);
    }

    [Fact]
    public async Task Deferred_coding_feedback_queues_once_after_settlement_and_reconciles_after_restart()
    {
        var card = SetupCard(TaskModes.Coding);
        var run = Acquire(card);
        var request = Request(card, run, FailureRecoveryKind.Coding, Ref);
        var originalBrief = File.ReadAllText(Path.Combine(card.FolderPath, "prompt.md"));
        var pending = await Handoff().ObserveAsync(Scope, request, Actor, default);
        Assert.Equal("waiting-for-settlement", pending.Status);
        Assert.Null(Current().PendingIntent);
        Settle(run);
        ReviewSubjectStore.Write(card.FolderPath, new()
        {
            TaskKey = _cardKey, RunAttemptId = run.AttemptId, AttemptChainId = "chain",
            ResultSha = Sha, ImmutableResultRef = Ref, ResultRef = Ref, CompletedAtUtc = _clock.GetUtcNow(),
        });
        SessionContinuationLedgerStore.Append(card.FolderPath, new(run.AttemptId, _cardKey, "codex", "repo", "worktree",
            "task", Ref, Sha, "host|clean", null, "fixture-session", "fresh-run", null, false, 0,
            null, null, null, null, 2, _clock.GetUtcNow().UtcDateTime, Model: card.Model, ThinkingLevel: card.ThinkingLevel));
        var ready = await Handoff().ObserveAsync(Scope, request, Actor, default);
        Assert.Equal("awaiting-admission", ready.Status);
        Assert.Equal(pending.Key, ready.Key);
        var handler = Handoff();
        var arguments = JsonSerializer.SerializeToElement(new { card = _cardKey, evidenceRevision = ready.Key });
        var facts = (await handler.ReadAsync(Scope, arguments, default))!;
        Assert.True(facts.LeaseCurrent);
        var attention = _attention.Acquire(card.TaskKey, Actor, owner: true);
        var permit = new OperatorAdmissionPermit(Guid.NewGuid(), handler.Family, Scope, OperatorOperationIds.CardSteer,
            OperatorTier.T1, Guid.NewGuid(), 1, 2, "facts", ready.Generation, arguments, new(Actor, null),
            facts, attention, 1, _clock.GetUtcNow().AddMinutes(5), null, null, null, null, "none", "digest");
        var command = new OperatorKeyedCommand("fixture-diagnostic-write", permit, facts, false, null, Actor);
        var result = await handler.ApplyAsync(command, (write, ct) => write((mutate, _) => mutate(), ct), default);
        Assert.True(result.Status == OperatorKeyedStatus.Applied,
            $"Observed {result.Status} ({result.Refusal}) in {Current().State} with pending intent {Current().PendingIntent?.IntentId}.");
        Assert.Equal(result, await Handoff().ReconcileAsync(command, default));
        var queued = Current();
        Assert.Equal(TaskStates.Ready, queued.State);
        Assert.Equal(command.WriteKey, queued.PendingIntent?.IntentId);
        Assert.Contains(Test, queued.PendingIntent!.Prompt);
        Assert.Equal(originalBrief, File.ReadAllText(Path.Combine(queued.FolderPath, "prompt.md")));
        Assert.Equal(card.Model, queued.Model);
        Assert.Equal(card.ThinkingLevel, queued.ThinkingLevel);
        Assert.Equal("queued", (await Handoff().ObserveAsync(Scope, request, Actor, default)).Status);
        Assert.Equal(1, CardRoundBudget.CountRoundsUsed([], _timeline.ReadAll(queued.FolderPath), queued.Id));
    }

    [Fact]
    public async Task An_interrupted_review_dispatch_is_started_again_by_the_same_key()
    {
        var card = SetupCard(TaskModes.Research);
        var report = Path.Combine(card.FolderPath, "results", "report.html");
        Directory.CreateDirectory(Path.GetDirectoryName(report)!);
        File.WriteAllText(report, "<html><body><h1>Recovery evidence</h1><p>Retained.</p></body></html>");
        var run = Acquire(card);
        Settle(run);
        var observed = Request(card, run, FailureRecoveryKind.ReportReview, run.AttemptId);
        Assert.NotNull(_attention.Acquire(card.TaskKey, Actor, owner: true));
        using var restart = new CancellationTokenSource();
        _interrupt = restart;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Handoff().ObserveAsync(Scope, observed, Actor, restart.Token));
        Assert.Equal(0, _reviewCalls);
        var reviewed = await Handoff().ObserveAsync(Scope, observed, Actor, default);
        Assert.True(reviewed.Status == "reviewed", reviewed.Reason);
        Assert.Equal(1, _reviewCalls);
    }

    [Fact]
    public async Task A_passing_test_with_an_open_repair_is_not_a_confirmed_red()
    {
        var card = SetupCard(TaskModes.Coding);
        var run = Acquire(card);
        Settle(run);
        var at = _clock.GetUtcNow();
        var first = new PostMergeRunRecord("first-red", _project.Id, "window", Sha, null, at, at, 1,
            ["dotnet test"], [new("dotnet test", 1, false, "Named assertion failed.", [Test])], "red", at, at,
            Failure: new("red", [Test], "Named assertion failed.", [], [], null, false, false));
        _postMerge.Record(_project.Id, first with { Status = "running", FinishedAtUtc = null });
        _postMerge.Record(_project.Id, first);
        _guardian.Apply(_project, first);
        Assert.Single(_postMerge.Read(_project.Id).Incidents!);
        const string other = "Fixture.Tests.OtherFailure";
        var second = new PostMergeRunRecord("other-red", _project.Id, "window", Sha, null, at, at, 1,
            ["dotnet test"], [new("dotnet test", 1, false, "Other assertion failed.", [other])], "red", at, at,
            Failure: new("red", [other], "Other assertion failed.", [], [], null, false, false))
        {
            TestVerdicts = [new(Test, "suite", "base", [new(PostMergeRunPhases.Repeat, PostMergeTestResults.Pass, 10, Sha)], "flaky")],
        };
        _postMerge.Record(_project.Id, second with { Status = "running", FinishedAtUtc = null });
        _postMerge.Record(_project.Id, second);

        var receipt = await Handoff().ObserveAsync(Scope, Request(card, run, FailureRecoveryKind.DevelopRed, second.Id), Actor, default);
        Assert.Equal("evidence-requested", receipt.Status);
    }

    [Fact]
    public void Active_recovery_keeps_ownership_after_the_repeat_threshold()
    {
        var facts = new FailureRecoveryFacts(FailureRecoveryKind.Coding, 5, true, RecoveryOwned: true, false, false, false,
            false, false, false, false);
        Assert.Equal(FailureRecoveryAction.LinkOwner, FailureRecoveryPolicy.Decide(facts));
        Assert.Equal(FailureRecoveryAction.Escalate, FailureRecoveryPolicy.Decide(facts with { RecoveryOwned = false }));
    }

    [Theory]
    [InlineData(FailureRecoveryKind.Conflict, 2)]
    [InlineData(FailureRecoveryKind.Coding, 3)]
    public async Task Distinct_unchanged_receipts_escalate_once(FailureRecoveryKind kind, int limit)
    {
        var card = SetupCard(TaskModes.Coding);
        var run = Acquire(card);
        var request = Request(card, run, kind, Ref);
        var first = await Handoff().ObserveAsync(Scope, request, Actor, default);
        Assert.Equal(first, await Handoff().ObserveAsync(Scope, request, Actor, default));
        for (var index = 2; index < limit; index++)
            Assert.NotEqual("escalated", (await Handoff().ObserveAsync(Scope, request with { Receipt = $"receipt-{index}" }, Actor, default)).Status);
        var last = await Handoff().ObserveAsync(Scope, request with { Receipt = $"receipt-{limit}" }, Actor, default);
        Assert.Equal("escalated", last.Status);
        Assert.Equal(last, await Handoff().ObserveAsync(Scope, request with { Receipt = "another-receipt" }, Actor, default));
        Assert.Null(Current().PendingIntent);
    }

    private FailureRecoveryHandoff Handoff() => new(new(_config, new AtomicJsonFileWriter()), _scanner, _registry,
        _continuations, _mutations, _reviews, _guardian, _attempts, new(_batch), new(_batch), _integration, _attention,
        _timeline, _config, _clock, NullLogger<FailureRecoveryHandoff>.Instance, new(_config), LaneMutexRegistry.NullSingleton);

    private TaskInfo SetupCard(string mode)
    {
        var id = _mutations.CreateJob(new AgentStudio.Shared.CreateTaskRequest
        {
            Id = "recovery-task", Project = _project.Id, Title = "Fixture recovery", TargetState = TaskStates.Preparation,
            Mode = mode, CliType = "codex", Model = "gpt-6.2-sol", ThinkingLevel = "medium",
            PromptMarkdown = "# Fixture brief\n\nRetain the delivery evidence.\n",
        });
        Assert.NotNull(id);
        var created = _scanner.FindJob(id, _project.StorageLocation)!;
        _cardKey = TaskIdentity.AuthorityKey(created);
        Assert.Equal(MoveJobStatus.Success, _states.MoveJob(id, TaskStates.HumanReview, _project.StorageLocation).Status);
        return Current();
    }

    private TaskInfo Current() => _scanner.FindJob(_cardKey, _project.StorageLocation)!;

    private RunAttemptDto Acquire(TaskInfo card) => _attempts.AcquireRun(TaskIdentity.AuthorityKey(card), _project.Id, null,
        "fixture-runner", "fixture-host", 600, "claim", briefVersion: BriefVersionStore.ReadCurrent(card.FolderPath)).RunAttempt!;

    private void Settle(RunAttemptDto run) => Assert.Equal(AttemptWriteStatus.Accepted,
        _attempts.SettleRun(new SettleRunAttemptRequest
        {
            Write = new(run.AttemptId, run.LastFence, run.AuthorityEpoch, "settle"),
            Outcome = "done", ResultSha = Sha,
        }).Status);

    private static FailureRecoveryRequest Request(TaskInfo card, RunAttemptDto run, FailureRecoveryKind kind, string result) =>
        new(TaskIdentity.AuthorityKey(card), run.AttemptId, BriefVersionStore.ReadCurrent(card.FolderPath), "same-failure", "first-receipt",
            kind, new(Sha, "dotnet test", Test, "Named assertion failed.", null, "standard", result, "confirmed", "REC-2"),
            "Which input makes the named assertion fail?");

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
