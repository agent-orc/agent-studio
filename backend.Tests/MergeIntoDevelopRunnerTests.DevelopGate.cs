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
    // ---- Pre-develop build gate: the merge RESULT must compile ---------------

    [Fact]
    public async Task RunAsync_DevelopTarget_RedBuildGate_RollsBackAndBlocksThePush()
    {
        var repo = SeedRepo("develop-gate-red");
        RunGit(repo, "checkout -q -b develop");
        RunGit(repo, "checkout -q -b task/60");
        File.WriteAllText(Path.Combine(repo, "task.txt"), "task work");
        Commit(repo, "feat: task work");
        RunGit(repo, "checkout -q develop");
        var developBefore = RunGit(repo, "rev-parse develop").Out.Trim();

        var (git, log, settings) = BuildWithSettings(repo);
        settings.SetBuildProfile("Fixture", new BuildProfile { BuildCmds = ["cd ."] });
        var gateRunner = new CapturingBuildTestGateRunner(new BuildTestGateResult(
            BuildTestGateVerdict.Fail, 1, 20, "CS0103: the merge does not compile",
            "backend build exit 1", true, false));
        var queue = new IntegrationPushQueue();
        var jobFolder = BeginRun(log, repo, jobId: "60");
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [MergeIntoDevelopRunner.GateInfrastructureTimeoutConfigKey] = "600",
        }).Build();
        var runner = new MergeIntoDevelopRunner(
            git, log, NullLogger<MergeIntoDevelopRunner>.Instance,
            pushQueue: queue,
            projectSettings: settings,
            preDevelopBuildGate: new PreDevelopBuildGate(gateRunner),
            preDevelopTimeout: TimeSpan.FromSeconds(30),
            configuration: configuration);

        var outcome = await runner.RunAsync(
            "Fixture", "60", jobFolder, repo, "develop", CancellationToken.None);

        // The gate saw the exact merge commit, not the delivery and not a branch name.
        Assert.Equal(1, gateRunner.Invocations);
        Assert.Equal(TestExecutionLevels.BuildOnly, gateRunner.Request!.RequiredTestLevel);
        Assert.True(gateRunner.Request.RequireExactSubject);
        Assert.NotEqual(developBefore, gateRunner.Request.ExpectedSha);
        Assert.Equal(TimeSpan.FromMinutes(10), gateRunner.Request.InfrastructureTimeout);

        // Red gate: develop is back on its exact pre-merge tip, nothing pushed.
        Assert.Equal(MergeIntoIntegrationOutcome.GateFailed, outcome.Outcome);
        Assert.Equal(developBefore, RunGit(repo, "rev-parse develop").Out.Trim());
        Assert.Equal(string.Empty, RunGit(repo, "status --porcelain").Out.Trim());
        Assert.False(queue.Reader.TryRead(out _), "a gate-blocked merge must never enqueue a push");

        var step = ReadMergeStep(log, jobFolder);
        Assert.NotNull(step);
        Assert.Equal(PipelineStepStatus.Failed, step!.Status);
        Assert.Equal("gate-failed", step.Verdict);
        Assert.Contains("backend build exit 1", step.Reason);
        Assert.Contains("rolled back", step.Reason);
    }

    [Fact]
    public async Task RunAsync_DevelopTarget_GateEnvironmentFailure_RollsBackButIsNeverAGateFailed()
    {
        // A timed-out source bundle transfer rolls back the unverified merge the same
        // as any other failed gate, but it must never be classified GateFailed -
        // that outcome is what makes the card ConflictSkipped and spends a
        // rebase-recovery steer round, neither of which fixes a gate
        // environment problem.
        var repo = SeedRepo("develop-gate-environment");
        RunGit(repo, "checkout -q -b develop");
        RunGit(repo, "checkout -q -b task/62");
        File.WriteAllText(Path.Combine(repo, "task.txt"), "task work");
        Commit(repo, "feat: task work");
        RunGit(repo, "checkout -q develop");
        var developBefore = RunGit(repo, "rev-parse develop").Out.Trim();

        var (git, log, settings) = BuildWithSettings(repo);
        settings.SetBuildProfile("Fixture", new BuildProfile { BuildCmds = ["cd ."] });
        var output = "source.bundle transfer failed after 180.0s (198000000 bytes, budget 180s): scp exceeded its remote gate transport budget.";
        var gateRunner = new RemoteBuildTestGateRunner(
            new TimedOutGateTransport(output), NullLogger<RemoteBuildTestGateRunner>.Instance);
        var queue = new IntegrationPushQueue();
        var jobFolder = BeginRun(log, repo, jobId: "62");
        var runner = new MergeIntoDevelopRunner(
            git, log, NullLogger<MergeIntoDevelopRunner>.Instance,
            pushQueue: queue,
            projectSettings: settings,
            preDevelopBuildGate: new PreDevelopBuildGate(gateRunner),
            preDevelopTimeout: TimeSpan.FromSeconds(30));

        var outcome = await runner.RunAsync(
            "Fixture", "62", jobFolder, repo, "develop", CancellationToken.None);

        Assert.Equal(MergeIntoIntegrationOutcome.GateEnvironmentFailure, outcome.Outcome);
        Assert.NotEqual(MergeIntoIntegrationOutcome.GateFailed, outcome.Outcome);
        Assert.Equal(developBefore, RunGit(repo, "rev-parse develop").Out.Trim());
        Assert.Equal(string.Empty, RunGit(repo, "status --porcelain").Out.Trim());
        Assert.False(queue.Reader.TryRead(out _), "a gate-blocked merge must never enqueue a push");

        var step = ReadMergeStep(log, jobFolder);
        Assert.NotNull(step);
        Assert.Equal(PipelineStepStatus.Failed, step!.Status);
        Assert.Equal("gate-environment-failure", step.Verdict);
        Assert.Equal(AcceptedIntegrationFailureCodes.GateEnvironmentFailure, step.FailureCode);
        Assert.Contains("GateEnvironment:", step.Reason);
        Assert.Contains("198000000 bytes", step.Reason);
    }

    [Theory]
    [Trait("Category", "MachineBound")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Environment_retry_reuses_candidate_only_when_integration_inputs_are_unchanged(bool branchMoves)
    {
        var repo = SeedRepo("budget-candidate");
        RunGit(repo, "checkout -q -b develop");
        RunGit(repo, "checkout -q -b task/62");
        File.WriteAllText(Path.Combine(repo, "task.txt"), "task work");
        Commit(repo, "feat: task work");
        RunGit(repo, "checkout -q develop");
        var (git, log, settings) = BuildWithSettings(repo);
        settings.SetBuildProfile("Fixture", new BuildProfile { BuildCmds = ["cd ."] });
        var failed = new CapturingBuildTestGateRunner(new BuildTestGateResult(
            BuildTestGateVerdict.Fail, null, 1800164, "", "gate-run budget exceeded", false, false)
        {
            FailureKind = BuildTestGateFailureKind.Environment,
            ViolatedBudget = new("gate-run", 1800000, 1800164, "verification"),
        });
        var queue = new IntegrationPushQueue();
        var jobFolder = BeginRun(log, repo, jobId: "62");
        var firstRunner = new MergeIntoDevelopRunner(git, log, NullLogger<MergeIntoDevelopRunner>.Instance,
            pushQueue: queue, projectSettings: settings, preDevelopBuildGate: new PreDevelopBuildGate(failed));
        Assert.Equal(MergeIntoIntegrationOutcome.GateEnvironmentFailure,
            (await firstRunner.RunAsync("Fixture", "62", jobFolder, repo, "develop", CancellationToken.None)).Outcome);
        var originalCandidate = failed.Request!.ExpectedSha;
        Assert.False(queue.Reader.TryRead(out _));
        if (branchMoves)
        {
            File.WriteAllText(Path.Combine(repo, "other.txt"), "another integration");
            Commit(repo, "feat: another delivery");
        }
        var passed = new CapturingBuildTestGateRunner(new BuildTestGateResult(
            BuildTestGateVerdict.Ok, 0, 10, "", "green", false, false));
        var retryRunner = new MergeIntoDevelopRunner(git, log, NullLogger<MergeIntoDevelopRunner>.Instance,
            pushQueue: queue, projectSettings: settings, preDevelopBuildGate: new PreDevelopBuildGate(passed));
        var retry = await retryRunner.RunAsync("Fixture", "62", jobFolder, repo, "develop", CancellationToken.None);
        Assert.True(retry.Outcome.IsSuccessfulIntegration(), retry.Error);
        Assert.Equal(1, passed.Invocations);
        Assert.Equal(!branchMoves, originalCandidate == passed.Request!.ExpectedSha);
        Assert.Equal(passed.Request.ExpectedSha, retry.MergedSha);
        Assert.True(queue.Reader.TryRead(out _));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunAsync_DevelopTarget_GreenBuildGate_KeepsTheMergeAndEnqueuesThePush(bool restart)
    {
        var (repo, remote) = SeedRepoWithOrigin("develop-gate-green");
        RunGit(repo, "checkout -q -b develop");
        RunGit(repo, "push -q -u origin develop");
        RunGit(repo, "checkout -q -b task/61");
        File.WriteAllText(Path.Combine(repo, "task.txt"), "task work");
        Commit(repo, "feat: task work");
        RunGit(repo, "checkout -q develop");
        var developBefore = RunGit(repo, "rev-parse develop").Out.Trim();

        var (git, log, settings) = BuildWithSettings(repo);
        settings.SetBuildProfile("Fixture", new BuildProfile { BuildCmds = ["cd ."] });
        var gateRunner = new CapturingBuildTestGateRunner(new BuildTestGateResult(
            BuildTestGateVerdict.Ok, 0, 20, "", "verify gate passed (build-profile)", true, false));
        var queue = new IntegrationPushQueue();
        var jobFolder = BeginRun(log, repo, jobId: "61");
        var runner = new MergeIntoDevelopRunner(
            git, log, NullLogger<MergeIntoDevelopRunner>.Instance,
            pushQueue: queue,
            projectSettings: settings,
            preDevelopBuildGate: new PreDevelopBuildGate(gateRunner),
            preDevelopTimeout: TimeSpan.FromSeconds(30));

        MergeIntoIntegrationResult outcome;
        using (IntegrationLaneEvents.BeginDelivery(3070))
            outcome = await runner.RunAsync(
                "Fixture", "61", jobFolder, repo, "develop", CancellationToken.None);
        Assert.Null(IntegrationLaneEvents.CurrentSequence);

        Assert.Equal(MergeIntoIntegrationOutcome.Merged, outcome.Outcome);
        var laneAfter = RunGit(repo, $"rev-parse {GitService.IntegrationLaneRef("develop")}").Out.Trim();
        Assert.NotEqual(developBefore, laneAfter);
        Assert.Equal(laneAfter, outcome.MergedSha);
        Assert.Equal(laneAfter, gateRunner.Request!.ExpectedSha);
        Assert.Equal(0, RunGit(repo, $"rev-parse --verify {laneAfter}^2").Code); // merge commit stands
        Assert.True(queue.Reader.TryRead(out var queued), "a green gate merges and pushes as before");
        Assert.Equal("develop", queued!.IntegrationBranch);
        // AGT-2996: the push worker has not run yet, so develop has not moved.
        Assert.Equal(developBefore, RunGit(repo, "rev-parse develop").Out.Trim());
        Assert.Equal(3070, queued.DeliverySequence);
        if (restart)
            await runner.PushIntegrationBranchAsync("Fixture", "61", jobFolder, repo,
                "develop", approvedSha: queued.ApprovedSha);
        else
            await new IntegrationPushWorker(queue, runner, NullLogger<IntegrationPushWorker>.Instance)
                .ProcessAsync(queued, CancellationToken.None);
        Assert.Equal(laneAfter, RemoteSha(remote, "develop"));
        Assert.Equal(laneAfter, RunGit(repo, "rev-parse develop").Out.Trim());

        var events = IntegrationLaneEvents.Read(jobFolder);
        Assert.Contains(events, e => e.Kind == "publication-lock-acquired" && e.Sequence == 3070);
        var published = Assert.Single(events.Where(e => e.Kind == "published"));
        Assert.Equal(3070, published.Sequence);
        Assert.Equal(laneAfter, published.Receipt);

        var step = ReadMergeStep(log, jobFolder);
        Assert.NotNull(step);
        Assert.Equal(PipelineStepStatus.Passed, step!.Status);
        Assert.Equal("merged", step.Verdict);
        Assert.Contains("build gate passed", step.Reason);
    }

    [Fact]
    public async Task RunAsync_DevelopTarget_FrontendDiffRunsWorkPackageAgainstExactChangedFiles()
    {
        var repo = SeedRepo("develop-gate-frontend-work-package");
        RunGit(repo, "checkout -q -b develop");
        RunGit(repo, "checkout -q -b task/61-front");
        var component = Path.Combine(
            repo, "frontend", "src", "app", "features", "project-detail", "components",
            "project-git-panel", "project-git-panel.component.ts");
        Directory.CreateDirectory(Path.GetDirectoryName(component)!);
        File.WriteAllText(component, "export const changed = true;");
        Commit(repo, "feat: change frontend component");
        RunGit(repo, "checkout -q develop");

        var (git, log, settings) = BuildWithSettings(repo);
        var gateRunner = new CapturingBuildTestGateRunner(new BuildTestGateResult(
            BuildTestGateVerdict.Ok, 0, 20, "", "verify gate passed (build-profile)", true, true));
        var jobFolder = BeginRun(log, repo, jobId: "61-front");
        var runner = new MergeIntoDevelopRunner(
            git, log, NullLogger<MergeIntoDevelopRunner>.Instance,
            projectSettings: settings,
            preDevelopBuildGate: new PreDevelopBuildGate(gateRunner),
            preDevelopTimeout: TimeSpan.FromSeconds(30));

        var outcome = await runner.RunAsync(
            "Fixture", "61-front", jobFolder, repo, "develop", CancellationToken.None);

        Assert.Equal(MergeIntoIntegrationOutcome.Merged, outcome.Outcome);
        Assert.Equal(TestExecutionLevels.WorkPackage, gateRunner.Request!.RequiredTestLevel);
        Assert.Equal(
            ["frontend/src/app/features/project-detail/components/project-git-panel/project-git-panel.component.ts"],
            gateRunner.ChangedFiles);
    }

    [Fact]
    public async Task RunAsync_DevelopTarget_BuildGateRunsBuildCommandsWithoutTheSuite()
    {
        // Build-only stage against the REAL gate runner: the declared build
        // command runs on the merge result, the declared test command does not.
        var repo = SeedRepo("develop-gate-build-only");
        RunGit(repo, "checkout -q -b develop");
        RunGit(repo, "checkout -q -b task/62");
        File.WriteAllText(Path.Combine(repo, "task.txt"), "task work");
        Commit(repo, "feat: task work");
        RunGit(repo, "checkout -q develop");

        var (git, log, settings) = BuildWithSettings(repo);
        settings.SetBuildProfile("Fixture", new BuildProfile
        {
            BuildCmds = [TagMarker("gate-build-ran")],
            TestCmds = [TagMarker("gate-test-ran")],
        });
        var jobFolder = BeginRun(log, repo, jobId: "62");
        var runner = new MergeIntoDevelopRunner(
            git, log, NullLogger<MergeIntoDevelopRunner>.Instance,
            projectSettings: settings,
            preDevelopBuildGate: new PreDevelopBuildGate(
                HermeticGateRunner()),
            preDevelopTimeout: TimeSpan.FromSeconds(60));

        var outcome = await runner.RunAsync(
            "Fixture", "62", jobFolder, repo, "develop", CancellationToken.None);

        Assert.True(
            outcome.Outcome == MergeIntoIntegrationOutcome.Merged,
            outcome.Error ?? outcome.Outcome.ToString());
        Assert.True(HasTag(repo, "gate-build-ran"), "the declared build command must run on the merge result");
        Assert.False(HasTag(repo, "gate-test-ran"), "the build-only stage must not run the test suite again");

        var evidencePath = Assert.Single(
            Directory.GetFiles(Path.Combine(jobFolder, "post-steps"), "pre-develop-build-gate-*.log"));
        var evidence = File.ReadAllText(evidencePath);
        Assert.Contains($"expectedSha={outcome.MergedSha}", evidence);
        Assert.Contains($"testedSha={outcome.MergedSha}", evidence);
        Assert.Contains("\"Level\": \"build-only\"", evidence);
    }

    [Fact]
    public async Task RunAsync_DevelopTarget_WithoutBuildProfile_MergesUngated()
    {
        var repo = SeedRepo("develop-gate-absent");
        RunGit(repo, "checkout -q -b develop");
        RunGit(repo, "checkout -q -b task/63");
        File.WriteAllText(Path.Combine(repo, "task.txt"), "task work");
        Commit(repo, "feat: task work");
        RunGit(repo, "checkout -q develop");

        var (git, log, settings) = BuildWithSettings(repo);
        var gateRunner = new CapturingBuildTestGateRunner(new BuildTestGateResult(
            BuildTestGateVerdict.Fail, 1, 20, "", "must never be consulted", true, false));
        var queue = new IntegrationPushQueue();
        var jobFolder = BeginRun(log, repo, jobId: "63");
        var runner = new MergeIntoDevelopRunner(
            git, log, NullLogger<MergeIntoDevelopRunner>.Instance,
            pushQueue: queue,
            projectSettings: settings,
            preDevelopBuildGate: new PreDevelopBuildGate(gateRunner));

        var outcome = await runner.RunAsync(
            "Fixture", "63", jobFolder, repo, "develop", CancellationToken.None);

        // Convention instead of a settings switch: no build profile, no gate.
        Assert.Equal(0, gateRunner.Invocations);
        Assert.Equal(MergeIntoIntegrationOutcome.Merged, outcome.Outcome);
        Assert.Equal(0, RunGit(repo, $"rev-parse --verify {outcome.MergedSha}^2").Code);
        Assert.True(queue.Reader.TryRead(out _));

        var step = ReadMergeStep(log, jobFolder);
        Assert.NotNull(step);
        Assert.Equal(PipelineStepStatus.Passed, step!.Status);
        Assert.Equal("merged", step.Verdict);
        Assert.DoesNotContain("build gate", step.Reason ?? string.Empty);
    }

    // ---- AGT-2843: pre-develop/pre-main gate budget resolution ---------------

    /// <summary>
    /// No explicit <c>preDevelopTimeout</c>, no configured override, no project
    /// override: the runner must use <see cref="GateRunBudgetPolicy"/>'s own
    /// default (60 minutes), never the removed hard-coded 30-minute fallback.
    /// </summary>
    [Fact]
    public async Task RunAsync_DevelopTarget_NoExplicitTimeout_UsesGateRunBudgetPolicyDefault()
    {
        var repo = SeedRepo("develop-gate-budget-default");
        RunGit(repo, "checkout -q -b develop");
        RunGit(repo, "checkout -q -b task/70");
        File.WriteAllText(Path.Combine(repo, "task.txt"), "task work");
        Commit(repo, "feat: task work");
        RunGit(repo, "checkout -q develop");

        var (git, log, settings) = BuildWithSettings(repo);
        settings.SetBuildProfile("Fixture", new BuildProfile { BuildCmds = ["cd ."] });
        var gateRunner = new CapturingBuildTestGateRunner(new BuildTestGateResult(
            BuildTestGateVerdict.Ok, 0, 20, "", "verify gate passed", true, false));
        var jobFolder = BeginRun(log, repo, jobId: "70");
        var runner = new MergeIntoDevelopRunner(
            git, log, NullLogger<MergeIntoDevelopRunner>.Instance,
            projectSettings: settings,
            preDevelopBuildGate: new PreDevelopBuildGate(gateRunner));

        await runner.RunAsync("Fixture", "70", jobFolder, repo, "develop", CancellationToken.None);

        Assert.Equal(1, gateRunner.Invocations);
        Assert.Equal(TimeSpan.FromSeconds(GateRunBudgetDefaults.DefaultSeconds), gateRunner.Timeout);
    }

    /// <summary>
    /// <see cref="ProjectSettings.BuildTestGateTimeoutSeconds"/> wins outright
    /// over <see cref="GateRunBudgetPolicy"/>'s default when nothing more
    /// specific (an explicit constructor timeout or a configured key) applies.
    /// </summary>
    [Fact]
    public async Task RunAsync_DevelopTarget_NoExplicitTimeout_ProjectOverrideWinsOverPolicyDefault()
    {
        var repo = SeedRepo("develop-gate-budget-project-override");
        RunGit(repo, "checkout -q -b develop");
        RunGit(repo, "checkout -q -b task/71");
        File.WriteAllText(Path.Combine(repo, "task.txt"), "task work");
        Commit(repo, "feat: task work");
        RunGit(repo, "checkout -q develop");

        var (git, log, settings) = BuildWithSettings(repo);
        settings.SetBuildProfile("Fixture", new BuildProfile { BuildCmds = ["cd ."] });
        settings.SetBuildTestGateTimeoutSeconds("Fixture", 517);
        var gateRunner = new CapturingBuildTestGateRunner(new BuildTestGateResult(
            BuildTestGateVerdict.Ok, 0, 20, "", "verify gate passed", true, false));
        var jobFolder = BeginRun(log, repo, jobId: "71");
        var runner = new MergeIntoDevelopRunner(
            git, log, NullLogger<MergeIntoDevelopRunner>.Instance,
            projectSettings: settings,
            preDevelopBuildGate: new PreDevelopBuildGate(gateRunner));

        await runner.RunAsync("Fixture", "71", jobFolder, repo, "develop", CancellationToken.None);

        Assert.Equal(1, gateRunner.Invocations);
        Assert.Equal(TimeSpan.FromSeconds(517), gateRunner.Timeout);
    }

    /// <summary>
    /// The operator host's configured <c>PostSteps:build-test-gate:TimeoutSeconds</c>
    /// (AGT-2843 symptom: this key had no effect before this fix) wins over a
    /// per-project override, mirroring how <c>ReviewDecisionOrchestrator</c>
    /// resolves the post-step gate budget.
    /// </summary>
    [Fact]
    public async Task RunAsync_DevelopTarget_NoExplicitTimeout_ConfiguredKeyWinsOverProjectOverride()
    {
        var repo = SeedRepo("develop-gate-budget-configured");
        RunGit(repo, "checkout -q -b develop");
        RunGit(repo, "checkout -q -b task/72");
        File.WriteAllText(Path.Combine(repo, "task.txt"), "task work");
        Commit(repo, "feat: task work");
        RunGit(repo, "checkout -q develop");

        var (git, log, settings) = BuildWithSettings(repo);
        settings.SetBuildProfile("Fixture", new BuildProfile { BuildCmds = ["cd ."] });
        settings.SetBuildTestGateTimeoutSeconds("Fixture", 517);
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [MergeIntoDevelopRunner.GateTimeoutConfigKey] = "900",
            })
            .Build();
        var gateRunner = new CapturingBuildTestGateRunner(new BuildTestGateResult(
            BuildTestGateVerdict.Ok, 0, 20, "", "verify gate passed", true, false));
        var jobFolder = BeginRun(log, repo, jobId: "72");
        var runner = new MergeIntoDevelopRunner(
            git, log, NullLogger<MergeIntoDevelopRunner>.Instance,
            projectSettings: settings,
            preDevelopBuildGate: new PreDevelopBuildGate(gateRunner),
            configuration: configuration);

        await runner.RunAsync("Fixture", "72", jobFolder, repo, "develop", CancellationToken.None);

        Assert.Equal(1, gateRunner.Invocations);
        Assert.Equal(TimeSpan.FromSeconds(900), gateRunner.Timeout);
    }

    [Fact]
    public async Task Code_integration_gate_caps_its_project_batch_reservation()
    {
        var repo = SeedRepo("develop-gate-reservation-cap");
        RunGit(repo, "checkout -q -b develop");
        RunGit(repo, "checkout -q -b task/72cap");
        File.WriteAllText(Path.Combine(repo, "task.txt"), "task work");
        Commit(repo, "feat: task work");
        RunGit(repo, "checkout -q develop");

        var (git, log, settings) = BuildWithSettings(repo);
        settings.SetBuildProfile("Fixture", new BuildProfile { BuildCmds = ["cd ."] });
        settings.SetBuildTestGateTimeoutSeconds("Fixture", 3600);
        var gateRunner = new CapturingBuildTestGateRunner(new BuildTestGateResult(
            BuildTestGateVerdict.Ok, 0, 20, "", "verify gate passed", true, false));
        var reservations = new BatchIntegrationReservationService();
        var jobFolder = BeginRun(log, repo, jobId: "72cap");
        var runner = new MergeIntoDevelopRunner(git, log,
            NullLogger<MergeIntoDevelopRunner>.Instance,
            projectSettings: settings,
            preDevelopBuildGate: new PreDevelopBuildGate(gateRunner),
            batchReservations: reservations);

        await runner.RunAsync("Fixture", "72cap", jobFolder, repo, "develop", CancellationToken.None);

        Assert.Equal(1, gateRunner.Invocations);
        Assert.Equal(BatchIntegrationReservationService.IntegrationGateRunCap, gateRunner.Timeout);
        Assert.Equal(BatchIntegrationReservationService.IntegrationGateQueueCap,
            gateRunner.Request!.QueueWaitTimeout);
        Assert.Contains("batch-reservation-cap", gateRunner.Request.TimeoutBudgetSource);
        using var nextBatch = reservations.TryAcquire("Fixture");
        Assert.NotNull(nextBatch);
    }

    /// <summary>
    /// End-to-end against the real <see cref="BuildTestGateRunner"/>: with no
    /// explicit timeout, a resolved budget from a tight project override, and a
    /// command that genuinely runs long, the merge rolls back classified
    /// <see cref="BuildTestGateFailureKind.Environment"/> - never
    /// <see cref="BuildTestGateFailureKind.Code"/>, which would spend a
    /// rebase-recovery steer round chasing a budget problem the delivery cannot
    /// fix.
    /// </summary>
    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task RunAsync_DevelopTarget_ResolvedBudgetExceeded_RollsBackAsEnvironment()
    {
        var repo = SeedRepo("develop-gate-budget-exceeded");
        RunGit(repo, "checkout -q -b develop");
        RunGit(repo, "checkout -q -b task/73");
        File.WriteAllText(Path.Combine(repo, "task.txt"), "task work");
        Commit(repo, "feat: task work");
        RunGit(repo, "checkout -q develop");
        var developBefore = RunGit(repo, "rev-parse develop").Out.Trim();

        var (git, log, settings) = BuildWithSettings(repo);
        settings.SetBuildProfile(
            "Fixture", new BuildProfile { InstallCmd = "sleep 5", BuildCmds = ["exit 0"] });
        settings.SetBuildTestGateTimeoutSeconds("Fixture", 1);
        var jobFolder = BeginRun(log, repo, jobId: "73");
        var runner = new MergeIntoDevelopRunner(
            git, log, NullLogger<MergeIntoDevelopRunner>.Instance,
            projectSettings: settings,
            preDevelopBuildGate: new PreDevelopBuildGate(HermeticGateRunner()));

        var outcome = await runner.RunAsync(
            "Fixture", "73", jobFolder, repo, "develop", CancellationToken.None);

        // Rolled back, the same as any other red gate.
        Assert.Equal(MergeIntoIntegrationOutcome.GateEnvironmentFailure, outcome.Outcome);
        Assert.Equal(developBefore, RunGit(repo, "rev-parse develop").Out.Trim());

        var evidencePath = Assert.Single(
            Directory.GetFiles(Path.Combine(jobFolder, "post-steps"), "pre-develop-build-gate-*.log"));
        var evidence = File.ReadAllText(evidencePath);
        Assert.Contains("gate-run budget", evidence);
        Assert.Contains("budget=gate-run", evidence);
        Assert.Contains("GateEnvironment", outcome.Error);
        Assert.DoesNotContain("start a steer round", outcome.Error);
        Assert.Contains("resource-evidence.json", evidence);
        Assert.Contains("slowest-tests.json", evidence);
    }

    // ---- Strategy fast: a delivery of documents has no build gate -----------

    [Theory]
    [Trait("Category", "MachineBound")]
    [InlineData(TestingStrategies.Fast, false, false)]
    [InlineData(TestingStrategies.Fast, true, true)]
    [InlineData(TestingStrategies.Balanced, false, true)]
    public async Task RunAsync_DocumentsOnlyDelivery_SkipsTheGateOnlyInFastAndWithoutADeletion(
        string strategy, bool deletes, bool gated)
    {
        var (repo, folder, gate, runner) = SeedDocumentDelivery(strategy, deletes);

        var outcome = await runner.RunAsync("Fixture", "documents", folder, repo, "develop", CancellationToken.None);

        Assert.Equal(MergeIntoIntegrationOutcome.Merged, outcome.Outcome);
        Assert.Equal(gated ? 1 : 0, gate.Invocations);
        if (gated) Assert.Null(outcome.GateSkipReason);
        else Assert.Equal("no gate ran: the delivery changes only documents (2 files); the post-merge run checks the repository rules",
            outcome.GateSkipReason);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task RunAsync_DocumentsOnlyDelivery_UnknownDiffIsRefusedByTheGate()
    {
        var (repo, folder, gate, runner) = SeedDocumentDelivery(TestingStrategies.Fast, deletes: false);
        runner.ReadPublicationPaths = (_, _, _) => null;

        var outcome = await runner.RunAsync("Fixture", "documents", folder, repo, "develop", CancellationToken.None);

        // The gate cannot derive its scope, so it refuses the merge; it is never skipped.
        Assert.Equal(MergeIntoIntegrationOutcome.GateFailed, outcome.Outcome);
        Assert.Contains("changed-file set", outcome.Error);
        Assert.Null(outcome.GateSkipReason);
        Assert.Equal(0, gate.Invocations);
    }

    [Theory]
    [Trait("Category", "MachineBound")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunAsync_ContainedDocumentsOnlyDelivery_VerificationReachesTheSameResult(bool deletes)
    {
        var (repo, folder, gate, runner) = SeedDocumentDelivery(TestingStrategies.Fast, deletes);
        var published = RunGit(repo, "rev-parse develop").Out.Trim();
        RunGit(repo, "merge -q --no-ff -m \"Integrate documents\" task/documents");
        KeepOnUnpublishedLane(repo, "develop", published);

        var outcome = await runner.RunAsync("Fixture", "documents", folder, repo, "develop", CancellationToken.None);

        Assert.Equal(MergeIntoIntegrationOutcome.AlreadyMerged, outcome.Outcome);
        Assert.Equal(deletes ? 1 : 0, gate.Invocations);
        var receipt = IntegrationGateReceipts.ReadNewest(folder, [IntegrationGateJournal.PreDevelopBuildGateStep], _ => true);
        Assert.Equal(deletes ? BuildTestGateVerdict.Ok : BuildTestGateVerdict.NotApplicable, receipt!.Verdict);
        if (!deletes) Assert.Contains("only documents (2 files)", receipt.Reason);
    }

    private (string Repo, string JobFolder, CapturingBuildTestGateRunner Gate, MergeIntoDevelopRunner Runner)
        SeedDocumentDelivery(string strategy, bool deletes)
    {
        var repo = SeedRepo("documents");
        RunGit(repo, "checkout -q -b develop");
        Directory.CreateDirectory(Path.Combine(repo, "docs"));
        File.WriteAllText(Path.Combine(repo, "docs/a.md"), "before");
        Commit(repo, "docs: seed");
        RunGit(repo, "checkout -q -b task/documents");
        if (deletes) File.Delete(Path.Combine(repo, "docs/a.md"));
        else File.WriteAllText(Path.Combine(repo, "docs/a.md"), "after");
        if (!deletes) File.WriteAllText(Path.Combine(repo, "docs/b.json"), "{}");
        Commit(repo, "docs: change documents");
        RunGit(repo, "checkout -q develop");

        var (git, log, settings) = BuildWithSettings(repo);
        settings.SetBuildProfile("Fixture", new BuildProfile { BuildCmds = ["cd ."] });
        settings.SetTestingStrategy("Fixture", strategy);
        var folder = BeginRun(log, repo, jobId: "documents");
        var gate = new CapturingBuildTestGateRunner(new BuildTestGateResult(
            BuildTestGateVerdict.Ok, 0, 10, string.Empty, "build passed", true, false));
        return (repo, folder, gate, new MergeIntoDevelopRunner(git, log, NullLogger<MergeIntoDevelopRunner>.Instance,
            projectSettings: settings, preDevelopBuildGate: new PreDevelopBuildGate(gate), postMergeMode: new PostMergeModeService()));
    }
}
