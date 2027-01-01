using System.Diagnostics;
using System.Text.Json;
using AgentStudio.Infrastructure.Persistence;
using AgentStudio.TestSupport;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

public sealed class GitMaintenanceServiceTests : IDisposable
{
    private static readonly DateTimeOffset Start = new(2026, 12, 10, 21, 40, 0, TimeSpan.Zero);
    private readonly TempWorkspace _workspace = new("git-maintenance");
    private readonly FakeTimeProvider _clock = new(Start);
    private readonly CapturingLogger _logger = new();
    private string Repository => _workspace.Combine("project");
    private string GitDirectory => Path.Combine(Repository, ".git");

    [Theory]
    [InlineData(0, 0, false)]
    [InlineData(6700, 50, false)]
    [InlineData(6701, 50, true)]
    [InlineData(6700, 51, true)]
    public async Task Check_uses_strict_thresholds_and_throttles_across_restart(int loose, int packs, bool collects)
    {
        CreateLayout();
        var commands = new List<bool>();
        Task<GitProcessResult> Run(string path, bool gc, CancellationToken _)
        {
            Assert.Equal(GitDirectory, path);
            commands.Add(gc);
            return Task.FromResult(gc ? Success("") : Inventory(loose, 12, packs));
        }

        using var first = Service(Run);
        await first.RunOnceAsync(CancellationToken.None);
        Assert.Equal(collects ? [false, true, false] : new[] { false }, commands);
        var status = Assert.Single(first.Snapshot());
        Assert.Equal(new GitMaintenanceCounts(loose, 12, packs), status.Counts);
        Assert.Equal(collects ? "succeeded" : null, status.LastMaintenanceResult);
        Assert.Equal(collects ? "gc" : "skipped", status.LastCheckResult);

        _clock.Advance(GitMaintenanceService.CheckInterval - TimeSpan.FromSeconds(1));
        using var restarted = Service(Run);
        await restarted.RunOnceAsync(CancellationToken.None);
        Assert.Equal(collects ? [false, true, false] : new[] { false }, commands);
        Assert.Equal(status.LastMaintenanceStartedAtUtc, Assert.Single(restarted.Snapshot()).LastMaintenanceStartedAtUtc);

        _clock.Advance(TimeSpan.FromSeconds(1));
        commands.Clear();
        await restarted.RunOnceAsync(CancellationToken.None);
        Assert.Equal(collects ? [false, true, false] : new[] { false }, commands);
    }

    [Fact]
    public async Task Gc_removes_only_stale_reflog_locks_and_reports_others()
    {
        CreateLayout();
        var main = LockFile("logs/refs/heads/main.lock", 31);
        var linked = LockFile("worktrees/linked/logs/HEAD.lock", 31);
        var atCutoff = LockFile("logs/refs/heads/boundary.lock", 30);
        var young = LockFile("worktrees/linked/logs/refs/heads/young.lock", 3);
        var refLock = LockFile("refs/heads/main.lock", 60);
        var worktreeRef = LockFile("worktrees/linked/refs/bisect/good.lock", 60);
        var packed = LockFile("packed-refs.lock", 60);
        var index = LockFile("index.lock", 60);
        var collected = false;
        using var service = Service((_, gc, _) =>
        {
            if (!gc) return Task.FromResult(collected ? Inventory(3, 12, 1) : Inventory(7000, 48000, 50));
            Assert.False(File.Exists(main));
            Assert.False(File.Exists(linked));
            Assert.All(new[] { atCutoff, young, refLock, worktreeRef, packed, index }, path => Assert.True(File.Exists(path)));
            collected = true;
            _clock.Advance(TimeSpan.FromSeconds(3));
            return Task.FromResult(Success(""));
        });

        await service.RunOnceAsync(CancellationToken.None);

        var status = Assert.Single(service.Snapshot());
        Assert.Equal(new GitMaintenanceCounts(3, 12, 1), status.Counts);
        Assert.Equal([atCutoff], status.StaleReflogLocks);
        Assert.Equal(new[] { refLock, worktreeRef, packed }.Order(StringComparer.Ordinal), status.StaleRefLocks);
        Assert.Equal(3000, status.LastMaintenanceDurationMs);
        Assert.Equal(0, status.LastMaintenanceExitCode);
        Assert.All(new[] { main, linked }, path => Assert.Contains(_logger.Messages, message =>
            message.Text == $"git-maintenance removed stale reflog lock path={path}"));
        Assert.All(status.StaleRefLocks, path => Assert.Contains(_logger.Messages, message =>
            message.Text == $"git-maintenance stale ref lock retained path={path}"));
        Assert.Contains(_logger.Messages, message => message.Level == LogLevel.Information
            && message.Text.Contains("packsBefore=50 looseAfter=3 sizeKiBAfter=12 packsAfter=1", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Second_failure_queues_one_operator_warning_and_success_rearms_it()
    {
        CreateLayout();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskRepository"] = _workspace.Path,
        }).Build();
        var store = new AgentMessageBusStore(AgentMessageBusStore.DefaultWindowDays,
            AgentMessageBusStore.DefaultWindowMessages, AgentMessageBusStore.DefaultHistoryCacheBytes, _clock);
        var bus = new AgentMessageBusBridge(store, configuration, NullLogger<AgentMessageBusBridge>.Instance, _clock);
        var succeeds = false;
        Task<GitProcessResult> Run(string _, bool gc, CancellationToken ct)
            => Task.FromResult(gc
                ? succeeds ? Success("") : new GitProcessResult(128, "", "fatal: failed to run reflog", GitProcessFailureKind.None)
                : Inventory(7500, 12345, 50));
        var deliveryAvailable = false;
        Task<bool> Notify(GitMaintenanceWarning warning, CancellationToken ct)
            => deliveryAvailable ? bus.EmitGitMaintenanceWarningAsync(warning, ct) : Task.FromResult(false);

        using (var first = Service(Run, Notify))
        {
            await first.RunOnceAsync(CancellationToken.None);
            Assert.Equal(1, Assert.Single(first.Snapshot()).ConsecutiveFailures);
            Assert.Empty(Warnings());
            _clock.Advance(GitMaintenanceService.CheckInterval);
            await first.RunOnceAsync(CancellationToken.None);
            Assert.Equal(2, Assert.Single(first.Snapshot()).ConsecutiveFailures);
            Assert.Empty(Warnings());
        }

        deliveryAvailable = true;
        using var restarted = Service(Run, Notify);
        await restarted.RunOnceAsync(CancellationToken.None);
        var alert = Assert.Single(Warnings());
        Assert.Equal("Warn", alert.Severity);
        Assert.Null(alert.Project);
        Assert.Contains(GitDirectory, alert.Summary, StringComparison.Ordinal);
        Assert.Equal(128, Assert.Single(restarted.Snapshot()).LastMaintenanceExitCode);
        Assert.Contains(_logger.Messages, message => message.Level == LogLevel.Warning
            && message.Text.Contains("exitCode=128", StringComparison.Ordinal)
            && message.Text.EndsWith("fatal: failed to run reflog", StringComparison.Ordinal));

        _clock.Advance(GitMaintenanceService.CheckInterval);
        await restarted.RunOnceAsync(CancellationToken.None);
        Assert.Equal(3, Assert.Single(restarted.Snapshot()).ConsecutiveFailures);
        Assert.Single(Warnings());

        succeeds = true;
        _clock.Advance(GitMaintenanceService.CheckInterval);
        await restarted.RunOnceAsync(CancellationToken.None);
        Assert.Equal(0, Assert.Single(restarted.Snapshot()).ConsecutiveFailures);
        succeeds = false;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            _clock.Advance(GitMaintenanceService.CheckInterval);
            await restarted.RunOnceAsync(CancellationToken.None);
        }
        Assert.Equal(2, Warnings().Count());

        IEnumerable<AgentMessage> Warnings() => store.Recent(_workspace.Path, null, 20)
            .Where(message => message.Topic == "git_maintenance_failed");
    }

    [Fact]
    public async Task Diagnostics_returns_the_last_repository_snapshot_without_running_git()
    {
        CreateLayout();
        var stale = LockFile("logs/HEAD.lock", 40);
        var refLock = LockFile("packed-refs.lock", 40);
        var calls = 0;
        using var service = Service((_, gc, _) =>
        {
            calls++;
            return Task.FromResult(gc ? Success("") : Inventory(6701, 9876, 3));
        });
        await service.RunOnceAsync(CancellationToken.None);
        var remaining = LockFile("logs/refs/heads/other.lock", 40);
        using var rootFactory = new TestHostFactory();
        using var factory = rootFactory.WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = _workspace.Path, ["Security:Profile"] = "local",
            }));
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<GitMaintenanceService>();
                services.AddSingleton(service);
            });
        });
        var url = "/api/admin/git-telemetry/maintenance";
        using var client = factory.CreateClient();
        using var json = JsonDocument.Parse(await client.GetStringAsync(url));

        var status = Assert.Single(json.RootElement.GetProperty("repositories").EnumerateArray());
        Assert.Equal(Repository, status.GetProperty("repositoryPath").GetString());
        Assert.Equal(GitDirectory, status.GetProperty("gitDirectory").GetString());
        var counts = status.GetProperty("counts");
        Assert.Equal(6701, counts.GetProperty("looseObjects").GetInt64());
        Assert.Equal(9876, counts.GetProperty("looseSizeKiB").GetInt64());
        Assert.Equal(3, counts.GetProperty("packs").GetInt64());
        Assert.Empty(status.GetProperty("staleReflogLocks").EnumerateArray());
        Assert.Equal(refLock, Assert.Single(status.GetProperty("staleRefLocks").EnumerateArray()).GetString());
        Assert.Equal(Start, status.GetProperty("lastMaintenanceStartedAtUtc").GetDateTimeOffset());
        Assert.Equal(0, status.GetProperty("lastMaintenanceDurationMs").GetInt64());
        Assert.Equal("succeeded", status.GetProperty("lastMaintenanceResult").GetString());
        Assert.False(File.Exists(stale));
        Assert.True(File.Exists(remaining));
        Assert.Equal(3, calls);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Background_gc_packs_a_real_repository_once_for_its_linked_worktrees()
    {
        Directory.CreateDirectory(Repository);
        Git(Repository, ["init", "-q", "--initial-branch=main"]);
        Git(Repository, ["-c", "user.name=Fixture", "-c", "user.email=fixture@example.invalid",
            "commit", "--quiet", "--allow-empty", "-m", "Initial"]);
        var linked = _workspace.Combine("linked");
        Git(Repository, ["worktree", "add", "--quiet", "--detach", linked]);
        CreatePacks(Repository);
        var stale = LockFile("worktrees/linked/logs/HEAD.lock", 40);
        var main = LockFile("logs/refs/heads/main.lock", 40);

        using var service = Service(paths: [linked, Repository]);
        await service.RunOnceAsync(CancellationToken.None);

        var status = Assert.Single(service.Snapshot());
        Assert.Equal(GitDirectory, status.GitDirectory);
        Assert.Equal("succeeded", status.LastMaintenanceResult);
        Assert.InRange(status.Counts!.Packs, 1, GitMaintenanceService.PackThreshold);
        Assert.False(File.Exists(stale));
        Assert.False(File.Exists(main));
        Assert.True(Directory.Exists(Path.Combine(GitDirectory, "worktrees", "linked")));
        Assert.Single(_logger.Messages, message => message.Text.StartsWith("git-maintenance gc repository=", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(31, true)]
    [InlineData(30, false)]
    [InlineData(3, false)]
    [Trait("Category", "MachineBound")]
    public async Task Maintenance_clears_only_stale_packed_refs_temporary_files_and_unblocks_prune(int ageMinutes, bool clears)
    {
        var origin = _workspace.Directory("origin");
        Git(origin, ["init", "-q", "--initial-branch=main"]);
        Git(origin, ["-c", "user.name=Fixture", "-c", "user.email=fixture@example.invalid",
            "commit", "--quiet", "--allow-empty", "-m", "Initial"]);
        Git(origin, ["branch", "to-prune"]);
        Git(_workspace.Path, ["clone", "-q", origin, Repository]);
        Git(Repository, ["pack-refs", "--all"]);
        Git(origin, ["branch", "-D", "to-prune"]);
        var temporary = LockFile("packed-refs.new", ageMinutes);
        File.WriteAllText(temporary, "interrupted rewrite\n");
        File.SetLastWriteTimeUtc(temporary, Start.UtcDateTime.AddMinutes(-ageMinutes));

        var blocked = GitProcessBoundary.Run(StartInfo(Repository, ["fetch", "--prune", "origin"]));
        Assert.False(blocked.Success);
        Assert.Contains("packed-refs.new", blocked.StandardError);
        Assert.True(File.Exists(temporary));

        using var service = Service();
        await service.RunOnceAsync(CancellationToken.None);

        Assert.Equal("skipped", Assert.Single(service.Snapshot()).LastCheckResult);
        Assert.Equal(!clears, File.Exists(temporary));
        var fetch = GitProcessBoundary.Run(StartInfo(Repository, ["fetch", "--prune", "origin"]));
        Assert.Equal(clears, fetch.Success);
        if (clears)
        {
            Assert.DoesNotContain("refs/remotes/origin/to-prune", Git(Repository, ["for-each-ref", "--format=%(refname)"]));
            Assert.Contains(_logger.Messages, message => message.Text == $"git-maintenance removed stale packed-refs temporary file path={temporary}");
        }
        else
        {
            Assert.Contains("packed-refs.new", fetch.StandardError);
            Assert.True(File.Exists(temporary));
            Assert.Equal("interrupted rewrite\n", File.ReadAllText(temporary));
        }
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Fetch_above_the_pack_threshold_never_starts_automatic_maintenance()
    {
        var origin = _workspace.Directory("origin");
        Git(origin, ["init", "-q", "--initial-branch=main"]);
        Git(origin, ["-c", "user.name=Fixture", "-c", "user.email=fixture@example.invalid",
            "commit", "--quiet", "--allow-empty", "-m", "Initial"]);
        Git(_workspace.Path, ["clone", "-q", origin, Repository]);
        Git(Repository, ["config", "--local", "maintenance.auto", "true"]);
        Git(Repository, ["config", "--local", "maintenance.strategy", "none"]);
        Git(Repository, ["config", "--local", "gc.auto", "6700"]);
        Git(Repository, ["config", "--local", "gc.autoPackLimit", "50"]);
        Git(Repository, ["config", "--local", "gc.autoDetach", "false"]);
        CreatePacks(Repository);
        Assert.Equal(51, GitMaintenanceCounts.Parse(Git(Repository, ["count-objects", "-v"]))!.Packs);

        var trace = _workspace.Combine("git-trace");
        var startInfo = StartInfo(Repository, ["fetch", "origin", "main"]);
        startInfo.Environment["GIT_TRACE"] = trace;
        var fetch = GitProcessBoundary.Run(startInfo);

        Assert.True(fetch.Success, fetch.StandardError);
        Assert.DoesNotContain("git maintenance run --auto", File.ReadAllText(trace), StringComparison.Ordinal);
        Assert.DoesNotContain("git gc --auto", File.ReadAllText(trace), StringComparison.Ordinal);

        var controlTrace = _workspace.Combine("git-trace-control");
        var control = StartInfo(Repository, ["fetch", "origin", "main"]);
        control.Environment["GIT_TRACE"] = controlTrace;
        using var process = Process.Start(control)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None);
            }
        }
        await Task.WhenAll(stdout, stderr);
        Assert.Equal(0, process.ExitCode);
        Assert.Contains("git gc --auto", File.ReadAllText(controlTrace), StringComparison.Ordinal);
    }

    private GitMaintenanceService Service(Func<string, bool, CancellationToken, Task<GitProcessResult>>? run = null,
        Func<GitMaintenanceWarning, CancellationToken, Task<bool>>? notify = null, string[]? paths = null)
        => new(() => paths ?? [Repository], notify ?? ((_, _) => Task.FromResult(true)), _logger,
            new AtomicJsonFileWriter(), _clock, _workspace.Combine("state"), run);

    private void CreateLayout()
    {
        Directory.CreateDirectory(Path.Combine(GitDirectory, "objects"));
        Directory.CreateDirectory(Path.Combine(GitDirectory, "refs"));
        File.WriteAllText(Path.Combine(GitDirectory, "HEAD"), "ref: refs/heads/main\n");
    }

    private string LockFile(string relativePath, int ageMinutes)
    {
        var path = Path.Combine(GitDirectory, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "");
        File.SetLastWriteTimeUtc(path, Start.UtcDateTime.AddMinutes(-ageMinutes));
        return path;
    }

    private static GitProcessResult Success(string stdout) => new(0, stdout, "", GitProcessFailureKind.None);
    private static GitProcessResult Inventory(int loose, int size, int packs)
        => Success($"count: {loose}\nsize: {size}\nin-pack: 100\npacks: {packs}\n");

    private static void CreatePacks(string repository)
    {
        for (var index = 0; index <= GitMaintenanceService.PackThreshold; index++)
        {
            var oid = Git(repository, ["hash-object", "-w", "--stdin"], $"blob-{index}").Trim();
            Git(repository, ["pack-objects", Path.Combine(repository, ".git", "objects", "pack", "pack")], oid + "\n");
        }
    }

    private static ProcessStartInfo StartInfo(string repository, string[] args, bool stdin = false)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = repository, RedirectStandardOutput = true, RedirectStandardError = true,
            RedirectStandardInput = stdin, UseShellExecute = false, CreateNoWindow = true,
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        return start;
    }

    private static string Git(string repository, string[] args, string? stdin = null)
    {
        var result = GitProcessBoundary.Run(StartInfo(repository, args, stdin is not null), stdin);
        Assert.True(result.Success, result.StandardError);
        return result.StandardOutput;
    }

    public void Dispose() => _workspace.Dispose();

    private sealed class CapturingLogger : ILogger<GitMaintenanceService>
    {
        internal List<(LogLevel Level, string Text)> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Messages.Add((logLevel, formatter(state, exception)));
    }
}
