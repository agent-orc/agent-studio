using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.Runner;
using AgentStudio.Security;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Contract = AgentStudio.TaskServer.Contracts;
using System.Text.Json;
using AgentStudio.Pipeline;
using AgentStudio.Registry;
using AgentStudio.Shared;
using AgentStudio.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-2824: the bounded ladder that finally performs the retry a gate
/// environment failure already promises. Every test drives the real merge runner
/// against a throwaway repo, so the assertions are about what actually landed in
/// the integration branch and what the card records, not about a mock.
/// <para>
/// The load-bearing invariant is that a retry costs no review: attempt authority
/// must hold exactly the same review attempts after a replay as before it.
/// </para>
/// </summary>
[Trait("Category", "MachineBound")]
public sealed class GateEnvironmentRetryServiceTests : IDisposable
{
    private const string Project = "Fixture";
    private readonly string _root;
    private readonly string _watchPath;
    private readonly string _repo;

    public GateEnvironmentRetryServiceTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "gate-environment-retry-" + Guid.NewGuid().ToString("N"));
        _watchPath = Path.Combine(_root, "project-store");
        _repo = Path.Combine(_root, "repo");
        Directory.CreateDirectory(_root);
        foreach (var state in TaskStates.All)
            Directory.CreateDirectory(Path.Combine(_watchPath, state));

        Git(_root, "init", "-q", "-b", "develop", _repo);
        Git(_repo, "config", "user.email", "test@example.com");
        Git(_repo, "config", "user.name", "Gate Environment Retry Test");
        File.WriteAllText(Path.Combine(_repo, "base.txt"), "base\n");
        Git(_repo, "add", "-A");
        Git(_repo, "commit", "-q", "-m", "seed");
    }

    [Theory]
    [InlineData(TaskStates.HumanReview)]
    [InlineData(TaskStates.AutoReview)]
    public async Task Sweep_WhenTheFirstRungIsDue_IntegratesWithoutSpendingANewReview(string state)
    {
        var stack = Build();
        var delivery = SeedGateEnvironmentFailure(stack, "due", failedMinutesAgo: 6, state: state,
            failureReason: "GateEnvironment: Worker exited unexpectedly before verification completed; no failed tests.");
        var reviewsBefore = stack.Authority.GetTaskProjection(stack.TaskKey("due")).ReviewAttempts.Count;

        var sweep = await stack.Retries.RunOnceAsync();

        Assert.Equal(1, sweep.Retried);
        Assert.Equal(0, sweep.Parked);
        Assert.Equal(1, stack.Gate.Invocations);
        var events = IntegrationLaneEvents.Read(stack.Scanner.FindJob("due", _watchPath)!.FolderPath);
        Assert.Contains(events, e => e.Kind == "enqueued" && e.Reason == "gate-environment-retry");
        Assert.Contains(events, e => e.Kind == "merge-lock-acquired");
        Assert.Contains(events, e => e.Kind == "gate-requested");
        Assert.Contains(events, e => e.Kind == "gate-finished");
        Assert.Contains(events, e => e.Kind == "ready-to-publish");
        Assert.Single(events.Select(e => e.Sequence).Distinct());
        Assert.Null(IntegrationLaneEvents.CurrentSequence);
        Assert.True(IsAncestor(delivery, "develop"), "the replayed merge did not land the delivery in develop");

        // The whole point of the card: no second review slot is burned.
        Assert.Equal(
            reviewsBefore,
            stack.Authority.GetTaskProjection(stack.TaskKey("due")).ReviewAttempts.Count);

        var receipt = Assert.Single(Receipts(stack, "due"));
        Assert.Equal(delivery, receipt.Details![GateEnvironmentRetryReceipts.DeliveryShaKey]);
        Assert.Equal(GateEnvironmentRetrySources.Sweep, receipt.Details[GateEnvironmentRetryReceipts.SourceKey]);
        Assert.Equal("1", receipt.Details[GateEnvironmentRetryReceipts.RungKey]);
    }

    [Fact]
    public async Task Sweep_BeforeTheFirstRungIsDue_WaitsAndSpendsNothing()
    {
        var stack = Build();
        SeedGateEnvironmentFailure(stack, "early", failedMinutesAgo: 1);

        var sweep = await stack.Retries.RunOnceAsync();

        Assert.Equal(1, sweep.Candidates);
        Assert.Equal(1, sweep.Waiting);
        Assert.Equal(0, sweep.Retried);
        Assert.Equal(0, stack.Gate.Invocations);
        Assert.Empty(Receipts(stack, "early"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Sweep_AfterTheLastRung_ParksWithAReasonNamingTheEnvironmentFailure(bool workerCrash)
    {
        var stack = Build();
        var delivery = SeedGateEnvironmentFailure(stack, "spent", failedMinutesAgo: 600,
            failureReason: workerCrash ? "GateEnvironment: Worker exited unexpectedly before verification completed" : null);
        for (var rung = 1; rung <= 3; rung++) SeedRetryReceipt(stack, "spent", delivery, rung);

        var sweep = await stack.Retries.RunOnceAsync();

        Assert.Equal(1, sweep.Parked);
        Assert.Equal(0, sweep.Retried);
        Assert.Equal(0, stack.Gate.Invocations);

        var job = stack.Scanner.FindJob("spent", _watchPath)!;
        var status = stack.Integration.BuildLookup([job])[job.TaskKey];
        Assert.Equal(AcceptedIntegrationFailureCodes.GateEnvironmentFailure, status.Failure!.Code);
        Assert.Contains(
            "Parked after 3 automatic gate-environment retries",
            status.Failure.Reason,
            StringComparison.Ordinal);
        // The original gate evidence survives inside the parked reason.
        Assert.Contains(workerCrash ? "Worker exited unexpectedly" : "does not match .nvmrc", status.Failure.Reason, StringComparison.Ordinal);
        Assert.Contains("Gate evidence:", status.Failure.Reason);
        Assert.Contains("No healthy alternative gate host is configured", status.Failure.Reason);

        // Idempotent: the next sweep must not append a second parked receipt.
        var second = await stack.Retries.RunOnceAsync();
        Assert.Equal(0, second.Parked);
        Assert.Single(
            stack.Timeline.ReadAll(job.FolderPath),
            entry => entry.Kind == TimelineEventKinds.IntegrationGateEnvironmentParked);
    }

    [Fact]
    public async Task Exhausted_oom_replay_parks_without_quarantining_the_host_or_creating_a_repair()
    {
        var stack = Build();
        SeedGateEnvironmentFailure(stack, "oom", 0, key: "AGT-2811",
            failureReason: "oom-killed: the cgroup recorded an out of memory kill during verification stage `npm run build`");
        MoveToFlatStore(stack, "oom", 2811);

        var sweep = await stack.Retries.RunOnceAsync();

        Assert.Equal(1, sweep.Parked);
        Assert.Equal(0, stack.Gate.Invocations);
        Assert.False(GateEnvironmentHostRepairs.IsQuarantined(_watchPath, "unidentified-gate-host"));
        Assert.DoesNotContain(stack.Scanner.ScanAutomationJobsWithArchive(_watchPath),
            card => card.CreationSource?.StartsWith("gate-host-repair:", StringComparison.Ordinal) == true);
        var job = stack.Scanner.FindJob("oom", _watchPath)!;
        var failure = stack.Integration.BuildLookup([job])[job.TaskKey].Failure!;
        Assert.Equal(Contract.RunFailureClass.Infrastructure, failure.FailureClass);
        Assert.Equal(Contract.RunFailureSignatures.HostResourceExhausted, failure.FailureSignature);
        Assert.Equal(0, (await stack.Retries.RunOnceAsync()).Parked);
    }

    [Fact]
    public async Task ExhaustedHostCreatesOneRepairAcrossDeliveriesWithoutAProductRound()
    {
        var stack = Build();
        var first = SeedGateEnvironmentFailure(stack, "host-first", 600, key: "AGT-2811");
        MoveToFlatStore(stack, "host-first", 2811);
        for (var rung = 1; rung <= 3; rung++) SeedRetryReceipt(stack, "host-first", first, rung);
        Assert.Equal(1, (await stack.Retries.RunOnceAsync()).Parked);
        var second = SeedGateEnvironmentFailure(stack, "host-second", 600, key: "AGT-2812");
        MoveToFlatStore(stack, "host-second", 2812);
        Assert.Equal(1, (await stack.Retries.RunOnceAsync()).Parked);

        var repair = Assert.Single(stack.Scanner.ScanAutomationJobsWithArchive(_watchPath),
            card => card.CreationSource?.StartsWith("gate-host-repair:", StringComparison.Ordinal) == true);
        Assert.Equal(TaskStates.Ready, repair.State);
        Assert.False(repair.RequiresIntegration);
        Assert.Equal(0, stack.Gate.Invocations);
        Assert.Equal(first, ReviewSubjectStore.Read(stack.Scanner.FindJob("host-first", _watchPath)!.FolderPath)!.ResultSha);
        Assert.Equal(second, ReviewSubjectStore.Read(stack.Scanner.FindJob("host-second", _watchPath)!.FolderPath)!.ResultSha);
        foreach (var id in new[] { "host-first", "host-second" })
        {
            Assert.Single(stack.Authority.GetTaskProjection(stack.TaskKey(id)).ReviewAttempts);
            Assert.DoesNotContain(stack.Timeline.ReadAll(stack.Scanner.FindJob(id, _watchPath)!.FolderPath),
                entry => entry.Details?.GetValueOrDefault("source") == "gate-environment-continuation");
        }
    }

    [Fact]
    public async Task ExhaustedHostRelocatesTheHeldDeliveryOnceWithoutReopeningProductWork()
    {
        var stack = Build(alternateHost: "healthy-gate");
        var delivery = SeedGateEnvironmentFailure(stack, "relocated", 600, key: "AGT-2813");
        MoveToFlatStore(stack, "relocated", 2813);
        for (var rung = 1; rung <= 3; rung++) SeedRetryReceipt(stack, "relocated", delivery, rung);
        Assert.Equal(1, (await stack.Retries.RunOnceAsync()).Parked);
        Assert.Equal(1, (await stack.Retries.RunOnceAsync()).Retried);
        Assert.Equal("RemoteGate:ShardHosts:0", stack.Gate.RelocationSection);
        Assert.Equal(1, stack.Gate.Invocations);
        Assert.True(IsAncestor(delivery, "develop"));
        Assert.Single(stack.Authority.GetTaskProjection(stack.TaskKey("relocated")).ReviewAttempts);
        Assert.Single(stack.Scanner.ScanAutomationJobsWithArchive(_watchPath),
            card => card.CreationSource?.StartsWith("gate-host-repair:", StringComparison.Ordinal) == true);
        Assert.Equal(0, (await stack.Retries.RunOnceAsync()).Retried);
    }

    /// <summary>
    /// AGT-4694: no other gate host is configured, but the integration lane
    /// integrated another delivery through its own gate route after this
    /// delivery's failure. The parked delivery is replayed through that route
    /// with its retained review instead of waiting for the quarantined host,
    /// from the sweep and from the operator endpoint alike.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QuarantinedHostDeliveryReplaysThroughTheLaneGateRouteWithoutANewReview(bool byOperator)
    {
        var stack = Build();
        var delivery = SeedGateEnvironmentFailure(stack, "quarantined", 600, key: "AGT-4640");
        for (var rung = 1; rung <= 3; rung++) SeedRetryReceipt(stack, "quarantined", delivery, rung);
        Assert.Equal(1, (await stack.Retries.RunOnceAsync()).Parked);

        var job = stack.Scanner.FindJob("quarantined", _watchPath)!;
        var waiting = stack.Integration.ReadLatestMergeStep(job)!.Reason;
        Assert.StartsWith("Waiting for gate host unidentified-gate-host: quarantined for gate-environment fault ", waiting);
        Assert.Contains("Tool 'node' version v24.18.0 does not match .nvmrc", waiting);
        // Without a gate route that could take it, the endpoint keeps its 409 reason and names the host.
        var refused = await stack.Retries.RetryNowAsync(job);
        Assert.Equal(GateEnvironmentRetryReasons.HostQuarantined, refused.Code);
        Assert.Contains("unidentified-gate-host", refused.Reason);
        Assert.Equal(0, (await stack.Retries.RunOnceAsync()).Retried);
        Assert.Equal(0, stack.Gate.Invocations);

        SeedLaneIntegration(stack, "lane-proof");
        job = stack.Scanner.FindJob("quarantined", _watchPath)!;
        if (byOperator)
        {
            var replay = await stack.Retries.RetryNowAsync(job);
            Assert.Equal(GateEnvironmentRetryStatus.Replayed, replay.Status);
            Assert.True(replay.Integrated, replay.Reason);
        }
        else Assert.Equal(1, (await stack.Retries.RunOnceAsync()).Retried);

        Assert.Equal(1, stack.Gate.Invocations);
        // The lane route is the default gate transport: no shard placement scope.
        Assert.Null(stack.Gate.RelocationSection);
        Assert.True(IsAncestor(delivery, "develop"));
        Assert.Single(stack.Authority.GetTaskProjection(stack.TaskKey("quarantined")).ReviewAttempts);
        Assert.Contains(stack.Timeline.ReadAll(job.FolderPath), entry =>
            entry.Details?.GetValueOrDefault("source") == "gate-lane-route-relocation");
        Assert.Equal(0, (await stack.Retries.RunOnceAsync()).Retried);
        Assert.Equal(1, stack.Gate.Invocations);
    }

    /// <summary>A delivery the lane integrated through its own gate route, with its executed green gate receipt.</summary>
    private void SeedLaneIntegration(Stack stack, string id, string? executor = null,
        GateVerdictSource source = GateVerdictSource.Executed, TimeProvider? receiptTime = null)
    {
        var sha = SeedGateEnvironmentFailure(stack, id, 1, passedReview: false,
            failureCode: "merged", state: TaskStates.Completed, key: "AGT-4684");
        IntegrationGateReceipts.Record(stack.Scanner.FindJob(id, _watchPath)!.FolderPath,
            IntegrationGateJournal.PreDevelopBuildGateStep,
            new BuildTestGateResult(BuildTestGateVerdict.Ok, 0, 5, string.Empty, "lane gate passed", true, false)
            {
                ExpectedSha = sha,
                TestedSha = sha,
                Executor = executor,
                VerdictSource = source,
            }, time: receiptTime);
        stack.Scanner.InvalidateCache();
    }

    [Fact]
    public async Task CompletedRepairWakesHeldDeliveryOnceEvenIfItsGateStillFails()
    {
        var stack = Build(gateEnvironmentFails: true);
        var delivery = SeedGateEnvironmentFailure(stack, "repaired", 600, key: "AGT-2814");
        MoveToFlatStore(stack, "repaired", 2814);
        for (var rung = 1; rung <= 3; rung++) SeedRetryReceipt(stack, "repaired", delivery, rung);
        Assert.Equal(1, (await stack.Retries.RunOnceAsync()).Parked);
        var repair = Assert.Single(stack.Scanner.ScanAutomationJobsWithArchive(_watchPath),
            card => card.CreationSource?.StartsWith("gate-host-repair:", StringComparison.Ordinal) == true);
        TaskJsonFile.UpdateField(repair.FolderPath, "state", TaskStates.Completed,
            NullLogger<GateEnvironmentRetryServiceTests>.Instance);
        stack.Scanner.InvalidateCache();
        Assert.Equal(1, (await stack.Retries.RunOnceAsync()).Retried);
        Assert.Null(stack.Gate.RelocationSection);
        Assert.Equal(0, (await stack.Retries.RunOnceAsync()).Retried);
        Assert.Equal(1, stack.Gate.Invocations);
        var job = stack.Scanner.FindJob("repaired", _watchPath)!;
        Assert.Equal(delivery, ReviewSubjectStore.Read(job.FolderPath)!.ResultSha);
        var host = ReadHost(stack, job);
        Assert.True(GateEnvironmentHostRepairs.IsQuarantined(_watchPath, host.Host));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task CompletedRepairHoldsAndReplaysANewHostFaultDelivery(bool byOperator, bool alreadyParked)
    {
        const string id = "returning-host-fault";
        const string hostName = "unidentified-gate-host";
        const string fingerprint = "gate-environment:worker-crash";
        GateEnvironmentHostRepair? atExecution = null;
        var stack = Build(onGateRun: () => atExecution = GateEnvironmentHostRepairs.Read(_watchPath, hostName, fingerprint));
        var repair = await ParkHostFaultAsync(stack);
        var original = stack.Scanner.FindJob("host-fault", _watchPath)!;
        TaskJsonFile.UpdateField(original.FolderPath, "state", TaskStates.Completed,
            NullLogger<GateEnvironmentRetryServiceTests>.Instance);
        CompleteRepair(stack, repair);

        var delivery = SeedHostFaultFailure(stack, id, "AGT-2816");
        var job = stack.Scanner.FindJob(id, _watchPath)!;
        if (alreadyParked)
            GateEnvironmentRetryReceipts.RecordParked(stack.Timeline, job.FolderPath, delivery, 3, "Legacy park.");
        var identity = $"AGT-2816:run-{id}:{delivery}";
        Assert.DoesNotContain(identity, ReadHost(stack, job).HeldDeliveries);

        if (byOperator)
        {
            var replay = await stack.Retries.RetryNowAsync(job);
            Assert.True(replay.Integrated, replay.Reason);
        }
        else
            Assert.Equal(1, (await stack.Retries.RunOnceAsync()).Retried);

        Assert.True(IsAncestor(delivery, "develop"));
        Assert.NotNull(atExecution);
        Assert.True(atExecution.Quarantined);
        Assert.Contains(identity, atExecution.HeldDeliveries);
        Assert.Contains(identity, atExecution.ReplayedDeliveries);
        Assert.True(atExecution.ReplayReservations.ContainsKey(identity));
        var released = GateEnvironmentHostRepairs.Read(_watchPath, hostName, fingerprint);
        Assert.False(released.Quarantined);
        Assert.Equal(0, released.AttemptsSpent);
        Assert.Empty(released.ReplayReservations);
        Assert.Equal(0, (await stack.Retries.RunOnceAsync()).Retried);
        Assert.Equal(1, stack.Gate.Invocations);
        Assert.Single(Receipts(stack, id));
        Assert.Single(stack.Authority.GetTaskProjection("AGT-2816").ReviewAttempts);
    }

    [Theory]
    [InlineData("same-host", true)]
    [InlineData("claimed-host", true)]
    [InlineData("pull-host", true)]
    [InlineData("sharded-host", true)]
    [InlineData("other-host", false)]
    [InlineData("unknown-host", false)]
    [InlineData("cache-hit", false)]
    [InlineData("before-fault", false)]
    [InlineData("copied-old-proof", false)]
    [InlineData("shard-relocation", true)]
    public async Task IndependentExecutedGateCanReleaseQuarantineWithoutAWaitingDelivery(string scenario, bool released)
    {
        const string hostName = "unidentified-gate-host";
        const string fingerprint = "gate-environment:worker-crash";
        const string proofId = "independent-proof";
        var stack = Build();
        var repair = await ParkHostFaultAsync(stack);
        var original = stack.Scanner.FindJob("host-fault", _watchPath)!;
        TaskJsonFile.UpdateField(original.FolderPath, "state", TaskStates.Completed,
            NullLogger<GateEnvironmentRetryServiceTests>.Instance);
        var host = GateEnvironmentHostRepairs.Read(_watchPath, hostName, fingerprint);
        var completedAt = host.LastAttemptAt!.Value.UtcDateTime.AddSeconds(1);
        CompleteRepair(stack, repair, completedAt);
        Assert.True(host.Quarantined);
        Assert.Empty(host.ReplayReservations);

        var executor = scenario switch
        {
            "claimed-host" => $"gate:{hostName}/attempt#1",
            "pull-host" => $"pull:{hostName}/run",
            "sharded-host" => $"sharded:ssh:another-host/gate,ssh:{hostName}/gate",
            "other-host" => "ssh:another-host/gate",
            "unknown-host" => null,
            _ => $"ssh:{hostName}/gate",
        };
        SeedLaneIntegration(stack, proofId, executor,
            scenario == "cache-hit" ? GateVerdictSource.CacheHit : GateVerdictSource.Executed,
            scenario == "copied-old-proof" ? new FakeTimeProvider(host.LastAttemptAt!.Value.AddMinutes(-1)) : null);
        var proof = stack.Scanner.FindJob(proofId, _watchPath)!;
        var receipt = Assert.Single(Directory.GetFiles(Path.Combine(proof.FolderPath, "post-steps"),
            IntegrationGateJournal.PreDevelopBuildGateStep + "-*.log"));
        File.SetLastWriteTimeUtc(receipt, scenario == "before-fault"
            ? host.LastAttemptAt!.Value.UtcDateTime.AddMinutes(-1) : completedAt.AddSeconds(1));
        if (scenario == "shard-relocation")
            Assert.True(stack.Timeline.Append(proof.FolderPath, TimelineEventKinds.IntegrationRecoveryQueued,
                TimelineActors.System, "Replay relocated to a shard host.",
                details: new() { ["source"] = GateEnvironmentLaneRoute.ShardRelocationSource }));

        var restarted = Build();
        Assert.Equal(0, (await restarted.Retries.RunOnceAsync()).Retried);
        var settled = GateEnvironmentHostRepairs.Read(_watchPath, hostName, fingerprint);
        Assert.Equal(!released, settled.Quarantined);
        Assert.Equal(released ? 0 : host.AttemptsSpent, settled.AttemptsSpent);
        Assert.Equal(released ? host.RepairGeneration + 1 : host.RepairGeneration, settled.RepairGeneration);
        Assert.Equal(0, restarted.Gate.Invocations);
    }

    [Theory]
    [InlineData("kori-gate", true)]
    [InlineData("other-gate", false)]
    public async Task FreshExecutedGateReleasesHostBudgetAndArchivesOpenRepair(string executor, bool released)
    {
        const string hostName = "kori-gate";
        const string fingerprint = "gate-environment:toolchain";
        var stack = Build(gateHost: hostName);
        var delivery = SeedToolchainFailure(stack, "held-toolchain", "AGT-2820", 600);
        MoveToFlatStore(stack, "held-toolchain", 2820);
        for (var rung = 1; rung <= 3; rung++) SeedRetryReceipt(stack, "held-toolchain", delivery, rung);
        Assert.Equal(1, (await stack.Retries.RunOnceAsync()).Parked);
        var repair = Assert.Single(stack.Scanner.ScanAutomationJobsWithArchive(_watchPath),
            card => card.CreationSource?.StartsWith("gate-host-repair:", StringComparison.Ordinal) == true);
        var before = GateEnvironmentHostRepairs.Read(_watchPath, hostName, fingerprint);
        Assert.True(before.Quarantined);
        Assert.Equal(3, before.AttemptsSpent);
        var held = Assert.Single(before.HeldDeliveries);
        var otherFingerprint = GateEnvironmentHostRepairs.Read(_watchPath, hostName, "gate-environment:worker-crash");
        Assert.True(GateEnvironmentHostRepairs.TryWrite(_watchPath, otherFingerprint,
            otherFingerprint with { AttemptsSpent = 2, LastAttemptAt = before.LastAttemptAt }));
        var legacyQuarantine = GateEnvironmentHostRepairs.Read(_watchPath, hostName, "legacy-relocation");
        Assert.True(GateEnvironmentHostRepairs.TryWrite(_watchPath, legacyQuarantine,
            legacyQuarantine with { Quarantined = true }));

        SeedLaneIntegration(stack, "fresh-proof", $"ssh:{executor}/gate");
        var proofCard = stack.Scanner.FindJob("fresh-proof", _watchPath)!;
        if (!released)
            stack.Timeline.Append(proofCard.FolderPath, TimelineEventKinds.IntegrationRecoveryQueued,
                TimelineActors.System, "Gate passed on a shard host.",
                details: new() { ["source"] = GateEnvironmentLaneRoute.ShardRelocationSource });
        var proofReceipt = Assert.Single(Directory.GetFiles(Path.Combine(proofCard.FolderPath, "post-steps"),
            IntegrationGateJournal.PreDevelopBuildGateStep + "-*.log"));
        var clock = new FakeTimeProvider(new DateTimeOffset(File.GetLastWriteTimeUtc(proofReceipt)));
        var restarted = Build(gateHost: hostName, time: clock);
        var sweep = await restarted.Retries.RunOnceAsync();
        var after = GateEnvironmentHostRepairs.Read(_watchPath, hostName, fingerprint);
        Assert.Equal(!released, after.Quarantined);
        Assert.Equal(released ? 0 : 3, after.AttemptsSpent);
        Assert.Equal(before.RepairGeneration + (released ? 1 : 0), after.RepairGeneration);
        Assert.Equal(released ? 0 : 2, GateEnvironmentHostRepairs.Read(_watchPath, hostName, otherFingerprint.Fingerprint).AttemptsSpent);
        Assert.Equal(!released, GateEnvironmentHostRepairs.Read(_watchPath, hostName, legacyQuarantine.Fingerprint).Quarantined);
        var repairAfter = Assert.Single(restarted.Scanner.ScanAutomationJobsWithArchive(_watchPath), card => card.Id == repair.Id);
        if (!released)
        {
            Assert.Equal(0, sweep.Retried);
            Assert.Equal(TaskStates.Ready, repairAfter.State);
            Assert.Empty(after.ReplayedDeliveries);
            return;
        }
        Assert.Equal(1, sweep.Retried);
        Assert.Equal(held, Assert.Single(after.ReplayedDeliveries));
        Assert.Equal(TaskStates.Archive, repairAfter.State);
        Assert.Contains(restarted.Timeline.ReadAll(repairAfter.FolderPath), entry =>
            entry.Actor == TimelineActors.System && entry.Details?.GetValueOrDefault("reason")?.StartsWith("host kori-gate passed the gate of AGT-4684 at ") == true);
        var proof = restarted.Scanner.FindJob("fresh-proof", _watchPath)!;
        Assert.Contains(restarted.Timeline.ReadAll(proof.FolderPath), entry =>
            entry.Details?.GetValueOrDefault("source") == GateEnvironmentRetryReasons.HostRecovered
            && entry.Details.GetValueOrDefault("host") == hostName
            && entry.Details.GetValueOrDefault("fingerprint") == fingerprint
            && entry.Details.GetValueOrDefault("deliverySha") == ReviewSubjectStore.Read(proof.FolderPath)!.ResultSha);
        Assert.True(IsAncestor(delivery, "develop"));
        Assert.Equal(1, restarted.Gate.Invocations);
        Assert.Equal(0, (await restarted.Retries.RunOnceAsync()).Retried);
        Assert.Equal(1, restarted.Gate.Invocations);
        Assert.Equal(GateEnvironmentRetryReasons.HostRecovered,
            Receipts(restarted, "held-toolchain").Last().Details![GateEnvironmentRetryReceipts.SourceKey]);

        SeedToolchainFailure(restarted, "new-toolchain-fault", "AGT-2839", 0);
        clock.Advance(TimeSpan.FromMinutes(6));
        var next = await restarted.Retries.RunOnceAsync();
        Assert.Equal(0, next.Parked);
        Assert.Equal(1, next.Retried);
        Assert.Equal("1", Assert.Single(Receipts(restarted, "new-toolchain-fault")).Details![GateEnvironmentRetryReceipts.RungKey]);
    }

    [Fact]
    public async Task RecoveryReplaysInCustodyOrderAndResumesEvidenceAndArchiveAfterRestart()
    {
        const string hostName = "kori-gate";
        const string fingerprint = "gate-environment:toolchain";
        var stack = Build(gateHost: hostName);
        var first = SeedToolchainFailure(stack, "first-held", "AGT-2850", 600);
        MoveToFlatStore(stack, "first-held", 2850);
        for (var rung = 1; rung <= 3; rung++) SeedRetryReceipt(stack, "first-held", first, rung);
        Assert.Equal(1, (await stack.Retries.RunOnceAsync()).Parked);
        var second = SeedToolchainFailure(stack, "second-held", "AGT-2855", 600);
        var previouslyReplayed = SeedToolchainFailure(stack, "already-replayed", "AGT-2856", 600);
        Assert.Equal(2, (await stack.Retries.RunOnceAsync()).Parked);
        var before = GateEnvironmentHostRepairs.Read(_watchPath, hostName, fingerprint);
        var firstHeld = $"AGT-2850:run-first-held:{first}";
        var secondHeld = $"AGT-2855:run-second-held:{second}";
        var spentHeld = $"AGT-2856:run-already-replayed:{previouslyReplayed}";
        var obsoleteDelivery = $"AGT-2850:run-first-held:{new string('a', 40)}";
        var repair = Assert.Single(stack.Scanner.ScanAutomationJobsWithArchive(_watchPath),
            card => card.Id == before.RepairTaskId);
        Assert.True(GateEnvironmentHostRepairs.TryWrite(_watchPath, before, before with
        {
            // Exercise the creation-source fallback and an order different from the lane order.
            RepairTaskId = null,
            HeldDeliveries = [obsoleteDelivery, spentHeld, secondHeld, firstHeld],
            ReplayedDeliveries = [spentHeld],
        }));
        SeedLaneIntegration(stack, "fresh-proof", $"gate:{hostName}/attempt#1");
        var proof = stack.Scanner.FindJob("fresh-proof", _watchPath)!;
        var timelinePath = TaskPaths.TimelineLog(proof.FolderPath);
        Directory.CreateDirectory(timelinePath);

        var firstSweep = await stack.Retries.RunOnceAsync();
        Assert.Equal(2, firstSweep.Retried);
        var released = GateEnvironmentHostRepairs.Read(_watchPath, hostName, fingerprint);
        Assert.False(released.Quarantined);
        Assert.Equal(0, released.AttemptsSpent);
        Assert.Equal(new[] { spentHeld, secondHeld, firstHeld }, released.ReplayedDeliveries);
        Assert.Single(released.PendingRecoveries);
        Assert.Equal(TaskStates.Ready, stack.Scanner.FindJob(repair.Id, _watchPath)!.State);
        Assert.True(IsAncestor(first, "develop"));
        Assert.True(IsAncestor(second, "develop"));
        Assert.False(IsAncestor(previouslyReplayed, "develop"));
        Assert.Equal(2, stack.Gate.Invocations);

        Directory.Delete(timelinePath);
        var restarted = Build(gateHost: hostName);
        Assert.Equal(0, (await restarted.Retries.RunOnceAsync()).Retried);
        Assert.Equal(0, restarted.Gate.Invocations);
        var after = GateEnvironmentHostRepairs.Read(_watchPath, hostName, fingerprint);
        Assert.Equal(released.RepairGeneration, after.RepairGeneration);
        Assert.Empty(after.PendingRecoveries);
        Assert.Equal(released.ReplayedDeliveries, after.ReplayedDeliveries);
        Assert.Single(restarted.Timeline.ReadAll(proof.FolderPath), entry =>
            entry.Details?.GetValueOrDefault("source") == GateEnvironmentRetryReasons.HostRecovered);
        Assert.Equal(TaskStates.Archive, Assert.Single(restarted.Scanner.ScanAutomationJobsWithArchive(_watchPath),
            card => card.Id == repair.Id).State);
    }

    [Fact]
    public async Task SuccessfulRepairReplayStartsAFreshHostLadderForTheNextHostFaultFailure()
    {
        var stack = Build();
        var repair = await ParkHostFaultAsync(stack);
        var job = stack.Scanner.FindJob("host-fault", _watchPath)!;
        var host = ReadHost(stack, job);
        Assert.True(GateEnvironmentHostRepairs.IsQuarantined(_watchPath, host.Host));
        var otherHeld = SeedHostFaultFailure(stack, "another-held-host-fault", "AGT-2818");
        Assert.Equal(1, (await stack.Retries.RunOnceAsync()).Parked);
        CompleteRepair(stack, repair);

        var replay = await stack.Retries.RetryNowAsync(job);
        Assert.True(replay.Integrated, replay.Reason);

        var restarted = Build();
        Assert.False(GateEnvironmentHostRepairs.IsQuarantined(_watchPath, host.Host));
        Assert.Equal(1, (await restarted.Retries.RunOnceAsync()).Retried);
        Assert.True(IsAncestor(otherHeld, "develop"));
        SeedHostFaultFailure(restarted, "later-host-fault", "AGT-2817");
        var sweep = await restarted.Retries.RunOnceAsync();
        Assert.Equal(0, sweep.Parked);
        Assert.Equal(1, sweep.Retried);
        var retry = Assert.Single(Receipts(restarted, "later-host-fault"));
        Assert.Equal("1", retry.Details![GateEnvironmentRetryReceipts.RungKey]);
    }

    [Fact]
    public async Task VerifiedRepairReceiptCanReleaseQuarantineAfterRestart()
    {
        GateEnvironmentHostRepair? pending = null;
        var stack = Build(onGateRun: () => pending =
            GateEnvironmentHostRepairs.Read(_watchPath, "unidentified-gate-host", "gate-environment:worker-crash"));
        var repair = await ParkHostFaultAsync(stack);
        CompleteRepair(stack, repair);
        var job = stack.Scanner.FindJob("host-fault", _watchPath)!;
        var replay = await stack.Retries.RetryNowAsync(job);
        Assert.True(replay.Integrated, replay.Reason);

        // Restore the ledger as it was before settlement, leaving the real replay receipt intact.
        Assert.Single(pending!.ReplayReservations);
        var settled = GateEnvironmentHostRepairs.Read(_watchPath, pending.Host, pending.Fingerprint);
        Assert.True(GateEnvironmentHostRepairs.TryWrite(_watchPath, settled, pending));

        var restarted = Build();
        Assert.Equal(0, (await restarted.Retries.RunOnceAsync()).Retried);
        Assert.Equal(0, restarted.Gate.Invocations);
        var restored = GateEnvironmentHostRepairs.Read(_watchPath, pending.Host, pending.Fingerprint);
        Assert.False(restored.Quarantined);
        Assert.Equal(0, restored.AttemptsSpent);
        Assert.Empty(restored.ReplayReservations);
    }

    [Fact]
    public async Task QuarantineRefusalNamesTheRepairCardAndItsState()
    {
        var stack = Build();
        var repair = await ParkHostFaultAsync(stack);
        using var factory = RetryEndpointFactory(stack);
        using var client = CreateRetryEndpointClient(factory);

        using var response = await client.PostAsync(
            $"/api/tasks/host-fault/integration/retry?watchPath={Uri.EscapeDataString(_watchPath)}", null);

        Assert.Equal(System.Net.HttpStatusCode.Conflict, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(GateEnvironmentRetryReasons.HostQuarantined, body.GetProperty("code").GetString());
        var error = body.GetProperty("error").GetString();
        var repairKey = repair.Key ?? repair.Id;
        Assert.Contains(repairKey, error);
        Assert.Contains(repair.State, error);
        Assert.Equal(repairKey, body.GetProperty("repairTaskKey").GetString());
        Assert.Equal(repair.State, body.GetProperty("repairTaskState").GetString());
    }

    private string SeedToolchainFailure(Stack stack, string id, string key, int failedMinutesAgo)
    {
        const string reason = "csc exited with code 139 before test discovery";
        var delivery = SeedGateEnvironmentFailure(stack, id, failedMinutesAgo, failureReason: reason, key: key);
        var card = stack.Scanner.FindJob(id, _watchPath)!;
        var evidence = Path.Combine(card.FolderPath, "post-steps");
        Directory.CreateDirectory(evidence);
        var triage = GateFailureTriagePolicy.Classify($"verdict=Fail failureKind=Environment\nreason={reason}");
        Assert.Equal("gate-environment:toolchain", triage.Fingerprint);
        File.WriteAllText(Path.Combine(evidence, GateFailureTriageReceipt.FileName),
            JsonSerializer.Serialize(new GateFailureTriageReceipt { DeliverySha = delivery, Triage = triage },
                new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        return delivery;
    }

    private const string HostFaultFailure = "A test worker crashed under the gate host: Worker exited unexpectedly.";

    private string SeedHostFaultFailure(Stack stack, string id, string key)
    {
        var delivery = SeedGateEnvironmentFailure(stack, id, 600, failureReason: HostFaultFailure, key: key);
        var job = stack.Scanner.FindJob(id, _watchPath)!;
        var evidence = Path.Combine(job.FolderPath, "post-steps");
        Directory.CreateDirectory(evidence);
        var triage = GateFailureTriagePolicy.Classify($"verdict=Fail\nreason={HostFaultFailure}");
        Assert.Equal("gate-environment:worker-crash", triage.Fingerprint);
        File.WriteAllText(Path.Combine(evidence, GateFailureTriageReceipt.FileName),
            JsonSerializer.Serialize(new GateFailureTriageReceipt { DeliverySha = delivery, Triage = triage },
                new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        return delivery;
    }

    private const string RunBudgetStopReason =
        "The build gate blocked the merge into develop: `dotnet test backend.Tests/OrchestratorApi.Tests.csproj` "
        + "violated gate-run budget (limit=1500000ms, consumed=1500536ms, phase=verification); no failed tests.";

    /// <summary>
    /// AGT-5316: a card the router parked after its gate used up the gate-run
    /// budget without a red test, with the subject pinned when it was routed.
    /// </summary>
    private string SeedRunBudgetStop(Stack stack, string id)
    {
        var delivery = SeedGateEnvironmentFailure(stack, id, 600, state: TaskStates.Escalated,
            failureReason: RunBudgetStopReason);
        var job = stack.Scanner.FindJob(id, _watchPath)!;
        var status = stack.Integration.BuildLookup([job])[job.TaskKey];
        var triage = GateFailureTriagePolicy.Classify("verdict=Fail exit=-1 failureKind=Environment\n"
            + "reason=" + RunBudgetStopReason + "\n"
            + "budget=gate-run limitMs=1500000 consumedMs=1500536 phase=verification\n--- last-300-lines ---\n");
        Assert.NotNull(triage.RunBudget);
        var route = GateFailureRoutingPolicy.Decide(triage, new GateFailureRoutingFacts(true, null, 0, true));
        Assert.Equal(GateFailureParkCategories.RunBudget, route.Category);
        var parkReason = GateFailureRoutingPolicy.ParkReason(triage, route);
        Directory.CreateDirectory(Path.Combine(job.FolderPath, "post-steps"));
        File.WriteAllText(Path.Combine(job.FolderPath, "post-steps", GateFailureTriageReceipt.FileName),
            JsonSerializer.Serialize(new GateFailureTriageReceipt
            {
                LogName = "pre-develop-build-gate-1.log",
                DeliverySha = delivery,
                Triage = triage,
                Route = route,
                ParkReason = parkReason,
                MergeCompletedAt = stack.Integration.ReadLatestMergeStep(job)?.CompletedAt,
                RunBudgetSubject = GateRunBudgetStops.Current(status, null, null),
            }, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        ParkedBlockerMarker.Write(job.FolderPath, ParkedBlockerCatalog.Build(TaskStates.Escalated, parkReason,
            new DateTime(2026, 12, 22, 6, 43, 32, DateTimeKind.Utc), LaneChangeCauses.AcceptanceIntegrationFailed, GateFailureParkCategories.RunBudget)!);
        Assert.Equal(GateFailureParkCategories.RunBudget, ParkedBlockerMarker.TryRead(job.FolderPath)!.BlockerType);
        return delivery;
    }

    private void AdvanceDevelop(string name)
    {
        File.WriteAllText(Path.Combine(_repo, name + ".txt"), name + "\n");
        Git(_repo, "add", "-A");
        Git(_repo, "commit", "-q", "-m", "feat: " + name);
    }

    [Fact]
    public async Task Sweep_DoesNotReplayARunBudgetStopOnAnUnchangedSubject_AndReplaysOnceAfterTheBranchMoved()
    {
        var stack = Build();
        var delivery = SeedRunBudgetStop(stack, "budget-stop");
        var job = stack.Scanner.FindJob("budget-stop", _watchPath)!;
        var evaluation = stack.Retries.Evaluate(job, stack.Integration.BuildLookup([job])[job.TaskKey],
            GateEnvironmentRetryOptions.Default);
        Assert.True(evaluation.Facts.RunBudgetStop);
        Assert.False(evaluation.Facts.HumanHold);
        // A used-up budget is no host fault: no host custody, no repair card.
        Assert.Null(evaluation.Host);

        var unchanged = await stack.Retries.RunOnceAsync();

        Assert.Equal(0, unchanged.Retried);
        Assert.Equal(0, unchanged.Parked);
        Assert.Equal(0, stack.Gate.Invocations);
        Assert.Empty(Receipts(stack, "budget-stop"));

        AdvanceDevelop("next-delivery");
        var changed = await stack.Retries.RunOnceAsync();

        Assert.Equal(1, changed.Retried);
        Assert.Equal(1, stack.Gate.Invocations);
        Assert.True(IsAncestor(delivery, "develop"));
        // The parked card returns to its lane, where the merge verdict is taken.
        Assert.NotEqual(TaskStates.Escalated, stack.Scanner.FindJob("budget-stop", _watchPath)!.State);
        var receipt = Assert.Single(Receipts(stack, "budget-stop"));
        Assert.Equal(GateEnvironmentRetrySources.Sweep, receipt.Details![GateEnvironmentRetryReceipts.SourceKey]);
    }

    [Fact]
    public async Task Sweep_GivesAChangedRunBudgetSubjectOnlyOneAttempt()
    {
        var stack = Build();
        var delivery = SeedRunBudgetStop(stack, "budget-spent");
        SeedRetryReceipt(stack, "budget-spent", delivery, 1);
        AdvanceDevelop("after-the-attempt");

        var sweep = await stack.Retries.RunOnceAsync();

        Assert.Equal(0, sweep.Retried);
        Assert.Equal(0, stack.Gate.Invocations);
    }

    [Fact]
    public async Task RetryNow_OnAParkedRunBudgetStop_StartsExactlyOneAttempt()
    {
        var stack = Build(gateEnvironmentFails: true, environmentReason:
            "`dotnet test backend.Tests/OrchestratorApi.Tests.csproj` violated gate-run budget "
            + "(limit=1500000ms, consumed=1500212ms, phase=verification)");
        SeedRunBudgetStop(stack, "budget-retry");
        var job = stack.Scanner.FindJob("budget-retry", _watchPath)!;

        var result = await stack.Retries.RetryNowAsync(job, operatorActor: "operator");

        Assert.Equal(GateEnvironmentRetryStatus.Replayed, result.Status);
        Assert.Equal(1, stack.Gate.Invocations);
        var receipt = Assert.Single(Receipts(stack, "budget-retry"));
        Assert.Equal(GateEnvironmentRetrySources.Operator, receipt.Details![GateEnvironmentRetryReceipts.SourceKey]);

        // The operator attempt used up the budget again on the same subject:
        // the ladder does not follow it with an automatic attempt.
        var after = stack.Scanner.FindJob("budget-retry", _watchPath)!;
        var status = stack.Integration.BuildLookup([after])[after.TaskKey];
        Assert.Contains(GateFailureTriagePolicy.RunBudgetMarker, status.Failure!.Reason);
        var sweep = await stack.Retries.RunOnceAsync();
        Assert.Equal(0, sweep.Retried);
        Assert.Equal(1, stack.Gate.Invocations);
    }

    private async Task<TaskInfo> ParkHostFaultAsync(Stack stack)
    {
        const string id = "host-fault";
        var delivery = SeedHostFaultFailure(stack, id, "AGT-2815");
        MoveToFlatStore(stack, id, 2815);
        for (var rung = 1; rung <= 3; rung++) SeedRetryReceipt(stack, id, delivery, rung);
        Assert.Equal(1, (await stack.Retries.RunOnceAsync()).Parked);
        return Assert.Single(stack.Scanner.ScanAutomationJobsWithArchive(_watchPath),
            card => card.CreationSource?.StartsWith("gate-host-repair:", StringComparison.Ordinal) == true);
    }

    private static GateEnvironmentHostRepair ReadHost(Stack stack, TaskInfo job)
    {
        var status = stack.Integration.BuildLookup([job])[job.TaskKey];
        return stack.Retries.Evaluate(job, status, GateEnvironmentRetryOptions.Default).Host!;
    }

    private static void CompleteRepair(Stack stack, TaskInfo repair, DateTime? completedAt = null)
    {
        TaskJsonFile.UpdateFieldOrThrow(repair.FolderPath, "enteredLaneAt", completedAt ?? new FakeTimeProvider().GetUtcNow().UtcDateTime);
        TaskJsonFile.UpdateField(repair.FolderPath, "state", TaskStates.Completed,
            NullLogger<GateEnvironmentRetryServiceTests>.Instance);
        stack.Scanner.InvalidateCache();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task HostReplayResumesOneReservationAfterReceiptAppendFails(bool relocate, bool resumeByOperator)
    {
        const string id = "repair-receipt";
        const string reservedHost = "reserved-gate";
        var stack = Build(secondAlternateHost: relocate ? reservedHost : null);
        var delivery = SeedGateEnvironmentFailure(stack, id, 600, key: "AGT-2814");
        MoveToFlatStore(stack, id, 2814);
        var job = stack.Scanner.FindJob(id, _watchPath)!;
        var failedStep = stack.Integration.ReadLatestMergeStep(job)!;
        for (var rung = 1; rung <= 3; rung++) SeedRetryReceipt(stack, id, delivery, rung);
        Assert.Equal(1, (await stack.Retries.RunOnceAsync()).Parked);
        if (!relocate)
        {
            var repair = Assert.Single(stack.Scanner.ScanAutomationJobsWithArchive(_watchPath),
                card => card.CreationSource?.StartsWith("gate-host-repair:", StringComparison.Ordinal) == true);
            TaskJsonFile.UpdateField(repair.FolderPath, "state", TaskStates.Completed,
                NullLogger<GateEnvironmentRetryServiceTests>.Instance);
            stack.Scanner.InvalidateCache();
        }

        // Keep the original fingerprint readable while the timeline is unavailable.
        stack.Pipeline.RecordStep(job.FolderPath, failedStep);
        var timelinePath = TaskPaths.TimelineLog(job.FolderPath);
        var savedTimeline = timelinePath + ".saved";
        File.Move(timelinePath, savedTimeline);
        Directory.CreateDirectory(timelinePath);
        try
        {
            var blocked = await stack.Retries.RetryNowAsync(job);
            Assert.Equal(GateEnvironmentRetryReasons.ReplayReceiptUnavailable, blocked.Code);
            Assert.Equal("pending", blocked.ReplayState);
            Assert.Equal(0, stack.Gate.Invocations);
        }
        finally
        {
            Directory.Delete(timelinePath);
            File.Move(savedTimeline, timelinePath);
        }

        if (relocate)
        {
            var unavailable = Build(alternateHost: "new-gate");
            var blocked = await unavailable.Retries.RetryNowAsync(unavailable.Scanner.FindJob(id, _watchPath)!);
            Assert.Equal(GateEnvironmentRetryReasons.ReplayChanged, blocked.Code);
            Assert.Equal(0, (await unavailable.Retries.RunOnceAsync()).Retried);
            Assert.Equal(0, unavailable.Gate.Invocations);
        }
        if (relocate)
        {
            // Same reserved section, different SshHost: the reservation pins the host.
            var replaced = Build(secondAlternateHost: "replaced-gate");
            var blocked = await replaced.Retries.RetryNowAsync(replaced.Scanner.FindJob(id, _watchPath)!);
            Assert.Equal(GateEnvironmentRetryReasons.ReplayChanged, blocked.Code);
            Assert.Equal(0, (await replaced.Retries.RunOnceAsync()).Retried);
            Assert.Equal(0, replaced.Gate.Invocations);

            // A reservation saved before the host pin cannot prove its host and is refused.
            var legacy = Build(alternateHost: "new-gate", secondAlternateHost: reservedHost);
            var legacyJob = legacy.Scanner.FindJob(id, _watchPath)!;
            var pinned = legacy.Retries.Evaluate(legacyJob, legacy.Integration.BuildLookup([legacyJob])[legacyJob.TaskKey],
                GateEnvironmentRetryOptions.Default).Host!;
            var unpinned = pinned with
            {
                ReplayReservations = pinned.ReplayReservations.ToDictionary(
                    entry => entry.Key, entry => entry.Value with { RelocationHost = null }),
            };
            Assert.True(GateEnvironmentHostRepairs.TryWrite(_watchPath, pinned, unpinned));
            var refused = await legacy.Retries.RetryNowAsync(legacyJob);
            Assert.Equal(GateEnvironmentRetryReasons.ReplayChanged, refused.Code);
            Assert.Equal(0, (await legacy.Retries.RunOnceAsync()).Retried);
            Assert.Equal(0, legacy.Gate.Invocations);
            Assert.True(GateEnvironmentHostRepairs.TryWrite(_watchPath,
                GateEnvironmentHostRepairs.Read(_watchPath, pinned.Host, pinned.Fingerprint), pinned));
        }

        var restarted = Build(alternateHost: relocate ? "new-gate" : null,
            secondAlternateHost: relocate ? reservedHost : null);
        job = restarted.Scanner.FindJob(id, _watchPath)!;
        var status = restarted.Integration.BuildLookup([job])[job.TaskKey];
        var reserved = restarted.Retries.Evaluate(job, status, GateEnvironmentRetryOptions.Default);
        Assert.Equal(relocate, reserved.Facts.HostRelocationSpent);
        Assert.Equal(!relocate, reserved.Facts.HostRecoverySpent);
        Assert.Equal(3, reserved.Host!.AttemptsSpent);
        var reservation = Assert.Single(reserved.Host.ReplayReservations).Value;
        if (resumeByOperator)
        {
            using var factory = RetryEndpointFactory(restarted);
            var transitions = factory.Services.GetRequiredService<TaskTransitionService>();
            var actor = OperatorActor.ForApiToken("test-account", "test-token-id", "test-owner");
            GateEnvironmentRetryResult queued;
            using (OperatorActorScope.Enter(actor))
                queued = await restarted.Retries.QueueOperatorRetryAsync(
                    job, actor.Actor, transitions, new CancellationToken(canceled: true));
            Assert.Equal(reservation.Id, queued.ReplayId);
            await WaitForReplayAsync(restarted.Retries, job);
            var interrupted = Assert.Single(restarted.Timeline.ReadAll(job.FolderPath),
                entry => entry.Details?.GetValueOrDefault("replayState") == "interrupted");
            Assert.Equal(actor.Actor, interrupted.Actor);
            Assert.Equal(reservation.Id, interrupted.Details![GateEnvironmentRetryReceipts.ReplayIdKey]);
            Assert.Equal(0, restarted.Gate.Invocations);

            Assert.Equal(GateEnvironmentRetryStatus.Replayed, (await restarted.Retries.RetryNowAsync(job)).Status);
        }
        else
            Assert.Equal(1, (await restarted.Retries.RunOnceAsync()).Retried);

        Assert.Equal(1, restarted.Gate.Invocations);
        Assert.Equal(relocate ? "RemoteGate:ShardHosts:1" : null, restarted.Gate.RelocationSection);
        var receipt = Assert.Single(Receipts(restarted, id),
            entry => entry.Details?.ContainsKey(GateEnvironmentRetryReceipts.ReplayIdKey) == true);
        Assert.Equal(reservation.Id, receipt.Details![GateEnvironmentRetryReceipts.ReplayIdKey]);
        Assert.Equal("0", receipt.Details[GateEnvironmentRetryReceipts.RungKey]);
        var host = GateEnvironmentHostRepairs.Read(job.WatchPath, reserved.Host.Host, reserved.Host.Fingerprint);
        Assert.Single(relocate ? host.RelocatedDeliveries : host.ReplayedDeliveries);
        Assert.Equal(relocate ? reserved.Host.AttemptsSpent : 0, host.AttemptsSpent);
        Assert.Equal(relocate, host.Quarantined);
        Assert.Empty(host.ReplayReservations);
        Assert.True(IsAncestor(delivery, "develop"));
        Assert.Equal(0, (await restarted.Retries.RunOnceAsync()).Retried);
    }

    private WebApplicationFactory<Program> RetryEndpointFactory(Stack stack)
        => new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Test");
                builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(
                    new Dictionary<string, string?>
                    {
                        ["TaskRepository"] = _root,
                        ["Security:Profile"] = "local",
                        ["WatchPaths:0:Name"] = Project,
                        ["WatchPaths:0:Path"] = _watchPath,
                        ["WatchPaths:0:RootPath"] = _repo,
                        ["WatchPaths:0:RepositoryPath"] = _repo,
                    }));
                builder.ConfigureTestServices(services =>
                {
                    services.RemoveAll<GateEnvironmentRetryService>();
                    services.AddSingleton(stack.Retries);
                });
            });

    private static HttpClient CreateRetryEndpointClient(WebApplicationFactory<Program> factory)
    {
        var client = factory.CreateClient();
        var session = factory.Services.GetRequiredService<AccessSecurityStore>()
            .Bootstrap(new BootstrapRequest("retry.owner", "correct horse battery staple!", null));
        client.DefaultRequestHeaders.Add("X-Client-Id", "local-default");
        client.DefaultRequestHeaders.Add("Cookie", $"{AccessSecurityStore.SessionCookieName}={session.SessionToken}");
        client.DefaultRequestHeaders.Add("Origin", "http://localhost");
        return client;
    }

    internal static async Task WaitForReplayAsync(GateEnvironmentRetryService retries, TaskInfo job)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (retries.IsReplayInFlight(job))
            await Task.Delay(20, timeout.Token);
    }

    private void MoveToFlatStore(Stack stack, string id, int number)
    {
        var original = Path.Combine(_watchPath, TaskStates.HumanReview, id);
        var target = TaskStorageLayout.JobDir(_watchPath, number, id);
        if (!Directory.Exists(original)) return;
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        Directory.Move(original, target);
        stack.Scanner.InvalidateCache();
    }

    [Fact]
    public async Task Sweep_WithoutAPassedReviewForTheDeliverySha_NeverReplays()
    {
        var stack = Build();
        SeedGateEnvironmentFailure(stack, "unreviewed", failedMinutesAgo: 600, passedReview: false);

        var sweep = await stack.Retries.RunOnceAsync();

        Assert.Equal(0, sweep.Candidates);
        Assert.Equal(0, stack.Gate.Invocations);
        Assert.Empty(Receipts(stack, "unreviewed"));
    }

    [Fact]
    public async Task Sweep_ForABuildGateFailure_IsNotItsBusiness()
    {
        var stack = Build();
        SeedGateEnvironmentFailure(
            stack,
            "product",
            failedMinutesAgo: 600,
            failureCode: AcceptedIntegrationFailureCodes.BuildGateFailed);

        var sweep = await stack.Retries.RunOnceAsync();

        Assert.Equal(0, sweep.Candidates);
        Assert.Equal(0, stack.Gate.Invocations);
    }

    [Theory]
    [InlineData("repository lint failed")]
    [InlineData("  Failed Product.Tests.ReportsCrash(message: csc exited with code 139) [12 ms]")]
    public async Task Repeated_product_failure_does_not_spend_a_host_repair_attempt(string output)
    {
        if (OperatingSystem.IsWindows()) return;
        var definition = Directory.CreateDirectory(Path.Combine(_repo, ".agent-studio")).FullName;
        File.WriteAllText(Path.Combine(definition, "project.yml"), """
            schemaVersion: 1
            stack: [shell]
            commands:
              prepare: .agent-studio/prepare
              build: [sh .agent-studio/check]
              test: []
              lint: []
            """);
        File.WriteAllText(Path.Combine(definition, "prepare"), "#!/bin/sh\nexit 0\n");
        File.WriteAllText(Path.Combine(definition, "check"),
            $"#!/bin/sh\nif test -f product.txt; then printf '%s\\n' '{output}' >&2; exit 1; fi\n");
        Git(_repo, "add", "-A");
        Git(_repo, "commit", "-m", "gate fixture");
        var baseline = Git(_repo, "rev-parse", "HEAD");
        var stack = Build();
        var delivery = SeedGateEnvironmentFailure(stack, "product", failedMinutesAgo: 600);
        var card = stack.Scanner.FindJob("product", _watchPath)!;
        var runner = new BuildTestGateRunner(NullLogger<BuildTestGateRunner>.Instance,
            BuildTestMachineGateMode.BypassForHermeticTest, Path.Combine(_root, "gate-cache"));
        var result = await runner.RunAsync(new BuildTestGateRequest(_repo, delivery, "merge-into-develop-build-gate")
        {
            JobId = card.Id,
            DiffBaseSha = baseline,
        }, null, null, PostStepMode.Fail, TimeSpan.FromMinutes(1), CancellationToken.None);
        Assert.Equal(BuildTestGateVerdict.Fail, result.Verdict);
        Assert.Contains("clean-repeat=red", result.Reason);
        IntegrationGateReceipts.Record(card.FolderPath, "pre-develop-build-gate", result);
        var log = File.ReadAllText(Assert.Single(Directory.GetFiles(Path.Combine(card.FolderPath, "post-steps"), "*.log")));
        Assert.Equal(GateFailureClasses.Product, GateFailureTriagePolicy.Classify(log).Class);
        var blocked = MergeIntoDevelopRunner.PreMainGateBlocked(result, result.Reason);
        Assert.Equal(AcceptedIntegrationFailureCodes.BuildGateFailed, blocked.FailureCode);
        var step = stack.Integration.ReadLatestMergeStep(card)!;
        stack.Pipeline.RecordStep(card.FolderPath, step with
        {
            FailureCode = blocked.FailureCode,
            Verdict = "gate-failed",
            Reason = blocked.Error,
        });

        var sweep = await stack.Retries.RunOnceAsync();

        Assert.Equal(0, sweep.Candidates);
        Assert.Equal(0, stack.Gate.Invocations);
        Assert.Empty(Receipts(stack, "product"));
        Assert.Empty(GateEnvironmentHostRepairs.ReadEntries(_watchPath));
    }

    [Fact]
    public async Task RetryNow_ReplaysImmediatelyWhileTheLadderIsStillBackingOff()
    {
        var stack = Build();
        var delivery = SeedGateEnvironmentFailure(stack, "operator", failedMinutesAgo: 1);
        var job = stack.Scanner.FindJob("operator", _watchPath)!;
        var authorityKey = job.Key ?? job.TaskKey;
        var review = Assert.Single(stack.Authority.GetTaskProjection(authorityKey).ReviewAttempts);
        Assert.Equal(delivery, review.Subject.ExpectedResultSha);
        Assert.Equal(ReviewTerminalOutcome.Pass, review.Outcome);
        var reviewsBefore = 1;

        var result = await stack.Retries.RetryNowAsync(job);

        Assert.Equal(GateEnvironmentRetryStatus.Replayed, result.Status);
        Assert.Equal(delivery, result.DeliverySha);
        Assert.True(result.Outcome!.Value.IsSuccessfulIntegration());
        Assert.True(IsAncestor(delivery, "develop"));
        Assert.Equal(reviewsBefore, stack.Authority.GetTaskProjection(authorityKey).ReviewAttempts.Count);
        Assert.Equal(
            GateEnvironmentRetrySources.Operator,
            Assert.Single(Receipts(stack, "operator")).Details![GateEnvironmentRetryReceipts.SourceKey]);
    }

    [Fact]
    public async Task RetryNow_AfterTornNugetGateFailure_ReplaysTheUnchangedPassedDelivery()
    {
        var stack = Build();
        var missingPath =
            @"C:\Users\runner\AppData\Local\Temp\agentstudio-preparation-cache\.runs\" +
            @"9a82d10f\nuget\example.package\1.0.0\example.package.1.0.0.nupkg";
        var delivery = SeedGateEnvironmentFailure(
            stack,
            "torn-nuget",
            failedMinutesAgo: 1,
            failureReason: $"NuGet.targets(198,5): error : Could not find file '{missingPath}'.");
        var job = stack.Scanner.FindJob("torn-nuget", _watchPath)!;
        var reviewAttempts = stack.Authority.GetTaskProjection(job.TaskKey).ReviewAttempts.Count;

        var result = await stack.Retries.RetryNowAsync(job);

        Assert.Equal(GateEnvironmentRetryStatus.Replayed, result.Status);
        Assert.Equal(delivery, result.DeliverySha);
        Assert.True(result.Outcome!.Value.IsSuccessfulIntegration());
        Assert.Equal(reviewAttempts, stack.Authority.GetTaskProjection(job.TaskKey).ReviewAttempts.Count);
    }

    [Fact]
    public async Task RetryNow_WhileASweepReplayIsRunning_IsRefusedAndDoesNotSpendASecondRung()
    {
        using var gateEntered = new SemaphoreSlim(0, 1);
        using var releaseGate = new SemaphoreSlim(0, 1);
        var stack = Build(onGateRun: () =>
        {
            gateEntered.Release();
            releaseGate.Wait(TimeSpan.FromSeconds(30));
        });
        SeedGateEnvironmentFailure(stack, "concurrent", failedMinutesAgo: 600);
        var job = stack.Scanner.FindJob("concurrent", _watchPath)!;

        // The scripted gate blocks synchronously, and the runner reaches it
        // without an intervening await, so the sweep needs its own thread.
        var sweep = Task.Run(() => stack.Retries.RunOnceAsync());
        Assert.True(await gateEntered.WaitAsync(TimeSpan.FromSeconds(30)), "the sweep never entered the gate");

        var concurrent = await stack.Retries.RetryNowAsync(job);
        releaseGate.Release();
        var completed = await sweep;

        Assert.Equal(GateEnvironmentRetryStatus.AlreadyRunning, concurrent.Status);
        Assert.Equal(1, completed.Retried);
        // One rung, one merge: the operator click must not double-spend the
        // budget or race a second merge into the integration branch.
        Assert.Single(Receipts(stack, "concurrent"));
        Assert.Equal(1, stack.Gate.Invocations);
    }

    [Fact]
    public async Task Retry_endpoint_publishes_after_request_cancellation()
    {
        var origin = Path.Combine(_root, "origin.git");
        Git(_root, "init", "--bare", "-b", "develop", origin);
        Git(_repo, "remote", "add", "origin", origin);
        Git(_repo, "push", "-u", "origin", "develop");
        using var requestAborted = new CancellationTokenSource();
        using var gateEntered = new SemaphoreSlim(0, 1);
        using var releaseGate = new SemaphoreSlim(0, 1);
        var stack = Build(catalogReplay: true, onGateRun: () =>
        {
            gateEntered.Release();
            Assert.True(releaseGate.Wait(TimeSpan.FromSeconds(30)));
        });
        const string id = "disconnected-retry";
        var delivery = SeedGateEnvironmentFailure(stack, id, failedMinutesAgo: 3);
        var job = stack.Scanner.FindJob(id, _watchPath)!;
        using var factory = RetryEndpointFactory(stack);
        using var client = CreateRetryEndpointClient(factory);

        var request = factory.Server.SendAsync(context =>
        {
            context.Request.Method = "POST";
            context.Request.Scheme = "http";
            context.Request.Host = new HostString("localhost");
            context.Request.Path = $"/api/tasks/{id}/integration/retry";
            context.Request.QueryString = new QueryString(
                $"?watchPath={Uri.EscapeDataString(_watchPath)}");
            foreach (var header in client.DefaultRequestHeaders)
                context.Request.Headers[header.Key] = header.Value.ToArray();
            context.RequestAborted = requestAborted.Token;
        });
        try
        {
            Assert.True(await gateEntered.WaitAsync(TimeSpan.FromSeconds(30)));
            requestAborted.Cancel();
        }
        finally
        {
            releaseGate.Release();
        }

        var response = await request.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(StatusCodes.Status202Accepted, response.Response.StatusCode);
        await WaitForReplayAsync(stack.Retries, job);

        var publication = stack.Pipeline.Read(job.FolderPath)!.Steps
            .Last(step => step.StepId == PipelineCatalogue.MergeIntoDevelopPushStepId);
        Assert.True(publication.Status == PipelineStepStatus.Passed, publication.Reason);
        Assert.Equal(0, RunGit(origin, "merge-base", "--is-ancestor", delivery, "develop"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Admitted_routed_finding_replays_once_after_restart(bool useOperatorEndpoint)
    {
        const string id = "routed-finding";
        var original = Build();
        var (delivery, decisionId) = await SeedRoutedFindingAsync(original, id);

        using var gateEntered = new SemaphoreSlim(0, 1);
        using var releaseGate = new SemaphoreSlim(0, 1);
        var restarted = Build(onGateRun: () =>
        {
            gateEntered.Release();
            Assert.True(releaseGate.Wait(TimeSpan.FromSeconds(30)));
        });
        var job = restarted.Scanner.FindJob(id, _watchPath)!;

        if (useOperatorEndpoint)
        {
            using var factory = RetryEndpointFactory(restarted);
            using var client = CreateRetryEndpointClient(factory);

            var url = $"/api/tasks/{id}/integration/retry?watchPath={Uri.EscapeDataString(_watchPath)}";
            var request = client.PostAsync(url, null).WaitAsync(TimeSpan.FromSeconds(5));
            try
            {
                Assert.True(await gateEntered.WaitAsync(TimeSpan.FromSeconds(30)));
                using var response = await request;
                Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
                var body = await response.Content.ReadFromJsonAsync<JsonElement>();
                Assert.Equal("queued", body.GetProperty("status").GetString());
                Assert.Equal("queued", body.GetProperty("replayState").GetString());
                Assert.Equal(decisionId, body.GetProperty("admissionReceipt").GetProperty("decisionRunId").GetString());
                var replayId = body.GetProperty("replayId").GetString();
                Assert.False(string.IsNullOrEmpty(replayId));
                Assert.Equal(replayId, Assert.Single(Receipts(restarted, id)).Details!["replayId"]);
                Assert.DoesNotContain(restarted.Timeline.ReadAll(job.FolderPath),
                    entry => entry.Kind == TimelineEventKinds.IntegrationSucceeded
                        && entry.Details?.GetValueOrDefault("replayId") == replayId);

                using var duplicate = await client.PostAsync(url, null).WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
                var conflict = await duplicate.Content.ReadFromJsonAsync<JsonElement>();
                Assert.Equal(GateEnvironmentRetryReasons.AlreadyRunning, conflict.GetProperty("code").GetString());
                Assert.Equal(0, (await restarted.Retries.RunOnceAsync()).Retried);
            }
            finally
            {
                releaseGate.Release();
                await WaitForReplayAsync(restarted.Retries, job);
            }
        }
        else
        {
            var sweep = Task.Run(() => restarted.Retries.RunOnceAsync());
            try
            {
                Assert.True(await gateEntered.WaitAsync(TimeSpan.FromSeconds(30)));
                var concurrent = await restarted.Retries.RetryNowAsync(job);
                Assert.Equal(GateEnvironmentRetryStatus.AlreadyRunning, concurrent.Status);
                Assert.Equal("running", concurrent.ReplayState);
                Assert.Equal(decisionId, concurrent.AdmissionReceipt?.DecisionRunId);
            }
            finally { releaseGate.Release(); }

            Assert.Equal(1, (await sweep).Retried);
        }

        Assert.Equal(1, restarted.Gate.Invocations);
        var receipt = Assert.Single(Receipts(restarted, id));
        Assert.Equal(delivery, receipt.Details!["deliverySha"]);
        Assert.Equal(decisionId, receipt.Details["admissionDecisionRunId"]);
        Assert.Equal("AGT-4366", receipt.Details["followUpTaskKey"]);
        if (useOperatorEndpoint)
            Assert.Contains(restarted.Timeline.ReadAll(job.FolderPath),
                entry => entry.Kind == TimelineEventKinds.IntegrationSucceeded
                    && entry.Details?.GetValueOrDefault("replayId") == receipt.Details["replayId"]);
        Assert.True(IsAncestor(delivery, "develop"));
        var after = Build();
        Assert.Equal(0, (await after.Retries.RunOnceAsync()).Retried);
        Assert.Equal("settled", (await after.Retries.RetryNowAsync(after.Scanner.FindJob(id, _watchPath)!)).ReplayState);
        var review = Assert.Single(after.Authority.GetTaskProjection(after.TaskKey(id), includeArchived: true).ReviewAttempts);
        Assert.Equal(ReviewTerminalOutcome.ProductFailure, review.Outcome);
        Assert.Single(Receipts(after, id));
        Assert.Equal(0, after.Gate.Invocations);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Admitted_pass_replays_with_only_the_journaled_settlement(bool byOperator)
    {
        const string id = "journal-only-admission";
        var stack = Build();
        var (delivery, decisionId) = await SeedRoutedFindingAsync(stack, id, "journal-only");
        var job = stack.Scanner.FindJob(id, _watchPath)!;
        Assert.False(File.Exists(RemoteDeliverySettlementStore.PathFor(job.FolderPath)));

        if (byOperator)
        {
            using var factory = RetryEndpointFactory(stack);
            using var client = CreateRetryEndpointClient(factory);
            using var response = await client.PostAsync(
                $"/api/tasks/{id}/integration/retry?watchPath={Uri.EscapeDataString(_watchPath)}", null);
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
            var body = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("queued", body.GetProperty("status").GetString());
            await WaitForReplayAsync(stack.Retries, job);
        }
        else
            Assert.Equal(1, (await stack.Retries.RunOnceAsync()).Retried);

        Assert.True(IsAncestor(delivery, "develop"));
        Assert.Equal(1, stack.Gate.Invocations);
        var receipt = Assert.Single(Receipts(stack, id));
        Assert.Equal(decisionId, receipt.Details!["admissionDecisionRunId"]);
        Assert.Equal("AcceptAndIntegrate", receipt.Details["admissionDisposition"]);
        Assert.Single(stack.Authority.GetTaskProjection(stack.TaskKey(id)).ReviewAttempts);
    }

    [Theory]
    [InlineData("blocking", "review-admission-refused")]
    [InlineData("changed-result", "review-admission-obsolete")]
    [InlineData("changed-target", "review-admission-obsolete")]
    [InlineData("newer-review", "review-admission-obsolete")]
    [InlineData("pending", "review-admission-pending")]
    [InlineData("missing-routing", "review-admission-follow-up-pending")]
    [InlineData("missing-settlement", "review-admission-settlement-unavailable")]
    [InlineData("missing-degraded-settlement", "review-admission-settlement-unavailable")]
    public async Task Both_retry_paths_refuse_an_admission_that_cannot_be_reused(string scenario, string code)
    {
        const string id = "refused-finding";
        var stack = Build();
        var (delivery, decisionId) = await SeedRoutedFindingAsync(stack, id, scenario);
        var job = stack.Scanner.FindJob(id, _watchPath)!;

        Assert.Equal(0, (await stack.Retries.RunOnceAsync()).Retried);
        var refusal = await stack.Retries.RetryNowAsync(job);

        Assert.Equal(GateEnvironmentRetryStatus.NoPassedReview, refusal.Status);
        Assert.Equal(code, refusal.Code);
        Assert.Equal("refused", refusal.ReplayState);
        Assert.NotNull(refusal.AdmissionReceipt);
        if (scenario == "newer-review")
        {
            var latest = stack.Authority.GetTaskProjection(stack.TaskKey(id)).CurrentReviewAttempt!;
            var admission = refusal.AdmissionReceipt;
            Assert.Equal(latest.AttemptId, admission.ReviewAttemptId);
            Assert.Equal(decisionId, admission.DecisionRunId);
            Assert.Equal(TransitionAction.FindingRound.ToString(), admission.Disposition);
            Assert.Equal("Newer review decision.", admission.Reason);
            Assert.Null(admission.FollowUpTaskKey);
        }
        Assert.NotEmpty(refusal.Reason);
        if (code == "review-admission-settlement-unavailable")
        {
            Assert.Contains("decision admitted this delivery", refusal.Reason);
            Assert.Contains("then retry integration", refusal.Reason);
        }
        Assert.Empty(Receipts(stack, id));
        Assert.Equal(0, stack.Gate.Invocations);
        Assert.False(IsAncestor(delivery, "develop"));
    }

    /// <summary>
    /// AGT-5438: the gate host answers again, but the replay of the waiting card
    /// is refused for good. The wait ends once instead of holding the card.
    /// </summary>
    [Theory]
    [InlineData(true, "The current delivery has no settled passed review to reuse.")]
    [InlineData(false, "Gate-environment integration retries are disabled for this server.")]
    public async Task Final_refusal_ends_the_gate_host_wait_once(bool retriesEnabled, string refusal)
    {
        const string id = "host-wait-final";
        var clock = new FakeTimeProvider();
        var hostHealth = new GateHostOutageMonitor(clock);
        var stack = Build(hostHealth: hostHealth, retriesEnabled: retriesEnabled);
        // The disabled server refuses even a delivery whose review passed.
        var delivery = SeedGateEnvironmentFailure(stack, id, failedMinutesAgo: 6, state: TaskStates.AutoReview,
            passedReview: !retriesEnabled);
        var path = await WaitForGateHostAsync(stack, hostHealth, clock, id, delivery);

        await stack.Retries.RunOnceAsync();

        var receipt = GateFailureRouter.ReadReceipt(stack.Scanner.FindJob(id, _watchPath)!.FolderPath)!;
        Assert.Equal(GateFailureRouteAction.ParkExhausted, receipt.Route!.Action);
        Assert.Equal("transport-gate-retry-spent", receipt.Route.Reason);
        Assert.EndsWith("The integration check cannot be repeated: " + refusal, receipt.ParkReason);
        var written = File.ReadAllText(path);
        var writtenAt = File.GetLastWriteTimeUtc(path);

        await stack.Retries.RunOnceAsync();

        Assert.Equal(written, File.ReadAllText(path));
        Assert.Equal(writtenAt, File.GetLastWriteTimeUtc(path));
        Assert.Equal(0, stack.Gate.Invocations);
    }

    /// <summary>The hosted loop must reach the waits too when the retries are disabled.</summary>
    [Fact]
    public async Task Disabled_retries_end_the_gate_host_wait_through_the_hosted_service()
    {
        const string id = "host-wait-hosted";
        var clock = new FakeTimeProvider();
        var hostHealth = new GateHostOutageMonitor(clock);
        var stack = Build(hostHealth: hostHealth, retriesEnabled: false);
        var delivery = SeedGateEnvironmentFailure(stack, id, failedMinutesAgo: 6, state: TaskStates.AutoReview);
        await WaitForGateHostAsync(stack, hostHealth, clock, id, delivery);
        var folder = stack.Scanner.FindJob(id, _watchPath)!.FolderPath;
        using var hosted = new GateEnvironmentRetryHostedService(stack.Scanner, stack.Retries,
            NullLogger<GateEnvironmentRetryHostedService>.Instance, hostHealth);

        await hosted.StartAsync(CancellationToken.None);
        try
        {
            for (var i = 0; i < 300 && GateFailureRouter.ReadReceipt(folder)?.Route?.Action
                     != GateFailureRouteAction.ParkExhausted; i++)
                await Task.Delay(100);
        }
        finally { await hosted.StopAsync(CancellationToken.None); }

        Assert.Equal(GateFailureRouteAction.ParkExhausted, GateFailureRouter.ReadReceipt(folder)!.Route!.Action);
    }

    [Fact]
    public async Task Changeable_refusal_keeps_the_gate_host_wait_and_names_the_refusal()
    {
        const string id = "host-wait-pending";
        var clock = new FakeTimeProvider();
        var hostHealth = new GateHostOutageMonitor(clock);
        var stack = Build(hostHealth: hostHealth);
        var (delivery, _) = await SeedRoutedFindingAsync(stack, id, "pending", TaskStates.AutoReview);
        var path = await WaitForGateHostAsync(stack, hostHealth, clock, id, delivery);
        var card = stack.Scanner.FindJob(id, _watchPath)!;
        var routedAt = GateFailureRouter.ReadReceipt(card.FolderPath)!.RoutedAt;

        await stack.Retries.RunOnceAsync();

        const string detail = "Waiting for the gate host to answer. Last retry refused: "
            + "The review or integration admission decision is still pending.";
        var receipt = GateFailureRouter.ReadReceipt(card.FolderPath)!;
        Assert.Equal(GateFailureRouteAction.WaitForGateHost, receipt.Route!.Action);
        Assert.Equal(detail, receipt.ParkReason);
        Assert.Equal(routedAt, receipt.RoutedAt);
        Assert.StartsWith(detail, stack.Integration.BuildLookup([card])[card.TaskKey].Detail);
        var writtenAt = File.GetLastWriteTimeUtc(path);

        await stack.Retries.RunOnceAsync();

        Assert.Equal(writtenAt, File.GetLastWriteTimeUtc(path));
        Assert.Equal(0, stack.Gate.Invocations);
    }

    /// <summary>
    /// Routes the card's transport failure during an open outage, then lets the
    /// host answer. Returns the path of the triage receipt.
    /// </summary>
    private async Task<string> WaitForGateHostAsync(Stack stack, GateHostOutageMonitor hostHealth,
        FakeTimeProvider clock, string id, string deliverySha)
    {
        var card = stack.Scanner.FindJob(id, _watchPath)!;
        var postSteps = Path.Combine(card.FolderPath, "post-steps");
        Directory.CreateDirectory(postSteps);
        File.WriteAllText(Path.Combine(postSteps, "pre-develop-build-gate-1.log"), GateFailureRouterTests.BindDelivery(
            GateFailureTriagePolicyTests.Fixture("environment-transport.derived.log"), deliverySha));
        stack.Pipeline.RecordStep(card.FolderPath, stack.Integration.ReadLatestMergeStep(card)! with
        {
            Reason = "Remote gate transport failure: ssh exited 255: Connection refused",
        });
        for (var attempt = 0; attempt < 3; attempt++)
            hostHealth.TransportFailed("ssh: connect to host gate port 22: Connection refused");
        var router = new GateFailureRouter(stack.Integration, stack.Pipeline, stack.Settings, stack.Timeline,
            stack.Configuration, NullLogger<GateFailureRouter>.Instance, time: clock, retries: stack.Retries,
            hostHealth: hostHealth);
        var routing = await router.RouteAsync(card, stack.Integration.BuildLookup([card])[card.TaskKey]);
        Assert.Equal(GateFailureRouteAction.WaitForGateHost, routing.Route.Action);
        clock.Advance(TimeSpan.FromMinutes(1));
        hostHealth.Reachable();
        return Path.Combine(postSteps, GateFailureTriageReceipt.FileName);
    }

    [Fact]
    public async Task RetryNow_CannotReplenishAQuarantinedHostBudget()
    {
        var stack = Build(gateEnvironmentFails: true);
        var delivery = SeedGateEnvironmentFailure(stack, "unpark", failedMinutesAgo: 600);
        for (var rung = 1; rung <= 3; rung++) SeedRetryReceipt(stack, "unpark", delivery, rung);
        Assert.Equal(1, (await stack.Retries.RunOnceAsync()).Parked);

        var job = stack.Scanner.FindJob("unpark", _watchPath)!;
        var result = await stack.Retries.RetryNowAsync(job);

        Assert.Equal(GateEnvironmentRetryStatus.NotApplicable, result.Status);
        Assert.Equal(GateEnvironmentRetryReasons.HostQuarantined, result.Code);
        Assert.Equal(0, stack.Gate.Invocations);
        Assert.Equal(0, (await stack.Retries.RunOnceAsync()).Retried);
    }

    [Fact]
    public async Task RetryNow_ForACardWithoutAGateEnvironmentFailure_IsRefused()
    {
        var stack = Build();
        SeedGateEnvironmentFailure(
            stack,
            "conflicted",
            failedMinutesAgo: 600,
            failureCode: AcceptedIntegrationFailureCodes.MergeConflict);
        var job = stack.Scanner.FindJob("conflicted", _watchPath)!;

        var result = await stack.Retries.RetryNowAsync(job);

        Assert.Equal(GateEnvironmentRetryStatus.NotApplicable, result.Status);
        Assert.Equal(0, stack.Gate.Invocations);
    }

    /// <summary>
    /// AGT-4802: a rolled-back rebase attribution write parks the passed
    /// delivery in Escalated. Retry integration replays the same delivery with
    /// the same review, for the typed park and for a park recorded before the
    /// typed reason existed. A failed rollback still needs manual repair.
    /// </summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task RetryNow_AfterARolledBackRebaseAttributionFailure_ReplaysTheParkedDelivery(
        bool typedPark, bool rollbackFailed)
    {
        var stack = Build();
        var reason = rollbackFailed
            ? "Mechanical rebase attribution could not be persisted after 3 attempt(s) (commit-state-write-failed "
              + "in task.json commits[]: IOException: sharing violation) and rollback failed (missing rollback anchor); "
              + AcceptedIntegrationFailureCodes.RebaseAttributionManualRepair + "."
            : "Mechanical rebase attribution could not be persisted after 3 attempt(s) (commit-state-write-failed "
              + "in task.json commits[]: IOException: sharing violation); develop was rolled back and nothing was pushed.";
        var delivery = SeedGateEnvironmentFailure(stack, "attribution", failedMinutesAgo: 1,
            failureCode: AcceptedIntegrationFailureCodes.RebaseAttributionFailed,
            state: TaskStates.Escalated, failureReason: reason);
        var job = stack.Scanner.FindJob("attribution", _watchPath)!;
        var status = stack.Integration.BuildLookup([job])[job.TaskKey];
        Assert.Equal(AcceptedIntegrationFailureCodes.RebaseAttributionFailed, status.Failure?.Code);
        Assert.Equal(!rollbackFailed, status.Failure?.ReplayAvailable);
        var parkReason = RemoteDeliveryParkReason.ReplayableRebaseAttribution(reason);
        Assert.Equal(rollbackFailed, parkReason is null);
        ParkedBlockerMarker.Write(job.FolderPath, ParkedBlockerCatalog.Build(TaskStates.Escalated,
            typedPark ? parkReason ?? reason : "The delivery could not be integrated: " + reason,
            new DateTime(2026, 12, 7, 12, 40, 39, DateTimeKind.Utc), LaneChangeCauses.AcceptanceIntegrationFailed,
            AcceptedIntegrationFailureCodes.RebaseAttributionFailed)!);
        if (typedPark && !rollbackFailed)
        {
            var park = ParkedBlockerMarker.TryRead(job.FolderPath)!;
            Assert.Equal(AcceptedIntegrationFailureCodes.RebaseAttributionFailed, park.BlockerType);
            Assert.Contains("commit-state-write-failed in task.json commits[]: IOException", park.Reason);
            Assert.Contains("Use Retry integration", park.Reason);
        }
        var reviews = stack.Authority.GetTaskProjection(job.Key ?? job.TaskKey).ReviewAttempts.Count;

        var result = await stack.Retries.RetryNowAsync(job);

        if (rollbackFailed)
        {
            Assert.Equal(GateEnvironmentRetryStatus.NotApplicable, result.Status);
            Assert.NotEqual(GateEnvironmentRetryReasons.HumanHold, result.Code);
            Assert.False(IsAncestor(delivery, "develop"));
            return;
        }
        Assert.Equal(GateEnvironmentRetryStatus.Replayed, result.Status);
        Assert.Equal(delivery, result.DeliverySha);
        Assert.True(result.Outcome!.Value.IsSuccessfulIntegration());
        Assert.True(IsAncestor(delivery, "develop"));
        Assert.Equal(reviews, stack.Authority.GetTaskProjection(job.Key ?? job.TaskKey).ReviewAttempts.Count);
        var receipt = Assert.Single(Receipts(stack, "attribution"));
        Assert.Contains($"[{AcceptedIntegrationFailureCodes.RebaseAttributionFailed}]", receipt.Summary);
        Assert.Contains("commit-state-write-failed", receipt.Summary);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Stale_recovery_custody_grants_retry_only_for_the_exact_settled_delivery(bool matches)
    {
        var stack = Build();
        var sha = SeedGateEnvironmentFailure(stack, "stale-recovery", 600,
            passedReview: false, state: TaskStates.AutoReview);
        var job = stack.Scanner.FindJob("stale-recovery", _watchPath)!;
        var run = stack.Authority.AcquireRun(stack.TaskKey(job.Id), "PROJ-001", null,
            "runner", "host", 600, "stale-run").RunAttempt!;
        Assert.True(stack.Authority.SettleRun(new SettleRunAttemptRequest
        {
            Write = new AttemptWriteReference(run.AttemptId, run.LastFence, run.AuthorityEpoch, "settle-stale"),
            Outcome = "done", ResultSha = sha,
        }).Accepted);
        var subject = ReviewSubjectStore.Read(job.FolderPath)!;
        ReviewSubjectStore.Write(job.FolderPath, subject with { RunAttemptId = run.AttemptId });
        new StaleVerdictRecovery($"{(matches ? run.AttemptId : "older-run")}:{sha}",
            "old-verdict", "waiting-retry").Write(job);
        var status = stack.Integration.BuildLookup([job])[job.TaskKey];
        var evaluation = stack.Retries.Evaluate(job, status, stack.Retries.Options);
        Assert.False(evaluation.Facts.ReviewPassed);
        Assert.Equal(matches, evaluation.Facts.IntegrationBeforeFreshReview);
        Assert.Equal(matches ? GateEnvironmentRetryAction.Retry : GateEnvironmentRetryAction.Ignore,
            GateEnvironmentRetryPolicy.Decide(evaluation.Facts).Action);
    }

    [Fact]
    public async Task RetryNow_WithoutAPassedReviewForTheDeliverySha_IsRefused()
    {
        var stack = Build();
        SeedGateEnvironmentFailure(stack, "no-review", failedMinutesAgo: 600, passedReview: false);
        var job = stack.Scanner.FindJob("no-review", _watchPath)!;

        var result = await stack.Retries.RetryNowAsync(job);

        Assert.Equal(GateEnvironmentRetryStatus.NoPassedReview, result.Status);
        Assert.Equal(result.DeliverySha, result.ComparedDeliverySha);
        Assert.Null(result.LatestAttempt);
        Assert.Equal(0, stack.Gate.Invocations);
    }

    [Fact]
    public async Task RetryNow_ReusesAGT2880PassedReviewFromPersistedAuthority()
    {
        var stack = Build();
        var delivery = SeedGateEnvironmentFailure(stack, "agt-2880-card", failedMinutesAgo: 600,
            passedReview: false, key: "AGT-2880");
        var fixture = File.ReadAllText(Path.Combine(AppContext.BaseDirectory,
            "Fixtures", "gate-environment-retry", "agt-2880-review-archive.json"));
        using var document = JsonDocument.Parse(fixture.Replace(
            "3577cfa1452274c845fc36efd72ad9ffd7712bdb", delivery, StringComparison.Ordinal));
        var authorityPath = Path.Combine(_root, AttemptAuthorityService.RelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(authorityPath)!);
        File.WriteAllText(authorityPath, JsonSerializer.Serialize(new
        {
            schemaVersion = 6,
            authorityEpoch = 1,
            reviewAttempts = document.RootElement.GetProperty("reviewAttempts").Clone(),
        }));
        stack = Build();

        // These attempt fields came from GET /api/attempts/tasks/AGT-2880,
        // which projects the persisted authority record for the real card.
        var projection = stack.Authority.GetTaskProjection("AGT-2880", includeArchived: true);
        var passed = Assert.Single(projection.ReviewAttempts);
        Assert.Equal(delivery, passed.Subject.ExpectedResultSha);
        Assert.Equal(ReviewTerminalOutcome.Pass, passed.Outcome);
        Assert.NotEqual("AGT-2880", stack.Scanner.FindJob("agt-2880-card", _watchPath)!.TaskKey);

        var result = await stack.Retries.RetryNowAsync(stack.Scanner.FindJob("agt-2880-card", _watchPath)!);

        Assert.Equal(GateEnvironmentRetryStatus.Replayed, result.Status);
        Assert.Equal(1, stack.Gate.Invocations);
        Assert.True(IsAncestor(delivery, "develop"));
    }

    [Fact]
    public async Task RetryNow_ReusesAnArchivedPassedReviewForTheSameDelivery()
    {
        var stack = Build();
        var delivery = SeedGateEnvironmentFailure(stack, "archived-review", failedMinutesAgo: 600,
            passedReview: false, key: "AGT-2880");
        var fixture = File.ReadAllText(Path.Combine(AppContext.BaseDirectory,
            "Fixtures", "gate-environment-retry", "agt-2880-review-archive.json"));
        var archivePath = Path.Combine(_root, ".metadata", "attempt-authority.archive-2026-09-25.json");
        Directory.CreateDirectory(Path.GetDirectoryName(archivePath)!);
        File.WriteAllText(archivePath,
            fixture.Replace("3577cfa1452274c845fc36efd72ad9ffd7712bdb", delivery, StringComparison.Ordinal));

        Assert.Empty(stack.Authority.GetTaskProjection("AGT-2880").ReviewAttempts);
        Assert.Single(stack.Authority.GetTaskProjection("AGT-2880", includeArchived: true).ReviewAttempts);
        var result = await stack.Retries.RetryNowAsync(stack.Scanner.FindJob("archived-review", _watchPath)!);

        Assert.Equal(GateEnvironmentRetryStatus.Replayed, result.Status);
        Assert.True(IsAncestor(delivery, "develop"));
    }

    [Fact]
    public async Task RetryNow_WhenReviewHistoryCannotBeRead_RefusesReplayWithoutAPassedReview()
    {
        var stack = Build();
        var delivery = SeedGateEnvironmentFailure(stack, "bad-archive", failedMinutesAgo: 600, passedReview: false);
        var archivePath = Path.Combine(_root, ".metadata", "attempt-authority.archive-2026-09-25.json");
        Directory.CreateDirectory(Path.GetDirectoryName(archivePath)!);
        File.WriteAllText(archivePath,
            "{ invalid archive");

        var result = await stack.Retries.RetryNowAsync(stack.Scanner.FindJob("bad-archive", _watchPath)!);

        Assert.Equal(GateEnvironmentRetryStatus.NoPassedReview, result.Status);
        Assert.Equal(delivery, result.ComparedDeliverySha);
        Assert.Null(result.LatestAttempt);
        // The authority archive index isolates damaged shards and returns no
        // review for this card. The replay must still fail closed.
        Assert.Contains("no settled passed review", result.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RetryNow_WhileAnAcceptanceIntegrationIsInFlight_IsRefusedByTheSamePolicyAsTheSweep()
    {
        var stack = Build();
        SeedGateEnvironmentFailure(stack, "in-flight", failedMinutesAgo: 600);
        // Exactly the state the accepted-integration backstop drives a card
        // through: the acceptance transaction already owns this merge.
        SetPhase(stack, "in-flight", LifecyclePhases.Integrating);
        var job = stack.Scanner.FindJob("in-flight", _watchPath)!;

        var result = await stack.Retries.RetryNowAsync(job);

        // The button overrides the backoff, never the eligibility: a second
        // merge into the integration branch would race the acceptance one.
        Assert.Equal(GateEnvironmentRetryStatus.NotApplicable, result.Status);
        Assert.Equal(GateEnvironmentRetryReasons.AcceptanceIntegrationInFlight, result.Code);
        Assert.Equal(0, stack.Gate.Invocations);
        Assert.Empty(Receipts(stack, "in-flight"));
    }

    [Fact]
    public async Task RetryNow_WhenTheLatestReviewForTheDeliveryShaFailed_IsRefusedDespiteTheOlderPass()
    {
        var stack = Build();
        var delivery = SeedGateEnvironmentFailure(stack, "overturned", failedMinutesAgo: 600);
        // The same delivery was reviewed again and the second round found a
        // product failure. The stale Pass must not license an integration.
        SettleAnotherReview(stack, "overturned", delivery, ReviewTerminalOutcome.ProductFailure);
        var job = stack.Scanner.FindJob("overturned", _watchPath)!;

        var result = await stack.Retries.RetryNowAsync(job);

        Assert.Equal(GateEnvironmentRetryStatus.NoPassedReview, result.Status);
        Assert.Equal(GateEnvironmentRetryReasons.NoPassedReview, result.Code);
        Assert.Equal(delivery, result.ComparedDeliverySha);
        Assert.Equal(ReviewTerminalOutcome.ProductFailure, result.LatestAttempt?.Outcome);
        Assert.NotNull(result.LatestAttempt?.TerminalAt);
        Assert.Equal(0, stack.Gate.Invocations);
        Assert.False(IsAncestor(delivery, "develop"), "an overturned review must not be reused");
    }

    [Fact]
    public async Task Sweep_WhenTheLatestReviewForTheDeliveryShaFailed_NeverReplays()
    {
        var stack = Build();
        var delivery = SeedGateEnvironmentFailure(stack, "overturned-sweep", failedMinutesAgo: 600);
        SettleAnotherReview(stack, "overturned-sweep", delivery, ReviewTerminalOutcome.ProductFailure);

        var sweep = await stack.Retries.RunOnceAsync();

        Assert.Equal(0, sweep.Candidates);
        Assert.Equal(0, sweep.Retried);
        Assert.Equal(0, stack.Gate.Invocations);
        Assert.False(IsAncestor(delivery, "develop"));
    }

    [Fact]
    public async Task RetryNow_WhenTheLatestReviewForTheDeliveryShaPassedAgain_Replays()
    {
        var stack = Build();
        var delivery = SeedGateEnvironmentFailure(stack, "re-passed", failedMinutesAgo: 600);
        // The mirror of the overturned case: a later round settled Pass again,
        // so "latest settled" is still a green light.
        SettleAnotherReview(stack, "re-passed", delivery, ReviewTerminalOutcome.Pass);
        var job = stack.Scanner.FindJob("re-passed", _watchPath)!;

        var result = await stack.Retries.RetryNowAsync(job);

        Assert.Equal(GateEnvironmentRetryStatus.Replayed, result.Status);
        Assert.True(IsAncestor(delivery, "develop"));
    }

    [Fact]
    public void Receipts_AreScopedToTheDeliveryShaTheyWereWrittenFor()
    {
        var stack = Build();
        var folder = Path.Combine(_watchPath, TaskStates.HumanReview, "ledger");
        Directory.CreateDirectory(folder);
        var current = new string('a', 40);
        var previous = new string('b', 40);
        GateEnvironmentRetryReceipts.RecordRetry(
            stack.Timeline, folder, previous, GateEnvironmentRetrySources.Sweep, 1, "older delivery");
        GateEnvironmentRetryReceipts.RecordRetry(
            stack.Timeline, folder, current, GateEnvironmentRetrySources.Sweep, 1, "current delivery");

        var ledger = GateEnvironmentRetryReceipts.Read(stack.Timeline, folder, current);

        // A new delivery is a new review and therefore a new ladder.
        Assert.Equal(1, ledger.AttemptsSpent);
        Assert.False(ledger.Parked);
        Assert.NotNull(ledger.LastAttemptAt);
    }

    [Fact]
    public void Receipts_of_a_resume_after_a_service_stop_spend_no_rung()
    {
        var stack = Build();
        var folder = Path.Combine(_watchPath, TaskStates.AutoReview, "ledger-shutdown");
        Directory.CreateDirectory(folder);
        var delivery = new string('a', 40);
        GateEnvironmentRetryReceipts.RecordRetry(
            stack.Timeline, folder, delivery, GateEnvironmentRetrySources.Shutdown, 0, "first restart");
        GateEnvironmentRetryReceipts.RecordRetry(
            stack.Timeline, folder, delivery, GateEnvironmentRetrySources.Shutdown, 0, "second restart");
        GateEnvironmentRetryReceipts.RecordRetry(
            stack.Timeline, folder, delivery, GateEnvironmentRetrySources.Sweep, 1, "real environment fault");

        var ledger = GateEnvironmentRetryReceipts.Read(stack.Timeline, folder, delivery);

        Assert.Equal(1, ledger.AttemptsSpent);
        Assert.NotNull(ledger.LastAttemptAt);
    }

    [Fact]
    public void Receipts_of_a_resume_after_another_deliverys_handoff_hold_spend_no_rung()
    {
        var stack = Build();
        var folder = Path.Combine(_watchPath, TaskStates.AutoReview, "ledger-handoff-hold");
        Directory.CreateDirectory(folder);
        var delivery = new string('b', 40);
        for (var hold = 0; hold < 4; hold++)
            GateEnvironmentRetryReceipts.RecordRetry(
                stack.Timeline, folder, delivery, GateEnvironmentRetrySources.HandoffHold, 0, "handoff hold");

        var ledger = GateEnvironmentRetryReceipts.Read(stack.Timeline, folder, delivery);

        Assert.Equal(0, ledger.AttemptsSpent);
        Assert.False(ledger.Parked);
        Assert.NotNull(ledger.LastAttemptAt);
    }

    private IReadOnlyList<TimelineEvent> Receipts(Stack stack, string id)
    {
        var job = stack.Scanner.FindJob(id, _watchPath);
        return job is null
            ? []
            : stack.Timeline.ReadAll(job.FolderPath)
                .Where(entry => entry.Kind == TimelineEventKinds.IntegrationGateEnvironmentRetried)
                .ToList();
    }

    private void SeedRetryReceipt(Stack stack, string id, string deliverySha, int rung)
        => GateEnvironmentRetryReceipts.RecordRetry(
            stack.Timeline,
            stack.Scanner.FindJob(id, _watchPath)!.FolderPath,
            deliverySha,
            GateEnvironmentRetrySources.Sweep,
            rung,
            $"Seeded rung {rung}.");

    /// <summary>
    /// A card parked in Human Review exactly as an integrate-on-delivery gate
    /// environment failure leaves it: the delivery is on its own branch, develop
    /// is untouched, the merge step carries the typed failure code, and attempt
    /// authority holds the review that passed for this delivery SHA.
    /// </summary>
    private string SeedGateEnvironmentFailure(
        Stack stack,
        string id,
        int failedMinutesAgo,
        bool passedReview = true,
        string failureCode = AcceptedIntegrationFailureCodes.GateEnvironmentFailure,
        string state = TaskStates.HumanReview,
        string? failureReason = null,
        string? key = null)
    {
        Git(_repo, "checkout", "-q", "-b", "task/" + id, "develop");
        File.WriteAllText(Path.Combine(_repo, id + ".txt"), id + "\n");
        Git(_repo, "add", "-A");
        Git(_repo, "commit", "-q", "-m", "feat: " + id);
        var deliverySha = Git(_repo, "rev-parse", "HEAD");
        Git(_repo, "checkout", "-q", "develop");

        var folder = TaskStorageLayout.EnumerateJobDirs(_watchPath).Any()
            ? TaskStorageLayout.JobDir(_watchPath, int.Parse((key ?? "AGT-2811").Split('-')[1]), id)
            : Path.Combine(_watchPath, state, id);
        Directory.CreateDirectory(folder);
        File.WriteAllText(
            Path.Combine(folder, "task.json"),
            JsonSerializer.Serialize(
                new
                {
                    id,
                    key = key ?? (id.StartsWith("AGT-", StringComparison.Ordinal) ? id : "AGT-2811"),
                    title = id,
                    state,
                    order = 1,
                    agent = "codex",
                    cliType = "codex",
                    mode = TaskModes.Coding,
                    projectName = Project,
                    ownerClientId = DefaultClientIdentity.Id,
                    commit = Commit(deliverySha),
                    commits = new[] { Commit(deliverySha) },
                },
                new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }));
        File.WriteAllText(Path.Combine(folder, "prompt.md"), $"Implement {id}.\n");
        File.WriteAllText(Path.Combine(folder, "status.md"), "- Result: Awaiting acceptance.\n");
        ReviewSubjectStore.Write(folder, new ReviewSubjectRecord
        {
            TaskKey = key ?? (id.StartsWith("AGT-", StringComparison.Ordinal) ? id : "AGT-2811"),
            RunAttemptId = "run-" + id,
            Project = Project,
            Repository = _repo,
            ResultSha = deliverySha,
            ResultRef = "task/" + id,
            AttemptChainId = "chain-" + id,
            IntegrationBranch = "develop",
            CompletedAtUtc = DateTimeOffset.UtcNow.AddMinutes(-failedMinutesAgo - 1),
        });

        var failedAt = DateTime.UtcNow.AddMinutes(-failedMinutesAgo);
        stack.Pipeline.Begin(folder, PipelineCatalogue.Standard, Project, id);
        stack.Pipeline.RecordStep(folder, new PipelineStepExecution
        {
            StepId = PipelineCatalogue.MergeIntoDevelopStepId,
            Kind = StepKind.Tool,
            Status = PipelineStepStatus.Failed,
            StartedAt = failedAt,
            CompletedAt = failedAt,
            Verdict = failureCode,
            VerdictSummary = "The build gate rejected the merged result.",
            Reason = failureReason ?? "The build gate blocked the merge into develop: "
                     + "Tool 'node' version v24.18.0 does not match .nvmrc. develop was rolled back "
                     + "and nothing was pushed; gate environment: the build/test gate failed before "
                     + "verification could run and will be retried.",
            FailureCode = failureCode,
        });

        if (passedReview) SeedPassedReview(stack, id, deliverySha);
        return deliverySha;
    }

    private async Task<(string Delivery, string DecisionId)> SeedRoutedFindingAsync(
        Stack stack, string id, string scenario = "admitted", string state = TaskStates.HumanReview)
    {
        var delivery = SeedGateEnvironmentFailure(stack, id, failedMinutesAgo: 600, passedReview: false, state: state);
        var job = stack.Scanner.FindJob(id, _watchPath)!;
        var origin = Path.Combine(_root, "origin.git");
        Git(_root, "init", "-q", "--bare", "-b", "develop", origin);
        Git(_repo, "remote", "add", "origin", origin);
        var resultRef = $"refs/heads/results/{id}";
        Git(_repo, "push", "-q", "origin", "develop", $"task/{id}:{resultRef}");

        var passed = scenario is "journal-only" or "missing-settlement";
        SeedPassedReview(stack, id, delivery, passed ? ReviewTerminalOutcome.Pass : ReviewTerminalOutcome.ProductFailure);
        var projection = stack.Authority.GetTaskProjection(stack.TaskKey(id));
        var review = projection.CurrentReviewAttempt!;
        var subject = ReviewSubjectStore.Read(job.FolderPath)!;
        ReviewSubjectStore.Write(job.FolderPath, subject with
        {
            RunAttemptId = projection.CurrentRunAttempt!.AttemptId,
            ImmutableResultRef = resultRef,
        });

        var action = passed ? TransitionAction.AcceptAndIntegrate
            : scenario == "blocking" ? TransitionAction.FindingRound : TransitionAction.DegradeWithFollowUp;
        var decisionId = await SeedDecisionAsync(review, action, "Frozen review decision.", scenario == "pending");
        if (action == TransitionAction.DegradeWithFollowUp && scenario is not ("pending" or "missing-routing"))
            Assert.True(stack.Timeline.Append(job.FolderPath, TimelineEventKinds.ReviewFollowUpRouted, TimelineActors.System,
                "Review findings routed to follow-up AGT-4366.", decisionId,
                details: new() { ["orchestrationRunId"] = decisionId, ["followUpTaskKey"] = "AGT-4366" }));
        if (scenario is not ("blocking" or "missing-settlement" or "missing-degraded-settlement"))
        {
            var settlement = new RemoteDeliverySettlementRecord
            {
                TaskKey = review.TaskKey,
                ReviewAttemptId = review.AttemptId,
                JournalRequired = true,
                Outcome = review.Outcome!.Value.ToString(),
                ShouldIntegrate = true,
                BuildTestGate = "Passed",
                GateReason = "Frozen review decision.",
                IntegrationBranch = scenario == "changed-target" ? "previous-target" : "develop",
                Stage = scenario is "pending" or "journal-only" ? RemoteDeliverySettlementStage.IntegrationPending
                    : RemoteDeliverySettlementStage.LaneSettled,
                IntegrationOutcome = scenario is "pending" or "journal-only"
                    ? null : nameof(MergeIntoIntegrationOutcome.GateEnvironmentFailure),
            };
            if (scenario == "journal-only")
            {
                var accepted = Assert.Single(review.Reports);
                var report = new Contract.ReviewReportRequest("reviewer", "instance", "lease", review.LastFence,
                    accepted.IdempotencyKey, "Pass", null, "Passed review",
                    new("repository", delivery, delivery, delivery, false, false, "workspace", "resources"),
                    new("review-host", "reviewer", "instance", "Linux", "x64", "runtime", new Dictionary<string, string>(),
                        new Dictionary<string, string>()), [], [], [], review.AuthorityEpoch);
                RemoteReviewSettlementJournal.Write(job.FolderPath, new RemoteReviewSettlementEntry
                {
                    AttemptId = review.AttemptId,
                    TaskKey = review.TaskKey,
                    IdempotencyKey = accepted.IdempotencyKey,
                    Report = report,
                    ReportSha256 = RemoteReviewSettlementJournal.Hash(report),
                    Delivery = settlement,
                });
            }
            else
                RemoteDeliverySettlementStore.Write(job.FolderPath, settlement);
        }
        if (scenario == "changed-result")
        {
            Git(_repo, "checkout", "-q", $"task/{id}");
            File.WriteAllText(Path.Combine(_repo, "another-delivery.txt"), "A changed result.\n");
            Git(_repo, "add", "another-delivery.txt");
            Git(_repo, "commit", "-q", "-m", "Change the result after admission");
            var nextDelivery = Git(_repo, "rev-parse", "HEAD");
            Git(_repo, "push", "-q", "origin", $"task/{id}:{resultRef}");
            Git(_repo, "checkout", "-q", "develop");
            ReviewSubjectStore.Write(job.FolderPath, ReviewSubjectStore.Read(job.FolderPath)! with
                { ResultSha = nextDelivery });
        }
        if (scenario == "newer-review")
        {
            SettleAnotherReview(stack, id, delivery, ReviewTerminalOutcome.Pass);
            var newerReview = stack.Authority.GetTaskProjection(stack.TaskKey(id)).CurrentReviewAttempt!;
            decisionId = await SeedDecisionAsync(newerReview, TransitionAction.FindingRound, "Newer review decision.");
        }

        return (delivery, decisionId);

        async Task<string> SeedDecisionAsync(ReviewAttemptDto attempt, TransitionAction disposition,
            string reason, bool pending = false)
        {
            var stage = Contract.OrchestrationStage.ReviewDecision;
            var payload = JsonSerializer.Serialize(new StagePayload(
                ReviewOutcome: attempt.Outcome!.Value.ToString(),
                RunAttemptId: attempt.SourceRunAttemptId, ReviewSubjectId: attempt.Subject.SubjectId,
                ReviewAttemptId: attempt.AttemptId, ResultSha: delivery, ResultRef: resultRef));
            var receipt = stack.Orchestration.Create(Project, job.Id, stage, payload, $"review-report:{attempt.AttemptId}",
                TaskStates.AutoReview, attempt.AttemptId, attempt.LastFence, attempt.AuthorityEpoch, profile: "ReviewReport");
            if (pending) return receipt.RunId;
            var claim = stack.Orchestration.Claim(new Contract.OrchestrationClaimRequest("engine", "instance", [stage]));
            var decision = TransitionDecisionPolicy.Create(disposition, reason, attempt.TaskKey, attempt.AttemptId, 4, 4);
            var output = JsonSerializer.Serialize(new { transition = decision }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            await stack.Orchestration.CompleteAsync(receipt.RunId, new Contract.CompleteOrchestrationStageRequest(
                "engine", "instance", claim.Lease!.LeaseId, claim.Lease.Fence, stage,
                Contract.OrchestrationAction.Continue, output, $"complete:{receipt.RunId}"), CancellationToken.None);
            return receipt.RunId;
        }
    }

    /// <summary>
    /// Settles one more review round for the same delivery SHA, which is what a
    /// re-review of an unchanged delivery produces in attempt authority.
    /// </summary>
    private static void SettleAnotherReview(
        Stack stack,
        string id,
        string deliverySha,
        ReviewTerminalOutcome outcome)
    {
        var taskKey = stack.TaskKey(id);
        var run = stack.Authority.GetTaskProjection(taskKey).CurrentRunAttempt!;
        var suffix = $"{id}-{outcome}";
        var review = stack.Authority.CreateReviewAttempt(new CreateReviewAttemptRequest(
            taskKey, "PROJ-001", deliverySha, run.AttemptId,
            "requirements", "policy", [], "review-create-" + suffix)).ReviewAttempt!;
        var claimed = stack.Authority.ClaimReview(
            review.AttemptId, "reviewer", "review-host", 600, "review-claim-" + suffix).ReviewAttempt!;
        var settled = stack.Authority.SettleReview(new SettleReviewAttemptRequest(
            new AttemptWriteReference(
                claimed.AttemptId, claimed.LastFence, claimed.AuthorityEpoch, "review-settle-" + suffix),
            deliverySha,
            outcome));
        Assert.Equal(AttemptWriteStatus.Accepted, settled.Status);
    }

    /// <summary>Rewrites the card's lifecycle phase in place, as the rails do.</summary>
    private void SetPhase(Stack stack, string id, string phase)
    {
        var path = Path.Combine(stack.Scanner.FindJob(id, _watchPath)!.FolderPath, "task.json");
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        var fields = document.RootElement.EnumerateObject()
            .Where(property => property.Name != "phase")
            .ToDictionary(property => property.Name, property => property.Value.Clone());
        fields["phase"] = JsonDocument.Parse($"\"{phase}\"").RootElement.Clone();
        File.WriteAllText(
            path,
            JsonSerializer.Serialize(fields, new JsonSerializerOptions(JsonSerializerDefaults.Web)
            {
                WriteIndented = true,
            }));
    }

    private void SeedPassedReview(Stack stack, string id, string deliverySha,
        ReviewTerminalOutcome outcome = ReviewTerminalOutcome.Pass)
    {
        var taskKey = stack.TaskKey(id);
        var run = stack.Authority.AcquireRun(
            taskKey, "PROJ-001", null, "runner", "host", 600, "run-create-" + id).RunAttempt!;
        stack.Authority.SettleRun(new SettleRunAttemptRequest
        {
            Write = new AttemptWriteReference(
                run.AttemptId, run.LastFence, run.AuthorityEpoch, "run-complete-" + id),
            Outcome = "done",
            ResultSha = deliverySha,
        });
        var review = stack.Authority.CreateReviewAttempt(new CreateReviewAttemptRequest(
            taskKey, "PROJ-001", deliverySha, run.AttemptId,
            "requirements", "policy", [], "review-create-" + id)).ReviewAttempt!;
        var claimed = stack.Authority.ClaimReview(
            review.AttemptId, "reviewer", "review-host", 600, "review-claim-" + id).ReviewAttempt!;
        var settled = stack.Authority.SettleReview(new SettleReviewAttemptRequest(
            new AttemptWriteReference(
                claimed.AttemptId, claimed.LastFence, claimed.AuthorityEpoch, "review-settle-" + id),
            deliverySha,
            outcome));
        Assert.Equal(AttemptWriteStatus.Accepted, settled.Status);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("runtime-catalog-waiting")]
    [InlineData("runtime-catalog-timeout")]
    public async Task RetryIntegration_ReplaysCatalogRefusalUsingTheSameReview(string? verdict)
    {
        var origin = Path.Combine(_root, "origin.git");
        Git(_root, "init", "--bare", "-b", "develop", origin);
        Git(_repo, "remote", "add", "origin", origin);
        Git(_repo, "push", "-u", "origin", "develop");
        var stack = Build(catalogReplay: true);
        const string id = "catalog-retry";
        var sha = SeedGateEnvironmentFailure(stack, id, failedMinutesAgo: 3, state: TaskStates.AutoReview,
            failureCode: AcceptedIntegrationFailureCodes.IntegrationPushBlocked,
            failureReason: "Publication failed (runtime-compatibility-unavailable); the catalog has no release row.");
        var card = stack.Scanner.FindJob(id, _watchPath)!;
        var review = stack.Authority.GetTaskProjection(stack.TaskKey(id)).CurrentReviewAttempt!;
        var subject = ReviewSubjectStore.Read(card.FolderPath)!;
        Git(_repo, "push", "origin", "task/" + id);
        ReviewSubjectStore.Write(card.FolderPath, subject with
        {
            RunAttemptId = review.SourceRunAttemptId,
            ImmutableResultRef = "refs/heads/task/" + id,
        });
        if (verdict is not null)
        {
            stack.Pipeline.RecordStep(card.FolderPath, new PipelineStepExecution
            {
                StepId = PipelineCatalogue.MergeIntoDevelopPushStepId,
                Kind = StepKind.Tool,
                Status = verdict == "runtime-catalog-waiting" ? PipelineStepStatus.Pending : PipelineStepStatus.Failed,
                Verdict = verdict,
                Reason = "Waiting for the catalog.",
                StartedAt = stack.Pipeline.Read(card.FolderPath)!.StartedAt,
                ReviewedResultSha = sha,
            });
        }

        using var factory = RetryEndpointFactory(stack);
        using var client = CreateRetryEndpointClient(factory);
        using var response = await client.PostAsync(
            $"/api/tasks/{id}/integration/retry?watchPath={Uri.EscapeDataString(_watchPath)}", null);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();

        Assert.True(response.StatusCode == HttpStatusCode.Accepted, body.ToString());
        Assert.Equal("queued", body.GetProperty("status").GetString());
        Assert.Equal(sha, body.GetProperty("deliverySha").GetString());
        Assert.Equal(review.AttemptId, body.GetProperty("latestAttempt").GetProperty("id").GetString());
        await WaitForReplayAsync(stack.Retries, card);
        Assert.Single(stack.Authority.GetTaskProjection(stack.TaskKey(id)).ReviewAttempts);
        Assert.Equal(0, RunGit(origin, "merge-base", "--is-ancestor", sha, "develop"));
    }

    private Stack Build(
        bool gateEnvironmentFails = false,
        Action? onGateRun = null,
        ILogger<GateEnvironmentRetryService>? logger = null,
        string? alternateHost = null,
        string? secondAlternateHost = null, bool catalogReplay = false, string? gateHost = null, TimeProvider? time = null,
        string? environmentReason = null, GateHostOutageMonitor? hostHealth = null, bool retriesEnabled = true)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["WatchPaths:0:Name"] = Project,
            ["WatchPaths:0:Path"] = _watchPath,
            ["WatchPaths:0:RootPath"] = _repo,
            ["WatchPaths:0:RepositoryPath"] = _repo,
            ["TaskRepository"] = _root,
            ["GateEnvironmentRetry:Enabled"] = retriesEnabled ? "true" : "false",
            ["RemoteGate:SshHost"] = gateHost,
            ["RemoteGate:ShardHosts:0:SshHost"] = alternateHost,
            ["RemoteGate:ShardHosts:1:SshHost"] = secondAlternateHost,
        }).Build();

        var scanner = new TaskScannerService(
            configuration,
            NullLogger<TaskScannerService>.Instance,
            new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, configuration));
        var timeline = new TimelineLog(NullLogger<TimelineLog>.Instance);
        var settings = new ProjectSettingsService(NullLogger<ProjectSettingsService>.Instance, configuration);
        settings.SetIntegrationBranch(Project, "develop");
        settings.SetAutoPushStrategy(Project, AutoPushStrategies.Never);
        settings.SetBuildProfile(Project, new BuildProfile { BuildCmds = ["cd ."] });
        var git = new GitService(NullLogger<GitService>.Instance, scanner, configuration);
        var pipeline = new PipelineExecutionLog(TokenTestServices.Pricing(), NullLogger<PipelineExecutionLog>.Instance);
        var integration = new TaskIntegrationStatusService(
            git, settings, pipeline, NullLogger<TaskIntegrationStatusService>.Instance);
        var gate = new ScriptedBuildTestGateRunner(gateEnvironmentFails, onGateRun, environmentReason);
        var runner = new MergeIntoDevelopRunner(
            git,
            pipeline,
            NullLogger<MergeIntoDevelopRunner>.Instance,
            projectSettings: settings,
            preDevelopBuildGate: new PreDevelopBuildGate(gate),
            pushQueue: catalogReplay ? new IntegrationPushQueue() : null,
            batchReservations: catalogReplay ? new BatchIntegrationReservationService() : null,
            refMutationLeases: catalogReplay ? new RefMutationLeaseService(Path.Combine(_root, "leases")) : null);
        var mutations = new TaskMutationService(
            scanner,
            new ClientIdentityStore(configuration, NullLogger<ClientIdentityStore>.Instance),
            new ProjectRegistry(configuration, NullLogger<ProjectRegistry>.Instance),
            new TaskChangeNotifier(NullLogger<TaskChangeNotifier>.Instance),
            NullLogger<TaskMutationService>.Instance);
        var authority = new AttemptAuthorityService(
            configuration, NullLogger<AttemptAuthorityService>.Instance);
        var states = new TaskStateMachine(scanner, NullLogger<TaskStateMachine>.Instance,
            timeline: timeline, integrationStatus: integration, configuration: configuration);
        var transitions = new TaskTransitionService(scanner, states, mutations, git, settings,
            NullLogger<TaskTransitionService>.Instance, integrationStatus: integration,
            configuration: configuration, timeline: timeline);
        var orchestration = new MonolithOrchestrationStore(Path.Combine(_root, "orchestration"),
            new FakeTimeProvider(), new SeededApplication());
        var coordinator = new RemoteDeliveryIntegrationCoordinator(
            request => runner.RunAsync(request.Project, request.JobId, request.JobFolderPath, request.WatchPath,
                request.IntegrationBranch, CancellationToken.None, reviewedResultSha: request.ReviewedResultSha,
                handoffDelivery: request,
                publicationFence: action => authority.TryApplyForCurrentReviewedDelivery(request.ReviewAttemptId!, action)),
            NullLogger<RemoteDeliveryIntegrationCoordinator>.Instance,
            isAdmissibleDelivery: request => RemoteDeliveryIntegrationCoordinator.IsReviewedDeliveryAdmissible(request, scanner, authority));
        var services = new ServiceCollection().AddSingleton(orchestration).AddSingleton(coordinator).BuildServiceProvider();
        var retries = new GateEnvironmentRetryService(
            scanner,
            settings,
            integration,
            pipeline,
            runner,
            timeline,
            authority,
            new TaskProvenanceService(git, settings, mutations, NullLogger<TaskProvenanceService>.Instance),
            configuration,
            logger ?? NullLogger<GateEnvironmentRetryService>.Instance,
            time: time, mutations: mutations, transitions: transitions, services: services,
            hostHealth: hostHealth);
        return new Stack(scanner, timeline, pipeline, integration, authority, gate, retries, orchestration, _watchPath,
            settings, configuration);
    }

    private bool IsAncestor(string sha, string branch)
        => RunGit(_repo, "merge-base", "--is-ancestor", sha,
            GitService.IntegrationLaneRef(branch)) == 0;

    private static object Commit(string sha) => new
    {
        sha,
        shortSha = sha[..8],
        message = "delivery",
        filesChanged = 1,
        files = Array.Empty<object>(),
        at = DateTimeOffset.UtcNow,
        attribution = "automatic",
        confidence = 1,
    };

    private static string Git(string cwd, params string[] args)
    {
        var (stdout, stderr, code) = Run(cwd, args);
        Assert.True(code == 0, $"git {string.Join(' ', args)} failed: {stderr}");
        return stdout.Trim();
    }

    private static int RunGit(string cwd, params string[] args) => Run(cwd, args).Code;

    private static (string Out, string Err, int Code) Run(string cwd, params string[] args)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo("git")
            {
                WorkingDirectory = cwd,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            },
        };
        foreach (var arg in args) process.StartInfo.ArgumentList.Add(arg);
        process.Start();
        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();
        return (stdout, stderr, process.ExitCode);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (Exception ex) { SilentCatch.Note(ex, "Gate environment retry test cleanup is best-effort."); }
    }

    private sealed record Stack(
        TaskScannerService Scanner,
        TimelineLog Timeline,
        PipelineExecutionLog Pipeline,
        TaskIntegrationStatusService Integration,
        AttemptAuthorityService Authority,
        ScriptedBuildTestGateRunner Gate,
        GateEnvironmentRetryService Retries,
        MonolithOrchestrationStore Orchestration,
        string WatchPath,
        ProjectSettingsService Settings,
        IConfiguration Configuration)
    {
        public string TaskKey(string id)
        {
            var job = Scanner.FindJob(id, WatchPath)!;
            return job.Key ?? job.TaskKey;
        }
    }

    // The replay fixture starts after the engine application and its first gate failure.
    private sealed class SeededApplication : IMonolithOrchestrationApplier
    {
        public Task ApplyAsync(MonolithOrchestrationOccurrence occurrence,
            Contract.CompleteOrchestrationStageRequest completion, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message)> Events { get; } = [];

        public IDisposable BeginScope<TState>(TState state) where TState : notnull => NullScope.Instance;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter)
            => Events.Add((logLevel, formatter(state, exception)));

        private sealed class NullScope : IDisposable
        {
            public static NullScope Instance { get; } = new();
            public void Dispose() { }
        }
    }

    /// <summary>
    /// Green by default; optionally reproduces the exact CAC-18 environment
    /// failure (a toolchain version mismatch before test discovery).
    /// </summary>
    private sealed class ScriptedBuildTestGateRunner : IBuildTestGateRunner
    {
        private readonly bool _environmentFails;
        private readonly Action? _duringRun;
        private readonly string _environmentReason;

        public ScriptedBuildTestGateRunner(bool environmentFails, Action? duringRun, string? environmentReason = null)
        {
            _environmentFails = environmentFails;
            _duringRun = duringRun;
            _environmentReason = environmentReason ?? "Tool 'node' version v24.18.0 does not match .nvmrc";
        }

        public int Invocations { get; private set; }
        public string? RelocationSection { get; private set; }

        public Task<BuildTestGateResult> RunAsync(
            BuildTestGateRequest request,
            IReadOnlyList<string>? changedFiles,
            BuildProfile? profile,
            PostStepMode mode,
            TimeSpan timeout,
            CancellationToken ct)
        {
            Invocations++;
            RelocationSection = GateEnvironmentRelocationScope.For(request)?.Section;
            _duringRun?.Invoke();
            var result = _environmentFails
                ? new BuildTestGateResult(
                    BuildTestGateVerdict.Fail,
                    1,
                    5,
                    string.Empty,
                    _environmentReason,
                    false,
                    false)
                {
                    ExpectedSha = request.ExpectedSha,
                    FailureKind = BuildTestGateFailureKind.Environment,
                }
                : new BuildTestGateResult(
                    BuildTestGateVerdict.Ok,
                    0,
                    5,
                    string.Empty,
                    "replayed gate passed",
                    true,
                    false)
                {
                    ExpectedSha = request.ExpectedSha,
                };
            return Task.FromResult(result);
        }
    }
}
