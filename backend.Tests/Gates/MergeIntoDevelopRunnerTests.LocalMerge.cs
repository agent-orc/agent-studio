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
    public void Run_MergesTaskBranch_AndRecordsStepPassed()
    {
        var repo = SeedRepo("runner-merge");
        // develop + task/20 with a commit the merge should fold in.
        RunGit(repo, "checkout -q -b develop");
        RunGit(repo, "checkout -q -b task/20");
        File.WriteAllText(Path.Combine(repo, "task.txt"), "task work");
        Commit(repo, "feat: task work");
        RunGit(repo, "checkout -q develop");
        var developBefore = RunGit(repo, "rev-parse develop").Out.Trim();

        var (git, log) = Build(repo);
        var jobFolder = BeginRun(log, repo, jobId: "20");

        var runner = new MergeIntoDevelopRunner(git, log, NullLogger<MergeIntoDevelopRunner>.Instance);
        var outcome = runner.Run("Fixture", "20", jobFolder, repo, "develop");

        Assert.Equal(MergeIntoIntegrationOutcome.Merged, outcome.Outcome);
        // AGT-2996: the merge commit lands on the integration lane; the
        // developer checkout's develop waits for the push worker.
        Assert.Equal(0, RunGit(repo, $"rev-parse --verify {LaneRef("develop")}^2").Code); // merge commit
        Assert.Equal(outcome.MergedSha, Lane(repo, "develop"));
        Assert.Equal(developBefore, RunGit(repo, "rev-parse develop").Out.Trim());

        var step = ReadMergeStep(log, jobFolder);
        Assert.NotNull(step);
        Assert.Equal(PipelineStepStatus.Passed, step!.Status);
        Assert.Equal("merged", step.Verdict);
    }

    /// <summary>
    /// AGT-2832: the recurring "Integration working tree has uncommitted
    /// changes; refusing to merge" incident. Unrelated edits in the developer
    /// checkout are none of integration's business: the delivery must land, and
    /// the edits must survive untouched.
    /// </summary>
    [Fact]
    public void Run_DirtyDeveloperCheckout_MergesAnywayAndKeepsTheUncommittedEdits()
    {
        var repo = SeedRepo("runner-dirty-developer-checkout");
        RunGit(repo, "checkout -q -b develop");
        RunGit(repo, "checkout -q -b task/2832");
        File.WriteAllText(Path.Combine(repo, "task.txt"), "task work");
        Commit(repo, "feat: task work");
        RunGit(repo, "checkout -q develop");
        // Exactly the QS-100 shape: unrelated work in progress, one edit to a
        // tracked file and one untracked scratch file.
        File.WriteAllText(Path.Combine(repo, "README.md"), "work in progress");
        File.WriteAllText(Path.Combine(repo, "notes.md"), "untracked scratch notes");

        var (git, log) = Build(repo);
        var jobFolder = BeginRun(log, repo, jobId: "2832");
        var runner = new MergeIntoDevelopRunner(git, log, NullLogger<MergeIntoDevelopRunner>.Instance);

        var outcome = runner.Run("Fixture", "2832", jobFolder, repo, "develop");

        Assert.Equal(MergeIntoIntegrationOutcome.Merged, outcome.Outcome);
        Assert.Equal(0, RunGit(repo, $"rev-parse --verify {LaneRef("develop")}^2").Code);
        Assert.Equal(0, RunGit(repo, $"merge-base --is-ancestor task/2832 {LaneRef("develop")}").Code);
        Assert.Equal("work in progress", File.ReadAllText(Path.Combine(repo, "README.md")));
        Assert.Equal("untracked scratch notes", File.ReadAllText(Path.Combine(repo, "notes.md")));

        var step = ReadMergeStep(log, jobFolder);
        Assert.NotNull(step);
        Assert.Equal(PipelineStepStatus.Passed, step!.Status);
        Assert.Equal("merged", step.Verdict);
    }

    /// <summary>
    /// The merge runs in the Studio-owned worktree, so the developer checkout
    /// keeps the branch it was on. Integrating used to check the integration
    /// branch out there and leave it behind.
    /// </summary>
    [Fact]
    public void Run_LeavesTheDeveloperCheckoutOnItsOwnBranch()
    {
        var repo = SeedRepo("runner-developer-branch");
        RunGit(repo, "checkout -q -b develop");
        RunGit(repo, "checkout -q -b task/2832-branch");
        File.WriteAllText(Path.Combine(repo, "task.txt"), "task work");
        Commit(repo, "feat: task work");
        // Committed, so the checkout is clean: this asserts the branch of the
        // developer checkout on its own, without the dirty-tree refusal.
        RunGit(repo, "checkout -q -b feature/wip develop");
        File.WriteAllText(Path.Combine(repo, "wip.txt"), "in progress");
        Commit(repo, "chore: local work in progress");

        var (git, log) = Build(repo);
        var jobFolder = BeginRun(log, repo, jobId: "2832-branch");
        var runner = new MergeIntoDevelopRunner(git, log, NullLogger<MergeIntoDevelopRunner>.Instance);

        var outcome = runner.Run("Fixture", "2832-branch", jobFolder, repo, "develop");

        Assert.Equal(MergeIntoIntegrationOutcome.Merged, outcome.Outcome);
        Assert.Equal("feature/wip", RunGit(repo, "rev-parse --abbrev-ref HEAD").Out.Trim());
        Assert.Equal("in progress", File.ReadAllText(Path.Combine(repo, "wip.txt")));

        // The delivery landed in a second, detached worktree of the same
        // repository - never in the checkout the developer is working in.
        var worktrees = RunGit(repo, "worktree list --porcelain").Out
            .Replace("\r\n", "\n")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(line => line.StartsWith("worktree ", StringComparison.Ordinal))
            .Select(line => line["worktree ".Length..])
            .ToList();
        var integrationWorktree = Assert.Single(
            worktrees.Where(path => !string.Equals(
                Path.GetFullPath(path), Path.GetFullPath(repo), StringComparison.OrdinalIgnoreCase)));
        Assert.Contains(IntegrationWorktreePolicy.ContainerName, integrationWorktree, StringComparison.Ordinal);
        Assert.Equal("HEAD", RunGit(integrationWorktree, "rev-parse --abbrev-ref HEAD").Out.Trim());
    }

    /// <summary>
    /// When the developer checkout sits on the integration branch with a local
    /// modification the delivery also touches, git refuses to carry it along.
    /// The integration still lands and the local modification is kept: the
    /// branch advances by reference and that working tree is left alone.
    /// </summary>
    [Fact]
    public void Run_DeveloperEditOnAnIntegratedFile_IsKeptWhileTheBranchAdvances()
    {
        var repo = SeedRepo("runner-overlapping-edit");
        RunGit(repo, "checkout -q -b develop");
        RunGit(repo, "checkout -q -b task/2832-overlap");
        File.WriteAllText(Path.Combine(repo, "README.md"), "delivered content");
        Commit(repo, "feat: touch the shared file");
        RunGit(repo, "checkout -q develop");
        File.WriteAllText(Path.Combine(repo, "README.md"), "local experiment");

        var (git, log) = Build(repo);
        var jobFolder = BeginRun(log, repo, jobId: "2832-overlap");
        var runner = new MergeIntoDevelopRunner(git, log, NullLogger<MergeIntoDevelopRunner>.Instance);

        var outcome = runner.Run("Fixture", "2832-overlap", jobFolder, repo, "develop");

        Assert.Equal(MergeIntoIntegrationOutcome.Merged, outcome.Outcome);
        // AGT-2996: the lane advances; the checkout's develop and its
        // working tree stay as the developer left them until the push worker.
        Assert.Equal(outcome.MergedSha, Lane(repo, "develop"));
        Assert.NotEqual(outcome.MergedSha, RunGit(repo, "rev-parse develop").Out.Trim());
        Assert.Equal("local experiment", File.ReadAllText(Path.Combine(repo, "README.md")));
    }

    [Fact]
    public async Task RunAsync_BehindCurrentTarget_DirectMergePreservesShaAndRunsGate()
    {
        var repo = SeedRepo("runner-rebase");
        RunGit(repo, "checkout -q -b develop");
        RunGit(repo, "checkout -q -b task/20-rebase");
        File.WriteAllText(Path.Combine(repo, "task.txt"), "task work");
        Commit(repo, "feat: task work");
        RunGit(repo, "checkout -q develop");
        File.WriteAllText(Path.Combine(repo, "develop.txt"), "integration advanced");
        Commit(repo, "chore: advance integration target");

        var (git, log, settings) = BuildWithSettings(repo);
        settings.SetBuildProfile("Fixture", new BuildProfile { BuildCmds = ["cd ."] });
        var gateRunner = new CapturingBuildTestGateRunner(new BuildTestGateResult(
            BuildTestGateVerdict.Ok,
            0,
            20,
            string.Empty,
            "rebased merge gate passed",
            true,
            false));
        var jobFolder = BeginRun(log, repo, jobId: "20-rebase");
        var runner = new MergeIntoDevelopRunner(
            git,
            log,
            NullLogger<MergeIntoDevelopRunner>.Instance,
            projectSettings: settings,
            preDevelopBuildGate: new PreDevelopBuildGate(gateRunner));

        var outcome = await runner.RunAsync(
            "Fixture",
            "20-rebase",
            jobFolder,
            repo,
            "develop",
            CancellationToken.None);

        Assert.Equal(MergeIntoIntegrationOutcome.Merged, outcome.Outcome);
        Assert.Empty(outcome.RebasedCommits);
        Assert.Equal(1, gateRunner.Invocations);
        Assert.Equal(outcome.MergedSha, gateRunner.Request!.ExpectedSha);
        // AGT-3070: integration gates stay outside the pipeline-health registry.
        Assert.Null(gateRunner.Request.WatchPath);
        var step = ReadMergeStep(log, jobFolder);
        Assert.NotNull(step);
        Assert.Equal(PipelineStepStatus.Passed, step!.Status);
        Assert.Equal("merged", step.Verdict);
        Assert.Contains("rebased merge gate passed", step.VerdictSummary);
    }

    [Fact]
    public void Run_CurrentTargetDoesNotLetRecordedSubjectRetargetDelivery()
    {
        var repo = SeedRepo("runner-recorded-main");
        RunGit(repo, "checkout -q -b develop");
        RunGit(repo, "checkout -q main");
        RunGit(repo, "checkout -q -b runner/agent-runner-01/AGT-2400");
        File.WriteAllText(Path.Combine(repo, "main-only.txt"), "task work");
        Commit(repo, "feat: main-line task work");
        var resultSha = RunGit(repo, "rev-parse HEAD").Out.Trim();
        RunGit(repo, "checkout -q main");
        RunGit(repo, "remote add origin .");

        var (git, log) = Build(repo);
        var jobFolder = BeginRun(log, repo, jobId: "AGT-2400");
        ReviewSubjectStore.Write(jobFolder, new ReviewSubjectRecord
        {
            TaskKey = "AGT-2400",
            RunAttemptId = "run-main",
            Project = "Fixture",
            Repository = repo,
            ResultSha = resultSha,
            AttemptChainId = "attempt-main",
            Executor = "agent-runner-01",
            LeaseId = "lease-main",
            FencingToken = 1,
            ResultRef = "runner/agent-runner-01/AGT-2400",
            IntegrationBranch = "refs/heads/main",
            CompletedAtUtc = DateTimeOffset.UtcNow,
        });

        var runner = new MergeIntoDevelopRunner(git, log, NullLogger<MergeIntoDevelopRunner>.Instance);
        var outcome = runner.Run("Fixture", "AGT-2400", jobFolder, repo, "develop");

        Assert.Equal(MergeIntoIntegrationOutcome.Merged, outcome.Outcome);
        Assert.NotEqual(resultSha, RunGit(repo, "rev-parse main").Out.Trim());
        Assert.Equal(0, RunGit(repo, $"merge-base --is-ancestor {resultSha} {LaneRef("develop")}").Code);
        Assert.NotEqual(resultSha, Lane(repo, "main"));
    }

    [Fact]
    public void Run_StaleRemoteSubject_DoesNotRetargetAcceptedDelivery()
    {
        var repo = SeedRepo("runner-stale-subject");
        RunGit(repo, "checkout -q -b develop");
        RunGit(repo, "checkout -q -b runner/agent-runner-01/AGT-STALE");
        File.WriteAllText(Path.Combine(repo, "stale.txt"), "superseded work");
        Commit(repo, "feat: superseded remote work");
        var staleSha = RunGit(repo, "rev-parse HEAD").Out.Trim();
        RunGit(repo, "checkout -q develop");

        var authority = new AttemptAuthorityService(
            new ConfigurationBuilder().Build(),
            NullLogger<AttemptAuthorityService>.Instance);
        var staleRun = authority.AcquireRun(
            "AGT-STALE", "PROJ-FIXTURE", null,
            "agent-runner-01", "host-a", 60, "claim-stale").RunAttempt!;
        var settled = authority.SettleRun(new SettleRunAttemptRequest
        {
            Write = new AttemptWriteReference(
                staleRun.AttemptId,
                staleRun.LastFence,
                staleRun.AuthorityEpoch,
                "settle-stale"),
            Outcome = "done",
            ResultSha = staleSha,
        });
        Assert.True(settled.Accepted);
        var currentRun = authority.AcquireRun(
            "AGT-STALE", "PROJ-FIXTURE", staleRun.AttemptId,
            "local", "host-local", 60, "claim-current").RunAttempt!;

        var (git, log) = Build(repo);
        var jobFolder = BeginRun(log, repo, jobId: "AGT-STALE");
        File.WriteAllText(
            Path.Combine(jobFolder, "task.json"),
            """{"id":"AGT-STALE","key":"AGT-STALE"}""");
        ReviewSubjectStore.Write(jobFolder, new ReviewSubjectRecord
        {
            TaskKey = "AGT-STALE",
            RunAttemptId = staleRun.AttemptId,
            Project = "Fixture",
            Repository = repo,
            ResultSha = staleSha,
            AttemptChainId = staleRun.Lease!.LeaseId,
            Executor = "agent-runner-01",
            LeaseId = staleRun.Lease.LeaseId,
            FencingToken = staleRun.LastFence,
            ResultRef = "runner/agent-runner-01/AGT-STALE",
            IntegrationBranch = "develop",
            CompletedAtUtc = DateTimeOffset.UtcNow,
        });
        var runner = new MergeIntoDevelopRunner(
            git,
            log,
            NullLogger<MergeIntoDevelopRunner>.Instance,
            attemptAuthority: authority);

        var outcome = runner.Run("Fixture", "AGT-STALE", jobFolder, repo, "develop");

        Assert.Equal(MergeIntoIntegrationOutcome.Error, outcome.Outcome);
        Assert.Contains(staleRun.AttemptId, outcome.Error);
        Assert.Contains(currentRun.AttemptId, outcome.Error);
        Assert.NotEqual(0, RunGit(repo, $"merge-base --is-ancestor {staleSha} develop").Code);
    }

    [Fact]
    public void Run_NoTaskBranch_RecordsStepSkipped()
    {
        var repo = SeedRepo("runner-skip");
        RunGit(repo, "checkout -q -b develop");

        var (git, log) = Build(repo);
        var jobFolder = BeginRun(log, repo, jobId: "21");

        var runner = new MergeIntoDevelopRunner(git, log, NullLogger<MergeIntoDevelopRunner>.Instance);
        var outcome = runner.Run("Fixture", "21", jobFolder, repo, "develop");

        Assert.Equal(MergeIntoIntegrationOutcome.NoTaskBranch, outcome.Outcome);
        var step = ReadMergeStep(log, jobFolder);
        Assert.NotNull(step);
        Assert.Equal(PipelineStepStatus.Skipped, step!.Status);
    }

    [Fact]
    public void Run_NoTaskBranchWithAttributedCommitsOnDevelop_IsIntegrated()
    {
        var repo = SeedRepo("runner-direct-delivery");
        RunGit(repo, "checkout -q -b develop");
        File.WriteAllText(Path.Combine(repo, "direct.txt"), "direct delivery");
        Commit(repo, "feat: direct delivery");
        var deliveredSha = RunGit(repo, "rev-parse develop").Out.Trim();

        var (git, log) = Build(repo);
        var jobFolder = BeginRun(log, repo, jobId: "21-direct");
        File.WriteAllText(
            Path.Combine(jobFolder, "task.json"),
            $$"""{"commits":[{"sha":"{{deliveredSha}}","shortSha":"{{deliveredSha[..7]}}","message":"[runner-direct-delivery] feat: direct delivery","filesChanged":1,"files":["direct.txt"]}]}""");

        var runner = new MergeIntoDevelopRunner(git, log, NullLogger<MergeIntoDevelopRunner>.Instance);
        var outcome = runner.Run("Fixture", "21-direct", jobFolder, repo, "develop");

        Assert.Equal(MergeIntoIntegrationOutcome.AlreadyOnIntegrationBranch, outcome.Outcome);
        Assert.Equal([deliveredSha], outcome.EvidenceShas);
        var step = ReadMergeStep(log, jobFolder);
        Assert.NotNull(step);
        Assert.Equal(PipelineStepStatus.Passed, step!.Status);
        Assert.Equal("already-on-integration-branch", step.Verdict);
        Assert.Contains(deliveredSha[..7], step.VerdictSummary);
        var verification = IntegrationVerificationStore.Read(jobFolder);
        Assert.Equal(IntegrationVerificationStates.Verified, verification?.State);
        Assert.Equal(nameof(BuildTestGateVerdict.NotApplicable), verification?.GateVerdict);
    }

    [Fact]
    public void Run_Conflict_RecordsStepFailed_WithConflictedFilesVisible()
    {
        var repo = SeedRepo("runner-conflict");
        RunGit(repo, "checkout -q -b develop");
        RunGit(repo, "checkout -q -b task/22");
        File.WriteAllText(Path.Combine(repo, "shared.txt"), "task version");
        Commit(repo, "feat: task edits shared");
        RunGit(repo, "checkout -q develop");
        File.WriteAllText(Path.Combine(repo, "shared.txt"), "develop version");
        Commit(repo, "chore: develop edits shared");

        var (git, log) = Build(repo);
        var jobFolder = BeginRun(log, repo, jobId: "22");

        var runner = new MergeIntoDevelopRunner(git, log, NullLogger<MergeIntoDevelopRunner>.Instance);
        var outcome = runner.Run("Fixture", "22", jobFolder, repo, "develop");

        Assert.Equal(MergeIntoIntegrationOutcome.AgentRoundRequired, outcome.Outcome);
        var step = ReadMergeStep(log, jobFolder);
        Assert.NotNull(step);
        Assert.Equal(PipelineStepStatus.Failed, step!.Status);
        Assert.Equal("agent-round-required", step.Verdict);
        // The conflicted file is surfaced in the verdict summary tooltip.
        Assert.Contains("shared.txt", step.VerdictSummary);
        Assert.NotNull(step.ConflictReport);
        Assert.Equal(3, step.ConflictReport!.Stages.Count);
        Assert.Equal(["shared.txt"], step.ConflictReport.ConflictedFiles);
        Assert.Equal(3, step.Reason!.Split('\n').Length);
        Assert.StartsWith(
            "Merge into develop conflicted (direct merge, mechanical merge and rebase fallback all failed)",
            step.Reason,
            StringComparison.Ordinal);
        Assert.DoesNotContain("hint:", step.Reason, StringComparison.OrdinalIgnoreCase);
    }

    private static void EnableLegacyReports(string repo)
    {
        Directory.CreateDirectory(Path.Combine(repo, ".agent-studio"));
        File.WriteAllText(Path.Combine(repo, ".agent-studio", "legacy-status-reports"), "enabled\n");
    }

    [Fact]
    public void Run_CleanMerge_SucceedsWithFailingPreCommitHook()
    {
        var repo = SeedRepo("runner-merge-hook");
        RunGit(repo, "checkout -q -b develop");
        RunGit(repo, "checkout -q -b task/67");
        File.WriteAllText(Path.Combine(repo, "feature.txt"), "delivered feature\n");
        Commit(repo, "feat: deliver feature");
        RunGit(repo, "checkout -q develop");
        File.WriteAllText(Path.Combine(repo, "integration.txt"), "integration change\n");
        Commit(repo, "feat: integration change");
        var hook = Path.Combine(repo, ".git", "hooks", "pre-commit");
        File.WriteAllText(hook, "#!/bin/sh\nexit 1\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(hook, UnixFileMode.UserRead | UnixFileMode.UserWrite |
                UnixFileMode.UserExecute);

        var (git, log) = Build(repo);
        var jobFolder = BeginRun(log, repo, jobId: "67");
        var outcome = new MergeIntoDevelopRunner(git, log,
            NullLogger<MergeIntoDevelopRunner>.Instance)
            .Run("Fixture", "67", jobFolder, repo, "develop");

        Assert.Equal(MergeIntoIntegrationOutcome.Merged, outcome.Outcome);
        Assert.Equal("delivered feature\n", RunGit(repo, $"show {outcome.MergedSha}:feature.txt").Out);
    }

    [Fact]
    public void Run_RootStatusConflict_MergesCodeAndPreservesDeliveryReportOnCard()
    {
        var repo = SeedRepo("runner-status-conflict");
        EnableLegacyReports(repo);
        File.WriteAllText(Path.Combine(repo, "status.md"), "base report\n");
        Commit(repo, "docs: seed report");
        RunGit(repo, "checkout -q -b develop");
        RunGit(repo, "checkout -q -b task/66");
        File.WriteAllText(Path.Combine(repo, "status.md"), "delivery first entry\n" + new string('é', 10_000) + "delivery report\n");
        File.WriteAllText(Path.Combine(repo, "feature.txt"), "delivered feature\n");
        Commit(repo, "feat: deliver feature and report");
        var deliverySha = RunGit(repo, "rev-parse task/66").Out.Trim();
        RunGit(repo, "checkout -q develop");
        File.WriteAllText(Path.Combine(repo, "status.md"), "integration report\n");
        Commit(repo, "docs: update integration report");
        var hook = Path.Combine(repo, ".git", "hooks", "pre-commit");
        File.WriteAllText(hook, "#!/bin/sh\nexit 1\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(hook, UnixFileMode.UserRead | UnixFileMode.UserWrite |
                UnixFileMode.UserExecute);

        var (git, log) = Build(repo);
        var jobFolder = BeginRun(log, repo, jobId: "66");
        var outcome = new MergeIntoDevelopRunner(git, log,
            NullLogger<MergeIntoDevelopRunner>.Instance)
            .Run("Fixture", "66", jobFolder, repo, "develop");

        Assert.Equal(MergeIntoIntegrationOutcome.Merged, outcome.Outcome);
        Assert.Equal(deliverySha, RunGit(repo, $"rev-parse --verify {outcome.MergedSha}^2").Out.Trim());
        Assert.Equal("integration report\n", File.ReadAllText(Path.Combine(repo, "status.md")));
        Assert.Equal("integration report\n", RunGit(repo, $"show {outcome.MergedSha}:status.md").Out);
        Assert.Equal("delivered feature\n", RunGit(repo, $"show {outcome.MergedSha}:feature.txt").Out);
        var artifact = Path.Combine(jobFolder, "legacy-repository-status.md");
        Assert.True(new FileInfo(artifact).Length <= 16 * 1024);
        Assert.EndsWith("delivery report\n", File.ReadAllText(artifact));
        Assert.StartsWith("delivery first entry\n", File.ReadAllText(artifact));
        Assert.False(File.Exists(Path.Combine(jobFolder, "results", Path.GetFileName(artifact))));
        Assert.Equal(PipelineStepStatus.Passed, ReadMergeStep(log, jobFolder)?.Status);
    }

    [Fact]
    public void Run_ReusesRunnerReportWithoutWritingAnotherCopy()
    {
        var repo = SeedRepo("runner-report-reuse");
        EnableLegacyReports(repo);
        File.WriteAllText(Path.Combine(repo, "status.md"), "base report\n");
        Commit(repo, "docs: seed report");
        RunGit(repo, "checkout -q -b develop");
        RunGit(repo, "checkout -q -b task/69");
        File.WriteAllText(Path.Combine(repo, "status.md"), "delivery report\n");
        Commit(repo, "docs: delivery report");
        RunGit(repo, "checkout -q develop");
        var (git, log) = Build(repo);
        var jobFolder = BeginRun(log, repo, jobId: "69");
        var results = Path.Combine(jobFolder, "results");
        Directory.CreateDirectory(results);
        var runnerArtifact = Path.Combine(results, "legacy-repository-status.md");
        File.WriteAllText(runnerArtifact, "runner report\n");
        File.WriteAllText(Path.Combine(jobFolder, "legacy-repository-status.md"), "stale fallback\n");
        File.WriteAllText(Path.Combine(jobFolder, "legacy-repository-status-deadbeefcafe.md"),
            "stale snapshot\n");

        var outcome = new MergeIntoDevelopRunner(git, log,
            NullLogger<MergeIntoDevelopRunner>.Instance)
            .Run("Fixture", "69", jobFolder, repo, "develop");

        Assert.Equal(MergeIntoIntegrationOutcome.Merged, outcome.Outcome);
        Assert.Equal("runner report\n", File.ReadAllText(runnerArtifact));
        Assert.False(File.Exists(Path.Combine(jobFolder, "legacy-repository-status.md")));
        Assert.False(File.Exists(Path.Combine(jobFolder,
            "legacy-repository-status-deadbeefcafe.md")));
    }

    [Fact]
    public void Run_NonConflictingRootStatus_KeepsDeliveryEditAndGateReuseEligibility()
    {
        var repo = SeedRepo("runner-status-clean-merge");
        EnableLegacyReports(repo);
        File.WriteAllText(Path.Combine(repo, "status.md"), "base report\n");
        Commit(repo, "docs: seed report");
        RunGit(repo, "checkout -q -b develop");
        RunGit(repo, "checkout -q -b task/68");
        File.WriteAllText(Path.Combine(repo, "status.md"), "delivery report\n");
        Commit(repo, "docs: update delivery report");
        RunGit(repo, "checkout -q develop");

        var (git, log) = Build(repo);
        var jobFolder = BeginRun(log, repo, jobId: "68");
        var outcome = new MergeIntoDevelopRunner(git, log,
            NullLogger<MergeIntoDevelopRunner>.Instance)
            .Run("Fixture", "68", jobFolder, repo, "develop");

        Assert.Equal(MergeIntoIntegrationOutcome.Merged, outcome.Outcome);
        Assert.False(outcome.ConflictsResolved);
        Assert.Equal("delivery report\n", RunGit(repo, $"show {outcome.MergedSha}:status.md").Out);
    }

    [Fact]
    public void Run_UnmanagedRootStatusConflict_RemainsARealConflict()
    {
        var repo = SeedRepo("runner-unmanaged-status-conflict");
        File.WriteAllText(Path.Combine(repo, "status.md"), "base report\n");
        Commit(repo, "docs: seed status content");
        RunGit(repo, "checkout -q -b develop");
        RunGit(repo, "checkout -q -b task/69");
        File.WriteAllText(Path.Combine(repo, "status.md"), "delivery content\n");
        Commit(repo, "docs: edit status content");
        RunGit(repo, "checkout -q develop");
        File.WriteAllText(Path.Combine(repo, "status.md"), "integration content\n");
        Commit(repo, "docs: edit integration content");

        var (git, log) = Build(repo);
        var jobFolder = BeginRun(log, repo, jobId: "69");
        var outcome = new MergeIntoDevelopRunner(git, log,
            NullLogger<MergeIntoDevelopRunner>.Instance)
            .Run("Fixture", "69", jobFolder, repo, "develop");

        Assert.Equal(MergeIntoIntegrationOutcome.AgentRoundRequired, outcome.Outcome);
        Assert.Contains("status.md", outcome.ConflictedFiles);
    }

    [Fact]
    public void Run_RootStatusAndCodeConflict_LeavesIntegrationConflictVisible()
    {
        var repo = SeedRepo("runner-status-and-code-conflict");
        EnableLegacyReports(repo);
        File.WriteAllText(Path.Combine(repo, "status.md"), "base report\n");
        File.WriteAllText(Path.Combine(repo, "feature.txt"), "base feature\n");
        Commit(repo, "chore: seed shared files");
        RunGit(repo, "checkout -q -b develop");
        RunGit(repo, "checkout -q -b task/67");
        File.WriteAllText(Path.Combine(repo, "status.md"), "delivery report\n");
        File.WriteAllText(Path.Combine(repo, "feature.txt"), "delivery feature\n");
        Commit(repo, "feat: edit shared files");
        RunGit(repo, "checkout -q develop");
        File.WriteAllText(Path.Combine(repo, "status.md"), "integration report\n");
        File.WriteAllText(Path.Combine(repo, "feature.txt"), "integration feature\n");
        Commit(repo, "chore: edit shared files");

        var (git, log) = Build(repo);
        var jobFolder = BeginRun(log, repo, jobId: "67");
        var outcome = new MergeIntoDevelopRunner(git, log,
            NullLogger<MergeIntoDevelopRunner>.Instance)
            .Run("Fixture", "67", jobFolder, repo, "develop");

        Assert.Equal(MergeIntoIntegrationOutcome.AgentRoundRequired, outcome.Outcome);
        Assert.Contains("feature.txt", outcome.ConflictedFiles);
        Assert.Equal(PipelineStepStatus.Failed, ReadMergeStep(log, jobFolder)?.Status);
        Assert.Equal("integration feature\n", File.ReadAllText(Path.Combine(repo, "feature.txt")));
    }
}
