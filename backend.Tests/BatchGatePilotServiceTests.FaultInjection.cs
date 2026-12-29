using System.Text.Json;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.Pipeline;
using AgentStudio.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-3563: a process that dies after any durable write of a batch transition
/// leaves a state the next tick of a restarted host brings to a valid outcome.
/// Each scenario runs once uninterrupted to count its writes; the crash theory
/// then stops the host after each one of them. A crash model that throws after
/// the write and refuses every later write of the dead process is installed
/// for the scenario's own asynchronous flow only.
/// </summary>
public sealed class BatchGatePilotFaultInjectionTests : BatchGatePilotServiceTests
{
    public BatchGatePilotFaultInjectionTests() { }

    private BatchGatePilotFaultInjectionTests(CrashPair pair)
        : base("batch-gate-pilot:crash-pair:" + pair.First.Key, pair.Prepare) { }

    // Only the immutable Git inputs repeat across crash points. The authority,
    // lane folders, leases and both sides of the restart belong to one test.
    private sealed record CrashPair((string Key, string File) First, (string Key, string File) Second)
    {
        public void Prepare(string root)
        {
            SeedRepositoryAndOrigin(root);
            var repo = Path.Combine(root, "repo");
            var tip = Git(repo, "rev-parse", "origin/develop");
            foreach (var (key, file) in new[] { First, Second })
            {
                var sha = ImportCommit(repo, tip, file, key + "\n", key, ResultRef(key));
                var branch = "refs/heads/agent-studio/results/" + key;
                Git(repo, "push", "-q", "origin", $"{sha}:{branch}");
                Assert.Empty(Git(repo, "for-each-ref", branch));
            }
        }

        public SeededMember[] Register(BatchGatePilotFaultInjectionTests test, WebApplicationFactory<Program> factory)
        {
            var tips = Git(test._repo, "rev-parse", "origin/develop", ResultRef(First.Key), ResultRef(Second.Key))
                .Split('\n', StringSplitOptions.TrimEntries);
            return
            [
                test.RegisterMember(factory, First.Key, tips[0], tips[1]),
                test.RegisterMember(factory, Second.Key, tips[0], tips[2]),
            ];
        }

        private static string ResultRef(string key) => $"refs/remotes/origin/agent-studio/results/{key}";
    }

    private static readonly CrashPair PublicationPair = new(
        ("DOC-CRASH-A", "docs/crash-a.md"), ("DOC-CRASH-B", "docs/crash-b.md"));
    private static readonly CrashPair BaseMovePair = new(
        ("CODE-CRASH-A", "src/crash-a.cs"), ("CODE-CRASH-B", "src/crash-b.cs"));
    private static readonly CrashPair IsolationPair = new(
        ("DOC-CRASH-GREEN", "docs/crash-green.md"), ("DOC-CRASH-RED", "docs/crash-red.md"));

    // Durable batch authority writes of each uninterrupted scenario. The
    // counting facts pin them, so the crash theories cover every write.
    // AGT-3569 added the flight claim: its grant, step changes and release,
    // and the formed journal entry naming each claim. AGT-3858 added the
    // isolation's flaky-suspect mark and its one same-code re-gate child
    // before the reproduced red reaches the per-card suite.
    private const int PublicationWrites = 52;
    // Publication recovery now records the abandoned predecessor's settlement.
    private const int BaseMoveWrites = 60;
    private const int IsolationWrites = 95;

    // Each scenario's crash points are split by range into test classes of
    // their own, so the gate runs the ranges side by side with each other and
    // with the rest of the suite instead of one after another. The first range
    // also counts the scenario's writes.
    public sealed class PublicationCrashesPart1 : IDisposable
    {
        private readonly BatchGatePilotFaultInjectionTests _host = new(PublicationPair);
        public static IEnumerable<object[]> Points => CrashPoints(PublicationWrites, part: 1, parts: 2);
        public void Dispose() => _host.Dispose();

        [Fact]
        public async Task Scenario_performs_its_counted_durable_writes()
            => AssertWrites(PublicationWrites, await _host.PublicationScenarioAsync(crashAt: null));

        /// <summary>
        /// AGT-5485: a tick that observed the lane after the flight was granted
        /// its reservation and before the flight recorded it took the flight for
        /// a waiting one and wrote an open lane idle interval, the 53rd write.
        /// </summary>
        [Fact]
        [Trait("Category", "MachineBound")]
        public async Task A_tick_between_the_reservation_grant_and_its_record_adds_no_write()
        {
            var observed = 0;
            var evidence = await _host.PublicationScenarioAsync(crashAt: null, pilot =>
                pilot.AfterReservationForTesting = async _ =>
                {
                    await pilot.TickAsync(CancellationToken.None);
                    observed++;
                });

            Assert.Equal(1, observed);
            AssertWrites(PublicationWrites, evidence);
        }

        [Theory]
        [MemberData(nameof(Points))]
        public Task A_crash_after_any_write_from_formation_to_release_recovers(int crashAt)
            => _host.PublicationScenarioAsync(crashAt);
    }

    public sealed class PublicationCrashesPart2 : IDisposable
    {
        private readonly BatchGatePilotFaultInjectionTests _host = new(PublicationPair);
        public static IEnumerable<object[]> Points => CrashPoints(PublicationWrites, part: 2, parts: 2);
        public void Dispose() => _host.Dispose();

        [Theory]
        [MemberData(nameof(Points))]
        public Task A_crash_after_any_write_from_formation_to_release_recovers(int crashAt)
            => _host.PublicationScenarioAsync(crashAt);
    }

    public sealed class BaseMoveCrashesPart1 : IDisposable
    {
        private readonly BatchGatePilotFaultInjectionTests _host = new(BaseMovePair);
        public static IEnumerable<object[]> Points => CrashPoints(BaseMoveWrites, part: 1, parts: 2);
        public void Dispose() => _host.Dispose();

        [Fact]
        public async Task Scenario_performs_its_counted_durable_writes()
            => AssertWrites(BaseMoveWrites, await _host.BaseMoveScenarioAsync(crashAt: null));

        [Theory]
        [MemberData(nameof(Points))]
        public Task A_crash_after_any_write_of_an_abandon_and_re_formation_recovers(int crashAt)
            => _host.BaseMoveScenarioAsync(crashAt);
    }

    public sealed class BaseMoveCrashesPart2 : IDisposable
    {
        private readonly BatchGatePilotFaultInjectionTests _host = new(BaseMovePair);
        public static IEnumerable<object[]> Points => CrashPoints(BaseMoveWrites, part: 2, parts: 2);
        public void Dispose() => _host.Dispose();

        [Theory]
        [MemberData(nameof(Points))]
        public Task A_crash_after_any_write_of_an_abandon_and_re_formation_recovers(int crashAt)
            => _host.BaseMoveScenarioAsync(crashAt);
    }

    public sealed class IsolationCrashesPart1 : IDisposable
    {
        private readonly BatchGatePilotFaultInjectionTests _host = new(IsolationPair);
        public static IEnumerable<object[]> Points => CrashPoints(IsolationWrites, part: 1, parts: 4);
        public void Dispose() => _host.Dispose();

        [Fact]
        public async Task Scenario_performs_its_counted_durable_writes()
            => AssertWrites(IsolationWrites, await _host.IsolationScenarioAsync(crashAt: null));

        [Theory]
        [MemberData(nameof(Points))]
        public Task A_crash_after_any_write_of_a_red_isolation_recovers(int crashAt)
            => _host.IsolationScenarioAsync(crashAt);
    }

    public sealed class IsolationCrashesPart2 : IDisposable
    {
        private readonly BatchGatePilotFaultInjectionTests _host = new(IsolationPair);
        public static IEnumerable<object[]> Points => CrashPoints(IsolationWrites, part: 2, parts: 4);
        public void Dispose() => _host.Dispose();

        [Theory]
        [MemberData(nameof(Points))]
        public Task A_crash_after_any_write_of_a_red_isolation_recovers(int crashAt)
            => _host.IsolationScenarioAsync(crashAt);
    }

    public sealed class IsolationCrashesPart3 : IDisposable
    {
        private readonly BatchGatePilotFaultInjectionTests _host = new(IsolationPair);
        public static IEnumerable<object[]> Points => CrashPoints(IsolationWrites, part: 3, parts: 4);
        public void Dispose() => _host.Dispose();

        [Theory]
        [MemberData(nameof(Points))]
        public Task A_crash_after_any_write_of_a_red_isolation_recovers(int crashAt)
            => _host.IsolationScenarioAsync(crashAt);
    }

    public sealed class IsolationCrashesPart4 : IDisposable
    {
        private readonly BatchGatePilotFaultInjectionTests _host = new(IsolationPair);
        public static IEnumerable<object[]> Points => CrashPoints(IsolationWrites, part: 4, parts: 4);
        public void Dispose() => _host.Dispose();

        [Theory]
        [MemberData(nameof(Points))]
        public Task A_crash_after_any_write_of_a_red_isolation_recovers(int crashAt)
            => _host.IsolationScenarioAsync(crashAt);
    }

    /// <summary>Two documentation members form, gate green, publish and release in one tick.</summary>
    private Task<CrashEvidence> PublicationScenarioAsync(int? crashAt,
        Action<BatchGatePilotService>? arrangePilot = null)
    {
        SeededMember[] members = [];
        return CrashAndRecoverAsync(crashAt,
            configure: factory =>
            {
                EnableBatchGate(factory, closeSize: 2);
                _gate.Batch = request => Green(request.ExpectedSha);
                _gate.Fallback = request => Green(request.ExpectedSha);
                arrangePilot?.Invoke(factory.Services.GetRequiredService<BatchGatePilotService>());
            },
            arrange: factory => members = PublicationPair.Register(this, factory),
            completed: () => members.All(member => LaneOf(member.Key) == TaskStates.HumanReview),
            assertOutcome: () =>
            {
                Assert.All(members, member => AssertLane(member.Key, TaskStates.HumanReview));
                Assert.True(TreeHas(RemoteTip(), "docs/crash-a.md") && TreeHas(RemoteTip(), "docs/crash-b.md"));
            });
    }

    /// <summary>
    /// A formed batch meets a moved base before replay: it is abandoned, its
    /// members return to the queue and a successor forms on the new base.
    /// </summary>
    private Task<CrashEvidence> BaseMoveScenarioAsync(int? crashAt)
    {
        SeededMember[] members = [];
        return CrashAndRecoverAsync(crashAt,
            configure: factory =>
            {
                EnableBatchGate(factory, closeSize: 2, scope: "code");
                _gate.Batch = request => Green(request.ExpectedSha);
                _gate.Fallback = request => Green(request.ExpectedSha);
            },
            arrange: factory =>
            {
                members = BaseMovePair.Register(this, factory);
                ClosePendingBatch(factory);
                AdvanceOriginDevelop("src/crash-base-move.cs");
                return members;
            },
            completed: () => members.All(member => LaneOf(member.Key) == TaskStates.HumanReview),
            assertOutcome: () =>
            {
                Assert.All(members, member => AssertLane(member.Key, TaskStates.HumanReview));
                Assert.True(TreeHas(RemoteTip(), "src/crash-a.cs") && TreeHas(RemoteTip(), "src/crash-b.cs")
                    && TreeHas(RemoteTip(), "src/crash-base-move.cs"));
            });
    }

    /// <summary>
    /// A red pair isolates: the green member publishes from its child batch
    /// and the culprit is escalated, by its isolation finding or its per-task gate.
    /// </summary>
    private Task<CrashEvidence> IsolationScenarioAsync(int? crashAt)
    {
        SeededMember[] members = [];
        return CrashAndRecoverAsync(crashAt,
            configure: factory =>
            {
                EnableBatchGate(factory, closeSize: 2);
                _gate.Batch = request => TreeHas(request.ExpectedSha!, "docs/crash-red.md")
                    ? Red(request.ExpectedSha) : Green(request.ExpectedSha);
                _gate.Fallback = request => TreeHas(request.ExpectedSha!, "docs/crash-red.md")
                    ? Red(request.ExpectedSha) : Green(request.ExpectedSha);
            },
            arrange: factory => members = IsolationPair.Register(this, factory),
            completed: () => LaneOf(members[0].Key) == TaskStates.HumanReview
                && LaneOf(members[1].Key) == TaskStates.Escalated,
            assertOutcome: () =>
            {
                AssertLane(members[0].Key, TaskStates.HumanReview);
                AssertLane(members[1].Key, TaskStates.Escalated);
                Assert.True(TreeHas(RemoteTip(), "docs/crash-green.md"));
                Assert.False(TreeHas(RemoteTip(), "docs/crash-red.md"));
            });
    }

    [Fact]
    public async Task Invariant_check_reports_an_orphaned_formation_and_the_next_tick_repairs_it()
    {
        using (var factory = BuildFactory())
        {
            _ = factory.CreateClient();
            EnableBatchGate(factory, closeSize: 2);
            SeedMember(factory, "DOC-ORPHANED-A", "docs/orphaned-a.md");
            SeedMember(factory, "DOC-ORPHANED-B", "docs/orphaned-b.md");
            var crash = new CrashAfterWrite(path => path.EndsWith("manifest.json", StringComparison.Ordinal));
            BatchGateDurableWrites.ObserverForTesting = crash.Observe;
            try
            {
                await Assert.ThrowsAsync<SimulatedProcessDeath>(() => factory.Services
                    .GetRequiredService<BatchGatePilotService>().TickAsync(CancellationToken.None));
            }
            finally { BatchGateDurableWrites.ObserverForTesting = null; }
        }

        using var restarted = BuildFactory();
        var client = restarted.CreateClient();
        EnableBatchGate(restarted, closeSize: 2);
        _gate.Batch = request => Green(request.ExpectedSha);
        var finding = Assert.Single(await Findings(client));
        Assert.Equal("orphaned-formed-batch", finding.GetProperty("kind").GetString());
        Assert.Equal("initialize-formed", finding.GetProperty("repair").GetString());
        // The state snapshot reads the manifest without a phase record as formed.
        using (var orphaned = JsonDocument.Parse(await client.GetStringAsync(
                   $"/api/projects/{ProjectName}/batch-gate/state")))
            Assert.Equal("formed", Assert.Single(orphaned.RootElement.GetProperty("batches")
                .EnumerateArray()).GetProperty("phase").GetString());

        await restarted.Services.GetRequiredService<BatchGatePilotService>().TickAsync(CancellationToken.None);

        AssertLane("DOC-ORPHANED-A", TaskStates.HumanReview);
        AssertLane("DOC-ORPHANED-B", TaskStates.HumanReview);
        using var state = JsonDocument.Parse(await client.GetStringAsync(
            $"/api/projects/{ProjectName}/batch-gate/state"));
        Assert.Empty(state.RootElement.GetProperty("invariants").GetProperty("findings").EnumerateArray());
    }

    [Fact]
    public async Task Invariant_check_reports_an_abandoned_batch_that_still_owns_members()
    {
        using var factory = BuildFactory();
        var client = factory.CreateClient();
        EnableBatchGate(factory, closeSize: 2, scope: "code");
        var a = SeedMember(factory, "CODE-OWNED-A", "src/owned-a.cs");
        var b = SeedMember(factory, "CODE-OWNED-B", "src/owned-b.cs");
        var manifest = ClosePendingBatch(factory);
        var store = factory.Services.GetRequiredService<BatchGateStore>();
        // An abandon whose process died before it returned the members.
        store.AppendState(new BatchGateState(manifest.BatchId, manifest.MembershipDigest,
            BatchPhase.Abandoned, null, 1, _clock, "interrupted before release"));
        _gate.Batch = request => Green(request.ExpectedSha);

        var findings = await Findings(client);

        Assert.Equal([a.Key, b.Key], findings.Select(item => item.GetProperty("taskKey").GetString()).Order());
        Assert.All(findings, item =>
        {
            Assert.Equal("terminal-batch-owns-member", item.GetProperty("kind").GetString());
            Assert.Equal("abandoned", item.GetProperty("phase").GetString());
            Assert.Equal("release-member", item.GetProperty("repair").GetString());
        });
        Assert.Equal(a.ReviewAttemptId, findings.Single(item =>
            item.GetProperty("taskKey").GetString() == a.Key).GetProperty("reviewAttemptId").GetString());

        await factory.Services.GetRequiredService<BatchGatePilotService>().TickAsync(CancellationToken.None);

        AssertLane(a.Key, TaskStates.HumanReview);
        AssertLane(b.Key, TaskStates.HumanReview);
        Assert.Empty(await Findings(client));
    }

    [Fact]
    public async Task Invariant_check_reports_published_members_whose_release_a_crash_stopped()
    {
        IReadOnlyList<JsonElement> findings;
        using (var factory = BuildFactory())
        {
            var client = factory.CreateClient();
            EnableBatchGate(factory, closeSize: 2);
            SeedMember(factory, "DOC-UNRELEASED-A", "docs/unreleased-a.md");
            SeedMember(factory, "DOC-UNRELEASED-B", "docs/unreleased-b.md");
            _gate.Batch = request => Green(request.ExpectedSha);
            var published = false;
            var crash = new CrashAfterWrite(path =>
                (published |= path.EndsWith("publication.json", StringComparison.Ordinal))
                && path.EndsWith(".json", StringComparison.Ordinal)
                && Path.GetFileName(Path.GetDirectoryName(path)) == "state");
            BatchGateDurableWrites.ObserverForTesting = crash.Observe;
            var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
            try
            {
                // A flight that dies after its verified publication keeps the
                // phase for the next tick, so the tick itself may not fail.
                try
                {
                    await pilot.TickAsync(CancellationToken.None);
                    await pilot.WaitForFlightsAsync(includeFallbacks: true, CancellationToken.None);
                }
                catch (Exception ex) when (crash.Crashed) { AgentStudio.Shared.SilentCatch.Note(ex, "dead host"); }
            }
            finally { BatchGateDurableWrites.ObserverForTesting = null; }
            Assert.True(crash.Crashed);
            findings = await Findings(client);
        }

        Assert.Equal(2, findings.Count);
        Assert.All(findings, item =>
        {
            Assert.Equal("published-batch-unresolved-member", item.GetProperty("kind").GetString());
            Assert.Equal("none", item.GetProperty("repair").GetString());
        });
        using var restarted = BuildFactory();
        var restartedClient = restarted.CreateClient();
        EnableBatchGate(restarted, closeSize: 2);
        await restarted.Services.GetRequiredService<BatchGatePilotService>().TickAsync(CancellationToken.None);

        AssertLane("DOC-UNRELEASED-A", TaskStates.HumanReview);
        AssertLane("DOC-UNRELEASED-B", TaskStates.HumanReview);
        Assert.Empty(await Findings(restartedClient));
    }

    [Theory]
    [InlineData(null, "original host")]
    [InlineData(1, "restarted host after crash 1")]
    public async Task An_unexpected_tick_failure_reports_evidence_from_the_failing_host(
        int? crashAt, string host)
    {
        var failure = new IOException("Injected tick failure.");
        var configured = 0;
        const string failedBatch = "failure-evidence";
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => CrashAndRecoverAsync(crashAt,
            configure: factory =>
            {
                EnableBatchGate(factory, closeSize: 2);
                if (++configured != (crashAt is null ? 1 : 2)) return;
                var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
                var store = factory.Services.GetRequiredService<BatchGateStore>();
                pilot.DuringTickForTesting = () =>
                {
                    store.RequestSuccessorTick(ProjectName, failedBatch, failure.Message, _clock);
                    throw failure;
                };
            },
            arrange: factory =>
            [
                SeedMember(factory, "DOC-EVIDENCE-A", "docs/evidence-a.md"),
                SeedMember(factory, "DOC-EVIDENCE-B", "docs/evidence-b.md"),
            ],
            completed: () => false,
            assertOutcome: () => throw new InvalidOperationException("The tick should fail first.")));

        Assert.Same(failure, error.InnerException);
        Assert.Contains($"{host} (tick)", error.Message);
        Assert.Contains("Claim:", error.Message);
        Assert.Contains("Journal:", error.Message);
        Assert.Contains("Write 1:", error.Message);
        Assert.Contains($"{Path.DirectorySeparatorChar}successor-ticks{Path.DirectorySeparatorChar}", error.Message);
        Assert.Contains("Pending flight exits:", error.Message);
        Assert.Contains("Pending before drain:", error.Message);
    }

    /// <summary>
    /// Runs the scenario under the crash model. Uninterrupted, it returns the
    /// durable writes it made. Interrupted, the dead host is disposed, its
    /// coordinator lease expires, and a restarted host ticks until the
    /// scenario completes; the outcome, the invariant check and the state
    /// history of every batch are then asserted.
    /// </summary>
    private async Task<CrashEvidence> CrashAndRecoverAsync(int? crashAt,
        Action<WebApplicationFactory<Program>> configure,
        Func<WebApplicationFactory<Program>, SeededMember[]> arrange,
        Func<bool> completed, Action assertOutcome)
    {
        // These are simulated process exits between atomic writes, not power losses.
        using var suspension = crashAt is null ? null
            : AgentStudio.Infrastructure.Persistence.AtomicJsonFileWriter.SuspendDiskFlushForTests();
        var crash = new CrashAfterWrite(crashAt);
        string interrupted;
        using (var factory = BuildFactory())
        {
            _ = factory.CreateClient();
            configure(factory);
            arrange(factory);
            var pilot = ConfigureControlledFlightProgress(factory);
            interrupted = await DriveToDurableOutcomeAsync(factory, pilot, crash, completed, "original host");
            if (crashAt is null)
            {
                try
                {
                    assertOutcome();
                    await AssertConsistentAuthorityAsync(factory);
                }
                catch (Exception ex)
                {
                    throw new InvalidOperationException($"Uninterrupted scenario failed.\n{interrupted}", ex);
                }
                return new CrashEvidence(crash.Writes, interrupted);
            }
            Assert.True(crash.Crashed,
                $"Crash point {crashAt} is beyond the scenario's {crash.Writes.Count} writes.\n{interrupted}");
        }

        // A dead host renews nothing. Both leases use the same frozen clock.
        _clock += BatchGateLeaseService.Ttl.Add(TimeSpan.FromTicks(1));
        using var restarted = BuildFactory();
        _ = restarted.CreateClient();
        configure(restarted);
        var recovered = ConfigureControlledFlightProgress(restarted);
        var recovery = await DriveToDurableOutcomeAsync(restarted, recovered, new CrashAfterWrite(crashAt: null),
            completed, $"restarted host after crash {crashAt}");
        try
        {
            assertOutcome();
            await AssertConsistentAuthorityAsync(restarted);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"Recovery failed after crash {crashAt}.\n{recovery}", ex);
        }
        return new CrashEvidence(crash.Writes, interrupted);
    }

    private static BatchGatePilotService ConfigureControlledFlightProgress(WebApplicationFactory<Program> factory)
    {
        var pilot = factory.Services.GetRequiredService<BatchGatePilotService>();
        // The matrix counts authority writes caused by the scenario. Real-time
        // heartbeats and background ticks would make that sequence load-dependent.
        pilot.HeartbeatInterval = Timeout.InfiniteTimeSpan;
        pilot.WaitForFlightsInTick = false;
        pilot.DriveFollowUpTicksManuallyForTesting = true;
        return pilot;
    }

    private async Task<string> DriveToDurableOutcomeAsync(WebApplicationFactory<Program> factory,
        BatchGatePilotService pilot, CrashAfterWrite writes, Func<bool> completed, string host)
    {
        var store = factory.Services.GetRequiredService<BatchGateStore>();
        var previousObserver = BatchGateDurableWrites.ObserverForTesting;
        using var deadline = new CancellationTokenSource(FlightProgressDeadline);
        var stage = "check completion";
        var pendingBeforeDrain = Array.Empty<string>();
        BatchGateDurableWrites.ObserverForTesting = writes.Observe;
        try
        {
            while (!completed() && !writes.Crashed)
            {
                var before = writes.Writes.Count;
                stage = "tick";
                pendingBeforeDrain = [];
                try
                {
                    await pilot.TickAsync(deadline.Token);
                    pendingBeforeDrain = pilot.PendingFlightsForTesting();
                    stage = "drain flights";
                    await pilot.WaitForFlightsAsync(includeFallbacks: true, deadline.Token);
                }
                catch (Exception ex) when (writes.Crashed && IsSimulatedDeath(ex))
                {
                    AgentStudio.Shared.SilentCatch.Note(ex, "The modelled host died");
                }

                // A faulted flight may return before its exit continuation does.
                // Join it before reading authority or rebuilding the host.
                if (writes.Crashed)
                {
                    if (stage == "tick") pendingBeforeDrain = pilot.PendingFlightsForTesting();
                    stage = "drain crashed host flights";
                    var exits = pilot.WaitForFlightsAsync(includeFallbacks: true, deadline.Token);
                    try { await exits; }
                    catch (Exception ex) when (IsSimulatedDeath(ex))
                    {
                        AgentStudio.Shared.SilentCatch.Note(ex, "A flight of the modelled host died");
                    }
                    break;
                }

                stage = "verify durable progress";
                Assert.True(completed() || writes.Writes.Count > before,
                    "Tick and flight drain completed without durable progress.");
            }
            return Evidence();
        }
        catch (OperationCanceledException ex) when (deadline.IsCancellationRequested)
        {
            throw new TimeoutException(Evidence(), ex);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(Evidence(), ex);
        }
        finally { BatchGateDurableWrites.ObserverForTesting = previousObserver; }

        string Evidence()
        {
            var observedWrites = writes.Writes;
            return DescribeFlightProgress($"{host} ({stage})", pilot, store)
                + $"\nWrite {observedWrites.Count}: {observedWrites.LastOrDefault()}"
                + $"\nPending before drain: {string.Join(" | ", pendingBeforeDrain)}";
        }
    }

    private static bool IsSimulatedDeath(Exception ex) => ex.GetBaseException() is SimulatedProcessDeath;

    /// <summary>No invariant finding, and each batch's history has every number up to its record's version.</summary>
    private async Task AssertConsistentAuthorityAsync(WebApplicationFactory<Program> factory)
    {
        Assert.Empty(_errors.IllegalBatchTransitions);
        var report = await factory.Services.GetRequiredService<BatchGatePilotService>()
            .CheckInvariantsAsync(ProjectName, CancellationToken.None);
        Assert.True(report.Findings.Count == 0, string.Join("; ", report.Findings));
        var store = factory.Services.GetRequiredService<BatchGateStore>();
        foreach (var manifest in store.ListManifests())
        {
            var record = Assert.IsType<BatchPhaseRecord>(store.ReadPhaseRecord(manifest.BatchId));
            var history = Directory.EnumerateFiles(Path.Combine(store.BatchDirectory(manifest.BatchId), "state"), "*.json")
                .Select(path => long.Parse(Path.GetFileNameWithoutExtension(path), System.Globalization.CultureInfo.InvariantCulture))
                .Order().ToArray();
            Assert.Equal(Enumerable.Range(1, (int)record.Version).Select(number => (long)number), history);
            var rows = store.StateHistory(manifest.BatchId);
            Assert.Equal(record.Version, rows.Count);
            BatchGateState? previous = null;
            foreach (var row in rows)
            {
                Assert.True(BatchPhaseTransitionPolicy.IsLegal(previous?.Phase, row.Phase),
                    $"Illegal journal transition for {manifest.BatchId}: {previous?.Phase} -> {row.Phase}");
                Assert.True(previous is null || row.CoordinatorFence >= previous.CoordinatorFence,
                    $"Coordinator fence regressed for {manifest.BatchId}: {previous?.CoordinatorFence} -> {row.CoordinatorFence}");
                previous = row;
            }
            Assert.NotNull(previous);
            Assert.Equal(record.State.Phase, previous.Phase);
            Assert.Equal(record.State.CoordinatorFence, previous.CoordinatorFence);
        }
    }

    private sealed record CrashEvidence(IReadOnlyList<string> Writes, string Progress);

    private static void AssertWrites(int expected, CrashEvidence evidence)
        => Assert.True(evidence.Writes.Count == expected,
            $"The scenario made {evidence.Writes.Count} durable writes, the crash theory covers {expected}. "
            + "Update the constant so every write keeps a crash point:\n  "
            + string.Join("\n  ", evidence.Writes.Select((path, index) => $"{index + 1}. {Describe(path)}"))
            + "\n" + evidence.Progress);

    private static string Describe(string path)
    {
        var parent = Path.GetFileName(Path.GetDirectoryName(path));
        return parent + "/" + Path.GetFileName(path);
    }

    /// <summary>Crash points of one of <paramref name="parts"/> contiguous ranges of 1..<paramref name="writes"/>.</summary>
    private static IEnumerable<object[]> CrashPoints(int writes, int part, int parts)
    {
        var first = (part - 1) * writes / parts + 1;
        var last = part * writes / parts;
        return Enumerable.Range(first, last - first + 1).Select(point => new object[] { point });
    }

    private string? LaneOf(string key)
    {
        var lanes = TaskStates.All.Where(state => Directory.Exists(Path.Combine(_watchPath, state, key)))
            .ToArray();
        Assert.True(lanes.Length <= 1, $"Card {key} appears in lanes: {string.Join(", ", lanes)}; files: "
            + string.Join("; ", lanes.Select(state => state + "=" + string.Join(",",
                Directory.EnumerateFiles(Path.Combine(_watchPath, state, key), "*", SearchOption.AllDirectories)
                    .Select(path => Path.GetRelativePath(Path.Combine(_watchPath, state, key), path))))));
        return lanes.SingleOrDefault();
    }

    private static async Task<IReadOnlyList<JsonElement>> Findings(HttpClient client)
    {
        using var report = JsonDocument.Parse(await client.GetStringAsync(
            $"/api/projects/{ProjectName}/batch-gate/invariants"));
        return report.RootElement.GetProperty("findings").EnumerateArray()
            .Select(item => item.Clone()).ToArray();
    }

    private sealed class SimulatedProcessDeath(string path) : Exception($"The host died after writing {path}.");

    /// <summary>
    /// The modelled host dies right after the write numbered <c>crashAt</c>
    /// (or the first one <c>crashesAfter</c> selects): that write is durable,
    /// the call that made it throws, and every later write of the dead host
    /// throws before it starts.
    /// </summary>
    private sealed class CrashAfterWrite
    {
        private readonly int? _crashAt;
        private readonly Func<string, bool>? _crashesAfter;
        private readonly List<string> _writes = [];
        private bool _crashed;

        public CrashAfterWrite(int? crashAt) => _crashAt = crashAt;
        public CrashAfterWrite(Func<string, bool> crashesAfter) => _crashesAfter = crashesAfter;

        public bool Crashed { get { lock (_writes) return _crashed; } }
        public IReadOnlyList<string> Writes { get { lock (_writes) return _writes.ToArray(); } }

        public void Observe(string path, BatchGateWriteStage stage)
        {
            lock (_writes)
            {
                if (_crashed) throw new SimulatedProcessDeath(path);
                if (stage == BatchGateWriteStage.Starting) return;
                _writes.Add(path);
                if (_writes.Count != _crashAt && _crashesAfter?.Invoke(path) != true) return;
                _crashed = true;
            }
            throw new SimulatedProcessDeath(path);
        }
    }
}
