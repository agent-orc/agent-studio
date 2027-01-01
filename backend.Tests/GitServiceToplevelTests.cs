using AgentStudio.Git;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// A configured project RootPath may sit one or more levels below the actual
/// git work-tree (e.g. <c>C:\Projects\Runbook\App</c> inside a repo at
/// <c>C:\Projects\Runbook</c>). The Git view must still recognise it as a
/// repository; git itself does, via <c>rev-parse --show-toplevel</c>.
/// The service runs on the scripted transport of <see cref="GitServiceTestBuilder"/>.
/// </summary>
public sealed class GitServiceToplevelTests : IDisposable
{
    private readonly GitServiceTestBuilder _builder = new();
    private readonly List<string> _resolvedRoots = [];

    public void Dispose()
    {
        // Successful resolutions are memoized for the process; drop ours.
        foreach (var root in _resolvedRoots) GitService.InvalidateToplevelCache(root);
        _builder.Dispose();
    }

    [Fact]
    public async Task GetSummaries_RootPathIsSubfolderOfGitRepo_IsReportedAsRepo()
    {
        var repoRoot = Repository();
        var subfolder = Path.Combine(repoRoot, "App");
        Directory.CreateDirectory(subfolder);

        var git = _builder.WithWatchPath("Sub", subfolder).Build();

        var summary = Assert.Single(await git.RefreshSummariesAsync());
        Assert.True(summary.IsRepo,
            "RootPath inside a git repo must resolve to its toplevel (git rev-parse --show-toplevel).");
        Assert.Equal(repoRoot, summary.RootPath);
        Assert.Equal(repoRoot, summary.RepositoryPath);
        Assert.Equal("main", summary.Branch);
        Assert.All(_builder.Transport.Calls, call => Assert.False(call.CancellationToken.CanBeCanceled));
    }

    [Fact]
    public async Task GetSummaries_RepositoryPathOverridesWorkingDirectory()
    {
        var repoRoot = Repository();
        var workingDirectory = _builder.CreateDirectory(Path.Combine("source", "App"));

        var git = _builder.WithWatchPath("Split", workingDirectory, repoRoot).Build();

        var summary = Assert.Single(await git.RefreshSummariesAsync());
        Assert.True(summary.IsRepo);
        Assert.Equal(repoRoot, summary.RootPath);
        Assert.Equal(repoRoot, summary.RepositoryPath);
    }

    [Fact]
    public async Task GetSummaries_RootPathOutsideAnyRepo_IsNotReportedAsRepo()
    {
        var bare = _builder.CreateDirectory("no-repo");

        var git = _builder.WithWatchPath("Bare", bare).Build();

        var summary = Assert.Single(await git.RefreshSummariesAsync());
        Assert.False(summary.IsRepo);
        var probe = Assert.Single(_builder.Transport.Calls,
            call => call.Arguments.SequenceEqual(["rev-parse", "--show-toplevel"]));
        Assert.Equal(bare, probe.WorkingDirectory);
        Assert.Equal(GitCommandRunner.DefaultTimeout, probe.Timeout);
        Assert.False(probe.CancellationToken.CanBeCanceled);
        Assert.Null(probe.Stdin);
    }

    [Fact]
    public void Toplevel_probe_uses_the_trimmed_standard_output_of_a_successful_command()
    {
        var outside = _builder.CreateDirectory("scripted");
        var toplevel = Path.GetDirectoryName(outside)!;
        _resolvedRoots.Add(outside);
        var git = _builder.WithScript(call => call.Command == "rev-parse"
                ? ScriptedGitCommandTransport.Ok(toplevel + "\n")
                : null, passThrough: false)
            .Build();

        Assert.True(git.IsGitRepo(outside));
        Assert.Equal(toplevel, git.RepositoryToplevel(outside));
        Assert.Single(_builder.Transport.Calls);
    }

    [Theory]
    [InlineData(128, "", "fatal: not a git repository")]
    [InlineData(0, "  \n", "")]
    public void Toplevel_probe_reports_no_repository_for_a_failed_or_empty_command(int exitCode, string stdout, string stderr)
    {
        var outside = _builder.CreateDirectory("scripted-failure");
        var git = _builder.WithScript(_ => ScriptedGitCommandTransport.Exit(exitCode, stdout, stderr), passThrough: false)
            .Build();

        Assert.False(git.IsGitRepo(outside));
        Assert.False(git.IsGitRepo(outside));
        // A failed probe is not memoized; the next lookup asks Git again.
        Assert.Equal(2, _builder.Transport.CallsOf("rev-parse").Count);
    }

    [Fact]
    public void Toplevel_cache_reset_does_not_evict_another_fixtures_repository()
    {
        var first = Repository("repo", seed: false);
        var second = Repository("repo-neighbor", seed: false);
        var child = Path.Combine(first, "child");
        Directory.CreateDirectory(child);
        var git = _builder.WithWatchPath("First", first).WithWatchPath("Second", second).Build();
        Assert.True(git.IsGitRepo(first));
        Assert.True(git.IsGitRepo(child));
        Assert.True(git.IsGitRepo(second));

        // Removing the metadata makes a subsequent cache miss observable.
        // The resolver intentionally caches successful roots for the process lifetime.
        Directory.Move(Path.Combine(first, ".git"), Path.Combine(first, "saved-git"));
        Directory.Move(Path.Combine(second, ".git"), Path.Combine(second, "saved-git"));
        GitService.InvalidateToplevelCache(first);

        Assert.False(git.IsGitRepo(first));
        Assert.False(git.IsGitRepo(child));
        Assert.True(git.IsGitRepo(second), "Resetting one fixture must preserve another fixture's cache entry.");
    }

    private string Repository(string name = "repo", bool seed = true)
    {
        var root = _builder.CreateRepository(name, seed: seed);
        _resolvedRoots.Add(root);
        return root;
    }
}
