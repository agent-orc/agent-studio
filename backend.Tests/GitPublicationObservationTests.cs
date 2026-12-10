using System.Diagnostics;
using AgentStudio.Git;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using Xunit.Abstractions;

namespace AgentStudio.Tests;

public sealed class GitPublicationObservationTests(ITestOutputHelper output) : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("publication-observation-").FullName;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Category", "MachineBound")]
    public void FastForwardWithTwoHundredCachedDeliveries(bool exactCommit)
    {
        var initial = Initialize();
        var tree = Git("rev-parse", "HEAD^{tree}");
        var deliveries = Enumerable.Range(0, 200)
            .Select(i => Git("commit-tree", tree, "-p", initial, "-m", $"delivery-{i}"))
            .ToArray();
        var oldTip = CommitFile("old-tip.txt", "old integration tip");
        Git("update-ref", "refs/remotes/origin/develop", oldTip);
        var log = new PublicationLog();
        var git = CreateService(log);
        foreach (var delivery in deliveries)
            Assert.Equal(!exactCommit, Observed(git, delivery, oldTip, exactCommit));

        var newTip = CommitFile("new-tip.txt", "new integration tip");
        Git("update-ref", "refs/remotes/origin/develop", newTip);
        // The previous cache invalidated every answer at the new tip and ran
        // these uncached checks for each delivery.
        var baselineSpawns = CountGit(() =>
        {
            foreach (var delivery in deliveries)
            {
                var published = exactCommit ? git.IsAncestor(_root, delivery, newTip)
                    : git.IsDeliveryPublished(_root, delivery, newTip);
                Assert.Equal(!exactCommit, published);
            }
        });
        var spawns = CountGit(() =>
        {
            foreach (var delivery in deliveries)
                Assert.Equal(!exactCommit, Observed(git, delivery, newTip, exactCommit));
        });
        Assert.Contains($"cause=tip entries={(exactCommit ? 0 : 200)} gitProcesses={spawns} ",
            Assert.Single(log.Waves));
        output.WriteLine($"Fast-forward with 200 cached deliveries, exactCommit={exactCommit}, Git processes={baselineSpawns} before, {spawns} after");
        Assert.Equal(exactCommit ? 200 : 600, baselineSpawns);
        Assert.Equal(exactCommit ? 2 : 4, spawns);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public void FastForwardMatchesUncachedAncestryIncludingMergedSideHistoryAndAnnotatedTags()
    {
        var initial = Initialize();
        Git("switch", "-qc", "delivered");
        var delivery = CommitFile("delivery.txt", "delivery");
        Git("tag", "-am", "delivery tag", "delivery-tag", delivery);
        var tag = Git("rev-parse", "delivery-tag");
        var sideTip = CommitFile("side.txt", "side tip");
        var unrelated = Git("commit-tree", Git("rev-parse", "HEAD^{tree}"), "-p", initial, "-m", "unrelated");
        Git("switch", "-q", "develop");
        var oldTip = CommitFile("old-tip.txt", "old integration tip");
        Git("update-ref", "refs/remotes/origin/develop", oldTip);

        var log = new PublicationLog();
        var git = CreateService(log);
        var deliveries = new[] { initial, oldTip, delivery, tag, sideTip, unrelated };
        Assert.Equal(new[] { true, true, false, false, false, false },
            deliveries.Select(sha => Observed(git, sha, oldTip, exactCommit: true)));

        Git("merge", "-q", "--no-ff", "-m", "merge delivered", sideTip);
        var newTip = Git("rev-parse", "HEAD");
        Git("update-ref", "refs/remotes/origin/develop", newTip);
        var expected = deliveries.Select(sha => git.IsAncestor(_root, sha, newTip)).ToArray();
        Assert.Equal(new[] { true, true, true, true, true, false }, expected);
        Assert.Equal(2, CountGit(() => Assert.Equal(expected,
            deliveries.Select(sha => Observed(git, sha, newTip, exactCommit: true)))));
        Assert.Contains("cause=tip entries=3 gitProcesses=2", Assert.Single(log.Waves));

        // A stale caller and a fixed candidate can interleave with a branch poll.
        Assert.False(Observed(git, delivery, oldTip, exactCommit: true));
        Assert.False(git.IsObservedCandidateDeliveryPublished(_root, newTip, unrelated));
        Assert.Equal(0, CountGit(() => Assert.True(Observed(git, delivery, newTip, exactCommit: true))));
        Assert.Single(log.Waves);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public void FastForwardRechecksContentBothWaysAndKeepsActualAncestors()
    {
        var initial = Initialize();
        Git("switch", "-qc", "earlier");
        var earlier = CommitFile("earlier.txt", "earlier delivery");
        Git("switch", "-qc", "later", initial);
        var later = CommitFile("later.txt", "later delivery");
        var conflicting = CommitFile("base.txt", "delivery changes base");
        var stillConflicting = CommitFile("base.txt", "another delivery changes base");
        Git("switch", "-q", "develop");
        Git("cherry-pick", "-x", earlier);
        var squash = Git("rev-parse", "HEAD");
        var oldTip = CommitFile("base.txt", "develop changes base");

        var log = new PublicationLog();
        var git = CreateService(log);
        var deliveries = new[] { initial, earlier, later, conflicting, stillConflicting };
        Assert.Equal(new[] { true, true, false, false, false },
            deliveries.Select(sha => Observed(git, sha, oldTip)));

        Git("revert", "--no-edit", squash);
        Git("cherry-pick", "-x", later);
        var newTip = CommitFile("base.txt", "delivery changes base");
        var expected = deliveries.Select(sha => git.IsDeliveryPublished(_root, sha, newTip)).ToArray();
        Assert.Equal(new[] { true, false, true, true, false }, expected);
        Assert.Equal(4, CountGit(() => Assert.Equal(expected,
            deliveries.Select(sha => Observed(git, sha, newTip)))));
        Assert.Contains("cause=tip entries=4 gitProcesses=4", Assert.Single(log.Waves));
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public void NonFastForwardRecomputesEveryCachedDelivery()
    {
        var initial = Initialize();
        var oldTip = CommitFile("delivery.txt", "delivery");
        var log = new PublicationLog();
        var git = CreateService(log);
        Assert.True(Observed(git, oldTip, oldTip));
        Assert.True(Observed(git, initial, oldTip, exactCommit: true));

        Git("switch", "-qc", "rewritten", initial);
        var newTip = CommitFile("rewritten.txt", "rewritten");
        Git("update-ref", "refs/remotes/origin/develop", newTip);
        Assert.Equal(git.IsDeliveryPublished(_root, oldTip, newTip), Observed(git, oldTip, newTip));
        Assert.False(Observed(git, oldTip, newTip));
        Assert.Equal(git.IsAncestor(_root, initial, newTip), Observed(git, initial, newTip, exactCommit: true));
        Assert.Contains("cause=tip entries=2 ", Assert.Single(log.Waves));
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public void LooseAndPackedReplacementChangesInvalidateButPackingAnExistingReplacementDoesNot()
    {
        var initial = Initialize();
        var tip = CommitFile("tip.txt", "tip");
        var replacement = Git("commit-tree", Git("rev-parse", "HEAD^{tree}"), "-m", "replacement without a parent");
        var log = new PublicationLog();
        var git = CreateService(log);
        Assert.True(Observed(git, initial, tip, exactCommit: true));

        Git("replace", tip, replacement);
        Assert.False(git.IsAncestor(_root, initial, tip));
        Assert.False(Observed(git, initial, tip, exactCommit: true));
        Assert.Contains("cause=packed-refs/refs/replace entries=1 ", Assert.Single(log.Waves));

        Git("pack-refs", "--all");
        Assert.Equal(0, CountGit(() => Assert.False(Observed(git, initial, tip, exactCommit: true))));
        Assert.Single(log.Waves);

        Git("replace", "-d", tip);
        Assert.True(git.IsAncestor(_root, initial, tip));
        Assert.True(Observed(git, initial, tip, exactCommit: true));
        Assert.Equal(2, log.Waves.Count);
    }

    [Theory]
    [InlineData("shallow")]
    [InlineData("info/grafts")]
    [Trait("Category", "MachineBound")]
    public void HistoryBoundaryContentsInvalidateAtAFixedTip(string relativePath)
    {
        var initial = Initialize();
        var tip = CommitFile("tip.txt", "tip");
        var log = new PublicationLog();
        var git = CreateService(log);
        Assert.True(Observed(git, initial, tip, exactCommit: true));

        var path = Path.Combine(_root, ".git", relativePath);
        File.WriteAllText(path, tip + "\n");
        Assert.False(git.IsAncestor(_root, initial, tip));
        Assert.False(Observed(git, initial, tip, exactCommit: true));
        Assert.Contains($"cause={Path.GetFileName(path)} entries=1 ", Assert.Single(log.Waves));

        File.WriteAllText(path, initial + "\n");
        Assert.True(git.IsAncestor(_root, initial, tip));
        Assert.True(Observed(git, initial, tip, exactCommit: true));
        Assert.Equal(2, log.Waves.Count);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public void OnlyEffectiveMergeConfigInvalidatesContentAndKeepsExactAnswers()
    {
        Initialize();
        var initial = CommitFile(".gitattributes", "base.txt merge=publication-test");
        Git("switch", "-qc", "delivery");
        var delivery = CommitFile("base.txt", "delivery");
        Git("switch", "-q", "develop");
        var tip = CommitFile("base.txt", "develop");
        var included = Path.Combine(_root, "drivers.conf");
        Git("config", "include.path", included);
        Git("config", "--file", included, "merge.publication-test.driver", "false");

        var log = new PublicationLog();
        var git = CreateService(log);
        Assert.False(Observed(git, delivery, tip));
        Assert.False(Observed(git, delivery, tip, exactCommit: true));
        Assert.True(Observed(git, initial, tip, exactCommit: true));

        Git("branch", "unrelated");
        Git("pack-refs", "--all");
        Assert.Equal(0, CountGit(() => Assert.False(Observed(git, delivery, tip))));
        Git("config", "user.name", "Unrelated name");
        Assert.Equal(1, CountGit(() => Assert.False(Observed(git, delivery, tip))));
        Assert.Empty(log.Waves);

        Git("config", "--file", included, "merge.publication-test.driver", "true");
        Assert.True(git.IsDeliveryPublished(_root, delivery, tip));
        Assert.True(Observed(git, delivery, tip));
        Assert.Equal(0, CountGit(() =>
        {
            Assert.False(Observed(git, delivery, tip, exactCommit: true));
            Assert.True(Observed(git, initial, tip, exactCommit: true));
        }));
        Assert.Contains("cause=config entries=1 gitProcesses=3", Assert.Single(log.Waves));
    }

    private bool Observed(GitService git, string delivery, string tip, bool exactCommit = false)
        => git.IsObservedDeliveryPublished(_root, delivery, tip, exactCommit, publicationBranch: "develop");

    private static int CountGit(Action action)
    {
        using var telemetry = GitProcessTelemetry.BeginRequest("test/publication-observation", NullLogger.Instance);
        action();
        return GitProcessTelemetry.CurrentTally()!.Value.Spawns;
    }

    private string Initialize()
    {
        Git("init", "-q", "-b", "develop");
        Git("config", "user.name", "Publication Test");
        Git("config", "user.email", "publication@example.com");
        return CommitFile("base.txt", "base");
    }

    private string CommitFile(string path, string content)
    {
        File.WriteAllText(Path.Combine(_root, path), content + "\n");
        Git("add", "--", path);
        Git("commit", "-qm", content);
        return Git("rev-parse", "HEAD");
    }

    private string Git(params string[] args)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = _root,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        var result = GitProcessBoundary.Run(start);
        Assert.True(result.Success, result.StandardError);
        return result.StandardOutput.Trim();
    }

    private static GitService CreateService(ILogger<GitService>? logger = null)
    {
        var config = new ConfigurationBuilder().Build();
        var summary = new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config);
        var scanner = new TaskScannerService(config, NullLogger<TaskScannerService>.Instance, summary);
        return new GitService(logger ?? NullLogger<GitService>.Instance, scanner, config);
    }

    private sealed class PublicationLog : ILogger<GitService>
    {
        internal readonly List<string> Waves = [];

        public bool IsEnabled(LogLevel level) => true;
        public IDisposable? BeginScope<T>(T state) where T : notnull => null;

        public void Log<T>(LogLevel level, EventId eventId, T state, Exception? exception,
            Func<T, Exception?, string> formatter)
        {
            var message = formatter(state, exception);
            if (message.StartsWith("Git publication recompute ", StringComparison.Ordinal)) Waves.Add(message);
        }
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
