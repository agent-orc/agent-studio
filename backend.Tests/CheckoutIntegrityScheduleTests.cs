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
/// remaining damage, six hours).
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
            $"checkout-full-check repository={common} reason=process-start durationMs=0 result=passed",
            $"checkout-full-check repository={common} reason=interval durationMs=0 result=passed",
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
    public void Remaining_damage_is_checked_and_reported_at_every_call()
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
        }
        Assert.Equal("remaining-damage", _log.Reasons[^2]);

        broken = false;
        Assert.Null(git.RepairCheckoutIntegrity(repo));
        Assert.Null(git.RepairCheckoutIntegrity(repo));
        Assert.Equal(7, FullChecks);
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
