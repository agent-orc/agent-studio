using System.Collections.Concurrent;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using System.Diagnostics;

using Xunit;
using Xunit.Abstractions;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-2726: unit coverage for <see cref="GitStateIndexService"/> itself -
/// debounced single-flight coalescing per repository, stale-while-revalidate
/// snapshot serving, bounded cross-repository concurrency, and change-driven
/// (not request-driven) re-indexing. The full request-path/HEAD-churn flow is
/// covered end to end by
/// <see cref="JobsEndpointPerfTests.TaskListEndpoints_ColdAndHeadChurn_StartNoGitProcessAndReturnUnderOneSecond"/>;
/// these tests isolate the indexer's own scheduling logic with fake
/// build/warm delegates so they run in milliseconds.
/// </summary>
public sealed class GitStateIndexServiceTests(ITestOutputHelper output) : IDisposable
{
    private readonly List<string> _tempDirs = [];

    public void Dispose()
    {
        foreach (var dir in _tempDirs)
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* best-effort */ }
        }
    }

    private string NewRepoWatchPath(string projectName)
    {
        var root = Path.Combine(Path.GetTempPath(), "git-state-index-test-" + Guid.NewGuid().ToString("N"));
        var jobs = Path.Combine(root, "jobs");
        var repo = Path.Combine(root, "repo");
        Directory.CreateDirectory(jobs);
        Directory.CreateDirectory(Path.Combine(repo, ".git", "refs", "heads"));
        File.WriteAllText(Path.Combine(repo, ".git", "HEAD"), "ref: refs/heads/main\n");
        File.WriteAllText(Path.Combine(repo, ".git", "refs", "heads", "main"), new string('0', 40) + "\n");
        _tempDirs.Add(root);
        return jobs;

        // Callers read WatchPathEntry.Path (jobs) and RootPath/RepositoryPath
        // (repo) via the config built in BuildScanner below.
    }

    private static string UseExternalGitDirectory(string repoPath)
    {
        var gitMarker = Path.Combine(repoPath, ".git");
        var gitDirectory = Path.Combine(Path.GetDirectoryName(repoPath)!, "git-data");
        RunGit(repoPath, "init", "-q");
        Directory.Move(gitMarker, gitDirectory);
        File.WriteAllText(gitMarker, "gitdir: ../git-data\n");
        return gitMarker;
    }

    private static TaskScannerService BuildScanner(string projectName, string jobsPath, string repoPath)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["WatchPaths:0:Name"] = projectName,
                ["WatchPaths:0:Path"] = jobsPath,
                ["WatchPaths:0:RootPath"] = repoPath,
                ["WatchPaths:0:RepositoryPath"] = repoPath,
            })
            .Build();
        var summary = new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config);
        return new TaskScannerService(config, NullLogger<TaskScannerService>.Instance, summary);
    }

    private static TaskWatcherService BuildWatcher(TaskScannerService scanner)
    {
        var config = new ConfigurationBuilder().Build();
        return new TaskWatcherService(scanner, NullLogger<TaskWatcherService>.Instance, config);
    }

    private static GitStateIndexOptions FastOptions(int maxConcurrentRepos = 2) => new(
        MaxConcurrentRepos: maxConcurrentRepos,
        Debounce: TimeSpan.FromMilliseconds(20),
        SweepInterval: TimeSpan.FromSeconds(5),
        SlowRunWarnMs: TimeSpan.FromSeconds(5));

    private static FakeTimeProvider NewClock() => new(
        new DateTimeOffset(2026, 9, 26, 12, 0, 0, TimeSpan.Zero));

    /// <summary>A fake per-repository build delegate that counts and can block on demand.</summary>
    private sealed class FakeBuilder
    {
        private readonly int _spawnsPerRun;
        public int Calls;
        public int ConcurrentCalls;
        public int PeakConcurrentCalls;
        public TaskCompletionSource<bool>? Gate;

        public FakeBuilder(int spawnsPerRun = 7) => _spawnsPerRun = spawnsPerRun;

        public async Task<TaskListGitProjection> BuildAsync(IReadOnlyCollection<TaskInfo> tasks)
        {
            Interlocked.Increment(ref Calls);
            var concurrent = Interlocked.Increment(ref ConcurrentCalls);
            InterlockedMax(ref PeakConcurrentCalls, concurrent);
            try
            {
                if (Gate is { } gate) await gate.Task;
                for (var i = 0; i < _spawnsPerRun; i++) GitProcessTelemetry.Record("rev-list", 1, 0);
                return TaskListGitProjection.Empty;
            }
            finally
            {
                Interlocked.Decrement(ref ConcurrentCalls);
            }
        }

        private static void InterlockedMax(ref int target, int value)
        {
            int initial;
            do
            {
                initial = Volatile.Read(ref target);
                if (value <= initial) return;
            } while (Interlocked.CompareExchange(ref target, value, initial) != initial);
        }
    }

    /// <summary>
    /// How long a wait for background indexer progress may take before the
    /// test calls it stuck. Every condition here is reached in milliseconds on
    /// an idle machine; the budget exists only to turn a hang into a failure,
    /// so it is sized for the worst scheduling delay a fully loaded suite run
    /// can impose rather than for the expected duration. A five-second budget
    /// measured how busy the machine was, not whether the indexer worked, and
    /// is what timed these tests out under the full suite. The wait still
    /// returns the instant the condition holds, so nothing is slowed down and
    /// no wrong answer is tolerated.
    /// </summary>
    private static readonly TimeSpan IndexerProgressBudget = TimeSpan.FromSeconds(60);

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? IndexerProgressBudget);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("Condition was not met in time.");
            await Task.Delay(10);
        }
    }

    [Fact]
    public async Task RequestRefresh_SingleTrigger_ProducesOneRunAndPublishesSnapshot()
    {
        var jobsPath = NewRepoWatchPath("proj");
        var repoPath = Path.Combine(Path.GetDirectoryName(jobsPath)!, "repo");
        var scanner = BuildScanner("proj", jobsPath, repoPath);
        var watcher = BuildWatcher(scanner);
        var cache = new TaskListGitProjectionCache();
        var builder = new FakeBuilder();
        using var service = new GitStateIndexService(
            scanner, watcher, cache, builder.BuildAsync, _ => { }, NullLogger.Instance, FastOptions(), TimeProvider.System);

        await service.StartAsync(CancellationToken.None);
        try
        {
            // The "startup" pass fires for every known repository without any
            // external trigger.
            await WaitUntilAsync(() => Volatile.Read(ref builder.Calls) >= 1);
            Assert.Contains("proj", service.KnownProjects);
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task IndexRun_PublishesItsConfigCaptureIntoTheSharedOriginStore()
    {
        // AGT-3083: integration lookups read the origin the index already
        // captured, so they spawn no `git config` of their own.
        var jobsPath = NewRepoWatchPath("proj");
        var repoPath = Path.Combine(Path.GetDirectoryName(jobsPath)!, "repo");
        Directory.Delete(Path.Combine(repoPath, ".git"), recursive: true);
        RunGit(repoPath, "init", "-q");
        RunGit(repoPath, "remote", "add", "origin", "https://example.invalid/indexed.git");
        var captures = 0;
        var store = new GitOriginStore(root =>
        {
            Interlocked.Increment(ref captures);
            return GitConfigSignature.Capture(root);
        });
        var scanner = BuildScanner("proj", jobsPath, repoPath);
        var builder = new FakeBuilder();
        using var service = new GitStateIndexService(
            scanner, BuildWatcher(scanner), new TaskListGitProjectionCache(), builder.BuildAsync, _ => { },
            NullLogger.Instance, FastOptions(), new FakeTimeProvider(), originStore: store);

        await service.StartAsync(CancellationToken.None);
        try
        {
            await WaitUntilAsync(() => Volatile.Read(ref builder.Calls) >= 1);
            Assert.Equal("https://example.invalid/indexed.git", store.ReadOrigin(repoPath));
            Assert.Equal(0, Volatile.Read(ref captures));
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task RequestRefresh_BurstOfTriggersDuringDebounceWindow_CollapsesToOneRun()
    {
        var jobsPath = NewRepoWatchPath("proj");
        var repoPath = Path.Combine(Path.GetDirectoryName(jobsPath)!, "repo");
        var scanner = BuildScanner("proj", jobsPath, repoPath);
        var watcher = BuildWatcher(scanner);
        var cache = new TaskListGitProjectionCache();
        var builder = new FakeBuilder();
        using var service = new GitStateIndexService(
            scanner, watcher, cache, builder.BuildAsync, _ => { }, NullLogger.Instance, FastOptions(), TimeProvider.System);

        await service.StartAsync(CancellationToken.None);
        try
        {
            await WaitUntilAsync(() => Volatile.Read(ref builder.Calls) >= 1);
            var callsAfterStartup = Volatile.Read(ref builder.Calls);

            // Simulate the historical pattern: many trigger events (board
            // polls / task-folder writes) landing faster than the debounce
            // window. This is the exact scenario that used to recompute the
            // whole board on every one of these - now it collapses to one run.
            for (var i = 0; i < 300; i++) service.RequestRefresh("proj", "replay");

            await Task.Delay(200); // > debounce (20ms), short window to observe coalescing
            await WaitUntilAsync(() => !service.IsRunning("proj"));

            var totalCalls = Volatile.Read(ref builder.Calls);
            Assert.True(
                totalCalls - callsAfterStartup <= 2,
                $"300 rapid triggers inside one debounce window produced {totalCalls - callsAfterStartup} runs; expected at most 2 (debounce + at most one coalesced rerun).");
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task RequestRefresh_TriggerArrivingMidRun_CoalescesIntoOneRerunAfterCurrentRunFinishes()
    {
        var jobsPath = NewRepoWatchPath("proj");
        var repoPath = Path.Combine(Path.GetDirectoryName(jobsPath)!, "repo");
        var scanner = BuildScanner("proj", jobsPath, repoPath);
        var watcher = BuildWatcher(scanner);
        var cache = new TaskListGitProjectionCache();
        var builder = new FakeBuilder { Gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously) };
        using var service = new GitStateIndexService(
            scanner, watcher, cache, builder.BuildAsync, _ => { }, NullLogger.Instance, FastOptions(), TimeProvider.System);

        await service.StartAsync(CancellationToken.None);
        try
        {
            // Block the startup run in flight, then fire a burst of triggers
            // while it is still running - they must coalesce into exactly one
            // rerun, not one per trigger.
            await WaitUntilAsync(() => service.IsRunning("proj"));
            for (var i = 0; i < 50; i++) service.RequestRefresh("proj", "mid-run-burst");

            builder.Gate.SetResult(true);
            // First run completes, exactly one coalesced rerun follows and
            // then finishes (the fake no longer blocks on the second call).
            //
            // Wait for the rerun itself, not for a gap in IsRunning: between
            // the first run completing and the coalesced rerun starting the
            // service is legitimately not running, so a waiter on
            // !IsRunning can return in that gap and leave only the fixed
            // 100 ms below to cover the rerun's whole scheduling latency. On
            // a loaded host that window is not enough and the assert reads
            // Calls=1 for a service that did exactly the right thing - the
            // 15:55 full-suite failure this reproduces. The rerun's own call
            // count is the observable, so wait on that first.
            await WaitUntilAsync(() => Volatile.Read(ref builder.Calls) >= 2);
            await WaitUntilAsync(() => !service.IsRunning("proj"));
            // Quiet window kept afterwards: it is what would surface a third
            // run, which is the failure this test exists to catch.
            await Task.Delay(100);

            Assert.Equal(2, Volatile.Read(ref builder.Calls));
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task InFlightRun_ServesThePriorSnapshotAsStaleUntilTheRunCompletes()
    {
        var jobsPath = NewRepoWatchPath("proj");
        var repoPath = Path.Combine(Path.GetDirectoryName(jobsPath)!, "repo");
        var scanner = BuildScanner("proj", jobsPath, repoPath);
        var watcher = BuildWatcher(scanner);
        var cache = new TaskListGitProjectionCache();
        var task = new TaskInfo
        {
            Id = "task-1",
            TaskKey = "watch::task-1",
            Title = "task-1",
            State = TaskStates.Completed,
            ProjectName = "proj",
            WatchPath = jobsPath,
        };
        var priorSignal = new TaskMergeSignal { Branch = "task/task-1" };
        cache.SetSnapshot(jobsPath, new TaskListGitProjection(
            new Dictionary<string, TaskMergeSignal>(StringComparer.Ordinal) { [task.TaskKey] = priorSignal },
            new Dictionary<string, TaskIntegrationStatus>(StringComparer.Ordinal),
            new Dictionary<string, TaskPublishSignal>(StringComparer.Ordinal),
            new Dictionary<string, TaskTestRunEvidence>(StringComparer.Ordinal),
            new Dictionary<string, AgentStudio.Shared.ReviewProjectionView>(StringComparer.Ordinal)),
            DateTimeOffset.UtcNow.AddMinutes(-1));

        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var builder = new FakeBuilder { Gate = gate };
        using var service = new GitStateIndexService(
            scanner, watcher, cache, builder.BuildAsync, _ => { }, NullLogger.Instance, FastOptions(), TimeProvider.System);

        await service.StartAsync(CancellationToken.None);
        try
        {
            // Running is set before MarkRefreshing. The gated builder starts
            // after that cache update and holds the run open for both reads.
            await WaitUntilAsync(() => Volatile.Read(ref builder.Calls) >= 1);

            // The run is in flight: reads must still return the prior
            // snapshot (never block, never spawn Git), but freshness reports
            // Stale so the UI can show "updating".
            var stillServed = cache.ReadCacheOnly([task]);
            Assert.Same(priorSignal, stillServed.Merge[task.TaskKey]);
            Assert.True(cache.ReadFreshness([task]).Stale);

            gate.SetResult(true);
            await WaitUntilAsync(() => !service.IsRunning("proj"));

            Assert.False(cache.ReadFreshness([task]).Stale);
        }
        finally
        {
            gate.TrySetResult(true);
            await service.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task RequestPath_NeverSpawnsGit_EvenAfterARunThatDidSpawn()
    {
        var jobsPath = NewRepoWatchPath("proj");
        var repoPath = Path.Combine(Path.GetDirectoryName(jobsPath)!, "repo");
        var scanner = BuildScanner("proj", jobsPath, repoPath);
        var watcher = BuildWatcher(scanner);
        var cache = new TaskListGitProjectionCache();
        var builder = new FakeBuilder(spawnsPerRun: 7);
        using var service = new GitStateIndexService(
            scanner, watcher, cache, builder.BuildAsync, _ => { }, NullLogger.Instance, FastOptions(), TimeProvider.System);

        await service.StartAsync(CancellationToken.None);
        try
        {
            await WaitUntilAsync(() => Volatile.Read(ref builder.Calls) >= 1);
            await WaitUntilAsync(() => !service.IsRunning("proj"));

            using var telemetry = GitProcessTelemetry.BeginRequest("tasks/list", NullLogger.Instance, includeNested: true);
            var task = new TaskInfo
            {
                Id = "task-1", TaskKey = "watch::task-1", Title = "t", State = TaskStates.Completed,
                ProjectName = "proj", WatchPath = jobsPath,
            };
            _ = cache.ReadCacheOnly([task]);
            Assert.Equal(0, GitProcessTelemetry.CurrentTally()!.Value.Spawns);
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task CrossRepositoryConcurrency_NeverExceedsTheConfiguredBound()
    {
        const int repoCount = 6;
        const int maxConcurrent = 2;
        var scanner = BuildScannerForRepositories(repoCount);
        var watcher = BuildWatcher(scanner);
        var cache = new TaskListGitProjectionCache();
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var builder = new FakeBuilder { Gate = gate };
        using var service = new GitStateIndexService(
            scanner, watcher, cache, builder.BuildAsync, _ => { }, NullLogger.Instance, FastOptions(maxConcurrent), TimeProvider.System);

        await service.StartAsync(CancellationToken.None);
        try
        {
            // All six repositories fire their "startup" trigger at once;
            // the process-wide semaphore must cap how many run concurrently.
            await WaitUntilAsync(() => Volatile.Read(ref builder.Calls) == maxConcurrent);
            await Task.Delay(100);
            Assert.Equal(maxConcurrent, Volatile.Read(ref builder.ConcurrentCalls));

            gate.SetResult(true);
            await WaitUntilAsync(() => Volatile.Read(ref builder.Calls) == repoCount);

            Assert.True(
                builder.PeakConcurrentCalls <= maxConcurrent,
                $"peak concurrent index runs was {builder.PeakConcurrentCalls}, over the configured bound of {maxConcurrent}.");
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task RepositoryWaitingForItsFirstRun_LogsOnceAtFiveMinutes()
    {
        var scanner = BuildScannerForRepositories(2);
        var logger = new RecordingLogger();
        var timers = NewClock();
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var builder = new FakeBuilder { Gate = gate };
        var options = FastOptions(maxConcurrentRepos: 1) with { SweepInterval = TimeSpan.FromHours(1) };
        using var service = new GitStateIndexService(scanner, BuildWatcher(scanner), new TaskListGitProjectionCache(),
            builder.BuildAsync, _ => { }, logger, options, NewClock(), timerProvider: timers);

        await service.StartAsync(CancellationToken.None);
        try
        {
            await service.Restoration;
            timers.Advance(TimeSpan.FromMinutes(5) - TimeSpan.FromMilliseconds(1));
            await WaitUntilAsync(() => Volatile.Read(ref builder.Calls) == 1);
            Assert.All(service.GetRepositoryStatuses(), status => Assert.True(status.Refreshing));
            var waiting = Assert.Single(service.GetRepositoryStatuses(), status => status.FirstRunStartedAt is null);
            const string marker = "git-index-no-run-since-start";
            Assert.Equal(0, logger.Count(marker));

            timers.Advance(TimeSpan.FromMilliseconds(1));
            Assert.Equal(1, logger.Count(marker));
            var warning = logger.First(marker);
            Assert.Equal(LogLevel.Warning, warning.Level);
            Assert.Equal($"{marker} repository={waiting.ProjectName}", warning.Message);

            timers.Advance(TimeSpan.FromMinutes(5));
            Assert.Equal(1, logger.Count(marker));
            gate.SetResult(true);
            await WaitUntilAsync(() => service.GetRepositoryStatuses().All(status => status.FirstRunStartedAt is not null));
        }
        finally
        {
            gate.TrySetResult(true);
            await service.StopAsync(CancellationToken.None);
        }
    }

    private TaskScannerService BuildScannerForRepositories(int count)
    {
        var paths = new Dictionary<string, string?>();
        for (var i = 0; i < count; i++)
        {
            var project = $"proj-{i}";
            var jobs = NewRepoWatchPath(project);
            var repo = Path.Combine(Path.GetDirectoryName(jobs)!, "repo");
            paths[$"WatchPaths:{i}:Name"] = project;
            paths[$"WatchPaths:{i}:Path"] = jobs;
            paths[$"WatchPaths:{i}:RootPath"] = repo;
            paths[$"WatchPaths:{i}:RepositoryPath"] = repo;
        }
        var config = new ConfigurationBuilder().AddInMemoryCollection(paths).Build();
        var summary = new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config);
        return new TaskScannerService(config, NullLogger<TaskScannerService>.Instance, summary);
    }

    [Fact]
    public async Task FileSystemChange_UnderGitRefs_TriggersAReindexWithoutAnyExplicitRequestRefreshCall()
    {
        var jobsPath = NewRepoWatchPath("proj");
        var repoPath = Path.Combine(Path.GetDirectoryName(jobsPath)!, "repo");
        var scanner = BuildScanner("proj", jobsPath, repoPath);
        var watcher = BuildWatcher(scanner);
        var cache = new TaskListGitProjectionCache();
        var builder = new FakeBuilder();
        using var service = new GitStateIndexService(
            scanner, watcher, cache, builder.BuildAsync, _ => { }, NullLogger.Instance, FastOptions(), TimeProvider.System);

        await service.StartAsync(CancellationToken.None);
        try
        {
            await WaitUntilAsync(() => Volatile.Read(ref builder.Calls) >= 1);
            await WaitUntilAsync(() => !service.IsRunning("proj"));
            var callsAfterStartup = Volatile.Read(ref builder.Calls);

            // Simulate a ref move (a commit on the current branch) purely as
            // a filesystem write - no git binary needed to prove the watcher
            // reacts to it.
            File.WriteAllText(Path.Combine(repoPath, ".git", "refs", "heads", "main"), new string('1', 40) + "\n");

            await WaitUntilAsync(() => Volatile.Read(ref builder.Calls) > callsAfterStartup);
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
        }
    }

    /// <summary>
    /// Load-fixture regression test replaying the measured 2026-09-06
    /// 20:00-20:55 trigger pattern from
    /// docs/system/reports (AGT-2726 task doc): 315 <c>tasks/list-refresh</c>
    /// calls in 55 minutes (~5.7/min) each averaging ~7.1 git spawns
    /// (2,243 spawns / 315 calls), on top of hundreds more from
    /// <c>board/integration-status</c> (437 calls), <c>board/merge-status</c>
    /// (328 calls), and <c>git/inventory</c> (173 calls) - about 1,253 combined
    /// trigger-shaped calls over the window, ~23/min.
    ///
    /// <para>
    /// Under the old request-cadence-triggered design, every one of those
    /// calls could queue its own recompute, which is exactly how the
    /// measurement produced ~3,980 git spawns in 55 minutes (~72/min). This
    /// fixture replays the same call VOLUME (not the literal 55 minutes of
    /// wall-clock) against the indexer and asserts the actual number of index
    /// runs - the only place a git spawn can occur - stays bounded by the
    /// debounce window, not by the trigger count. That is what keeps the real
    /// system under the acceptance target of 20 spawns/minute: spawns only
    /// happen on actual runs, and actual runs no longer scale with request
    /// traffic.
    /// </para>
    /// </summary>
    [Fact]
    public async Task ReplayOfMeasuredTriggerPattern_RunCountStaysBoundedByDebounceNotByTriggerVolume()
    {
        const int spawnsPerRunHistoricalAverage = 7; // 2,243 spawns / 315 calls, rounded.
        const int combinedTriggerCallsInWindow = 1253; // 315 + 437 + 328 + 173, see docstring.
        const double acceptedSpawnsPerMinute = 20;

        var jobsPath = NewRepoWatchPath("proj");
        var repoPath = Path.Combine(Path.GetDirectoryName(jobsPath)!, "repo");
        var scanner = BuildScanner("proj", jobsPath, repoPath);
        var watcher = BuildWatcher(scanner);
        var cache = new TaskListGitProjectionCache();
        var builder = new FakeBuilder(spawnsPerRunHistoricalAverage);
        using var service = new GitStateIndexService(
            scanner, watcher, cache, builder.BuildAsync, _ => { }, NullLogger.Instance, FastOptions(), TimeProvider.System);

        await service.StartAsync(CancellationToken.None);
        try
        {
            await WaitUntilAsync(() => Volatile.Read(ref builder.Calls) >= 1);
            await WaitUntilAsync(() => !service.IsRunning("proj"));
            var callsAfterStartup = Volatile.Read(ref builder.Calls);

            // Replay the full measured call volume for one repository, fired
            // as fast as the test can issue them (a strictly harder case than
            // the real 55-minute spread, since real spacing gives even more
            // opportunity for triggers to land inside the same debounce
            // window or the same in-flight run).
            for (var i = 0; i < combinedTriggerCallsInWindow; i++) service.RequestRefresh("proj", "replay");

            await Task.Delay(200);
            await WaitUntilAsync(() => !service.IsRunning("proj"));

            var runsFromReplay = Volatile.Read(ref builder.Calls) - callsAfterStartup;
            var spawnsFromReplay = runsFromReplay * spawnsPerRunHistoricalAverage;
            var naiveRequestDrivenSpawns = combinedTriggerCallsInWindow * spawnsPerRunHistoricalAverage;

            // The regression bound: however many triggers land, the indexer
            // must not re-run once per trigger. A handful of runs (debounce
            // coalescing plus at most one rerun per already-in-flight run) is
            // the whole point of the redesign.
            Assert.True(
                runsFromReplay <= 5,
                $"{combinedTriggerCallsInWindow} replayed triggers produced {runsFromReplay} index runs; " +
                "expected a small constant regardless of trigger volume (debounce + single-flight coalescing).");
            Assert.True(
                spawnsFromReplay < naiveRequestDrivenSpawns,
                $"Replay spawns ({spawnsFromReplay}) should be far below the naive per-request-triggered total " +
                $"({naiveRequestDrivenSpawns}) for the same {combinedTriggerCallsInWindow}-call volume.");
            // Sanity check against the acceptance target's shape: even
            // spread over the full 55-minute measurement window, this
            // fixture's replayed spawn count is nowhere near the 20/min
            // budget (55 * 20 = 1,100), let alone the historical ~3,980.
            Assert.True(spawnsFromReplay < 55 * acceptedSpawnsPerMinute);
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task UnchangedTaskEvent_DoesNotRecomputeGitProjection()
    {
        var jobsPath = NewRepoWatchPath("proj");
        var scanner = BuildScanner("proj", jobsPath, Path.Combine(Path.GetDirectoryName(jobsPath)!, "repo"));
        var cache = new TaskListGitProjectionCache();
        var builder = new FakeBuilder();
        using var service = new GitStateIndexService(scanner, BuildWatcher(scanner), cache,
            builder.BuildAsync, _ => { }, NullLogger.Instance, FastOptions(), NewClock());
        await service.StartAsync(CancellationToken.None);
        try
        {
            await WaitUntilAsync(() => !service.IsRunning("proj") && Volatile.Read(ref builder.Calls) > 0);
            var before = Volatile.Read(ref builder.Calls);
            for (var i = 0; i < 40; i++) service.RequestRefresh("proj", "task-event");
            await Task.Delay(150);
            Assert.Equal(before, Volatile.Read(ref builder.Calls));
        }
        finally { await service.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public void PipelineRuntimeLogWrites_DoNotChangeGitInputOrReviewSubjectGeneration()
    {
        var jobsPath = NewRepoWatchPath("proj");
        var folder = Path.Combine(jobsPath, "task-1");
        Directory.CreateDirectory(folder);
        var task = new TaskInfo
        {
            Id = "task-1", TaskKey = "task-1", ProjectName = "proj",
            WatchPath = jobsPath, FolderPath = folder,
        };
        var cache = new TaskListGitProjectionCache();
        var before = GitStateIndexService.CaptureTaskInputSignature([task], cache);
        var runtimeLog = Path.Combine(folder, PipelineExecutionLog.FileName);

        for (var i = 0; i < 10; i++)
        {
            File.WriteAllText(runtimeLog, new string('x', i + 1));
            Assert.False(GitStateIndexService.IsGitRelevantSidecar(runtimeLog));
            Assert.Equal(before, GitStateIndexService.CaptureTaskInputSignature([task], cache));
            Assert.Equal(0, cache.SubjectVersion(folder));
        }

        var subject = ReviewSubjectStore.PathFor(folder);
        Directory.CreateDirectory(Path.GetDirectoryName(subject)!);
        File.WriteAllText(subject, "new review subject");
        Assert.True(GitStateIndexService.IsGitRelevantSidecar(subject));
        Assert.NotEqual(before, GitStateIndexService.CaptureTaskInputSignature([task], cache));
    }

    [Fact]
    public void RemoteReviewGradeReport_IsAReviewInputOfItsTaskFolder()
    {
        // AGT-3845: a grade report did not change the run input, so the
        // indexer skipped the run and the card kept a projection without it.
        var jobsPath = NewRepoWatchPath("proj");
        var folder = Path.Combine(jobsPath, "task-1");
        Directory.CreateDirectory(folder);
        var task = new TaskInfo
        {
            Id = "task-1", TaskKey = "task-1", ProjectName = "proj",
            WatchPath = jobsPath, FolderPath = folder,
        };
        var cache = new TaskListGitProjectionCache();
        var before = GitStateIndexService.CaptureTaskInputSignature([task], cache);
        var report = Path.Combine(folder, "remote-review-grade-review_1.md");
        File.WriteAllText(report, "---\ntype: remote-review-grade\n---\n");

        Assert.True(GitStateIndexService.IsReviewGradeReport(report));
        Assert.False(GitStateIndexService.IsReviewGradeReport(Path.Combine(folder, "remote-review-review_1.json")));
        Assert.True(cache.MarkTaskInputChanged(report, folder));
        Assert.Equal(1, cache.SubjectVersion(folder));
        Assert.NotEqual(before, GitStateIndexService.CaptureTaskInputSignature([task], cache));
        // A repeated watcher event for the same bytes is not a new input.
        Assert.False(cache.MarkTaskInputChanged(report, folder));
    }

    [Fact]
    public void SameLengthReviewSubjectRewrite_WithPreservedTimestamp_ChangesInputGeneration()
    {
        var jobsPath = NewRepoWatchPath("proj");
        var folder = Path.Combine(jobsPath, "task-1");
        Directory.CreateDirectory(folder);
        var task = new TaskInfo
        {
            Id = "task-1", TaskKey = "task-1", ProjectName = "proj",
            WatchPath = jobsPath, FolderPath = folder,
        };
        var subject = ReviewSubjectStore.PathFor(folder);
        Directory.CreateDirectory(Path.GetDirectoryName(subject)!);
        File.WriteAllText(subject, "old");
        var originalTime = File.GetLastWriteTimeUtc(subject);
        var cache = new TaskListGitProjectionCache();
        var before = GitStateIndexService.CaptureTaskInputSignature([task], cache);

        File.SetLastWriteTimeUtc(subject, originalTime.AddMinutes(1));
        Assert.False(cache.MarkTaskInputChanged(subject));
        Assert.Equal(before, GitStateIndexService.CaptureTaskInputSignature([task], cache));

        File.WriteAllText(subject, "new");
        File.SetLastWriteTimeUtc(subject, originalTime);
        Assert.True(cache.MarkTaskInputChanged(subject));
        Assert.Equal(1, cache.SubjectVersion(folder));
        Assert.NotEqual(before, GitStateIndexService.CaptureTaskInputSignature([task], cache));
        Assert.False(cache.MarkTaskInputChanged(subject));
    }

    [Fact]
    public async Task DuplicateTaskId_LiveAndArchived_PublishesSnapshotAndSettles()
    {
        var jobsPath = NewRepoWatchPath("proj");
        var repoPath = Path.Combine(Path.GetDirectoryName(jobsPath)!, "repo");
        // Legacy layout: the scanner takes the id from the folder name, so both
        // folders must share it to produce one TaskKey twice.
        foreach (var state in new[] { TaskStates.Progress, TaskStates.Archive })
        {
            var folder = Path.Combine(jobsPath, state, "dup");
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "task.json"),
                $"{{\"id\":\"dup\",\"state\":\"{state}\",\"title\":\"Duplicate\"}}");
        }
        var scanner = BuildScanner("proj", jobsPath, repoPath);
        var cache = new TaskListGitProjectionCache();
        var builder = new FakeBuilder();
        using var service = new GitStateIndexService(scanner, BuildWatcher(scanner), cache,
            builder.BuildAsync, _ => { }, NullLogger.Instance, FastOptions(), NewClock());
        await service.StartAsync(CancellationToken.None);
        try
        {
            // Before the fix every run compared the de-duplicated input with a
            // raw re-read, was marked superseded and re-ran forever without
            // publishing a snapshot.
            await WaitUntilAsync(() => !service.IsRunning("proj") && Volatile.Read(ref builder.Calls) > 0
                && !cache.ReadFreshness([new TaskInfo { WatchPath = jobsPath }]).Stale);
            var settled = Volatile.Read(ref builder.Calls);
            await Task.Delay(300);
            Assert.Equal(settled, Volatile.Read(ref builder.Calls));
        }
        finally { await service.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public async Task MissedReviewSubjectEvent_IsRecoveredBySafetySweep()
    {
        var jobsPath = NewRepoWatchPath("proj");
        var repoPath = Path.Combine(Path.GetDirectoryName(jobsPath)!, "repo");
        var folder = Path.Combine(jobsPath, TaskStates.Progress, "task-1");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "task.json"),
            "{\"id\":\"task-1\",\"state\":\"3-progress\",\"title\":\"Task\"}");
        var subject = ReviewSubjectStore.PathFor(folder);
        Directory.CreateDirectory(Path.GetDirectoryName(subject)!);
        File.WriteAllText(subject, "old");
        var originalTime = File.GetLastWriteTimeUtc(subject);

        var scanner = BuildScanner("proj", jobsPath, repoPath);
        var cache = new TaskListGitProjectionCache();
        var calls = 0;
        Task<TaskListGitProjection> Build(IReadOnlyCollection<TaskInfo> tasks)
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(TaskListGitProjection.Empty with
            {
                Signatures = tasks.ToDictionary(task => task.TaskKey, TaskGitSignature.For),
                SubjectVersions = tasks.ToDictionary(task => task.TaskKey,
                    task => cache.SubjectVersion(task.FolderPath)),
            });
        }
        using var service = new GitStateIndexService(scanner, BuildWatcher(scanner), cache,
            Build, _ => { }, NullLogger.Instance,
            FastOptions() with { SweepInterval = TimeSpan.FromMilliseconds(100) }, NewClock());
        await service.StartAsync(CancellationToken.None);
        try
        {
            await WaitUntilAsync(() => Volatile.Read(ref calls) >= 1 && !service.IsRunning("proj"));
            var task = Assert.Single(scanner.ScanAllJobsRaw());
            Assert.Equal("ready", cache.ReadTask(task).State);
            var originalGeneration = cache.ReadTask(task).Generation;

            // The task watcher is deliberately not started. The sweep must
            // recover the change even when size and timestamp are unchanged.
            File.WriteAllText(subject, "new");
            File.SetLastWriteTimeUtc(subject, originalTime);
            await WaitUntilAsync(() => Volatile.Read(ref calls) >= 2
                && cache.ReadTask(task).Generation > originalGeneration
                && cache.ReadTask(task).State == "ready");
        }
        finally { await service.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public async Task RefChangeDuringRefresh_DiscardsOldComputationAndPublishesRerun()
    {
        var jobsPath = NewRepoWatchPath("proj");
        var repoPath = Path.Combine(Path.GetDirectoryName(jobsPath)!, "repo");
        var scanner = BuildScanner("proj", jobsPath, repoPath);
        var builder = new FakeBuilder
        {
            Gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously),
        };
        using var service = new GitStateIndexService(scanner, BuildWatcher(scanner),
            new TaskListGitProjectionCache(), builder.BuildAsync, _ => { }, NullLogger.Instance,
            FastOptions(), NewClock());
        await service.StartAsync(CancellationToken.None);
        try
        {
            await WaitUntilAsync(() => Volatile.Read(ref builder.Calls) == 1);
            File.WriteAllText(Path.Combine(repoPath, ".git", "refs", "heads", "main"),
                new string('2', 40) + "\n");
            builder.Gate!.SetResult(true);
            await WaitUntilAsync(() => Volatile.Read(ref builder.Calls) >= 2);
            await WaitUntilAsync(() => !service.IsRunning("proj")
                && service.GetRepositoryStatuses().FirstOrDefault()?.GitStateAt is not null);
            Assert.True(Volatile.Read(ref builder.Calls) >= 2);
        }
        finally { await service.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public async Task IncludedConfigChangeDuringRefresh_DiscardsOldComputation()
    {
        var jobsPath = NewRepoWatchPath("proj");
        var repoPath = Path.Combine(Path.GetDirectoryName(jobsPath)!, "repo");
        var extra = Path.Combine(Path.GetDirectoryName(jobsPath)!, "included.conf");
        RunGit(repoPath, "init", "-q");
        File.WriteAllText(extra, "[remote \"origin\"]\nurl = https://example.invalid/one.git\n");
        RunGit(repoPath, "config", "--local", "include.path", extra);
        var initialConfig = GitConfigSignature.Capture(repoPath);
        Assert.Equal("https://example.invalid/one.git", initialConfig.OriginUrl);
        Assert.Contains(initialConfig.Files, file => FileSystemPathComparer.Instance.Equals(file.Path, extra));
        var scanner = BuildScanner("proj", jobsPath, repoPath);
        var builder = new FakeBuilder
        {
            Gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously),
        };
        using var service = new GitStateIndexService(scanner, BuildWatcher(scanner),
            new TaskListGitProjectionCache(), builder.BuildAsync, _ => { }, NullLogger.Instance,
            FastOptions(), NewClock());
        await service.StartAsync(CancellationToken.None);
        try
        {
            await WaitUntilAsync(() => Volatile.Read(ref builder.Calls) == 1);
            var capturedConfig = GitConfigSignature.Capture(repoPath);
            Assert.Equal("https://example.invalid/one.git", capturedConfig.OriginUrl);
            File.WriteAllText(extra, "[remote \"origin\"]\nurl = https://example.invalid/two.git\n");
            Assert.False(GitConfigSignature.FilesUnchanged(capturedConfig));
            builder.Gate!.SetResult(true);
            await WaitUntilAsync(() => Volatile.Read(ref builder.Calls) >= 2);
            await WaitUntilAsync(() => service.GetRepositoryStatuses().FirstOrDefault()?.GitStateAt is not null);
        }
        finally { await service.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public async Task InvalidIncludedConfig_LogsBoundedRetriesAndRecovers()
    {
        var jobsPath = NewRepoWatchPath("proj");
        var repoPath = Path.Combine(Path.GetDirectoryName(jobsPath)!, "repo");
        RunGit(repoPath, "init", "-q");
        var configPath = Path.Combine(repoPath, ".git", "config");
        File.WriteAllText(configPath, "[include\npath = missing.conf\n");
        var scanner = BuildScanner("proj", jobsPath, repoPath);
        var logger = new RecordingLogger();
        var builder = new FakeBuilder();
        using var service = new GitStateIndexService(scanner, BuildWatcher(scanner),
            new TaskListGitProjectionCache(), builder.BuildAsync, _ => { }, logger,
            FastOptions() with { MaxRetries = 1 }, NewClock());
        await service.StartAsync(CancellationToken.None);
        try
        {
            await WaitUntilAsync(() => logger.Count("git-index-run-failed") >= 2);
            Assert.Equal("refresh-failed", service.GetRepositoryStatuses().Single().ReasonCode);
            Assert.Equal(0, Volatile.Read(ref builder.Calls));
            Assert.Equal(LogLevel.Warning, logger.First("git-index-run-failed").Level);
            Assert.IsType<IOException>(logger.First("git-index-run-failed").Exception);

            File.WriteAllText(configPath, "[core]\nrepositoryformatversion = 0\n");
            service.RequestRefresh("proj", "config-repaired");
            await WaitUntilAsync(() => service.GetRepositoryStatuses().Single().GitStateAt is not null);
            Assert.True(Volatile.Read(ref builder.Calls) >= 1);
        }
        finally { await service.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public async Task MissingRepository_KeepsPriorSnapshotAndReportsFailure()
    {
        var jobsPath = NewRepoWatchPath("proj");
        var repoPath = Path.Combine(Path.GetDirectoryName(jobsPath)!, "repo");
        var gitMarker = UseExternalGitDirectory(repoPath);
        var scanner = BuildScanner("proj", jobsPath, repoPath);
        var cache = new TaskListGitProjectionCache();
        var task = new TaskInfo { TaskKey = "job", WatchPath = jobsPath };
        var signal = new TaskMergeSignal { Branch = "task/retained" };
        var projection = TaskListGitProjection.Empty with
        {
            Merge = new Dictionary<string, TaskMergeSignal> { [task.TaskKey] = signal },
            Signatures = new Dictionary<string, string> { [task.TaskKey] = TaskGitSignature.For(task) },
        };
        var builds = 0;
        using var service = new GitStateIndexService(scanner, BuildWatcher(scanner), cache,
            _ => { Interlocked.Increment(ref builds); return Task.FromResult(projection); },
            _ => { }, NullLogger.Instance,
            FastOptions() with { MaxRetries = 0 }, NewClock());
        await service.StartAsync(CancellationToken.None);
        try
        {
            await WaitUntilAsync(() => !service.IsRunning("proj")
                && service.GetRepositoryStatuses().FirstOrDefault()?.GitStateAt is not null);
            var previous = cache.ReadTask(task);
            Assert.Equal("ready", previous.State);
            // The watcher holds the external Git directory open on Windows.
            // Removing only the unheld pointer makes the repository unavailable
            // without moving a directory with live watcher handles.
            File.Delete(gitMarker);
            service.RequestRefresh("proj", "repo-deleted");
            await WaitUntilAsync(() => cache.ReadTask(task).ReasonCode == "repository-unavailable");
            using var telemetry = GitProcessTelemetry.BeginRequest("tasks/detail/git", NullLogger.Instance,
                includeNested: true);
            var failed = cache.ReadTask(task);
            Assert.Equal(previous.ComputedAt, failed.ComputedAt);
            Assert.Equal(previous.ComputedAt, service.GetRepositoryStatuses().Single().GitStateAt);
            Assert.Equal("stale", failed.State);
            Assert.Equal(signal, failed.Data?.Merge);
            Assert.Equal(1, Volatile.Read(ref builds));
            Assert.Equal(0, GitProcessTelemetry.CurrentTally()!.Value.Spawns);
        }
        finally { await service.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public async Task DeletedLinkedWorktree_MarksTheLastSnapshotStale()
    {
        var temp = Path.Combine(Path.GetTempPath(), "git-index-worktree-" + Guid.NewGuid().ToString("N"));
        _tempDirs.Add(temp);
        var main = Path.Combine(temp, "main");
        var worktree = Path.Combine(temp, "task-worktree");
        var jobs = Path.Combine(temp, "jobs");
        Directory.CreateDirectory(main);
        Directory.CreateDirectory(jobs);
        RunGit(main, "init", "-q");
        RunGit(main, "-c", "user.name=Test", "-c", "user.email=test@example.invalid",
            "commit", "-q", "--allow-empty", "-m", "first");
        RunGit(main, "worktree", "add", "--detach", "-q", worktree);

        var before = GitRefSignature.Capture(worktree);
        RunGit(main, "-c", "user.name=Test", "-c", "user.email=test@example.invalid",
            "commit", "-q", "--allow-empty", "-m", "second");
        Assert.NotEqual(before, GitRefSignature.Capture(worktree));

        var scanner = BuildScanner("proj", jobs, worktree);
        var cache = new TaskListGitProjectionCache();
        using var service = new GitStateIndexService(scanner, BuildWatcher(scanner), cache,
            _ => Task.FromResult(TaskListGitProjection.Empty), _ => { }, NullLogger.Instance,
            FastOptions() with { MaxRetries = 0 }, NewClock());
        await service.StartAsync(CancellationToken.None);
        try
        {
            await WaitUntilAsync(() => !service.IsRunning("proj")
                && service.GetRepositoryStatuses().FirstOrDefault()?.GitStateAt is not null);
            Directory.Delete(worktree, recursive: true);
            service.RequestRefresh("proj", "worktree-deleted");
            await WaitUntilAsync(() => cache.ReadTask(new TaskInfo
                { TaskKey = "job", WatchPath = jobs }).ReasonCode == "repository-unavailable");
            Assert.NotNull(service.GetRepositoryStatuses().Single().GitStateAt);
        }
        finally { await service.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public async Task ProjectRepositoryPathChange_ReplacesTheOldSnapshotAndIndexesTheNewRepo()
    {
        var jobsPath = NewRepoWatchPath("proj");
        var firstRepo = Path.Combine(Path.GetDirectoryName(jobsPath)!, "repo");
        var secondJobs = NewRepoWatchPath("second");
        var secondRepo = Path.Combine(Path.GetDirectoryName(secondJobs)!, "repo");
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["WatchPaths:0:Name"] = "proj",
            ["WatchPaths:0:Path"] = jobsPath,
            ["WatchPaths:0:RootPath"] = firstRepo,
            ["WatchPaths:0:RepositoryPath"] = firstRepo,
        }).Build();
        var scanner = new TaskScannerService(config, NullLogger<TaskScannerService>.Instance,
            new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config));
        var builder = new FakeBuilder();
        var cache = new TaskListGitProjectionCache();
        using var service = new GitStateIndexService(scanner, BuildWatcher(scanner), cache,
            builder.BuildAsync, _ => { }, NullLogger.Instance,
            FastOptions() with { SweepInterval = TimeSpan.FromMilliseconds(100) }, NewClock());
        await service.StartAsync(CancellationToken.None);
        try
        {
            await WaitUntilAsync(() => service.GetRepositoryStatuses().FirstOrDefault()?.GitStateAt is not null);
            var firstGeneration = cache.Generation;
            config["WatchPaths:0:RootPath"] = secondRepo;
            config["WatchPaths:0:RepositoryPath"] = secondRepo;
            await WaitUntilAsync(() => Volatile.Read(ref builder.Calls) >= 2
                && cache.Generation > firstGeneration);
            await WaitUntilAsync(() => service.GetRepositoryStatuses().FirstOrDefault()?.GitStateAt is not null
                && !service.IsRunning("proj"));
            Assert.True(Volatile.Read(ref builder.Calls) >= 2);
        }
        finally { await service.StopAsync(CancellationToken.None); }
    }

    private static void RunGit(string root, params string[] args)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = root, RedirectStandardOutput = true,
            RedirectStandardError = true, UseShellExecute = false,
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, error);
    }

    private static string GitOutput(string root, params string[] args)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = root, RedirectStandardOutput = true,
            RedirectStandardError = true, UseShellExecute = false,
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, error);
        return output.Trim();
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task IndexRun_ThousandsOfRefs_UsesBoundedAncestrySpawns()
    {
        var jobsPath = NewRepoWatchPath("proj");
        var repoPath = Path.Combine(Path.GetDirectoryName(jobsPath)!, "repo");
        Directory.Delete(Path.Combine(repoPath, ".git"), recursive: true);
        RunGit(repoPath, "init", "-q");
        RunGit(repoPath, "-c", "user.name=Test", "-c", "user.email=test@example.invalid",
            "commit", "-q", "--allow-empty", "-m", "base");
        var baseSha = GitOutput(repoPath, "rev-parse", "HEAD");
        RunGit(repoPath, "-c", "user.name=Test", "-c", "user.email=test@example.invalid",
            "commit", "-q", "--allow-empty", "-m", "tip");
        var tip = GitOutput(repoPath, "rev-parse", "HEAD");
        var refs = Path.Combine(repoPath, ".git", "refs", "remotes", "origin", "agent-studio");
        Directory.CreateDirectory(refs);
        for (var i = 0; i < 3_000; i++)
            File.WriteAllText(Path.Combine(refs, $"result-{i:D4}"), (i % 2 == 0 ? baseSha : tip) + "\n");

        var graphCache = new GitAncestryGraphCache();
        var measureAncestry = 0;
        Task<TaskListGitProjection> Build(IReadOnlyCollection<TaskInfo> _)
        {
            if (Volatile.Read(ref measureAncestry) == 0)
                return Task.FromResult(TaskListGitProjection.Empty);
            var graph = graphCache.Get(repoPath, tip);
            var names = Directory.EnumerateFiles(refs).ToArray();
            Assert.Equal(3_000, names.Length);
            foreach (var name in names)
                Assert.True(graph.IsAncestor(File.ReadAllText(name).Trim(), tip));
            return Task.FromResult(TaskListGitProjection.Empty);
        }
        const string project = "proj";
        const string trigger = "ancestry-proof";
        var reports = new ConcurrentQueue<GitIndexRunReport>();
        var scanner = BuildScanner(project, jobsPath, repoPath);
        using var service = new GitStateIndexService(scanner, BuildWatcher(scanner),
            new TaskListGitProjectionCache(), Build, _ => { }, NullLogger.Instance,
            FastOptions(), NewClock());
        service.RunCompleted += reports.Enqueue;
        await service.StartAsync(CancellationToken.None);
        try
        {
            var startup = await WaitForRunAsync(reports, project, "startup");
            Assert.True(startup.Outcome == "published" && startup.InputVersion is not null, startup.ToString());
            Volatile.Write(ref measureAncestry, 1);
            service.RequestRefresh(project, trigger);
            var report = await WaitForRunAsync(reports, project, trigger);
            output.WriteLine(report.ToString());
            Assert.True(report.Outcome == "published" && report.InputVersion == startup.InputVersion, report.ToString());
            Assert.True(report.Spawns is >= 1 and <= 20, $"Expected 1 to 20 Git spawns. Observed {report}");
            Assert.Contains("rev-listx1=", report.Commands);
        }
        finally { await service.StopAsync(CancellationToken.None); }
    }

    private static async Task<GitIndexRunReport> WaitForRunAsync(
        ConcurrentQueue<GitIndexRunReport> reports, string project, string trigger)
    {
        bool Matches(GitIndexRunReport report) => report.ProjectName == project && report.Trigger == trigger;
        await WaitUntilAsync(() => reports.Any(Matches));
        return reports.First(Matches);
    }

    [Fact]
    public async Task IndexRun_Timeout_ReusesCompletedAncestryAndBacksOff()
    {
        var jobsPath = NewRepoWatchPath("proj");
        var repoPath = Path.Combine(Path.GetDirectoryName(jobsPath)!, "repo");
        Directory.Delete(Path.Combine(repoPath, ".git"), recursive: true);
        RunGit(repoPath, "init", "-q");
        RunGit(repoPath, "-c", "user.name=Test", "-c", "user.email=test@example.invalid",
            "commit", "-q", "--allow-empty", "-m", "tip");
        var tip = GitOutput(repoPath, "rev-parse", "HEAD");
        var graphCache = new GitAncestryGraphCache();
        GitAncestryGraph? firstGraph = null;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reports = new ConcurrentQueue<GitIndexRunReport>();
        var calls = 0;
        async Task<TaskListGitProjection> Build(IReadOnlyCollection<TaskInfo> _)
        {
            var graph = graphCache.Get(repoPath, tip);
            Assert.True(graph.IsAncestor(tip, tip));
            if (Interlocked.Increment(ref calls) == 1)
            {
                firstGraph = graph;
                entered.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, GitProcessBudget.Token);
            }
            else Assert.Same(firstGraph, graph);
            return TaskListGitProjection.Empty;
        }
        var clock = NewClock();
        var scanner = BuildScanner("proj", jobsPath, repoPath);
        using var service = new GitStateIndexService(scanner, BuildWatcher(scanner),
            new TaskListGitProjectionCache(), Build, _ => { }, NullLogger.Instance,
            FastOptions() with { RunDeadline = TimeSpan.FromMilliseconds(300), MaxRetries = 0 }, clock);
        service.RunCompleted += reports.Enqueue;
        await service.StartAsync(CancellationToken.None);
        try
        {
            await entered.Task.WaitAsync(IndexerProgressBudget);
            clock.Advance(TimeSpan.FromMilliseconds(301));
            var failed = await WaitForRunAsync(reports, "proj", "startup");
            await WaitUntilAsync(() => !service.IsRunning("proj"));
            Assert.True(failed.Outcome == "failed", failed.ToString());
            Assert.Equal("timeout", service.GetRepositoryStatuses().Single().ReasonCode);
            service.RequestRefresh("proj", "sweep");
            await Task.Delay(100);
            Assert.Equal(1, Volatile.Read(ref calls));

            clock.Advance(TimeSpan.FromMinutes(2));
            service.RequestRefresh("proj", "sweep");
            var recovered = await WaitForRunAsync(reports, "proj", "sweep");
            Assert.True(recovered.Outcome == "published", recovered.ToString());
            Assert.True(failed.Spawns > recovered.Spawns, $"Failed run {failed}. Recovered run {recovered}.");
            Assert.Null(service.GetRepositoryStatuses().Single().ReasonCode);
        }
        finally { await service.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public void VerificationGraph_MergeHistory_MatchesGitAncestry()
    {
        var jobsPath = NewRepoWatchPath("proj");
        var repoPath = Path.Combine(Path.GetDirectoryName(jobsPath)!, "repo");
        Directory.Delete(Path.Combine(repoPath, ".git"), recursive: true);
        RunGit(repoPath, "init", "-q");
        RunGit(repoPath, "-c", "user.name=Test", "-c", "user.email=test@example.invalid",
            "commit", "-q", "--allow-empty", "-m", "base");
        var baseSha = GitOutput(repoPath, "rev-parse", "HEAD");
        var mainBranch = GitOutput(repoPath, "symbolic-ref", "--short", "HEAD");
        RunGit(repoPath, "checkout", "-q", "-b", "side");
        RunGit(repoPath, "-c", "user.name=Test", "-c", "user.email=test@example.invalid",
            "commit", "-q", "--allow-empty", "-m", "side");
        var sideSha = GitOutput(repoPath, "rev-parse", "HEAD");
        RunGit(repoPath, "checkout", "-q", mainBranch);
        RunGit(repoPath, "-c", "user.name=Test", "-c", "user.email=test@example.invalid",
            "commit", "-q", "--allow-empty", "-m", "main");
        var mainSha = GitOutput(repoPath, "rev-parse", "HEAD");
        RunGit(repoPath, "-c", "user.name=Test", "-c", "user.email=test@example.invalid",
            "merge", "-q", "--no-ff", "side", "-m", "merge side");
        var tip = GitOutput(repoPath, "rev-parse", "HEAD");
        var graph = GitAncestryGraph.Read(repoPath, tip);
        Assert.True(graph.IsAncestor(baseSha, tip));
        Assert.True(graph.IsAncestor(sideSha, tip));
        Assert.True(graph.IsAncestor(mainSha, tip));
        Assert.False(graph.IsAncestor(sideSha, mainSha));
        Assert.False(graph.IsAncestor(mainSha, sideSha));
        Assert.False(graph.IsAncestor(tip, baseSha));
    }

    [Fact]
    public async Task SafetySweep_MissingRepository_LogsTypedConfigFailureAndKeepsSweeping()
    {
        var jobsPath = NewRepoWatchPath("proj");
        var repoPath = Path.Combine(Path.GetDirectoryName(jobsPath)!, "repo");
        var gitMarker = UseExternalGitDirectory(repoPath);
        var scanner = BuildScanner("proj", jobsPath, repoPath);
        var logger = new RecordingLogger();
        using var service = new GitStateIndexService(scanner, BuildWatcher(scanner),
            new TaskListGitProjectionCache(), _ => Task.FromResult(TaskListGitProjection.Empty),
            _ => { }, logger,
            FastOptions() with { SweepInterval = TimeSpan.FromMilliseconds(100), MaxRetries = 0 },
            NewClock());
        await service.StartAsync(CancellationToken.None);
        try
        {
            await WaitUntilAsync(() => !service.IsRunning("proj")
                && service.GetRepositoryStatuses().FirstOrDefault()?.GitStateAt is not null);
            File.Delete(gitMarker);

            // Two sweep passes prove the typed failure did not end the sweep loop.
            await WaitUntilAsync(() => logger.Count("git-state-sweep-config-unavailable") >= 2);
            await WaitUntilAsync(() =>
                service.GetRepositoryStatuses().Single().ReasonCode == "repository-unavailable");
            var entry = logger.First("git-state-sweep-config-unavailable");
            Assert.Equal(LogLevel.Debug, entry.Level);
            Assert.IsType<DirectoryNotFoundException>(entry.Exception);
        }
        finally { await service.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public void ReviewSubjectStamp_IsTheOneContentHashBehindWatcherAndInputSignature()
    {
        var jobsPath = NewRepoWatchPath("proj");
        var folder = Path.Combine(jobsPath, "task-1");
        Directory.CreateDirectory(folder);
        var task = new TaskInfo
        {
            Id = "task-1", TaskKey = "task-1", ProjectName = "proj",
            WatchPath = jobsPath, FolderPath = folder,
        };
        var subject = ReviewSubjectStore.PathFor(folder);
        var cache = new TaskListGitProjectionCache();

        Assert.Equal(default, TaskListGitProjectionCache.SidecarStamp(subject));
        var missing = GitStateIndexService.CaptureTaskInputSignature([task], cache);

        Directory.CreateDirectory(Path.GetDirectoryName(subject)!);
        File.WriteAllText(subject, "abc");
        var written = File.GetLastWriteTimeUtc(subject);
        Assert.Equal((true, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData("abc"u8))),
            TaskListGitProjectionCache.SidecarStamp(subject));
        var present = GitStateIndexService.CaptureTaskInputSignature([task], cache);
        Assert.NotEqual(missing, present);

        // Timestamp-only churn is invisible to both consumers of the stamp.
        File.SetLastWriteTimeUtc(subject, written.AddMinutes(1));
        Assert.Equal(present, GitStateIndexService.CaptureTaskInputSignature([task], cache));

        // A same-length content change is visible to both, with the same hash.
        File.WriteAllText(subject, "abd");
        File.SetLastWriteTimeUtc(subject, written);
        Assert.Equal((true, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData("abd"u8))),
            TaskListGitProjectionCache.SidecarStamp(subject));
        Assert.NotEqual(present, GitStateIndexService.CaptureTaskInputSignature([task], cache));
    }

    [Fact]
    public void SidecarGenerations_ChangeOnlyTheAffectedCardInput()
    {
        var jobsPath = NewRepoWatchPath("proj");
        var tasks = Enumerable.Range(0, 2).Select(i =>
        {
            var folder = Path.Combine(jobsPath, $"task-{i}");
            Directory.CreateDirectory(folder);
            return new TaskInfo
            {
                Id = $"task-{i}", TaskKey = $"task-{i}", ProjectName = "proj",
                WatchPath = jobsPath, FolderPath = folder,
            };
        }).ToArray();
        var cache = new TaskListGitProjectionCache();
        var first = GitStateIndexService.CaptureTaskInputSignatures(tasks, cache);
        Assert.Equal(first, GitStateIndexService.CaptureTaskInputSignatures(tasks, cache));

        ReviewRoundBudgetStore.Record(tasks[0].FolderPath,
            AgentStudio.OrchestrationDecisions.ReviewRoundBudgetLedger.Empty,
            new AgentStudio.OrchestrationDecisions.DeliveredReviewRound("round-1", [], []));
        var ledgerChange = GitStateIndexService.CaptureTaskInputSignatures(tasks, cache);
        Assert.NotEqual(first.Tasks, ledgerChange.Tasks);
        Assert.NotEqual(first.Durable, ledgerChange.Durable);

        IntegrationVerificationStore.Write(tasks[1].FolderPath, new IntegrationVerificationRecord
        {
            State = IntegrationVerificationStates.Unverified,
            Reason = "pending gate",
        });
        var verificationChange = GitStateIndexService.CaptureTaskInputSignatures(tasks, cache);
        Assert.NotEqual(ledgerChange.Tasks, verificationChange.Tasks);
        Assert.NotEqual(ledgerChange.Durable, verificationChange.Durable);
        Assert.Equal(verificationChange, GitStateIndexService.CaptureTaskInputSignatures(tasks, cache));
    }

    [Fact]
    public async Task RunReport_ShowsTheStepsAndTheSlowRunWarningNamesOneWithoutGitCommands()
    {
        var jobsPath = NewRepoWatchPath("proj");
        var repoPath = Path.Combine(Path.GetDirectoryName(jobsPath)!, "repo");
        void WriteCard(string id)
        {
            var folder = Path.Combine(jobsPath, TaskStates.Progress, id);
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "task.json"),
                $"{{\"id\":\"{id}\",\"state\":\"{TaskStates.Progress}\",\"title\":\"{id}\"}}");
        }
        WriteCard("card-a");
        var scanner = BuildScanner("proj", jobsPath, repoPath);
        var logger = new RecordingLogger();
        var clock = NewClock();
        var store = new GitFactStore(Path.Combine(Path.GetDirectoryName(jobsPath)!, "state", "git-facts.db"),
            NullLogger.Instance, clock);
        var reports = new System.Collections.Concurrent.ConcurrentQueue<GitIndexRunReport>();
        using var service = new GitStateIndexService(scanner, BuildWatcher(scanner),
            new TaskListGitProjectionCache(),
            async _ => { await Task.Delay(100); return TaskListGitProjection.Empty; },
            _ => { }, logger, FastOptions() with { SlowRunWarnMs = TimeSpan.Zero }, clock, factStore: store);
        service.RunCompleted += reports.Enqueue;
        await service.StartAsync(CancellationToken.None);
        try
        {
            await WaitUntilAsync(() => reports.Any(report => report.Outcome == "published"));
            // The first run resolves the configuration through Git; the second one starts no process.
            Assert.Contains("slowestCommand=config", logger.First("git-index-run-slow").Message);
            Assert.Equal(1, reports.First(report => report.Outcome == "published").CardRowsWritten);
            WriteCard("card-b");
            service.RequestRefresh("proj", "task-event");
            await WaitUntilAsync(() => reports.Count(report => report.Outcome == "published") >= 2);
        }
        finally { await service.StopAsync(CancellationToken.None); }

        var run = reports.Where(report => report.Outcome == "published").ElementAt(1);
        Assert.Equal(0, run.Spawns);
        Assert.Equal((1, 0), (run.CardRowsWritten, run.CardRowsDeleted));
        var steps = run.Steps;
        Assert.NotEqual(0, steps.ProjectionMs);
        Assert.Equal(1, logger.Count($"readTasksMs={steps.ReadTasksMs} captureInputMs={steps.CaptureInputMs} "
            + $"projectionMs={steps.ProjectionMs} cardFactPassMs={steps.CardFactPassMs} "
            + $"storePublishMs={steps.StorePublishMs} cardRowsWritten=1 cardRowsDeleted=0"));
        var slowest = steps.Slowest()!.Value;
        Assert.Equal(1, logger.Count($"git-index-run-slow repository=proj ms={run.ElapsedMs} "
            + $"slowestStep={slowest.Step} slowestMs={slowest.Ms}"));
    }

    [Fact]
    public async Task RunReport_OfAFailedProjection_KeepsItsTimeAndReportsNoCardRows()
    {
        var jobsPath = NewRepoWatchPath("proj");
        var scanner = BuildScanner("proj", jobsPath, Path.Combine(Path.GetDirectoryName(jobsPath)!, "repo"));
        var reports = new System.Collections.Concurrent.ConcurrentQueue<GitIndexRunReport>();
        using var service = new GitStateIndexService(scanner, BuildWatcher(scanner),
            new TaskListGitProjectionCache(),
            async _ => { await Task.Delay(100); throw new IOException("fake Git failure"); },
            _ => { }, NullLogger.Instance, FastOptions() with { MaxRetries = 0 }, NewClock());
        service.RunCompleted += reports.Enqueue;
        await service.StartAsync(CancellationToken.None);
        try { await WaitUntilAsync(() => reports.Any(report => report.Outcome == "failed")); }
        finally { await service.StopAsync(CancellationToken.None); }

        var failed = reports.First(report => report.Outcome == "failed");
        Assert.NotEqual(0, failed.Steps.ProjectionMs);
        Assert.Equal((0, 0), (failed.Steps.CardFactPassMs, failed.Steps.StorePublishMs));
        Assert.Equal((0, 0), (failed.CardRowsWritten, failed.CardRowsDeleted));
    }

    [Theory]
    [InlineData(5, 1, 1, 1, 1, "readTasks")]
    [InlineData(1, 5, 1, 1, 1, "captureInput")]
    [InlineData(1, 1, 5, 1, 1, "projection")]
    [InlineData(1, 1, 1, 5, 1, "cardFactPass")]
    [InlineData(1, 1, 1, 1, 5, "storePublish")]
    [InlineData(0, 0, 0, 0, 0, null)]
    public void RunSteps_NameTheSlowest(long read, long capture, long projection, long pass, long publish,
        string? expected)
        => Assert.Equal(expected, new GitIndexRunSteps(read, capture, projection, pass, publish).Slowest()?.Step);

    private sealed class RecordingLogger : ILogger
    {
        private readonly List<(LogLevel Level, string Message, Exception? Exception)> _entries = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (_entries) _entries.Add((logLevel, formatter(state, exception), exception));
        }

        public int Count(string marker)
        {
            lock (_entries) return _entries.Count(entry => entry.Message.Contains(marker, StringComparison.Ordinal));
        }

        public (LogLevel Level, string Message, Exception? Exception) First(string marker)
        {
            lock (_entries) return _entries.First(entry => entry.Message.Contains(marker, StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task FailureRetriesAreBounded()
    {
        var jobsPath = NewRepoWatchPath("proj");
        var scanner = BuildScanner("proj", jobsPath, Path.Combine(Path.GetDirectoryName(jobsPath)!, "repo"));
        var calls = 0;
        Task<TaskListGitProjection> Fail(IReadOnlyCollection<TaskInfo> _)
        {
            Interlocked.Increment(ref calls);
            throw new IOException("fake Git failure");
        }
        // Keep the independent safety sweep outside this retry-only observation window.
        using var service = new GitStateIndexService(scanner, BuildWatcher(scanner),
            new TaskListGitProjectionCache(), Fail, _ => { }, NullLogger.Instance,
            // This test covers immediate retries, not the independent safety sweep.
            // A loaded host can delay the final assertion past the sweep cadence.
            FastOptions() with { MaxRetries = 2, SweepInterval = TimeSpan.FromHours(1) }, NewClock());
        await service.StartAsync(CancellationToken.None);
        try
        {
            await WaitUntilAsync(() => Volatile.Read(ref calls) >= 3);
            await Task.Delay(250);
            Assert.Equal(3, Volatile.Read(ref calls));
        }
        finally { await service.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public async Task SafetySweep_RecoversFailedSnapshotWhenRepositoryInputIsUnchanged()
    {
        var jobsPath = NewRepoWatchPath("proj");
        var scanner = BuildScanner("proj", jobsPath, Path.Combine(Path.GetDirectoryName(jobsPath)!, "repo"));
        var cache = new TaskListGitProjectionCache();
        var clock = NewClock();
        var calls = 0;
        var fail = 0;
        Task<TaskListGitProjection> Build(IReadOnlyCollection<TaskInfo> _)
        {
            Interlocked.Increment(ref calls);
            if (Volatile.Read(ref fail) == 1) throw new IOException("transient Git failure");
            return Task.FromResult(TaskListGitProjection.Empty);
        }
        using var service = new GitStateIndexService(scanner, BuildWatcher(scanner), cache,
            Build, _ => { }, NullLogger.Instance,
            FastOptions() with { SweepInterval = TimeSpan.FromMilliseconds(100), MaxRetries = 0 },
            clock);
        await service.StartAsync(CancellationToken.None);
        try
        {
            await WaitUntilAsync(() => service.GetRepositoryStatuses().SingleOrDefault()?.GitStateAt is not null);
            var original = service.GetRepositoryStatuses().Single().GitStateAt;
            Volatile.Write(ref fail, 1);
            service.RequestRefresh("proj", "transient-failure");
            await WaitUntilAsync(() => service.GetRepositoryStatuses().Single().ReasonCode == "refresh-failed");
            var failedStatus = service.GetRepositoryStatuses().Single();
            Assert.Equal(original, failedStatus.GitStateAt);
            Assert.True(failedStatus.ConsecutiveFailures >= 1);
            Assert.Contains("transient Git failure", failedStatus.LastError);
            Assert.NotNull(failedStatus.FailureSince);
            Assert.True(cache.ReadFreshness([new TaskInfo { WatchPath = jobsPath }]).Stale);

            Volatile.Write(ref fail, 0);
            clock.Advance(TimeSpan.FromSeconds(1));
            await WaitUntilAsync(() => Volatile.Read(ref calls) >= 3
                && service.GetRepositoryStatuses().Single().ReasonCode is null
                && !cache.ReadFreshness([new TaskInfo { WatchPath = jobsPath }]).Stale);
            Assert.True(service.GetRepositoryStatuses().Single().GitStateAt > original);
        }
        finally { await service.StopAsync(CancellationToken.None); }
    }

    [SkippableFact]
    public async Task HangingGitFake_DeadlineKillsChildAndReleasesRepositorySlot()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "The fake Git process uses /bin/sh.");
        var jobsPath = NewRepoWatchPath("proj");
        var scanner = BuildScanner("proj", jobsPath, Path.Combine(Path.GetDirectoryName(jobsPath)!, "repo"));
        var childDone = new TaskCompletionSource<GitProcessResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var childStarting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<TaskListGitProjection> Hang(IReadOnlyCollection<TaskInfo> _) => Task.Run(() =>
        {
            childStarting.TrySetResult();
            var start = new ProcessStartInfo("/bin/sh")
            {
                RedirectStandardOutput = true, RedirectStandardError = true,
                UseShellExecute = false, CreateNoWindow = true,
            };
            start.ArgumentList.Add("-c");
            start.ArgumentList.Add("sleep 30");
            var result = GitNetworkProcessRunner.Run(start,
                cancellationToken: GitProcessBudget.Token);
            childDone.TrySetResult(result);
            return TaskListGitProjection.Empty;
        });
        var cache = new TaskListGitProjectionCache();
        var clock = NewClock();
        using var service = new GitStateIndexService(scanner, BuildWatcher(scanner), cache,
            Hang, _ => { }, NullLogger.Instance,
            FastOptions() with { RunDeadline = TimeSpan.FromMilliseconds(300), MaxRetries = 0 },
            clock);
        await service.StartAsync(CancellationToken.None);
        try
        {
            // The run deadline is on the injected clock (AGT-3321): only the
            // advance below can expire it, however slow the host is.
            await childStarting.Task.WaitAsync(TimeSpan.FromSeconds(10));
            clock.Advance(TimeSpan.FromMilliseconds(301));
            var result = await childDone.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await WaitUntilAsync(() => !service.IsRunning("proj"));
            Assert.Equal(GitProcessFailureKind.Cancelled, result.FailureKind);
            Assert.Equal("timeout", cache.ReadTask(new TaskInfo { TaskKey = "job", WatchPath = jobsPath }).ReasonCode);
        }
        finally { await service.StopAsync(CancellationToken.None); }
    }
}
