using System.Diagnostics;
using AgentStudio.Git;
using AgentStudio.Integration;
using AgentStudio.Registry;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5621: which commits count as published on the project's integration branch.</summary>
public sealed class IntegrationBranchHistoryTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "branch-history-" + Guid.NewGuid().ToString("N"));

    [Fact]
    [Trait("Category", "MachineBound")]
    public void A_lagging_clone_fetches_and_an_unreachable_remote_is_an_error()
    {
        var remote = Directory.CreateDirectory(Path.Combine(_root, "remote")).FullName;
        Git(remote, "init", "-q", "-b", "develop");
        var first = Commit(remote);
        var clone = Path.Combine(_root, "clone");
        Git(_root, "clone", "-q", remote, clone);
        var second = Commit(remote);
        Git(remote, "checkout", "-q", "-b", "side");
        var side = Commit(remote);
        Git(remote, "checkout", "-q", "develop");

        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskRepository"] = _root, ["WatchPaths:0:Name"] = "demo",
            ["WatchPaths:0:Path"] = clone, ["WatchPaths:0:RootPath"] = clone,
        }).Build();
        var scanner = new TaskScannerService(config, NullLogger<TaskScannerService>.Instance,
            new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config));
        var project = new ProjectRegistry(config, NullLogger<ProjectRegistry>.Instance)
            .EnsureProjectForStorage(clone, "demo", DefaultWorkspace.Id, new FakeTimeProvider());
        var history = new GitIntegrationBranchHistory(new GitService(NullLogger<GitService>.Instance, scanner, config),
            scanner, new ProjectSettingsService(NullLogger<ProjectSettingsService>.Instance, config));

        Assert.True(history.IsPublished(project, first, default));
        Assert.Null(history.Contains(project, second, first));
        Assert.True(history.IsPublished(project, second, default));
        Assert.True(history.Contains(project, second, first));
        Assert.False(history.Contains(project, first, second));
        Assert.False(history.IsPublished(project, side, default));
        Assert.False(history.IsPublished(project, "", default));

        Git(clone, "remote", "set-url", "origin", Path.Combine(_root, "gone"));
        Assert.Throws<IOException>(() => history.IsPublished(project, side, default));
    }

    public void Dispose()
    {
        if (!Directory.Exists(_root)) return;
        // Git writes its objects read-only.
        foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(_root, true);
    }

    private static string Commit(string repository)
    {
        Git(repository, "-c", "user.name=test", "-c", "user.email=test@example.com", "commit", "-q", "--allow-empty", "-m", "change");
        return Git(repository, "rev-parse", "HEAD");
    }

    private static string Git(string directory, params string[] args)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = directory, RedirectStandardOutput = true,
            RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"git {string.Join(' ', args)}: {error.Result}");
        return output.Trim();
    }
}
