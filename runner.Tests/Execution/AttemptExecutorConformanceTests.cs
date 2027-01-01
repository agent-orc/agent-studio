// clock-independent: the choice time and the legacy entry time are evidence values that never meet "now".
using AgentRunner.Execution;
using AgentRunner.Tests.WorkContainers;
using AgentRunner.WorkContainers;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TaskServer.Execution;
using FixtureExecutor = AgentStudio.TaskServer.Execution.KubernetesJobExecutor;
using Xunit;

namespace AgentRunner.Tests.Execution;

/// <summary>
/// AGT-5038: every executor honours the shared execution contract. Each case
/// runs against the process executor (a real bounded process) and the Docker
/// work-container and Kubernetes fixture executors over their fake runtimes.
/// </summary>
public sealed class AttemptExecutorConformanceTests : IDisposable
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(60);
    private static readonly DateTime ChosenAt = DateTime.Parse("2026-12-13T10:00:00Z").ToUniversalTime();
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"attempt-executor-{Guid.NewGuid():N}");

    public static TheoryData<string> Executors => new() { AttemptExecutorKinds.Process, AttemptExecutorKinds.Container, AttemptExecutorKinds.KubernetesJob };

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    [Theory]
    [MemberData(nameof(Executors))]
    public async Task Submit_persists_the_choice_before_launch_and_settles_through_acknowledgement(string kind)
    {
        var harness = new Harness(kind, _root);
        await using var executor = harness.Create();
        var key = Key();

        var submitted = await harness.SubmitAsync(executor, key, blocking: false);
        Assert.Equal(AttemptExecutionState.Submitted, submitted.State);
        Assert.Equal(kind, submitted.Choice!.Executor);

        var exited = await executor.WaitAsync(key, Within());
        Assert.Equal(AttemptExecutionState.Exited, exited.State);
        var result = await executor.CollectResultAsync(key, Within());
        Assert.NotNull(result);
        Assert.Equal("succeeded", result.Outcome);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(AttemptExecutionState.Collected, (await executor.LookupAsync(key, Within())).State);
        var acknowledged = await executor.AcknowledgeAsync(key, result.Digest, Within());
        Assert.Equal(AttemptExecutionState.Acknowledged, acknowledged.State);
        Assert.Equal(1, harness.Launches);
    }

    [Theory]
    [MemberData(nameof(Executors))]
    public async Task Lost_submit_reply_is_retried_without_a_second_launch(string kind)
    {
        var harness = new Harness(kind, _root);
        await using var executor = harness.Create();
        var key = Key();

        await harness.SubmitAsync(executor, key, blocking: false);
        // The caller never saw the reply and submits the same attempt and fence again.
        var replay = await harness.SubmitAsync(executor, key, blocking: false);
        await executor.WaitAsync(key, Within());

        Assert.Equal(kind, replay.Choice!.Executor);
        Assert.Equal(1, harness.Launches);
        var conflict = await Assert.ThrowsAsync<AttemptExecutionException>(() =>
            harness.SubmitAsync(executor, key, blocking: false, capabilityIdentity: "refuse"));
        Assert.Equal(AttemptExecutionErrorClass.ChoiceConflict, conflict.Error);
        var stale = await Assert.ThrowsAsync<AttemptExecutionException>(() =>
            harness.SubmitAsync(executor, key with { Fence = key.Fence - 1 }, blocking: false));
        Assert.Equal(AttemptExecutionErrorClass.StaleFence, stale.Error);
        var lookupStale = await Assert.ThrowsAsync<AttemptExecutionException>(() =>
            executor.LookupAsync(key with { LeaseId = "lease-other" }, Within()));
        Assert.Equal(AttemptExecutionErrorClass.StaleFence, lookupStale.Error);
        Assert.Equal(1, harness.Launches);
    }

    [Theory]
    [MemberData(nameof(Executors))]
    public async Task Restart_reports_an_unowned_run_lost_and_keeps_a_finished_result(string kind)
    {
        var harness = new Harness(kind, _root);
        var finished = Key("attempt-finished");
        var running = Key("attempt-running");
        var before = harness.Create();
        await harness.SubmitAsync(before, finished, blocking: false);
        await before.WaitAsync(finished, Within());
        await harness.SubmitAsync(before, running, blocking: true);
        await harness.WaitUntilRunningAsync(before, running);
        // Local runs stop with their daemon. Simulate loss of the independently owned Job too.
        await before.DisposeAsync();
        harness.LoseJob(running);

        await using var after = harness.Create();
        var lost = await after.LookupAsync(running, Within());
        Assert.Equal(AttemptExecutionState.Lost, lost.State);
        Assert.StartsWith("executor-lost", lost.Reason);
        var missing = await Assert.ThrowsAsync<AttemptExecutionException>(() => after.CollectResultAsync(running, Within()));
        Assert.Equal(AttemptExecutionErrorClass.ResultMissing, missing.Error);
        // A replacement never launches the same fence again; a takeover needs a higher fence.
        Assert.Equal(AttemptExecutionState.Lost, (await harness.SubmitAsync(after, running, blocking: false)).State);
        var launchesBeforeTakeover = harness.Launches;
        var takeover = running with { Fence = running.Fence + 1 };
        await harness.SubmitAsync(after, takeover, blocking: false);
        Assert.Equal(AttemptExecutionState.Exited, (await after.WaitAsync(takeover, Within())).State);
        Assert.Equal(launchesBeforeTakeover + 1, harness.Launches);

        var result = await after.CollectResultAsync(finished, Within());
        Assert.Equal("succeeded", result!.Outcome);
    }

    [Theory]
    [MemberData(nameof(Executors))]
    public async Task Duplicate_results_collect_to_one_digest_across_restarts(string kind)
    {
        var harness = new Harness(kind, _root);
        var key = Key();
        AttemptExecutionResult first;
        await using (var executor = harness.Create())
        {
            await harness.SubmitAsync(executor, key, blocking: false);
            await executor.WaitAsync(key, Within());
            first = (await executor.CollectResultAsync(key, Within()))!;
            var second = (await executor.CollectResultAsync(key, Within()))!;
            Assert.Equal(first, second);
        }

        await using var restarted = harness.Create();
        var replayed = (await restarted.CollectResultAsync(key, Within()))!;
        Assert.Equal(first.Digest, replayed.Digest);
        Assert.Equal(first.Payload, replayed.Payload);
        var conflict = await Assert.ThrowsAsync<AttemptExecutionException>(() =>
            restarted.AcknowledgeAsync(key, "sha256:" + new string('0', 64), Within()));
        Assert.Equal(AttemptExecutionErrorClass.ResultConflict, conflict.Error);
        Assert.Equal(AttemptExecutionState.Acknowledged, (await restarted.AcknowledgeAsync(key, first.Digest, Within())).State);
        Assert.Equal(AttemptExecutionState.Acknowledged, (await restarted.AcknowledgeAsync(key, first.Digest, Within())).State);
        Assert.Equal(first.Digest, (await restarted.CollectResultAsync(key, Within()))!.Digest);
        Assert.Equal(1, harness.Launches);
    }

    [Theory]
    [MemberData(nameof(Executors))]
    public async Task Cancellation_stops_the_run_and_never_reports_a_late_result(string kind)
    {
        var harness = new Harness(kind, _root);
        await using var executor = harness.Create();
        var key = Key();
        await harness.SubmitAsync(executor, key, blocking: true);
        await harness.WaitUntilRunningAsync(executor, key);
        Assert.Null(await executor.CollectResultAsync(key, Within()));

        var cancelled = await executor.CancelAsync(key, "operator stop", Within());

        Assert.Equal(AttemptExecutionState.Cancelled, cancelled.State);
        Assert.Equal("operator stop", cancelled.Reason);
        Assert.True(harness.Stopped, "the backend run was not stopped and cleaned up");
        Assert.Equal(AttemptExecutionState.Cancelled, (await executor.CancelAsync(key, "again", Within())).State);
        Assert.Equal(AttemptExecutionState.Cancelled, (await executor.LookupAsync(key, Within())).State);
        var missing = await Assert.ThrowsAsync<AttemptExecutionException>(() => executor.CollectResultAsync(key, Within()));
        Assert.Equal(AttemptExecutionErrorClass.ResultMissing, missing.Error);
        var noAcknowledgement = await Assert.ThrowsAsync<AttemptExecutionException>(() =>
            executor.AcknowledgeAsync(key, "sha256:" + new string('0', 64), Within()));
        Assert.Equal(AttemptExecutionErrorClass.ResultMissing, noAcknowledgement.Error);
    }

    [Theory]
    [MemberData(nameof(Executors))]
    public async Task Old_records_without_a_choice_still_load_and_report_their_state(string kind)
    {
        var harness = new Harness(kind, _root);
        Directory.CreateDirectory(harness.LedgerDirectory);
        // The entry shape before the choice existed: no "choice" property.
        await File.WriteAllTextAsync(harness.LegacyEntryPath("attempt-old"), $$"""
            {"attemptId":"attempt-old","role":"coding","leaseId":"lease-1","fence":4,"executor":"{{kind}}",
             "state":"Running","instance":"previous-daemon","updatedAtUtc":"2026-12-01T00:00:00Z"}
            """);
        await using var executor = harness.Create();
        var old = new AttemptExecutionKey("attempt-old", "lease-1", 4);

        var status = await executor.LookupAsync(old, Within());

        Assert.Null(status.Choice);
        Assert.Equal(AttemptExecutionState.Lost, status.State);
        Assert.Equal(AttemptExecutionState.Lost, (await executor.CancelAsync(old, "late", Within())).State);
        var takeover = old with { LeaseId = "lease-2", Fence = 5 };
        var resubmitted = await harness.SubmitAsync(executor, takeover, blocking: false);
        Assert.Equal(kind, resubmitted.Choice!.Executor);
        Assert.Equal(AttemptExecutionState.Exited, (await executor.WaitAsync(takeover, Within())).State);
    }

    [Theory]
    [MemberData(nameof(Executors))]
    public async Task A_choice_for_another_executor_is_refused_before_launch(string kind)
    {
        var harness = new Harness(kind, _root);
        await using var executor = harness.Create();
        var other = kind == AttemptExecutorKinds.Process ? AttemptExecutorKinds.Container : AttemptExecutorKinds.Process;

        var refused = await Assert.ThrowsAsync<AttemptExecutionException>(() =>
            harness.SubmitAsync(executor, Key(), blocking: false, executorKind: other));

        Assert.Equal(AttemptExecutionErrorClass.ExecutorUnavailable, refused.Error);
        Assert.Equal(0, harness.Launches);
        var unknown = await Assert.ThrowsAsync<AttemptExecutionException>(() => executor.LookupAsync(Key(), Within()));
        Assert.Equal(AttemptExecutionErrorClass.UnknownAttempt, unknown.Error);
    }

    private static AttemptExecutionKey Key(string attemptId = "attempt-1") => new(attemptId, "lease-1", 7);

    private static CancellationToken Within() => new CancellationTokenSource(Deadline).Token;

    /// <summary>Builds one executor kind over its real backend and counts launches.</summary>
    private sealed class Harness
    {
        private readonly string _kind;
        private readonly string _root;
        private readonly string _marker;
        private readonly HashSet<string> _blockingContainers = new(StringComparer.Ordinal);
        private readonly TaskCompletionSource _blockingEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly WorkContainerExecutorTests.FakeRuntime _runtime;
        private readonly FakeKubernetesFixtureApi _kubernetes = new();

        public Harness(string kind, string root)
        {
            _kind = kind;
            _root = root;
            _marker = Path.Combine(root, "launches");
            Directory.CreateDirectory(_marker);
            _runtime = new WorkContainerExecutorTests.FakeRuntime
            {
                OnWait = async (container, ct) =>
                {
                    bool blocking;
                    lock (_blockingContainers) blocking = _blockingContainers.Contains(container);
                    if (!blocking) return 0;
                    _blockingEntered.TrySetResult();
                    await Task.Delay(Timeout.Infinite, ct);
                    return 0;
                },
            };
        }

        public string LedgerDirectory => Path.Combine(_root, "ledger");

        public int Launches => _kind switch
        {
            AttemptExecutorKinds.Process => Directory.GetFiles(_marker).Length,
            AttemptExecutorKinds.KubernetesJob => _kubernetes.Creates,
            _ => _runtime.Calls.Count(call => call.StartsWith("start ", StringComparison.Ordinal)),
        };

        public string LegacyEntryPath(string attemptId) => Path.Combine(LedgerDirectory,
            (_kind == AttemptExecutorKinds.KubernetesJob ? KubernetesFixturePlan.Hash(attemptId) : attemptId) + ".json");

        public void LoseJob(AttemptExecutionKey key)
        {
            if (_kind == AttemptExecutorKinds.KubernetesJob) _kubernetes.Jobs.Remove(_kubernetes.For(key));
        }

        /// <summary>The process never reached its end, or the stopped container was removed.</summary>
        public bool Stopped
        {
            get
            {
                if (_kind == AttemptExecutorKinds.Process) return !File.Exists(Path.Combine(_root, "finished"));
                if (_kind == AttemptExecutorKinds.KubernetesJob) return _kubernetes.Jobs.Count == 0;
                string[] blocking;
                lock (_blockingContainers) blocking = [.. _blockingContainers];
                return blocking.All(name => _runtime.Calls.Contains($"rm {name}")
                    && _runtime.Containers.All(item => item.Resource.Name != name));
            }
        }

        public DurableAttemptExecutorProxy Create() => _kind switch
        {
            AttemptExecutorKinds.Process => new(new ProcessAttemptExecutor(LedgerDirectory)),
            AttemptExecutorKinds.KubernetesJob => new(new FixtureExecutor(new KubernetesFixtureApi(_kubernetes.Client()), LedgerDirectory), _kubernetes),
            _ => new(new ContainerAttemptExecutor(new WorkContainerExecutor(_runtime,
                WorkContainerPolicyTests.Settings() with { StateDirectory = Path.Combine(_root, "containers") },
                () => new HostMemory(56L << 30, 62L << 30)), LedgerDirectory)),
        };

        public Task<AttemptExecutionStatus> SubmitAsync(DurableAttemptExecutorProxy executor, AttemptExecutionKey key,
            bool blocking, string capabilityIdentity = "process", string? executorKind = null)
        {
            var choice = new AttemptExecutionChoice(executorKind ?? _kind, CapabilityProtocol.AttemptContainment,
                capabilityIdentity, false, "conformance", ChosenAt,
                _kind != AttemptExecutorKinds.Process ? WorkContainerPolicyTests.Digest : null);
            var request = new AttemptExecutionRequest(AttemptExecutionRoles.Coding, key, choice);
            if (blocking)
                lock (_blockingContainers) _blockingContainers.Add(ContainerName(key));
            return _kind switch
            {
                AttemptExecutorKinds.Process => executor.SubmitProcessAsync(request, ProcessWork(key, blocking), Within()),
                AttemptExecutorKinds.KubernetesJob => executor.SubmitFixtureAsync(request, Within()),
                _ => executor.SubmitContainerAsync(request, ContainerWork(key), Within()),
            };
        }

        public async Task WaitUntilRunningAsync(DurableAttemptExecutorProxy executor, AttemptExecutionKey key)
        {
            using var deadline = new CancellationTokenSource(Deadline);
            if (_kind == AttemptExecutorKinds.KubernetesJob)
                await executor.StartFixtureAsync(key, deadline.Token);
            else if (_kind == AttemptExecutorKinds.Container)
                await _blockingEntered.Task.WaitAsync(deadline.Token);
            else
                while (!File.Exists(Path.Combine(_marker, $"{key.AttemptId}-f{key.Fence}"))) await Task.Delay(20, deadline.Token);
            Assert.Equal(AttemptExecutionState.Running, (await executor.LookupAsync(key, deadline.Token)).State);
        }

        private static string ContainerName(AttemptExecutionKey key)
            => $"agent-work-{WorkContainerLaunchPlanner.Sanitize(key.AttemptId)}-f{key.Fence}";

        private ProcessAttemptWork ProcessWork(AttemptExecutionKey key, bool blocking)
        {
            var launched = Path.Combine(_marker, $"{key.AttemptId}-f{key.Fence}");
            var finished = Path.Combine(_root, "finished");
            var limits = new WorkContainerLimits(2, 0, WorkerResourceEnvelope.MinimumTasksMax);
            if (OperatingSystem.IsWindows())
                return new ProcessAttemptWork(_root, "cmd.exe",
                    ["/d", "/c", blocking
                        ? $"echo.> \"{launched}\" & ping -n 120 127.0.0.1 > nul & echo.> \"{finished}\""
                        : $"echo.> \"{launched}\" & echo done"], limits);
            return new ProcessAttemptWork(_root, "/bin/sh",
                ["-c", blocking ? $"touch '{launched}'; sleep 120; touch '{finished}'" : $"touch '{launched}'; echo done"], limits);
        }

        private static ContainerAttemptWork ContainerWork(AttemptExecutionKey key) => new(
            WorkContainerPolicyTests.Attempt() with { AttemptId = key.AttemptId, LeaseId = key.LeaseId, Fence = key.Fence },
            WorkContainerPolicyTests.Digest, new WorkContainerGrant(1, 1, 3));
    }

    /// <summary>One handle over either executor so each case reads the same.</summary>
    private sealed class DurableAttemptExecutorProxy : IAsyncDisposable
    {
        private readonly ProcessAttemptExecutor? _process;
        private readonly ContainerAttemptExecutor? _container;
        private readonly FixtureExecutor? _fixture;
        private readonly FakeKubernetesFixtureApi? _fakeApi;

        public DurableAttemptExecutorProxy(ProcessAttemptExecutor process) => _process = process;
        public DurableAttemptExecutorProxy(ContainerAttemptExecutor container) => _container = container;

        public DurableAttemptExecutorProxy(FixtureExecutor fixture, FakeKubernetesFixtureApi fakeApi)
        {
            _fixture = fixture;
            _fakeApi = fakeApi;
        }

        private IAttemptExecutor Executor => (IAttemptExecutor?)_process ?? (IAttemptExecutor?)_container ?? _fixture!;

        public Task<AttemptExecutionStatus> SubmitFixtureAsync(AttemptExecutionRequest request, CancellationToken ct)
            => _fixture!.SubmitAsync(request, new KubernetesFixtureWork("http://fixture.invalid/start"), ct);

        public async Task StartFixtureAsync(AttemptExecutionKey key, CancellationToken ct)
        {
            var job = _fakeApi!.For(key);
            Assert.True(await _fixture!.GrantStartAsync(key, job.Token, job.Pods[0].Uid, ct));
        }

        public Task<AttemptExecutionStatus> SubmitProcessAsync(AttemptExecutionRequest request, ProcessAttemptWork work,
            CancellationToken ct) => _process!.SubmitAsync(request, work, ct);

        public Task<AttemptExecutionStatus> SubmitContainerAsync(AttemptExecutionRequest request, ContainerAttemptWork work,
            CancellationToken ct) => _container!.SubmitAsync(request, work, ct);

        public async Task<AttemptExecutionStatus> WaitAsync(AttemptExecutionKey key, CancellationToken ct)
        {
            if (_fixture is not null)
            {
                var status = await _fixture.LookupAsync(key, ct);
                if (AttemptExecutionContract.IsActive(status.State))
                {
                    await StartFixtureAsync(key, ct);
                    _fakeApi!.Complete(key);
                }
                return await _fixture.WaitAsync(key, ct);
            }
            return await (_process is not null ? _process.WaitAsync(key, ct) : _container!.WaitAsync(key, ct));
        }

        public Task<AttemptExecutionStatus> LookupAsync(AttemptExecutionKey key, CancellationToken ct) => Executor.LookupAsync(key, ct);
        public Task<AttemptExecutionStatus> CancelAsync(AttemptExecutionKey key, string reason, CancellationToken ct)
            => Executor.CancelAsync(key, reason, ct);
        public Task<AttemptExecutionResult?> CollectResultAsync(AttemptExecutionKey key, CancellationToken ct)
            => Executor.CollectResultAsync(key, ct);
        public Task<AttemptExecutionStatus> AcknowledgeAsync(AttemptExecutionKey key, string digest, CancellationToken ct)
            => Executor.AcknowledgeAsync(key, digest, ct);

        public ValueTask DisposeAsync() => _fixture is not null ? _fixture.DisposeAsync()
            : _process is not null ? _process.DisposeAsync() : _container!.DisposeAsync();
    }
}
