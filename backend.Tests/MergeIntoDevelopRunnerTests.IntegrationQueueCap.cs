using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-5337 (finding 4 of AGT-5323): every integration check that holds the
/// project reservation waits at most the integration queue cap for a gate
/// slot. Before, the check of an already merged delivery and the gate of a
/// merge behind the release line fell back to the run-derived queue default
/// (up to about 106 and 156 minutes under the reservation).
/// </summary>
public sealed partial class MergeIntoDevelopRunnerTests
{
    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Contained_delivery_verification_gate_caps_its_queue_wait_under_the_reservation()
    {
        var repo = SeedRepo("contained-verification-queue-cap");
        RunGit(repo, "checkout -q -b develop");
        var published = RunGit(repo, "rev-parse develop").Out.Trim();
        RunGit(repo, "checkout -q -b task/5337a");
        File.WriteAllText(Path.Combine(repo, "task.txt"), "task work");
        Commit(repo, "feat: task work");
        RunGit(repo, "checkout -q develop");
        RunGit(repo, "merge -q --no-ff -m \"chore: merge before crash\" task/5337a");
        var tip = RunGit(repo, "rev-parse refs/heads/develop").Out.Trim();
        KeepOnUnpublishedLane(repo, "develop", published);

        var (git, log, settings) = BuildWithSettings(repo);
        settings.SetBuildProfile("Fixture", new BuildProfile { BuildCmds = ["cd ."] });
        var gateRunner = new CapturingBuildTestGateRunner(new BuildTestGateResult(
            BuildTestGateVerdict.Ok, 0, 20, "", "verification gate passed", true, false));
        var jobFolder = BeginRun(log, repo, jobId: "5337a");
        var runner = new MergeIntoDevelopRunner(git, log, NullLogger<MergeIntoDevelopRunner>.Instance,
            projectSettings: settings,
            preDevelopBuildGate: new PreDevelopBuildGate(gateRunner),
            batchReservations: new BatchIntegrationReservationService());

        var outcome = await runner.RunAsync("Fixture", "5337a", jobFolder, repo, "develop", CancellationToken.None);

        Assert.True(outcome.Outcome.IsAlreadyContained(), outcome.Error);
        Assert.Equal(1, gateRunner.Invocations);
        Assert.Equal(tip, gateRunner.Request!.ExpectedSha);
        Assert.Equal(BatchIntegrationReservationService.IntegrationGateQueueCap,
            gateRunner.Request.QueueWaitTimeout);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Release_line_merge_gate_caps_its_queue_wait_under_the_reservation()
    {
        var (repo, _) = SeedRepoWithOrigin("release-behind-main-queue-cap");
        const string deliveryRef = "agent-studio/results/run-5337b/result";
        var resultSha = PushRemoteDelivery(repo, deliveryRef, "behind.txt", "delivery work");
        File.WriteAllText(Path.Combine(repo, "other-card.txt"), "another card's work");
        Commit(repo, "feat: another card");
        RunGit(repo, "push -q origin main");

        var (git, log, settings) = BuildWithSettings(repo);
        var gateRunner = new CapturingBuildTestGateRunner(FullSuite(BuildTestGateVerdict.Ok));
        var runner = new MergeIntoDevelopRunner(git, log, NullLogger<MergeIntoDevelopRunner>.Instance,
            projectSettings: settings,
            preMainTestGate: new PreMainTestGate(gateRunner),
            batchReservations: new BatchIntegrationReservationService());
        var jobFolder = BeginRun(log, repo, jobId: "5337b");
        WriteRemoteSubject(jobFolder, repo, "AGT-5337B", "run-5337b", resultSha, deliveryRef);

        var outcome = await runner.RunAsync("Fixture", "5337b", jobFolder, repo, "main", CancellationToken.None);

        Assert.Equal(MergeIntoIntegrationOutcome.Merged, outcome.Outcome);
        Assert.Equal(1, gateRunner.Invocations);
        Assert.Equal("main", gateRunner.Request!.SubjectRef);
        Assert.Equal(BatchIntegrationReservationService.IntegrationGateQueueCap,
            gateRunner.Request.QueueWaitTimeout);
    }
}
