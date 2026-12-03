using System.Diagnostics;
using AgentStudio.Git;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-4657: the read-only conflict check of a queued delivery against a
/// published tip, on real repositories.
/// </summary>
public sealed class QueuedDeliveryPrecheckGitTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "queued-precheck-" + Guid.NewGuid().ToString("N"));
    private readonly string _repo;
    private readonly string _base;

    public QueuedDeliveryPrecheckGitTests()
    {
        _repo = Path.Combine(_root, "repo");
        Directory.CreateDirectory(_root);
        Git(_root, "init", "-q", "-b", "develop", _repo);
        Git(_repo, "config", "user.name", "Test");
        Git(_repo, "config", "user.email", "test@example.invalid");
        _base = Commit("shared.txt", "one\ntwo\nthree\n", "base");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"cleanup of {_root} failed: {ex.Message}");
        }
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public void ConflictingLinearDelivery_ReturnsTheLaneReceiptAndChangesNoRefOrCheckout()
    {
        var delivery = Branch("delivery", "shared.txt", "one\ndelivery\nthree\n");
        var tip = Commit("shared.txt", "one\nlane\nthree\n", "lane moved");
        File.WriteAllText(Path.Combine(_repo, "untracked.txt"), "local edit\n");
        var refsBefore = Git(_repo, "for-each-ref", "--format=%(refname) %(objectname)");
        var statusBefore = Git(_repo, "status", "--porcelain=v2", "--branch");
        var worktreesBefore = Git(_repo, "worktree", "list", "--porcelain");

        var check = Service().PrecheckQueuedDelivery(_repo, "develop", tip, delivery);

        Assert.Equal(QueuedDeliveryPrecheckVerdict.Conflict, check.Verdict);
        var result = Assert.IsType<MergeIntoIntegrationResult>(check.Result);
        Assert.Equal(MergeIntoIntegrationOutcome.AgentRoundRequired, result.Outcome);
        Assert.Equal(["shared.txt"], result.ConflictedFiles);
        var report = Assert.IsType<IntegrationConflictReport>(result.ConflictReport);
        Assert.Equal(tip, report.IntegrationTipSha);
        Assert.Equal(delivery, report.DeliverySha);
        Assert.Equal(["direct-merge", "mechanical-merge", "rebase-fallback"], report.Stages.Select(stage => stage.Stage));
        Assert.Equal(report.RenderDetail(), result.Error);
        Assert.Equal(refsBefore, Git(_repo, "for-each-ref", "--format=%(refname) %(objectname)"));
        Assert.Equal(statusBefore, Git(_repo, "status", "--porcelain=v2", "--branch"));
        Assert.Equal(worktreesBefore, Git(_repo, "worktree", "list", "--porcelain"));
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public void DisjointDelivery_IsClean()
    {
        var delivery = Branch("delivery", "other.txt", "delivery\n");
        var tip = Commit("shared.txt", "one\nlane\nthree\n", "lane moved");

        var check = Service().PrecheckQueuedDelivery(_repo, "develop", tip, delivery);

        Assert.Equal(QueuedDeliveryPrecheckVerdict.Clean, check.Verdict);
        Assert.Null(check.Result);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public void DeliveryWithMergeCommits_UsesTheNetChangeReplay()
    {
        var delivery = Branch("delivery", "shared.txt", "one\ndelivery\nthree\n");
        Git(_repo, "checkout", "-q", "-b", "side", _base);
        Commit("side.txt", "side\n", "side");
        Git(_repo, "checkout", "-q", "delivery");
        Git(_repo, "merge", "-q", "--no-ff", "--no-edit", "side");
        delivery = Git(_repo, "rev-parse", "HEAD");
        Git(_repo, "checkout", "-q", "develop");
        var tip = Commit("shared.txt", "one\nlane\nthree\n", "lane moved");

        var check = Service().PrecheckQueuedDelivery(_repo, "develop", tip, delivery);

        Assert.Equal(QueuedDeliveryPrecheckVerdict.Conflict, check.Verdict);
        var report = Assert.IsType<IntegrationConflictReport>(check.Result!.ConflictReport);
        Assert.Equal("net-change-replay", Assert.Single(report.Stages).Stage);
        Assert.Equal(["shared.txt"], check.Result.ConflictedFiles);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public void RecordedRerereResolution_LeavesTheDecisionToTheLane()
    {
        var delivery = Branch("delivery", "shared.txt", "one\ndelivery\nthree\n");
        var tip = Commit("shared.txt", "one\nlane\nthree\n", "lane moved");
        // Record a resolution of exactly this conflict, as an earlier
        // mechanical merge with rerere would have, then return to the tip.
        Git(_repo, "-c", "rerere.enabled=true", "merge", "--no-edit", "delivery", allowFailure: true);
        File.WriteAllText(Path.Combine(_repo, "shared.txt"), "one\nlane\ndelivery\nthree\n");
        Git(_repo, "-c", "rerere.enabled=true", "rerere");
        Git(_repo, "merge", "--abort");
        Assert.Equal(tip, Git(_repo, "rev-parse", "HEAD"));

        var check = Service().PrecheckQueuedDelivery(_repo, "develop", tip, delivery);

        Assert.Equal(QueuedDeliveryPrecheckVerdict.Undecided, check.Verdict);
        Assert.Equal("mechanical-merge-may-resolve", check.Detail);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public void UnrelatedRerereResolution_StillReportsTheConflict()
    {
        Git(_repo, "checkout", "-q", "-b", "elsewhere", _base);
        Commit("shared.txt", "one\nolder\nthree\n", "older");
        Git(_repo, "checkout", "-q", "develop");
        var delivery = Branch("delivery", "shared.txt", "one\ndelivery\nthree\n");
        var tip = Commit("shared.txt", "one\nlane\nthree\n", "lane moved");
        Git(_repo, "-c", "rerere.enabled=true", "merge", "--no-edit", "elsewhere", allowFailure: true);
        File.WriteAllText(Path.Combine(_repo, "shared.txt"), "one\nresolved\nthree\n");
        Git(_repo, "-c", "rerere.enabled=true", "rerere");
        Git(_repo, "merge", "--abort");

        var check = Service().PrecheckQueuedDelivery(_repo, "develop", tip, delivery);

        Assert.Equal(QueuedDeliveryPrecheckVerdict.Conflict, check.Verdict);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public void RegisteredAppendOnlyFile_LeavesTheDecisionToTheLane()
    {
        Directory.CreateDirectory(Path.Combine(_repo, ".agent-studio", "append-only-registries"));
        File.WriteAllText(Path.Combine(_repo, ".agent-studio", "append-only-registries", "shared.json"),
            """{"path":"shared.txt","startMarker":"<!-- start -->","endMarker":"<!-- end -->"}""");
        var registered = Commit(".agent-studio/append-only-registries/shared.json",
            """{"path":"shared.txt","startMarker":"<!-- start -->","endMarker":"<!-- end -->"}""", "register");
        Git(_repo, "checkout", "-q", "-b", "delivery", registered);
        var delivery = Commit("shared.txt", "one\ndelivery\nthree\n", "delivery");
        Git(_repo, "checkout", "-q", "develop");
        var tip = Commit("shared.txt", "one\nlane\nthree\n", "lane moved");

        var check = Service().PrecheckQueuedDelivery(_repo, "develop", tip, delivery);

        Assert.Equal(QueuedDeliveryPrecheckVerdict.Undecided, check.Verdict);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public void DeliveryTheRebaseFallbackResolves_IsClean()
    {
        // As one merge the delivery conflicts with the lane; replayed commit by
        // commit, its first commit equals the lane change and the second
        // applies on top, so the lane would integrate it without an agent.
        Git(_repo, "checkout", "-q", "-b", "delivery");
        Commit("shared.txt", "one\nlane\nthree\n", "same as lane");
        var delivery = Commit("shared.txt", "one\nfinal\nthree\n", "final");
        Git(_repo, "checkout", "-q", "develop");
        var tip = Commit("shared.txt", "one\nlane\nthree\n", "lane moved");

        var check = Service().PrecheckQueuedDelivery(_repo, "develop", tip, delivery);

        Assert.Equal(QueuedDeliveryPrecheckVerdict.Clean, check.Verdict);
        Assert.Equal("rebase-fallback-clean", check.Detail);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public void MissingDeliveryObject_IsUndecided()
    {
        var tip = Commit("shared.txt", "one\nlane\nthree\n", "lane moved");

        var check = Service().PrecheckQueuedDelivery(_repo, "develop", tip, new string('a', 40));

        Assert.Equal(QueuedDeliveryPrecheckVerdict.Undecided, check.Verdict);
    }

    private string Branch(string name, string path, string content)
    {
        Git(_repo, "checkout", "-q", "-b", name);
        var sha = Commit(path, content, name);
        Git(_repo, "checkout", "-q", "develop");
        return sha;
    }

    private GitService Service()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>()).Build();
        var summary = new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config);
        var scanner = new TaskScannerService(config, NullLogger<TaskScannerService>.Instance, summary);
        return new GitService(NullLogger<GitService>.Instance, scanner, config);
    }

    private string Commit(string path, string content, string message)
    {
        var full = Path.Combine(_repo, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
        Git(_repo, "add", "-A", "--", path);
        Git(_repo, "commit", "-q", "--allow-empty", "-m", message);
        return Git(_repo, "rev-parse", "HEAD");
    }

    private static string Git(string cwd, params string[] args) => Git(cwd, args, allowFailure: false);

    private static string Git(string cwd, string a, string b, string c, string d, string e, bool allowFailure)
        => Git(cwd, [a, b, c, d, e], allowFailure);

    private static string Git(string cwd, string[] args, bool allowFailure)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = cwd,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0 && !allowFailure)
            throw new InvalidOperationException($"git {string.Join(' ', args)} failed: {error}");
        return output.Result.Trim();
    }
}

public sealed class QueuedDeliveryRerereTests
{
    [Fact]
    public void RerereConflictId_MatchesGitForNestedAndAncestorSections()
    {
        const string text = "a\n<<<<<<< ours\nz\n||||||| base\nb\n=======\ny\n>>>>>>> theirs\nc\n";
        // Sides are sorted and the base is dropped before hashing "y\n\0z\n\0".
        var expected = Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(
            System.Text.Encoding.UTF8.GetBytes("y\n\0z\n\0"))).ToLowerInvariant();
        Assert.Equal(expected, GitService.RerereConflictId(text));
        Assert.Null(GitService.RerereConflictId("no conflict\n"));
        Assert.Null(GitService.RerereConflictId("<<<<<<< ours\nunterminated\n"));
    }
}
