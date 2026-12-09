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
    [Trait("Category", "MachineBound")]
    public async Task RunAsync_DevelopTarget_AlreadyMergedWithExactGreenGateReceipt_ReusesReceipt()
    {
        var repo = SeedRepo("run-already-merged-gated");
        RunGit(repo, "checkout -q -b develop");
        var published = RunGit(repo, "rev-parse develop").Out.Trim();
        RunGit(repo, "checkout -q -b task/45");
        File.WriteAllText(Path.Combine(repo, "task.txt"), "task work");
        Commit(repo, "feat: task work");
        RunGit(repo, "checkout -q develop");
        RunGit(repo, "merge -q --no-ff -m \"chore: pre-merged\" task/45");
        var tip = RunGit(repo, "rev-parse refs/heads/develop").Out.Trim();
        // AGT-3103: only the unpublished lane carries the delivery, so a push
        // follows and the AGT-3002 rule of exact evidence or one gate applies.
        KeepOnUnpublishedLane(repo, "develop", published);

        var (git, log, settings) = BuildWithSettings(repo);
        settings.SetBuildProfile("Fixture", new BuildProfile { BuildCmds = ["cd ."] });
        var gateRunner = new CapturingBuildTestGateRunner(new BuildTestGateResult(
            BuildTestGateVerdict.Fail,
            1,
            20,
            string.Empty,
            "a matching durable receipt must prevent this rerun",
            true,
            false));
        var queue = new IntegrationPushQueue();
        var jobFolder = BeginRun(log, repo, jobId: "45");
        var evidenceDir = Path.Combine(jobFolder, "post-steps");
        Directory.CreateDirectory(evidenceDir);
        File.WriteAllText(
            Path.Combine(evidenceDir, "pre-develop-build-gate-1.log"),
            $"verdict=Ok exit=0 durationMs=20\n" +
            $"expectedSha={tip} testedSha={tip}\n" +
            "reason=original exact gate passed\n");
        var runner = new MergeIntoDevelopRunner(
            git,
            log,
            NullLogger<MergeIntoDevelopRunner>.Instance,
            pushQueue: queue,
            projectSettings: settings,
            preDevelopBuildGate: new PreDevelopBuildGate(gateRunner));

        var outcome = await runner.RunAsync(
            "Fixture", "45", jobFolder, repo, "develop", CancellationToken.None);

        Assert.Equal(MergeIntoIntegrationOutcome.AlreadyMerged, outcome.Outcome);
        Assert.Equal(tip, outcome.MergedSha);
        Assert.Equal(0, gateRunner.Invocations);
        Assert.True(queue.Reader.TryRead(out var queued));
        Assert.Equal(tip, queued!.ApprovedSha);

        var step = ReadMergeStep(log, jobFolder);
        Assert.NotNull(step);
        Assert.Equal(PipelineStepStatus.Passed, step!.Status);
        Assert.Equal("already-merged", step.Verdict);
        Assert.Contains("Exact build-gate verdict Ok", step.Reason);
        Assert.Equal("original exact gate passed", step.VerdictSummary);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task RunAsync_MainTarget_ContainedDeliveryWithPreDevelopReceipt_DoesNotCountForMain()
    {
        var repo = SeedRepo("contained-main-pre-develop-receipt");
        RunGit(repo, "checkout -q -b task/main-contained");
        File.WriteAllText(Path.Combine(repo, "rule.cs"), "public class Rule {}\n");
        Commit(repo, "feat: delivered code");
        RunGit(repo, "checkout -q main");
        RunGit(repo, "merge -q --ff-only task/main-contained");
        var tip = RunGit(repo, "rev-parse main").Out.Trim();

        var (git, log, settings) = BuildWithSettings(repo);
        var gateRunner = new CapturingBuildTestGateRunner(new BuildTestGateResult(
            BuildTestGateVerdict.Ok, 0, 20, string.Empty, "pre-main full suite passed", true, false)
        {
            TestSelection = new TestSelectionAudit
            {
                Level = TestExecutionLevels.Full,
                FullSuiteRequired = true,
                FullSuiteRan = true,
            },
        });
        var jobFolder = BeginRun(log, repo, jobId: "main-contained");
        var evidenceDir = Path.Combine(jobFolder, "post-steps");
        Directory.CreateDirectory(evidenceDir);
        File.WriteAllText(
            Path.Combine(evidenceDir, "pre-develop-build-gate-1.log"),
            $"verdict=NotApplicable exit=n/a durationMs=0\n" +
            $"expectedSha={tip} testedSha={tip}\n" +
            "reason=no pre-develop gate applies\n");
        var runner = new MergeIntoDevelopRunner(
            git, log, NullLogger<MergeIntoDevelopRunner>.Instance,
            projectSettings: settings,
            preMainTestGate: new PreMainTestGate(gateRunner));

        var outcome = await runner.RunAsync(
            "Fixture", "main-contained", jobFolder, repo, "main", CancellationToken.None);

        // A pre-develop receipt never satisfies the mandatory pre-main full
        // suite. AGT-3103: main already carries the delivery, so the no-op
        // runs no suite either and the card stays unverified.
        Assert.Equal(MergeIntoIntegrationOutcome.AlreadyMerged, outcome.Outcome);
        Assert.Equal(0, gateRunner.Invocations);
        Assert.Equal(tip, outcome.ContainmentSha);
        Assert.True(outcome.VerificationPending);
        Assert.Equal(IntegrationVerificationStates.Unverified,
            IntegrationVerificationStore.Read(jobFolder)?.State);
        Assert.Empty(Directory.GetFiles(evidenceDir, "pre-main-test-gate-*.log"));
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task RunAsync_DevelopTarget_AlreadyMergedWithoutReceipt_RedGateNeverPassesOrEnqueues()
    {
        var repo = SeedRepo("run-already-merged-red-gate");
        RunGit(repo, "checkout -q -b develop");
        var published = RunGit(repo, "rev-parse develop").Out.Trim();
        RunGit(repo, "checkout -q -b task/46");
        File.WriteAllText(Path.Combine(repo, "task.txt"), "task work");
        Commit(repo, "feat: task work");
        RunGit(repo, "checkout -q develop");
        RunGit(repo, "merge -q --no-ff -m \"chore: merge before crash\" task/46");
        var tip = RunGit(repo, "rev-parse refs/heads/develop").Out.Trim();
        // AGT-3103: only the unpublished lane carries the delivery, so a push
        // follows and the AGT-3002 rule of exact evidence or one gate applies.
        KeepOnUnpublishedLane(repo, "develop", published);

        var (git, log, settings) = BuildWithSettings(repo);
        settings.SetBuildProfile("Fixture", new BuildProfile { BuildCmds = ["cd ."] });
        var gateRunner = new CapturingBuildTestGateRunner(new BuildTestGateResult(
            BuildTestGateVerdict.Fail,
            1,
            20,
            "compile error",
            "recovery gate failed",
            true,
            false));
        var queue = new IntegrationPushQueue();
        var jobFolder = BeginRun(log, repo, jobId: "46");
        var runner = new MergeIntoDevelopRunner(
            git,
            log,
            NullLogger<MergeIntoDevelopRunner>.Instance,
            pushQueue: queue,
            projectSettings: settings,
            preDevelopBuildGate: new PreDevelopBuildGate(gateRunner));

        var outcome = await runner.RunAsync(
            "Fixture", "46", jobFolder, repo, "develop", CancellationToken.None);

        Assert.Equal(1, gateRunner.Invocations);
        Assert.Equal(tip, gateRunner.Request!.ExpectedSha);
        Assert.Equal(MergeIntoIntegrationOutcome.GateFailed, outcome.Outcome);
        Assert.Equal(tip, Lane(repo, "develop"));
        Assert.False(queue.Reader.TryRead(out _));

        var step = ReadMergeStep(log, jobFolder);
        Assert.NotNull(step);
        Assert.Equal(PipelineStepStatus.Failed, step!.Status);
        Assert.Equal("gate-failed", step.Verdict);
        Assert.Contains("no push was released", step.Reason);
        var verification = IntegrationVerificationStore.Read(jobFolder);
        Assert.Equal(IntegrationVerificationStates.Unverified, verification?.State);
        Assert.Equal(IntegrationVerificationEvidence.GateRun, verification?.Evidence);
        Assert.True(verification?.GateFailed);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task RunAsync_DevelopTarget_AlreadyMergedWithDifferentShaReceipt_RerunsExactGate()
    {
        var repo = SeedRepo("run-already-merged-wrong-receipt");
        RunGit(repo, "checkout -q -b develop");
        var published = RunGit(repo, "rev-parse develop").Out.Trim();
        RunGit(repo, "checkout -q -b task/47");
        File.WriteAllText(Path.Combine(repo, "task.txt"), "task work");
        Commit(repo, "feat: task work");
        var deliveryTip = RunGit(repo, "rev-parse refs/heads/task/47").Out.Trim();
        RunGit(repo, "checkout -q develop");
        // develop moved on, so the merge result is a different tree than the
        // delivery the receipt covered.
        File.WriteAllText(Path.Combine(repo, "develop.txt"), "develop work");
        Commit(repo, "feat: develop work");
        RunGit(repo, "merge -q --no-ff -m \"chore: merge before crash\" task/47");
        var integrationTip = RunGit(repo, "rev-parse refs/heads/develop").Out.Trim();
        // AGT-3103: only the unpublished lane carries the delivery, so a push
        // follows and the AGT-3002 rule of exact evidence or one gate applies.
        KeepOnUnpublishedLane(repo, "develop", published);

        var (git, log, settings) = BuildWithSettings(repo);
        settings.SetBuildProfile("Fixture", new BuildProfile { BuildCmds = ["cd ."] });
        var gateRunner = new CapturingBuildTestGateRunner(new BuildTestGateResult(
            BuildTestGateVerdict.Ok,
            0,
            20,
            string.Empty,
            "exact recovery gate passed",
            true,
            false));
        var queue = new IntegrationPushQueue();
        var jobFolder = BeginRun(log, repo, jobId: "47");
        var evidenceDir = Path.Combine(jobFolder, "post-steps");
        Directory.CreateDirectory(evidenceDir);
        File.WriteAllText(
            Path.Combine(evidenceDir, "pre-develop-build-gate-1.log"),
            $"verdict=Ok exit=0 durationMs=20\n" +
            $"expectedSha={deliveryTip} testedSha={deliveryTip}\n" +
            "reason=gate covered only the delivery, not the merge result\n");
        var runner = new MergeIntoDevelopRunner(
            git,
            log,
            NullLogger<MergeIntoDevelopRunner>.Instance,
            pushQueue: queue,
            projectSettings: settings,
            preDevelopBuildGate: new PreDevelopBuildGate(gateRunner));

        var outcome = await runner.RunAsync(
            "Fixture", "47", jobFolder, repo, "develop", CancellationToken.None);

        Assert.Equal(MergeIntoIntegrationOutcome.AlreadyMerged, outcome.Outcome);
        Assert.Equal(1, gateRunner.Invocations);
        Assert.Equal(integrationTip, gateRunner.Request!.ExpectedSha);
        Assert.True(queue.Reader.TryRead(out var queued));
        Assert.Equal(integrationTip, queued!.ApprovedSha);
        Assert.Equal(
            2,
            Directory.GetFiles(evidenceDir, "pre-develop-build-gate-*.log").Length);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task RunAsync_ContainedCodeDeliveryWithoutReviewSubject_LaterDocsTipStillRunsGate()
    {
        var repo = SeedRepo("contained-code-before-docs-tip");
        RunGit(repo, "checkout -q -b develop");
        var published = RunGit(repo, "rev-parse develop").Out.Trim();
        RunGit(repo, "checkout -q -b task/delivery-range");
        Directory.CreateDirectory(Path.Combine(repo, "backend"));
        File.WriteAllText(Path.Combine(repo, "backend", "Rule.cs"), "public class Rule {}\n");
        Commit(repo, "feat: delivered code");
        Directory.CreateDirectory(Path.Combine(repo, "docs"));
        File.WriteAllText(Path.Combine(repo, "docs", "delivery.md"), "delivery notes\n");
        Commit(repo, "docs: describe delivered code");
        RunGit(repo, "checkout -q develop");
        RunGit(repo, "merge -q --no-ff -m \"chore: merge without a gate\" task/delivery-range");
        File.WriteAllText(Path.Combine(repo, "docs", "later.md"), "later notes\n");
        Commit(repo, "docs: advance the integration tip");
        var tip = RunGit(repo, "rev-parse develop").Out.Trim();
        // AGT-3103: only the unpublished lane carries the delivery, so a push
        // follows and the AGT-3002 rule of exact evidence or one gate applies.
        KeepOnUnpublishedLane(repo, "develop", published);

        var (git, log, settings) = BuildWithSettings(repo);
        var gateRunner = new CapturingBuildTestGateRunner(new BuildTestGateResult(
            BuildTestGateVerdict.Ok, 0, 20, string.Empty, "code delivery gate passed", true, false));
        var jobFolder = BeginRun(log, repo, jobId: "delivery-range");
        Assert.Null(ReviewSubjectStore.Read(jobFolder));
        var runner = new MergeIntoDevelopRunner(
            git, log, NullLogger<MergeIntoDevelopRunner>.Instance,
            projectSettings: settings,
            preDevelopBuildGate: new PreDevelopBuildGate(gateRunner));

        var outcome = await runner.RunAsync(
            "Fixture", "delivery-range", jobFolder, repo, "develop", CancellationToken.None);

        Assert.Equal(MergeIntoIntegrationOutcome.AlreadyMerged, outcome.Outcome);
        Assert.Equal(1, gateRunner.Invocations);
        Assert.Equal(tip, gateRunner.Request!.ExpectedSha);
        Assert.Contains("backend/Rule.cs", gateRunner.ChangedFiles!);
        // AGT-3070: the verification gate registers no health context either.
        Assert.Null(gateRunner.Request.WatchPath);
        Assert.Equal(IntegrationVerificationStates.Verified,
            IntegrationVerificationStore.Read(jobFolder)?.State);
    }

    /// <summary>
    /// AGT-3002 - the incident shape: the only gate that ran on the exact tree
    /// now on develop failed and rolled back, but the tree reached the branch
    /// anyway. That red receipt is the once-run verdict; the lane neither
    /// reruns it nor completes the card.
    /// </summary>
    [Fact]
    public async Task RunAsync_DevelopTarget_AlreadyMergedWithRedReceiptForTheExactTree_StaysUnverifiedWithoutRerun()
    {
        var repo = SeedRepo("run-already-merged-red-receipt");
        RunGit(repo, "checkout -q -b develop");
        RunGit(repo, "checkout -q -b task/49");
        File.WriteAllText(Path.Combine(repo, "task.txt"), "task work");
        Commit(repo, "feat: task work");
        RunGit(repo, "checkout -q develop");
        RunGit(repo, "merge -q --no-ff -m \"chore: pushed before the gate verdict\" task/49");
        var tip = RunGit(repo, "rev-parse refs/heads/develop").Out.Trim();

        var (git, log, settings) = BuildWithSettings(repo);
        settings.SetBuildProfile("Fixture", new BuildProfile { BuildCmds = ["cd ."] });
        var gateRunner = new CapturingBuildTestGateRunner(new BuildTestGateResult(
            BuildTestGateVerdict.Ok, 0, 20, string.Empty, "must not rerun a settled tree", true, false));
        var queue = new IntegrationPushQueue();
        var jobFolder = BeginRun(log, repo, jobId: "49");
        var evidenceDir = Path.Combine(jobFolder, "post-steps");
        Directory.CreateDirectory(evidenceDir);
        File.WriteAllText(
            Path.Combine(evidenceDir, "pre-develop-build-gate-1.log"),
            $"verdict=Fail exit=1 durationMs=20 failureKind=Code\n" +
            $"expectedSha={tip} testedSha={tip}\n" +
            "reason=2 tests failed; develop was rolled back\n");
        var runner = new MergeIntoDevelopRunner(
            git,
            log,
            NullLogger<MergeIntoDevelopRunner>.Instance,
            pushQueue: queue,
            projectSettings: settings,
            preDevelopBuildGate: new PreDevelopBuildGate(gateRunner));

        var outcome = await runner.RunAsync(
            "Fixture", "49", jobFolder, repo, "develop", CancellationToken.None);

        Assert.Equal(MergeIntoIntegrationOutcome.GateFailed, outcome.Outcome);
        Assert.Equal(0, gateRunner.Invocations);
        Assert.False(queue.Reader.TryRead(out _));
        Assert.Equal(tip, RunGit(repo, "rev-parse refs/heads/develop").Out.Trim());
        var verification = IntegrationVerificationStore.Read(jobFolder);
        Assert.NotNull(verification);
        Assert.Equal(IntegrationVerificationStates.Unverified, verification!.State);
        Assert.Equal(IntegrationVerificationEvidence.GateReceipt, verification.Evidence);
        Assert.True(verification.GateFailed);
        Assert.Equal(tip, verification.Sha);
        var step = ReadMergeStep(log, jobFolder);
        Assert.Equal("gate-failed", step!.Verdict);
        Assert.Contains("integrated-unverified", step.Reason);
        Assert.Contains("2 tests failed", step.Reason);
    }

    [Fact]
    public async Task RunAsync_DevelopTarget_AlreadyMergedWithGreenReceiptForTheSameTree_CompletesWithoutRerun()
    {
        // The receipt names another commit object, but that object carries the
        // exact tree now on develop: the gate verdict is about that content.
        var repo = SeedRepo("run-already-merged-same-tree");
        RunGit(repo, "checkout -q -b develop");
        RunGit(repo, "checkout -q -b task/50");
        File.WriteAllText(Path.Combine(repo, "task.txt"), "task work");
        Commit(repo, "feat: task work");
        var deliveryTip = RunGit(repo, "rev-parse refs/heads/task/50").Out.Trim();
        RunGit(repo, "checkout -q develop");
        RunGit(repo, "merge -q --no-ff -m \"chore: merged\" task/50");
        var integrationTip = RunGit(repo, "rev-parse refs/heads/develop").Out.Trim();
        Assert.Equal(
            RunGit(repo, $"rev-parse {deliveryTip}^{{tree}}").Out.Trim(),
            RunGit(repo, $"rev-parse {integrationTip}^{{tree}}").Out.Trim());

        var (git, log, settings) = BuildWithSettings(repo);
        settings.SetBuildProfile("Fixture", new BuildProfile { BuildCmds = ["cd ."] });
        var gateRunner = new CapturingBuildTestGateRunner(new BuildTestGateResult(
            BuildTestGateVerdict.Fail, 1, 20, string.Empty, "must not run", true, false));
        var jobFolder = BeginRun(log, repo, jobId: "50");
        var evidenceDir = Path.Combine(jobFolder, "post-steps");
        Directory.CreateDirectory(evidenceDir);
        File.WriteAllText(
            Path.Combine(evidenceDir, "pre-develop-build-gate-1.log"),
            $"verdict=Ok exit=0 durationMs=20\n" +
            $"expectedSha={deliveryTip} testedSha={deliveryTip}\n" +
            "reason=gate passed on the same tree\n");
        var runner = new MergeIntoDevelopRunner(
            git,
            log,
            NullLogger<MergeIntoDevelopRunner>.Instance,
            projectSettings: settings,
            preDevelopBuildGate: new PreDevelopBuildGate(gateRunner));

        var outcome = await runner.RunAsync(
            "Fixture", "50", jobFolder, repo, "develop", CancellationToken.None);

        Assert.Equal(MergeIntoIntegrationOutcome.AlreadyMerged, outcome.Outcome);
        Assert.Equal(integrationTip, outcome.MergedSha);
        Assert.Equal(0, gateRunner.Invocations);
        var verification = IntegrationVerificationStore.Read(jobFolder);
        Assert.Equal(IntegrationVerificationStates.Verified, verification?.State);
        Assert.Equal(IntegrationVerificationEvidence.GateReceipt, verification?.Evidence);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task RunAsync_DevelopTarget_AlreadyMergedWithApplicableButUnwiredGate_FailsClosed()
    {
        var repo = SeedRepo("run-already-merged-unwired-gate");
        RunGit(repo, "checkout -q -b develop");
        var published = RunGit(repo, "rev-parse develop").Out.Trim();
        RunGit(repo, "checkout -q -b task/48");
        File.WriteAllText(Path.Combine(repo, "task.txt"), "task work");
        Commit(repo, "feat: task work");
        RunGit(repo, "checkout -q develop");
        RunGit(repo, "merge -q --no-ff -m \"chore: merge before crash\" task/48");
        var tip = RunGit(repo, "rev-parse refs/heads/develop").Out.Trim();
        // AGT-3103: only the unpublished lane carries the delivery, so a push
        // follows and the AGT-3002 rule of exact evidence or one gate applies.
        KeepOnUnpublishedLane(repo, "develop", published);

        var (git, log, settings) = BuildWithSettings(repo);
        settings.SetBuildProfile("Fixture", new BuildProfile { BuildCmds = ["cd ."] });
        var queue = new IntegrationPushQueue();
        var jobFolder = BeginRun(log, repo, jobId: "48");
        var runner = new MergeIntoDevelopRunner(
            git,
            log,
            NullLogger<MergeIntoDevelopRunner>.Instance,
            pushQueue: queue,
            projectSettings: settings,
            preDevelopBuildGate: null);

        var outcome = await runner.RunAsync(
            "Fixture", "48", jobFolder, repo, "develop", CancellationToken.None);

        Assert.Equal(MergeIntoIntegrationOutcome.GateFailed, outcome.Outcome);
        Assert.Equal(tip, Lane(repo, "develop"));
        Assert.False(queue.Reader.TryRead(out _));

        var step = ReadMergeStep(log, jobFolder);
        Assert.NotNull(step);
        Assert.Equal(PipelineStepStatus.Failed, step!.Status);
        Assert.Equal("gate-failed", step.Verdict);
        Assert.Contains("not available", step.Reason, StringComparison.OrdinalIgnoreCase);
    }
}
