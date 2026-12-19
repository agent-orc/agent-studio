using System.Diagnostics;
using System.Text;
using AgentStudio.Git;
using AgentStudio.Shared;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using Xunit.Abstractions;

namespace AgentStudio.Tests;

public sealed class GitCardDiffBacklogTests(ITestOutputHelper output) : IDisposable
{
    private const string Project = "diff-backlog";
    private readonly string _root = AgentStudio.TestSupport.TestTempRoot.Create("git-diff-backlog");
    private readonly PassClock _clock = new();

    [Fact]
    [Trait("Category", "MachineBound")]
    public void Diff_backlog_drains_across_passes_and_unchanged_history_reads_no_patches()
    {
        const int commitCount = 2_400;
        var repo = Path.Combine(_root, "repo");
        Git(_root, null, "init", "-q", "-b", "main", repo);
        // Keep the patches small while making the manifests exceed the production LRU budget.
        var directory = new string('a', 140) + "/" + new string('b', 140);
        var import = new StringBuilder();
        for (var index = 0; index < commitCount; index++)
        {
            import.Append("commit refs/heads/main\ncommitter Fixture <fixture@example.invalid> 1793100580 +0000\n")
                .Append("data 7\nfixture\n");
            for (var file = 0; file < 12; file++)
                import.Append($"M 100644 inline {directory}/file-{file}.txt\ndata 2\n{index % 2}\n");
            import.Append('\n');
        }
        Git(repo, import.ToString(), "fast-import", "--quiet");
        var shas = Git(repo, null, "rev-list", "--reverse", "HEAD")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.Equal(commitCount, shas.Length);
        var task = new TaskInfo
        {
            Id = "card",
            TaskKey = "card",
            State = TaskStates.Progress,
            WatchPath = repo,
            ProjectName = Project,
            Commits = shas.Select(sha => new TaskCommitInfo { Sha = sha }).ToList(),
        };

        var db = Path.Combine(_root, "facts.db");
        var store = new GitFactStore(db, NullLogger.Instance, _clock);
        Assert.Equal("created", store.Open());
        var log = new PassLog();
        var producer = Producer(repo, store, log);
        var total = 0L;
        var pending = true;
        for (var index = 1; index <= 8 && pending; index++)
        {
            var commands = RunPass(producer, task);
            var count = ObjectCount(db);
            pending = producer.HasPendingWork(Project);
            output.WriteLine($"pass {index}: stored={log.Stored} total={count} deferred={log.Deferred} oldestMs={log.OldestMs} {commands}");
            Assert.Equal(count - total, log.Stored);
            Assert.Equal(pending, log.Deferred > 0);
            Assert.Equal(index == 1 || !pending ? 0 : (index - 1) * 21_000L, log.OldestMs);
            total = count;
            _clock.Advance(TimeSpan.FromSeconds(21));
        }

        Assert.False(pending);
        Assert.Equal(commitCount + 1, total);
        var replay = RunPass(producer, task);
        output.WriteLine($"unchanged pass: stored={log.Stored} deferred={log.Deferred} commands=[{replay}]");
        Assert.Empty(replay);
        Assert.Equal(0, log.Stored);
        Assert.Equal(0, log.Deferred);

        var restored = Producer(repo, store, log);
        restored.Restore(Project, 1, _clock.GetUtcNow(), GitRefObjectIds.Read(repo));
        var restoredReplay = RunPass(restored, task);
        // Restore can refresh the empty merge index for main. Diff work must
        // finish from SQLite even though the restored manifest cache is empty.
        output.WriteLine($"restored pass: stored={log.Stored} deferred={log.Deferred} oldestMs={log.OldestMs} commands=[{restoredReplay}]");
        Assert.Equal(0, log.Stored);
        Assert.Equal(0, log.Deferred);
        Assert.False(restored.HasPendingWork(Project));
        Assert.Equal(total, ObjectCount(db));
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public void Pruned_commit_with_stored_facts_gets_a_terminal_diff_and_does_not_block_its_batch()
    {
        var repo = Path.Combine(_root, "repo");
        Git(_root, null, "init", "-q", "-b", "main", repo);
        Git(repo, """
            commit refs/heads/main
            committer Fixture <fixture@example.invalid> 1793100580 +0000
            data 5
            first
            M 100644 inline file.txt
            data 2
            1

            commit refs/heads/main
            committer Fixture <fixture@example.invalid> 1793100580 +0000
            data 6
            second
            M 100644 inline file.txt
            data 2
            2

            """.ReplaceLineEndings("\n") + "\n", "fast-import", "--quiet");
        var first = Git(repo, null, "rev-parse", "HEAD^").Trim();
        var pruned = Git(repo, null, "rev-parse", "HEAD").Trim();
        var facts = GitFactCommands.ReadCommits(repo, [first, pruned], out var missing);
        Assert.Empty(missing);

        var store = new GitFactStore(Path.Combine(_root, "facts.db"), NullLogger.Instance, _clock);
        Assert.Equal("created", store.Open());
        store.WriteCardFacts(new GitCardFactsWrite(Project, facts, [], new Dictionary<string, IReadOnlyList<string>>(),
            [], [], new Dictionary<string, string>(), null), 1);
        Git(repo, null, "update-ref", "refs/heads/main", first);
        Git(repo, null, "reflog", "expire", "--expire=now", "--all");
        Git(repo, null, "prune");
        Assert.Equal([first], GitFactCommands.Existing(repo, [first, pruned], out missing));
        Assert.Equal([pruned], missing);

        var log = new PassLog();
        var producer = Producer(repo, store, log);
        var task = new TaskInfo
        {
            Id = "card",
            TaskKey = "card",
            State = TaskStates.Progress,
            WatchPath = repo,
            ProjectName = Project,
            Commits = [new TaskCommitInfo { Sha = first }, new TaskCommitInfo { Sha = pruned }],
        };
        RunPass(producer, task);
        Assert.False(producer.HasPendingWork(Project));
        Assert.Equal(3, log.Stored);
        Assert.Equal(0, log.Deferred);

        var firstId = GitDiffObjectKey.Commit(Project, facts.Single(fact => fact.Sha == first)).ObjectId;
        var prunedId = GitDiffObjectKey.Commit(Project, facts.Single(fact => fact.Sha == pruned)).ObjectId;
        var manifests = store.ReadDiffObjects([firstId, prunedId]);
        Assert.Equal(GitDiffObjectManifest.Ready, manifests[firstId].State);
        Assert.Equal(GitDiffObjectManifest.Unavailable, manifests[prunedId].State);
        Assert.Equal("commit-object-missing", manifests[prunedId].Reason);
        Assert.Empty(RunPass(producer, task));
    }

    private GitCardFactProducer Producer(string repo, GitFactStore store, ILogger log)
    {
        var reader = new GitCardFactReader(store);
        var producer = new GitCardFactProducer(new GitReachabilityIndex(), reader, store,
            _ => "main", _ => repo, (_, _) => "main", null, new GitCardFactOptions(), log, _clock);
        producer.Register(Project, repo, repo, () => { });
        return producer;
    }

    private string RunPass(GitCardFactProducer producer, TaskInfo task)
    {
        using var telemetry = GitProcessTelemetry.BeginRequest("test/diff-backlog", NullLogger.Instance);
        var pass = producer.Prepare(Project, [task], TaskListGitProjection.Empty, CancellationToken.None);
        Assert.NotNull(pass);
        producer.Publish(pass, 1, _clock.GetUtcNow());
        producer.WriteWithoutGeneration(pass);
        return GitProcessTelemetry.CurrentRunEvidence().Commands;
    }

    private static long ObjectCount(string db)
    {
        using var connection = new SqliteConnection($"Data Source={db};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT count(*) FROM git_diff_objects";
        return (long)command.ExecuteScalar()!;
    }

    private static string Git(string cwd, string? input, params string[] args)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = cwd,
            RedirectStandardInput = input is not null,
            RedirectStandardOutput = true,
            UseShellExecute = false,
        };
        start.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        if (input is not null)
        {
            process.StandardInput.Write(input);
            process.StandardInput.Close();
        }
        var result = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
        return result;
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    // Advance one budget second at each check, independent of host load.
    private sealed class PassClock : TimeProvider
    {
        private long _timestamp;
        private DateTimeOffset _utcNow = DateTimeOffset.UnixEpoch;

        public void Advance(TimeSpan by) => _utcNow += by;
        public override DateTimeOffset GetUtcNow() => _utcNow;
        public override long TimestampFrequency => 1;
        public override long GetTimestamp() => _timestamp++;
    }

    private sealed class PassLog : ILogger
    {
        public int Stored { get; private set; }
        public int Deferred { get; private set; }
        public long OldestMs { get; private set; }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (state is not IReadOnlyList<KeyValuePair<string, object?>> fields
                || !fields.Any(field => field.Key == "DiffDeferred")) return;

            Stored = (int)fields.Single(field => field.Key == "Stored").Value!;
            Deferred = (int)fields.Single(field => field.Key == "DiffDeferred").Value!;
            OldestMs = (long)fields.Single(field => field.Key == "OldestDiffDeferredMs").Value!;
        }
    }
}
