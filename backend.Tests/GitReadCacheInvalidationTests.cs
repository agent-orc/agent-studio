using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-4853 slice git-read: <see cref="GitRepositoryReader"/> serves its
/// short-lived answers from <see cref="GitReadCache"/>, and a write through the
/// <see cref="GitService"/> facade invalidates them. The cache clock is a
/// frozen <see cref="FakeTimeProvider"/>, so no answer expires on time: a fresh
/// answer after the write can only come from the invalidation.
/// </summary>
public sealed class GitReadCacheInvalidationTests : IDisposable
{
    private const string ProjectName = "ReadCache";
    private const string JobId = "read-cache-task";
    private readonly GitServiceTestBuilder _builder = new();
    private readonly FakeTimeProvider _clock = new(DateTimeOffset.Parse("2026-12-14T08:00:00Z"));
    private readonly string _repo;
    private readonly string _watchPath;
    private readonly GitService _git;

    public GitReadCacheInvalidationTests()
    {
        _repo = _builder.CreateRepository();
        _watchPath = Path.Combine(_repo, ".orchestrator", "jobs");
        File.AppendAllText(Path.Combine(_repo, ".git", "info", "exclude"), ".orchestrator/\n");
        WriteJob();
        _git = _builder.WithWatchPath(ProjectName, _repo).WithClock(_clock).Build();
    }

    [Fact]
    public void Facade_commit_invalidates_the_working_tree_status_the_reader_cached()
    {
        var reader = _git.Reader;
        File.WriteAllText(Path.Combine(_repo, "work.txt"), "work\n");
        var before = reader.GetStatus(JobId, _watchPath, preferRunLocation: true);
        Assert.Contains(before.Files, file => file.Path == "work.txt");
        Assert.Same(before, reader.GetStatus(JobId, _watchPath, preferRunLocation: true));

        var commit = _git.CommitPaths(_repo, "Add work", ["work.txt"]);

        Assert.True(commit.Success, commit.Error);
        var after = reader.GetStatus(JobId, _watchPath, preferRunLocation: true);
        Assert.NotSame(before, after);
        Assert.DoesNotContain(after.Files, file => file.Path == "work.txt");
    }

    [Fact]
    public void Facade_commit_invalidates_the_ref_sha_the_reader_cached()
    {
        var reader = _git.Reader;
        var before = reader.GetRefShaCached(_repo, "main");
        Assert.NotNull(before);

        File.WriteAllText(Path.Combine(_repo, "work.txt"), "work\n");
        var commit = _git.CommitPaths(_repo, "Add work", ["work.txt"]);

        Assert.True(commit.Success, commit.Error);
        var moved = GitServiceTestBuilder.RunFixtureGit(_repo, "rev-parse", "main").Trim();
        Assert.NotEqual(before, moved);
        Assert.Equal(moved, reader.GetRefShaCached(_repo, "main"));
    }

    [Fact]
    public void A_write_outside_the_facade_is_seen_once_the_clock_passes_the_probe_lifetime()
    {
        var reader = _git.Reader;
        var before = reader.GetRefShaCached(_repo, "main");
        File.WriteAllText(Path.Combine(_repo, "outside.txt"), "outside\n");
        GitServiceTestBuilder.RunFixtureGit(_repo, "add", "outside.txt");
        GitServiceTestBuilder.RunFixtureGit(_repo, "commit", "-q", "-m", "outside the facade");
        var moved = GitServiceTestBuilder.RunFixtureGit(_repo, "rev-parse", "main").Trim();

        // Reads through the reader invalidate nothing: the probe is still fresh.
        Assert.Equal(before, reader.GetRefShaCached(_repo, "main"));

        _clock.Advance(GitReadCache.HeadShaTtl);
        Assert.Equal(moved, reader.GetRefShaCached(_repo, "main"));
    }

    [Theory]
    [InlineData("commit -m x", true)]
    [InlineData("-c core.quotePath=false log --oneline", false)]
    [InlineData("status --porcelain=v1", false)]
    [InlineData("-C /tmp rev-parse HEAD", false)]
    [InlineData("worktree list --porcelain", false)]
    [InlineData("worktree add /tmp/wt main", true)]
    [InlineData("branch --show-current", false)]
    [InlineData("branch -D task/1", true)]
    [InlineData("fetch origin develop", true)]
    [InlineData("update-ref refs/heads/main abc", true)]
    public void Facade_commands_that_can_write_are_recognised(string arguments, bool canWrite)
    {
        Assert.Equal(canWrite, GitReadCache.CanWrite(GitCommandRunner.CreateStartInfo(".", arguments)));
        Assert.Equal(canWrite, GitReadCache.CanWrite(
            GitCommandRunner.CreateStartInfo(".", arguments.Split(' '))));
    }

    private void WriteJob()
    {
        var folder = Path.Combine(_watchPath, "3-progress", JobId);
        Directory.CreateDirectory(Path.Combine(folder, "logs"));
        File.WriteAllText(Path.Combine(folder, "task.json"), JsonSerializer.Serialize(new
        {
            id = JobId,
            title = "Read cache task",
            state = "3-progress",
            order = 1,
            agent = "claude",
            // clock-independent: a fixed creation date the reads never compare with now.
            createdAt = "2026-12-14T08:00:00Z",
        }));
        File.WriteAllText(Path.Combine(folder, "prompt.md"), "Read the cache.");
    }

    public void Dispose()
    {
        GitService.InvalidateToplevelCache(_repo);
        _builder.Dispose();
    }
}
