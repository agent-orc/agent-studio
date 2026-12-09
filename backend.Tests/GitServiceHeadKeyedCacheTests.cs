using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-4798: the HEAD-keyed memo of <see cref="GitService.MemoizeByHead{T}"/>
/// held 256 answers of any size (file indexes, commit windows, wiki payloads).
/// It is now also bounded by their estimated bytes, evicts the least recently
/// read answer first and does not keep an answer above a quarter of its budget.
/// </summary>
public sealed class GitServiceHeadKeyedCacheTests : IDisposable
{
    private const long MiB = 1024L * 1024;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"git-head-keyed-{Guid.NewGuid():N}");

    public GitServiceHeadKeyedCacheTests()
    {
        // A detached HEAD in the ref files is all MemoizeByHead reads; no git process runs.
        Directory.CreateDirectory(Path.Combine(_root, ".git", "refs"));
        File.WriteAllText(Path.Combine(_root, ".git", "HEAD"), new string('a', 40) + "\n");
    }

    [Fact]
    public void Default_budget_is_64_MiB()
        => Assert.Equal(64 * MiB, BuildGit().HeadKeyedCacheBudgetBytes);

    [Fact]
    public void MemoizeByHead_holds_its_byte_budget_with_large_answers()
    {
        var git = BuildGit(budgetMiB: 2);
        var computes = new Dictionary<string, int>();
        string Answer(string key)
        {
            computes[key] = computes.GetValueOrDefault(key) + 1;
            return new string('a', 200_000) + key;
        }
        var keys = Enumerable.Range(0, 40).Select(index => $"index|{index}").ToList();

        foreach (var key in keys) git.MemoizeByHead(_root, key, () => Answer(key));

        Assert.InRange(git.HeadKeyedCachedBytes, 1, 2 * MiB);
        git.MemoizeByHead(_root, keys[^1], () => Answer(keys[^1]));
        git.MemoizeByHead(_root, keys[0], () => Answer(keys[0]));
        Assert.Equal(1, computes[keys[^1]]);
        Assert.Equal(2, computes[keys[0]]);
    }

    [Fact]
    public void MemoizeByHead_keeps_the_answer_read_most_recently()
    {
        var git = BuildGit(budgetMiB: 2);
        var currentComputes = 0;
        string Current()
        {
            currentComputes++;
            return new string('c', 200_000);
        }

        git.MemoizeByHead(_root, "current-heads", Current);
        for (var index = 0; index < 40; index++)
        {
            git.MemoizeByHead(_root, $"other|{index}", () => new string('o', 200_000) + index);
            git.MemoizeByHead(_root, "current-heads", Current);
        }

        Assert.Equal(1, currentComputes);
        Assert.InRange(git.HeadKeyedCachedBytes, 1, 2 * MiB);
    }

    [Fact]
    public void MemoizeByHead_returns_but_does_not_keep_an_answer_above_a_quarter_of_the_budget()
    {
        var git = BuildGit(budgetMiB: 2);
        var computes = 0;
        string Large()
        {
            computes++;
            return new string('l', 300_000);
        }

        Assert.Equal(300_000, git.MemoizeByHead(_root, "large", Large).Length);
        Assert.Equal(300_000, git.MemoizeByHead(_root, "large", Large).Length);

        Assert.Equal(2, computes);
        Assert.Equal(0, git.HeadKeyedCachedBytes);
    }

    private GitService BuildGit(int? budgetMiB = null)
    {
        var settings = new Dictionary<string, string?>
        {
            ["WatchPaths:0:Name"] = "demo",
            ["WatchPaths:0:Path"] = _root,
            ["WatchPaths:0:RootPath"] = _root,
        };
        if (budgetMiB is { } mib) settings["ApiMemory:CacheBudgets:GitHeadKeyedMiB"] = mib.ToString();
        var config = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var summary = new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config);
        var scanner = new TaskScannerService(config, NullLogger<TaskScannerService>.Instance, summary);
        return new GitService(NullLogger<GitService>.Instance, scanner, config);
    }

    public void Dispose()
    {
        try
        {
            if (!Directory.Exists(_root)) return;
            foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(_root, true);
        }
        catch (IOException) { /* best-effort */ }
    }
}
