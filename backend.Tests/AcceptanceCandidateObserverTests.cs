using System.Collections.Concurrent;
using System.Text.Json;
using AgentStudio.Operator;
using AgentStudio.TestSupport;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-5613: which candidates one wake-up of the acceptance observer evaluates. The cards have no
/// delivery and Git is scripted, so no test here starts a process.
/// </summary>
public sealed class AcceptanceCandidateObserverTests : IDisposable
{
    private const string Project = "Fixture";
    private const string Slug = "first-delivery";
    private const string TaskKey = "AGT-9001";
    private const string SecondSlug = "second-delivery";
    private const string SecondKey = "AGT-9002";
    private const string ThirdSlug = "third-delivery";
    private const string ThirdKey = "AGT-9003";
    private static readonly string[] AllCandidates = [Slug, SecondSlug, ThirdSlug];
    private static readonly TimeSpan AsyncTestDeadline = TimeSpan.FromSeconds(120);
    private static readonly DateTimeOffset Start = new(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "acceptance-observer-" + Guid.NewGuid().ToString("N"));
    private readonly string _watchPath;

    public AcceptanceCandidateObserverTests()
    {
        _watchPath = Path.Combine(_root, "project-store");
        foreach (var state in TaskStates.All) Directory.CreateDirectory(Path.Combine(_watchPath, state));
        var refs = Path.Combine(_root, "repo", ".git", "refs", "heads");
        Directory.CreateDirectory(refs);
        File.WriteAllText(Path.Combine(_root, "repo", ".git", "HEAD"), "ref: refs/heads/develop\n");
        File.WriteAllText(Path.Combine(refs, "develop"), new string('a', 40) + "\n");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best-effort */ }
    }

    [Fact]
    public async Task Change_of_one_card_evaluates_only_that_card()
    {
        await using var scope = await StartCandidateScope();

        await scope.UntilIdleAfter(() =>
            Assert.True(scope.Mutations.SetJobTitle(SecondSlug, "A new title", _watchPath)));

        Assert.Equal([SecondSlug], scope.TakeEvaluated().Keys);
    }

    [Fact]
    public async Task Leaving_the_lane_closes_its_observation_in_the_same_pass()
    {
        await using var scope = await StartCandidateScope();
        Assert.Equal(3, scope.Log.ReadOpenAcceptanceCandidates().Count);

        // A move event carries the identity its caller used, here the card key.
        await scope.UntilIdleAfter(async () => Assert.Equal(MoveJobStatus.Success,
            (await scope.Transitions.MoveAsync(SecondKey, TaskStates.Backlog, _watchPath,
                cause: TimelineActors.Human("operator"))).Status));

        Assert.Equal([TaskKey, ThirdKey], OpenKeys());
        Assert.DoesNotContain(scope.TakeEvaluated().Keys, id => id != SecondSlug);

        var third = scope.Scanner.FindJob(ThirdSlug, _watchPath)!;
        Directory.Delete(third.FolderPath, recursive: true);
        await scope.UntilIdleAfter(() =>
            scope.Notifier.PublishDeleted(third.ProjectName, third.Id, third.WatchPath));

        Assert.Equal([TaskKey], OpenKeys());
        Assert.Empty(scope.TakeEvaluated());

        string[] OpenKeys() => [.. scope.Log.ReadOpenAcceptanceCandidates().Keys.Select(key => key.Task).Order()];
    }

    [Fact]
    public async Task Repository_indexed_burst_runs_one_immediate_and_one_later_pass()
    {
        await using var scope = await StartCandidateScope();
        using var indexed = new SemaphoreSlim(0);
        scope.Index.RepositoryIndexed += (_, _) => indexed.Release();

        // The first index run of a started indexer raises the first event.
        await scope.UntilIdleAfter(async () =>
        {
            await scope.Index.StartAsync(CancellationToken.None);
            Assert.True(await indexed.WaitAsync(AsyncTestDeadline));
        });
        var immediate = scope.TakeEvaluated();
        Assert.Equal(AllCandidates.Order(), immediate.Keys);

        for (var run = 2; run <= 5; run++)
            await scope.UntilIdleAfter(async () =>
            {
                scope.Index.RequestRefresh(Project, "fixture");
                Assert.True(await indexed.WaitAsync(AsyncTestDeadline));
            });
        Assert.Empty(scope.TakeEvaluated());

        // A card event inside the interval does not wait and does not release the project pass.
        await scope.UntilIdleAfter(() =>
            Assert.True(scope.Mutations.SetJobTitle(ThirdSlug, "A new title", _watchPath)));
        Assert.Equal([ThirdSlug], scope.TakeEvaluated().Keys);

        await scope.UntilIdleAfter(() => scope.Clock.Advance(AcceptanceCandidateObserver.ProjectPassInterval));
        Assert.Equal(immediate, scope.TakeEvaluated());

        // Nothing is left over: the next wake-up of one card evaluates one card.
        scope.Clock.Advance(AcceptanceCandidateObserver.ProjectPassInterval);
        await scope.UntilIdleAfter(() =>
            Assert.True(scope.Mutations.SetJobTitle(ThirdSlug, "Another title", _watchPath)));
        Assert.Equal([ThirdSlug], scope.TakeEvaluated().Keys);
    }

    [Fact]
    public async Task Minute_pass_evaluates_every_candidate_without_a_change()
    {
        await using var scope = await StartCandidateScope();

        await scope.UntilIdleAfter(() => scope.Clock.Advance(TimeSpan.FromMinutes(1)));

        Assert.Equal(AllCandidates.Order(), scope.TakeEvaluated().Keys);
    }

    /// <summary>Starts the observer over three Human Review cards and returns after its startup pass.</summary>
    private async Task<CandidateScope> StartCandidateScope()
    {
        foreach (var (slug, key) in new[] { (Slug, TaskKey), (SecondSlug, SecondKey), (ThirdSlug, ThirdKey) })
            WriteCandidate(slug, key);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["WatchPaths:0:Name"] = Project,
            ["WatchPaths:0:Path"] = _watchPath,
            ["WatchPaths:0:RootPath"] = Path.Combine(_root, "repo"),
            ["WatchPaths:0:RepositoryPath"] = Path.Combine(_root, "repo"),
            ["TaskRepository"] = _root,
        }).Build();
        var evaluated = new ConcurrentQueue<string>();
        var scanner = new RecordingScanner(config,
            new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config), evaluated);
        var projects = new ProjectRegistry(config, NullLogger<ProjectRegistry>.Instance);
        projects.EnsureProjectForStorage(_watchPath, Project, DefaultWorkspace.Id);
        var notifier = new TaskChangeNotifier(NullLogger<TaskChangeNotifier>.Instance);
        var mutations = new TaskMutationService(scanner,
            new ClientIdentityStore(config, NullLogger<ClientIdentityStore>.Instance), projects, notifier,
            NullLogger<TaskMutationService>.Instance);
        var git = new GitService(new ScriptedGitCommandTransport(passThrough: false),
            NullLogger<GitService>.Instance, scanner, config);
        var transitions = new TaskTransitionService(scanner,
            new TaskStateMachine(scanner, NullLogger<TaskStateMachine>.Instance), mutations, git,
            new ProjectSettingsService(NullLogger<ProjectSettingsService>.Instance, config),
            NullLogger<TaskTransitionService>.Instance);

        // The observer has its own clock: a timer on it means that the observer waits.
        var recordClock = new FakeTimeProvider(Start);
        var clock = new IdleClock(Start);
        var log = new OperatorDecisionLog(Path.Combine(_root, "events"), OperatorDecisionLog.MinimumRetention, recordClock);
        var watcher = new TaskWatcherService(scanner, NullLogger<TaskWatcherService>.Instance, config);
        var index = new GitStateIndexService(scanner, watcher, new TaskListGitProjectionCache(),
            _ => Task.FromResult(TaskListGitProjection.Empty), _ => { }, NullLogger.Instance,
            new GitStateIndexOptions(MaxConcurrentRepos: 1, Debounce: TimeSpan.FromMilliseconds(20),
                SweepInterval: TimeSpan.FromMinutes(5), SlowRunWarnMs: TimeSpan.FromSeconds(5)), recordClock);
        var observer = new AcceptanceCandidateObserver(scanner,
            new AcceptanceReadinessService(transitions, NullLogger<AcceptanceReadinessService>.Instance, time: recordClock),
            transitions, notifier, watcher, index, new PostMergeRunStore(Path.Combine(_root, "post-merge")), projects, log,
            clock, NullLogger<AcceptanceCandidateObserver>.Instance);
        var scope = new CandidateScope(scanner, mutations, transitions, notifier, log, index, observer, clock, evaluated);
        await scope.UntilIdleAfter(() => observer.StartAsync(CancellationToken.None));
        Assert.Equal(AllCandidates.Order(), scope.TakeEvaluated().Keys);
        return scope;
    }

    private void WriteCandidate(string slug, string key)
    {
        var folder = Path.Combine(_watchPath, TaskStates.HumanReview, slug);
        Directory.CreateDirectory(folder);
        BriefVersionStore.Record(folder, "Fixture brief");
        File.WriteAllText(Path.Combine(folder, "task.json"), JsonSerializer.Serialize(new
        {
            id = slug, key, title = slug, state = TaskStates.HumanReview, order = 1,
            agent = "codex", cliType = "codex", mode = TaskModes.Coding, projectName = Project,
        }));
    }

    private sealed record CandidateScope(TaskScannerService Scanner, TaskMutationService Mutations,
        TaskTransitionService Transitions, TaskChangeNotifier Notifier, OperatorDecisionLog Log, GitStateIndexService Index,
        AcceptanceCandidateObserver Observer, IdleClock Clock, ConcurrentQueue<string> Evaluated) : IAsyncDisposable
    {
        public Task UntilIdleAfter(Action act) => UntilIdleAfter(() => { act(); return Task.CompletedTask; });

        /// <summary>
        /// Runs <paramref name="act"/> and returns when a pass that started after it is finished. A pass that
        /// already runs can miss the effect and ends the first wait, so the second wait covers the pass after it.
        /// The event for a card that does not exist wakes the observer and evaluates nothing.
        /// </summary>
        public async Task UntilIdleAfter(Func<Task> act)
        {
            await act();
            for (var pass = 0; pass < 2; pass++)
            {
                var idle = Clock.NextIdle();
                Notifier.PublishUpdated(Project, "no-such-card", "");
                await idle.WaitAsync(AsyncTestDeadline);
            }
        }

        /// <summary>The fresh reads per card since the last call. Only a candidate evaluation makes them here.</summary>
        public SortedDictionary<string, int> TakeEvaluated()
        {
            var counts = new SortedDictionary<string, int>(StringComparer.Ordinal);
            while (Evaluated.TryDequeue(out var id)) counts[id] = counts.GetValueOrDefault(id) + 1;
            return counts;
        }

        public async ValueTask DisposeAsync()
        {
            await Observer.StopAsync(CancellationToken.None);
            await Index.StopAsync(CancellationToken.None);
            Observer.Dispose();
            Index.Dispose();
        }
    }

    /// <summary>The observer creates one timer per loop, after its pass, so a new timer means it is idle.</summary>
    private sealed class IdleClock(DateTimeOffset start) : FakeTimeProvider(start)
    {
        private TaskCompletionSource _idle = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task NextIdle()
        {
            var next = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Volatile.Write(ref _idle, next);
            return next.Task;
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            Volatile.Read(ref _idle).TrySetResult();
            return timer;
        }
    }

    private sealed class RecordingScanner(IConfiguration configuration, SummaryGenerationService summary,
        ConcurrentQueue<string> evaluated)
        : TaskScannerService(configuration, NullLogger<TaskScannerService>.Instance, summary)
    {
        public override TaskInfo? ScanJobFolder(string jobDir, WatchPathEntry entry, string state, bool bypassMemo = false)
        {
            if (bypassMemo) evaluated.Enqueue(Path.GetFileName(jobDir));
            return base.ScanJobFolder(jobDir, entry, state, bypassMemo);
        }
    }
}
