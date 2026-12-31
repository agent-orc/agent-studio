using System.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// Covers the SHA-range LRU memo introduced for the
/// "Accept→next-task must be sub-30 ms" caching pass: the answers for a
/// fixed (toplevel, beforeSha, afterSha[, path]) tuple never change, so a
/// second call returns the cached <see cref="List{T}"/> / string instance
/// without re-spawning <c>git</c>.
///
/// The signal is instance identity. The methods always build a fresh
/// List per git call; the cache returns the stored list reference. So a
/// cache hit is provable as <c>ReferenceEquals(first, second) == true</c>
/// without timing assertions that flake on slow CI.
/// </summary>
public class GitServiceShaRangeCacheTests : IDisposable
{
    private readonly string _tempDir;

    public GitServiceShaRangeCacheTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "git-sha-range-cache-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            foreach (var f in Directory.EnumerateFiles(_tempDir, "*", SearchOption.AllDirectories))
            {
                try { File.SetAttributes(f, FileAttributes.Normal); } catch { }
            }
            Directory.Delete(_tempDir, recursive: true);
        }
        catch { /* best-effort */ }
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public void RangeReadsFollowBranchAdvancement()
    {
        var (root, start, _) = BuildTwoCommitRepo();
        using var builder = new GitServiceTestBuilder()
            .WithWatchPath("Repo", root)
            .WithSetting("WatchPaths:0:Path", root);
        var advance = false;
        var git = builder.WithScript(call =>
        {
            if (!advance || call.Command != "diff") return null;
            // Move main after Git has answered the first part of the file read.
            var answer = ScriptedGitCommandTransport.RunLocal(call);
            advance = false;
            File.AppendAllText(Path.Combine(root, "added.txt"), "extra\n");
            WriteFile(root, "next.txt", "next\n");
            RunGit(root, "add added.txt next.txt");
            RunGit(root, "commit -q -m next");
            return answer;
        }).Build();
        Assert.Single(git.GetCommitsInShaRange("any-job-id", root, start, "main"));
        Assert.DoesNotContain("next.txt", git.GetDiffInShaRange("any-job-id", root, start, "main", null));

        advance = true;
        var original = Assert.Single(git.GetFilesChangedInRangeAtRoot(root, start, "main"));
        Assert.False(advance);
        Assert.Equal(("added.txt", 2), (original.Path, original.Added));

        Assert.Multiple(
            () => Assert.Contains(git.GetCommitsInShaRange("any-job-id", root, start, "main"), commit => commit.Subject == "next"),
            () => Assert.Contains(git.GetFilesChangedInRangeAtRoot(root, start, "main"), file => file.Path == "next.txt"),
            () => Assert.Contains("next.txt", git.GetDiffInShaRange("any-job-id", root, start, "main", null)));
    }

    [Theory]
    [Trait("Category", "MachineBound")]
    [InlineData("Über uns.txt")]
    [InlineData("line\nbreak.txt")]
    public void StatusMatchesLineCountsToLiteralPaths(string path)
    {
        if (OperatingSystem.IsWindows() && path.Contains('\n')) return;
        var (root, _, _) = BuildTwoCommitRepo(path);
        RunGit(root, "config core.quotePath true");
        File.AppendAllText(Path.Combine(root, path), "extra\n");

        var status = BuildGitService(("Repo", root)).GetStatusForRepoRoot(root);

        Assert.Null(status.Error);
        Assert.Contains(new GitFileChange(" M", path, 1, 0), status.Files);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public void GetCommitFilesAtRoot_AnnotatedTagObjectReturnsTaggedCommitFiles()
    {
        var (root, start, head) = BuildTwoCommitRepo();
        RunGit(root, $"tag -a release -m release {start}");
        var tag = RevParse(root, "refs/tags/release");
        Assert.NotEmpty(tag);
        Assert.NotEqual(start, tag);
        Assert.NotEqual(head, tag);
        var git = BuildGitService(("Repo", root));

        var file = Assert.Single(git.GetCommitFilesAtRoot(root, tag));

        Assert.Equal(("A", "seed.txt", 1, 0), (file.Status, file.Path, file.Added, file.Removed));
    }

    [Theory]
    [Trait("Category", "MachineBound")]
    [InlineData(true)]
    [InlineData(false)]
    public void FileStatsFollowTheRenameDestinationAndPreserveLiteralNames(bool singleCommit)
    {
        var (root, _, start) = BuildTwoCommitRepo("old.txt");
        var path = OperatingSystem.IsWindows() ? "Über uns.txt" : "\nÜber uns.txt";
        File.Move(Path.Combine(root, "old.txt"), Path.Combine(root, path));
        File.AppendAllText(Path.Combine(root, path), "extra\n");
        RunGit(root, "add -A -- *.txt");
        RunGit(root, "commit -q -m rename");
        var end = CurrentSha(root);
        var git = BuildGitService(("Repo", root));

        var files = singleCommit ? git.GetCommitFilesAtRoot(root, end) : git.GetFilesChangedInRangeAtRoot(root, start, end);

        var file = Assert.Single(files);
        Assert.StartsWith("R", file.Status);
        Assert.Equal((path, 1, 0), (file.Path, file.Added, file.Removed));
    }

    [Fact]
    public void GetCommitsInShaRange_SecondCallReturnsCachedInstance()
    {
        var (repoRoot, baseSha, headSha) = BuildTwoCommitRepo();
        var git = BuildGitService(("Repo", repoRoot));
        var first = git.GetCommitsInShaRange("any-job-id", repoRoot, baseSha, headSha);
        Assert.Single(first);
        var second = git.GetCommitsInShaRange("any-job-id", repoRoot, baseSha, headSha);
        Assert.True(ReferenceEquals(first, second),
            "Second call must return the cached list instance — that proves git was not re-spawned.");
    }

    [Fact]
    public void GetFilesChangedInShaRange_SecondCallReturnsCachedInstance()
    {
        var (repoRoot, baseSha, headSha) = BuildTwoCommitRepo();
        var git = BuildGitService(("Repo", repoRoot));
        var first = git.GetFilesChangedInShaRange("any-job-id", repoRoot, baseSha, headSha);
        Assert.NotEmpty(first);
        var second = git.GetFilesChangedInShaRange("any-job-id", repoRoot, baseSha, headSha);
        Assert.True(ReferenceEquals(first, second),
            "Second call must return the cached list instance.");
    }

    [Fact]
    public void GetDiffInShaRange_SecondCallReturnsCachedDiffString()
    {
        var (repoRoot, baseSha, headSha) = BuildTwoCommitRepo();
        var git = BuildGitService(("Repo", repoRoot));
        var first = git.GetDiffInShaRange("any-job-id", repoRoot, baseSha, headSha, path: null);
        Assert.False(string.IsNullOrEmpty(first));
        var second = git.GetDiffInShaRange("any-job-id", repoRoot, baseSha, headSha, path: null);
        // Strings are immutable, but .NET will allocate a fresh string per
        // process spawn. ReferenceEquals == true is a clean cache signal.
        Assert.True(ReferenceEquals(first, second),
            "Second call must return the cached diff string instance.");
    }

    [Fact]
    public void DifferentPathsAreSeparateCacheKeys()
    {
        var (repoRoot, baseSha, headSha) = BuildTwoCommitRepo("added.txt", "second.txt");
        var git = BuildGitService(("Repo", repoRoot));
        var diffA = git.GetDiffInShaRange("any-job-id", repoRoot, baseSha, headSha, path: "added.txt");
        var diffB = git.GetDiffInShaRange("any-job-id", repoRoot, baseSha, headSha, path: "second.txt");
        // Different files → different content; cache must not collapse them.
        Assert.NotEqual(diffA, diffB);
    }

    [Fact]
    public void GetCommitDiffResult_PathOutsideCommitIsSuccessfulEmptyDiff()
    {
        var (repoRoot, _, headSha) = BuildTwoCommitRepo("added.txt");
        var git = BuildGitService(("Repo", repoRoot));

        var result = git.GetCommitDiffResult("any-job-id", repoRoot, headSha, path: "not-touched.txt");

        Assert.True(result.Success);
        Assert.Equal("", result.Diff);
        Assert.Null(result.Error);
    }

    [Fact]
    public void GetAggregateCommitDiffResult_UsesOnlyProvidedTaskCommitSet()
    {
        var (repoRoot, _, firstTaskSha) = BuildTwoCommitRepo("task-owned.txt");
        WriteFile(repoRoot, "foreign.txt", "foreign\n");
        RunGit(repoRoot, "add -A");
        RunGit(repoRoot, "commit -q -m foreign");
        var git = BuildGitService(("Repo", repoRoot));

        var result = git.GetAggregateCommitDiffResult(
            "any-job-id",
            repoRoot,
            [firstTaskSha],
            path: "foreign.txt");

        Assert.True(result.Success);
        Assert.Equal("", result.Diff);
        Assert.Null(result.Error);
    }

    [Fact]
    public void ShaRangeCache_HoldsItsByteBudget_AndEvictsTheOldestAnswersFirst()
    {
        // AGT-4744: the 512-entry count alone let large diffs pin gigabytes.
        var git = BuildGitService(("Repo", _tempDir));
        Assert.Equal(64L * 1024 * 1024, git.ShaRangeCacheBudgetBytes);
        var chars = (int)(git.ShaRangeEntryMaxBytes / 2 / 2);
        var stored = Enumerable.Range(0, 40).Select(index => $"diff|{index}").ToList();

        foreach (var key in stored) git.StoreShaRangeCached(key, new string('d', chars));

        Assert.InRange(git.ShaRangeCachedBytes, 1, git.ShaRangeCacheBudgetBytes);
        Assert.False(git.TryGetShaRangeCached<string>(stored[0], out _));
        Assert.True(git.TryGetShaRangeCached<string>(stored[^1], out var newest));
        Assert.Equal(chars, newest.Length);
    }

    [Fact]
    public void ShaRangeCache_CountsCommitBodies_SoLargeCommitListsHoldTheBudget()
    {
        // AGT-4798: the AGT-4744 estimate charged 256 bytes per commit, so a
        // list of commits with long message bodies passed as a few kilobytes.
        var git = BuildGitService(("Repo", _tempDir),
            ("ApiMemory:CacheBudgets:GitShaRangeMiB", "8"));
        var body = new string('b', 16 * 1024);
        List<GitCommitInfo> Commits(int index) => Enumerable.Range(0, 20)
            .Select(n => new GitCommitInfo($"{index:x8}{n:x32}", $"{index:x7}", DateTime.UnixEpoch, "Author",
                "Subject", 1, 1, 0, body + index))
            .ToList();
        var first = Commits(0);
        Assert.InRange(CacheEntrySize.Of(first), 20 * 2L * body.Length, 2 * 20 * 2L * body.Length);

        var stored = Enumerable.Range(0, 30).Select(index => $"commits|{index}").ToList();
        for (var index = 0; index < stored.Count; index++)
            git.StoreShaRangeCached(stored[index], index == 0 ? first : Commits(index));

        Assert.InRange(git.ShaRangeCachedBytes, 1, 8L * 1024 * 1024);
        Assert.False(git.TryGetShaRangeCached<List<GitCommitInfo>>(stored[0], out _));
        Assert.True(git.TryGetShaRangeCached<List<GitCommitInfo>>(stored[^1], out var newest));
        Assert.Equal(20, newest.Count);
    }

    [Fact]
    public void ShaRangeCache_KeepsARecentlyReadAnswerWhileNewerOnesEvictTheRest()
    {
        var git = BuildGitService(("Repo", _tempDir),
            ("ApiMemory:CacheBudgets:GitShaRangeMiB", "4"));
        var chars = (int)(git.ShaRangeEntryMaxBytes / 2 / 2);
        git.StoreShaRangeCached("diff|kept", new string('k', chars));
        for (var index = 0; index < 40; index++)
        {
            git.StoreShaRangeCached($"diff|{index}", new string('d', chars));
            Assert.True(git.TryGetShaRangeCached<string>("diff|kept", out _), $"evicted after store {index}");
        }
        Assert.InRange(git.ShaRangeCachedBytes, 1, git.ShaRangeCacheBudgetBytes);
        Assert.False(git.TryGetShaRangeCached<string>("diff|0", out _));
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public void GetDiffInShaRange_ReturnsButDoesNotRetainADiffLargerThanOneEntryShare()
    {
        var (repoRoot, baseSha, _) = BuildTwoCommitRepo();
        var line = new string('x', 99) + "\n";
        WriteFile(repoRoot, "generated.txt", string.Concat(Enumerable.Repeat(line, 60_000)));
        RunGit(repoRoot, "add -A");
        RunGit(repoRoot, "commit -q -m generated");
        var headSha = CurrentSha(repoRoot);
        var git = BuildGitService(("Repo", repoRoot));

        var first = git.GetDiffInShaRange("any-job-id", repoRoot, baseSha, headSha, path: null);
        var second = git.GetDiffInShaRange("any-job-id", repoRoot, baseSha, headSha, path: null);

        Assert.True(CacheEntrySize.Of(first) > git.ShaRangeEntryMaxBytes);
        Assert.Equal(first, second);
        Assert.False(ReferenceEquals(first, second), "An oversized diff must be read again, not kept.");
        Assert.Equal(0, git.ShaRangeCachedBytes);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public void GetStatus_DropsExpiredAnswersInsteadOfKeepingOnePerCardEverOpened()
    {
        var (repoRoot, _, _) = BuildTwoCommitRepo();
        SeedJob(repoRoot, "second-job-id");
        var git = BuildGitService(("Repo", repoRoot));

        Assert.True(git.GetStatus("any-job-id", repoRoot, preferRunLocation: true).IsRepo);
        Assert.Equal(1, git.StatusCacheCount);
        Thread.Sleep(TimeSpan.FromSeconds(1.1));
        Assert.True(git.GetStatus("second-job-id", repoRoot, preferRunLocation: true).IsRepo);

        Assert.Equal(1, git.StatusCacheCount);
    }

    private (string repoRoot, string baseSha, string headSha) BuildTwoCommitRepo(
        params string[] extraFilesInSecondCommit)
    {
        var repoRoot = Path.Combine(_tempDir, "repo-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(repoRoot);
        RunGit(repoRoot, "init -q -b main");
        RunGit(repoRoot, "config user.email test@example.com");
        RunGit(repoRoot, "config user.name test");
        File.WriteAllText(Path.Combine(repoRoot, "seed.txt"), "seed");
        RunGit(repoRoot, "add -A");
        RunGit(repoRoot, "commit -q -m seed");
        var baseSha = CurrentSha(repoRoot);

        var files = extraFilesInSecondCommit.Length > 0
            ? extraFilesInSecondCommit
            : new[] { "added.txt" };
        foreach (var f in files)
        {
            File.WriteAllText(Path.Combine(repoRoot, f), $"content of {f}\nline two\n");
        }
        RunGit(repoRoot, "add -A");
        RunGit(repoRoot, "commit -q -m add-files");
        var headSha = CurrentSha(repoRoot);
        SeedJob(repoRoot, "any-job-id");
        return (repoRoot, baseSha, headSha);
    }

    private GitService BuildGitService((string Name, string RootPath) watch, params (string Key, string Value)[] settings)
    {
        var dict = new Dictionary<string, string?>
        {
            ["WatchPaths:0:Name"] = watch.Name,
            ["WatchPaths:0:RootPath"] = watch.RootPath,
            ["WatchPaths:0:Path"] = watch.RootPath,
        };
        foreach (var (key, value) in settings) dict[key] = value;
        var config = new ConfigurationBuilder().AddInMemoryCollection(dict).Build();
        var summary = new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config);
        var scanner = new TaskScannerService(config, NullLogger<TaskScannerService>.Instance, summary);
        return new GitService(NullLogger<GitService>.Instance, scanner, config);
    }

    private static void SeedJob(string watchPath, string jobId)
    {
        var dir = Path.Combine(watchPath, "3-progress", jobId);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "task.json"), $$"""
        {
          "id": "{{jobId}}",
          "title": "Git fixture job",
          "state": "3-progress",
          "order": 1,
          "agent": "claude",
          "createdAt": "2026-06-09T00:00:00Z"
        }
        """);
    }

    private static void WriteFile(string root, string relativePath, string content)
    {
        var full = Path.Combine(root, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
    }

    private static string CurrentSha(string repoRoot) => RevParse(repoRoot, "HEAD");

    private static string RevParse(string repoRoot, string revision)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "git",
            Arguments = $"rev-parse --verify {revision}",
            WorkingDirectory = repoRoot,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        using var p = Process.Start(psi)!;
        var sha = p.StandardOutput.ReadToEnd().Trim();
        p.WaitForExit(15_000);
        return sha;
    }

    private static void RunGit(string cwd, string args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "git",
            Arguments = args,
            WorkingDirectory = cwd,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        using var p = Process.Start(psi)!;
        p.WaitForExit(15_000);
    }
}
