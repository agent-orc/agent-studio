using System.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

using Xunit;

namespace AgentStudio.Tests;

public sealed class WorkspaceRepositoryMaintenanceServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "workspace-maintenance-" + Guid.NewGuid().ToString("N"));

    public WorkspaceRepositoryMaintenanceServiceTests()
    {
        Directory.CreateDirectory(_root);
        RunGit("init", "-q", "-b", "main");
        RunGit("config", "user.name", "test");
        RunGit("config", "user.email", "test@example.com");
        File.WriteAllText(Path.Combine(_root, "README.md"), "seed\n");
        RunGit("add", "README.md");
        RunGit("commit", "-q", "-m", "seed");
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task RunOnce_ConfiguresRepository_UntracksRuntime_AndConsolidatesLooseObjects()
    {
        Directory.CreateDirectory(Path.Combine(_root, "logs", "bus"));
        Directory.CreateDirectory(Path.Combine(_root, ".metadata"));
        File.WriteAllText(Path.Combine(_root, "logs", "bus", "events.jsonl"), "runtime\n");
        File.WriteAllText(Path.Combine(_root, ".metadata", "attempt-authority.json"), "{}\n");
        for (var i = 0; i < 80; i++)
            File.WriteAllText(Path.Combine(_root, $"object-{i:D3}.txt"), new string((char)('a' + i % 26), 2048) + i);
        RunGit("add", ".");
        RunGit("commit", "-q", "-m", "loose objects and runtime state");

        File.AppendAllText(Path.Combine(_root, "README.md"), "drift\n");
        File.AppendAllText(Path.Combine(_root, "logs", "bus", "events.jsonl"), "more runtime\n");
        File.AppendAllText(Path.Combine(_root, ".metadata", "attempt-authority.json"), "{}\n");
        var looseBefore = LooseObjectCount();

        var configuration = Config();
        var commits = new WorkspaceArtifactCommitService(
            configuration, NullLogger<WorkspaceArtifactCommitService>.Instance);
        var service = new WorkspaceRepositoryMaintenanceService(
            configuration,
            commits,
            new ReadyLoadGate(),
            NullLogger<WorkspaceRepositoryMaintenanceService>.Instance);

        var result = await service.RunOnceAsync();

        Assert.True(result.Success, $"{result.Phase}: {result.Error}");
        Assert.Equal("5000", Git("config", "--local", "--get", "gc.auto").Trim());
        Assert.Equal("incremental", Git("config", "--local", "--get", "maintenance.strategy").Trim());
        Assert.Empty(Git("ls-files", "logs/bus", ".metadata/attempt-authority*")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries));
        Assert.Equal("logs/bus/events.jsonl", Git("check-ignore", "logs/bus/events.jsonl").Trim());
        Assert.Equal(".metadata/attempt-authority.json", Git("check-ignore", ".metadata/attempt-authority.json").Trim());
        // clock-independent: the date is only a file name.
        const string round = ".metadata/morning-rounds/ws-default/PROJ-001/2026-12-28.json";
        Assert.Equal(round, Git("check-ignore", round).Trim());
        Assert.Equal(".metadata/speech/budget.json", Git("check-ignore", ".metadata/speech/budget.json").Trim());
        Assert.Equal(".metadata/daily-update/settings.json", Git("check-ignore", ".metadata/daily-update/settings.json").Trim());
        Assert.Equal(".metadata/journal-visits/local.json", Git("check-ignore", ".metadata/journal-visits/local.json").Trim());
        Assert.Contains("README.md", Git("show", "--name-only", "--format=", "HEAD"));
        Assert.True(LooseObjectCount() < looseBefore,
            $"Expected maintenance to reduce {looseBefore} loose objects, found {LooseObjectCount()}.");
    }

    [Fact]
    public void UntrackSecurityStore_UntracksOnceKeepsFilesAndSweepRecordsTheRemoval()
    {
        Directory.CreateDirectory(Path.Combine(_root, ".security", "secrets"));
        File.WriteAllText(Path.Combine(_root, ".security", "access-state.json"), "{}\n");
        File.WriteAllText(Path.Combine(_root, ".security", "secrets", "store.json"), "{}\n");
        RunGit("add", ".security");
        RunGit("commit", "-q", "-m", "tracked security store");

        var configuration = Config();
        var commits = new WorkspaceArtifactCommitService(
            configuration, NullLogger<WorkspaceArtifactCommitService>.Instance);
        var logger = new ListLogger();
        var service = new WorkspaceRepositoryMaintenanceService(
            configuration, commits, new ReadyLoadGate(), logger);

        var first = service.UntrackSecurityStore();
        var second = service.UntrackSecurityStore();

        Assert.True(first.Success, $"{first.Phase}: {first.Error}");
        Assert.True(second.Success, $"{second.Phase}: {second.Error}");
        Assert.Single(logger.Messages, m => m.Contains("workspace-security-store-untracked", StringComparison.Ordinal));
        Assert.Empty(Git("ls-files", ".security").Split('\n', StringSplitOptions.RemoveEmptyEntries));
        Assert.True(File.Exists(Path.Combine(_root, ".security", "access-state.json")));
        Assert.True(File.Exists(Path.Combine(_root, ".security", "secrets", "store.json")));
        Assert.Equal(".security/access-state.json", Git("check-ignore", ".security/access-state.json").Trim());

        var sweep = commits.TryCommitTrackedSweep(_root);

        Assert.True(sweep.DidCommit, sweep.Error);
        Assert.Empty(Git("ls-tree", "-r", "--name-only", "HEAD", "--", ".security")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries));
        Assert.True(File.Exists(Path.Combine(_root, ".security", "access-state.json")));
        Assert.Empty(Git("status", "--porcelain").Split('\n', StringSplitOptions.RemoveEmptyEntries));
    }

    [Fact]
    public void Oversized_review_journals_leave_the_index_through_the_platform_sweep()
    {
        var folder = Path.Combine(_root, "projects", "demo", "tasks", "000", "DEMO-1", "logs");
        Directory.CreateDirectory(folder);
        var large = Path.Combine(folder, "remote-review-settlement-large.json");
        var small = Path.Combine(folder, "remote-review-settlement-small.json");
        File.WriteAllText(large, new string('x', 5 * 1024 * 1024 + 1));
        File.WriteAllText(small, "{}\n");
        RunGit("add", "projects");
        RunGit("commit", "-q", "-m", "legacy review journals");
        var configuration = Config();
        var commits = new WorkspaceArtifactCommitService(configuration,
            NullLogger<WorkspaceArtifactCommitService>.Instance);
        var service = new WorkspaceRepositoryMaintenanceService(configuration, commits,
            new ReadyLoadGate(), NullLogger<WorkspaceRepositoryMaintenanceService>.Instance);

        var untrack = service.UntrackOversizedReviewJournals();
        var sweep = commits.TryCommitTrackedSweep(_root);

        Assert.True(untrack.Success, $"{untrack.Phase}: {untrack.Error}");
        Assert.True(sweep.DidCommit, sweep.Error);
        Assert.True(File.Exists(large));
        Assert.DoesNotContain("remote-review-settlement-large", Git("ls-files", "projects"));
        Assert.Contains("remote-review-settlement-small", Git("ls-files", "projects"));
        Assert.DoesNotContain("remote-review-settlement-large", Git("ls-tree", "-r", "--name-only", "HEAD"));
        var evidence = commits.TryCommitEvidence(_root,
            [Path.Combine(_root, "projects", "demo")], [], "evidence\n");
        Assert.True(evidence.Success, evidence.Error);
        Assert.DoesNotContain("remote-review-settlement-large", Git("ls-files", "projects"));
    }

    [Fact]
    public async Task RunOnceUntracksOnlyLargeLegacyFallbackEvidenceThroughWorkspaceSweep()
    {
        var logs = Path.Combine(_root, "projects", "Example", "tasks", "AGT-1", "logs");
        Directory.CreateDirectory(logs);
        var large = Path.Combine(logs, "batch-fallback-old.json");
        var compact = Path.Combine(logs, "batch-fallback-new.json");
        using (var stream = File.Create(large)) stream.SetLength(1024 * 1024 + 1);
        File.WriteAllText(compact, "{\"Verdict\":0}\n");
        RunGit("add", "projects");
        RunGit("commit", "-q", "-m", "legacy fallback evidence");

        var configuration = Config();
        var commits = new WorkspaceArtifactCommitService(
            configuration, NullLogger<WorkspaceArtifactCommitService>.Instance);
        var service = new WorkspaceRepositoryMaintenanceService(
            configuration, commits, new ReadyLoadGate(),
            NullLogger<WorkspaceRepositoryMaintenanceService>.Instance);

        var result = await service.RunOnceAsync();

        Assert.True(result.Success, $"{result.Phase}: {result.Error}");
        Assert.Empty(Git("ls-files", "--", "projects/**/logs/batch-fallback-old.json"));
        Assert.Contains("batch-fallback-new.json", Git("ls-files", "--", "projects"));
        Assert.True(File.Exists(large));
        Assert.Contains("batch-fallback-old.json", Git("show", "--name-only", "--format=", "HEAD"));
        Assert.Contains("batch-fallback-old.json", Git("check-ignore", large));
        Assert.Empty(Git("status", "--porcelain"));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (Exception ex) { SilentCatch.Note(ex, "WorkspaceRepositoryMaintenanceServiceTests cleanup"); }
    }

    private IConfiguration Config() => new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskRepository"] = _root,
            ["WorkspaceArtifacts:AutoPushEnabled"] = "false",
            ["WorkspaceRepository:MaintenanceTimeoutSeconds"] = "120",
        })
        .Build();

    private int LooseObjectCount()
    {
        var line = Git("count-objects", "-v")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Single(value => value.StartsWith("count: ", StringComparison.Ordinal));
        return int.Parse(line["count: ".Length..], System.Globalization.CultureInfo.InvariantCulture);
    }

    private string Git(params string[] args)
    {
        var result = RunGitResult(args);
        Assert.Equal(0, result.Code);
        return result.Out;
    }

    private void RunGit(params string[] args)
    {
        var result = RunGitResult(args);
        Assert.True(result.Code == 0, result.Err);
    }

    private (string Out, string Err, int Code) RunGitResult(params string[] args)
    {
        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = _root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        using var process = Process.Start(psi)!;
        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();
        return (stdout, stderr, process.ExitCode);
    }

    private sealed class ListLogger : Microsoft.Extensions.Logging.ILogger<WorkspaceRepositoryMaintenanceService>
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId,
            TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Messages.Add(formatter(state, exception));
    }

    private sealed class ReadyLoadGate : AgentStudio.Runner.ILoadThrottleGate
    {
        public AgentStudio.Runner.LoadThrottleDecision Current => new(false, 0, TimeSpan.Zero);
        public bool WasRecentlyActive => false;
        public Task WaitUntilReadyAsync(string reason, CancellationToken ct) => Task.CompletedTask;
    }
}
