using AgentStudio.TaskServer.Contracts;
using AgentStudio.TestSupport;
using Xunit;

namespace AgentRunner.Tests;

/// <summary>Maintenance of shared project repositories over real Git repositories (AGT-5445).</summary>
public sealed class SharedRepositoryMaintenanceTests : IDisposable
{
    private static readonly RunnerGitDeadlines Deadlines = new(
        Network: TimeSpan.FromSeconds(30), Local: TimeSpan.FromSeconds(30),
        Cleanup: TimeSpan.FromSeconds(30), Termination: TimeSpan.FromSeconds(3));

    private readonly string _root = Path.Combine(Path.GetTempPath(), "repo-maintenance-" + Guid.NewGuid().ToString("N"));
    private readonly string _workDir;
    private readonly string _repo;
    private readonly List<string> _logs = [];
    private DateTime _now = new(2026, 12, 27, 6, 12, 0, DateTimeKind.Utc);
    private int _gcStarts;

    public SharedRepositoryMaintenanceTests()
    {
        _workDir = Path.Combine(_root, "work");
        _repo = Path.Combine(_workDir, "PROJ-002", "repo");
        Directory.CreateDirectory(_repo);
    }

    public void Dispose() => TestTempRoot.TryDelete(_root);

    [Fact]
    public async Task Interrupted_transfers_older_than_one_hour_are_deleted_and_recent_ones_stay()
    {
        await SeedPacksAsync(1);
        string[] stale = ["tmp_pack_old", "tmp_idx_old", "tmp_rev_old"];
        foreach (var name in stale) WritePackFile(name, TimeSpan.FromHours(-2));
        WritePackFile("tmp_pack_new", TimeSpan.FromMinutes(-10));
        WritePackFile("other_old", TimeSpan.FromHours(-2));

        await Maintenance().SweepOnceAsync(CancellationToken.None);

        Assert.All(stale, name => Assert.False(File.Exists(PackFile(name)), name));
        Assert.True(File.Exists(PackFile("tmp_pack_new")));
        Assert.True(File.Exists(PackFile("other_old")));
        var line = Assert.Single(_logs, entry => entry.Contains("action=remove-temp", StringComparison.Ordinal));
        Assert.StartsWith("shared-repository-maintenance project=PROJ-002 action=remove-temp "
            + "reason=interrupted-transfer packsBefore=1 packsAfter=1 bytesBefore=", line);
        Assert.True(Field(line, "bytesAfter") < Field(line, "bytesBefore"), line);
    }

    [Fact]
    public async Task Deletion_waits_for_the_repository_gate_and_reports_a_busy_repository()
    {
        await SeedPacksAsync(1);
        WritePackFile("tmp_pack_old", TimeSpan.FromHours(-2));
        var gate = await GitWorkspace.EnterRepositoryAsync(_repo, Deadlines, CancellationToken.None);
        try
        {
            await Maintenance(deadlines: Deadlines with { Local = TimeSpan.FromSeconds(2) })
                .SweepOnceAsync(CancellationToken.None);
        }
        finally
        {
            gate.Release();
        }

        Assert.True(File.Exists(PackFile("tmp_pack_old")));
        Assert.Contains("action=skipped reason=repository-busy", Assert.Single(_logs));
    }

    [Fact]
    public async Task Gc_leaves_one_pack_and_keeps_every_ref_and_the_detached_worktree_commit()
    {
        await SeedPacksAsync(11);
        await Git(_repo, "branch", "feature", "HEAD~3");
        await Git(_repo, "tag", "marker", "HEAD~5");
        var worktree = Path.Combine(_workDir, "PROJ-002", "worktrees", "AGT-1");
        await Git(_repo, "worktree", "add", "-q", "--detach", worktree);
        var detached = await CommitAsync(worktree, "only the worktree HEAD names this");
        await Git(_repo, "repack", "-d", "-q");
        Assert.Equal(12, PackCount());
        var refs = await Git(_repo, "for-each-ref");

        await Maintenance().SweepOnceAsync(CancellationToken.None);

        Assert.Equal(1, PackCount());
        Assert.Equal(1, _gcStarts);
        Assert.Equal(refs, await Git(_repo, "for-each-ref"));
        Assert.Equal(detached, await Git(worktree, "rev-parse", "HEAD"));
        Assert.Equal(string.Empty, await Git(worktree, "status", "--porcelain"));
        await Git(_repo, "fsck", "--full", "--strict");
        await Git(_repo, "rev-list", "--objects", "--all", detached);
        Assert.StartsWith("shared-repository-maintenance project=PROJ-002 action=gc reason=completed "
            + "packsBefore=12 packsAfter=1 ", Assert.Single(_logs));
    }

    [Fact]
    public async Task Gc_runs_once_in_24_hours_across_a_restart()
    {
        await SeedPacksAsync(12);
        await Maintenance().SweepOnceAsync(CancellationToken.None);
        Assert.Equal(1, _gcStarts);

        await SeedPacksAsync(11);
        Assert.Equal(12, PackCount());
        _now = _now.AddHours(6);
        await Maintenance().SweepOnceAsync(CancellationToken.None);
        Assert.Equal(1, _gcStarts);
        Assert.Equal(12, PackCount());
        Assert.Contains("action=skipped reason=ran-recently packsBefore=12", _logs[^1]);

        _now = _now.AddHours(19);
        await Maintenance().SweepOnceAsync(CancellationToken.None);
        Assert.Equal(2, _gcStarts);
        Assert.Equal(1, PackCount());
    }

    // Linux-only: a POSIX shell holds the started process before it becomes git gc.
    [SkippableFact]
    [Trait(PlatformGate.TraitName, PlatformGate.Linux)]
    public async Task Running_gc_does_not_hold_the_repository_gate()
    {
        PlatformGate.LinuxOnly("a shell holds the started git gc process");
        await SeedPacksAsync(12);
        var entered = Path.Combine(_root, "entered");
        var release = Path.Combine(_root, "release");
        using var failSafe = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var sweep = Maintenance((fileName, arguments, directory, started, ct) => ProcessRunner.RunAsync("sh",
                ["-c", "touch \"$1\"; until [ -e \"$2\" ]; do sleep 0.05; done; shift 2; exec \"$@\"",
                    "hold", entered, release, fileName, .. arguments],
                directory, isolateProcessGroup: true, onStarted: started, ct: ct))
            .SweepOnceAsync(failSafe.Token);
        while (!File.Exists(entered) && !sweep.IsCompleted) await Task.Delay(20, failSafe.Token);

        var enter = GitWorkspace.EnterRepositoryAsync(_repo, Deadlines, failSafe.Token);
        var returnedAtOnce = enter.IsCompletedSuccessfully;
        (await enter).Release();
        Assert.True(returnedAtOnce);
        Assert.False(sweep.IsCompleted);

        await File.WriteAllTextAsync(release, string.Empty, failSafe.Token);
        await sweep;
        Assert.Equal(1, PackCount());
    }

    [Fact]
    public async Task Repository_below_both_thresholds_is_skipped()
    {
        await SeedPacksAsync(3);
        await WriteLooseObjectsAsync(100);

        await Maintenance().SweepOnceAsync(CancellationToken.None);

        Assert.Equal(0, _gcStarts);
        Assert.Equal(3, PackCount());
        Assert.Contains("action=skipped reason=below-threshold packsBefore=3 packsAfter=3", Assert.Single(_logs));
    }

    [Fact]
    public async Task More_than_3000_loose_objects_start_gc()
    {
        await SeedPacksAsync(1);
        await WriteLooseObjectsAsync(3001);

        await Maintenance().SweepOnceAsync(CancellationToken.None);

        Assert.Equal(1, _gcStarts);
    }

    [Fact]
    public async Task Low_disk_space_skips_gc_without_using_up_the_day()
    {
        await SeedPacksAsync(12);

        await Maintenance(disks: new FixedHostFilesystemProbe(1, 1L << 40)).SweepOnceAsync(CancellationToken.None);
        Assert.Equal(0, _gcStarts);
        Assert.Contains("action=skipped reason=low-disk-space packsBefore=12", Assert.Single(_logs));

        await Maintenance().SweepOnceAsync(CancellationToken.None);
        Assert.Equal(1, _gcStarts);
    }

    [Fact]
    public async Task Failed_gc_is_reported_and_releases_the_gate()
    {
        await SeedPacksAsync(12);

        await Maintenance((_, _, _, _, _) => Task.FromResult(new ProcessResult(128, "", "fatal: broken\n")))
            .SweepOnceAsync(CancellationToken.None);

        Assert.Contains("action=gc reason=exit-128 packsBefore=12 packsAfter=12", Assert.Single(_logs));
        Assert.EndsWith("error=fatal: broken", _logs[0]);
        (await GitWorkspace.EnterRepositoryAsync(_repo, Deadlines, CancellationToken.None)).Release();
    }

    [Fact]
    public async Task Unwritable_state_skips_gc_instead_of_repeating_it_every_sweep()
    {
        await SeedPacksAsync(12);
        await File.WriteAllTextAsync(Path.Combine(_root, "state"), "a file where the state directory belongs");

        await Maintenance().SweepOnceAsync(CancellationToken.None);

        Assert.Equal(0, _gcStarts);
        Assert.Contains("action=skipped reason=state-write-failed", Assert.Single(_logs));
    }

    private SharedRepositoryMaintenance Maintenance(SharedRepositoryMaintenance.ProcessLauncher? launch = null,
        IHostFilesystemProbe? disks = null, RunnerGitDeadlines? deadlines = null)
    {
        launch ??= (fileName, arguments, directory, started, ct) =>
        {
            _gcStarts++;
            return ProcessRunner.RunAsync(fileName, arguments, directory,
                isolateProcessGroup: true, onStarted: started, ct: ct);
        };
        return new(new RunnerOptions
        {
            ServerUrl = "http://localhost",
            RunnerId = "runner-test",
            RunnerName = "runner-test",
            Hostname = "test-host",
            BackendName = "test",
            WorkDir = _workDir,
            StateDir = Path.Combine(_root, "state"),
            BaseBranch = "main",
        }, _logs.Add, () => _now, disks, launch, deadlines ?? Deadlines);
    }

    private string PackFile(string name) => Path.Combine(_repo, ".git", "objects", "pack", name);

    private int PackCount() => Directory.GetFiles(Path.Combine(_repo, ".git", "objects", "pack"), "*.pack").Length;

    private void WritePackFile(string name, TimeSpan age)
    {
        File.WriteAllBytes(PackFile(name), new byte[8192]);
        File.SetLastWriteTimeUtc(PackFile(name), _now + age);
    }

    private static long Field(string line, string name)
        => long.Parse(line.Split(' ').Single(part => part.StartsWith(name + "=", StringComparison.Ordinal))[(name.Length + 1)..]);

    /// <summary>Adds commits and packs each one on its own, as repeated fetches do.</summary>
    private async Task SeedPacksAsync(int count)
    {
        if (!Directory.Exists(Path.Combine(_repo, ".git")))
            await Git(_repo, "init", "-q", "--initial-branch=main");
        for (var index = 0; index < count; index++)
        {
            await CommitAsync(_repo, $"pack {index}");
            await Git(_repo, "repack", "-d", "-q");
        }
    }

    private async Task WriteLooseObjectsAsync(int count)
    {
        var source = Path.Combine(_root, "loose");
        Directory.CreateDirectory(source);
        var paths = Enumerable.Range(0, count).Select(index => Path.Combine(source, index.ToString())).ToArray();
        foreach (var path in paths) await File.WriteAllTextAsync(path, "loose " + path);
        var result = await ProcessRunner.RunAsync("git", ["hash-object", "-w", "--stdin-paths"], _repo,
            stdin: string.Join('\n', paths) + "\n");
        Assert.True(result.Success, result.StdErr);
    }

    private static async Task<string> CommitAsync(string repo, string message)
    {
        await File.AppendAllTextAsync(Path.Combine(repo, "file.txt"), message + "\n");
        await Git(repo, "add", "--all");
        await Git(repo, "-c", "user.name=Test", "-c", "user.email=test@example.invalid", "commit", "-q", "-m", message);
        return await Git(repo, "rev-parse", "HEAD");
    }

    private static async Task<string> Git(string workingDirectory, params string[] args)
    {
        var result = await ProcessRunner.RunAsync("git", args, workingDirectory);
        Assert.True(result.Success, $"git {string.Join(' ', args)} failed ({result.ExitCode}): {result.StdErr}");
        return result.StdOut.Trim();
    }
}
