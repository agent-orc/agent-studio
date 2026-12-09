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
    public async Task RunAsync_MainTarget_RunsFullSuiteOnExactSourceBeforeFastForward()
    {
        var repo = SeedRepo("runner-main-full-suite");
        RunGit(repo, "checkout -q -b task/50");
        File.WriteAllText(Path.Combine(repo, "task.txt"), "release work");
        Commit(repo, "feat: release work");
        var taskSha = RunGit(repo, "rev-parse task/50").Out.Trim();
        var mainBefore = RunGit(repo, "rev-parse main").Out.Trim();
        RunGit(repo, "checkout -q main");

        var (git, log, settings) = BuildWithSettings(repo);
        settings.SetBuildProfile("Fixture", new BuildProfile
        {
            TestCmds = [TagMarker("pre-main-suite-ran")],
        });
        var gateRunner = HermeticGateRunner();
        var runner = new MergeIntoDevelopRunner(
            git,
            log,
            NullLogger<MergeIntoDevelopRunner>.Instance,
            projectSettings: settings,
            preMainTestGate: new PreMainTestGate(gateRunner),
            preMainTimeout: TimeSpan.FromSeconds(30));
        var jobFolder = BeginRun(log, repo, jobId: "50");

        var outcome = await runner.RunAsync(
            "Fixture",
            "50",
            jobFolder,
            repo,
            "main",
            CancellationToken.None);

        Assert.Equal(MergeIntoIntegrationOutcome.Merged, outcome.Outcome);
        Assert.Equal(taskSha, outcome.MergedSha);
        Assert.NotEqual(mainBefore, taskSha);
        Assert.Equal(taskSha, Lane(repo, "main"));
        Assert.Equal(mainBefore, RunGit(repo, "rev-parse main").Out.Trim());
        Assert.True(HasTag(repo, "pre-main-suite-ran"), "the declared full-suite test command must run before main advances");

        var evidencePath = Assert.Single(
            Directory.GetFiles(Path.Combine(jobFolder, "post-steps"), "pre-main-test-gate-*.log"));
        var evidence = File.ReadAllText(evidencePath);
        Assert.Contains($"expectedSha={taskSha}", evidence);
        Assert.Contains($"testedSha={taskSha}", evidence);
        Assert.Contains("\"Level\": \"full\"", evidence);
        Assert.Contains("\"FullSuiteRequired\": true", evidence);
        Assert.Contains("\"FullSuiteRan\": true", evidence);

        var step = ReadMergeStep(log, jobFolder);
        Assert.NotNull(step);
        Assert.Equal(PipelineStepStatus.Passed, step!.Status);
        Assert.Contains("mandatory full suite passed", step.Reason);
        Assert.Contains("full-suite=required-and-run", step.VerdictSummary);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task RunAsync_MainTarget_WithDevelop_IntegratesDevelopThenFastForwardsMainAlongOneLine()
    {
        var repo = SeedRepo("runner-main-through-develop");
        var mainBefore = RunGit(repo, "rev-parse main").Out.Trim();
        RunGit(repo, "checkout -q -b develop");
        File.WriteAllText(Path.Combine(repo, "develop.txt"), "work line advanced");
        Commit(repo, "chore: advance develop");
        RunGit(repo, "checkout -q -b task/50-lineage");
        File.WriteAllText(Path.Combine(repo, "task.txt"), "release work");
        Commit(repo, "feat: release work");
        var taskSha = RunGit(repo, "rev-parse task/50-lineage").Out.Trim();
        RunGit(repo, "checkout -q main");

        var candidateWasDescendantOfMain = false;
        var (git, log, settings) = BuildWithSettings(repo);
        var gateRunner = new CapturingBuildTestGateRunner(
            new BuildTestGateResult(
                BuildTestGateVerdict.Ok,
                0,
                20,
                string.Empty,
                "full suite passed",
                true,
                false)
            {
                TestSelection = new TestSelectionAudit
                {
                    Level = TestExecutionLevels.Full,
                    FullSuiteRequired = true,
                    FullSuiteRan = true,
                },
            },
            () =>
            {
                var candidate = Lane(repo, "develop");
                candidateWasDescendantOfMain =
                    RunGit(repo, $"merge-base --is-ancestor {LaneRef("main")} {candidate}").Code == 0;
            });
        var runner = new MergeIntoDevelopRunner(
            git,
            log,
            NullLogger<MergeIntoDevelopRunner>.Instance,
            projectSettings: settings,
            preMainTestGate: new PreMainTestGate(gateRunner));
        var jobFolder = BeginRun(log, repo, jobId: "50-lineage");

        var outcome = await runner.RunAsync(
            "Fixture",
            "50-lineage",
            jobFolder,
            repo,
            "main",
            CancellationToken.None);

        var developTip = Lane(repo, "develop");
        var mainTip = Lane(repo, "main");
        Assert.Equal(MergeIntoIntegrationOutcome.Merged, outcome.Outcome);
        Assert.Equal(developTip, outcome.MergedSha);
        Assert.Equal(developTip, mainTip);
        Assert.NotEqual(taskSha, developTip);
        Assert.Equal(0, RunGit(repo, $"merge-base --is-ancestor {taskSha} {developTip}").Code);
        // AGT-2996: the developer checkout's main waits for the push worker.
        Assert.Equal(mainBefore, RunGit(repo, "rev-parse main").Out.Trim());
        Assert.Equal(0, RunGit(repo, $"merge-base --is-ancestor {mainBefore} {developTip}").Code);
        Assert.True(candidateWasDescendantOfMain);
        Assert.Equal(developTip, gateRunner.Request!.ExpectedSha);
        Assert.Equal("develop", gateRunner.Request.SubjectRef);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task RunAsync_MainTarget_WithDivergedDevelop_BlocksBeforeMergingTheDelivery()
    {
        var repo = SeedRepo("runner-main-diverged-from-develop");
        RunGit(repo, "checkout -q -b develop");
        File.WriteAllText(Path.Combine(repo, "develop.txt"), "develop-only work");
        Commit(repo, "chore: advance develop");
        var developBefore = RunGit(repo, "rev-parse develop").Out.Trim();
        RunGit(repo, "checkout -q -b task/diverged-lineage");
        File.WriteAllText(Path.Combine(repo, "task.txt"), "delivery work");
        Commit(repo, "feat: delivery work");
        var taskSha = RunGit(repo, "rev-parse task/diverged-lineage").Out.Trim();
        RunGit(repo, "checkout -q main");
        File.WriteAllText(Path.Combine(repo, "main.txt"), "main-only work");
        Commit(repo, "chore: advance main independently");
        var mainBefore = RunGit(repo, "rev-parse main").Out.Trim();

        var (git, log, settings) = BuildWithSettings(repo);
        var gateRunner = new CapturingBuildTestGateRunner(new BuildTestGateResult(
            BuildTestGateVerdict.Ok,
            0,
            20,
            string.Empty,
            "full suite passed",
            true,
            false));
        var runner = new MergeIntoDevelopRunner(
            git,
            log,
            NullLogger<MergeIntoDevelopRunner>.Instance,
            projectSettings: settings,
            preMainTestGate: new PreMainTestGate(gateRunner));
        var jobFolder = BeginRun(log, repo, jobId: "diverged-lineage");

        var outcome = await runner.RunAsync(
            "Fixture",
            "diverged-lineage",
            jobFolder,
            repo,
            "main",
            CancellationToken.None);

        Assert.Equal(MergeIntoIntegrationOutcome.Error, outcome.Outcome);
        Assert.Contains("main is not an ancestor of develop", outcome.Error);
        Assert.Equal(mainBefore, RunGit(repo, "rev-parse main").Out.Trim());
        Assert.Equal(developBefore, RunGit(repo, "rev-parse develop").Out.Trim());
        Assert.NotEqual(0, RunGit(repo, $"merge-base --is-ancestor {taskSha} develop").Code);
        Assert.Equal(0, gateRunner.Invocations);
    }

    [Fact]
    public async Task RunAsync_MainTarget_DocsOnlyDelivery_SkipsFullSuiteAndRebaseRequirement()
    {
        // AGT-2417 docs rule: a delivery whose whole diff is documentation
        // integrates through the light gate - no full suite, no
        // rebased-onto-main requirement - via a conflict-checked merge.
        var repo = SeedRepo("runner-main-docs-only");
        RunGit(repo, "checkout -q -b task/docs");
        Directory.CreateDirectory(Path.Combine(repo, "docs"));
        File.WriteAllText(Path.Combine(repo, "docs", "note.md"), "docs-only delivery");
        Commit(repo, "docs: research note");
        var taskSha = RunGit(repo, "rev-parse task/docs").Out.Trim();
        // main advances AFTER the branch was cut, so the delivery is NOT
        // rebased onto main - the strict path would refuse it.
        RunGit(repo, "checkout -q main");
        File.WriteAllText(Path.Combine(repo, "mainline.txt"), "independent mainline work");
        Commit(repo, "feat: mainline moved on");
        var mainBefore = RunGit(repo, "rev-parse main").Out.Trim();

        var (git, log, settings) = BuildWithSettings(repo);
        settings.SetBuildProfile("Fixture", new BuildProfile
        {
            TestCmds = [TagMarker("pre-main-suite-ran")],
        });
        var runner = new MergeIntoDevelopRunner(
            git,
            log,
            NullLogger<MergeIntoDevelopRunner>.Instance,
            projectSettings: settings,
            preMainTestGate: new PreMainTestGate(HermeticGateRunner()),
            preMainTimeout: TimeSpan.FromSeconds(30));
        var jobFolder = BeginRun(log, repo, jobId: "docs");

        var outcome = await runner.RunAsync(
            "Fixture",
            "docs",
            jobFolder,
            repo,
            "main",
            CancellationToken.None);

        Assert.Equal(MergeIntoIntegrationOutcome.Merged, outcome.Outcome);
        Assert.Empty(outcome.RebasedCommits);
        Assert.False(HasTag(repo, "pre-main-suite-ran"),
            "a docs-only delivery must not run the full suite");
        // The docs delivery landed on the main integration lane as a merge
        // commit; the checkout's main waits for the push worker (AGT-2996).
        Assert.Equal(0, RunGit(repo, $"rev-parse --verify {LaneRef("main")}^2").Code);
        Assert.Equal(taskSha, RunGit(repo, $"rev-parse {LaneRef("main")}^2").Out.Trim());
        Assert.Equal(0, RunGit(repo, $"merge-base --is-ancestor {taskSha} {LaneRef("main")}").Code);
        Assert.Equal(mainBefore, RunGit(repo, "rev-parse main").Out.Trim());

        var evidencePath = Assert.Single(
            Directory.GetFiles(Path.Combine(jobFolder, "post-steps"), "pre-main-test-gate-*.log"));
        var evidence = File.ReadAllText(evidencePath);
        Assert.Contains("verdict=Skipped", evidence);
        Assert.Contains("Docs-only delivery", evidence);
        Assert.Contains("budget=none", evidence);
        Assert.Contains("--- dependency-cache.json ---", evidence);

        var step = ReadMergeStep(log, jobFolder);
        Assert.NotNull(step);
        Assert.Equal(PipelineStepStatus.Passed, step!.Status);
    }

    [Fact]
    public async Task RunAsync_MainTarget_DocsOnlyClassification_FailsClosedForCodePaths()
    {
        // One code file in the diff keeps the delivery on the strict release
        // path: the mandatory full suite runs, on the merge result because the
        // delivery is behind main (AGT-3435).
        var repo = SeedRepo("runner-main-docs-and-code");
        RunGit(repo, "checkout -q -b task/mixed");
        Directory.CreateDirectory(Path.Combine(repo, "docs"));
        File.WriteAllText(Path.Combine(repo, "docs", "note.md"), "docs part");
        File.WriteAllText(Path.Combine(repo, "logic.cs"), "// code part");
        Commit(repo, "feat: docs + code");
        RunGit(repo, "checkout -q main");
        File.WriteAllText(Path.Combine(repo, "mainline.txt"), "independent mainline work");
        Commit(repo, "feat: mainline moved on");
        var mainSha = RunGit(repo, "rev-parse main").Out.Trim();

        var (git, log, settings) = BuildWithSettings(repo);
        settings.SetBuildProfile("Fixture", new BuildProfile
        {
            TestCmds = [TagMarker("pre-main-suite-ran")],
        });
        var runner = new MergeIntoDevelopRunner(
            git,
            log,
            NullLogger<MergeIntoDevelopRunner>.Instance,
            projectSettings: settings,
            preMainTestGate: new PreMainTestGate(HermeticGateRunner()),
            preMainTimeout: TimeSpan.FromSeconds(30));
        var jobFolder = BeginRun(log, repo, jobId: "mixed");

        var outcome = await runner.RunAsync(
            "Fixture",
            "mixed",
            jobFolder,
            repo,
            "main",
            CancellationToken.None);

        Assert.Equal(MergeIntoIntegrationOutcome.Merged, outcome.Outcome);
        Assert.True(HasTag(repo, "pre-main-suite-ran"), "a delivery with code paths must run the full suite");
        Assert.Equal(outcome.MergedSha, RunGit(repo, "rev-parse pre-main-suite-ran").Out.Trim());
        Assert.Equal(mainSha, RunGit(repo, $"rev-parse {LaneRef("main")}^1").Out.Trim());
        Assert.Equal(mainSha, RunGit(repo, "rev-parse main").Out.Trim());
    }

    [Fact]
    public async Task RunAsync_MainTarget_FetchesImmutableRemoteDeliveryWithoutTaskBranch()
    {
        var (repo, _) = SeedRepoWithOrigin("runner-main-remote-ref");
        const string deliveryRef = "agent-studio/results/run-remote-main/result";
        RunGit(repo, $"checkout -q -b {deliveryRef} main");
        File.WriteAllText(Path.Combine(repo, "remote-main.txt"), "remote release work");
        Commit(repo, "feat: remote release work");
        var resultSha = RunGit(repo, "rev-parse HEAD").Out.Trim();
        RunGit(repo, $"push -q origin {deliveryRef}:{deliveryRef}");
        RunGit(repo, "checkout -q main");
        RunGit(repo, $"branch -D {deliveryRef}");
        RunGit(repo, $"update-ref -d refs/remotes/origin/{deliveryRef}");
        var mainBefore = RunGit(repo, "rev-parse main").Out.Trim();

        var (git, log, settings) = BuildWithSettings(repo);
        var gateRunner = new CapturingBuildTestGateRunner(new BuildTestGateResult(
            BuildTestGateVerdict.Ok,
            0,
            20,
            string.Empty,
            "full suite passed",
            true,
            false)
        {
            TestSelection = new TestSelectionAudit
            {
                Level = TestExecutionLevels.Full,
                FullSuiteRequired = true,
                FullSuiteRan = true,
            },
        });
        var runner = new MergeIntoDevelopRunner(
            git,
            log,
            NullLogger<MergeIntoDevelopRunner>.Instance,
            projectSettings: settings,
            preMainTestGate: new PreMainTestGate(gateRunner));
        var jobFolder = BeginRun(log, repo, jobId: "remote-main");
        ReviewSubjectStore.Write(jobFolder, new ReviewSubjectRecord
        {
            TaskKey = "AGT-REMOTE-MAIN",
            RunAttemptId = "run-remote-main",
            Project = "Fixture",
            Repository = repo,
            ResultSha = resultSha,
            AttemptChainId = "attempt-remote-main",
            Executor = "agent-runner-01",
            LeaseId = "lease-remote-main",
            FencingToken = 1,
            ImmutableResultRef = deliveryRef,
            IntegrationBranch = "refs/heads/main",
            CompletedAtUtc = DateTimeOffset.UtcNow,
        });

        var outcome = await runner.RunAsync(
            "Fixture",
            "remote-main",
            jobFolder,
            repo,
            "main",
            CancellationToken.None);

        Assert.Equal(MergeIntoIntegrationOutcome.Merged, outcome.Outcome);
        Assert.Equal(resultSha, outcome.MergedSha);
        Assert.Equal(resultSha, Lane(repo, "main"));
        Assert.Equal(mainBefore, RunGit(repo, "rev-parse main").Out.Trim());
        Assert.False(git.BranchExists(repo, WorktreeTaskLifecycle.BranchFor("remote-main")));
        Assert.Equal(resultSha, gateRunner.Request!.ExpectedSha);
    }

    [Fact]
    public async Task RunAsync_MainTarget_AlreadyOnOriginWithoutGateEvidence_IsANoOpWithoutTheFullSuite()
    {
        var (repo, remote) = SeedRepoWithOrigin("runner-main-stale-local");
        const string deliveryRef = "agent-studio/results/run-stale-main/result";
        RunGit(repo, $"checkout -q -b {deliveryRef} main");
        File.WriteAllText(Path.Combine(repo, "already-released.txt"), "released out of band");
        Commit(repo, "feat: already released work");
        var resultSha = RunGit(repo, "rev-parse HEAD").Out.Trim();
        RunGit(repo, $"push -q origin {deliveryRef}:{deliveryRef}");
        RunGit(repo, "checkout -q main");
        RunGit(repo, $"branch -D {deliveryRef}");
        var staleMain = RunGit(repo, "rev-parse main").Out.Trim();

        var integrator = Path.Combine(_tempDir, "runner-main-stale-integrator");
        RunGit(_tempDir, $"clone -q \"{remote}\" \"{integrator}\"");
        RunGit(integrator, "checkout -q main");
        RunGit(integrator, $"merge -q --ff-only origin/{deliveryRef}");
        RunGit(integrator, "push -q origin main");
        Assert.Equal(staleMain, RunGit(repo, "rev-parse origin/main").Out.Trim());

        var (git, log, settings) = BuildWithSettings(repo);
        // AGT-3002: main was advanced out of band, so no gate this card can
        // name ever passed on that tree; containment alone does not verify it.
        // AGT-3103: origin/main already carries the delivery, so nothing is
        // released and the mandatory full suite does not run for it either.
        var gateRunner = new CapturingBuildTestGateRunner(new BuildTestGateResult(
            BuildTestGateVerdict.Ok,
            0,
            20,
            string.Empty,
            "full suite passed",
            true,
            false)
        {
            TestSelection = new TestSelectionAudit
            {
                Level = TestExecutionLevels.Full,
                FullSuiteRequired = true,
                FullSuiteRan = true,
            },
        });
        var runner = new MergeIntoDevelopRunner(
            git,
            log,
            NullLogger<MergeIntoDevelopRunner>.Instance,
            projectSettings: settings,
            preMainTestGate: new PreMainTestGate(gateRunner));
        var jobFolder = BeginRun(log, repo, jobId: "stale-main");
        ReviewSubjectStore.Write(jobFolder, new ReviewSubjectRecord
        {
            TaskKey = "AGT-STALE-MAIN",
            RunAttemptId = "run-stale-main",
            Project = "Fixture",
            Repository = repo,
            ResultSha = resultSha,
            AttemptChainId = "attempt-stale-main",
            Executor = "agent-runner-01",
            LeaseId = "lease-stale-main",
            FencingToken = 1,
            ImmutableResultRef = deliveryRef,
            IntegrationBranch = "refs/heads/main",
            CompletedAtUtc = DateTimeOffset.UtcNow,
        });

        var outcome = await runner.RunAsync(
            "Fixture",
            "stale-main",
            jobFolder,
            repo,
            "main",
            CancellationToken.None);

        Assert.Equal(MergeIntoIntegrationOutcome.AlreadyMerged, outcome.Outcome);
        Assert.Equal(0, gateRunner.Invocations);
        Assert.Equal(resultSha, outcome.MergedSha);
        Assert.Equal(resultSha, outcome.ContainmentSha);
        Assert.True(outcome.VerificationPending);
        var verification = IntegrationVerificationStore.Read(jobFolder);
        Assert.NotNull(verification);
        Assert.Equal(IntegrationVerificationStates.Unverified, verification!.State);
        Assert.Equal(IntegrationVerificationEvidence.None, verification.Evidence);
        Assert.Equal(resultSha, verification.Sha);
        Assert.Equal(resultSha, verification.ContainmentSha);
        // AGT-2996: the lane follows origin; the stale local main is left to
        // the push worker's release, not moved by the merge step.
        Assert.Equal(resultSha, Lane(repo, "main"));
        Assert.Equal(staleMain, RunGit(repo, "rev-parse main").Out.Trim());
        Assert.Equal(resultSha, RunGit(repo, "rev-parse origin/main").Out.Trim());
        var step = ReadMergeStep(log, jobFolder);
        Assert.NotNull(step);
        Assert.Equal("already-merged", step!.Verdict);
    }

    [Fact]
    public async Task RunAsync_MainTarget_RedFullSuiteLeavesMainUnchanged()
    {
        var repo = SeedRepo("runner-main-red");
        RunGit(repo, "checkout -q -b task/51");
        File.WriteAllText(Path.Combine(repo, "task.txt"), "blocked release work");
        Commit(repo, "feat: blocked release work");
        var mainBefore = RunGit(repo, "rev-parse main").Out.Trim();
        RunGit(repo, "checkout -q main");

        var (git, log, settings) = BuildWithSettings(repo);
        var gateRunner = new CapturingBuildTestGateRunner(new BuildTestGateResult(
            BuildTestGateVerdict.Fail,
            1,
            20,
            "release regression",
            "full-suite test failed; output: stderr: exact release regression",
            true,
            false)
        {
            ViolatedBudget = new BuildTestGateBudgetEvidence(
                "gate-run", 3_600_000, 3_600_041, "verification"),
            DependencyCache =
            [
                new BuildTestGateDependencyCacheEvidence(
                    ".", "hit", "lock-unchanged", "abc123", ["package-lock.json"], false),
            ],
            TestSelection = new TestSelectionAudit
            {
                Level = TestExecutionLevels.Full,
                FullSuiteRequired = true,
                FullSuiteRan = true,
            },
        });
        var runner = new MergeIntoDevelopRunner(
            git,
            log,
            NullLogger<MergeIntoDevelopRunner>.Instance,
            projectSettings: settings,
            preMainTestGate: new PreMainTestGate(gateRunner));
        var jobFolder = BeginRun(log, repo, jobId: "51");

        var outcome = await runner.RunAsync(
            "Fixture",
            "51",
            jobFolder,
            repo,
            "main",
            CancellationToken.None);

        Assert.Equal(MergeIntoIntegrationOutcome.Error, outcome.Outcome);
        Assert.Contains("Pre-main full suite blocked", outcome.Error);
        Assert.Equal(mainBefore, RunGit(repo, "rev-parse main").Out.Trim());
        Assert.Equal(1, gateRunner.Invocations);
        Assert.Equal(TestExecutionLevels.Full, gateRunner.Request!.RequiredTestLevel);
        Assert.True(gateRunner.Request.RequireExactSubject);

        var step = ReadMergeStep(log, jobFolder);
        Assert.NotNull(step);
        Assert.Equal(PipelineStepStatus.Failed, step!.Status);
        Assert.Contains("output: stderr: exact release regression", step.Reason);
        var evidencePath = Assert.Single(
            Directory.GetFiles(Path.Combine(jobFolder, "post-steps"), "pre-main-test-gate-*.log"));
        var evidence = File.ReadAllText(evidencePath);
        Assert.Contains("budget=gate-run limitMs=3600000 consumedMs=3600041 phase=verification", evidence);
        Assert.Contains("\"State\": \"hit\"", evidence);
        Assert.Contains("\"Reason\": \"lock-unchanged\"", evidence);
        Assert.Contains("\"InstallRan\": false", evidence);
    }

    [Fact]
    public async Task RunAsync_MainTarget_SourceMovesDuringSuiteLeavesMainUnchanged()
    {
        var repo = SeedRepo("runner-main-source-moved");
        RunGit(repo, "checkout -q -b task/52");
        File.WriteAllText(Path.Combine(repo, "task.txt"), "tested release work");
        Commit(repo, "feat: tested release work");
        var testedSha = RunGit(repo, "rev-parse task/52").Out.Trim();
        File.WriteAllText(Path.Combine(repo, "late.txt"), "late untested work");
        Commit(repo, "feat: late untested work");
        RunGit(repo, "branch task/52-next");
        RunGit(repo, "checkout -q main");
        RunGit(repo, $"branch -f task/52 {testedSha}");
        var mainBefore = RunGit(repo, "rev-parse main").Out.Trim();

        var (git, log, settings) = BuildWithSettings(repo);
        var gateRunner = new CapturingBuildTestGateRunner(
            new BuildTestGateResult(
                BuildTestGateVerdict.Ok,
                0,
                20,
                "",
                "full suite passed",
                true,
                false)
            {
                TestSelection = new TestSelectionAudit
                {
                    Level = TestExecutionLevels.Full,
                    FullSuiteRequired = true,
                    FullSuiteRan = true,
                },
            },
            () => RunGit(repo, "branch -f task/52 task/52-next"));
        var runner = new MergeIntoDevelopRunner(
            git,
            log,
            NullLogger<MergeIntoDevelopRunner>.Instance,
            projectSettings: settings,
            preMainTestGate: new PreMainTestGate(gateRunner));
        var jobFolder = BeginRun(log, repo, jobId: "52");

        var outcome = await runner.RunAsync(
            "Fixture",
            "52",
            jobFolder,
            repo,
            "main",
            CancellationToken.None);

        Assert.Equal(MergeIntoIntegrationOutcome.Error, outcome.Outcome);
        Assert.Contains("moved after the pre-main test run", outcome.Error);
        Assert.Equal(mainBefore, RunGit(repo, "rev-parse main").Out.Trim());
        Assert.Equal(testedSha, gateRunner.Request!.ExpectedSha);
    }
}
