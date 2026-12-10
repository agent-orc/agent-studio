using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using AgentStudio.Publishing;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-4800: the API watches only what can signal a change. A change in an
/// active card folder and a ref change are still noticed; a change in an
/// archived card or under a Git directory's <c>objects/</c> raises nothing.
/// </summary>
public sealed class FileWatchNarrowingTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "file-watch-narrowing-" + Guid.NewGuid().ToString("N"));
    private readonly List<IDisposable> _owned = [];

    public FileWatchNarrowingTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        foreach (var owned in _owned) owned.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    // ---- task folders ----------------------------------------------------------------------------

    [Fact]
    public void ActiveCardChange_IsNoticed_ArchivedCardChange_RaisesNothing()
    {
        var watchPath = Path.Combine(_root, "project");
        var active = CreateFlatCard(watchPath, "ATP-1", TaskStates.Progress);
        var archived = CreateFlatCard(watchPath, "ATP-2", TaskStates.Archive);
        var (watcher, paths, jobs) = StartTaskWatcher(watchPath);

        Assert.True(watcher.IsWatchingFolder(watchPath, active));
        Assert.False(watcher.IsWatchingFolder(watchPath, archived));

        var archivedLog = Path.Combine(archived, "logs", "cli-output.log");
        File.WriteAllText(archivedLog, "late output");
        File.WriteAllText(Path.Combine(archived, "status.md"), "late status");
        var activeLog = Path.Combine(active, "logs", "cli-output.log");
        File.WriteAllText(activeLog, "output");
        WriteTaskJson(active, "ATP-1", TaskStates.Progress, title: "Renamed");

        paths.WaitFor(path => path == activeLog);
        Assert.Equal(active, jobs.WaitFor(path => path == active));
        Assert.DoesNotContain(paths.All, path => path.StartsWith(archived, StringComparison.Ordinal));
    }

    [Fact]
    public void CardArchivedInPlace_RaisesItsLastEvent_ThenIsNoLongerWatched()
    {
        var watchPath = Path.Combine(_root, "project");
        var card = CreateFlatCard(watchPath, "ATP-3", TaskStates.Completed);
        var other = CreateFlatCard(watchPath, "ATP-4", TaskStates.Progress);
        var (watcher, paths, jobs) = StartTaskWatcher(watchPath);
        Assert.True(watcher.IsWatchingFolder(watchPath, card));

        WriteTaskJson(card, "ATP-3", TaskStates.Archive);

        Assert.Equal(card, jobs.WaitFor(path => path == card));
        WaitUntil(() => !watcher.IsWatchingFolder(watchPath, card));
        var hidden = Path.Combine(card, "logs", "cli-output.log");
        File.WriteAllText(hidden, "after archive");
        var sentinel = Path.Combine(other, "logs", "cli-output.log");
        File.WriteAllText(sentinel, "sentinel");
        paths.WaitFor(path => path == sentinel);
        Assert.DoesNotContain(paths.All, path => path == hidden);
    }

    [Fact]
    public void RestoredCard_IsWatchedAgainAfterReconciliation()
    {
        var watchPath = Path.Combine(_root, "project");
        var card = CreateFlatCard(watchPath, "ATP-5", TaskStates.Archive);
        var (watcher, paths, _) = StartTaskWatcher(watchPath);
        Assert.False(watcher.IsWatchingFolder(watchPath, card));

        WriteTaskJson(card, "ATP-5", TaskStates.Ready);
        watcher.ReconcileArchivedCards();

        Assert.True(watcher.IsWatchingFolder(watchPath, card));
        var log = Path.Combine(card, "logs", "cli-output.log");
        File.WriteAllText(log, "restored");
        paths.WaitFor(path => path == log);
    }

    [Fact]
    public void LegacyArchiveLane_IsNotWatchedBelowTheLane()
    {
        var watchPath = Path.Combine(_root, "legacy");
        var active = Directory.CreateDirectory(Path.Combine(watchPath, TaskStates.Progress, "demo", "logs")).FullName;
        var archived = Directory.CreateDirectory(Path.Combine(watchPath, TaskStates.Archive, "old", "logs")).FullName;
        var (watcher, paths, _) = StartTaskWatcher(watchPath);
        Assert.True(watcher.IsWatchingFolder(watchPath, Path.Combine(watchPath, TaskStates.Archive)));
        Assert.False(watcher.IsWatchingFolder(watchPath, Path.GetDirectoryName(archived)!));

        var hidden = Path.Combine(archived, "cli-output.log");
        File.WriteAllText(hidden, "x");
        var seen = Path.Combine(active, "cli-output.log");
        File.WriteAllText(seen, "x");

        paths.WaitFor(path => path == seen);
        Assert.DoesNotContain(paths.All, path => path == hidden);
    }

    private (TaskWatcherService Watcher, Observed<string> Paths, Observed<string> Jobs) StartTaskWatcher(string watchPath)
    {
        Directory.CreateDirectory(watchPath);
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["WatchPaths:0:Name"] = "narrowing",
                ["WatchPaths:0:Path"] = watchPath,
                ["TaskWatcher:DebounceMs"] = "50",
            })
            .Build();
        var summary = new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config);
        var scanner = new TaskScannerService(config, NullLogger<TaskScannerService>.Instance, summary);
        var watcher = new TaskWatcherService(scanner, NullLogger<TaskWatcherService>.Instance, config);
        _owned.Add(watcher);
        var paths = new Observed<string>();
        var jobs = new Observed<string>();
        watcher.OnPathChanged += paths.Add;
        watcher.OnJobChanged += jobs.Add;
        Assert.True(watcher.EnsureWatching(new WatchPathEntry { Name = "narrowing", Path = watchPath }));
        return (watcher, paths, jobs);
    }

    private static string CreateFlatCard(string watchPath, string key, string state)
    {
        var folder = Path.Combine(watchPath, TaskStorageLayout.JobsDirName, "000", key);
        Directory.CreateDirectory(Path.Combine(folder, "logs"));
        WriteTaskJson(folder, key, state);
        return folder;
    }

    private static void WriteTaskJson(string folder, string key, string state, string title = "Card")
        => File.WriteAllText(Path.Combine(folder, "task.json"),
            JsonSerializer.Serialize(new { id = key, title, state, order = 1 }));

    // ---- git directories -------------------------------------------------------------------------

    [Theory]
    [InlineData("objects", true)]
    [InlineData("objects/pack", true)]
    [InlineData("logs", true)]
    [InlineData("logs/refs/heads", true)]
    [InlineData("hooks", true)]
    [InlineData("worktrees", true)]
    [InlineData("lfs", true)]
    [InlineData("refs", false)]
    [InlineData("refs/heads", false)]
    [InlineData("refs/heads/agent-studio/results", false)]
    [InlineData("refs/tags", false)]
    [InlineData("refs/remotes", false)]
    [InlineData("refs/remotes/origin", false)]
    [InlineData("refs/remotes/origin/release", false)]
    [InlineData("refs/remotes/origin/agent-studio", false)]
    [InlineData("refs/remotes/origin/agent-studio/results", true)]
    [InlineData("refs/remotes/origin/agent-studio/salvage", true)]
    [InlineData("refs/remotes/origin/agent-studio/quarantine", true)]
    [InlineData("refs/remotes/origin/runner", true)]
    [InlineData("refs/remotes/origin/task", true)]
    [InlineData("refs/remotes/origin/delivery", true)]
    [InlineData("refs/remotes/results", true)]
    [InlineData("refs/remotes/salvage/agent-studio", true)]
    [InlineData("refs/agent-studio/integration", false)]
    [InlineData("reftable", false)]
    public void GitWatchRule_KeepsOnlyRefStorage(string relative, bool unwatched)
    {
        var git = Path.Combine(_root, ".git");
        Assert.Equal(unwatched, GitStateIndexService.IsUnwatchedGitDirectory(
            git, Path.Combine(git, relative.Replace('/', Path.DirectorySeparatorChar))));
        Assert.False(GitStateIndexService.IsUnwatchedGitDirectory(git, git));
    }

    // Runs real git processes.
    [Trait("Category", "MachineBound")]
    [Fact]
    public void GitDirectory_RefChangesAreNoticed_ObjectWritesRaiseNothing()
    {
        var repo = Path.Combine(_root, "repo");
        var remote = Path.Combine(_root, "remote.git");
        var peer = Path.Combine(_root, "peer");
        Directory.CreateDirectory(repo);
        RunGit(repo, "init", "-q", "-b", "main");
        Commit(repo, "first");
        RunGit(_root, "clone", "-q", "--bare", repo, remote);
        RunGit(repo, "remote", "add", "origin", remote);
        RunGit(repo, "fetch", "-q", "origin");
        RunGit(_root, "clone", "-q", remote, peer);
        var git = Path.Combine(repo, ".git");

        var relevant = new Observed<string>();
        var all = new Observed<string>();
        using var watcher = new SelectiveDirectoryWatcher("git-test", git,
            directory => GitStateIndexService.IsUnwatchedGitDirectory(git, directory),
            change =>
            {
                all.Add(change.FullPath);
                if (GitStateIndexService.IsIndexRelevantGitPath(change.FullPath, git, git)) relevant.Add(change.FullPath);
            });
        if (watcher.Mode == SelectiveDirectoryWatcher.InotifyMode)
        {
            Assert.False(watcher.IsWatching(Path.Combine(git, "objects")));
            Assert.False(watcher.IsWatching(Path.Combine(git, "logs")));
            Assert.True(watcher.IsWatching(Path.Combine(git, "refs", "heads")));
        }

        // A loose object write alone is not watched at all.
        File.WriteAllText(Path.Combine(repo, "loose.txt"), "loose object");
        RunGit(repo, "hash-object", "-w", "loose.txt");
        // A branch move is noticed (and is the sentinel for the object write).
        RunGit(repo, "branch", "feature");
        relevant.WaitFor(path => path == Path.Combine(git, "refs", "heads", "feature"));
        Assert.DoesNotContain(all.All, path => path.StartsWith(Path.Combine(git, "objects"), StringComparison.Ordinal));

        // A commit moves the checked-out branch.
        Commit(repo, "second");
        relevant.WaitFor(path => path == Path.Combine(git, "refs", "heads", "main"));

        // A checkout moves HEAD.
        RunGit(repo, "checkout", "-q", "feature");
        relevant.WaitFor(path => path == Path.Combine(git, "HEAD"));

        // A fetch moves a remote-tracking ref; a per-attempt result ref raises nothing.
        Commit(peer, "peer work");
        RunGit(peer, "push", "-q", "origin", "HEAD:refs/heads/develop");
        RunGit(peer, "push", "-q", "origin", "HEAD:refs/heads/agent-studio/results/run_1/ATP-1");
        RunGit(repo, "fetch", "-q", "origin");
        relevant.WaitFor(path => path == Path.Combine(git, "refs", "remotes", "origin", "develop"));
        RunGit(repo, "branch", "after-fetch");
        relevant.WaitFor(path => path == Path.Combine(git, "refs", "heads", "after-fetch"));
        Assert.DoesNotContain(all.All, path => path.Contains(
            Path.Combine("agent-studio", "results", "run_1"), StringComparison.Ordinal));
    }

    // Runs real git processes.
    [Trait("Category", "MachineBound")]
    [Fact]
    public async Task GitStateIndex_CommitInTheRepository_StillStartsAWatchRun()
    {
        var jobs = Directory.CreateDirectory(Path.Combine(_root, "jobs")).FullName;
        var repo = Directory.CreateDirectory(Path.Combine(_root, "repo")).FullName;
        RunGit(repo, "init", "-q", "-b", "main");
        Commit(repo, "first");
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["WatchPaths:0:Name"] = "proj",
                ["WatchPaths:0:Path"] = jobs,
                ["WatchPaths:0:RootPath"] = repo,
                ["WatchPaths:0:RepositoryPath"] = repo,
            })
            .Build();
        var summary = new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config);
        var scanner = new TaskScannerService(config, NullLogger<TaskScannerService>.Instance, summary);
        var taskWatcher = new TaskWatcherService(scanner, NullLogger<TaskWatcherService>.Instance, new ConfigurationBuilder().Build());
        _owned.Add(taskWatcher);
        var runs = 0;
        using var service = new GitStateIndexService(scanner, taskWatcher, new TaskListGitProjectionCache(),
            _ =>
            {
                Interlocked.Increment(ref runs);
                return Task.FromResult(TaskListGitProjection.Empty);
            },
            _ => { }, NullLogger.Instance,
            new GitStateIndexOptions(2, TimeSpan.FromMilliseconds(20), TimeSpan.FromHours(1), TimeSpan.FromSeconds(5)),
            new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero)));

        await service.StartAsync(CancellationToken.None);
        try
        {
            WaitUntil(() => Volatile.Read(ref runs) >= 1 && !service.IsRunning("proj"));
            var before = Volatile.Read(ref runs);
            Commit(repo, "second");
            WaitUntil(() => Volatile.Read(ref runs) > before);
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
        }
    }

    // ---- publish inputs --------------------------------------------------------------------------

    [Fact]
    public void PublishInputs_DependencyAndNestedCheckoutChangesAreIgnored_ProjectManifestChangeIsNoticed()
    {
        var repo = Directory.CreateDirectory(Path.Combine(_root, "publish")).FullName;
        Directory.CreateDirectory(Path.Combine(repo, "node_modules", "left-pad"));
        Directory.CreateDirectory(Path.Combine(repo, "src", "App"));
        var nested = Directory.CreateDirectory(Path.Combine(repo, ".claude", "worktrees", "agent-1", "src")).Parent!.FullName;
        File.WriteAllText(Path.Combine(nested, ".git"), "gitdir: /elsewhere/.git/worktrees/agent-1\n");
        Assert.True(PublishInputChangeTracker.IsUnwatchedDirectory(nested));
        Assert.True(PublishInputChangeTracker.IsUnwatchedDirectory(Path.Combine(repo, "node_modules")));
        Assert.False(PublishInputChangeTracker.IsUnwatchedDirectory(Path.Combine(repo, "src")));
        using var tracker = new PublishInputChangeTracker();
        var before = tracker.Capture(repo);

        File.WriteAllText(Path.Combine(repo, "node_modules", "left-pad", "package.json"), "{}");
        File.WriteAllText(Path.Combine(nested, "src", "Other.csproj"), "<Project />");
        Thread.Sleep(300);
        Assert.Equal(before.Value, tracker.Capture(repo).Value);

        File.WriteAllText(Path.Combine(repo, "src", "App", "App.csproj"), "<Project />");
        Assert.True(SpinWait.SpinUntil(() => tracker.Capture(repo).Value != before.Value, TimeSpan.FromSeconds(10)));
    }

    // ---- helpers ---------------------------------------------------------------------------------

    private static void Commit(string repo, string message)
    {
        File.WriteAllText(Path.Combine(repo, "file.txt"), message);
        RunGit(repo, "add", "file.txt");
        RunGit(repo, "-c", "user.name=Test", "-c", "user.email=test@example.invalid", "commit", "-q", "-m", message);
    }

    private static void RunGit(string root, params string[] args)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = root, RedirectStandardOutput = true,
            RedirectStandardError = true, UseShellExecute = false,
        };
        start.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"git {string.Join(' ', args)}: {error}");
    }

    private static void WaitUntil(Func<bool> condition, int seconds = 30)
    {
        if (!SpinWait.SpinUntil(condition, TimeSpan.FromSeconds(seconds)))
            throw new TimeoutException("Condition was not met in time.");
    }

    private sealed class Observed<T>
    {
        private readonly ConcurrentQueue<T> _items = new();

        public IReadOnlyCollection<T> All => _items.ToArray();

        public void Add(T item) => _items.Enqueue(item);

        public T WaitFor(Func<T, bool> match, int seconds = 15)
        {
            T? found = default;
            var seen = SpinWait.SpinUntil(() =>
            {
                foreach (var item in _items)
                {
                    if (!match(item)) continue;
                    found = item;
                    return true;
                }
                return false;
            }, TimeSpan.FromSeconds(seconds));
            if (!seen) throw new TimeoutException("Expected change not observed. Seen: " + string.Join(", ", _items));
            return found!;
        }
    }
}
