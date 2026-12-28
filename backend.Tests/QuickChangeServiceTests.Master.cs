using System.Text.Json;
using AgentStudio.Deploy;
using AgentStudio.Gates;
using AgentStudio.Projects;
using AgentStudio.Tasks;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-5571: a checked quick change goes live in the Production of an
/// application with static files, and back. The Owner chose "Beta and Master".
/// </summary>
public sealed partial class QuickChangeServiceTests
{
    private const string MasterHost = "production-host";
    private static readonly DeployActor Owner = new("owner", true, "Owner");
    private Release InMaster => Deploy.Status(Project)!.Single(item => item.Environment.Kind == EnvironmentKinds.Production).CurrentRelease!;

    [Theory]
    [InlineData("K1")]
    [InlineData("K2")]
    public async Task A_green_quick_change_goes_live_in_Production_with_the_files_of_its_gate_run(string deployClass)
    {
        var before = StaticMaster();
        // K2 asks for a Stage run, a backup and the Owner; none of them exists for this change.
        Settings(deployClass);
        var green = await GreenAsync("QC-1", target: QuickMarkTargets.Master);
        Assert.Equal(before.CommitSha, green.BaseCommit);

        Live.Advance();
        // A second round, as after a restart before the host answered, queues nothing twice.
        _factory!.Dispose();
        _factory = null;
        Start();
        Live.Advance();

        var release = Assert.Single(Store.ReadReleases(Project), item => item.Kind == "quick");
        var job = Assert.Single(QuickJobs);
        var artifact = "release-package@sha256:" + green.Check!.SiteSha256;
        Assert.Equal([artifact], release.ArtifactDigests);
        Assert.Equal((artifact, "production"), (job.Artifact, job.EnvironmentId));
        Assert.Equal((green.QuickCommit, "QC-1", QuickMarkTargets.Master, before.Id),
            (release.CommitSha, release.Quick!.CardKey, release.Quick.Target, release.Quick.PreviousReleaseId));
        var audit = Assert.Single(Deploy.Audit(Project)!, entry => entry.ReleaseId == release.Id && entry.Action == "release-created");
        Assert.Contains("card QC-1", audit.Detail);
        Assert.Contains("Commit: " + green.QuickCommit, audit.Detail);
        Assert.Contains("Marked by: owner", audit.Detail);
        Assert.Contains("Check: short check " + green.Check.RunId, audit.Detail);

        OnHost(host: MasterHost);
        Live.Advance();

        var live = Quick("QC-1");
        Assert.Equal((QuickChangeStates.Live, null, "https://production.example"), (live.State, live.Reason, live.Live?.Address));
        Assert.Equal(release.Id, InMaster.Id);
        Assert.DoesNotContain(Store.ReadDeployments(Project), run => run.ReleaseId == release.Id && run.EnvironmentId != "production");

        // Only its card brings it there, it never goes to Beta, and a person may repeat the live deploy.
        Assert.Equal(QuickReleasePolicy.OnlyThroughCard, Deploy.RequestDeployment(Project, release.Id, new("production", true), Owner).Error);
        Assert.Equal(QuickReleasePolicy.OnlyMaster, Deploy.RequestDeployment(Project, release.Id, new("stage", true), Owner).Error);
        Settings(deployClass, quickChanges: QuickChangeModes.Beta);
        Assert.Equal(QuickReleasePolicy.NotToMaster, Deploy.Redeploy(Project, "production", true, Owner).Error);
        Settings(deployClass);
        Assert.Equal(DeployOutcomeKind.Ok, Deploy.Redeploy(Project, "production", true, Owner).Kind);
    }

    [Fact]
    public async Task Production_takes_only_the_checked_commit_with_its_files_and_only_with_the_setting()
    {
        StaticMaster();
        var green = await GreenAsync("QC-1", target: QuickMarkTargets.Master);
        var site = _factory!.Services.GetRequiredService<QuickCheckOutputStore>().Open(green.Check!.RunId!, QuickCheckRuns.SiteFile)!;
        var other = Path.Combine(_root, "other.tar.gz");
        File.WriteAllText(other, "other files");
        string? Refused(string commit, string files)
        {
            var outcome = Deploy.CreateQuickRelease(Project, "QC-1", commit, files, () => green.BaseCommit);
            Assert.Equal(DeployOutcomeKind.Conflict, outcome.Kind);
            return outcome.Error;
        }

        Assert.Equal(QuickReleasePolicy.NotChecked, Refused(green.QuickCommit!, other));
        Assert.Equal(QuickReleasePolicy.NotChecked, Refused(green.DeliveryCommit!, site));
        foreach (var state in new[] { QuickChangeStates.Prepared, QuickChangeStates.Checking, QuickChangeStates.CheckRed })
        {
            Store.SaveQuickChange(green with { State = state });
            Assert.Equal(QuickReleasePolicy.NotChecked, Refused(green.QuickCommit!, site));
        }
        Store.SaveQuickChange(green);
        Settings("K1", quickChanges: QuickChangeModes.Beta);
        Assert.Equal(QuickReleasePolicy.NotToMaster, Refused(green.QuickCommit!, site));

        Live.Advance();
        AssertNotSwitched(QuickReleasePolicy.NotToMaster);
    }

    [Theory]
    [InlineData("class", "This application needs an approval for every release.")]
    [InlineData("hold", "The Owner placed automatic deployment on hold.")]
    [InlineData("off", "Quick changes are off for this application.")]
    [InlineData("none", "This application has no Master. Declare one in the deploy settings.")]
    [InlineData("container", "Quick changes work only for applications with static files.")]
    [InlineData("changed", "The Master changed during the check. Start the quick change again.")]
    public async Task An_obstacle_in_Master_stops_the_change_and_queues_no_deploy(string obstacle, string reason)
    {
        StaticMaster();
        await GreenAsync("QC-1", target: QuickMarkTargets.Master);
        switch (obstacle)
        {
            case "class": Settings("K3"); break;
            case "hold": Settings("K1", hold: true); break;
            case "off": Settings("K1", quickChanges: QuickChangeModes.Off); break;
            case "none": File.Delete(Path.Combine(_repo, "docs/deployments/environments/production.json")); break;
            case "container": Declare("production", "production", "container", "8081"); break;
            case "changed": ToProduction("another version"); break;
        }

        Live.Advance();

        AssertNotSwitched(reason);
    }

    [Fact]
    public async Task A_running_deploy_in_Master_holds_the_change_until_it_ended()
    {
        StaticMaster();
        await GreenAsync("QC-1", target: QuickMarkTargets.Master);
        Release("another version");
        Deploy.SyncAfterHostCall(Project);
        Assert.Contains(Environments.Read(Project)!.Jobs, job => job is { EnvironmentId: "production", Status: "queued" });

        Live.Advance();
        Assert.Equal((QuickChangeStates.CheckGreen, null), (Quick("QC-1").State, Quick("QC-1").Reason));
        Assert.Empty(QuickJobs);

        OnHost(host: MasterHost);
        Live.Advance();
        AssertNotSwitched("The Master changed during the check. Start the quick change again.");
    }

    [Fact]
    public async Task A_failed_health_check_brings_the_Master_back()
    {
        var before = StaticMaster();
        await GreenAsync("QC-1", target: QuickMarkTargets.Master);
        Live.Advance();

        OnHost(healthy: false, host: MasterHost);
        OnHost(host: MasterHost);
        Live.Advance();

        Assert.Equal(before.Id, InMaster.Id);
        Assert.Equal((QuickChangeStates.Refused, "The Master did not start with this change. Studio puts the version before back."),
            (Quick("QC-1").State, Quick("QC-1").Reason));
    }

    [Theory]
    [InlineData("gate", QuickChangeWatchPolicy.GateRed)]
    [InlineData("refused", "The integration was refused: Build gate failed.")]
    [InlineData("cause", QuickChangeWatchPolicy.NamedAsCause)]
    public async Task Each_red_result_takes_the_change_out_of_Master_without_asking(string cause, string reason)
    {
        var before = StaticMaster();
        await LiveInMasterAsync("QC-1");
        // Neither an approval of the class nor a hold keeps a red change live.
        Settings("K2", hold: true, quickChanges: QuickChangeModes.Off);
        switch (cause)
        {
            case "gate": Gate("QC-1", BuildTestGateFailureKind.Code); break;
            case "refused": Refuse("QC-1", "gate-failed", TaskStates.HumanReview); break;
            case "cause": Blame("QC-1"); break;
        }
        Live.Advance();

        var rollback = Assert.Single(QuickJobs, job => job.IsRollback);
        Assert.Equal((before.Id, before.ArtifactDigests[0], "production"), (rollback.ReleaseId, rollback.Artifact, rollback.EnvironmentId));
        Assert.Equal(QuickChangeStates.Live, Quick("QC-1").State);
        OnHost(host: MasterHost);
        Live.Advance();

        Assert.Equal((QuickChangeStates.TakenBack, reason), (Quick("QC-1").State, Quick("QC-1").Reason));
        Assert.Equal(before.Id, InMaster.Id);
    }

    [Fact]
    public async Task The_record_says_in_Beta_only_after_a_healthy_Staging_release_that_contains_the_card()
    {
        StaticMaster();
        await LiveInMasterAsync("QC-1");
        Settings("K2");
        // A healthy Staging release without the card, then one with it that is not healthy yet.
        Normal("without the card");
        Live.Advance();
        Assert.Null(Quick("QC-1").InBeta);
        TestRun("after", Integrate("QC-1"), "green");
        var next = Release("with the card");
        Live.Advance();
        Assert.Equal((QuickChangeStates.Tested, null), (Quick("QC-1").State, Quick("QC-1").InBeta));

        OnHost();
        var finished = Store.ReadDeployments(Project).Single(run => run.ReleaseId == next.Id && run.EnvironmentId == "stage").FinishedAtUtc;
        Live.Advance();

        Assert.Equal(new QuickChangeInBeta(next.Id, finished!.Value), Quick("QC-1").InBeta);
        Assert.Equal(QuickChangeStates.Tested, Quick("QC-1").State);
    }

    [Fact]
    public async Task A_failed_Staging_release_with_the_card_is_not_in_Beta()
    {
        StaticMaster();
        await LiveInMasterAsync("QC-1");
        Settings("K2");
        Normal("without the card");
        Integrate("QC-1");
        Release("with the card");
        OnHost(healthy: false);
        Live.Advance();

        Assert.Null(Quick("QC-1").InBeta);
    }

    [Fact]
    public void A_quick_release_stored_before_this_change_belongs_to_Beta()
    {
        // clock-independent: the test only reads the stored fields and never compares the time.
        var stored = JsonSerializer.Deserialize<QuickReleaseDetails>(
            """{"cardKey":"QC-1","baseCommit":"a","previousReleaseId":"b","orderAtUtc":"2026-12-27T10:00:00Z"}""", JsonSerializerOptions.Web)!;

        Assert.Equal(("QC-1", QuickMarkTargets.Beta), (stored.CardKey, stored.Target));
    }

    /// <summary>An application with static files whose Owner lets quick changes go to Master, with a live version there.</summary>
    private Release StaticMaster()
    {
        StaticBeta();
        Settings("K1");
        return ToProduction("live in Master");
    }

    private void Settings(string deployClass, bool hold = false, string quickChanges = QuickChangeModes.BetaAndMaster)
        => Assert.Equal(DeployOutcomeKind.Ok, Deploy.SaveDeploySettings(Project, new(deployClass, hold, quickChanges), Owner).Kind);

    private async Task LiveInMasterAsync(string key, string page = "ONE\ntwo\nthree\nfour\nfive\nsix\nseven\n")
    {
        await GreenAsync(key, page, QuickMarkTargets.Master);
        Live.Advance();
        OnHost(host: MasterHost);
        Live.Advance();
        Assert.Equal((QuickChangeStates.Live, null), (Quick(key).State, Quick(key).Reason));
    }
}
