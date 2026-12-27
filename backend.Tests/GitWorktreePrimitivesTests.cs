using AgentStudio.TestSupport;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

using Xunit;
using static AgentStudio.Tests.WorktreeRepositorySeed;

namespace AgentStudio.Tests;

/// <summary>
/// ADR-0052 slice 1 (config + worktree plumbing in GitService): real-worktree
/// coverage for the new low-level git primitives that the parallel-task model
/// builds on - worktree add/remove, rebase-onto, fast-forward merge, and the
/// branch-parameterized push. Every test drives git against a throwaway temp
/// repo so the behaviour is exercised end to end, not mocked.
/// </summary>
public sealed class GitWorktreePrimitivesTests : IDisposable
{
    private readonly TempWorkspace _workspace = new("git-worktree-primitives");

    public void Dispose() => _workspace.Dispose();

    [Fact]
    public void WorktreeAdd_CreatesIsolatedWorktreeOnNewBranch()
    {
        var repo = SeedRepo("add");
        var git = BuildGitService(("Fixture", repo));
        var wtPath = _workspace.Combine("wt-add");

        var result = git.WorktreeAdd(repo, wtPath, "task/1", "main");

        Assert.True(result.Success, result.Error);
        Assert.Equal(wtPath, result.Path);
        Assert.True(Directory.Exists(wtPath));
        // The new branch exists and the seeded file is checked out in the worktree.
        Assert.Equal(0, RunGit(repo, "rev-parse --verify task/1").Code);
        Assert.True(File.Exists(Path.Combine(wtPath, "README.md")));
    }

    [Fact]
    public void ResolveIntegrationBranch_DefaultDevelopMissing_FallsBackToMain()
    {
        var repo = SeedRepo("main-only");
        var git = BuildGitService(("Fixture", repo));
        var wtPath = _workspace.Combine("wt-main-only");

        var resolved = git.ResolveIntegrationBranch(repo, "develop");
        var result = git.WorktreeAdd(repo, wtPath, "task/main-only", resolved);

        Assert.Equal("main", resolved);
        Assert.True(result.Success, result.Error);
        Assert.Equal(0, RunGit(repo, "rev-parse --verify task/main-only").Code);
        Assert.Equal(
            RunGit(repo, "rev-parse main").Out.Trim(),
            RunGit(wtPath, "rev-parse HEAD").Out.Trim());
    }

    [Fact]
    public void ResolveIntegrationBranch_ConfiguredBranchExists_WinsOverRepositoryDefault()
    {
        var repo = SeedRepo("configured-branch");
        var git = BuildGitService(("Fixture", repo));
        var wtPath = _workspace.Combine("wt-configured");

        RunGit(repo, "checkout -q -b integration");
        File.WriteAllText(Path.Combine(repo, "integration.txt"), "integration branch");
        Commit(repo, "feat: integration branch");
        var integrationTip = RunGit(repo, "rev-parse integration").Out.Trim();
        RunGit(repo, "checkout -q main");

        var resolved = git.ResolveIntegrationBranch(repo, "integration");
        var result = git.WorktreeAdd(repo, wtPath, "task/configured", resolved);

        Assert.Equal("integration", resolved);
        Assert.True(result.Success, result.Error);
        Assert.Equal(integrationTip, RunGit(wtPath, "rev-parse HEAD").Out.Trim());
    }

    [Fact]
    public void ResolveIntegrationBranch_UnconfiguredUsesOriginHeadEvenWhenDevelopExists()
    {
        var repo = SeedRepo("origin-head-main");
        var git = BuildGitService(("Fixture", repo));
        RunGit(repo, "checkout -q -b develop");
        RunGit(repo, "update-ref refs/remotes/origin/main refs/heads/main");
        RunGit(repo, "symbolic-ref refs/remotes/origin/HEAD refs/remotes/origin/main");

        var resolved = git.ResolveIntegrationBranch(repo, null);

        Assert.Equal("main", resolved);
    }

    [Fact]
    public void WorktreeAdd_PathWithSpaces_IsHandledByArgumentList()
    {
        var repo = SeedRepo("add-spaces");
        var git = BuildGitService(("Fixture", repo));
        var wtPath = _workspace.Combine("work tree with spaces");

        var result = git.WorktreeAdd(repo, wtPath, "task/2", "main");

        Assert.True(result.Success, result.Error);
        Assert.True(Directory.Exists(wtPath));
    }

    [Theory]
    [InlineData("-evil")]
    [InlineData("bad..name")]
    [InlineData("trailing/")]
    [InlineData("with space")]
    public void WorktreeAdd_InvalidBranchName_FailsWithoutTouchingGit(string branch)
    {
        var repo = SeedRepo("add-invalid-" + Math.Abs(branch.GetHashCode()));
        var git = BuildGitService(("Fixture", repo));
        var wtPath = _workspace.Combine("wt-invalid");

        var result = git.WorktreeAdd(repo, wtPath, branch, "main");

        Assert.False(result.Success);
        Assert.False(Directory.Exists(wtPath));
    }

    [Fact]
    public void WorktreeRemove_TearsDownTheWorktree()
    {
        var repo = SeedRepo("remove");
        var git = BuildGitService(("Fixture", repo));
        var wtPath = _workspace.Combine("wt-remove");
        Assert.True(git.WorktreeAdd(repo, wtPath, "task/3", "main").Success);

        var result = git.WorktreeRemove(repo, wtPath);

        Assert.True(result.Success, result.Error);
        Assert.False(Directory.Exists(wtPath));
        // Branch ref survives removal so the work can be integrated separately.
        Assert.Equal(0, RunGit(repo, "rev-parse --verify task/3").Code);
    }

    [Fact]
    public void RebaseOnto_ReplaysTaskBranchOnLatestIntegrationTip()
    {
        var repo = SeedRepo("rebase");
        var git = BuildGitService(("Fixture", repo));

        // main advances after the task branch was cut.
        var wtPath = _workspace.Combine("wt-rebase");
        Assert.True(git.WorktreeAdd(repo, wtPath, "task/4", "main").Success);
        File.WriteAllText(Path.Combine(wtPath, "task.txt"), "task work");
        Commit(wtPath, "feat: task work");

        File.WriteAllText(Path.Combine(repo, "main.txt"), "main moved");
        Commit(repo, "chore: advance main");
        var mainTip = RunGit(repo, "rev-parse main").Out.Trim();

        var result = git.RebaseOnto(wtPath, "main");

        Assert.True(result.Success, result.Error);
        // The task branch now descends from the new main tip (linear history).
        Assert.Equal(0, RunGit(wtPath, $"merge-base --is-ancestor {mainTip} HEAD").Code);
    }

    [Fact]
    public void RebaseOnto_Conflict_AbortsAndLeavesWorktreeClean()
    {
        var repo = SeedRepo("rebase-conflict");
        var git = BuildGitService(("Fixture", repo));

        var wtPath = _workspace.Combine("wt-conflict");
        Assert.True(git.WorktreeAdd(repo, wtPath, "task/5", "main").Success);
        File.WriteAllText(Path.Combine(wtPath, "shared.txt"), "task version");
        Commit(wtPath, "feat: task edits shared");

        // main edits the same file differently -> rebase must conflict.
        File.WriteAllText(Path.Combine(repo, "shared.txt"), "main version");
        Commit(repo, "chore: main edits shared");

        var result = git.RebaseOnto(wtPath, "main");

        Assert.False(result.Success);
        // The rebase was aborted: no rebase is in progress in the worktree.
        Assert.NotEqual(0, RunGit(wtPath, "rev-parse --verify REBASE_HEAD").Code);
    }

    [Fact]
    public void MergeFastForward_FoldsRebasedBranchIntoIntegration()
    {
        var repo = SeedRepo("ff");
        var git = BuildGitService(("Fixture", repo));

        // Task branch is a pure descendant of main, so main can fast-forward.
        var wtPath = _workspace.Combine("wt-ff");
        Assert.True(git.WorktreeAdd(repo, wtPath, "task/6", "main").Success);
        File.WriteAllText(Path.Combine(wtPath, "task.txt"), "task work");
        Commit(wtPath, "feat: task work");
        var taskTip = RunGit(wtPath, "rev-parse HEAD").Out.Trim();

        // repo has main checked out; fast-forward it to the task branch tip.
        var result = git.MergeFastForward(repo, "task/6");

        Assert.True(result.Success, result.Error);
        Assert.Equal(taskTip, RunGit(repo, "rev-parse main").Out.Trim());
    }

    [Fact]
    public void MergeFastForward_NonFastForward_FailsWithoutMergeCommit()
    {
        var repo = SeedRepo("ff-no");
        var git = BuildGitService(("Fixture", repo));

        var wtPath = _workspace.Combine("wt-ff-no");
        Assert.True(git.WorktreeAdd(repo, wtPath, "task/7", "main").Success);
        File.WriteAllText(Path.Combine(wtPath, "task.txt"), "task work");
        Commit(wtPath, "feat: task work");

        // main diverges, so the task branch is no longer a fast-forward.
        File.WriteAllText(Path.Combine(repo, "main.txt"), "main diverged");
        Commit(repo, "chore: diverge main");
        var mainTipBefore = RunGit(repo, "rev-parse main").Out.Trim();

        var result = git.MergeFastForward(repo, "task/7");

        Assert.False(result.Success);
        // No merge commit was created; main is exactly where it was.
        Assert.Equal(mainTipBefore, RunGit(repo, "rev-parse main").Out.Trim());
    }

    [Fact]
    public async Task PushShaAsync_InvalidTargetBranch_IsRejectedBeforeAnyGitCall()
    {
        var repo = SeedRepo("push-guard");
        var git = BuildGitService(("Fixture", repo));
        var sha = RunGit(repo, "rev-parse HEAD").Out.Trim();

        var result = await git.PushShaAsync(sha, repo, default, targetBranch: "-not-a-branch");

        Assert.False(result.Success);
        Assert.Equal("invalid-branch", result.Status);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task PushShaWithRetry_without_an_origin_fails_without_waiting()
    {
        var repo = SeedRepo("push-no-origin");
        var git = BuildGitService(("Fixture", repo));
        var sha = RunGit(repo, "rev-parse HEAD").Out.Trim();

        var result = await git.PushShaWithRetryAsync(sha, repo, targetBranch: "task/no-origin",
            retryDelay: TimeSpan.FromHours(1)).WaitAsync(TimeSpan.FromSeconds(60));

        Assert.False(result.Success);
        Assert.Equal("failed", result.Status);
        Assert.False(string.IsNullOrWhiteSpace(result.Error));
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task PushShaWithRetry_retries_when_the_origin_cannot_be_reached()
    {
        var repo = SeedRepo("push-origin-away");
        Assert.Equal(0, RunGit(repo, $"remote add origin \"{_workspace.Combine("missing.git")}\"").Code);
        var logger = new CapturingLogger<GitService>();
        var git = BuildGitService(logger, ("Fixture", repo));
        var sha = RunGit(repo, "rev-parse HEAD").Out.Trim();

        var result = await git.PushShaWithRetryAsync(sha, repo, targetBranch: "task/origin-away",
            attempts: 3, retryDelay: TimeSpan.Zero);

        Assert.False(result.Success);
        Assert.Equal(2, logger.Entries.Count(entry => entry.Any(item =>
            item.Key == "{OriginalFormat}"
            && item.Value?.ToString()?.Contains("retrying attempt", StringComparison.Ordinal) == true)));
    }

    [Theory]
    [InlineData("main")]
    [InlineData("develop")]
    public async Task PushShaAsync_PushesToRequestedBranch(string targetBranch)
    {
        var repo = SeedRepo("push-" + targetBranch);
        var bare = _workspace.Combine("remote-" + targetBranch + ".git");
        Assert.Equal(0, RunGit(_workspace.Path, $"init -q --bare \"{bare}\"").Code);
        Assert.Equal(0, RunGit(repo, $"remote add origin \"{bare}\"").Code);
        var sha = RunGit(repo, "rev-parse HEAD").Out.Trim();

        var git = BuildGitService(("Fixture", repo));
        var result = await git.PushShaAsync(sha, repo, default, targetBranch: targetBranch);

        Assert.True(result.Success, result.Error);
        // The remote is bare; safe.bareRepository=explicit means we must name
        // the git dir explicitly rather than cd into it.
        Assert.Equal(sha, RunGit(_workspace.Path, $"--git-dir=\"{bare}\" rev-parse refs/heads/{targetBranch}").Out.Trim());
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Protected_develop_routes_only_an_approved_candidate_to_the_platform_command()
    {
        if (!OperatingSystem.IsLinux()) return;
        var repo = SeedRepo("protected-publication");
        var remote = _workspace.Combine("protected-publication.git");
        var command = _workspace.Combine("publish-fixture");
        var calls = _workspace.Combine("publication-calls");
        const string repository = "https://github.com/example-fixture/protected.git";
        Assert.Equal(0, RunGit(_workspace.Path, $"init -q --bare \"{remote}\"").Code);
        Assert.Equal(0, RunGit(repo, $"config url.\"{remote}\".insteadOf {repository}").Code);
        Assert.Equal(0, RunGit(repo, $"remote add origin {repository}").Code);
        Assert.Equal(0, RunGit(repo, "checkout -q -b develop").Code);
        Assert.Equal(0, RunGit(repo, "push -q -u origin develop").Code);
        var original = RunGit(repo, "rev-parse HEAD").Out.Trim();
        File.WriteAllText(Path.Combine(repo, "candidate.txt"), "reviewed candidate");
        Commit(repo, "test: create candidate");
        var candidate = RunGit(repo, "rev-parse HEAD").Out.Trim();
        File.WriteAllText(command, $"#!/bin/sh\nprintf '%s\\n' \"$@\" > '{calls}'\nexit 42\n");
        File.SetUnixFileMode(command, UnixFileMode.UserRead | UnixFileMode.UserExecute);

        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["RepositorySecurity:PlatformRepository"] = repository,
            ["RepositorySecurity:PlatformGitCommand"] = command,
        }).Build();
        var summary = new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config);
        var scanner = new TaskScannerService(config, NullLogger<TaskScannerService>.Instance, summary);
        var git = new GitService(NullLogger<GitService>.Instance, scanner, config);

        var withoutGate = await git.PushIntegrationBranchAsync(repo, "develop");
        Assert.Equal("platform-push-required", withoutGate.Status);
        Assert.False(File.Exists(calls));

        var withGate = await git.PushIntegrationBranchAsync(repo, "develop", approvedSha: candidate);
        Assert.Equal("ci-review-required", withGate.Status);
        Assert.Equal(["push-integration", repo, repository, original, candidate], File.ReadAllLines(calls));
        Assert.Equal(original, RunGit(_workspace.Path, $"--git-dir=\"{remote}\" rev-parse develop").Out.Trim());
    }

    [Fact]
    public async Task PushShaAsync_MainWithDevelop_BlocksRawCandidate()
    {
        var repo = SeedRepo("push-main-lineage-guard");
        var bare = _workspace.Combine("remote-main-lineage-guard.git");
        Assert.Equal(0, RunGit(_workspace.Path, $"init -q --bare \"{bare}\"").Code);
        Assert.Equal(0, RunGit(repo, $"remote add origin \"{bare}\"").Code);
        Assert.Equal(0, RunGit(repo, "push -q -u origin main").Code);
        var publishedTip = RunGit(repo, "rev-parse HEAD").Out.Trim();
        Assert.Equal(0, RunGit(repo, "branch develop").Code);
        Assert.Equal(0, RunGit(repo, "push -q -u origin develop").Code);

        File.WriteAllText(Path.Combine(repo, "raw-delivery.txt"), "raw delivery");
        Commit(repo, "feat: raw delivery");
        var rawCandidate = RunGit(repo, "rev-parse HEAD").Out.Trim();

        var git = BuildGitService(("Fixture", repo));
        var result = await git.PushShaAsync(rawCandidate, repo);

        Assert.False(result.Success);
        Assert.Equal("lineage-blocked", result.Status);
        Assert.Equal(publishedTip, RunGit(_workspace.Path, $"--git-dir=\"{bare}\" rev-parse refs/heads/main").Out.Trim());
        Assert.Equal(publishedTip, RunGit(_workspace.Path, $"--git-dir=\"{bare}\" rev-parse refs/heads/develop").Out.Trim());
    }

    [Fact]
    public async Task PushShaAsync_MainWithDevelop_AllowsExactPublishedDevelopTip()
    {
        var repo = SeedRepo("push-published-develop");
        var bare = _workspace.Combine("remote-published-develop.git");
        Assert.Equal(0, RunGit(_workspace.Path, $"init -q --bare \"{bare}\"").Code);
        Assert.Equal(0, RunGit(repo, $"remote add origin \"{bare}\"").Code);
        Assert.Equal(0, RunGit(repo, "push -q -u origin main").Code);
        Assert.Equal(0, RunGit(repo, "checkout -q -b develop").Code);
        File.WriteAllText(Path.Combine(repo, "integrated.txt"), "integrated delivery");
        Commit(repo, "merge: integrated delivery");
        var developTip = RunGit(repo, "rev-parse HEAD").Out.Trim();
        Assert.Equal(0, RunGit(repo, "push -q -u origin develop").Code);

        var git = BuildGitService(("Fixture", repo));
        var result = await git.PushShaAsync(developTip, repo);

        Assert.True(result.Success, result.Error);
        Assert.Equal(developTip, RunGit(_workspace.Path, $"--git-dir=\"{bare}\" rev-parse refs/heads/main").Out.Trim());
    }

    [Fact]
    public void MergeBranchIntoIntegration_CreatesMergeCommitOnDevelop()
    {
        var repo = SeedRepo("merge-dev");
        var git = BuildGitService(("Fixture", repo));

        // develop branches off main; task/10 adds a commit on its own file.
        RunGit(repo, "checkout -q -b develop");
        RunGit(repo, "checkout -q -b task/10");
        File.WriteAllText(Path.Combine(repo, "task.txt"), "task work");
        Commit(repo, "feat: task work");
        var taskTip = RunGit(repo, "rev-parse task/10").Out.Trim();
        RunGit(repo, "checkout -q develop");

        var result = git.MergeBranchIntoIntegration(repo, "task/10", "develop",
            mergeSubject: "Integrate EXA-10: Add library shape checks");

        Assert.Equal(MergeIntoIntegrationOutcome.Merged, result.Outcome);
        // develop now contains the task tip and the new HEAD is a --no-ff merge
        // commit (two parents), so the delivery is a single revertable commit.
        Assert.Equal(0, RunGit(repo, $"merge-base --is-ancestor {taskTip} develop").Code);
        Assert.Equal(0, RunGit(repo, "rev-parse --verify develop^2").Code);
        Assert.Equal(result.MergedSha, RunGit(repo, "rev-parse develop").Out.Trim());
        Assert.Equal("Integrate EXA-10: Add library shape checks",
            RunGit(repo, "log -1 --format=%s develop").Out.Trim());
        // Working tree is clean after the merge.
        Assert.False(git.RepoHasUncommittedChanges(repo));
    }

    [Fact]
    public void MergeBranchIntoIntegration_BehindCurrentTarget_DirectMergePreservesDeliverySha()
    {
        var repo = SeedRepo("merge-behind-target");
        var git = BuildGitService(("Fixture", repo));

        RunGit(repo, "checkout -q -b develop");
        RunGit(repo, "checkout -q -b task/behind");
        File.WriteAllText(Path.Combine(repo, "task.txt"), "task work");
        Commit(repo, "feat: task work");
        var originalTaskTip = RunGit(repo, "rev-parse task/behind").Out.Trim();

        RunGit(repo, "checkout -q develop");
        File.WriteAllText(Path.Combine(repo, "develop.txt"), "integration advanced");
        Commit(repo, "chore: advance integration target");

        var result = git.MergeBranchIntoIntegration(repo, "task/behind", "develop");

        Assert.Equal(MergeIntoIntegrationOutcome.Merged, result.Outcome);
        Assert.Empty(result.RebasedCommits);
        Assert.Equal(originalTaskTip, RunGit(repo, "rev-parse develop^2").Out.Trim());
        Assert.Equal(0, RunGit(repo, $"merge-base --is-ancestor {originalTaskTip} develop").Code);
        Assert.False(git.RepoHasUncommittedChanges(repo));
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public void MergeBranchIntoIntegration_DirectConflict_UsesRerereMergeWithoutRewritingDelivery()
    {
        var repo = SeedRepo("merge-rerere");
        var git = BuildGitService(("Fixture", repo));

        File.WriteAllText(Path.Combine(repo, "shared.txt"), "base\n");
        Commit(repo, "chore: add shared base");
        RunGit(repo, "checkout -q -b develop");
        RunGit(repo, "checkout -q -b task/rerere");
        File.WriteAllText(Path.Combine(repo, "shared.txt"), "task version\n");
        Commit(repo, "feat: task edits shared");
        var deliverySha = RunGit(repo, "rev-parse task/rerere").Out.Trim();

        RunGit(repo, "checkout -q develop");
        File.WriteAllText(Path.Combine(repo, "shared.txt"), "develop version\n");
        Commit(repo, "chore: develop edits shared");
        RunGit(repo, "config rerere.enabled true");
        RunGit(repo, "config rerere.autoupdate true");

        var training = RunGit(repo, "merge --no-ff --no-commit task/rerere");
        Assert.NotEqual(0, training.Code);
        File.WriteAllText(Path.Combine(repo, "shared.txt"), "combined resolution\n");
        RunGit(repo, "add shared.txt");
        RunGit(repo, "rerere");
        RunGit(repo, "merge --abort");

        var result = git.MergeBranchIntoIntegration(repo, "task/rerere", "develop");

        Assert.Equal(MergeIntoIntegrationOutcome.Merged, result.Outcome);
        Assert.Empty(result.RebasedCommits);
        Assert.Equal(deliverySha, RunGit(repo, "rev-parse develop^2").Out.Trim());
        Assert.True(result.ConflictsResolved);
        Assert.Equal(deliverySha, RunGit(repo, "rev-parse task/rerere").Out.Trim());
        Assert.Equal("combined resolution", File.ReadAllText(Path.Combine(repo, "shared.txt")).Trim());
        Assert.False(git.RepoHasUncommittedChanges(repo));
    }

    [Fact]
    public void MergeBranchIntoIntegration_AlreadyContained_IsIdempotentNoOp()
    {
        var repo = SeedRepo("merge-already");
        var git = BuildGitService(("Fixture", repo));

        RunGit(repo, "checkout -q -b develop");
        File.WriteAllText(Path.Combine(repo, "task.txt"), "task work");
        Commit(repo, "feat: task work");
        // task/11 points at develop's tip, so it is already fully contained.
        RunGit(repo, "branch task/11 develop");
        var developTip = RunGit(repo, "rev-parse develop").Out.Trim();

        var result = git.MergeBranchIntoIntegration(repo, "task/11", "develop");

        Assert.Equal(MergeIntoIntegrationOutcome.AlreadyMerged, result.Outcome);
        // develop did not move; no spurious merge commit was created.
        Assert.Equal(developTip, RunGit(repo, "rev-parse develop").Out.Trim());
    }

    [Fact]
    public void MergeBranchIntoIntegration_UnresolvedConflict_RequestsAgentRoundAndLeavesTreeClean()
    {
        var repo = SeedRepo("merge-conflict");
        var git = BuildGitService(("Fixture", repo));

        RunGit(repo, "checkout -q -b develop");
        // task/12 edits shared.txt one way ...
        RunGit(repo, "checkout -q -b task/12");
        File.WriteAllText(Path.Combine(repo, "shared.txt"), "task version");
        Commit(repo, "feat: task edits shared");
        var taskTipBefore = RunGit(repo, "rev-parse task/12").Out.Trim();
        // ... develop edits the same file differently -> merge must conflict.
        RunGit(repo, "checkout -q develop");
        File.WriteAllText(Path.Combine(repo, "shared.txt"), "develop version");
        Commit(repo, "chore: develop edits shared");
        var developTipBefore = RunGit(repo, "rev-parse develop").Out.Trim();
        var worktreesBefore = git.ListWorktrees(repo).Select(item => item.Path).ToArray();

        var result = git.MergeBranchIntoIntegration(repo, "task/12", "develop");

        Assert.Equal(MergeIntoIntegrationOutcome.AgentRoundRequired, result.Outcome);
        // The conflict is made visible, not silent.
        Assert.Contains("shared.txt", result.ConflictedFiles);
        var report = Assert.IsType<IntegrationConflictReport>(result.ConflictReport);
        Assert.Equal(developTipBefore, report.IntegrationTipSha);
        Assert.Equal(taskTipBefore, report.DeliverySha);
        Assert.Contains("git -c rerere.enabled=false merge --no-ff --no-edit", report.FailedCommand);
        Assert.Contains("CONFLICT", report.FirstError);
        Assert.Equal(1, report.ConflictedFileCount);
        Assert.Equal(["shared.txt"], report.ConflictedFiles);
        Assert.False(report.ConflictedFilesTruncated);
        Assert.Collection(
            report.Stages,
            direct =>
            {
                Assert.Equal("direct-merge", direct.Stage);
                Assert.Equal("conflict", direct.Outcome);
                Assert.Equal(1, direct.ConflictedFileCount);
            },
            mechanical =>
            {
                Assert.Equal("mechanical-merge", mechanical.Stage);
                Assert.Equal("conflict", mechanical.Outcome);
                Assert.Equal(1, mechanical.ConflictedFileCount);
            },
            rebase =>
            {
                Assert.Equal("rebase-fallback", rebase.Stage);
                Assert.Equal("conflict", rebase.Outcome);
                Assert.Equal(taskTipBefore, rebase.StoppedCommitSha);
                Assert.Equal(1, rebase.StoppedCommitNumber);
                Assert.Equal(1, rebase.TotalCommits);
            });
        Assert.StartsWith(
            "Merge into develop conflicted (direct merge, mechanical merge and rebase fallback all failed)",
            result.Error,
            StringComparison.Ordinal);
        Assert.Equal(3, result.Error!.Split('\n').Length);
        Assert.Contains("rebase fallback: stopped at commit", result.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("Resolve all conflicts manually", result.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("hint:", result.Error, StringComparison.OrdinalIgnoreCase);
        // The merge was aborted: develop is unchanged, the tree is clean, and no
        // merge is in progress (MERGE_HEAD gone).
        Assert.Equal(developTipBefore, RunGit(repo, "rev-parse develop").Out.Trim());
        Assert.Equal(taskTipBefore, RunGit(repo, "rev-parse task/12").Out.Trim());
        Assert.False(git.RepoHasUncommittedChanges(repo));
        Assert.NotEqual(0, RunGit(repo, "rev-parse --verify MERGE_HEAD").Code);
        Assert.Equal(worktreesBefore, git.ListWorktrees(repo).Select(item => item.Path));
    }

    [Fact]
    public void MergeBranchIntoIntegration_MergeRound_ReplaysNetChangeWithResultMapping()
    {
        var repo = SeedRepo("merge-round-net-change");
        var git = BuildGitService(("Fixture", repo));
        RunGit(repo, "checkout -q -b develop");
        RunGit(repo, "checkout -q -b task/net");
        File.WriteAllText(Path.Combine(repo, "delivery.txt"), "delivery work");
        Commit(repo, "feat: delivery work");
        var firstDeliverySha = RunGit(repo, "rev-parse HEAD").Out.Trim();
        RunGit(repo, "checkout -q develop");
        File.WriteAllText(Path.Combine(repo, "earlier.txt"), "earlier integration");
        Commit(repo, "feat: earlier integration");
        RunGit(repo, "checkout -q task/net");
        Assert.Equal(0, RunGit(repo, "merge -q --no-ff develop -m \"Merge develop into delivery\"").Code);
        var resultSha = RunGit(repo, "rev-parse HEAD").Out.Trim();
        RunGit(repo, "checkout -q develop");
        File.WriteAllText(Path.Combine(repo, "later.txt"), "later integration");
        Commit(repo, "feat: later integration");
        var before = RunGit(repo, "rev-parse HEAD").Out.Trim();

        var result = git.MergeBranchIntoIntegration(repo, "task/net", "develop");

        Assert.Equal(MergeIntoIntegrationOutcome.MergedAfterRebase, result.Outcome);
        Assert.Equal(before, result.PreviousIntegrationSha);
        Assert.Equal(result.MergedSha, RunGit(repo, "rev-parse develop").Out.Trim());
        Assert.Equal(before, RunGit(repo, $"rev-parse {result.MergedSha}^1").Out.Trim());
        Assert.Contains($"Agent-Studio-Net-Change-Of: {resultSha}",
            RunGit(repo, $"show -s --format=%B {result.MergedSha}").Out);
        Assert.NotEqual(0, RunGit(repo, $"merge-base --is-ancestor {resultSha} develop").Code);
        Assert.Equal(resultSha, RunGit(repo, "rev-parse task/net").Out.Trim());
        Assert.Contains(result.RebasedCommits, item => item.OriginalSha == resultSha && item.RebasedSha == result.MergedSha);
        Assert.Contains(result.RebasedCommits, item => item.OriginalSha == firstDeliverySha && item.RebasedSha == result.MergedSha);
        Assert.Equal("delivery work", File.ReadAllText(Path.Combine(repo, "delivery.txt")));
        Assert.Equal("later integration", File.ReadAllText(Path.Combine(repo, "later.txt")));
    }

    [Fact]
    public void MergeBranchIntoIntegration_MergeRoundConflict_ReturnsNamedAgentRound()
    {
        var repo = SeedRepo("merge-round-conflict");
        var git = BuildGitService(("Fixture", repo));
        RunGit(repo, "checkout -q -b develop");
        RunGit(repo, "checkout -q -b task/net-conflict");
        File.WriteAllText(Path.Combine(repo, "README.md"), "delivery change");
        Commit(repo, "feat: delivery edits shared file");
        RunGit(repo, "checkout -q develop");
        File.WriteAllText(Path.Combine(repo, "earlier.txt"), "earlier integration");
        Commit(repo, "feat: earlier integration");
        RunGit(repo, "checkout -q task/net-conflict");
        Assert.Equal(0, RunGit(repo, "merge -q --no-ff develop -m \"Merge develop into delivery\"").Code);
        RunGit(repo, "checkout -q develop");
        File.WriteAllText(Path.Combine(repo, "README.md"), "later integration change");
        Commit(repo, "feat: conflicting integration edit");
        var before = RunGit(repo, "rev-parse HEAD").Out.Trim();

        var result = git.MergeBranchIntoIntegration(repo, "task/net-conflict", "develop");

        Assert.Equal(MergeIntoIntegrationOutcome.AgentRoundRequired, result.Outcome);
        Assert.Contains("README.md", result.ConflictedFiles);
        Assert.Equal(before, RunGit(repo, "rev-parse develop").Out.Trim());
        Assert.Empty(git.GetStatusForRepoRoot(repo).Files);
    }

    [Fact]
    public void MergeBranchIntoIntegration_ManyConflicts_CapsReportedFilesButRetainsTotal()
    {
        var repo = SeedRepo("merge-many-conflicts");
        var git = BuildGitService(("Fixture", repo));
        RunGit(repo, "checkout -q -b develop");
        var paths = Enumerable.Range(1, IntegrationConflictReport.MaxReportedFiles + 2)
            .Select(index => $"conflict-{index:D2}.txt")
            .ToArray();
        foreach (var path in paths)
            File.WriteAllText(Path.Combine(repo, path), "base\n");
        Commit(repo, "chore: add conflict fixtures");

        RunGit(repo, "checkout -q -b task/many-conflicts");
        foreach (var path in paths)
            File.WriteAllText(Path.Combine(repo, path), "delivery\n");
        Commit(repo, "feat: edit every fixture");

        RunGit(repo, "checkout -q develop");
        foreach (var path in paths)
            File.WriteAllText(Path.Combine(repo, path), "integration\n");
        Commit(repo, "chore: conflict every fixture");

        var result = git.MergeBranchIntoIntegration(repo, "task/many-conflicts", "develop");

        var report = Assert.IsType<IntegrationConflictReport>(result.ConflictReport);
        Assert.Equal(paths.Length, report.ConflictedFileCount);
        Assert.Equal(IntegrationConflictReport.MaxReportedFiles, report.ConflictedFiles.Count);
        Assert.True(report.ConflictedFilesTruncated);
        Assert.Contains(
            $"{paths.Length} total, showing {IntegrationConflictReport.MaxReportedFiles}",
            result.Error,
            StringComparison.Ordinal);
    }

    [Fact]
    public void MergeBranchIntoIntegration_NoTaskBranch_ReturnsNoTaskBranch()
    {
        var repo = SeedRepo("merge-no-branch");
        var git = BuildGitService(("Fixture", repo));
        RunGit(repo, "checkout -q -b develop");

        var result = git.MergeBranchIntoIntegration(repo, "task/does-not-exist", "develop");

        Assert.Equal(MergeIntoIntegrationOutcome.NoTaskBranch, result.Outcome);
    }

    [Fact]
    public void MergeBranchIntoIntegration_DirtyTree_RefusesWithError()
    {
        var repo = SeedRepo("merge-dirty");
        var git = BuildGitService(("Fixture", repo));

        RunGit(repo, "checkout -q -b develop");
        RunGit(repo, "checkout -q -b task/13");
        File.WriteAllText(Path.Combine(repo, "task.txt"), "task work");
        Commit(repo, "feat: task work");
        RunGit(repo, "checkout -q develop");
        // Leave an uncommitted edit in the integration working tree.
        File.WriteAllText(Path.Combine(repo, "README.md"), "operator edit in flight");
        File.WriteAllText(Path.Combine(repo, "untracked-notes.txt"), "service evidence");

        var result = git.MergeBranchIntoIntegration(repo, "task/13", "develop");

        Assert.Equal(MergeIntoIntegrationOutcome.Error, result.Outcome);
        Assert.NotNull(result.Error);
        Assert.Contains("README.md", result.Error);
        Assert.Contains("untracked-notes.txt", result.Error);
    }

    [Fact]
    public void MergeBranchFastForward_InIntegrationWorktree_AdvancesTheReleaseBranch()
    {
        var repo = SeedRepo("release-ff-worktree");
        var git = BuildGitService(("Fixture", repo));

        // develop carries the tested release commit; main is one commit behind.
        RunGit(repo, "checkout -q -b develop");
        File.WriteAllText(Path.Combine(repo, "release.txt"), "tested release work");
        Commit(repo, "feat: tested release work");
        var developTip = RunGit(repo, "rev-parse develop").Out.Trim();
        var mainTipBefore = RunGit(repo, "rev-parse main").Out.Trim();
        // The developer checkout keeps unrelated work in flight; integration
        // runs elsewhere and must not care (AGT-2832).
        File.WriteAllText(Path.Combine(repo, "scratch.txt"), "uncommitted developer work");

        // The Studio-owned integration worktree is detached, so the release
        // merge never takes a branch away from the developer checkout.
        var integration = _workspace.Combine("integration-release-ff");
        Assert.Equal(0, RunGit(repo, $"worktree add -q --detach \"{integration}\" main").Code);

        var result = git.MergeBranchFastForward(integration, "develop", "main", developTip, mainTipBefore);

        Assert.Null(result.Error);
        Assert.Equal(MergeIntoIntegrationOutcome.Merged, result.Outcome);
        Assert.Equal(developTip, result.MergedSha);
        // The integration lane advanced, published from the detached head; the
        // local branch waits for the push worker (AGT-2996).
        Assert.Equal(
            developTip,
            RunGit(repo, $"rev-parse {GitService.IntegrationLaneRef("main")}").Out.Trim());
        Assert.Equal(mainTipBefore, RunGit(repo, "rev-parse refs/heads/main").Out.Trim());
        // The developer checkout kept its branch and its uncommitted file.
        Assert.Equal("develop", RunGit(repo, "rev-parse --abbrev-ref HEAD").Out.Trim());
        Assert.True(File.Exists(Path.Combine(repo, "scratch.txt")));
    }

    [Fact]
    public void ReleaseToCheckout_DirtyDeveloperCheckoutHoldsRelease_LeavesBranchAndFilesUntouched()
    {
        var repo = SeedRepo("release-ff-dirty-holder");
        var git = BuildGitService(("Fixture", repo));

        // The release commit touches README.md, the same file the developer is
        // editing, so git refuses to carry the checkout along.
        RunGit(repo, "checkout -q -b develop");
        File.WriteAllText(Path.Combine(repo, "README.md"), "released readme");
        Commit(repo, "feat: tested readme release");
        var developTip = RunGit(repo, "rev-parse develop").Out.Trim();
        RunGit(repo, "checkout -q main");
        File.WriteAllText(Path.Combine(repo, "README.md"), "operator edit in flight");
        var mainBefore = RunGit(repo, "rev-parse refs/heads/main").Out.Trim();
        var indexBefore = File.ReadAllBytes(Path.Combine(repo, ".git", "index"));

        // A published result must not move a held branch without its index.
        var release = git.ReleaseIntegrationBranchToCheckout(repo, "main", developTip);

        // Publication remains valid; checkout release reports the obstacle.
        Assert.NotNull(release.Error);
        Assert.Equal(DeveloperCheckoutReleaseAction.FastForward, release.Action);
        Assert.Equal(mainBefore, RunGit(repo, "rev-parse refs/heads/main").Out.Trim());
        Assert.Equal(indexBefore, File.ReadAllBytes(Path.Combine(repo, ".git", "index")));
        Assert.Equal("main", RunGit(repo, "rev-parse --abbrev-ref HEAD").Out.Trim());
        Assert.Equal("operator edit in flight", File.ReadAllText(Path.Combine(repo, "README.md")));
    }

    [Fact]
    public void FastForwardIntegrationBranch_HeldDirtyCheckout_RefusesRefOnlyMove()
    {
        var repo = SeedRepo("direct-ff-dirty-holder");
        var git = BuildGitService(("Fixture", repo));
        var before = RunGit(repo, "rev-parse refs/heads/main").Out.Trim();
        RunGit(repo, "checkout -q -b delivery");
        File.WriteAllText(Path.Combine(repo, "README.md"), "delivery");
        Commit(repo, "delivery");
        RunGit(repo, "checkout -q main");
        File.WriteAllText(Path.Combine(repo, "README.md"), "operator edit");
        var indexBefore = File.ReadAllBytes(Path.Combine(repo, ".git", "index"));

        var result = git.FastForwardIntegrationBranch(repo, "main", "delivery");

        Assert.False(result.Success);
        Assert.Equal(before, RunGit(repo, "rev-parse refs/heads/main").Out.Trim());
        Assert.Equal(indexBefore, File.ReadAllBytes(Path.Combine(repo, ".git", "index")));
        Assert.Equal("operator edit", File.ReadAllText(Path.Combine(repo, "README.md")));
    }

    [Theory]
    [InlineData("clean", "fast-forwarded")]
    [InlineData("dirty", "dirty")]
    [InlineData("lock", "locked")]
    [InlineData("diverged", "diverged")]
    public void SyncDeveloperCheckout_ReportsObstaclesAndOnlyMovesCleanCheckout(string setup, string expected)
    {
        var repo = SeedRepo("sync-" + setup);
        var bare = _workspace.Combine("remote-" + setup + ".git");
        Directory.CreateDirectory(bare);
        Assert.Equal(0, RunGit(bare, "init -q --bare").Code);
        Assert.Equal(0, RunGit(repo, $"remote add origin \"{bare}\"").Code);
        Assert.Equal(0, RunGit(repo, "push -q origin main").Code);
        var before = RunGit(repo, "rev-parse main").Out.Trim();
        RunGit(repo, "checkout -q -b published");
        File.WriteAllText(Path.Combine(repo, "README.md"), "published");
        Commit(repo, "published");
        var published = RunGit(repo, "rev-parse HEAD").Out.Trim();
        Assert.Equal(0, RunGit(repo, "push -q origin published:main").Code);
        RunGit(repo, "checkout -q main");
        if (setup == "dirty") File.WriteAllText(Path.Combine(repo, "README.md"), "operator edit");
        if (setup == "lock") File.WriteAllText(Path.Combine(repo, ".git", "index.lock"), "held");
        if (setup == "diverged")
        {
            File.WriteAllText(Path.Combine(repo, "local.txt"), "local");
            Commit(repo, "local");
        }
        var localBefore = RunGit(repo, "rev-parse main").Out.Trim();
        var indexBefore = File.ReadAllBytes(Path.Combine(repo, ".git", "index"));
        var git = BuildGitService(("Fixture", repo));

        var result = git.SyncDeveloperCheckout(repo, "main");

        Assert.Equal(expected, result.Status);
        Assert.Equal($"refs/remotes/origin/main", git.IntegrationBaseRef(repo, "main"));
        Assert.Equal(setup == "clean" ? published : localBefore, RunGit(repo, "rev-parse main").Out.Trim());
        if (setup != "clean") Assert.Equal(indexBefore, File.ReadAllBytes(Path.Combine(repo, ".git", "index")));
        if (setup == "dirty") Assert.Contains("README.md", result.DirtyFiles);
        if (setup == "lock") Assert.NotNull(result.LockFile);
        if (setup == "diverged") Assert.NotEqual(before, localBefore);
    }

    [Theory]
    [InlineData(false, "switched")]
    [InlineData(true, "dirty")]
    public void SwitchDeveloperCheckout_FromDefaultBranch_RequiresCleanCheckout(bool dirty, string expected)
    {
        var repo = SeedRepo("switch-develop-" + dirty);
        RunGit(repo, "checkout -q -b develop");
        Directory.CreateDirectory(Path.Combine(repo, ".agent-studio"));
        File.WriteAllText(Path.Combine(repo, ".agent-studio", "project.yml"), "schemaVersion: 1\n");
        Commit(repo, "definition on develop");
        RunGit(repo, "checkout -q main");
        if (dirty) File.WriteAllText(Path.Combine(repo, "README.md"), "operator edit");
        var git = BuildGitService(("Fixture", repo));

        var result = git.SwitchDeveloperCheckout(repo, "develop");

        Assert.Equal(expected, result.Status);
        Assert.Equal(dirty ? "main" : "develop", RunGit(repo, "branch --show-current").Out.Trim());
        Assert.Equal(!dirty, File.Exists(Path.Combine(repo, ".agent-studio", "project.yml")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExecutionDefinition_ReadsDevelopTipWhileCheckoutStaysOnMain(bool remoteOnly)
    {
        var repo = SeedRepo("definition-develop-tip");
        RunGit(repo, "checkout -q -b develop");
        Directory.CreateDirectory(Path.Combine(repo, ".agent-studio"));
        File.WriteAllText(Path.Combine(repo, ".agent-studio", "project.yml"), "schemaVersion: 1\n");
        Commit(repo, "definition on develop");
        RunGit(repo, "checkout -q main");
        if (remoteOnly)
        {
            RunGit(repo, "update-ref refs/remotes/origin/develop develop");
            RunGit(repo, "branch -D develop");
        }
        var git = BuildGitService(("Fixture", repo));

        var (tip, definition, read) = AgentStudio.Projects.ProjectSettingsEndpoints
            .ReadExecutionDefinitionAtBranchTip(git, repo, "develop");

        Assert.NotNull(tip);
        Assert.Equal("schemaVersion: 1\n", definition);
        Assert.DoesNotContain(read.Issues, issue => issue.Code == "definition-missing");
        Assert.False(File.Exists(Path.Combine(repo, ".agent-studio", "project.yml")));
    }

    [Fact]
    public void Rollback_RestoresOnlyAHolderFastForwardedByThisGitService()
    {
        var repo = SeedRepo("rollback-held-checkout");
        var before = RunGit(repo, "rev-parse main").Out.Trim();
        RunGit(repo, "checkout -q -b published");
        File.WriteAllText(Path.Combine(repo, "new.txt"), "published");
        Commit(repo, "published");
        var published = RunGit(repo, "rev-parse published").Out.Trim();
        RunGit(repo, "checkout -q main");
        var slot = _workspace.Combine("rollback-slot");
        Assert.Equal(0, RunGit(repo, $"worktree add -q --detach \"{slot}\" main").Code);
        var git = BuildGitService(("Fixture", repo));

        Assert.True(git.FastForwardIntegrationBranch(repo, "main", "published").Success);
        Assert.Equal(published, RunGit(repo, "rev-parse main").Out.Trim());
        var unrelatedService = BuildGitService(("Fixture", repo));
        var refused = unrelatedService.ResetIntegrationBranch(slot, "main", before);
        Assert.False(refused.Success);
        Assert.Equal(published, RunGit(repo, "rev-parse main").Out.Trim());
        Assert.True(File.Exists(Path.Combine(repo, "new.txt")));
        var rollback = git.ResetIntegrationBranch(slot, "main", before);

        Assert.True(rollback.Success, rollback.Error);
        Assert.Equal(before, RunGit(repo, "rev-parse main").Out.Trim());
        Assert.False(File.Exists(Path.Combine(repo, "new.txt")));
        Assert.Equal(string.Empty, RunGit(repo, "status --porcelain").Out.Trim());
    }

    private string SeedRepo(string name) => CopySeedTo(_workspace.Combine(name));

    private static void Commit(string cwd, string message)
    {
        RunGit(cwd, "add -A");
        RunGit(cwd, $"commit -q -m \"{message}\"");
    }

    private GitService BuildGitService(params (string Name, string RepoPath)[] entries)
        => BuildGitService(NullLogger<GitService>.Instance, entries);

    private GitService BuildGitService(
        Microsoft.Extensions.Logging.ILogger<GitService> logger, params (string Name, string RepoPath)[] entries)
    {
        var dict = new Dictionary<string, string?>();
        for (var i = 0; i < entries.Length; i++)
        {
            dict[$"WatchPaths:{i}:Name"] = entries[i].Name;
            dict[$"WatchPaths:{i}:RootPath"] = entries[i].RepoPath;
            dict[$"WatchPaths:{i}:RepositoryPath"] = entries[i].RepoPath;
            dict[$"WatchPaths:{i}:Path"] = Path.Combine(entries[i].RepoPath, ".orchestrator", "jobs");
        }
        var config = new ConfigurationBuilder().AddInMemoryCollection(dict).Build();
        var summary = new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config);
        var scanner = new TaskScannerService(config, NullLogger<TaskScannerService>.Instance, summary);
        return new GitService(logger, scanner, config);
    }
}
