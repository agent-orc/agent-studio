using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// Correctness tests for the Cycle-1 TaskIndexCache. The perf claim of the
/// cache is "polled hot paths see O(1) reads instead of O(N) disk walks";
/// the correctness claim is "an explicit Invalidate() makes the next read
/// see what was just written, and the safety TTL eventually picks up
/// changes the watcher missed". These tests pin both.
/// </summary>
public class TaskIndexCacheTests : IDisposable
{
    private static readonly TimeSpan PublicationTimeout = TimeSpan.FromSeconds(30);
    private readonly string _watchPath;
    private readonly IConfiguration _config;
    private readonly TaskScannerService _scanner;
    private readonly TaskIndexCache _cache;

    [Fact]
    public async Task Startup_waiters_return_their_pool_workers_while_the_first_scan_is_held()
    {
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        var cache = new TaskIndexCache(_scanner, NullLogger<TaskIndexCache>.Instance, _config,
            () =>
            {
                entered.Set();
                Assert.True(release.Wait(TimeSpan.FromSeconds(30)), "the test did not release the first scan");
                return _scanner.ScanAllJobsRaw();
            });
        _scanner.SetIndexCache(cache);

        var calls = Enumerable.Range(0, 16)
            .Select(_ => Task.Factory.StartNew(
                () => _scanner.WaitForFirstPublicationAsync(CancellationToken.None),
                CancellationToken.None, TaskCreationOptions.DenyChildAttach, TaskScheduler.Default))
            .ToArray();
        Task[] waits;
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(15)));
            waits = await Task.WhenAll(calls).WaitAsync(TimeSpan.FromSeconds(15));
            Assert.All(waits, wait => Assert.False(wait.IsCompleted));
            Assert.Equal(0, cache.BlockingRefreshWaits);
        }
        finally { release.Set(); }

        await Task.WhenAll(waits).WaitAsync(TimeSpan.FromSeconds(15));
        Assert.NotNull(cache.TryGetPublished());
    }

    [Fact]
    public void AbsentCardOnDirtySnapshot_DoesNotRemainWarming()
    {
        WriteJob(TaskStates.Ready, "card-a", "Present");
        _cache.GetSnapshot();
        _cache.Invalidate();

        var missing = _cache.GetDetailFacts("card-gone", _watchPath);

        Assert.Null(missing.Info);
        Assert.False(missing.Warming);
    }

    [Fact]
    public async Task DetailFacts_DoNotWaitForUnrelatedRefresh_AndKeepOwnPublication()
    {
        WriteJob(TaskStates.Ready, "card-a", "First");
        WriteJob(TaskStates.Ready, "card-b", "Second");
        var clock = new FakeTimeProvider();
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var scans = 0;
        var cache = new TaskIndexCache(_scanner, NullLogger<TaskIndexCache>.Instance, _config,
            () =>
            {
                if (Interlocked.Increment(ref scans) > 1)
                {
                    entered.TrySetResult(true);
                    release.Task.GetAwaiter().GetResult();
                }
                return _scanner.ScanAllJobsRaw();
            }, timeProvider: clock);
        _scanner.SetIndexCache(cache);
        cache.GetSnapshot();
        cache.Invalidate();
        try
        {
            var first = cache.GetDetailFacts("card-a", _watchPath);
            Assert.Equal("First", first.Info?.Title);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(30), clock);

            var unrelated = cache.GetDetailFacts("card-a", _watchPath);
            Assert.Equal("First", unrelated.Info?.Title);

            cache.PublishCore(first.Info! with { Title = "Published A" });
            Assert.Equal("Published A", cache.GetDetailFacts("card-a", _watchPath).Info?.Title);
            WriteJob(TaskStates.Ready, "card-b", "Adopted B");
        }
        finally
        {
            release.TrySetResult(true);
        }
        if (cache.RefreshInFlight is { } refresh)
            await refresh.WaitAsync(TimeSpan.FromSeconds(30), clock);
        Assert.Equal("Published A", cache.GetDetailFacts("card-a", _watchPath).Info?.Title);
        Assert.Equal("Adopted B", cache.GetDetailFacts("card-b", _watchPath).Info?.Title);
    }

    [Fact]
    public async Task Rescan_DoesNotClearWatcherStalenessForAChangedFolder()
    {
        WriteJob(TaskStates.Ready, "card-a", "Before");
        var clock = new FakeTimeProvider();
        var scanned = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var scans = 0;
        var cache = new TaskIndexCache(_scanner, NullLogger<TaskIndexCache>.Instance, _config,
            () =>
            {
                var facts = _scanner.ScanAllJobsRaw();
                if (Interlocked.Increment(ref scans) > 1)
                {
                    scanned.TrySetResult(true);
                    release.Task.GetAwaiter().GetResult();
                }
                return facts;
            }, timeProvider: clock);
        _scanner.SetIndexCache(cache);
        cache.GetSnapshot();
        cache.Invalidate();
        _ = cache.GetDetailFacts("card-a", _watchPath);
        try
        {
            await scanned.Task;
            WriteJob(TaskStates.Ready, "card-a", "After changed");
            cache.NotifyCoreFileChanged(Path.Combine(_watchPath, TaskStates.Ready, "card-a", "task.json"));
        }
        finally { release.TrySetResult(true); }
        if (cache.RefreshInFlight is { } refresh) await refresh;
        var detail = cache.GetDetailFacts("card-a", _watchPath);
        Assert.Equal("Before", detail.Info?.Title);
        Assert.True(detail.Stale);
    }

    [Fact]
    public async Task DetailFacts_WaitsForItsPublication_AndMarksABoundedTimeout()
    {
        WriteJob(TaskStates.Ready, "card-a", "Before");
        var clock = new FakeTimeProvider();
        var cache = new TaskIndexCache(_scanner, NullLogger<TaskIndexCache>.Instance,
            _config, timeProvider: clock);
        _scanner.SetIndexCache(cache);
        cache.GetSnapshot();
        var old = cache.GetDetailFacts("card-a", _watchPath).Info!;
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var publishing = Task.Run(() => cache.PublishCoreFromFolder(old.FolderPath, () =>
        {
            entered.TrySetResult(true);
            release.Task.GetAwaiter().GetResult();
            return new(old with { Title = "After" });
        }));
        await entered.Task;
        var timedRead = cache.GetDetailFactsAsync("card-a", _watchPath, CancellationToken.None).AsTask();
        clock.Advance(TimeSpan.FromMilliseconds(25));
        var timed = await timedRead;
        Assert.Equal("Before", timed.Info?.Title);
        Assert.True(timed.Stale);
        release.TrySetResult(true);
        await publishing;
        var after = await cache.GetDetailFactsAsync("card-a", _watchPath, CancellationToken.None);
        Assert.Equal("After", after.Info?.Title);
        Assert.False(after.Stale);
    }

    [Fact]
    public async Task DetailFacts_DuringDiskMoveKeepsPublishedCardUntilMoveCompletes()
    {
        WriteJob(TaskStates.Ready, "card-a", "Before");
        var clock = new FakeTimeProvider();
        var cache = new TaskIndexCache(_scanner, NullLogger<TaskIndexCache>.Instance,
            _config, timeProvider: clock);
        _scanner.SetIndexCache(cache);
        cache.GetSnapshot();
        var old = cache.GetDetailFacts("card-a", _watchPath).Info!;
        var target = Path.Combine(_watchPath, TaskStates.Progress, "card-a");
        var endMove = cache.BeginCoreMove(old);
        try
        {
            Directory.Move(old.FolderPath, target);
            var during = cache.GetDetailFactsAsync("card-a", _watchPath,
                CancellationToken.None).AsTask();
            clock.Advance(TimeSpan.FromMilliseconds(25));
            var facts = await during;
            Assert.Equal("Before", facts.Info?.Title);
            Assert.True(facts.Stale);
            Assert.False(facts.Warming);

            cache.MoveCoreFromFolder(old.FolderPath, target,
                () => new(old with { FolderPath = target, State = TaskStates.Progress }));
        }
        finally { endMove(); }
        var after = cache.GetDetailFacts("card-a", _watchPath);
        Assert.Equal(target, after.Info?.FolderPath);
    }

    [Fact]
    public void DependencyProjection_UsesCoreTargetWhenBoardGraphHasNotRescanned()
    {
        WriteJob(TaskStates.Completed, "dep", "Dependency");
        WriteJob(TaskStates.Ready, "consumer", "Consumer");
        _cache.GetSnapshot();
        var target = _cache.GetDetailFacts("dep", _watchPath).Info! with
        {
            Key = "LIB-1", Released = false,
        };
        var consumer = _cache.GetDetailFacts("consumer", _watchPath).Info! with
        {
            Key = "APP-1",
            References = new TaskReferences
            {
                DependsOn = [new TaskDependencyReference("LIB-1", releaseGate: true)],
            },
        };
        _cache.PublishCore(target);
        _cache.PublishCore(consumer);
        var boardGraph = _cache.GetReferenceIndex();
        Assert.Null(boardGraph.Resolve("LIB-1"));
        var before = TaskEndpointHelpers.BuildDependencyGraphLookups([consumer], _scanner);
        Assert.True(before.WaitsOn[consumer.TaskKey].Blocked);

        _cache.PublishCore(target with { Released = true });
        var after = TaskEndpointHelpers.BuildDependencyGraphLookups([consumer], _scanner);
        Assert.False(after.WaitsOn[consumer.TaskKey].Blocked);
        Assert.True(Assert.Single(after.WaitsOn[consumer.TaskKey].Items).TargetReleased);
        Assert.Same(boardGraph, _cache.GetReferenceIndex());
    }

    [Fact]
    public async Task OrderedFolderReads_KeepTheLaterPublication()
    {
        WriteJob(TaskStates.Ready, "card-a", "Before");
        _cache.GetSnapshot();
        var old = _cache.GetDetailFacts("card-a", _watchPath).Info!;
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var watcher = Task.Run(() => _cache.PublishCoreFromFolder(old.FolderPath, () =>
        {
            entered.TrySetResult(true);
            release.Task.GetAwaiter().GetResult();
            return new(old);
        }));
        await entered.Task;
        var writer = Task.Run(() => _cache.PublishCoreFromFolder(old.FolderPath,
            () => new(old with { Title = "After" })));
        release.TrySetResult(true);
        await Task.WhenAll(watcher, writer);
        Assert.Equal("After", _cache.GetDetailFacts("card-a", _watchPath).Info?.Title);
    }

    [Fact]
    public async Task WatcherLegacyRepair_AllowsOverlappingModelEditAndAnotherProjectPublication()
    {
        var timeout = TimeSpan.FromSeconds(10);
        var otherPath = Path.Combine(_watchPath, "other-project");
        _config["WatchPaths:1:Name"] = "other-project";
        _config["WatchPaths:1:Path"] = otherPath;
        _config["TaskRepository"] = _watchPath;
        var taskPath = SeedCard(_watchPath, "card-a");
        var otherTaskPath = SeedCard(otherPath, "card-b");
        var logger = new PausedLegacyReadLogger();
        var scanner = new TaskScannerService(_config, logger,
            new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, _config));
        var cache = new TaskIndexCache(scanner, NullLogger<TaskIndexCache>.Instance, _config);
        scanner.SetIndexCache(cache);
        Assert.Equal(2, cache.GetSnapshot().Count);
        var initialRevision = cache.GetCoreRevision(_watchPath, "card-a");
        var writer = new PausedRoutingWriter(taskPath);
        var mutations = new TaskMutationService(scanner,
            new ClientIdentityStore(_config, NullLogger<ClientIdentityStore>.Instance),
            new ProjectRegistry(_config, NullLogger<ProjectRegistry>.Instance),
            new TaskChangeNotifier(NullLogger<TaskChangeNotifier>.Instance),
            NullLogger<TaskMutationService>.Instance, fileWriter: writer);

        var routing = Task.Run(() => mutations.SetJobModel("card-a", ModelIds.Gpt6Sol, _watchPath));
        try
        {
            // The model edit has prepared a replacement and holds the folder
            // lock. An external edit makes the card legacy before it commits.
            await writer.Entered.Task.WaitAsync(timeout);
            File.WriteAllText(taskPath,
                """{"id":"old-id","state":"2-ready","cliType":"codex","title":"Legacy"}""");
            cache.NotifyCoreFileChanged(taskPath);
            await logger.Observed.Task.WaitAsync(timeout);
            logger.Release.TrySetResult();

            Assert.True(TaskJsonFile.UpdateField(Path.GetDirectoryName(otherTaskPath)!,
                "title", "Published independently", NullLogger.Instance));
            var unrelated = Task.Run(() => scanner.PublishCoreFromFolder(
                Path.GetDirectoryName(otherTaskPath)!, otherPath, "other-project", TaskStates.Ready));
            await unrelated.WaitAsync(timeout);
            Assert.Equal("Published independently", cache.GetCore("card-b", otherPath).Record?.Title);
            writer.Release.TrySetResult(true);
        }
        finally
        {
            // Abort before publication on failure, so the original lock cycle
            // can unwind and the regression fails with a bounded timeout.
            logger.Release.TrySetResult();
            writer.Release.TrySetResult(false);
            await routing.WaitAsync(timeout);
        }

        Assert.True(await routing);
        Assert.True(SpinWait.SpinUntil(
            () => cache.GetCoreRevision(_watchPath, "card-a") == initialRevision + 2, timeout));
        using var persisted = JsonDocument.Parse(File.ReadAllText(taskPath));
        Assert.Equal("card-a", persisted.RootElement.GetProperty("id").GetString());
        Assert.Equal("routing-owner", persisted.RootElement.GetProperty("ownerClientId").GetString());
        Assert.Equal(ModelIds.Gpt6Sol, persisted.RootElement.GetProperty("model").GetString());
        var committed = Assert.IsType<TaskInfo>(cache.GetDetailFacts("card-a", _watchPath).Info);
        Assert.Equal("routing-owner", committed.OwnerClientId);
        Assert.Equal(ModelIds.Gpt6Sol, committed.Model);
        Assert.Equal(ModelIds.Gpt6Sol, cache.GetCore("card-a", _watchPath).Record?.Model);
        Assert.Equal(TaskCoreSourceStamp.Read(taskPath),
            new TaskCoreSourceStamp(committed.TaskJsonLength, committed.TaskJsonWriteTicks));

        static string SeedCard(string watchPath, string id)
        {
            var folder = Path.Combine(watchPath, TaskStates.Ready, id);
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, "task.json");
            File.WriteAllText(path, $$"""
                {"id":"{{id}}","state":"2-ready","cliType":"codex","ownerClientId":"routing-owner","title":"Before"}
                """);
            return path;
        }
    }

    [Fact]
    public void PublishCoreFromFolder_CommitsLegacyRepairsBeforePublishingTheSourceStamp()
    {
        WriteJob(TaskStates.Ready, "card-a", "Before");
        _cache.GetSnapshot();
        var folder = Path.Combine(_watchPath, TaskStates.Ready, "card-a");
        var path = Path.Combine(folder, "task.json");
        File.WriteAllText(path, """{"id":"old-id","title":"Legacy","state":"2-ready"}""");

        _scanner.PublishCoreFromFolder(folder, _watchPath, "cache-test", TaskStates.Ready);

        using var persisted = JsonDocument.Parse(File.ReadAllText(path));
        Assert.Equal("card-a", persisted.RootElement.GetProperty("id").GetString());
        Assert.Equal(DefaultClientIdentity.Id, persisted.RootElement.GetProperty("ownerClientId").GetString());
        var committed = Assert.IsType<TaskInfo>(_cache.GetDetailFacts("card-a", _watchPath).Info);
        Assert.Equal(DefaultClientIdentity.Id, committed.OwnerClientId);
        Assert.Equal(TaskCoreSourceStamp.Read(path),
            new TaskCoreSourceStamp(committed.TaskJsonLength, committed.TaskJsonWriteTicks));
    }

    private sealed class PausedLegacyReadLogger : ILogger<TaskScannerService>
    {
        public TaskCompletionSource Observed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel == LogLevel.Warning;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning
                && formatter(state, exception).Contains("has divergent id", StringComparison.Ordinal)
                && Observed.TrySetResult())
                Release.Task.WaitAsync(TimeSpan.FromSeconds(30)).GetAwaiter().GetResult();
        }
    }

    private sealed class PausedRoutingWriter(string taskPath) : IAtomicJsonFileWriter
    {
        private readonly AtomicJsonFileWriter _writer = new();
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Write(string path, string content) => _writer.Write(path, content);

        public void ReplaceExisting(string path, string content)
        {
            if (path == taskPath)
            {
                Entered.TrySetResult();
                if (!Release.Task.WaitAsync(TimeSpan.FromSeconds(30)).GetAwaiter().GetResult())
                    throw new IOException("Aborted the paused model write");
            }
            _writer.ReplaceExisting(path, content);
        }
    }

    public TaskIndexCacheTests()
    {
        _watchPath = Path.Combine(Path.GetTempPath(), "atp-cache-" + Guid.NewGuid().ToString("N"));
        foreach (var state in TaskStates.All)
            Directory.CreateDirectory(Path.Combine(_watchPath, state));

        // The shared fixture deliberately puts the safety TTL out of reach.
        // Most tests here assert the opposite of what the TTL does - that a
        // read returns the previously published snapshot until something
        // invalidates it - so a TTL that can expire mid-test turns a correct
        // "cache returned the stale view, by design" into a failure whenever
        // the run is slow enough for the rescan to land first. The one test
        // that is about the TTL builds its own tight-TTL cache below.
        _config = BuildConfig(safetyTtlSeconds: 3600);

        var summary = new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, _config);
        _scanner = new TaskScannerService(_config, NullLogger<TaskScannerService>.Instance, summary);
        _cache = new TaskIndexCache(_scanner, NullLogger<TaskIndexCache>.Instance, _config);
        _scanner.SetIndexCache(_cache);
    }

    private IConfiguration BuildConfig(int safetyTtlSeconds) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["WatchPaths:0:Name"] = "cache-test",
                ["WatchPaths:0:Path"] = _watchPath,
                ["TaskIndexCache:SafetyTtlSeconds"] = safetyTtlSeconds.ToString(),
            })
            .Build();

    [Fact]
    public void IncrementalRefresh_ReappliesInPlaceLifecycleChecks()
    {
        WriteJob(TaskStates.AutoReview, "lifecycle-card", "Review");
        SettleWriteTime(TaskStates.AutoReview, "lifecycle-card");
        var folder = Path.Combine(_watchPath, TaskStates.AutoReview, "lifecycle-card");
        var startedAt = new DateTime(2025, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        Assert.True(PostProcessingLifecycleStore.BeginPostProcessing(folder, startedAt,
            "first-check", "Started", NullLogger.Instance, replaceChecks: false));
        var cache = NewIncrementalCache();
        Assert.Contains(Assert.Single(cache.GetSnapshot()).PostProcessingChecks,
            check => check.Name == "first-check");
        var folderWrite = Directory.GetLastWriteTimeUtc(folder);

        Assert.True(PostProcessingLifecycleStore.BeginPostProcessing(folder, startedAt.AddMinutes(1),
            "second-check", "Started", NullLogger.Instance, replaceChecks: false));
        Directory.SetLastWriteTimeUtc(folder, folderWrite);
        cache.ForceRefresh();

        Assert.Contains(Assert.Single(cache.GetSnapshot()).PostProcessingChecks,
            check => check.Name == "second-check");
        Assert.Contains(_scanner.FindJob("lifecycle-card", _watchPath)!.PostProcessingChecks,
            check => check.Name == "second-check");
        Assert.Contains(cache.GetDetailFacts("lifecycle-card", _watchPath).Info!.PostProcessingChecks,
            check => check.Name == "second-check");
    }

    [Fact]
    public void IncrementalRefresh_ReappliesOverwrittenPendingIntent()
    {
        WriteJob(TaskStates.Ready, "intent-card", "Intent");
        SettleWriteTime(TaskStates.Ready, "intent-card");
        var folder = Path.Combine(_watchPath, TaskStates.Ready, "intent-card");
        var path = Path.Combine(folder, "pending-intent.json");
        File.WriteAllText(path, JsonSerializer.Serialize(new PendingIntent { Prompt = "first" }));
        var cache = NewIncrementalCache();
        Assert.Equal("first", Assert.Single(cache.GetSnapshot()).PendingIntent?.Prompt);
        var folderWrite = Directory.GetLastWriteTimeUtc(folder);

        File.WriteAllText(path, JsonSerializer.Serialize(new PendingIntent { Prompt = "second" }));
        Directory.SetLastWriteTimeUtc(folder, folderWrite);
        cache.ForceRefresh();

        Assert.Equal("second", Assert.Single(cache.GetSnapshot()).PendingIntent?.Prompt);
        Assert.Equal("second", _scanner.FindJob("intent-card", _watchPath)?.PendingIntent?.Prompt);
        Assert.Equal("second", cache.GetDetailFacts("intent-card", _watchPath).Info?.PendingIntent?.Prompt);
    }

    [Fact]
    public void IncrementalRefresh_ReappliesSteerMarker()
    {
        WriteJob(TaskStates.Progress, "steer-card", "Steer");
        SettleWriteTime(TaskStates.Progress, "steer-card");
        var folder = Path.Combine(_watchPath, TaskStates.Progress, "steer-card");
        var first = new DateTime(2025, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var second = first.AddHours(1);
        SteerPendingMarker.Write(folder, new SteerPendingRecord { WaitStartedAt = first });
        var cache = NewIncrementalCache();
        Assert.Equal(first, Assert.Single(cache.GetSnapshot()).SteerPendingSince);
        var folderWrite = Directory.GetLastWriteTimeUtc(folder);

        SteerPendingMarker.Write(folder, new SteerPendingRecord { WaitStartedAt = second });
        Directory.SetLastWriteTimeUtc(folder, folderWrite);
        cache.ForceRefresh();

        Assert.Equal(second, Assert.Single(cache.GetSnapshot()).SteerPendingSince);
        Assert.Equal(second, _scanner.FindJob("steer-card", _watchPath)?.SteerPendingSince);
        Assert.Equal(second, cache.GetDetailFacts("steer-card", _watchPath).Info?.SteerPendingSince);
    }

    [Fact]
    public void IncrementalRefresh_DoesNotReplaceDirectCorePublicationWithOldFolderFact()
    {
        WriteJob(TaskStates.Ready, "core-card", "Before");
        SettleWriteTime(TaskStates.Ready, "core-card");
        var folder = Path.Combine(_watchPath, TaskStates.Ready, "core-card");
        var taskJson = Path.Combine(folder, "task.json");
        var cache = NewIncrementalCache();
        Assert.Equal("Before", Assert.Single(cache.GetSnapshot()).Title);
        var taskWrite = File.GetLastWriteTimeUtc(taskJson);
        var folderWrite = Directory.GetLastWriteTimeUtc(folder);

        WriteJob(TaskStates.Ready, "core-card", "After!");
        File.SetLastWriteTimeUtc(taskJson, taskWrite);
        Directory.SetLastWriteTimeUtc(folder, folderWrite);
        _scanner.PublishCoreFromKnownFolder(folder);
        Assert.Equal("After!", cache.GetDetailFacts("core-card", _watchPath).Info?.Title);

        cache.ForceRefresh();
        Assert.Equal("After!", cache.GetDetailFacts("core-card", _watchPath).Info?.Title);
        Assert.Equal("After!", _scanner.FindJob("core-card", _watchPath)?.Title);
    }

    private TaskIndexCache NewIncrementalCache()
    {
        var cache = new TaskIndexCache(_scanner, NullLogger<TaskIndexCache>.Instance, _config);
        _scanner.SetIndexCache(cache);
        return cache;
    }

    [Fact]
    public void Reconciliation_SeesArchiveWriteBetweenColdReadAndStampCapture()
    {
        WriteJob(TaskStates.Ready, "card", "First");
        using var cache = new TaskIndexCache(_scanner, NullLogger<TaskIndexCache>.Instance, _config, () =>
        {
            var scanned = _scanner.ScanAllJobsRaw();
            // The folder stays in place. The archive write lands before the index records its stamp.
            var path = Path.Combine(_watchPath, TaskStates.Ready, "card", "task.json");
            var json = File.ReadAllText(path);
            File.WriteAllText(path, json.Replace(TaskStates.Ready, TaskStates.Archive));
            SettleWriteTime(TaskStates.Ready, "card");
            return scanned;
        }, incremental: true);

        Assert.Equal(TaskStates.Ready, Assert.Single(cache.GetSnapshot()).State);
        cache.ForceRefresh();
        var (live, archive) = cache.GetSnapshotPartitions();
        Assert.Empty(live);
        Assert.Equal("card", Assert.Single(archive).Id);
        Assert.Equal(TaskStates.Archive, cache.GetDetailFacts("card", _watchPath).Info?.State);
    }

    [Fact]
    public void UnreadableTaskJson_IsolatedUntilTheFileIsRepaired()
    {
        WriteJob(TaskStates.Ready, "healthy", "Healthy");
        WriteJob(TaskStates.Ready, "broken", "Original");
        Assert.Equal(2, _cache.GetSnapshot().Count);
        var path = Path.Combine(_watchPath, TaskStates.Ready, "broken", "task.json");
        foreach (var content in new string?[] { "", "{", null })
        {
            if (content is null) File.Delete(path);
            else File.WriteAllText(path, content);
            _cache.Invalidate(changedPath: path);
            Assert.Equal("healthy", Assert.Single(_cache.GetSnapshot()).Id);
            Assert.Null(_cache.GetDetailFacts("broken", _watchPath).Info);

            WriteJob(TaskStates.Ready, "broken", "Recovered");
            _cache.Invalidate(changedPath: path);
            Assert.Equal("Recovered", Assert.Single(_cache.GetSnapshot(), task => task.Id == "broken").Title);
        }
    }

    [Fact]
    public void FirstRead_LoadsFromDisk()
    {
        WriteJob("2-ready", "job-1", "First");
        var jobs = _scanner.ScanAllJobs();
        Assert.Single(jobs);
        Assert.Equal("job-1", jobs[0].Id);
        Assert.Equal(1, _cache.Misses);
        Assert.Equal(0, _cache.Hits);
    }

    [Fact]
    public void SecondRead_HitsCache_WithoutDiskAccess()
    {
        WriteJob("2-ready", "job-1", "First");
        _ = _scanner.ScanAllJobs(); // miss → loads
        _ = _scanner.ScanAllJobs(); // hit
        _ = _scanner.ScanAllJobs(); // hit
        Assert.Equal(1, _cache.Misses);
        Assert.Equal(2, _cache.Hits);
    }

    [Fact]
    public void Invalidate_CausesNextReadToSeeFreshDiskState()
    {
        WriteJob("2-ready", "job-1", "First");
        var firstScan = _scanner.ScanAllJobs();
        Assert.Single(firstScan);

        // Add a job directly on disk - cache doesn't know yet.
        WriteJob("2-ready", "job-2", "Second");
        var stillCached = _scanner.ScanAllJobs();
        Assert.Single(stillCached); // cache returned the stale view, by design

        // Mutation service would call this after a write.
        _cache.Invalidate();

        var fresh = _scanner.ScanAllJobs();
        Assert.Equal(2, fresh.Count);
        Assert.Contains(fresh, j => j.Id == "job-1");
        Assert.Contains(fresh, j => j.Id == "job-2");
        Assert.Equal(1, _cache.MutationInvalidations);
    }

    /// <summary>
    /// The safety rescan is the only behaviour in this class that needs a TTL
    /// that expires during a test, so it gets its own scanner and cache over
    /// the same folder, driven by a fake clock rather than a sleep.
    /// </summary>
    [Fact]
    public async Task Reconciliation_PicksUpExternalChanges_EvenWithoutInvalidation()
    {
        var config = BuildConfig(safetyTtlSeconds: 1);
        (config as IConfigurationRoot)!["TaskIndexCache:ReconciliationSeconds"] = "1";
        var time = new FakeTimeProvider();
        var summary = new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config);
        var scanner = new TaskScannerService(config, NullLogger<TaskScannerService>.Instance, summary);
        var cache = new TaskIndexCache(scanner, NullLogger<TaskIndexCache>.Instance, config, time);
        scanner.SetIndexCache(cache);

        WriteJob("2-ready", "job-1", "First");
        var firstScan = scanner.ScanAllJobs();
        Assert.Single(firstScan);

        WriteJob("2-ready", "job-2", "Second");
        // No invalidation (simulating a missed FileSystemWatcher event).
        Assert.Single(scanner.ScanAllJobs());
        // The periodic reconciliation runs off the reader's path.
        time.Advance(TimeSpan.FromMilliseconds(1200));
        if (cache.RefreshInFlight is { } refresh) await refresh;
        var fresh = scanner.ScanAllJobs();
        Assert.Equal(2, fresh.Count);
        Assert.Equal(1, cache.FullRawScans);
    }

    [Fact]
    public void ScanAllJobsRaw_AlwaysHitsDisk_BypassingCache()
    {
        WriteJob("2-ready", "job-1", "First");
        _ = _scanner.ScanAllJobs(); // primes cache

        // Add directly on disk.
        WriteJob("2-ready", "job-2", "Second");

        // Raw read sees the new job even though cache is stale.
        var raw = _scanner.ScanAllJobsRaw();
        Assert.Equal(2, raw.Count);

        // Cached read still returns the stale view (Invalidate wasn't called).
        var cached = _scanner.ScanAllJobs();
        Assert.Single(cached);
    }

    [Fact]
    public void CachedSnapshot_ExcludesArchive_ButArchiveFindUsesCachedPartition()
    {
        WriteJob(TaskStates.Ready, "job-1", "First");
        WriteJob(TaskStates.Archive, "archived-1", "Archived");

        var raw = _scanner.ScanAllJobsRaw();
        Assert.Equal(2, raw.Count);
        Assert.Contains(raw, j => j.State == TaskStates.Archive);

        var cached = _scanner.ScanAllJobs();
        Assert.Single(cached);
        Assert.DoesNotContain(cached, j => j.State == TaskStates.Archive);

        var archived = _scanner.FindJob("archived-1", _watchPath);
        Assert.NotNull(archived);
        Assert.Equal(TaskStates.Archive, archived!.State);
        Assert.Equal("Archived", archived.Title);
        Assert.Equal(1, _cache.Misses);
        Assert.Equal(1, _cache.Hits);
    }

    [Fact]
    public void ArchiveSnapshot_HoldsOnlyArchived_BuiltByTheSameScanAsTheBoard()
    {
        // ASS-1727: the archive partition is filled by the same single disk
        // walk that fills the board snapshot. Priming one then reading the
        // other must NOT trigger a second scan (one miss, then a hit).
        WriteJob(TaskStates.Ready, "ready-1", "Ready");
        WriteJob(TaskStates.Archive, "archived-1", "Archived A");
        WriteJob(TaskStates.Archive, "archived-2", "Archived B");

        var board = _cache.GetSnapshot();
        var archive = _cache.GetArchiveSnapshot();

        Assert.Single(board);
        Assert.DoesNotContain(board, j => j.State == TaskStates.Archive);

        Assert.Equal(2, archive.Count);
        Assert.All(archive, j => Assert.Equal(TaskStates.Archive, j.State));
        Assert.Contains(archive, j => j.Id == "archived-1");
        Assert.Contains(archive, j => j.Id == "archived-2");

        // One disk walk fed both partitions: the second read was a cache hit.
        Assert.Equal(1, _cache.Misses);
        Assert.Equal(1, _cache.Hits);
    }

    [Fact]
    public void ScanArchivedJobs_ReturnsArchivedOnly_FromCache()
    {
        WriteJob(TaskStates.Ready, "ready-1", "Ready");
        WriteJob(TaskStates.Completed, "done-1", "Completed");
        WriteJob(TaskStates.Archive, "archived-1", "Archived");

        var archived = _scanner.ScanArchivedJobs();

        Assert.Single(archived);
        Assert.Equal("archived-1", archived[0].Id);
        Assert.Equal(TaskStates.Archive, archived[0].State);
    }

    [Fact]
    public void ScanArchivedJobs_ProjectsColdMarkerFromArchiveManifest()
    {
        WriteJob(TaskStates.Archive, "archived-cold", "Cold archive");
        File.WriteAllText(Path.Combine(_watchPath, TaskStates.Archive, "archived-cold", "archive-manifest.json"), "{}");

        var archived = Assert.Single(_scanner.ScanArchivedJobs());

        Assert.Equal("cold", archived.ArchiveState);
        Assert.Equal("cold", ArchivedTaskInfo.From(archived).ArchiveState);
    }

    [Fact]
    public void ScanArchivedJobs_ProjectsRestoredMarkerFromArchiveManifest()
    {
        WriteJob(TaskStates.Archive, "archived-restored", "Restored archive");
        var manifestPath = Path.Combine(_watchPath, TaskStates.Archive, "archived-restored", "archive-manifest.json");
        File.WriteAllText(manifestPath, "{}");

        Assert.Equal("cold", Assert.Single(_scanner.ScanArchivedJobs()).ArchiveState);

        File.WriteAllText(manifestPath, """{"restoredAt":"2026-09-08T12:00:00Z"}""");
        _cache.Invalidate();

        var archived = Assert.Single(_scanner.ScanArchivedJobs());

        Assert.Equal("hot-restored", archived.ArchiveState);
    }

    [Fact]
    public void ScanArchivedJobs_PicksUpNewArchivedFolder_AfterInvalidate()
    {
        WriteJob(TaskStates.Archive, "archived-1", "First");
        Assert.Single(_scanner.ScanArchivedJobs());

        WriteJob(TaskStates.Archive, "archived-2", "Second");
        // Stale by design until something invalidates the cache.
        Assert.Single(_scanner.ScanArchivedJobs());

        _cache.Invalidate();
        Assert.Equal(2, _scanner.ScanArchivedJobs().Count);
    }

    [Fact]
    public void UnchangedArchiveFolder_IsHydratedOnceAcrossSnapshotRefreshes()
    {
        WriteJob(TaskStates.Archive, "archived-1", "Archived");
        SettleWriteTime(TaskStates.Archive, "archived-1");
        var first = Assert.Single(_scanner.ScanArchivedJobs());

        _cache.Invalidate(TaskIndexCache.InvalidationSource.Mutation);
        var second = Assert.Single(_scanner.ScanArchivedJobs());

        Assert.Same(first, second);
    }

    [Fact]
    public void PublishCoreFromFolder_ReadsDiskWhenFolderFingerprintIsUnchanged()
    {
        WriteJob(TaskStates.Ready, "job-1", "Before");
        SettleWriteTime(TaskStates.Ready, "job-1");
        var folder = Path.Combine(_watchPath, TaskStates.Ready, "job-1");
        var taskJson = Path.Combine(folder, "task.json");
        var stamp = File.GetLastWriteTimeUtc(taskJson);
        Assert.Equal("Before", Assert.Single(_cache.GetSnapshot()).Title);

        WriteJob(TaskStates.Ready, "job-1", "After!");
        File.SetLastWriteTimeUtc(taskJson, stamp);

        _scanner.PublishCoreFromFolder(folder, _watchPath, "cache-test", TaskStates.Ready);

        Assert.Equal("After!", _cache.GetDetailFacts("job-1", _watchPath).Info?.Title);
    }

    [Fact]
    public void ReferenceIndex_IsReusedUntilSnapshotInvalidation()
    {
        WriteJob(TaskStates.Ready, "job-1", "First");
        var first = _scanner.GetReferenceIndex();
        var warm = _scanner.GetReferenceIndex();

        Assert.Same(first, warm);
        Assert.NotNull(first.Resolve("JOB-1"));

        WriteJob(TaskStates.Ready, "job-2", "Second");
        _cache.Invalidate(TaskIndexCache.InvalidationSource.Mutation);
        var refreshed = _scanner.GetReferenceIndex();

        Assert.NotSame(first, refreshed);
        Assert.NotNull(refreshed.Resolve("JOB-2"));
    }

    [Fact]
    public void LiveSnapshotAndReferenceIndex_AreCapturedFromOneGeneration()
    {
        WriteJob(TaskStates.Ready, "job-1", "First");

        var snapshot = _scanner.GetLiveSnapshotWithReferenceIndex();

        Assert.Single(snapshot.Live);
        Assert.Same(_scanner.GetReferenceIndex(), snapshot.References);
        Assert.NotNull(snapshot.References.Resolve("JOB-1"));
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    [Trait("Measurement", "true")]
    public void WarmArchiveInclusiveScan_Over1000Folders_FinishesUnderOneSecond()
    {
        for (var i = 0; i < 1_000; i++)
        {
            var state = i < 800 ? TaskStates.Archive : TaskStates.Ready;
            WriteJob(state, $"perf-{i:D4}", $"Performance {i:D4}");
        }

        Assert.Equal(1_000, _scanner.ScanAllJobsWithArchive().Count);
        var missesAfterWarmup = _cache.Misses;

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var warm = _scanner.ScanAllJobsWithArchive();
        stopwatch.Stop();

        Assert.Equal(1_000, warm.Count);
        Assert.Equal(missesAfterWarmup, _cache.Misses);
        Assert.True(
            stopwatch.Elapsed < TimeSpan.FromSeconds(1),
            $"Warm scan of 1000 folders took {stopwatch.Elapsed.TotalMilliseconds:0.###} ms.");
    }

    [Fact]
    public void WithoutCache_ScanAllJobs_AlwaysHitsDisk()
    {
        // Build a scanner without a cache (mimics test fixtures that don't
        // wire one). Each call must read from disk.
        var summary = new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, _config);
        var bareScanner = new TaskScannerService(_config, NullLogger<TaskScannerService>.Instance, summary);

        WriteJob("2-ready", "job-1", "First");
        Assert.Single(bareScanner.ScanAllJobs());

        WriteJob("2-ready", "job-2", "Second");
        // No cache → next call sees the new job immediately.
        Assert.Equal(2, bareScanner.ScanAllJobs().Count);
    }

    [Fact]
    public async Task ConcurrentReaders_ReturnStaleSnapshot_WhileOneRefreshIsInFlight()
    {
        var refreshEntered = new ManualResetEventSlim(false);
        var releaseRefresh = new ManualResetEventSlim(false);
        var scans = 0;
        var cache = new TaskIndexCache(
            _scanner,
            NullLogger<TaskIndexCache>.Instance,
            _config,
            () =>
            {
                var scan = Interlocked.Increment(ref scans);
                if (scan == 2)
                {
                    refreshEntered.Set();
                    Assert.True(releaseRefresh.Wait(TimeSpan.FromSeconds(5)));
                }
                return [new TaskInfo { Id = $"job-{scan}", State = TaskStates.Ready }];
            });

        Assert.Equal("job-1", Assert.Single(cache.GetSnapshot()).Id);
        cache.Invalidate(TaskIndexCache.InvalidationSource.External);

        var refresher = Task.Run(() => cache.GetSnapshot());
        Assert.True(refreshEntered.Wait(TimeSpan.FromSeconds(5)));

        var readers = Enumerable.Range(0, 24)
            .Select(_ => Task.Run(() => cache.GetSnapshot()))
            .ToArray();
        var allReaders = Task.WhenAll(readers);

        Assert.Same(allReaders, await Task.WhenAny(allReaders, Task.Delay(TimeSpan.FromSeconds(2))));
        Assert.All(await allReaders, snapshot => Assert.Equal("job-1", Assert.Single(snapshot).Id));
        Assert.Equal(2, Volatile.Read(ref scans));

        releaseRefresh.Set();
        Assert.Equal("job-2", Assert.Single(await refresher).Id);
    }

    [Fact]
    public async Task InvalidationsDuringRefresh_AreCoalescedIntoOneFollowupRefresh()
    {
        var secondScanEntered = new ManualResetEventSlim(false);
        var releaseSecondScan = new ManualResetEventSlim(false);
        var thirdScanEntered = new ManualResetEventSlim(false);
        var releaseThirdScan = new ManualResetEventSlim(false);
        var scans = 0;
        var cache = new TaskIndexCache(
            _scanner,
            NullLogger<TaskIndexCache>.Instance,
            _config,
            () =>
            {
                var scan = Interlocked.Increment(ref scans);
                if (scan == 2)
                {
                    secondScanEntered.Set();
                    Assert.True(releaseSecondScan.Wait(TimeSpan.FromSeconds(5)));
                }
                if (scan == 3)
                {
                    thirdScanEntered.Set();
                    Assert.True(releaseThirdScan.Wait(TimeSpan.FromSeconds(5)));
                }
                return [new TaskInfo { Id = $"job-{scan}", State = TaskStates.Ready }];
            });

        _ = cache.GetSnapshot();
        cache.Invalidate(TaskIndexCache.InvalidationSource.External);
        var secondRefresh = Task.Run(() => cache.GetSnapshot());
        Assert.True(secondScanEntered.Wait(TimeSpan.FromSeconds(5)));

        for (var i = 0; i < 50; i++)
            cache.Invalidate(TaskIndexCache.InvalidationSource.External);

        releaseSecondScan.Set();
        Assert.Equal("job-2", Assert.Single(await secondRefresh).Id);

        var thirdRefresh = Task.Run(() => cache.GetSnapshot());
        Assert.True(thirdScanEntered.Wait(TimeSpan.FromSeconds(5)));
        var staleReaders = Enumerable.Range(0, 24)
            .Select(_ => Task.Run(() => cache.GetSnapshot()))
            .ToArray();
        await Task.WhenAll(staleReaders);

        Assert.Equal(3, Volatile.Read(ref scans));
        Assert.All(staleReaders, reader => Assert.Equal("job-2", Assert.Single(reader.Result).Id));

        releaseThirdScan.Set();
        Assert.Equal("job-3", Assert.Single(await thirdRefresh).Id);
        Assert.Equal(3, Volatile.Read(ref scans));
    }

    [Fact]
    public async Task MutationDuringInFlightRefresh_WaitsAndDrivesOneFreshFollowup()
    {
        var secondScanEntered = new ManualResetEventSlim(false);
        var releaseSecondScan = new ManualResetEventSlim(false);
        var scans = 0;
        var cache = new TaskIndexCache(
            _scanner,
            NullLogger<TaskIndexCache>.Instance,
            _config,
            () =>
            {
                var scan = Interlocked.Increment(ref scans);
                if (scan == 2)
                {
                    secondScanEntered.Set();
                    Assert.True(releaseSecondScan.Wait(TimeSpan.FromSeconds(5)));
                }
                return [new TaskInfo { Id = $"job-{scan}", State = TaskStates.Ready }];
            });

        Assert.Equal("job-1", Assert.Single(cache.GetSnapshot()).Id);
        cache.Invalidate(TaskIndexCache.InvalidationSource.External);
        var externalRefresh = Task.Run(() => cache.GetSnapshot());
        Assert.True(secondScanEntered.Wait(TimeSpan.FromSeconds(5)));

        cache.Invalidate(TaskIndexCache.InvalidationSource.Mutation);
        var postMutationReader = Task.Run(() => cache.GetSnapshot());
        Assert.NotSame(postMutationReader, await Task.WhenAny(
            postMutationReader, Task.Delay(TimeSpan.FromMilliseconds(150))));

        releaseSecondScan.Set();
        _ = await externalRefresh;
        Assert.Equal("job-3", Assert.Single(await postMutationReader).Id);
        Assert.Equal(3, Volatile.Read(ref scans));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LaterMutation_DoesNotMoveGoalpostForAlreadyWaitingReader(bool mutateBeforeRegistration)
    {
        var gate = new GatedScan(Timeout.InfiniteTimeSpan);
        var cache = NewCache(gate);
        var initial = await BoardRead(cache, null).WaitAsync(PublicationTimeout);
        Assert.Equal("job-1", Assert.Single(initial.Live).Id);

        gate.Hold();
        Task<IReadOnlyList<TaskInfo>>? reader = null;
        try
        {
            cache.Invalidate(TaskIndexCache.InvalidationSource.Mutation);
            Assert.Same(initial, await Task.Run(() => BoardRead(cache, null)).WaitAsync(PublicationTimeout));
            Assert.True(gate.Entered.Wait(PublicationTimeout), "The first mutation scan did not enter.");

            if (mutateBeforeRegistration) cache.Invalidate(TaskIndexCache.InvalidationSource.Mutation);
            reader = Task.Run<IReadOnlyList<TaskInfo>>(() => cache.GetSnapshot());
            // This cache has one blocking reader. Its counter advances after it
            // captures its target and joins the in-flight refresh.
            Assert.True(SpinWait.SpinUntil(() => cache.BlockingRefreshWaits == 1, PublicationTimeout),
                "The snapshot reader did not register for the held refresh.");
            if (!mutateBeforeRegistration) cache.Invalidate(TaskIndexCache.InvalidationSource.Mutation);

            Assert.Same(initial, await Task.Run(() => BoardRead(cache, null)).WaitAsync(PublicationTimeout));
        }
        finally
        {
            gate.Release.Set();
            if (reader is not null) await reader.WaitAsync(PublicationTimeout);
        }

        var expectedScan = mutateBeforeRegistration ? 3 : 2;
        Assert.Equal($"job-{expectedScan}", Assert.Single(await reader).Id);
        Assert.Equal(expectedScan, gate.Scans);

        var final = await cache.WaitForCurrentMutationPublicationAsync(CancellationToken.None)
            .WaitAsync(PublicationTimeout);
        Assert.Equal(initial.Generation + 2, final.Generation);
        Assert.Equal("job-3", Assert.Single(final.Live).Id);
        Assert.Same(final, await BoardRead(cache, null).WaitAsync(PublicationTimeout));
        Assert.Equal(3, gate.Scans);
    }

    [Fact]
    public async Task SnapshotPartitions_AlwaysComeFromOnePublishedGeneration()
    {
        var secondScanEntered = new ManualResetEventSlim(false);
        var releaseSecondScan = new ManualResetEventSlim(false);
        var scans = 0;
        var cache = new TaskIndexCache(
            _scanner,
            NullLogger<TaskIndexCache>.Instance,
            _config,
            () =>
            {
                var scan = Interlocked.Increment(ref scans);
                if (scan == 2)
                {
                    secondScanEntered.Set();
                    Assert.True(releaseSecondScan.Wait(TimeSpan.FromSeconds(5)));
                }
                return
                [
                    new TaskInfo { Id = $"live-{scan}", State = TaskStates.Ready },
                    new TaskInfo { Id = $"archive-{scan}", State = TaskStates.Archive },
                ];
            });

        var first = cache.GetSnapshotPartitions();
        Assert.Equal("live-1", Assert.Single(first.Live).Id);
        Assert.Equal("archive-1", Assert.Single(first.Archive).Id);

        cache.Invalidate(TaskIndexCache.InvalidationSource.External);
        var refresher = Task.Run(() => cache.GetSnapshot());
        Assert.True(secondScanEntered.Wait(TimeSpan.FromSeconds(5)));

        var stale = cache.GetSnapshotPartitions();
        Assert.Equal("live-1", Assert.Single(stale.Live).Id);
        Assert.Equal("archive-1", Assert.Single(stale.Archive).Id);

        releaseSecondScan.Set();
        _ = await refresher;
        var fresh = cache.GetSnapshotPartitions();
        Assert.Equal("live-2", Assert.Single(fresh.Live).Id);
        Assert.Equal("archive-2", Assert.Single(fresh.Archive).Id);
        Assert.Equal(2, Volatile.Read(ref scans));
    }

    [Fact]
    // Races a mutation into the refresh's generation-capture window; the window
    // timing flakes under gate load (night-flake tail) while passing at idle.
    [Trait("Category", "MachineBound")]
    public async Task MutationBeforeGenerationCapture_IsAbsorbedByCurrentRefresh()
    {
        var secondCaptureEntered = new ManualResetEventSlim(false);
        var releaseSecondCapture = new ManualResetEventSlim(false);
        var refreshes = 0;
        var scans = 0;
        var cache = new TaskIndexCache(
            _scanner,
            NullLogger<TaskIndexCache>.Instance,
            _config,
            () =>
            {
                var scan = Interlocked.Increment(ref scans);
                return [new TaskInfo { Id = $"job-{scan}", State = TaskStates.Ready }];
            },
            beforeRefreshGenerationCapture: () =>
            {
                if (Interlocked.Increment(ref refreshes) != 2) return;
                secondCaptureEntered.Set();
                Assert.True(releaseSecondCapture.Wait(TimeSpan.FromSeconds(5)));
            });

        Assert.Equal("job-1", Assert.Single(cache.GetSnapshot()).Id);
        cache.Invalidate(TaskIndexCache.InvalidationSource.External);
        var refresher = Task.Run(() => cache.GetSnapshot());
        Assert.True(secondCaptureEntered.Wait(TimeSpan.FromSeconds(5)));

        cache.Invalidate(TaskIndexCache.InvalidationSource.Mutation);
        releaseSecondCapture.Set();

        Assert.Equal("job-2", Assert.Single(await refresher).Id);
        Assert.Equal("job-2", Assert.Single(cache.GetSnapshot()).Id);
        Assert.Equal(2, Volatile.Read(ref scans));
        Assert.Equal(2, cache.Misses);
    }


    // ---------------------------------------------------------------------
    // AGT-3088: board reads take a published generation, pin it, and never
    // refresh on the request path.
    // ---------------------------------------------------------------------

    private static readonly AsyncLocal<string?> RequestFlow = new();

    /// <summary>
    /// A scan delegate whose disk walk can be held open. It reads its result
    /// before blocking, which is what a real walk racing a write does, and it
    /// records whether it ran on a board request's flow.
    /// </summary>
    private sealed class GatedScan(TimeSpan? holdTimeout = null)
    {
        private int _scans;
        public int Scans => Volatile.Read(ref _scans);
        public ManualResetEventSlim Entered { get; } = new(false);
        public ManualResetEventSlim Release { get; } = new(true);
        public ConcurrentQueue<string?> Flows { get; } = new();
        public Func<int, List<TaskInfo>> Produce { get; set; } =
            scan => [new TaskInfo { Id = $"job-{scan}", State = TaskStates.Ready }];
        public Exception? FailNext;

        public List<TaskInfo> Scan()
        {
            var scan = Interlocked.Increment(ref _scans);
            Flows.Enqueue(RequestFlow.Value);
            var result = Produce(scan);
            Entered.Set();
            Assert.True(Release.Wait(holdTimeout ?? TimeSpan.FromSeconds(10)));
            if (Interlocked.Exchange(ref FailNext, null) is { } failure) throw failure;
            return result;
        }

        public void Hold()
        {
            Entered.Reset();
            Release.Reset();
        }
    }

    private TaskIndexCache NewCache(GatedScan gate, TimeProvider? time = null, int safetyTtlSeconds = 3600)
        => new(
            _scanner,
            NullLogger<TaskIndexCache>.Instance,
            BuildConfig(safetyTtlSeconds),
            gate.Scan,
            timeProvider: time);

    private static async Task WaitForRefreshAsync(TaskIndexCache cache)
    {
        if (cache.RefreshInFlight is not { } refresh) return;
        try { await refresh.WaitAsync(TimeSpan.FromSeconds(10)); }
        catch (IOException) { /* a deliberately failed refresh */ }
    }

    private static Task<TaskIndexPublication> BoardRead(TaskIndexCache cache, string? client)
        => cache.AcquireBoardReadAsync(client, CancellationToken.None).AsTask();

    private static async Task AssertStillWaiting(Task task)
        => Assert.NotSame(task, await Task.WhenAny(task, Task.Delay(TimeSpan.FromMilliseconds(150))));

    [Fact]
    public async Task BoardRead_OnADirtyCache_ServesThePublishedSnapshot_AndRefreshesOffTheRequestFlow()
    {
        var gate = new GatedScan();
        var cache = NewCache(gate);
        RequestFlow.Value = "board-request";
        try
        {
            var cold = await BoardRead(cache, "client-x");
            Assert.Equal("job-1", Assert.Single(cold.Live).Id);

            gate.Hold();
            cache.Invalidate(TaskIndexCache.InvalidationSource.External);
            var stale = await BoardRead(cache, "client-x").WaitAsync(TimeSpan.FromSeconds(2));

            Assert.Same(cold, stale);
            Assert.True(gate.Entered.Wait(TimeSpan.FromSeconds(5)), "a dirty read must start a background refresh");
            gate.Release.Set();
            await WaitForRefreshAsync(cache);

            Assert.Equal("job-2", Assert.Single((await BoardRead(cache, "client-x")).Live).Id);
            Assert.Equal(2, gate.Scans);
            // Neither the cold start nor the dirty refresh ran on the request flow.
            Assert.All(gate.Flows, flow => Assert.Null(flow));
        }
        finally
        {
            RequestFlow.Value = null;
            gate.Release.Set();
        }
    }

    [Fact]
    public async Task TenConcurrentBoardReads_DuringASlowRefresh_AllReturnAtOnce()
    {
        var gate = new GatedScan(Timeout.InfiniteTimeSpan);
        var cache = NewCache(gate);
        var published = await BoardRead(cache, "client-x");

        gate.Hold();
        // A runner write: in-process, no client.
        cache.Invalidate(TaskIndexCache.InvalidationSource.Mutation);
        var triggeringRead = Task.Run(() => BoardRead(cache, "client-x"));
        try
        {
            Assert.True(gate.Entered.Wait(TimeSpan.FromSeconds(30)), "The refresh did not enter the scan.");
            var reads = Enumerable.Range(0, 10).Select(_ => Task.Run(() => BoardRead(cache, "client-x")));
            // The timeout only breaks a deadlock if a reader waits for the held scan.
            var snapshots = await Task.WhenAll(reads.Append(triggeringRead)).WaitAsync(TimeSpan.FromSeconds(30));
            Assert.All(snapshots, snapshot => Assert.Same(published, snapshot));
        }
        finally
        {
            gate.Release.Set();
            await WaitForRefreshAsync(cache);
        }
        Assert.Equal(2, gate.Scans);
    }

    [Fact]
    public async Task IdentifiedBoardRead_ServesThePublishedSnapshot_DuringItsOwnMutation()
    {
        var gate = new GatedScan();
        var cache = NewCache(gate);
        var published = await BoardRead(cache, "client-x");

        gate.Hold();
        cache.Invalidate(TaskIndexCache.InvalidationSource.Mutation, clientId: "client-x");
        try
        {
            var other = BoardRead(cache, "client-y");
            Assert.Same(other, await Task.WhenAny(other, Task.Delay(TimeSpan.FromSeconds(2))));
            Assert.Same(published, await other);

            var writer = BoardRead(cache, "client-x");
            Assert.Same(writer, await Task.WhenAny(writer, Task.Delay(TimeSpan.FromSeconds(2))));
            Assert.Same(published, await writer);
            gate.Release.Set();
            await WaitForRefreshAsync(cache);
            Assert.Equal("job-2", Assert.Single((await BoardRead(cache, "client-x")).Live).Id);
        }
        finally
        {
            gate.Release.Set();
        }
    }

    [Fact]
    public async Task AnonymousBoardRead_ServesThePublishedSnapshot_DuringMutation()
    {
        var gate = new GatedScan();
        var cache = NewCache(gate);
        var published = await BoardRead(cache, null);

        gate.Hold();
        cache.Invalidate(TaskIndexCache.InvalidationSource.Mutation);
        var anonymous = BoardRead(cache, null);
        try
        {
            Assert.Same(anonymous, await Task.WhenAny(anonymous, Task.Delay(TimeSpan.FromSeconds(2))));
            Assert.Same(published, await anonymous);
        }
        finally
        {
            gate.Release.Set();
        }
        await WaitForRefreshAsync(cache);
        Assert.Equal("job-2", Assert.Single((await BoardRead(cache, null)).Live).Id);
    }

    [Fact]
    public async Task ColdStart_Waits_ForTheFirstPublish()
    {
        var gate = new GatedScan();
        gate.Hold();
        var cache = NewCache(gate);

        var first = BoardRead(cache, "client-x");
        try
        {
            await AssertStillWaiting(first);
        }
        finally
        {
            gate.Release.Set();
        }
        Assert.Equal("job-1", Assert.Single((await first.WaitAsync(TimeSpan.FromSeconds(5))).Live).Id);
    }

    [Fact]
    public async Task WaitingBoardRead_HonoursTheRequestAbort()
    {
        var gate = new GatedScan();
        gate.Hold();
        var cache = NewCache(gate);
        using var aborted = new CancellationTokenSource();

        var read = cache.AcquireBoardReadAsync("client-x", aborted.Token).AsTask();
        aborted.Cancel();
        try
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read);
        }
        finally
        {
            gate.Release.Set();
        }
    }

    // Git facts S5: a cold board read that can answer from the persisted board
    // does not wait for the first publication.

    [Fact]
    public async Task TryAcquireBoardRead_OnAColdCache_StartsTheFirstPublicationInTheBackground_WithoutWaiting()
    {
        var gate = new GatedScan();
        gate.Hold();
        var cache = NewCache(gate);
        RequestFlow.Value = "board-request";
        try
        {
            Assert.Null(cache.TryAcquireBoardRead());
            Assert.True(gate.Entered.Wait(TimeSpan.FromSeconds(5)), "a cold read must start the first publication");
            Assert.Null(cache.TryAcquireBoardRead());
            gate.Release.Set();
            await WaitForRefreshAsync(cache);

            Assert.Equal("job-1", Assert.Single(cache.TryAcquireBoardRead()!.Live).Id);
            Assert.Equal(1, gate.Scans);
            Assert.All(gate.Flows, flow => Assert.Null(flow));
        }
        finally
        {
            RequestFlow.Value = null;
            gate.Release.Set();
        }
    }

    [Fact]
    public async Task TryGetPublished_NeverStartsAScan()
    {
        var gate = new GatedScan();
        var cache = NewCache(gate);

        Assert.Null(cache.TryGetPublished());
        Assert.Null(cache.RefreshInFlight);
        Assert.Equal(0, gate.Scans);

        var published = await BoardRead(cache, null);
        cache.Invalidate(TaskIndexCache.InvalidationSource.Mutation);

        Assert.Same(published, cache.TryGetPublished());
        Assert.Null(cache.RefreshInFlight);
        Assert.Equal(1, gate.Scans);
    }

    [Fact]
    public async Task RestoredBoardRead_PushesBulkChanged_OnceTheFirstPublicationLands()
    {
        var gate = new GatedScan();
        gate.Hold();
        var cache = NewCache(gate);
        var pushes = 0;
        cache.AttachBulkChangedPublisher(() => Interlocked.Increment(ref pushes));
        try
        {
            Assert.Null(cache.TryAcquireBoardRead());
            cache.NoteRestoredBoardServed();
            await Task.Delay(TaskIndexCache.BulkChangedDebounce * 2);
            Assert.Equal(0, Volatile.Read(ref pushes));
        }
        finally
        {
            gate.Release.Set();
        }
        await WaitForRefreshAsync(cache);

        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref pushes) > 0, TimeSpan.FromSeconds(5)));
        Assert.Equal(1, Volatile.Read(ref pushes));

        // A restored read noted after the publication pushes at once.
        cache.NoteRestoredBoardServed();
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref pushes) > 1, TimeSpan.FromSeconds(5)));
        Assert.Equal(2, Volatile.Read(ref pushes));
    }

    [Fact]
    public async Task ColdPublication_WithoutARestoredRead_DoesNotPush()
    {
        var gate = new GatedScan();
        var cache = NewCache(gate);
        var pushes = 0;
        cache.AttachBulkChangedPublisher(() => Interlocked.Increment(ref pushes));

        await BoardRead(cache, null);
        await Task.Delay(TaskIndexCache.BulkChangedDebounce * 3);

        Assert.Equal(0, Volatile.Read(ref pushes));
    }

    [Fact]
    public async Task FailedBackgroundRefresh_KeepsTheSnapshot_AndTheNextReadRetries()
    {
        var gate = new GatedScan();
        var cache = NewCache(gate);
        var published = await BoardRead(cache, "client-x");

        gate.FailNext = new IOException("workspace walk failed");
        cache.Invalidate(TaskIndexCache.InvalidationSource.External);
        Assert.Same(published, await BoardRead(cache, "client-x"));
        await WaitForRefreshAsync(cache);
        Assert.Equal(2, gate.Scans);

        // The failure left the cache dirty: the next read serves the last
        // snapshot again and starts the retry.
        Assert.Same(published, await BoardRead(cache, "client-x"));
        await WaitForRefreshAsync(cache);
        Assert.Equal(3, gate.Scans);
        Assert.Equal("job-3", Assert.Single((await BoardRead(cache, "client-x")).Live).Id);
    }

    [Fact]
    [Trait("Category", "Guard")]
    public async Task OptimisticReorder_BoardServesPinnedOrderUntilBackgroundPublish()
    {
        var (writersRead, published) = await ReadDuringPausedReorderAsync();
        Assert.Equal(["a", "b"], OrderedIds(writersRead));
        Assert.Equal(["b", "a"], OrderedIds(published));
    }

    private async Task<(TaskIndexPublication WritersRead, TaskIndexPublication Published)> ReadDuringPausedReorderAsync()
    {
        string[] disk = ["a", "b"];
        var gate = new GatedScan(Timeout.InfiniteTimeSpan)
        {
            Produce = _ =>
            {
                var order = Volatile.Read(ref disk);
                return order.Select((id, index) => new TaskInfo { Id = id, State = TaskStates.Ready, Order = index + 1 })
                    .ToList();
            },
        };
        var cache = NewCache(gate);
        var initial = await BoardRead(cache, "client-x").WaitAsync(PublicationTimeout);
        Assert.Equal(["a", "b"], OrderedIds(initial));

        gate.Hold();
        TaskIndexPublication writersRead;
        Task<TaskIndexPublication> publication;
        try
        {
            cache.Invalidate(TaskIndexCache.InvalidationSource.External);
            Assert.Same(initial, await Task.Run(() => BoardRead(cache, "client-y")).WaitAsync(PublicationTimeout));
            Assert.True(gate.Entered.Wait(PublicationTimeout), "The watcher scan did not capture the old order.");
            Volatile.Write(ref disk, ["b", "a"]);
            cache.Invalidate(TaskIndexCache.InvalidationSource.Mutation, clientId: "client-x");

            writersRead = await Task.Run(() => BoardRead(cache, "client-x")).WaitAsync(PublicationTimeout);
            Assert.Same(initial, writersRead);
            publication = cache.WaitForCurrentMutationPublicationAsync(CancellationToken.None);
            Assert.False(publication.IsCompleted);
        }
        finally
        {
            gate.Release.Set();
        }

        var published = await publication.WaitAsync(PublicationTimeout);
        Assert.Equal(initial.Generation + 2, published.Generation);
        Assert.Equal(3, gate.Scans);
        Assert.Same(published, await BoardRead(cache, "client-x").WaitAsync(PublicationTimeout));
        return (writersRead, published);
    }

    private static string[] OrderedIds(TaskIndexPublication publication)
        => publication.Live.OrderBy(task => task.Order).Select(task => task.Id).ToArray();

    [Fact]
    public async Task AWriteBurst_CoalescesBoardRefreshes_AndDoesNotBlockReaders()
    {
        var gate = new GatedScan();
        var cache = NewCache(gate);
        var published = await BoardRead(cache, "client-0");

        gate.Hold();
        for (var i = 0; i <= 1024; i++)
            cache.Invalidate(TaskIndexCache.InvalidationSource.Mutation, clientId: $"client-{i}");

        // Every invalidation in this burst enters one coalescing window.
        var evicted = BoardRead(cache, "client-0");
        try
        {
            Assert.Same(evicted, await Task.WhenAny(evicted, Task.Delay(TimeSpan.FromSeconds(2))));
            Assert.Same(published, await evicted);
        }
        finally
        {
            gate.Release.Set();
        }
        await WaitForRefreshAsync(cache);
        Assert.Equal("job-2", Assert.Single((await BoardRead(cache, "client-0")).Live).Id);
        Assert.Equal(2, gate.Scans);
    }

    [Fact]
    public async Task ConcurrentMutationReaders_ShareOneCoalescedFullScan()
    {
        var gate = new GatedScan();
        var cache = NewCache(gate);
        Assert.Equal("job-1", Assert.Single(cache.GetSnapshot()).Id);

        gate.Hold();
        for (var i = 0; i < 24; i++)
            cache.Invalidate(TaskIndexCache.InvalidationSource.Mutation);
        var reads = Enumerable.Range(0, 12)
            .Select(_ => Task.Run(cache.GetSnapshot)).ToArray();
        try
        {
            Assert.True(gate.Entered.Wait(TimeSpan.FromSeconds(5)), "Coalesced scan did not start.");
            Assert.Equal(2, gate.Scans);
        }
        finally
        {
            gate.Release.Set();
        }
        var snapshots = await Task.WhenAll(reads).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.All(snapshots, snapshot => Assert.Equal("job-2", Assert.Single(snapshot).Id));
        Assert.Equal(2, gate.Scans);
    }

    [Fact]
    public async Task ScannerInvalidation_IsAttributedOnlyToTheWriteRequestsOwnClient()
    {
        var gate = new GatedScan();
        var cache = NewCache(gate);
        _scanner.SetIndexCache(cache);
        _ = await BoardRead(cache, "client-x");

        gate.Hold();
        using (AmbientClient.Enter("client-x"))
            _scanner.InvalidateCache();
        try
        {
            var other = BoardRead(cache, "client-y");
            Assert.Same(other, await Task.WhenAny(other, Task.Delay(TimeSpan.FromSeconds(2))));
            var own = BoardRead(cache, "client-x");
            Assert.Same(own, await Task.WhenAny(own, Task.Delay(TimeSpan.FromSeconds(2))));
        }
        finally
        {
            gate.Release.Set();
        }
        await WaitForRefreshAsync(cache);
        _ = await BoardRead(cache, "client-x");

        // Work started inside a write request but writing after it finished
        // is background work, not the client's own mutation.
        var requestDone = new TaskCompletionSource();
        Task background;
        using (AmbientClient.Enter("client-z"))
            background = Task.Run(async () =>
            {
                await requestDone.Task;
                _scanner.InvalidateCache();
            });
        gate.Hold();
        requestDone.SetResult();
        await background;
        try
        {
            var read = BoardRead(cache, "client-z");
            Assert.Same(read, await Task.WhenAny(read, Task.Delay(TimeSpan.FromSeconds(2))));
        }
        finally
        {
            gate.Release.Set();
        }
    }

    [Fact]
    public async Task PublicationIdentityLookup_PreservesOrderAndFreshnessAcrossMoveDeleteAndWrite()
    {
        var path = _watchPath + Path.DirectorySeparatorChar;
        var moved = new TaskInfo
        {
            Id = "duplicate", Key = "LIVE-1", TaskKey = "path-alias", State = TaskStates.Backlog,
            WatchPath = _watchPath, FolderPath = Path.Combine(_watchPath, "z"),
            References = new TaskReferences { DependsOn = ["DONE-1"] },
        };
        var fixture = moved with
        {
            Key = "FIX-1", TaskKey = "fixture-alias", FolderPath = Path.Combine(_watchPath, "a"),
            Fixture = true,
        };
        var laterLane = fixture with
        {
            Key = "READY-1", TaskKey = "ready-alias", FolderPath = Path.Combine(_watchPath, "b"),
            Fixture = false, State = TaskStates.Ready,
        };
        var duplicateInOtherProject = fixture with
        {
            WatchPath = _watchPath + "-other", FolderPath = Path.Combine(_watchPath, "other"),
        };
        var archived = laterLane with
        {
            Id = "prerequisite", Key = "DONE-1", TaskKey = "archived-alias",
            FolderPath = Path.Combine(_watchPath, "done"), State = TaskStates.Archive,
        };
        var movedToArchive = moved with
        {
            State = TaskStates.Archive, FolderPath = Path.Combine(_watchPath, "moved"),
        };
        var gate = new GatedScan
        {
            Produce = scan => scan == 1
                ? [laterLane, moved, fixture, duplicateInOtherProject, archived]
                : [laterLane, movedToArchive, duplicateInOtherProject, archived],
        };
        var cache = NewCache(gate);
        _scanner.SetIndexCache(cache);
        var original = cache.GetSnapshotPublication();
        Assert.Same(moved, _scanner.FindJobInPublication("duplicate", path));
        Assert.Same(fixture, _scanner.FindJobInPublication("fix-1", path));
        Assert.True(original.References.EvaluateWaitsOn(moved).Items.Single().Fulfilled);
        Compare(original);

        gate.Hold();
        cache.Invalidate(TaskIndexCache.InvalidationSource.External);
        var refresh = Task.Run(() => cache.GetSnapshotPublication());
        try
        {
            Assert.True(gate.Entered.Wait(TimeSpan.FromSeconds(10)));
            Assert.Same(moved, _scanner.FindJobInPublication("PATH-ALIAS", path));
            Assert.Same(fixture, _scanner.FindJobInPublication("fixture-alias", path));
        }
        finally
        {
            gate.Release.Set();
        }

        var current = await refresh;
        Assert.NotSame(original, current);
        Compare(current);
        Assert.Same(movedToArchive, _scanner.FindJobInPublication("PATH-ALIAS", path));
        Assert.Null(_scanner.FindJobInPublication("fixture-alias", path));
        Assert.Same(laterLane, _scanner.FindJobInPublication("duplicate", path));

        var edited = laterLane with { Title = "Written before the lookup" };
        cache.PublishRoutingMutation(edited);
        Assert.Same(edited, _scanner.FindJobInPublication("ready-alias", path));
        Compare(cache.GetSnapshotPublication());

        using (_scanner.PinBoardRead(original))
        {
            Assert.Same(moved, _scanner.FindJobInPublication("PATH-ALIAS", path));
            Assert.Same(fixture, _scanner.FindJobInPublication("fixture-alias", path));
            Compare(original);
        }

        void Compare(TaskIndexPublication publication)
        {
            foreach (var identity in new[] { "duplicate", "PATH-ALIAS", "LIVE-1", "fixture-alias",
                         "DONE-1", "archived-alias", "missing" })
            {
                foreach (var watchPath in new[] { null, path, duplicateInOtherProject.WatchPath })
                {
                    Assert.Equal(TaskScannerService.FindMatches(publication.Live, identity, watchPath),
                        TaskScannerService.FindMatches(publication.IdentityCandidates(identity, archived: false),
                            identity, watchPath));
                    Assert.Equal(TaskScannerService.FindMatches(publication.Archive, identity, watchPath),
                        TaskScannerService.FindMatches(publication.IdentityCandidates(identity, archived: true),
                            identity, watchPath));
                    Assert.Same(_scanner.FindJob(identity, watchPath),
                        _scanner.FindJobInPublication(identity, watchPath));
                }
            }
        }
    }

    [Fact]
    public async Task Pin_ServesEveryNestedIndexReadFromOneGeneration_WithoutEnteringTheRefreshPath()
    {
        var gate = new GatedScan
        {
            Produce = scan =>
            [
                new TaskInfo { Id = $"job-{scan}", Key = $"JOB-{scan}", State = TaskStates.Ready },
                new TaskInfo { Id = $"fixture-{scan}", Key = $"FIX-{scan}", State = TaskStates.Ready, Fixture = true },
                new TaskInfo { Id = $"done-{scan}", Key = $"DONE-{scan}", State = TaskStates.Archive },
            ],
        };
        var cache = NewCache(gate);
        _scanner.SetIndexCache(cache);
        var pinned = await BoardRead(cache, "client-x");

        // A publish lands after the read took its generation.
        cache.ForceRefresh();
        Assert.Equal(pinned.Generation + 1, cache.Generation);
        // And the index is dirty again, with the next walk held open.
        gate.Hold();
        cache.Invalidate(TaskIndexCache.InvalidationSource.Mutation);

        using (_scanner.PinBoardRead(pinned))
        {
            var hits = cache.Hits;
            var misses = cache.Misses;
            Assert.Equal(pinned.Generation, _scanner.SnapshotGeneration);
            Assert.Equal(["job-1", "fixture-1"], _scanner.ScanAllJobs().Select(task => task.Id));
            Assert.Equal(["job-1", "done-1"], _scanner.ScanAllAutomationJobsWithArchive().Select(task => task.Id));
            Assert.Same(pinned.References, _scanner.GetReferenceIndex());
            Assert.Equal(pinned.Generation, await Task.Run(() => _scanner.SnapshotGeneration));

            // Dependency targets use the latest core graph even while the
            // task list and runner status remain pinned to the board snapshot.
            var lookups = TaskEndpointHelpers.BuildDependencyGraphLookups(
                [new TaskInfo { Id = "waiter", TaskKey = "waiter-key", Key = "W-1", State = TaskStates.Ready,
                    References = new TaskReferences { DependsOn = ["DONE-2"] } }],
                _scanner);
            Assert.True(lookups.WaitsOn["waiter-key"].Items.Single().Fulfilled);

            Assert.Equal(hits, cache.Hits);
            Assert.Equal(misses, cache.Misses);
        }

        gate.Release.Set();
        Assert.NotEqual(pinned.Generation, _scanner.SnapshotGeneration);
        Assert.Contains(_scanner.ScanAllJobs(), task => task.Id == "job-3");
    }

    [Fact]
    public async Task Publish_AfterAnInvalidationAStaleReadSaw_PushesOnce_AndATtlOnlyPublishNeverPushes()
    {
        var time = new FakeTimeProvider();
        var gate = new GatedScan();
        var cache = NewCache(gate, time, safetyTtlSeconds: 30);
        var notifier = new TaskChangeNotifier(NullLogger<TaskChangeNotifier>.Instance);
        var pushes = 0;
        notifier.JobsBulkChanged += () => Interlocked.Increment(ref pushes);
        cache.AttachBulkChangedPublisher(notifier.PublishBulkChanged);

        _ = await BoardRead(cache, "client-x");
        time.Advance(TaskIndexCache.BulkChangedDebounce);
        Assert.Equal(0, pushes);

        // Two invalidations, one stale read: one background publish, one push.
        cache.Invalidate(TaskIndexCache.InvalidationSource.External);
        cache.Invalidate(TaskIndexCache.InvalidationSource.Mutation);
        _ = await BoardRead(cache, "client-x");
        await WaitForRefreshAsync(cache);
        Assert.Equal(0, pushes);
        time.Advance(TaskIndexCache.BulkChangedDebounce);
        Assert.Equal(1, pushes);

        // A clean read publishes nothing and pushes nothing.
        _ = await BoardRead(cache, "client-x");
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(2, gate.Scans);
        Assert.Equal(1, pushes);

        // The safety TTL rescans in the background, but does not push.
        time.Advance(TimeSpan.FromSeconds(31));
        _ = await BoardRead(cache, "client-x");
        await WaitForRefreshAsync(cache);
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(3, gate.Scans);
        Assert.Equal(1, pushes);

        // A writer's board read is stale too. The background publish announces
        // the new generation after its coalesced refresh completes.
        cache.Invalidate(TaskIndexCache.InvalidationSource.Mutation, clientId: "client-x");
        _ = await BoardRead(cache, "client-x");
        await WaitForRefreshAsync(cache);
        time.Advance(TaskIndexCache.BulkChangedDebounce);
        Assert.Equal(2, pushes);
    }

    /// <summary>
    /// Moves a folder's <c>task.json</c> write time clear of the filesystem's
    /// timestamp granule, which is what the scanner requires before it will
    /// memoize the folder at all.
    ///
    /// <para>A write that recent cannot be told apart from the next write of
    /// equal length - both land on the same coarse stamp - so the scanner
    /// deliberately re-parses such a folder instead of trusting the fingerprint
    /// (<c>TaskFolderMemoPolicy</c>, AGT-2867). Back-dating the stamp is the
    /// deterministic form of letting that granule pass, with no sleep and no
    /// dependency on how fast the host runs.</para>
    /// </summary>
    private void SettleWriteTime(string state, string slug)
    {
        var taskJson = Path.Combine(_watchPath, state, slug, "task.json");
        File.SetLastWriteTimeUtc(taskJson, File.GetLastWriteTimeUtc(taskJson).AddMinutes(-5));
    }

    private void WriteJob(string state, string slug, string title)
    {
        var dir = Path.Combine(_watchPath, state, slug);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "task.json"),
            JsonSerializer.Serialize(new
            {
                id = slug,
                key = slug.ToUpperInvariant(),
                title,
                state,
                order = 1,
                agent = "claude",
                ownerClientId = DefaultClientIdentity.Id,
            }));
    }

    public void Dispose()
    {
        try { Directory.Delete(_watchPath, recursive: true); } catch { }
    }
}
