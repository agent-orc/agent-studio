using System.Diagnostics;
using System.Text.Json;
using AgentStudio.TestSupport;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

using Xunit;

namespace AgentStudio.Tests;

public sealed partial class MergeIntoDevelopRunnerTests
{
    [Fact]
    public void Run_LocalDelivery_DivergedIntegrationLane_ReportsHealingErrorInsteadOfMergingStale()
    {
        // The integration lane still carries a gated merge the push worker has
        // not published, and origin/develop moved on underneath it: a real
        // divergence. Merging onto either tip would silently drop the other's
        // commits, so the lane says so and merges nothing.
        var (repo, remote) = SeedRepoWithOrigin("develop-diverged");
        RunGit(repo, "checkout -q -b develop");
        RunGit(repo, "push -q -u origin develop");
        RunGit(repo, "checkout -q -b task/64a");
        File.WriteAllText(Path.Combine(repo, "first.txt"), "first delivery");
        Commit(repo, "feat: first delivery");
        RunGit(repo, "checkout -q -b task/64 develop");
        File.WriteAllText(Path.Combine(repo, "task.txt"), "task work");
        Commit(repo, "feat: task work");
        RunGit(repo, "checkout -q develop");
        var developBefore = RunGit(repo, "rev-parse develop").Out.Trim();

        var (git, log, settings) = BuildWithSettings(repo);
        var queue = new IntegrationPushQueue();
        var runner = new MergeIntoDevelopRunner(
            git, log, NullLogger<MergeIntoDevelopRunner>.Instance, pushQueue: queue, projectSettings: settings);
        var first = runner.Run("Fixture", "64a", BeginRun(log, repo, jobId: "64a"), repo, "develop");
        Assert.Equal(MergeIntoIntegrationOutcome.Merged, first.Outcome);
        var lane = GitService.IntegrationLaneRef("develop");
        Assert.Equal(first.MergedSha, RunGit(repo, $"rev-parse {lane}").Out.Trim());

        // Someone publishes straight to origin/develop before that push ran.
        RunGit(repo, "checkout -q -b origin-side develop");
        File.WriteAllText(Path.Combine(repo, "remote.txt"), "remote develop work");
        Commit(repo, "chore: remote develop work");
        RunGit(repo, "push -q origin origin-side:develop");
        RunGit(repo, "checkout -q develop");
        var remoteTip = RemoteSha(remote, "develop");

        var jobFolder = BeginRun(log, repo, jobId: "64");
        var outcome = runner.Run("Fixture", "64", jobFolder, repo, "develop");

        Assert.Equal(MergeIntoIntegrationOutcome.Error, outcome.Outcome);
        Assert.Contains(
            "Integration branch 'develop' diverged from origin",
            outcome.Error);
        Assert.Contains(lane, outcome.Error);
        Assert.Contains(RunGit(repo, "rev-parse task/64a").Out.Trim(), outcome.Error);
        Assert.Equal(first.MergedSha, RunGit(repo, $"rev-parse {lane}").Out.Trim());
        Assert.Equal(remoteTip, RemoteSha(remote, "develop"));
        Assert.Equal(developBefore, RunGit(repo, "rev-parse develop").Out.Trim());

        var step = ReadMergeStep(log, jobFolder);
        Assert.NotNull(step);
        Assert.Equal(PipelineStepStatus.Failed, step!.Status);
        Assert.Equal("error", step.Verdict);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Run_LocalDelivery_DivergedLaneWithPublishedDelivery_RestartsAtOrigin(bool patchEqual)
    {
        var (repo, remote) = SeedRepoWithOrigin("develop-published-lane");
        RunGit(repo, "checkout -q -b develop");
        RunGit(repo, "push -q -u origin develop");
        RunGit(repo, "checkout -q -b task/first");
        File.WriteAllText(Path.Combine(repo, "first.txt"), "first delivery");
        Commit(repo, "feat: first delivery");
        RunGit(repo, "checkout -q -b task/second develop");
        File.WriteAllText(Path.Combine(repo, "second.txt"), "second delivery");
        Commit(repo, "feat: second delivery");
        RunGit(repo, "checkout -q develop");

        var (git, log, settings) = BuildWithSettings(repo);
        var runner = new MergeIntoDevelopRunner(git, log,
            NullLogger<MergeIntoDevelopRunner>.Instance,
            pushQueue: new IntegrationPushQueue(), projectSettings: settings);
        var first = runner.Run("Fixture", "first", BeginRun(log, repo, "first"), repo, "develop");
        Assert.Equal(MergeIntoIntegrationOutcome.Merged, first.Outcome);
        var lane = GitService.IntegrationLaneRef("develop");

        RunGit(repo, "checkout -q -b operator-candidate develop");
        if (patchEqual)
            Assert.Equal(0, RunGit(repo, "cherry-pick task/first").Code);
        else
            RunGit(repo, "merge -q --no-ff -m published-first task/first");
        File.WriteAllText(Path.Combine(repo, "operator.txt"), "operator change");
        Commit(repo, "chore: operator candidate");
        RunGit(repo, "push -q origin operator-candidate:develop");
        RunGit(repo, "checkout -q develop");
        var published = RemoteSha(remote, "develop");
        Assert.NotEqual(first.MergedSha, published);

        var second = runner.Run("Fixture", "second", BeginRun(log, repo, "second"), repo, "develop");
        Assert.True(second.Outcome == MergeIntoIntegrationOutcome.Merged, second.Error);
        Assert.Equal(published, RunGit(repo, $"rev-parse {second.MergedSha}^1").Out.Trim());
        Assert.Equal(second.MergedSha, RunGit(repo, $"rev-parse {lane}").Out.Trim());
    }

    /// <summary>
    /// AGT-2996: commits someone made on the developer checkout's develop are
    /// not integration's business. The lane follows origin, so a local develop
    /// that diverged from origin no longer blocks deliveries, and it is neither
    /// merged into the delivery line nor moved.
    /// </summary>
    [Fact]
    public void Run_DeveloperDevelopDivergedFromOrigin_IntegratesOnThePublishedLine()
    {
        var (repo, remote) = SeedRepoWithOrigin("developer-develop-diverged");
        RunGit(repo, "checkout -q -b develop");
        RunGit(repo, "push -q -u origin develop");
        RunGit(repo, "checkout -q -b task/65");
        File.WriteAllText(Path.Combine(repo, "task.txt"), "task work");
        Commit(repo, "feat: task work");

        RunGit(repo, "checkout -q -b origin-side develop");
        File.WriteAllText(Path.Combine(repo, "remote.txt"), "remote develop work");
        Commit(repo, "chore: remote develop work");
        RunGit(repo, "push -q origin origin-side:develop");
        var remoteTip = RemoteSha(remote, "develop");

        RunGit(repo, "checkout -q develop");
        File.WriteAllText(Path.Combine(repo, "local.txt"), "local develop work");
        Commit(repo, "chore: local develop work");
        var developBefore = RunGit(repo, "rev-parse develop").Out.Trim();

        var (git, log, settings) = BuildWithSettings(repo);
        var queue = new IntegrationPushQueue();
        var jobFolder = BeginRun(log, repo, jobId: "65");
        var runner = new MergeIntoDevelopRunner(
            git, log, NullLogger<MergeIntoDevelopRunner>.Instance, pushQueue: queue, projectSettings: settings);

        var outcome = runner.Run("Fixture", "65", jobFolder, repo, "develop");

        Assert.Equal(MergeIntoIntegrationOutcome.Merged, outcome.Outcome);
        Assert.Equal(remoteTip, RunGit(repo, $"rev-parse {outcome.MergedSha}^1").Out.Trim());
        Assert.NotEqual(0, RunGit(repo, $"merge-base --is-ancestor {developBefore} {outcome.MergedSha}").Code);
        Assert.Equal(developBefore, RunGit(repo, "rev-parse develop").Out.Trim());
    }

    // ---- AGT-2996: the developer checkout's develop follows published results only ----

    /// <summary>
    /// Contract: a failing gate leaves the developer checkout's develop at the
    /// pre-merge tip - not only after the rollback, but for the whole gate
    /// window, which is when a push from that checkout used to publish the
    /// un-gated merge.
    /// </summary>
    [Fact]
    public async Task Contract_RedGate_DeveloperCheckoutDevelopStaysAtThePreMergeTip()
    {
        var (repo, remote) = SeedDevelopWithOriginAndTask("contract-red", "task/2996-red");
        var developBefore = RunGit(repo, "rev-parse refs/heads/develop").Out.Trim();
        string? developDuringGate = null;

        var (git, log, settings) = BuildWithSettings(repo);
        settings.SetBuildProfile("Fixture", new BuildProfile { BuildCmds = ["cd ."] });
        var gateRunner = new CapturingBuildTestGateRunner(
            new BuildTestGateResult(
                BuildTestGateVerdict.Fail, 1, 20, "CS0103: the merge does not compile",
                "backend build exit 1", true, false),
            duringRun: () => developDuringGate = RunGit(repo, "rev-parse refs/heads/develop").Out.Trim());
        var queue = new IntegrationPushQueue();
        var jobFolder = BeginRun(log, repo, jobId: "2996-red");
        var runner = new MergeIntoDevelopRunner(
            git, log, NullLogger<MergeIntoDevelopRunner>.Instance,
            pushQueue: queue,
            projectSettings: settings,
            preDevelopBuildGate: new PreDevelopBuildGate(gateRunner),
            preDevelopTimeout: TimeSpan.FromSeconds(30));

        var outcome = await runner.RunAsync(
            "Fixture", "2996-red", jobFolder, repo, "develop", CancellationToken.None);

        Assert.Equal(MergeIntoIntegrationOutcome.GateFailed, outcome.Outcome);
        Assert.NotEqual(developBefore, gateRunner.Request!.ExpectedSha);
        Assert.Equal(developBefore, developDuringGate);
        Assert.Equal(developBefore, RunGit(repo, "rev-parse refs/heads/develop").Out.Trim());
        Assert.Equal(developBefore, RemoteSha(remote, "develop"));
        Assert.Equal(
            developBefore,
            RunGit(repo, $"rev-parse {GitService.IntegrationLaneRef("develop")}").Out.Trim());
        Assert.False(File.Exists(Path.Combine(repo, "task.txt")));
        Assert.Equal(string.Empty, RunGit(repo, "status --porcelain").Out.Trim());
        Assert.False(queue.Reader.TryRead(out _), "a gate-blocked merge must never enqueue a push");
    }

    /// <summary>
    /// Contract: a passing gate advances the developer checkout's develop to
    /// the pushed SHA, and only once the integration push worker has published
    /// it. Between the green gate and the push, develop is still untouched.
    /// </summary>
    [Fact]
    public async Task Contract_GreenGate_DeveloperCheckoutDevelopAdvancesToThePushedShaAfterThePush()
    {
        var (repo, remote) = SeedDevelopWithOriginAndTask("contract-green", "task/2996-green");
        var developBefore = RunGit(repo, "rev-parse refs/heads/develop").Out.Trim();
        string? developDuringGate = null;

        var (git, log, settings) = BuildWithSettings(repo);
        settings.SetBuildProfile("Fixture", new BuildProfile { BuildCmds = ["cd ."] });
        var gateRunner = new CapturingBuildTestGateRunner(
            new BuildTestGateResult(
                BuildTestGateVerdict.Ok, 0, 20, "", "verify gate passed (build-profile)", true, false),
            duringRun: () => developDuringGate = RunGit(repo, "rev-parse refs/heads/develop").Out.Trim());
        var queue = new IntegrationPushQueue();
        var jobFolder = BeginRun(log, repo, jobId: "2996-green");
        var runner = new MergeIntoDevelopRunner(
            git, log, NullLogger<MergeIntoDevelopRunner>.Instance,
            pushQueue: queue,
            projectSettings: settings,
            preDevelopBuildGate: new PreDevelopBuildGate(gateRunner),
            preDevelopTimeout: TimeSpan.FromSeconds(30));

        var outcome = await runner.RunAsync(
            "Fixture", "2996-green", jobFolder, repo, "develop", CancellationToken.None);

        Assert.Equal(MergeIntoIntegrationOutcome.Merged, outcome.Outcome);
        Assert.Equal(developBefore, developDuringGate);
        Assert.Equal(developBefore, RunGit(repo, "rev-parse refs/heads/develop").Out.Trim());
        Assert.Equal(developBefore, RemoteSha(remote, "develop"));
        Assert.True(queue.Reader.TryRead(out var queued));
        Assert.Equal(outcome.MergedSha, queued!.ApprovedSha);

        var worker = new IntegrationPushWorker(queue, runner, NullLogger<IntegrationPushWorker>.Instance);
        await worker.ProcessAsync(queued, CancellationToken.None);

        Assert.Equal("pushed", ReadPushStep(log, jobFolder)!.Verdict);
        Assert.Equal(outcome.MergedSha, RemoteSha(remote, "develop"));
        Assert.Equal(outcome.MergedSha, RunGit(repo, "rev-parse refs/heads/develop").Out.Trim());
        // The checkout holds develop, so its working tree followed the branch.
        Assert.Equal("task work", File.ReadAllText(Path.Combine(repo, "task.txt")));
        Assert.Equal(string.Empty, RunGit(repo, "status --porcelain").Out.Trim());
    }

    [Theory]
    [InlineData("dirty")]
    [InlineData("lock")]
    public async Task PushIntegrationBranch_ReleaseError_RecordsCheckoutWarningAfterSuccessfulPush(string obstacle)
    {
        var (repo, remote) = SeedDevelopWithOriginAndTask("release-error", "task/2996-release-error");
        var before = RunGit(repo, "rev-parse refs/heads/develop").Out.Trim();
        var published = RunGit(repo, "rev-parse refs/heads/task/2996-release-error").Out.Trim();
        RunGit(repo, $"update-ref {GitService.IntegrationLaneRef("develop")} {published}");

        // The push writes origin/develop while checkout sync is obstructed.
        var lockPath = Path.Combine(repo, ".git", "index.lock");
        if (obstacle == "lock") File.WriteAllText(lockPath, "locked by another local operation");
        else File.WriteAllText(Path.Combine(repo, "task.txt"), "operator edit in flight");
        var indexBefore = File.ReadAllBytes(Path.Combine(repo, ".git", "index"));
        var fileBefore = File.Exists(Path.Combine(repo, "task.txt"))
            ? File.ReadAllText(Path.Combine(repo, "task.txt")) : null;
        var entries = new List<(LogLevel Level, string Message)>();
        var (git, log) = Build(repo);
        var jobFolder = BeginRun(log, repo, jobId: "2996-release-error");
        var runner = new MergeIntoDevelopRunner(
            git, log, new CollectingLogger<MergeIntoDevelopRunner>(entries));

        var result = await runner.PushIntegrationBranchAsync(
            "Fixture", "2996-release-error", jobFolder, repo, "develop", approvedSha: published);

        Assert.True(result.Success, result.Error);
        Assert.Equal("pushed", result.Status);
        Assert.Equal(published, RemoteSha(remote, "develop"));
        Assert.Equal(before, RunGit(repo, "rev-parse refs/heads/develop").Out.Trim());
        Assert.Equal(indexBefore, File.ReadAllBytes(Path.Combine(repo, ".git", "index")));
        Assert.Equal(fileBefore, File.Exists(Path.Combine(repo, "task.txt"))
            ? File.ReadAllText(Path.Combine(repo, "task.txt")) : null);
        var warning = Assert.Single(entries, entry =>
            entry.Level == LogLevel.Information && entry.Message.Contains("was not released", StringComparison.Ordinal));
        Assert.Contains(published, warning.Message);
        Assert.Contains(repo, warning.Message);
        Assert.Contains(obstacle == "lock" ? "index.lock" : "untracked", warning.Message, StringComparison.OrdinalIgnoreCase);
        var checkout = git.GetDeveloperCheckoutStatus(repo, "develop");
        Assert.Equal("behind", checkout.Status);
        Assert.True(checkout.Behind > 0);
        var step = ReadPushStep(log, jobFolder);
        Assert.NotNull(step);
        Assert.Equal(PipelineStepStatus.Passed, step!.Status);
        Assert.Equal("pushed", step.Verdict);
        Assert.Contains("was not released", step.Reason);
        Assert.Contains(obstacle == "lock" ? "index.lock" : "untracked", step.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("checkout/sync", step.Reason);
        Assert.Contains(published, step.VerdictSummary);
    }

    /// <summary>
    /// Someone committed on the developer checkout's develop while the
    /// delivery was integrating. The push publishes the gated result, but the
    /// checkout keeps its commit: the lane warns with both SHAs and does not
    /// touch the branch.
    /// </summary>
    [Fact]
    public async Task Release_CheckoutAheadOfOrigin_IsLeftUntouchedWithAWarningNamingBothShas()
    {
        var (repo, remote) = SeedDevelopWithOriginAndTask("release-local-ahead", "task/2996-ahead");
        var originBefore = RemoteSha(remote, "develop");
        File.WriteAllText(Path.Combine(repo, "local.txt"), "committed in the checkout");
        Commit(repo, "chore: local commit on develop");
        var localAhead = RunGit(repo, "rev-parse refs/heads/develop").Out.Trim();

        var entries = new List<(LogLevel Level, string Message)>();
        var (git, log, settings) = BuildWithSettings(repo, new CollectingLogger<GitService>(entries));
        var queue = new IntegrationPushQueue();
        var jobFolder = BeginRun(log, repo, jobId: "2996-ahead");
        var runner = new MergeIntoDevelopRunner(
            git, log, NullLogger<MergeIntoDevelopRunner>.Instance, pushQueue: queue, projectSettings: settings);

        var outcome = runner.Run("Fixture", "2996-ahead", jobFolder, repo, "develop");
        Assert.Equal(MergeIntoIntegrationOutcome.Merged, outcome.Outcome);
        Assert.Equal(originBefore, RunGit(repo, $"rev-parse {outcome.MergedSha}^1").Out.Trim());
        Assert.True(queue.Reader.TryRead(out var queued));
        await new IntegrationPushWorker(queue, runner, NullLogger<IntegrationPushWorker>.Instance)
            .ProcessAsync(queued!, CancellationToken.None);

        Assert.Equal(outcome.MergedSha, RemoteSha(remote, "develop"));
        Assert.Equal(localAhead, RunGit(repo, "rev-parse refs/heads/develop").Out.Trim());
        Assert.Equal("committed in the checkout", File.ReadAllText(Path.Combine(repo, "local.txt")));
        var warning = Assert.Single(entries, entry =>
            entry.Level == LogLevel.Warning && entry.Message.Contains("is ahead of origin/develop", StringComparison.Ordinal));
        Assert.Contains(localAhead, warning.Message);
        Assert.Contains(outcome.MergedSha!, warning.Message);
    }
}
