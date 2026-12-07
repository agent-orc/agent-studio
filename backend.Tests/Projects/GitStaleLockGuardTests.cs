using System.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;
using Xunit.Abstractions;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-3000: a git lock left by a dead git process made every workspace
/// evidence flush fail for 36 hours, and a 92-hour-old worktree index lock
/// blocked the Temp integration slot. The guard clears a lock that is older
/// than the threshold (one minute) and held by no git process, waits once for
/// a young or owned lock, and otherwise leaves git to fail as before.
/// </summary>
public sealed class GitStaleLockGuardTests : IDisposable
{
    private readonly string _root;
    private readonly ITestOutputHelper _output;
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 10, 4, 0, 0, 0, TimeSpan.Zero));

    public GitStaleLockGuardTests(ITestOutputHelper output)
    {
        _output = output;
        _root = Directory.CreateTempSubdirectory("git-stale-lock-").FullName;
    }

    public void Dispose()
    {
        Directory.Delete(_root, recursive: true);
    }

    // ---- Pure policy matrix -------------------------------------------------

    [Theory]
    [InlineData(0, GitLockOwnership.None, GitLockVerdict.KeepYoung)]
    [InlineData(59, GitLockOwnership.None, GitLockVerdict.KeepYoung)]
    [InlineData(59, GitLockOwnership.Owned, GitLockVerdict.KeepYoung)]
    [InlineData(59, GitLockOwnership.Unknown, GitLockVerdict.KeepYoung)]
    [InlineData(60, GitLockOwnership.None, GitLockVerdict.Clear)]
    [InlineData(9 * 60, GitLockOwnership.None, GitLockVerdict.Clear)]
    [InlineData(36 * 3600, GitLockOwnership.None, GitLockVerdict.Clear)]
    [InlineData(60, GitLockOwnership.Owned, GitLockVerdict.KeepOwned)]
    [InlineData(92 * 3600, GitLockOwnership.Owned, GitLockVerdict.KeepOwned)]
    [InlineData(60, GitLockOwnership.Unknown, GitLockVerdict.KeepOwnerUnknown)]
    [InlineData(-300, GitLockOwnership.None, GitLockVerdict.KeepYoung)]
    public void Policy_decides_by_age_first_then_ownership(int ageSeconds, GitLockOwnership ownership, GitLockVerdict expected)
    {
        var verdict = GitStaleLockPolicy.Decide(
            TimeSpan.FromSeconds(ageSeconds), GitStaleLockPolicy.DefaultThreshold, ownership);

        Assert.Equal(expected, verdict);
    }

    [Fact]
    public void Policy_probes_ownership_once_a_lock_is_a_minute_old()
    {
        Assert.Equal(TimeSpan.FromMinutes(1), GitStaleLockPolicy.DefaultThreshold);
        Assert.False(GitStaleLockPolicy.NeedsOwnershipProbe(TimeSpan.FromSeconds(59), GitStaleLockPolicy.DefaultThreshold));
        Assert.True(GitStaleLockPolicy.NeedsOwnershipProbe(TimeSpan.FromMinutes(1), GitStaleLockPolicy.DefaultThreshold));
    }

    [Fact]
    public void Unowned_index_lock_from_a_killed_git_is_cleared_after_a_minute_not_ten()
    {
        // 2026-11 incident: an index.lock from a git process killed outside this
        // server was kept as young for at least 9 minutes.
        var repo = GitDirectory("external-kill");
        var lockPath = Path.Combine(repo, ".git", "index.lock");
        PlantLock(lockPath, TimeSpan.FromMinutes(2));
        var probe = new FixedProbe(GitLockOwnership.None);
        var logger = new CapturingLogger<GitStaleLockGuard>();

        var result = Guard(probe, logger).EnsureWritable(repo);

        Assert.Equal(1, probe.Calls);
        Assert.False(File.Exists(lockPath));
        Assert.Equal(lockPath, Assert.Single(result.Cleared).Path);
        Assert.Empty(result.Remaining);
        Assert.Contains(logger.Messages, message => message.StartsWith("git-stale-lock-cleared", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("shallow.lock")]
    [InlineData("objects/info/commit-graphs/commit-graph-chain.lock")]
    [InlineData("objects/info/commit-graph.lock")]
    [InlineData("objects/maintenance.lock")]
    public void Server_guard_covers_fetch_and_maintenance_locks(string relative)
    {
        var repo = GitDirectory("fetch-lock-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(repo, ".git", relative);
        PlantLock(path, TimeSpan.FromMinutes(2));

        var result = Guard(new FixedProbe(GitLockOwnership.None)).EnsureWritable(repo);

        Assert.False(File.Exists(path));
        Assert.Equal(path, Assert.Single(result.Cleared).Path);
    }

    [Fact]
    public void Minute_old_lock_held_by_a_writer_that_started_just_after_its_write_time_is_kept()
    {
        // Process start and file times come from different coarse clocks. A
        // writer that seems to start a moment after its lock was written is
        // still a possible holder, now that a one-minute-old lock is probed.
        var repo = GitDirectory("writer-clock-skew");
        var lockPath = Path.Combine(repo, ".git", "index.lock");
        PlantLock(lockPath, TimeSpan.FromMinutes(2));
        var writerStarted = File.GetLastWriteTimeUtc(lockPath) + TimeSpan.FromMilliseconds(500);
        var probe = new GitProcessLockOwnerProbe(
            () => [],
            () => [new GitProcessObservation(4244, "git", repo, "git add -A", writerStarted)]);

        var result = Guard(probe).Sweep(repo);

        Assert.True(File.Exists(lockPath));
        Assert.Equal(GitLockVerdict.KeepOwned, Assert.Single(result.Remaining).Verdict);
    }

    [Theory]
    [InlineData(0, GitLockOwnership.None, GitLockVerdict.Clear)]
    [InlineData(0, GitLockOwnership.Owned, GitLockVerdict.KeepOwned)]
    [InlineData(0, GitLockOwnership.Unknown, GitLockVerdict.KeepOwnerUnknown)]
    [InlineData(-5, GitLockOwnership.None, GitLockVerdict.Clear)]
    [InlineData(30, GitLockOwnership.None, GitLockVerdict.Clear)]
    public void Policy_never_treats_a_lock_left_by_a_killed_command_as_young(
        int ageMinutes, GitLockOwnership ownership, GitLockVerdict expected)
    {
        var verdict = GitStaleLockPolicy.Decide(
            TimeSpan.FromMinutes(ageMinutes), GitStaleLockPolicy.DefaultThreshold, ownership, leftByKilledCommand: true);

        Assert.Equal(expected, verdict);
        Assert.True(GitStaleLockPolicy.NeedsOwnershipProbe(
            TimeSpan.FromMinutes(ageMinutes), GitStaleLockPolicy.DefaultThreshold, leftByKilledCommand: true));
    }

    [Theory]
    [InlineData(-10, false)]
    [InlineData(-1, true)]
    [InlineData(0, true)]
    [InlineData(30, true)]
    [InlineData(61, true)]
    [InlineData(63, false)]
    public void Policy_attributes_to_a_killed_command_only_locks_written_while_it_ran(int writtenAtSecond, bool expected)
    {
        var started = new DateTime(2026, 11, 1, 3, 0, 0, DateTimeKind.Utc);
        var ended = started.AddSeconds(60);

        Assert.Equal(expected, GitStaleLockPolicy.WrittenDuringCommand(started.AddSeconds(writtenAtSecond), started, ended));
    }

    [Theory]
    [InlineData(40, "40s")]
    [InlineData(12 * 60, "12m")]
    [InlineData(36 * 3600 + 43 * 60, "36h43m")]
    [InlineData(-3, "0s")]
    public void Age_is_logged_in_a_compact_token(int seconds, string expected)
        => Assert.Equal(expected, GitStaleLockPolicy.FormatAge(TimeSpan.FromSeconds(seconds)));

    // ---- Guard against a real repository -----------------------------------

    [Theory]
    [InlineData(GitLockOwnership.None, true)]
    [InlineData(GitLockOwnership.Owned, false)]
    [Trait("Category", "MachineBound")]
    public void Boot_sweep_clears_only_unowned_integration_index_lock(
        GitLockOwnership ownership, bool expectedCleared)
    {
        var repo = SeedRepo("boot-integration-" + ownership);
        var slot = Path.Combine(_root, "slot-" + ownership);
        Assert.Equal(0, Git(repo, "worktree", "add", "--detach", slot, "HEAD").Code);
        var scope = GitStaleLockGuard.ResolveScope(slot)!;
        var lockPath = Path.Combine(scope.GitDirectory, "index.lock");
        PlantLock(lockPath, TimeSpan.FromMinutes(2));
        var logger = new CapturingLogger<GitStaleLockGuard>();
        var guard = new GitStaleLockGuard(logger: logger, probe: new FixedProbe(ownership), time: _time);

        Assert.Equal(expectedCleared, guard.ClearStaleIntegrationIndexLock(slot));
        Assert.Equal(!expectedCleared, File.Exists(lockPath));
        if (expectedCleared)
            Assert.Contains(logger.Messages, message => message.Contains("git-stale-integration-index-lock-cleared"));
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public void Stale_index_lock_is_cleared_logged_and_the_write_succeeds()
    {
        var repo = SeedRepo("workspace");
        var lockPath = Path.Combine(repo, ".git", "index.lock");
        PlantLock(lockPath, TimeSpan.FromHours(36));
        Assert.NotEqual(0, Git(repo, "add", "README.md").Code);

        var logger = new CapturingLogger<GitStaleLockGuard>();
        var waits = new List<TimeSpan>();
        var guard = Guard(new FixedProbe(GitLockOwnership.None), logger, waits);

        var result = guard.EnsureWritable(repo);

        Assert.False(File.Exists(lockPath));
        var cleared = Assert.Single(result.Cleared);
        Assert.Equal(lockPath, cleared.Path);
        Assert.Empty(result.Remaining);
        Assert.Empty(waits);
        Assert.Contains(logger.Messages, message =>
            message.StartsWith("git-stale-lock-cleared repo=" + repo, StringComparison.Ordinal)
            && message.Contains("age=36h0m", StringComparison.Ordinal));
        File.AppendAllText(Path.Combine(repo, "README.md"), "more\n");
        Assert.Equal(0, Git(repo, "add", "README.md").Code);
    }

    [Fact]
    public void Lock_replaced_during_ownership_probe_is_kept()
    {
        var repo = GitDirectory("replaced");
        var lockPath = Path.Combine(repo, ".git", "index.lock");
        PlantLock(lockPath, TimeSpan.FromHours(1));
        var replacement = new CallbackProbe(() =>
        {
            File.Delete(lockPath);
            File.WriteAllText(lockPath, "new git writer");
            File.SetLastWriteTimeUtc(lockPath, _time.GetUtcNow().UtcDateTime - TimeSpan.FromHours(1));
        });

        var result = Guard(replacement).EnsureWritable(repo);

        Assert.Equal("new git writer", File.ReadAllText(lockPath));
        Assert.Empty(result.Cleared);
        Assert.True(result.Waited);
        Assert.Equal(GitLockVerdict.KeepOwnerUnknown, Assert.Single(result.Remaining).Verdict);
    }

    [Fact]
    public void Killed_command_lock_written_again_by_its_live_owner_clears_after_exit()
    {
        var repo = GitDirectory("killed-lock-written-again");
        var lockPath = Path.Combine(repo, ".git", "index.lock");
        PlantLock(lockPath, TimeSpan.Zero);
        var written = File.GetLastWriteTimeUtc(lockPath);

        var whileOwned = Guard(new FixedProbe(GitLockOwnership.Owned))
            .ReleaseKilledCommandLocks(repo, written.AddSeconds(-1), written.AddSeconds(1));
        Assert.Equal(GitLockVerdict.KeepOwned, Assert.Single(whileOwned.Remaining).Verdict);

        // Git may write its index to the same lock after the killed command's
        // cleanup observed it. Its metadata changes before that writer exits.
        File.AppendAllText(lockPath, "index bytes");
        var afterExit = Guard(new FixedProbe(GitLockOwnership.None)).Sweep(repo);

        Assert.Contains(afterExit.Cleared, finding => finding.Path == lockPath);
        Assert.False(File.Exists(lockPath));
    }

    [Fact]
    public void Replacement_of_a_killed_command_lock_keeps_the_new_young_file()
    {
        var replacement = Path.Combine(_root, "replacement.lock");
        File.WriteAllText(replacement, "another writer");
        var repo = GitDirectory("killed-lock-replaced");
        var lockPath = Path.Combine(repo, ".git", "index.lock");
        PlantLock(lockPath, TimeSpan.Zero);
        var written = File.GetLastWriteTimeUtc(lockPath);

        var whileOwned = Guard(new FixedProbe(GitLockOwnership.Owned))
            .ReleaseKilledCommandLocks(repo, written.AddSeconds(-1), written.AddSeconds(1));
        Assert.Equal(GitLockVerdict.KeepOwned, Assert.Single(whileOwned.Remaining).Verdict);

        File.Delete(lockPath);
        File.Move(replacement, lockPath);
        File.SetLastWriteTimeUtc(lockPath, written);
        var next = Guard(new FixedProbe(GitLockOwnership.None)).Sweep(repo);

        Assert.Empty(next.Cleared);
        Assert.Equal(GitLockVerdict.KeepYoung, Assert.Single(next.Remaining).Verdict);
        Assert.Equal("another writer", File.ReadAllText(lockPath));
    }

    [Fact]
    public void Unchanged_stale_lock_is_removed_after_ownership_probe()
    {
        var repo = GitDirectory("unchanged");
        var lockPath = Path.Combine(repo, ".git", "index.lock");
        PlantLock(lockPath, TimeSpan.FromHours(1));
        var probe = new CallbackProbe(() => { });

        var result = Guard(probe).Sweep(repo);

        Assert.Equal(1, probe.Calls);
        Assert.False(File.Exists(lockPath));
        Assert.Equal(lockPath, Assert.Single(result.Cleared).Path);
    }

    [Fact]
    public void Fresh_lock_is_respected_after_exactly_one_wait()
    {
        var repo = GitDirectory("fresh");
        var lockPath = Path.Combine(repo, ".git", "index.lock");
        PlantLock(lockPath, TimeSpan.FromSeconds(30));
        var probe = new FixedProbe(GitLockOwnership.None);
        var waits = new List<TimeSpan>();
        var logger = new CapturingLogger<GitStaleLockGuard>();

        var result = Guard(probe, logger, waits).EnsureWritable(repo);

        Assert.True(File.Exists(lockPath));
        Assert.Empty(result.Cleared);
        var kept = Assert.Single(result.Remaining);
        Assert.Equal(GitLockVerdict.KeepYoung, kept.Verdict);
        Assert.True(result.Waited);
        Assert.Single(waits);
        Assert.Equal(0, probe.Calls);
        Assert.Contains(logger.Messages, message =>
            message.StartsWith("git-lock-kept", StringComparison.Ordinal) && message.Contains("reason=young"));
        Assert.DoesNotContain(logger.Messages, message => message.StartsWith("git-stale-lock-cleared", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(GitLockOwnership.Owned, GitLockVerdict.KeepOwned)]
    [InlineData(GitLockOwnership.Unknown, GitLockVerdict.KeepOwnerUnknown)]
    public void Aged_lock_held_or_unprovable_is_kept(GitLockOwnership ownership, GitLockVerdict expected)
    {
        var repo = GitDirectory("owned-" + ownership);
        var lockPath = Path.Combine(repo, ".git", "index.lock");
        PlantLock(lockPath, TimeSpan.FromHours(4));
        var waits = new List<TimeSpan>();

        var result = Guard(new FixedProbe(ownership), NullLogger<GitStaleLockGuard>.Instance, waits).EnsureWritable(repo);

        Assert.True(File.Exists(lockPath));
        Assert.Equal(expected, Assert.Single(result.Remaining).Verdict);
        Assert.Single(waits);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public void Stale_ref_and_packed_refs_locks_are_cleared()
    {
        var repo = SeedRepo("refs");
        var refLock = Path.Combine(repo, ".git", "refs", "heads", "main.lock");
        var packedLock = Path.Combine(repo, ".git", "packed-refs.lock");
        PlantLock(refLock, TimeSpan.FromHours(1));
        PlantLock(packedLock, TimeSpan.FromHours(1));

        var result = Guard(new FixedProbe(GitLockOwnership.None)).EnsureWritable(repo);

        Assert.False(File.Exists(refLock));
        Assert.False(File.Exists(packedLock));
        Assert.Equal(2, result.Cleared.Count);
        File.AppendAllText(Path.Combine(repo, "README.md"), "commit after ref lock\n");
        Assert.Equal(0, Git(repo, "commit", "-q", "-am", "after").Code);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public void Linked_worktree_private_index_lock_is_cleared_through_the_worktree_path()
    {
        var repo = SeedRepo("dev");
        var worktree = Path.Combine(_root, "dev-7cad6883");
        Assert.Equal(0, Git(repo, "worktree", "add", "-q", "--detach", worktree).Code);
        var scope = GitStaleLockGuard.ResolveScope(worktree);
        Assert.NotNull(scope);
        Assert.Equal(Path.GetFullPath(Path.Combine(repo, ".git")), scope.CommonDirectory);
        var lockPath = Path.Combine(scope.GitDirectory, "index.lock");
        PlantLock(lockPath, TimeSpan.FromHours(92));

        var result = Guard(new FixedProbe(GitLockOwnership.None)).EnsureWritable(worktree);

        Assert.Equal(lockPath, Assert.Single(result.Cleared).Path);
        Assert.Equal(0, Git(worktree, "reset", "--hard", "-q").Code);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Gate_worktree_clears_private_locks_without_touching_project_checkout_index()
    {
        var repo = SeedRepo("gate-source");
        var worktree = Path.Combine(_root, "gate-worktree");
        Assert.Equal(0, Git(repo, "worktree", "add", "-q", "--detach", worktree).Code);
        var scope = GitStaleLockGuard.ResolveScope(worktree)!;
        var gateIndexLock = Path.Combine(scope.GitDirectory, "index.lock");
        var gateHeadLock = Path.Combine(scope.GitDirectory, "HEAD.lock");
        var sourceIndexLock = Path.Combine(repo, ".git", "index.lock");
        var sourceHeadLock = Path.Combine(repo, ".git", "HEAD.lock");
        PlantLock(gateIndexLock, TimeSpan.FromHours(2));
        PlantLock(gateHeadLock, TimeSpan.FromHours(2));
        PlantLock(sourceIndexLock, TimeSpan.FromHours(2));
        PlantLock(sourceHeadLock, TimeSpan.FromHours(2));
        var runner = new BuildTestGateRunner(
            NullLogger<BuildTestGateRunner>.Instance,
            staleLocks: Guard(new FixedProbe(GitLockOwnership.None)));

        var result = await runner.EnsureGateWorkspaceWritableAsync(worktree, CancellationToken.None);

        Assert.Equal(2, result.Cleared.Count);
        Assert.False(File.Exists(gateIndexLock));
        Assert.False(File.Exists(gateHeadLock));
        Assert.True(File.Exists(sourceIndexLock));
        Assert.True(File.Exists(sourceHeadLock));
        Assert.Equal(0, Git(worktree, "reset", "--hard", "-q").Code);
    }

    [Fact]
    public void Shared_refs_surface_never_touches_the_checkout_index()
    {
        var repo = GitDirectory("project-checkout");
        var indexLock = Path.Combine(repo, ".git", "index.lock");
        var refLock = Path.Combine(repo, ".git", "refs", "heads", "main.lock");
        PlantLock(indexLock, TimeSpan.FromHours(3));
        PlantLock(refLock, TimeSpan.FromHours(3));

        var result = Guard(new FixedProbe(GitLockOwnership.None))
            .EnsureWritable(repo, GitLockSurface.SharedRefs);

        Assert.True(File.Exists(indexLock));
        Assert.False(File.Exists(refLock));
        Assert.Equal(refLock, Assert.Single(result.Cleared).Path);
    }

    [Fact]
    public void Not_a_repository_is_a_clean_no_op()
    {
        var plain = Path.Combine(_root, "plain");
        Directory.CreateDirectory(plain);
        var probe = new FixedProbe(GitLockOwnership.None);

        var result = Guard(probe).EnsureWritable(plain);

        Assert.Empty(result.Cleared);
        Assert.Empty(result.Remaining);
        Assert.Equal(0, probe.Calls);
    }

    [Fact]
    public void Threshold_is_configurable()
    {
        var repo = GitDirectory("threshold");
        var lockPath = Path.Combine(repo, ".git", "index.lock");
        PlantLock(lockPath, TimeSpan.FromMinutes(3));
        GitStaleLockGuard Configured(string minutes) => new(
            new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["GitStaleLocks:ThresholdMinutes"] = minutes })
                .Build(),
            null, new FixedProbe(GitLockOwnership.None), _time, _ => { });

        var patient = Configured("5");
        patient.EnsureWritable(repo);
        Assert.Equal(TimeSpan.FromMinutes(5), patient.Threshold);
        Assert.True(File.Exists(lockPath));

        var guard = Configured("2");
        guard.EnsureWritable(repo);
        Assert.Equal(TimeSpan.FromMinutes(2), guard.Threshold);
        Assert.False(File.Exists(lockPath));
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public void Workspace_evidence_commit_succeeds_through_a_stale_index_lock()
    {
        var repo = SeedRepo("evidence");
        var watchPath = Path.Combine(repo, "projects", "demo");
        Directory.CreateDirectory(Path.Combine(watchPath, "progress", "ASS-1"));
        File.WriteAllText(Path.Combine(watchPath, "progress", "ASS-1", "run.md"), "evidence\n");
        var lockPath = Path.Combine(repo, ".git", "index.lock");
        PlantLock(lockPath, TimeSpan.FromHours(36));
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["WorkspaceEvidence:IndexLockRetryBackoffMs"] = "0" })
            .Build();
        var commit = new WorkspaceArtifactCommitService(
            config,
            NullLogger<WorkspaceArtifactCommitService>.Instance,
            pushQueue: null,
            staleLocks: Guard(new FixedProbe(GitLockOwnership.None)));

        var result = commit.TryCommitEvidence(repo, [watchPath], [], "evidence: 1 transition\n");

        Assert.True(result.DidCommit, result.Error);
        Assert.False(File.Exists(lockPath));
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public void Workspace_evidence_commit_still_fails_on_a_fresh_lock()
    {
        var repo = SeedRepo("evidence-fresh");
        var watchPath = Path.Combine(repo, "projects", "demo");
        Directory.CreateDirectory(watchPath);
        File.WriteAllText(Path.Combine(watchPath, "run.md"), "evidence\n");
        var lockPath = Path.Combine(repo, ".git", "index.lock");
        PlantLock(lockPath, TimeSpan.FromSeconds(30));
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["WorkspaceEvidence:IndexLockRetryAttempts"] = "1",
            })
            .Build();
        var commit = new WorkspaceArtifactCommitService(
            config,
            NullLogger<WorkspaceArtifactCommitService>.Instance,
            pushQueue: null,
            staleLocks: Guard(new FixedProbe(GitLockOwnership.None)));

        var result = commit.TryCommitEvidence(repo, [watchPath], [], "evidence: 1 transition\n");

        Assert.False(result.Success);
        Assert.StartsWith("git-add:", result.Error);
        Assert.Contains("index.lock", result.Error);
        Assert.True(File.Exists(lockPath));
    }

    // ---- Ownership probe ----------------------------------------------------

    [Fact]
    public void Probe_reports_owned_for_a_live_server_child_in_the_repository()
    {
        var scope = new GitLockScope("/srv/workspace", "/srv/workspace/.git", "/srv/workspace/.git");
        var probe = new GitProcessLockOwnerProbe(() => ["/srv/workspace/projects"], () => []);

        Assert.Equal(GitLockOwnership.Owned, probe.Probe(scope, DateTime.MaxValue));
    }

    [Fact]
    public void Probe_rules_out_a_server_child_that_started_after_the_lock_was_written()
    {
        var scope = new GitLockScope("/srv/workspace", "/srv/workspace/.git", "/srv/workspace/.git");
        var lockWritten = new DateTime(2026, 11, 1, 3, 0, 0, DateTimeKind.Utc);
        GitProcessLockOwnerProbe Probe(DateTime? childStarted) => GitProcessLockOwnerProbe.WithServerChildren(
            () => [new GitServerChild("/srv/workspace/projects", childStarted)], () => []);

        Assert.Equal(GitLockOwnership.None, Probe(lockWritten.AddSeconds(1)).Probe(scope, lockWritten));
        Assert.Equal(GitLockOwnership.Owned, Probe(lockWritten.AddSeconds(-1)).Probe(scope, lockWritten));
        Assert.Equal(GitLockOwnership.Owned, Probe(null).Probe(scope, lockWritten));
        Assert.Equal(
            new[] { GitLockOwnership.Owned, GitLockOwnership.None },
            Probe(lockWritten).ProbeMany(scope, [lockWritten.AddSeconds(5), lockWritten.AddSeconds(-5)]));
    }

    [Fact]
    public void Server_child_registry_records_when_a_child_started()
    {
        var cwd = Path.Combine(_root, "timed-" + Guid.NewGuid().ToString("N"));
        using (GitChildProcessRegistry.Track(cwd))
        {
            var child = Assert.Single(GitChildProcessRegistry.Children(), item => item.WorkingDirectory == cwd);
            Assert.Equal(DateTimeKind.Utc, child.StartedAtUtc!.Value.Kind);
        }
        Assert.DoesNotContain(GitChildProcessRegistry.Children(), item => item.WorkingDirectory == cwd);
    }

    [Fact]
    public void Probe_ignores_git_processes_elsewhere_and_reports_unknown_without_an_inventory()
    {
        var scope = new GitLockScope("/srv/workspace", "/srv/workspace/.git", "/srv/workspace/.git");
        var elsewhere = new GitProcessLockOwnerProbe(
            () => ["/srv/workspace-other"],
            () => [new GitProcessObservation(7, "git", "/srv/workspace-other", "git status")]);
        var unreadable = new GitProcessLockOwnerProbe(() => [], () => null);

        Assert.Equal(GitLockOwnership.None, elsewhere.Probe(scope, DateTime.MaxValue));
        Assert.Equal(GitLockOwnership.Unknown, unreadable.Probe(scope, DateTime.MaxValue));
    }

    [Theory]
    [InlineData("comm")]
    [InlineData("cwd")]
    [InlineData("cmdline")]
    public void Unreadable_live_linux_process_keeps_a_stale_lock(string unreadableEntry)
    {
        var repo = GitDirectory("unreadable-" + unreadableEntry);
        var lockPath = Path.Combine(repo, ".git", "index.lock");
        PlantLock(lockPath, TimeSpan.FromHours(1));
        var procRoot = Path.Combine(_root, "proc-" + unreadableEntry);
        Directory.CreateDirectory(Path.Combine(procRoot, "424242"));
        var probe = new GitProcessLockOwnerProbe(
            () => [],
            () => GitProcessLockOwnerProbe.ReadLinuxInventory(
                procRoot,
                path => Path.GetFileName(path) == unreadableEntry
                    ? throw new UnauthorizedAccessException("proc entry unreadable")
                    : Path.GetFileName(path) == "comm" ? "git" : "git add",
                path => Path.GetFileName(path) == unreadableEntry
                    ? throw new IOException("proc symlink unreadable")
                    : repo));

        Assert.Equal(GitLockOwnership.Unknown, probe.Probe(GitStaleLockGuard.ResolveScope(repo)!, File.GetLastWriteTimeUtc(lockPath)));
        var result = Guard(probe).EnsureWritable(repo);

        Assert.True(File.Exists(lockPath));
        Assert.Empty(result.Cleared);
        Assert.Equal(GitLockVerdict.KeepOwnerUnknown, Assert.Single(result.Remaining).Verdict);
    }

    [Fact]
    public void Linux_inventory_skips_a_process_that_vanished_during_inspection()
    {
        var procRoot = Path.Combine(_root, "vanished-proc");
        var entry = Path.Combine(procRoot, (int.MaxValue - 1).ToString());
        Directory.CreateDirectory(entry);

        var inventory = GitProcessLockOwnerProbe.ReadLinuxInventory(
            procRoot,
            _ =>
            {
                Directory.Delete(entry);
                throw new IOException("process exited");
            },
            _ => throw new InvalidOperationException("cwd must not be read"));

        Assert.NotNull(inventory);
        Assert.Empty(inventory);
    }

    [Fact]
    public void Linux_inventory_retains_command_when_cwd_is_unreadable()
    {
        var procRoot = Path.Combine(_root, "fsmonitor-proc");
        Directory.CreateDirectory(Path.Combine(procRoot, "424242"));
        var inventory = GitProcessLockOwnerProbe.ReadLinuxInventory(
            procRoot,
            path => Path.GetFileName(path) switch
            {
                "comm" => "git",
                "cmdline" => "git\0fsmonitor--daemon\0run\0--detach\0",
                _ => "unavailable",
            },
            _ => throw new UnauthorizedAccessException("cwd unreadable"));
        var scope = new GitLockScope("/srv/workspace", "/srv/workspace/.git", "/srv/workspace/.git");

        Assert.NotNull(inventory);
        Assert.Equal(GitLockOwnership.None,
            new GitProcessLockOwnerProbe(() => [], () => inventory).Probe(scope, DateTime.MaxValue));
    }

    [Fact]
    public void Probe_matches_a_windows_git_command_line_and_keeps_unresolved_processes()
    {
        var inventory = GitProcessLockOwnerProbe.ParseWindowsInventory(
            "[{\"ProcessId\":4242,\"Name\":\"git.exe\",\"CommandLine\":\"git.exe -C C:\\\\Projects\\\\agent-taskboard-workspace add -A\"}," +
            "{\"ProcessId\":4243,\"Name\":\"git.exe\",\"CommandLine\":null}]");
        var paths = new[] { "C:/Projects/agent-taskboard-workspace" };

        Assert.Equal(2, inventory.Count);
        Assert.True(GitProcessLockOwnerProbe.IsTiedTo(inventory[0], paths));
        var scope = new GitLockScope(paths[0], paths[0] + "/.git", paths[0] + "/.git");
        Assert.Equal(GitLockOwnership.Unknown,
            new GitProcessLockOwnerProbe(() => [], () => [inventory[1]]).Probe(scope, DateTime.MaxValue));
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public void Linked_worktree_scope_names_the_main_checkout_and_sibling_worktrees()
    {
        var repo = SeedRepo("shared-store");
        var gate = Path.Combine(_root, "shared-store-gate");
        var sibling = Path.Combine(_root, "shared-store-sibling");
        Assert.Equal(0, Git(repo, "worktree", "add", "-q", "--detach", gate).Code);
        Assert.Equal(0, Git(repo, "worktree", "add", "-q", "--detach", sibling).Code);

        var gateScope = GitStaleLockGuard.ResolveScope(gate)!;
        var mainScope = GitStaleLockGuard.ResolveScope(repo)!;

        Assert.True(gateScope.SharedWorkTreesComplete);
        Assert.Contains(Path.GetFullPath(repo), gateScope.SharedWorkTrees!);
        Assert.Contains(Path.GetFullPath(sibling), gateScope.SharedWorkTrees!);
        Assert.DoesNotContain(Path.GetFullPath(gate), gateScope.SharedWorkTrees!);
        Assert.True(mainScope.SharedWorkTreesComplete);
        Assert.Contains(Path.GetFullPath(gate), mainScope.SharedWorkTrees!);
        Assert.Contains(Path.GetFullPath(sibling), mainScope.SharedWorkTrees!);
    }

    [Fact]
    public void Git_running_from_the_main_checkout_keeps_a_linked_worktree_shared_ref_lock()
    {
        var repo = GitDirectory("main-owner");
        var gate = RegisterWorktree(repo, "main-owner-gate");
        var refLock = Path.Combine(repo, ".git", "refs", "heads", "main.lock");
        PlantLock(refLock, TimeSpan.FromHours(1));
        // `git update-ref` started in the main checkout: the cwd is the main
        // root and the command line names no path of the gate worktree.
        var probe = new GitProcessLockOwnerProbe(
            () => [],
            () => [new GitProcessObservation(8100, "git", Path.GetFullPath(repo), "git update-ref refs/heads/main HEAD")]);

        var result = Guard(probe).EnsureWritable(gate, GitLockSurface.SharedRefs);

        Assert.True(File.Exists(refLock));
        Assert.Empty(result.Cleared);
        Assert.Equal(GitLockVerdict.KeepOwned, Assert.Single(result.Remaining).Verdict);
    }

    [Fact]
    public void Git_running_from_a_sibling_worktree_keeps_the_main_checkout_ref_lock()
    {
        var repo = GitDirectory("sibling-owner");
        var sibling = RegisterWorktree(repo, "sibling-owner-wt");
        var refLock = Path.Combine(repo, ".git", "refs", "heads", "main.lock");
        PlantLock(refLock, TimeSpan.FromHours(1));
        var probe = new GitProcessLockOwnerProbe(
            () => [],
            () => [new GitProcessObservation(8101, "git", Path.GetFullPath(sibling), "git commit -m x")]);

        var result = Guard(probe).EnsureWritable(repo, GitLockSurface.SharedRefs);

        Assert.True(File.Exists(refLock));
        Assert.Empty(result.Cleared);
    }

    [Fact]
    public void Unreadable_linked_worktree_registration_leaves_ownership_unknown()
    {
        var repo = GitDirectory("broken-registry");
        var gate = RegisterWorktree(repo, "broken-registry-gate");
        // A registration whose gitdir pointer is missing hides where that
        // worktree lives, so a git process there cannot be ruled out.
        Directory.CreateDirectory(Path.Combine(repo, ".git", "worktrees", "orphan"));
        var refLock = Path.Combine(repo, ".git", "refs", "heads", "main.lock");
        PlantLock(refLock, TimeSpan.FromHours(1));
        var probe = new GitProcessLockOwnerProbe(() => [], () => []);

        var scope = GitStaleLockGuard.ResolveScope(gate)!;
        var result = Guard(probe).EnsureWritable(gate, GitLockSurface.SharedRefs);

        Assert.False(scope.SharedWorkTreesComplete);
        Assert.Equal(GitLockOwnership.Unknown, probe.Probe(scope, DateTime.MaxValue));
        Assert.True(File.Exists(refLock));
        Assert.Equal(GitLockVerdict.KeepOwnerUnknown, Assert.Single(result.Remaining).Verdict);
    }

    [Fact]
    public void Git_in_an_unrelated_directory_still_lets_a_linked_worktree_lock_clear()
    {
        var repo = GitDirectory("unrelated-owner");
        var gate = RegisterWorktree(repo, "unrelated-owner-gate");
        var refLock = Path.Combine(repo, ".git", "refs", "heads", "main.lock");
        PlantLock(refLock, TimeSpan.FromHours(1));
        var probe = new GitProcessLockOwnerProbe(
            () => [],
            () => [new GitProcessObservation(8102, "git", Path.Combine(_root, "elsewhere"), "git status")]);

        var result = Guard(probe).EnsureWritable(gate, GitLockSurface.SharedRefs);

        Assert.False(File.Exists(refLock));
        Assert.Equal(refLock, Assert.Single(result.Cleared).Path);
    }

    [Fact]
    public void Windows_git_process_without_a_repository_path_keeps_a_stale_lock()
    {
        var repo = GitDirectory("windows-unresolved-owner");
        var lockPath = Path.Combine(repo, ".git", "index.lock");
        PlantLock(lockPath, TimeSpan.FromHours(1));
        var inventory = GitProcessLockOwnerProbe.ParseWindowsInventory(
            "{\"ProcessId\":4243,\"Name\":\"git.exe\",\"CommandLine\":\"git.exe add -A\"}");
        var probe = new GitProcessLockOwnerProbe(() => [], () => inventory);

        Assert.Equal(GitLockOwnership.Unknown, probe.Probe(GitStaleLockGuard.ResolveScope(repo)!, File.GetLastWriteTimeUtc(lockPath)));
        var result = Guard(probe).EnsureWritable(repo);

        Assert.True(File.Exists(lockPath));
        Assert.Empty(result.Cleared);
        Assert.Equal(GitLockVerdict.KeepOwnerUnknown, Assert.Single(result.Remaining).Verdict);
    }

    [Theory]
    [InlineData("git.exe fsmonitor--daemon run --detach", -120, GitLockOwnership.None, false)]
    [InlineData("git.exe rev-list --all", 1, GitLockOwnership.None, false)]
    [InlineData("git.exe add -A", -1, GitLockOwnership.Unknown, true)]
    public void Probe_excludes_processes_that_cannot_hold_the_stale_index_lock(
        string commandLine, int startedMinutesFromLock, GitLockOwnership expected, bool kept)
    {
        var repo = GitDirectory("process-age-" + startedMinutesFromLock);
        var lockPath = Path.Combine(repo, ".git", "index.lock");
        PlantLock(lockPath, TimeSpan.FromHours(1));
        var lockTime = File.GetLastWriteTimeUtc(lockPath);
        var probe = new GitProcessLockOwnerProbe(
            () => [],
            () => [new GitProcessObservation(4243, "git.exe", null, commandLine,
                lockTime.AddMinutes(startedMinutesFromLock))]);

        Assert.Equal(expected, probe.Probe(GitStaleLockGuard.ResolveScope(repo)!, lockTime));
        var result = Guard(probe).EnsureWritable(repo);

        Assert.Equal(kept, File.Exists(lockPath));
        if (kept)
        {
            Assert.Empty(result.Cleared);
            Assert.Equal(GitLockVerdict.KeepOwnerUnknown, Assert.Single(result.Remaining).Verdict);
        }
        else
        {
            Assert.Empty(result.Remaining);
            Assert.Equal(GitLockVerdict.Clear, Assert.Single(result.Cleared).Verdict);
        }
    }

    [Fact]
    public void Windows_inventory_reads_creation_date_for_process_age()
    {
        var inventory = GitProcessLockOwnerProbe.ParseWindowsInventory(
            "{\"ProcessId\":4243,\"Name\":\"git.exe\",\"CommandLine\":\"git.exe add -A\"," +
            "\"CreationDate\":\"2026-10-10T22:05:00+00:00\"}");

        Assert.Equal(new DateTime(2026, 10, 10, 22, 5, 0, DateTimeKind.Utc), Assert.Single(inventory).StartedAtUtc);
    }

    [Fact]
    public void Windows_inventory_accepts_powershell_51_creation_date()
    {
        var lockTime = new DateTime(2026, 10, 10, 22, 4, 6, DateTimeKind.Utc);
        var json = "{\"ProcessId\":4243,\"Name\":\"git.exe\",\"CommandLine\":\"git.exe rev-list --all\"," +
            "\"CreationDate\":\"/Date(1791669900000)/\"}";
        var inventory = GitProcessLockOwnerProbe.ParseWindowsInventory(json);
        var scope = new GitLockScope("C:/Projects/workspace", "C:/Projects/workspace/.git", "C:/Projects/workspace/.git");

        Assert.Equal(new DateTime(2026, 10, 10, 22, 5, 0, DateTimeKind.Utc), Assert.Single(inventory).StartedAtUtc);
        Assert.Equal(GitLockOwnership.None,
            new GitProcessLockOwnerProbe(() => [], () => inventory).Probe(scope, lockTime));
    }

    [Fact]
    public void One_inventory_distinguishes_locks_by_their_write_time()
    {
        var repo = GitDirectory("one-inventory");
        var indexLock = Path.Combine(repo, ".git", "index.lock");
        var packedLock = Path.Combine(repo, ".git", "packed-refs.lock");
        PlantLock(indexLock, TimeSpan.FromHours(2));
        PlantLock(packedLock, TimeSpan.FromHours(1));
        var processStart = _time.GetUtcNow().UtcDateTime - TimeSpan.FromMinutes(90);
        var scans = 0;
        var probe = new GitProcessLockOwnerProbe(
            () => [],
            () =>
            {
                scans++;
                return [new GitProcessObservation(4243, "git.exe", null, "git.exe add -A", processStart)];
            });

        var result = Guard(probe).Sweep(repo);

        Assert.Equal(1, scans);
        Assert.False(File.Exists(indexLock));
        Assert.True(File.Exists(packedLock));
        Assert.Equal(indexLock, Assert.Single(result.Cleared).Path);
        Assert.Equal(packedLock, Assert.Single(result.Remaining).Path);
    }

    [SkippableFact]
    public void Linux_inventory_reads_process_start_from_proc_stat()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "Linux process times use /proc/stat ticks");
        var fields = Enumerable.Repeat("0", 20).ToArray();
        fields[0] = "S";
        var now = new DateTime(2026, 10, 10, 22, 0, 0, DateTimeKind.Utc);

        var started = GitProcessLockOwnerProbe.ParseLinuxStartTime(
            "4243 (git worker) " + string.Join(' ', fields), "3600.00 100.00", now);

        Assert.Equal(now.AddHours(-1), started);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Process_inventory_times_out_when_stdout_remains_open()
    {
        // A probe that waits for EOF instead of timing out would return the marker.
        var start = ShellProcess(OperatingSystem.IsWindows()
            ? "Start-Sleep -Seconds 30; Write-Output inventory-completed"
            : "sleep 30; printf inventory-completed");
        var clock = Stopwatch.StartNew();

        var output = await Task.Run(() => GitProcessLockOwnerProbe.ReadProcessOutput(start, TimeSpan.FromMilliseconds(250)))
            .WaitAsync(TimeSpan.FromMinutes(1));

        _output.WriteLine($"Process inventory returned after {clock.Elapsed}.");
        Assert.Null(output);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public void Process_inventory_returns_output_after_successful_exit()
    {
        var start = ShellProcess(OperatingSystem.IsWindows()
            ? "Write-Output inventory-ok"
            : "printf inventory-ok");

        var output = GitProcessLockOwnerProbe.ReadProcessOutput(start, TimeSpan.FromSeconds(10));

        Assert.Equal("inventory-ok", output?.Trim());
    }

    private static ProcessStartInfo ShellProcess(string command)
    {
        var start = new ProcessStartInfo(OperatingSystem.IsWindows() ? "powershell.exe" : "/bin/sh")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        if (OperatingSystem.IsWindows())
        {
            start.ArgumentList.Add("-NoProfile");
            start.ArgumentList.Add("-NonInteractive");
            start.ArgumentList.Add("-Command");
        }
        else
        {
            start.ArgumentList.Add("-c");
        }
        start.ArgumentList.Add(command);
        return start;
    }

    [SkippableFact]
    [Trait("Category", "MachineBound")]
    public async Task Probe_sees_a_running_git_process_whose_cwd_is_the_repository_on_linux()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "the /proc inventory is Linux-only");
        var repo = SeedRepo("live-git");
        var scope = GitStaleLockGuard.ResolveScope(repo)!;
        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = repo,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("hash-object");
        psi.ArgumentList.Add("--stdin");
        using var drain = new CancellationTokenSource();
        using var blocked = Process.Start(psi)!;
        var stdout = blocked.StandardOutput.ReadToEndAsync(drain.Token);
        try
        {
            // Started by the test, not through GitNetworkProcessRunner, so it is
            // not in GitChildProcessRegistry: only the /proc inventory can see
            // it - the path for an external or orphaned git process.
            var probe = new GitProcessLockOwnerProbe();
            var clock = Stopwatch.StartNew();
            var ownership = probe.Probe(scope, DateTime.MaxValue);
            while (ownership != GitLockOwnership.Owned && clock.Elapsed < TimeSpan.FromSeconds(5))
            {
                Thread.Sleep(50);
                ownership = probe.Probe(scope, DateTime.MaxValue);
            }
            Assert.Equal(GitLockOwnership.Owned, ownership);
        }
        finally
        {
            drain.CancelAfter(TimeSpan.FromSeconds(15));
            try
            {
                try
                {
                    blocked.StandardInput.Close();
                }
                finally
                {
                    if (!blocked.WaitForExit(5_000))
                    {
                        try { blocked.Kill(entireProcessTree: true); }
                        catch (InvalidOperationException) when (blocked.HasExited) { }
                        await blocked.WaitForExitAsync(drain.Token);
                    }
                }
            }
            finally
            {
                await stdout;
            }
        }
    }

    [Fact]
    public void Server_child_registry_tracks_working_directories_for_the_process_lifetime()
    {
        var cwd = Path.Combine(_root, "tracked-" + Guid.NewGuid().ToString("N"));
        using (GitChildProcessRegistry.Track(cwd))
        {
            Assert.Contains(cwd, GitChildProcessRegistry.WorkingDirectories());
        }
        Assert.DoesNotContain(cwd, GitChildProcessRegistry.WorkingDirectories());
    }

    // ---- helpers ------------------------------------------------------------

    private GitStaleLockGuard Guard(
        IGitLockOwnerProbe probe,
        ILogger<GitStaleLockGuard>? logger = null,
        List<TimeSpan>? waits = null)
        => new(configuration: null, logger, probe, time: _time, wait: span => waits?.Add(span));

    private void PlantLock(string path, TimeSpan age)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, []);
        File.SetLastWriteTimeUtc(path, _time.GetUtcNow().UtcDateTime - age);
    }

    private string GitDirectory(string name)
    {
        var repo = Path.Combine(_root, name);
        Directory.CreateDirectory(Path.Combine(repo, ".git"));
        return repo;
    }

    private string RegisterWorktree(string repo, string name)
    {
        var path = Path.Combine(_root, name);
        Directory.CreateDirectory(path);
        var registration = Path.Combine(repo, ".git", "worktrees", name);
        Directory.CreateDirectory(registration);
        var pointer = Path.Combine(path, ".git");
        File.WriteAllText(pointer, $"gitdir: {registration}\n");
        File.WriteAllText(Path.Combine(registration, "gitdir"), pointer + "\n");
        File.WriteAllText(Path.Combine(registration, "commondir"), "../..\n");
        return path;
    }

    private string SeedRepo(string name)
    {
        var repo = Path.Combine(_root, name);
        Directory.CreateDirectory(repo);
        Assert.Equal(0, Git(repo, "init", "-q", "-b", "main").Code);
        Git(repo, "config", "user.name", "test");
        Git(repo, "config", "user.email", "test@example.com");
        File.WriteAllText(Path.Combine(repo, "README.md"), "seed\n");
        Git(repo, "add", "README.md");
        Assert.Equal(0, Git(repo, "commit", "-q", "-m", "seed").Code);
        return repo;
    }

    private static (string Out, string Err, int Code) Git(string cwd, params string[] args)
    {
        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = cwd,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        var result = GitProcessBoundary.Run(psi, timeout: TimeSpan.FromSeconds(15));
        Assert.True(result.FailureKind == GitProcessFailureKind.None, result.StandardError);
        return (result.StandardOutput, result.StandardError, result.ExitCode);
    }

    private sealed class FixedProbe(GitLockOwnership ownership) : IGitLockOwnerProbe
    {
        public int Calls { get; private set; }

        public GitLockOwnership Probe(GitLockScope scope, DateTime lockLastWriteTimeUtc)
        {
            Calls++;
            return ownership;
        }
    }

    private sealed class CallbackProbe(Action callback) : IGitLockOwnerProbe
    {
        public int Calls { get; private set; }

        public GitLockOwnership Probe(GitLockScope scope, DateTime lockLastWriteTimeUtc)
        {
            Calls++;
            callback();
            return GitLockOwnership.None;
        }
    }

    internal sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (Messages) Messages.Add(formatter(state, exception));
        }
    }
}
