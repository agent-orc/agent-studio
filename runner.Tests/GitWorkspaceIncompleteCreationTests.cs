using System.Collections.Concurrent;
using System.Diagnostics;
using AgentRunner;
using AgentStudio.TestSupport;
using Xunit;

namespace AgentRunner.Tests;

/// <summary>
/// A real <c>git worktree add</c> stopped during its checkout. A smudge filter holds
/// the child <c>git reset --hard</c>, so the folder is partial and Git holds index.lock.
/// </summary>
[Trait(PlatformGate.TraitName, PlatformGate.Linux)]
public sealed class GitWorkspaceIncompleteCreationTests : IDisposable
{
    private const string Card = "AGT-5474";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "agent-runner-create-" + Guid.NewGuid().ToString("N"));
    private readonly ConcurrentQueue<string> _logs = new();
    private string Origin => Path.Combine(_root, "origin.git");
    private string HoldCheckout => Path.Combine(_root, "hold-checkout");

    [SkippableFact]
    public async Task A_second_preparation_cannot_reap_a_live_checkout_of_the_same_card()
    {
        PlatformGate.LinuxOnly("the smudge filter is a shell script");
        await SeedAsync();
        var first = Workspace("run_first", 1);
        File.WriteAllText(HoldCheckout, "");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var preparing = first.PrepareAsync(deadline.Token);
        try
        {
            while (!File.Exists(Path.Combine(Registration(first), "index.lock")))
                await Task.Delay(25, deadline.Token);

            var second = Workspace("run_second", 2);
            await Assert.ThrowsAnyAsync<IOException>(() => second.PrepareAsync(deadline.Token));
        }
        finally
        {
            File.Delete(HoldCheckout);
            await preparing;
        }
        await AssertReadyAsync(first);
    }

    [SkippableFact]
    public async Task Creation_stopped_by_its_deadline_leaves_nothing_and_the_second_attempt_succeeds()
    {
        PlatformGate.LinuxOnly("the smudge filter is a shell script");
        var workspace = await SeedAsync();
        File.WriteAllText(HoldCheckout, "");

        await Assert.ThrowsAsync<RunnerGitTimeoutException>(() => workspace.PrepareAsync(CancellationToken.None));

        AssertNothingLeft(workspace);
        var log = Assert.Single(_logs, line => line.StartsWith("worktree-create-incomplete-removed", StringComparison.Ordinal));
        Assert.Contains($"task={Card} reason=runner-git-timeout", log);

        File.Delete(HoldCheckout);
        workspace.GitDeadlines = RunnerGitDeadlines.FromEnvironment();
        await workspace.PrepareAsync(CancellationToken.None);
        await AssertReadyAsync(workspace);
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Creation_interrupted_by_an_earlier_host_start_is_removed(bool gitStillRuns)
    {
        PlatformGate.LinuxOnly("the smudge filter is a shell script");
        var workspace = await SeedAsync();
        using var git = await StartInterruptedCreationAsync(workspace);
        if (!gitStillRuns) await KillGroupAsync(git);
        WriteMarker(workspace);
        File.Delete(HoldCheckout);
        Assert.True(File.Exists(Path.Combine(Registration(workspace), "index.lock")));
        Assert.True(File.Exists(Path.Combine(workspace.RepoPath, ".git")));

        await workspace.PrepareAsync(CancellationToken.None);

        Assert.True(git.WaitForExit(TimeSpan.FromSeconds(5)));
        Assert.Contains(_logs, line => line.StartsWith(
            $"worktree-create-incomplete-removed task={Card} reason=creation-interrupted run=run_earlier", StringComparison.Ordinal));
        Assert.DoesNotContain(_logs, line => line.StartsWith("worktree-salvage", StringComparison.Ordinal));
        await AssertReadyAsync(workspace);
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Uncommitted_work_of_a_finished_creation_is_saved_and_not_discarded(bool outdatedMarker)
    {
        PlatformGate.LinuxOnly("the smudge filter is a shell script");
        var earlier = await SeedAsync();
        earlier.GitDeadlines = RunnerGitDeadlines.FromEnvironment();
        await earlier.PrepareAsync(CancellationToken.None);
        await File.WriteAllTextAsync(Path.Combine(earlier.RepoPath, "work.txt"), "work of an agent");
        // A runner without this change neither reads nor deletes the marker.
        if (outdatedMarker) WriteMarker(earlier);

        var next = Workspace("run_next", 2);
        await next.PrepareAsync(CancellationToken.None);

        var quarantined = (await GitAsync(Origin, "for-each-ref", "--format=%(refname)",
            "refs/heads/agent-studio/quarantine")).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal("work of an agent", await GitAsync(Origin, "show", $"{Assert.Single(quarantined)}:work.txt"));
        Assert.DoesNotContain(_logs, line => line.StartsWith("worktree-create-incomplete", StringComparison.Ordinal));
        await AssertReadyAsync(next);
    }

    // clock-independent: the start time is recorded for the log and decides nothing.
    [Theory]
    [InlineData("/work/AGT-1", false, true)]
    [InlineData("/work/AGT-1", true, false)]
    [InlineData("/work/AGT-2", false, false)]
    [InlineData(null, false, false)]
    public void Only_a_marker_for_this_folder_without_a_lease_proves_an_incomplete_creation(
        string? markedPath, bool leaseExists, bool expected)
    {
        var marker = markedPath is null ? null
            : new WorktreeCreateMarker("AGT-1", null, null, markedPath, DateTimeOffset.UnixEpoch);
        Assert.Equal(expected, WorktreeCreateMarker.ProvesIncompleteCreation(marker, leaseExists, "/work/AGT-1"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("{ \"taskKey\": ")]
    [InlineData("null")]
    public void Unreadable_marker_is_no_proof(string content)
    {
        Directory.CreateDirectory(_root);
        var lease = Path.Combine(_root, "AGT-1.json");
        Assert.Null(WorktreeCreateMarker.Read(lease));
        File.WriteAllText(lease + WorktreeCreateMarker.Suffix, content);
        Assert.Null(WorktreeCreateMarker.Read(lease));
    }

    [SkippableFact]
    public async Task Removal_over_its_own_budget_keeps_the_first_cause_and_is_finished_by_the_next_preparation()
    {
        PlatformGate.LinuxOnly("the smudge filter is a shell script");
        // The stopped Git command has not ended yet, so the removal has to wait for it.
        var stopped = new TaskCompletionSource();
        var workspace = await SeedAsync(removal: TimeSpan.FromMilliseconds(100), stopped.Task);
        File.WriteAllText(HoldCheckout, "");

        var failure = await Assert.ThrowsAsync<RunnerGitTimeoutException>(() => workspace.PrepareAsync(CancellationToken.None));
        Assert.Equal("worktree", failure.Command);
        Assert.Contains(_logs, line => line.StartsWith("worktree-create-incomplete-removal-failed", StringComparison.Ordinal));
        Assert.DoesNotContain(_logs, line => line.StartsWith("worktree-create-incomplete-removed", StringComparison.Ordinal));
        stopped.SetResult();
        using var git = await StartInterruptedCreationAsync(workspace);
        await KillGroupAsync(git);

        // The failed run ends with a teardown. It must not publish the partial checkout.
        var refs = await GitAsync(Origin, "for-each-ref");
        var teardown = await workspace.TeardownAsync("EnvironmentFailure", "run_first", CancellationToken.None);
        Assert.Equal(WorktreeTeardownResult.NoResult, teardown);
        Assert.Equal(refs, await GitAsync(Origin, "for-each-ref"));

        File.Delete(HoldCheckout);
        var next = Workspace("run_next", 2);
        await next.PrepareAsync(CancellationToken.None);
        await AssertReadyAsync(next);
    }

    public void Dispose() => ResilientDirectory.TryDelete(_root);

    /// <summary>
    /// A prepared clone and a workspace whose <c>git worktree add</c> alone gets a
    /// deadline of 200 ms. The other Git commands keep theirs on a busy host.
    /// </summary>
    private async Task<GitWorkspace> SeedAsync(TimeSpan? removal = null, Task? pendingStop = null)
    {
        Directory.CreateDirectory(_root);
        var seed = Path.Combine(_root, "seed");
        await GitAsync(_root, "init", "-q", "-b", "main", seed);
        await File.WriteAllTextAsync(Path.Combine(seed, "README.md"), "seed");
        await GitAsync(seed, "add", "--all");
        await GitAsync(seed, "-c", "user.name=Test", "-c", "user.email=test@example.invalid", "commit", "-q", "-m", "seed");
        await GitAsync(_root, "clone", "-q", "--bare", seed, Origin);

        GitWorkspace? workspace = null;
        workspace = Workspace("run_first", 1, line =>
        {
            if (!line.StartsWith("git worktree add", StringComparison.Ordinal) || !File.Exists(HoldCheckout)) return;
            workspace!.GitDeadlines = workspace.GitDeadlines with
            {
                Local = TimeSpan.FromMilliseconds(200),
                Removal = removal ?? workspace.GitDeadlines.Removal,
            };
            if (pendingStop is not null)
                GitWorkspace.RecordPendingGitTermination(
                    GitWorkspace.SharedGitDirectory(workspace.SharedRepoPath), pendingStop);
        });
        await GitAsync(_root, "clone", "-q", Origin, workspace.SharedRepoPath);
        await GitAsync(workspace.SharedRepoPath, "config", "filter.hold.smudge",
            $"while [ -f '{HoldCheckout}' ]; do sleep 0.05; done; cat");
        var info = Path.Combine(workspace.SharedRepoPath, ".git", "info");
        Directory.CreateDirectory(info);
        await File.WriteAllTextAsync(Path.Combine(info, "attributes"), "* filter=hold\n");
        return workspace;
    }

    private GitWorkspace Workspace(string run, long fence, Action<string>? observe = null) => new(new RunnerOptions
    {
        ServerUrl = "http://localhost",
        RunnerId = "runner-test",
        RunnerName = "runner-test",
        Hostname = "test-host",
        BackendName = "test",
        WorkDir = Path.Combine(_root, "runner"),
        BaseBranch = "main",
        ClaudeCliBin = "test",
    }, Card, line => { _logs.Enqueue(line); observe?.Invoke(line); }, "PROJ-A", Origin,
        sourceRunAttemptId: run, fencingToken: fence);

    /// <summary>Starts the creation as the runner does: in its own session, which outlives the runner.</summary>
    private async Task<Process> StartInterruptedCreationAsync(GitWorkspace workspace)
    {
        File.WriteAllText(HoldCheckout, "");
        Directory.CreateDirectory(Path.GetDirectoryName(workspace.RepoPath)!);
        var start = new ProcessStartInfo("git") { WorkingDirectory = workspace.SharedRepoPath };
        foreach (var argument in new[] { "worktree", "add", "-q", "-B", workspace.WorkBranch, workspace.RepoPath, "main" })
            start.ArgumentList.Add(argument);
        ProcessRunner.IsolateLinuxProcessGroup(start);
        var git = Process.Start(start)!;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (!File.Exists(Path.Combine(Registration(workspace), "index.lock")))
            await Task.Delay(25, deadline.Token);
        return git;
    }

    private static async Task KillGroupAsync(Process git)
    {
        ProcessSignalGuard.TrySignalProcessGroup(git.Id, 9, "test-interrupted-creation");
        await git.WaitForExitAsync();
    }

    private static void WriteMarker(GitWorkspace workspace)
        => new WorktreeCreateMarker(Card, "PROJ-A", "run_earlier", workspace.RepoPath, DateTimeOffset.UnixEpoch)
            .Write(workspace.WorktreeLeasePath);

    private static string Registration(GitWorkspace workspace)
        => Path.Combine(workspace.SharedRepoPath, ".git", "worktrees", Card);

    private static void AssertNothingLeft(GitWorkspace workspace)
    {
        Assert.False(Directory.Exists(workspace.RepoPath));
        Assert.False(Directory.Exists(Registration(workspace)));
        Assert.False(File.Exists(workspace.WorktreeLeasePath + WorktreeCreateMarker.Suffix));
    }

    private static async Task AssertReadyAsync(GitWorkspace workspace)
    {
        Assert.Equal("seed", await File.ReadAllTextAsync(Path.Combine(workspace.RepoPath, "README.md")));
        Assert.Equal(string.Empty, await GitAsync(workspace.RepoPath, "status", "--porcelain"));
        Assert.False(File.Exists(Path.Combine(Registration(workspace), "index.lock")));
        Assert.False(File.Exists(workspace.WorktreeLeasePath + WorktreeCreateMarker.Suffix));
        Assert.True(File.Exists(workspace.WorktreeLeasePath));
    }

    private static async Task<string> GitAsync(string directory, params string[] args)
    {
        var result = await ProcessRunner.RunAsync("git", args, directory);
        Assert.True(result.Success, result.StdErr);
        return result.StdOut.Trim();
    }
}
