using AgentStudio.Gates;
using AgentStudio.Git;
using AgentStudio.Projects;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-5412: the search for empty object files runs at every call, the full
/// <c>git fsck</c> only for a reason (process start, empty file, Git error,
/// remaining damage, six hours). After a failed repair the next one waits.
/// </summary>
public sealed class CheckoutIntegrityScheduleTests : IDisposable
{
    private readonly GitServiceTestBuilder _builder = new();
    private readonly FakeTimeProvider _clock = new(DateTimeOffset.Parse("2026-12-27T08:00:00Z"));
    private readonly RecordingLogger _log = new();

    public void Dispose() => _builder.Dispose();

    [Theory]
    // No reason: a covered success younger than six hours.
    [InlineData(false, false, 0, false, null)]
    [InlineData(false, false, 21_599, false, null)]
    // Each reason alone.
    [InlineData(false, false, 21_600, false, "interval")]
    [InlineData(false, false, 0, true, "git-error")]
    [InlineData(false, false, null, false, "process-start")]
    [InlineData(false, true, 0, false, "remaining-damage")]
    [InlineData(true, false, 0, false, "empty-objects")]
    // The logged reason when several hold at once.
    [InlineData(false, false, 21_600, true, "git-error")]
    [InlineData(false, false, null, true, "process-start")]
    [InlineData(false, true, null, true, "remaining-damage")]
    [InlineData(true, true, null, true, "empty-objects")]
    public void Full_check_reason_follows_from_the_facts(
        bool emptyObjects, bool damaged, int? secondsSinceSuccess, bool damageReported, string? expected)
        => Assert.Equal(expected, CheckoutIntegritySchedule.FullCheckReason(emptyObjects, damaged,
            secondsSinceSuccess is { } seconds ? TimeSpan.FromSeconds(seconds) : null, damageReported));

    [Fact]
    public void Healthy_repository_is_fully_checked_once_in_sixty_sweeps_and_again_after_six_hours()
    {
        var repo = _builder.CreateRepository();
        var git = Build(_ => ScriptedGitCommandTransport.Ok());

        for (var minute = 0; minute < 60; minute++)
        {
            Assert.Null(git.RepairCheckoutIntegrity(repo));
            _clock.Advance(TimeSpan.FromMinutes(1));
        }
        Assert.Equal(1, FullChecks);

        _clock.Advance(TimeSpan.FromHours(5) - TimeSpan.FromSeconds(1));
        Assert.Null(git.RepairCheckoutIntegrity(repo));
        Assert.Equal(1, FullChecks);
        _clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Null(git.RepairCheckoutIntegrity(repo));
        Assert.Equal(2, FullChecks);

        var common = Path.Combine(repo, ".git");
        Assert.Equal(
        [
            $"checkout-full-check repository={common} reason=process-start durationMs=0 result=passed command=none object=none",
            $"checkout-full-check repository={common} reason=interval durationMs=0 result=passed command=none object=none",
        ], _log.FullChecks);
    }

    [Fact]
    public async Task Empty_object_between_two_sweeps_is_found_and_repaired_by_the_next_sweep()
    {
        var repo = RepositoryWithOrigin("empty");
        var git = Build();
        var follower = Follower(git);
        await follower.FollowAsync("Project", repo, "main", CancellationToken.None);
        await follower.FollowAsync("Project", repo, "main", CancellationToken.None);
        Assert.Equal(1, FullChecks);

        var blob = GitServiceTestBuilder.RunFixtureGit(repo, "rev-parse", "HEAD:README.md").Trim();
        var file = ObjectFile(repo, blob);
        File.Delete(file);
        File.WriteAllBytes(file, []);
        _clock.Advance(TimeSpan.FromMinutes(1));
        await follower.FollowAsync("Project", repo, "main", CancellationToken.None);

        Assert.Empty(follower.Warnings());
        Assert.Equal("seed", GitServiceTestBuilder.RunFixtureGit(repo, "cat-file", "blob", blob));
        Assert.Single(Directory.GetFiles(Path.Combine(repo, ".git", "studio-damaged-objects")));
        Assert.Equal(["process-start", "empty-objects", "after-repair"], _log.Reasons);

        await follower.FollowAsync("Project", repo, "main", CancellationToken.None);
        Assert.Equal(3, FullChecks);
    }

    [Fact]
    public void Git_error_leads_to_a_full_check_of_that_repository_only()
    {
        var damaged = RepositoryWithOrigin("damaged");
        var other = _builder.CreateRepository("other");
        var git = Build();
        Assert.Null(git.RepairCheckoutIntegrity(damaged));
        Assert.Null(git.RepairCheckoutIntegrity(other));

        var blob = GitServiceTestBuilder.RunFixtureGit(damaged, "rev-parse", "HEAD:README.md").Trim();
        File.Delete(ObjectFile(damaged, blob));
        // A missing file is not an empty one, so nothing is noticed yet.
        Assert.Null(git.RepairCheckoutIntegrity(damaged));
        Assert.Equal(2, FullChecks);

        // Any backend command counts, also from a subdirectory of the checkout.
        var subdirectory = Directory.CreateDirectory(Path.Combine(damaged, "docs")).FullName;
        var error = Assert.Throws<InvalidOperationException>(() =>
            GitServiceTestBuilder.RunFixtureGit(subdirectory, "rev-list", "--objects", "HEAD"));
        Assert.Contains("missing blob", error.Message);

        Assert.Null(git.RepairCheckoutIntegrity(other));
        Assert.Equal(2, FullChecks);
        Assert.Null(git.RepairCheckoutIntegrity(damaged));
        Assert.Equal(["process-start", "process-start", "git-error", "after-repair"], _log.Reasons);
        Assert.Equal("seed", GitServiceTestBuilder.RunFixtureGit(damaged, "cat-file", "blob", blob));

        Assert.Null(git.RepairCheckoutIntegrity(damaged));
        Assert.Equal(4, FullChecks);
    }

    [Fact]
    public void Git_error_of_a_command_with_an_explicit_git_directory_counts()
    {
        var repo = _builder.CreateRepository();
        var git = Build(_ => ScriptedGitCommandTransport.Ok());
        Assert.Null(git.RepairCheckoutIntegrity(repo));

        Assert.Throws<InvalidOperationException>(() => GitServiceTestBuilder.RunFixtureGit(
            Path.GetTempPath(), "--git-dir=" + Path.Combine(repo, ".git"), "rev-list", new string('1', 40)));

        Assert.Null(git.RepairCheckoutIntegrity(repo));
        Assert.Equal(["process-start", "git-error"], _log.Reasons);
    }

    [Fact]
    public void Unknown_commit_starts_one_full_check_and_another_unknown_commit_one_more()
    {
        var repo = _builder.CreateRepository();
        var git = Build();
        Assert.Null(git.RepairCheckoutIntegrity(repo));

        for (var request = 0; request < 2; request++)
        {
            AskForMissing(repo, new string('1', 40));
            Assert.Null(git.RepairCheckoutIntegrity(repo));
            Assert.Equal(["process-start", "git-error"], _log.Reasons);
        }

        AskForMissing(repo, new string('2', 40));
        Assert.Null(git.RepairCheckoutIntegrity(repo));
        AskForMissing(repo, new string('2', 40));
        AskForMissing(repo, new string('1', 40));
        Assert.Null(git.RepairCheckoutIntegrity(repo));
        Assert.Equal(["process-start", "git-error", "git-error"], _log.Reasons);
    }

    [Fact]
    public void Removed_commit_of_a_branch_is_reported_at_once()
    {
        var repo = _builder.CreateRepository();
        var git = Build();
        var commit = CommitOnBranch(repo);
        Assert.Null(git.RepairCheckoutIntegrity(repo));

        File.Delete(ObjectFile(repo, commit));
        AskForMissing(repo, commit);

        var damage = git.RepairCheckoutIntegrity(repo);
        Assert.True(GitService.IsCheckoutDamage(damage));
        Assert.Contains(commit, damage);
        Assert.Equal(["process-start", "git-error", "after-repair"], _log.Reasons);
    }

    [Fact]
    public void Damage_behind_a_remembered_commit_is_found_by_the_regular_check()
    {
        var repo = _builder.CreateRepository();
        var git = Build();
        var commit = CommitOnBranch(repo);
        var file = ObjectFile(repo, commit);
        var content = File.ReadAllBytes(file);
        GitServiceTestBuilder.RunFixtureGit(repo, "update-ref", "-d", "refs/heads/needed");
        File.Delete(file);
        Assert.Null(git.RepairCheckoutIntegrity(repo));
        AskForMissing(repo, commit);
        Assert.Null(git.RepairCheckoutIntegrity(repo));

        // The commit arrives, a branch needs it, and then it is lost.
        File.WriteAllBytes(file, content);
        GitServiceTestBuilder.RunFixtureGit(repo, "update-ref", "refs/heads/needed", commit);
        File.Delete(file);
        AskForMissing(repo, commit);
        _clock.Advance(CheckoutIntegritySchedule.FullCheckInterval - TimeSpan.FromSeconds(1));
        Assert.Null(git.RepairCheckoutIntegrity(repo));
        Assert.Equal(["process-start", "git-error"], _log.Reasons);

        _clock.Advance(TimeSpan.FromSeconds(1));
        var damage = git.RepairCheckoutIntegrity(repo);
        Assert.True(GitService.IsCheckoutDamage(damage));
        Assert.Contains(commit, damage);
        Assert.Equal(["process-start", "git-error", "interval", "after-repair"], _log.Reasons);
    }

    [Fact]
    public void Missing_blob_starts_a_full_check_every_time()
    {
        var repo = _builder.CreateRepository();
        var git = Build(_ => ScriptedGitCommandTransport.Ok());
        var blob = GitServiceTestBuilder.RunFixtureGit(repo, "rev-parse", "HEAD:README.md").Trim();
        File.Delete(ObjectFile(repo, blob));
        Assert.Null(git.RepairCheckoutIntegrity(repo));

        for (var request = 1; request <= 3; request++)
        {
            var error = Assert.Throws<InvalidOperationException>(() =>
                GitServiceTestBuilder.RunFixtureGit(repo, "rev-list", "--objects", "HEAD"));
            Assert.Contains("missing blob", error.Message);
            Assert.Null(git.RepairCheckoutIntegrity(repo));
            Assert.Equal(1 + request, FullChecks);
        }
        Assert.EndsWith(" command=rev-list object=none", _log.FullChecks[^1]);
    }

    [Fact]
    public void Log_line_names_the_command_and_object_of_the_first_uncovered_report_without_a_path()
    {
        var repo = _builder.CreateRepository();
        var git = Build(_ => ScriptedGitCommandTransport.Ok());
        Assert.Null(git.RepairCheckoutIntegrity(repo));
        AskForMissing(repo, new string('1', 40));
        Assert.Null(git.RepairCheckoutIntegrity(repo));

        AskForMissing(repo, new string('1', 40));
        Assert.Throws<InvalidOperationException>(() => GitServiceTestBuilder.RunFixtureGit(
            Path.GetTempPath(), "-C", repo, "log", new string('2', 40), "--", "docs/file.md"));
        AskForMissing(repo, new string('3', 40));
        Assert.Null(git.RepairCheckoutIntegrity(repo));

        // The repository field is the line's only path.
        var repository = $"checkout-full-check repository={Path.Combine(repo, ".git")} ";
        var line = _log.FullChecks[^1];
        Assert.StartsWith(repository, line);
        var fields = line[repository.Length..];
        Assert.Equal($"reason=git-error durationMs=0 result=passed command=log object={new string('2', 40)}", fields);
        Assert.DoesNotContain('/', fields);
        Assert.DoesNotContain('\\', fields);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Failed_check_and_empty_object_forget_the_unknown_commits(bool emptyObject)
    {
        var repo = _builder.CreateRepository();
        var broken = false;
        var git = Build(_ => broken ? ScriptedGitCommandTransport.Exit(2, "broken link") : ScriptedGitCommandTransport.Ok());
        var unknown = new string('1', 40);
        Assert.Null(git.RepairCheckoutIntegrity(repo));
        AskForMissing(repo, unknown);
        Assert.Null(git.RepairCheckoutIntegrity(repo));

        if (emptyObject)
        {
            var empty = ObjectFile(repo, new string('a', 40));
            Directory.CreateDirectory(Path.GetDirectoryName(empty)!);
            File.WriteAllBytes(empty, []);
        }
        else
        {
            AskForMissing(repo, new string('2', 40));
            broken = true;
            Assert.True(GitService.IsCheckoutDamage(git.RepairCheckoutIntegrity(repo)));
            broken = false;
            _clock.Advance(CheckoutIntegritySchedule.RepairPause(1));
        }
        Assert.Null(git.RepairCheckoutIntegrity(repo));
        var before = FullChecks;

        AskForMissing(repo, unknown);
        Assert.Null(git.RepairCheckoutIntegrity(repo));
        Assert.Equal(before + 1, FullChecks);
        Assert.Equal("git-error", _log.Reasons[^1]);
    }

    [Fact]
    public void Commit_repaired_from_origin_is_not_remembered_as_unknown()
    {
        var repo = RepositoryWithOrigin("repaired");
        var git = Build();
        Assert.Null(git.RepairCheckoutIntegrity(repo));
        var commit = CommitOnBranch(repo);
        GitServiceTestBuilder.RunFixtureGit(repo, "push", "-q", "origin", "needed");

        for (var loss = 1; loss <= 2; loss++)
        {
            // The repair can store the commit in a pack, so remove that as well.
            foreach (var pack in Directory.GetFiles(Path.Combine(repo, ".git", "objects", "pack")))
            {
                File.SetAttributes(pack, FileAttributes.Normal);
                File.Delete(pack);
            }
            File.Delete(ObjectFile(repo, commit));
            AskForMissing(repo, commit);
            Assert.Null(git.RepairCheckoutIntegrity(repo));
            Assert.Equal(1 + 2 * loss, FullChecks);
            Assert.Equal(["git-error", "after-repair"], _log.Reasons[^2..]);
        }
    }

    [Fact]
    public void Oldest_unknown_commit_is_dropped_first()
    {
        var common = Path.Combine(_builder.CreateRepository(), ".git");
        var start = new System.Diagnostics.ProcessStartInfo("git") { WorkingDirectory = Path.GetDirectoryName(common)! };
        long covered = GitObjectDamageReports.Count(common);
        for (var number = 0; number <= GitObjectDamageReports.Capacity; number++)
        {
            Report(number);
            var through = GitObjectDamageReports.Count(common);
            GitObjectDamageReports.RememberUnknown(common, covered, through);
            covered = through;
        }

        Report(1);
        Report(GitObjectDamageReports.Capacity);
        Assert.Equal(covered, GitObjectDamageReports.Count(common));
        Report(0);
        Assert.Equal(covered + 1, GitObjectDamageReports.Count(common));

        void Report(int number) => GitObjectDamageReports.Observe(start, "log", $"fatal: bad object {number:x40}\n");
    }

    [Theory]
    [InlineData("fatal: bad object 1111111111111111111111111111111111111111\n", true)]
    [InlineData("fatal: bad object 1111111111111111111111111111111111111111\r\nhint: more", true)]
    [InlineData("fatal: bad object HEAD", false)]
    [InlineData("fatal: bad object 1111111", false)]
    [InlineData("fatal: bad object 11111111111111111111111111111111111111112", false)]
    [InlineData("fatal: bad object 1111111111111111111111111111111111111111^", false)]
    [InlineData("fatal: bad object 1111111111111111111111111111111111111111\nfatal: bad object 2222222222222222222222222222222222222222", false)]
    [InlineData("fatal: bad object 1111111111111111111111111111111111111111\nfatal: bad object HEAD", false)]
    [InlineData("fatal: bad object 1111111111111111111111111111111111111111\nerror: origin did not send all necessary objects", false)]
    [InlineData("fatal: missing blob object '1111111111111111111111111111111111111111'", false)]
    public void Only_a_single_full_bad_object_id_is_read(string error, bool readable)
        => Assert.Equal(readable ? new string('1', 40) : null, GitObjectDamageReports.BadObjectId(error));

    [Fact]
    public void Sha256_object_id_is_read()
        => Assert.Equal(new string('a', 64), GitObjectDamageReports.BadObjectId("fatal: bad object " + new string('A', 64)));

    [Fact]
    public void First_call_after_a_restart_runs_a_full_check()
    {
        var repo = _builder.CreateRepository();
        for (var start = 0; start < 2; start++)
        {
            var git = Build(_ => ScriptedGitCommandTransport.Ok());
            Assert.Null(git.RepairCheckoutIntegrity(repo));
            Assert.Null(git.RepairCheckoutIntegrity(repo));
            Assert.Equal(1, FullChecks);
        }
        Assert.Equal(["process-start", "process-start"], _log.Reasons);
    }

    [Fact]
    public void Remaining_damage_is_checked_and_reported_after_every_pause()
    {
        var repo = _builder.CreateRepository();
        var broken = true;
        var git = Build(_ => broken
            ? ScriptedGitCommandTransport.Exit(2, "missing blob 1234")
            : ScriptedGitCommandTransport.Ok());

        for (var call = 1; call <= 3; call++)
        {
            Assert.True(GitService.IsCheckoutDamage(git.RepairCheckoutIntegrity(repo)));
            Assert.Equal(call * 2, FullChecks);
            _clock.Advance(CheckoutIntegritySchedule.RepairPause(call));
        }
        Assert.Equal("remaining-damage", _log.Reasons[^2]);

        broken = false;
        Assert.Null(git.RepairCheckoutIntegrity(repo));
        Assert.Null(git.RepairCheckoutIntegrity(repo));
        Assert.Equal(7, FullChecks);
    }

    [Theory]
    [InlineData(0, 0, false, false)]
    [InlineData(1, null, false, false)]
    [InlineData(1, 299, false, true)]
    [InlineData(1, 300, false, false)]
    [InlineData(2, 899, false, true)]
    [InlineData(2, 900, false, false)]
    [InlineData(3, 3_599, false, true)]
    [InlineData(3, 3_600, false, false)]
    [InlineData(50, 3_599, false, true)]
    [InlineData(50, 3_600, false, false)]
    [InlineData(1, 0, true, false)]
    [InlineData(3, 0, true, false)]
    public void Repair_pause_follows_from_the_failures_in_a_row(
        int failedRepairs, int? secondsSinceFailure, bool newDamage, bool expected)
        => Assert.Equal(expected, CheckoutIntegritySchedule.RepairPaused(failedRepairs,
            secondsSinceFailure is { } seconds ? TimeSpan.FromSeconds(seconds) : null, newDamage));

    [Fact]
    public void Ten_calls_in_one_minute_on_an_unrepairable_repository_fetch_once()
    {
        var (git, repo, commit, _) = UnrepairableRepository();

        var first = git.RepairCheckoutIntegrity(repo);
        Assert.Contains(commit, first);
        for (var call = 2; call <= 10; call++)
        {
            _clock.Advance(TimeSpan.FromSeconds(6));
            // A server command that fails on the recorded damage is no news.
            AskForMissing(repo, commit);
            Assert.Equal(first, git.RepairCheckoutIntegrity(repo));
        }
        Assert.Equal((1, 1, 2), (Fetches, _builder.Transport.CallsOf("ls-remote").Count, FullChecks));
    }

    [Fact]
    public void Unrepairable_repository_is_fetched_again_after_five_fifteen_and_sixty_minutes()
    {
        var (git, repo, commit, content) = UnrepairableRepository();
        Assert.NotNull(git.RepairCheckoutIntegrity(repo));

        int[] pauses = [5, 15, 60, 60];
        for (var failure = 1; failure <= pauses.Length; failure++)
        {
            _clock.Advance(TimeSpan.FromMinutes(pauses[failure - 1]) - TimeSpan.FromSeconds(1));
            Assert.NotNull(git.RepairCheckoutIntegrity(repo));
            Assert.Equal(failure, Fetches);
            _clock.Advance(TimeSpan.FromSeconds(1));
            Assert.NotNull(git.RepairCheckoutIntegrity(repo));
            Assert.Equal(failure + 1, Fetches);
        }

        // Repaired by hand: it passes at the next allowed check, not before.
        File.WriteAllBytes(ObjectFile(repo, commit), content);
        Assert.NotNull(git.RepairCheckoutIntegrity(repo));
        _clock.Advance(TimeSpan.FromMinutes(60));
        Assert.Null(git.RepairCheckoutIntegrity(repo));
        Assert.Equal(5, Fetches);

        // The success cleared the counter, so the next failure waits 5 minutes again.
        File.Delete(ObjectFile(repo, commit));
        AskForMissing(repo, commit);
        Assert.NotNull(git.RepairCheckoutIntegrity(repo));
        _clock.Advance(TimeSpan.FromMinutes(5));
        Assert.NotNull(git.RepairCheckoutIntegrity(repo));
        Assert.Equal(7, Fetches);
    }

    [Theory]
    [InlineData("empty-object")]
    [InlineData("report-with-id")]
    [InlineData("report-without-id")]
    public void New_empty_object_or_new_damage_report_ends_the_pause_once(string news)
    {
        var (git, repo, _, _) = UnrepairableRepository();
        Assert.NotNull(git.RepairCheckoutIntegrity(repo));
        Assert.NotNull(git.RepairCheckoutIntegrity(repo));
        Assert.Equal(1, Fetches);

        var unknown = new string('a', 40);
        if (news == "empty-object")
        {
            Directory.CreateDirectory(Path.GetDirectoryName(ObjectFile(repo, unknown))!);
            File.WriteAllBytes(ObjectFile(repo, unknown), []);
        }
        else Report();

        Assert.NotNull(git.RepairCheckoutIntegrity(repo));
        Assert.Equal(2, Fetches);
        if (news != "empty-object") Report();
        _clock.Advance(TimeSpan.FromMinutes(15) - TimeSpan.FromSeconds(1));
        Assert.NotNull(git.RepairCheckoutIntegrity(repo));
        Assert.Equal(2, Fetches);

        void Report()
        {
            if (news == "report-with-id") AskForMissing(repo, unknown);
            else Assert.Contains("bad object needed", Assert.Throws<InvalidOperationException>(() =>
                GitServiceTestBuilder.RunFixtureGit(repo, "log", "needed")).Message);
        }
    }

    [Fact]
    public void Failed_quarantine_of_an_empty_object_waits_too()
    {
        var repo = _builder.CreateRepository();
        var git = Build(_ => ScriptedGitCommandTransport.Ok());
        Assert.Null(git.RepairCheckoutIntegrity(repo));
        var empty = ObjectFile(repo, new string('a', 40));
        Directory.CreateDirectory(Path.GetDirectoryName(empty)!);
        File.WriteAllBytes(empty, []);
        // A file in the place of the quarantine directory makes the move fail.
        var quarantine = Path.Combine(repo, ".git", "studio-damaged-objects");
        File.WriteAllText(quarantine, "");

        for (var failure = 1; failure <= 2; failure++)
        {
            var damage = git.RepairCheckoutIntegrity(repo);
            Assert.Contains("Repair failed", damage);
            Assert.Equal(damage, git.RepairCheckoutIntegrity(repo));
            Assert.Equal(1 + failure, FullChecks);
            _clock.Advance(CheckoutIntegritySchedule.RepairPause(failure));
        }

        File.Delete(quarantine);
        Assert.Null(git.RepairCheckoutIntegrity(repo));
        Assert.False(File.Exists(empty));
    }

    [Fact]
    public void Repair_cancelled_after_a_failed_one_does_not_wait()
    {
        var repo = _builder.CreateRepository();
        using var cancellation = new CancellationTokenSource();
        var checks = 0;
        var git = Build(_ =>
        {
            if (++checks == 4) cancellation.Cancel();
            return checks <= 4 ? ScriptedGitCommandTransport.Exit(2, "missing blob 1234") : ScriptedGitCommandTransport.Ok();
        });
        Assert.NotNull(git.RepairCheckoutIntegrity(repo));
        AskForMissing(repo, new string('1', 40));

        Assert.Throws<OperationCanceledException>(() => git.RepairCheckoutIntegrity(repo, cancellation.Token));

        Assert.Null(git.RepairCheckoutIntegrity(repo));
        Assert.Equal(5, FullChecks);
    }

    [Fact]
    public void Repair_cancelled_after_the_quarantine_is_checked_again()
    {
        var repo = _builder.CreateRepository();
        using var cancellation = new CancellationTokenSource();
        var checks = 0;
        var git = Build(_ =>
        {
            if (++checks == 3) cancellation.Cancel();
            return ScriptedGitCommandTransport.Ok();
        });
        Assert.Null(git.RepairCheckoutIntegrity(repo));
        var empty = ObjectFile(repo, new string('a', 40));
        Directory.CreateDirectory(Path.GetDirectoryName(empty)!);
        File.WriteAllBytes(empty, []);

        Assert.Throws<OperationCanceledException>(() => git.RepairCheckoutIntegrity(repo, cancellation.Token));
        Assert.False(File.Exists(empty));

        Assert.Null(git.RepairCheckoutIntegrity(repo));
        Assert.Equal("remaining-damage", _log.Reasons[^1]);
    }

    [Fact]
    public void Unreadable_object_store_is_reported_and_checked_again()
    {
        var repo = _builder.CreateRepository();
        var git = Build(_ => ScriptedGitCommandTransport.Ok());
        Assert.Null(git.RepairCheckoutIntegrity(repo));
        var objects = Path.Combine(repo, ".git", "objects");
        Directory.Move(objects, objects + "-away");

        var damage = git.RepairCheckoutIntegrity(repo);

        Assert.True(GitService.IsCheckoutDamage(damage));
        Assert.Contains("Repair failed", damage);
        Directory.Move(objects + "-away", objects);
        Assert.Null(git.RepairCheckoutIntegrity(repo));
        Assert.Equal(["process-start", "remaining-damage"], _log.Reasons);
    }

    [Fact]
    public async Task Full_checks_of_two_repositories_never_overlap_and_a_healthy_one_does_not_wait()
    {
        var healthy = _builder.CreateRepository("healthy");
        var first = _builder.CreateRepository("first");
        var second = _builder.CreateRepository("second");
        using var firstEntered = new ManualResetEventSlim();
        using var secondEntered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var git = Build(call =>
        {
            if (call.WorkingDirectory == second) secondEntered.Set();
            if (call.WorkingDirectory != first) return ScriptedGitCommandTransport.Ok();
            firstEntered.Set();
            release.Wait(TimeSpan.FromSeconds(30));
            return ScriptedGitCommandTransport.Ok();
        });
        Assert.Null(git.RepairCheckoutIntegrity(healthy));

        var firstCall = Task.Run(() => git.RepairCheckoutIntegrity(first));
        Assert.True(firstEntered.Wait(TimeSpan.FromSeconds(30)));
        var secondCall = Task.Run(() => git.RepairCheckoutIntegrity(second));
        try
        {
            Assert.Null(await Task.Run(() => git.RepairCheckoutIntegrity(healthy)).WaitAsync(TimeSpan.FromSeconds(20)));
            Assert.False(secondEntered.Wait(TimeSpan.FromMilliseconds(300)));
        }
        finally { release.Set(); }

        Assert.Null(await firstCall);
        Assert.Null(await secondCall);
        Assert.True(secondEntered.IsSet);
        Assert.Equal(3, FullChecks);
    }

    [Theory]
    [InlineData("fatal: missing blob object '12'", true)]
    [InlineData("missing tree 12", true)]
    [InlineData("missing commit 12", true)]
    [InlineData("fatal: bad object HEAD", true)]
    [InlineData("error: object file .git/objects/12/34 is corrupt", true)]
    [InlineData("fatal: loose object 12 (stored in x) is broken", true)]
    [InlineData("fatal: Unable to read tree 12", true)]
    [InlineData("error: remote did not send all necessary objects", true)]
    [InlineData("fatal: couldn't find remote ref main", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Object_damage_is_recognised_in_the_error_output(string? error, bool damage)
        => Assert.Equal(damage, GitObjectDamageReports.IsObjectDamage(error));

    private int FullChecks => _builder.Transport.CallsOf("fsck").Count;

    private int Fetches => _builder.Transport.CallsOf("fetch").Count;

    /// <summary>A branch with an unpublished commit whose object is lost, so origin cannot repair it.</summary>
    private (GitService Git, string Repo, string Commit, byte[] Content) UnrepairableRepository()
    {
        var repo = RepositoryWithOrigin("unrepairable");
        var git = Build();
        var commit = CommitOnBranch(repo);
        var content = File.ReadAllBytes(ObjectFile(repo, commit));
        File.Delete(ObjectFile(repo, commit));
        return (git, repo, commit, content);
    }

    private GitService Build(Func<GitCommandCall, GitProcessResult>? fsck = null)
    {
        if (fsck is not null) _builder.WithScript(call => call.Command == "fsck" ? fsck(call) : null);
        return _builder.WithClock(_clock).WithLogger(_log).Build();
    }

    private ServerCheckoutFollower Follower(GitService git)
    {
        var config = _builder.Configuration!;
        var summary = new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config);
        return new ServerCheckoutFollower(git,
            new TaskScannerService(config, NullLogger<TaskScannerService>.Instance, summary),
            new ProjectSettingsService(NullLogger<ProjectSettingsService>.Instance, config),
            new RefMutationLeaseService(_builder.CreateDirectory("leases")), config,
            NullLogger<ServerCheckoutFollower>.Instance);
    }

    private string RepositoryWithOrigin(string name)
    {
        var repo = _builder.CreateRepository(name);
        var origin = _builder.CreateDirectory(name + "-origin");
        GitServiceTestBuilder.RunFixtureGit(origin, "init", "-q", "--bare", "-b", "main");
        GitServiceTestBuilder.RunFixtureGit(repo, "remote", "add", "origin", origin);
        GitServiceTestBuilder.RunFixtureGit(repo, "push", "-q", "-u", "origin", "main");
        return repo;
    }

    /// <summary>Runs a command that names an object the repository does not have.</summary>
    private static void AskForMissing(string repo, string commit)
    {
        var error = Assert.Throws<InvalidOperationException>(() =>
            GitServiceTestBuilder.RunFixtureGit(repo, "rev-list", commit));
        Assert.Contains("bad object " + commit, error.Message);
    }

    /// <summary>A loose commit that only the branch <c>needed</c> holds, without a reflog.</summary>
    private static string CommitOnBranch(string repo)
    {
        var commit = GitServiceTestBuilder.RunFixtureGit(repo, "commit-tree", "HEAD^{tree}", "-m", "needed").Trim();
        GitServiceTestBuilder.RunFixtureGit(repo, "update-ref", "refs/heads/needed", commit);
        return commit;
    }

    private static string ObjectFile(string repo, string sha)
        => Path.Combine(repo, ".git", "objects", sha[..2], sha[2..]);

    private sealed class RecordingLogger : ILogger<GitService>
    {
        private readonly Lock _gate = new();
        private readonly List<string> _lines = [];

        public string[] FullChecks
        {
            get { lock (_gate) return [.. _lines.Where(line => line.StartsWith("checkout-full-check ", StringComparison.Ordinal))]; }
        }

        public string[] Reasons => [.. FullChecks.Select(line => line.Split(' ')[2]["reason=".Length..])];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (_gate) _lines.Add(formatter(state, exception));
        }
    }
}
