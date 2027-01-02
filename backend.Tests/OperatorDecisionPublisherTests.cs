using AgentStudio.DecisionRecords;
using System.Threading.Channels;
using AgentStudio.Operator;
using AgentStudio.Pipeline;
using AgentStudio.Runner;
using AgentStudio.Security;
using AgentStudio.Shared;
using AgentStudio.Watcher;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// OP-2 acceptance on the real stores: each event type is
/// published by the running publisher loop within 10 seconds of the fact it
/// reports, once, on a controlled clock.
/// </summary>
public sealed class OperatorDecisionPublisherTests : IDisposable
{
    private const string Sha = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "operator-decision-publisher-" + Guid.NewGuid().ToString("N"));
    private readonly PublisherClock _clock = new(DateTimeOffset.Parse("2026-11-04T09:00:00Z"));
    private readonly OperatorDecisionOptions _options = new(
        TimeSpan.FromSeconds(5), TimeSpan.FromHours(24), TimeSpan.FromSeconds(90), TimeSpan.FromSeconds(15));
    private TaskInfo[]? _tasks = [];
    private ReviewInfrastructureRetryDue[] _scheduledRetries = [];

    [Fact]
    public async Task Published_request_is_resolved_on_the_same_record_after_restart()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["TaskRepository"] = _root }).Build();
        var records = new StudioDecisionStore(config,
            new ProjectRegistry(config, NullLogger<ProjectRegistry>.Instance));
        var folder = Path.Combine(_root, "operator");
        var log = new OperatorDecisionLog(folder, _options.Retention, _clock, decisions: records);
        var source = new OperatorTaskFactSource(() => _tasks, _ => null);
        OperatorDecisionPublisher Publisher(OperatorDecisionLog sink) =>
            new(sink, [source], _options, _clock, NullLogger<OperatorDecisionPublisher>.Instance);

        _tasks = [Card("A-1", TaskStates.HumanReview, _clock.GetUtcNow().UtcDateTime)];
        using var publisher = Publisher(log);
        var item = Assert.Single(await publisher.SweepOnceAsync());
        Assert.NotNull(item.DecisionId);
        Assert.Equal(StudioDecisionStatuses.Open, records.Read(item.DecisionId)!.Status);

        _tasks = [];
        var restarted = new OperatorDecisionLog(folder, _options.Retention, _clock, decisions: records);
        using var resumed = Publisher(restarted);
        Assert.Empty(await resumed.SweepOnceAsync());
        var record = records.Read(item.DecisionId)!;
        Assert.Equal(StudioDecisionStatuses.Decided, record.Status);
        Assert.Equal(["requested", "resolved"], record.Timeline.Select(step => step.Kind));
    }

    [Fact]
    public async Task Each_event_type_follows_its_fact_within_ten_seconds_and_only_once()
    {
        var log = new OperatorDecisionLog(Path.Combine(_root, "operator"), _options.Retention, _clock);
        var cases = new WatcherCaseStore(NullLogger<WatcherCaseStore>.Instance);
        var batches = new BatchGateStore(Path.Combine(_root, "batch-gates"));
        var pushes = new BatchIntegrationReservationService(Path.Combine(_root, "pushes"), _clock, TimeSpan.FromMinutes(3));
        var limits = new ProviderLimitRegistry();
        var gateHost = new GateHostOutageMonitor(_clock, unreachableAfter: 1);
        var leases = new WatcherLeaseService(Path.Combine(_root, "operator"), _options, log,
            new ControlPlaneAuditLog(Path.Combine(_root, "security"), _clock), _clock);
        var security = new AccessSecurityStore(new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["TaskRepository"] = _root,
                ["Secrets:KeyFile"] = Path.Combine(_root, "security", "test.kek"),
            }).Build(), NullLogger<AccessSecurityStore>.Instance, _clock);
        using var publisher = new OperatorDecisionPublisher(log,
            [
                new OperatorTaskFactSource(() => _tasks,
                    task => task.Id == "A-6" ? new QuotaFallbackStatus("codex", "fallback-model", "primary exhausted") : null),
                new OperatorWatcherCaseFactSource(cases, _root),
                new OperatorBatchGateFactSource(batches),
                new OperatorPendingPushFactSource(pushes, jobId => jobId == "job-8" ? "A-8" : null),
                new OperatorBlockedPublicationFactSource(() => _tasks, task => task.Id == "A-7"
                    ? new PipelineStepExecution
                    {
                        StepId = PipelineCatalogue.MergeIntoDevelopStepId, Status = PipelineStepStatus.Failed,
                        Verdict = "error", FailureCode = AcceptedIntegrationFailureCodes.IntegrationPushBlocked,
                        Reason = "Publication failed (remote-rejected); origin moved.",
                        CompletedAt = task.EnteredLaneAt,
                    }
                    : null),
                new OperatorProviderLimitFactSource(limits),
                new OperatorGateHostFactSource(gateHost, batches),
                new OperatorApprovalFactSource(security),
                new OperatorReviewRetryFactSource(() => _scheduledRetries, () => false,
                    new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                        { ["Runner:ReviewInfrastructureRetry:Enabled"] = "false" }).Build()),
            ],
            _options, _clock, NullLogger<OperatorDecisionPublisher>.Instance);

        // The push turns overdue at the batch gate's own 3-minute alert, two
        // seconds after the other facts below.
        pushes.MarkPushPending("alpha", "job-8", Sha);
        _clock.Advance(TimeSpan.FromMinutes(3) - TimeSpan.FromSeconds(2));
        await publisher.StartAsync(CancellationToken.None);
        await _clock.WaitForTimerAsync();
        Assert.Equal(0, log.Head);

        var factTime = _clock.GetUtcNow().UtcDateTime;
        var expected = new Dictionary<string, DateTime>(StringComparer.Ordinal);
        // This fixture registers a subset of sources. Acceptance candidates
        // are published by the acceptance observer and covered in the
        // acceptance integration round trips.
        // IntegrationConflictRecoveryTests covers the conflict-hold source and
        // DistributionRoundTests the quota distribution signals. TeamGrantDurationTests
        // covers the ending team rights and TeamStandstillTests the team that stands still.
        // PageSpeedTests covers the page that becomes too slow.
        var seededTypes = OperatorDecisionTypes.All
            .Where(type => type != OperatorDecisionTypes.DeployCompleted
                && type != OperatorDecisionTypes.PageTooSlow
                && type != OperatorDecisionTypes.AcceptanceCandidateChanged
                && type != OperatorDecisionTypes.EnvironmentIncidentOpen
                && type != OperatorDecisionTypes.ElevationRateEnded
                && type != OperatorDecisionTypes.AuditAlert
                && type != OperatorDecisionTypes.HostModelUnavailable
                && type != OperatorDecisionTypes.HostDiskPressure
                && type != OperatorDecisionTypes.WardenHandoff
                && type != OperatorDecisionTypes.ReviewHostDrift
                && type != OperatorDecisionTypes.ServerCheckoutBehind
                && type != OperatorDecisionTypes.ServerCheckoutDamaged
                && type != OperatorDecisionTypes.PostMergeRunsMissing
                && type != OperatorDecisionTypes.PostMergeRedIncident
                && type != OperatorDecisionTypes.IntegrationConflictHold
                && type != OperatorDecisionTypes.CapacityUnderused
                && type != OperatorDecisionTypes.ChainHeadHolding
                && type != OperatorDecisionTypes.ReleasePending
                && type != OperatorDecisionTypes.TeamRightsEnding
                && type != OperatorDecisionTypes.TeamStandstill
                && type != OperatorDecisionTypes.ProviderSignInRequired
                && type != OperatorDecisionTypes.OverlapStarved
                && type != OperatorDecisionTypes.BatchRunningWithoutGate
                && type != OperatorDecisionTypes.QuotaResetHeadroom
                && type != OperatorDecisionTypes.QuotaNearLimit)
            .ToArray();
        foreach (var type in seededTypes) expected[type] = factTime;
        expected[OperatorDecisionTypes.PushPendingOverdue] = factTime.AddSeconds(2);
        _tasks =
        [
            Card("A-1", TaskStates.Escalated, factTime),
            Card("A-2", TaskStates.HumanReview, factTime),
            Card("A-3", TaskStates.Preparation, factTime) with
            {
                Kind = TaskKinds.Decision, Decision = new DecisionContent { Question = "Which store?" },
            },
            Card("A-5", TaskStates.Ready, factTime) with
            {
                QuotaWait = new QuotaWaitStatus("claude", factTime, factTime.AddHours(2), 30, "weekly limit"),
            },
            Card("A-6", TaskStates.Progress, factTime),
            Card("A-7", TaskStates.AutoReview, factTime),
        ];
        _scheduledRetries = [new ReviewInfrastructureRetryDue(
            "review-A-11", "A-11", 1, 3, "host unavailable", factTime.AddMinutes(1))];
        var (approval, created) = security.RequestOperatorApproval(new OperatorApprovalRequestFacts(
            "agent", "session", "operator-agent:agent/session:session", "human:owner",
            OperatorOperationCatalog.Find(OperatorOperationIds.DataDelete)!, "DELETE", "/api/tasks/alpha-card",
            "?project=alpha", null, "sha256:aa", "project:alpha/task:alpha-card",
            OperatorInstructionSources.OwnerChat, "Remove the duplicate card"));
        Assert.True(created);
        cases.Save(_root, Case("host-offline", factTime));
        cases.Save(_root, Case("idle-capacity", factTime));
        cases.Save(_root, Case("batch-gate-stuck", factTime));
        var parent = Close(batches, null, "A-9", "A-10");
        BatchGateStates.Reach(batches, new BatchGateState(parent.BatchId, parent.MembershipDigest, BatchPhase.Red, null, 1,
            _clock.GetUtcNow(), "deterministic suite red"));
        Close(batches, parent.BatchId, "A-9");
        // AGT-3681: a manifest a different binary wrote, cut off mid-record.
        Directory.CreateDirectory(batches.BatchDirectory("stale"));
        File.WriteAllText(Path.Combine(batches.BatchDirectory("stale"), "manifest.json"),
            "{\"batchId\":\"stale\",\"scope\":{\"project\":\"alpha\",\"repo");
        limits.Record(new ProviderLimitStatus("claude", factTime, factTime.AddHours(1), "rate limited", true));
        gateHost.TransportFailed("ssh: connect to host 172.30.83.1 port 12222: Connection refused");
        Assert.Equal(WatcherLeaseOutcome.Granted, leases.Acquire("service-account:watcher", new WatcherLeaseRequest("laptop")).Outcome);

        _clock.Advance(_options.SweepInterval);
        await _clock.WaitForTimerAsync();

        var events = log.Read(0, 1000, _ => true).Events;
        Assert.Equal(seededTypes.Order(StringComparer.Ordinal), events.Select(item => item.Type).Order(StringComparer.Ordinal));
        foreach (var item in events)
            Assert.InRange(item.Time - expected[item.Type], TimeSpan.Zero, Limit);
        Assert.Equal("A-8", events.Single(item => item.Type == OperatorDecisionTypes.PushPendingOverdue).CardKey);
        Assert.Equal("A-7", events.Single(item => item.Type == OperatorDecisionTypes.PushBlocked).CardKey);
        Assert.Equal(["A-11"], events.Single(item => item.Type == OperatorDecisionTypes.ReviewRetrySchedulerStalled).Cards);
        Assert.Equal($"{OperatorDecisionTypes.OperatorApprovalPending}|{approval.Id}",
            events.Single(item => item.Type == OperatorDecisionTypes.OperatorApprovalPending).Fact);

        // Facts that last are not published again by later sweeps.
        var head = log.Head;
        _clock.Advance(_options.SweepInterval);
        await _clock.WaitForTimerAsync();
        Assert.Equal(head, log.Head);
        await publisher.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task A_restarted_publisher_does_not_publish_a_lasting_fact_again()
    {
        _tasks = [Card("A-1", TaskStates.Escalated, _clock.GetUtcNow().UtcDateTime)];
        var folder = Path.Combine(_root, "operator");
        var first = Publisher(new OperatorDecisionLog(folder, _options.Retention, _clock));
        Assert.Single(await first.SweepOnceAsync());

        var log = new OperatorDecisionLog(folder, _options.Retention, _clock);
        var restarted = Publisher(log);
        Assert.Empty(await restarted.SweepOnceAsync());
        Assert.Equal(1, log.Head);
    }

    [Fact]
    public async Task A_failing_source_publishes_nothing_twice_and_does_not_stop_the_others()
    {
        _tasks = [Card("A-1", TaskStates.Escalated, _clock.GetUtcNow().UtcDateTime)];
        var flaky = new FlakySource();
        var publisher = Publisher(new OperatorDecisionLog(null, _options.Retention, _clock), flaky);

        Assert.Equal(2, (await publisher.SweepOnceAsync()).Count);
        flaky.Fail = true;
        _tasks = [.. _tasks!, Card("A-2", TaskStates.HumanReview, _clock.GetUtcNow().UtcDateTime)];
        Assert.Equal([OperatorDecisionTypes.HumanReviewReady], (await publisher.SweepOnceAsync()).Select(item => item.Type));
        flaky.Fail = false;
        Assert.Empty(await publisher.SweepOnceAsync());
    }

    [Fact]
    public async Task An_unpublished_task_index_keeps_the_published_card_facts_and_reads_no_empty_board()
    {
        _tasks = [Card("A-1", TaskStates.Escalated, _clock.GetUtcNow().UtcDateTime)];
        var publisher = Publisher(new OperatorDecisionLog(null, _options.Retention, _clock));
        Assert.Single(await publisher.SweepOnceAsync());

        // A restarted index has no publication yet: the sweep reads nothing
        // and must not forget A-1, or the next publication repeats it.
        _tasks = null;
        Assert.Empty(await publisher.SweepOnceAsync());
        _tasks = [Card("A-1", TaskStates.Escalated, _clock.GetUtcNow().UtcDateTime)];
        Assert.Empty(await publisher.SweepOnceAsync());
    }

    [Fact]
    public async Task A_source_without_a_read_yet_keeps_the_current_facts_of_another_source_of_its_type()
    {
        // AGT-4804: before the first index publication the archive-request
        // source reads nothing; the other approval source of its type still shows.
        _tasks = [];
        var pending = new FlakySource { Type = OperatorDecisionTypes.OperatorApprovalPending, Key = "approval-1" };
        var unread = new FlakySource { Type = OperatorDecisionTypes.OperatorApprovalPending, Key = "archive-1", Unread = true };
        var publisher = Publisher(new OperatorDecisionLog(null, _options.Retention, _clock), pending, unread);
        string[] approval = ["operator-approval.pending|approval-1"], archive = ["operator-approval.pending|archive-1"];

        Assert.Equal(approval, (await publisher.SweepOnceAsync()).Select(item => item.Fact));
        Assert.Equal(approval, (await publisher.CurrentFactsAsync()).Select(fact => fact.Key));

        unread.Unread = false;
        _clock.Advance(_options.SweepInterval);
        Assert.Equal(archive, (await publisher.SweepOnceAsync()).Select(item => item.Fact));
        unread.Unread = true;
        _clock.Advance(_options.SweepInterval);
        Assert.Empty(await publisher.SweepOnceAsync());
        Assert.Equal([.. approval, .. archive], (await publisher.CurrentFactsAsync()).Select(fact => fact.Key));
    }

    private OperatorDecisionPublisher Publisher(OperatorDecisionLog log, params IOperatorDecisionFactSource[] more)
        => new(log, [new OperatorTaskFactSource(() => _tasks, _ => null), .. more], _options, _clock,
            NullLogger<OperatorDecisionPublisher>.Instance);

    private static TaskInfo Card(string key, string state, DateTime at) => new()
    {
        Id = key, Key = key, ProjectName = "alpha", State = state, EnteredLaneAt = at, CreatedAt = at,
    };

    private static WatcherCase Case(string kind, DateTime since) => new()
    {
        Id = "WCH-" + kind, Fingerprint = "silence-alpha-" + kind, DetectorClass = WatcherDetectorClasses.Silence,
        Project = "alpha", Subject = "host:h1:coding", SinceUtc = since, FirstSeenUtc = since, LastSeenUtc = since,
        LastSummary = kind + " observed", LastDetails = new Dictionary<string, string> { ["stallKind"] = kind },
    };

    [Fact]
    public void Reformed_red_batch_stays_closed_after_its_successor_settles()
    {
        var store = new BatchGateStore(Path.Combine(_root, "batches"));
        var parent = Close(store, null, "A-1");
        var source = new OperatorBatchGateFactSource(store);
        BatchGateStates.Reach(store, new(parent.BatchId, parent.MembershipDigest, BatchPhase.Red, null, 1,
            _clock.GetUtcNow(), "gate red"));
        Assert.Single(source.Collect(_clock.GetUtcNow().UtcDateTime)!);
        var successor = parent with { BatchId = "replacement", ReformedFromBatchId = parent.BatchId };
        store.CloseManifest(successor);
        BatchGateStates.Reach(store, new(successor.BatchId, successor.MembershipDigest, BatchPhase.Abandoned, null,
            1, _clock.GetUtcNow(), "released"));
        Assert.Empty(source.Collect(_clock.GetUtcNow().UtcDateTime)!);
        Assert.Empty(source.Collect(_clock.GetUtcNow().UtcDateTime)!);
    }

    private BatchGateManifest Close(BatchGateStore store, string? parent, params string[] keys)
    {
        var scope = new BatchGateScope("alpha", "repo", "develop", "full", "digest", "v1");
        var members = keys.Select((key, index) => new BatchGateSubject(key, "alpha", "repo", "develop", "full", "digest", "v1",
            "refs/heads/result", Sha, "run-1", 1, 1, Sha, true, true, true, true, false, null, false,
            _clock.GetUtcNow(), index + 1)).ToArray();
        var manifest = new BatchGateManifest(Guid.NewGuid().ToString("N"), scope, Sha,
            BatchGatePolicy.MembershipDigest(Sha, scope, members), _clock.GetUtcNow(), members, [], keys, parent);
        store.CloseManifest(manifest);
        return manifest;
    }

    private sealed class FlakySource : IOperatorDecisionFactSource
    {
        public bool Fail { get; set; }

        public bool Unread { get; set; }

        public string Type { get; init; } = OperatorDecisionTypes.BatchRed;

        public string Key { get; init; } = "b1|t0";

        public IReadOnlyList<string> Types => [Type];

        public IReadOnlyList<OperatorDecisionFact>? Collect(DateTime nowUtc) => Fail
            ? throw new IOException("store unavailable")
            : Unread ? null : [new OperatorDecisionFact(Type, $"{Type}|{Key}", "alpha", null, "red", nowUtc, [])];
    }

    private sealed class PublisherClock(DateTimeOffset now) : FakeTimeProvider(now)
    {
        private readonly Channel<bool> _timers = Channel.CreateUnbounded<bool>();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            // A registered interval timer means the preceding sweep has finished.
            _timers.Writer.TryWrite(true);
            return timer;
        }

        public ValueTask<bool> WaitForTimerAsync() => _timers.Reader.ReadAsync();
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
