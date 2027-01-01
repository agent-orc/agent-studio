using AgentRunner;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TestSupport;
using Xunit;

namespace AgentRunner.Tests;

/// <summary>
/// AGT-5512: a clean repeat, clean baseline or target merge prepares into its
/// own cache root of about 2.9 GB. Three reviews filled 56 GB because that
/// root stayed until the attempt ended.
/// </summary>
public sealed class RemoteReviewWorkspacePreparationCacheTests : RemoteReviewWorkspaceTests
{
    private const string IntegrationRef = "refs/heads/main";
    private const string ResultRef = "refs/heads/task/new-failure";

    private string Observed => Path.Combine(_root, "preparation-roots.txt");

    /// <summary>
    /// Appends the checkout name, its preparation cache root and the names of
    /// all roots that exist, as seen by the process that runs in the checkout.
    /// </summary>
    private string Observe =>
        "root=\"${NUGET_PACKAGES%%/" + ProjectPreparationCacheSweep.RunsDirectoryName + "/*}\"; " +
        $"test -d \"$root\" && echo \"$(basename \"$PWD\")|$root|$(ls \"$(dirname \"$root\")\" | tr '\\n' ' ')\" >> '{Observed}'; ";

    private string SharedRoot(RemoteReviewWorkspace workspace) => Path.Combine(PreparationRoot(workspace), "shared");

    private static string PreparationRoot(RemoteReviewWorkspace workspace)
        => Path.Combine(workspace.CachePath, "project-preparation");

    /// <summary>The own roots seen from checkouts named <paramref name="checkoutPrefix"/>; each was the only one at that time.</summary>
    private string[] OwnRoots(string checkoutPrefix)
    {
        var rows = File.ReadAllLines(Observed).Select(line => line.Split('|'))
            .Where(row => row[0].StartsWith(checkoutPrefix, StringComparison.Ordinal)).ToArray();
        Assert.NotEmpty(rows);
        Assert.All(rows, row =>
        {
            Assert.Contains("-project-prepare-", Path.GetFileName(row[1]));
            Assert.Equal(
                new[] { Path.GetFileName(row[1]), "shared" }.Order(StringComparer.Ordinal),
                row[2].Split(' ', StringSplitOptions.RemoveEmptyEntries).Order(StringComparer.Ordinal));
        });
        return rows.Select(row => row[1]).Distinct().ToArray();
    }

    /// <summary>A delivery whose first run fails; <paramref name="inRepeat"/> runs in the clean repeat before it passes.</summary>
    private async Task<RemoteReviewWorkspace> CleanRepeatWorkspaceAsync(
        string attemptId, int portBase, string inRepeat = "", string prepare = "exit 0", Action<string>? log = null)
    {
        await SeedOriginWithFilesAsync(new Dictionary<string, string>
        {
            [".agent-studio/project.yml"] = PrepareDefinition,
            [".agent-studio/prepare"] = $"#!/bin/sh\n{prepare}\n",
        });
        var (_, sha) = await SeedSubjectBranchWithFileAsync("task/new-failure", "product.txt", "subject product");
        var command = BaselineCommand(
            Observe + "case \"$PWD\" in */repository) " +
            $"cat '{RepeatFixture("vitest-default-failed.stdout.txt")}'; " +
            $"cat '{RepeatFixture("vitest-default-failed.stderr.txt")}' >&2; exit 1;; " +
            $"*/clean-repeat-*) {inRepeat} ;; esac; " +
            $"cat '{RepeatFixture("vitest-verbose-passed.stdout.txt")}'; exit 0");
        var (workspace, _) = Workspace(attemptId, sha, [command], portBase,
            resultRef: ResultRef, integrationRef: IntegrationRef, log: log);
        await workspace.PrepareAsync(null!, default);
        return workspace;
    }

    [SkippableFact]
    public async Task Clean_repeat_removes_its_own_preparation_cache_and_keeps_the_shared_one()
    {
        PlatformGate.LinuxOnly("the declared prepare command is a shell script");
        var workspace = await CleanRepeatWorkspaceAsync("own-cache-repeat", 26600, ":");

        var evidence = await workspace.ExecutePlanAsync(default);

        Assert.Equal("Pass", evidence.Outcome);
        Assert.Contains(evidence.Commands, item => item.Phase == "clean-repeat" && item.ExitCode == 0);
        Assert.Contains(evidence.Artifacts, item =>
            item.Name.StartsWith("clean-repeat-project-prepare-", StringComparison.Ordinal));
        // A passing repeat is confirmed by a second one, which prepares its own root.
        var own = OwnRoots("clean-repeat-");
        Assert.Equal(2, own.Length);
        Assert.All(own, root => Assert.False(Directory.Exists(root)));
        Assert.Equal([SharedRoot(workspace)], Directory.GetDirectories(PreparationRoot(workspace)));
    }

    [SkippableTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Clean_baseline_and_target_merge_remove_their_own_preparation_caches(bool mergePasses)
    {
        PlatformGate.LinuxOnly("the declared prepare command is a shell script");
        await SeedOriginWithFilesAsync(new Dictionary<string, string>
        {
            [".agent-studio/project.yml"] = PrepareDefinition,
            [".agent-studio/prepare"] = "#!/bin/sh\nexit 0\n",
        });
        var (_, sha) = await SeedSubjectBranchWithFileAsync("task/new-failure", "delivery.txt", "delivery");
        var seed = Path.Combine(_root, "seed");
        await GitAsync(seed, "checkout", "main");
        await File.WriteAllTextAsync(Path.Combine(seed, "repaired.txt"), "repaired");
        await GitAsync(seed, "add", "repaired.txt");
        await GitAsync(seed, "-c", "user.name=Test", "-c", "user.email=test@example.invalid", "commit", "-m", "repair");
        await GitAsync(seed, "push", "origin", "main");
        var (workspace, _) = Workspace("own-cache-target-" + mergePasses, sha,
            [LintCommand(Observe + "test -f repaired.txt" + (mergePasses ? "" : " && ! test -f delivery.txt"))], 26610,
            resultRef: ResultRef, integrationRef: IntegrationRef);
        await workspace.PrepareAsync(null!, default);

        var evidence = await workspace.ExecutePlanAsync(default);

        Assert.Equal(mergePasses ? ReviewOutcomeKinds.IntegrationBranchDefect : "ProductFailure", evidence.Outcome);
        Assert.False(Directory.Exists(Assert.Single(OwnRoots("baseline-clean-"))));
        var merges = OwnRoots("target-merge-");
        Assert.Equal(mergePasses ? 1 : 2, merges.Length);
        Assert.All(merges, root => Assert.False(Directory.Exists(root)));
        Assert.Equal([SharedRoot(workspace)], Directory.GetDirectories(PreparationRoot(workspace)));
    }

    [SkippableFact]
    public async Task Failed_preparation_leaves_no_own_cache()
    {
        PlatformGate.LinuxOnly("the declared prepare command is a shell script");
        var workspace = await CleanRepeatWorkspaceAsync("own-cache-failed", 26620,
            prepare: $"case \"$PWD\" in */clean-repeat-*) {Observe} exit 3;; esac");

        var failure = await Assert.ThrowsAsync<ReviewInfrastructureException>(() => workspace.ExecutePlanAsync(default));

        Assert.Equal("ProjectPreparationFailed", failure.Classification);
        Assert.Contains("clean-repeat", failure.Message);
        Assert.False(Directory.Exists(Assert.Single(OwnRoots("clean-repeat-"))));
        Assert.Equal([SharedRoot(workspace)], Directory.GetDirectories(PreparationRoot(workspace)));
    }

    [SkippableTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Cancelled_run_leaves_no_own_cache(bool duringPreparation)
    {
        PlatformGate.LinuxOnly("the declared prepare command is a shell script");
        var started = Path.Combine(_root, "repeat-started");
        var block = $"touch '{started}'; sleep 120";
        var workspace = await CleanRepeatWorkspaceAsync("own-cache-cancelled-" + duringPreparation, 26630,
            inRepeat: duringPreparation ? ":" : block,
            prepare: duringPreparation ? $"case \"$PWD\" in */clean-repeat-*) {Observe} {block};; esac" : "exit 0");
        using var cancel = new CancellationTokenSource();

        var run = workspace.ExecutePlanAsync(cancel.Token);
        while (!File.Exists(started) && !run.IsCompleted) await Task.Delay(50);
        Assert.False(run.IsCompleted, "the clean repeat did not start");
        await cancel.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        Assert.False(Directory.Exists(Assert.Single(OwnRoots("clean-repeat-"))));
        Assert.Equal([SharedRoot(workspace)], Directory.GetDirectories(PreparationRoot(workspace)));
    }

    [SkippableFact]
    public async Task Failed_removal_is_logged_and_the_attempt_cleanup_is_the_second_chance()
    {
        PlatformGate.LinuxOnly("a read-only parent directory blocks the removal");
        Skip.If(Environment.IsPrivilegedProcess, "root bypasses directory write permissions");
        var log = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var repeated = Path.Combine(_root, "repeated");
        // The second and last repeat makes the parent read-only, so its own root cannot be unlinked.
        var workspace = await CleanRepeatWorkspaceAsync("own-cache-locked", 26640,
            $"if test -f '{repeated}'; then chmod a-w \"$(dirname \"$root\")\"; else touch '{repeated}'; fi",
            log: log.Enqueue);

        var evidence = await workspace.ExecutePlanAsync(default);

        Assert.Equal("Pass", evidence.Outcome);
        var own = Assert.Single(OwnRoots("clean-repeat-"), Directory.Exists);
        Assert.Contains(log, line => line.StartsWith("review isolated checkout removal failed step=", StringComparison.Ordinal)
            && line.Contains($"path={own}:", StringComparison.Ordinal));
        await workspace.CleanupAsync();
        Assert.False(Directory.Exists(workspace.AttemptRoot));
    }
}
