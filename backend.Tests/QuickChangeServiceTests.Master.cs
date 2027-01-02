using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using AgentStudio.Deploy;
using AgentStudio.Gates;
using AgentStudio.Pipeline;
using AgentStudio.Projects;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// A checked quick change goes live in Master and back. AGT-5571: in the Production
/// of an application with static files, whose Owner chose "Beta and Master".
/// AGT-5570: in the Master of Studio itself, where the test is the program
/// studio-quick and keeps the link of the host.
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
        Assert.Equal((QuickChangeStates.CheckGreen, "Wait until the active deployment in Master has finished."),
            (Quick("QC-1").State, Quick("QC-1").Reason));
        Assert.Empty(QuickJobs);

        OnHost(host: MasterHost);
        Live.Advance();
        AssertNotSwitched("The Master changed during the check. Start the quick change again.");
    }

    [Fact]
    public async Task The_panel_shows_the_wait_on_each_retry_and_clears_it_when_the_change_goes_live()
    {
        StaticMaster();
        var green = await GreenAsync("QC-1", target: QuickMarkTargets.Master);
        Assert.Equal(DeployOutcomeKind.Ok, Deploy.Redeploy(Project, "production", true, Owner).Kind);
        using var client = Client();
        const string url = $"/api/projects/{Project}/deploy/quick-changes/QC-1";

        for (var round = 0; round < 2; round++)
        {
            Live.Advance();
            var waiting = await client.GetFromJsonAsync<JsonElement>(url);
            Assert.Equal(QuickChangeStates.CheckGreen, waiting.GetProperty("state").GetString());
            Assert.Equal("Wait until the active deployment in Master has finished.", waiting.GetProperty("reason").GetString());
            Assert.Equal(green.States, Quick("QC-1").States);
            Assert.Empty(QuickJobs);
        }

        OnHost(host: MasterHost);
        Live.Advance();
        Assert.Single(QuickJobs);
        OnHost(host: MasterHost);
        Live.Advance();
        var switched = await client.GetFromJsonAsync<JsonElement>(url);
        Assert.Equal(QuickChangeStates.Live, switched.GetProperty("state").GetString());
        Assert.Equal(JsonValueKind.Null, switched.GetProperty("reason").ValueKind);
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
    public async Task A_change_on_its_way_to_Production_already_counts_as_live_there()
    {
        var before = StaticMaster();
        await GreenAsync("QC-1", target: QuickMarkTargets.Master);
        Assert.Empty(await Missing(before.CommitSha, QuickMarkTargets.Master));

        Live.Advance();

        // Only the queued deploy says so. The job of studio-quick belongs to the Master of Studio itself.
        Assert.Equal((QuickChangeStates.CheckGreen, null), (Quick("QC-1").State, Quick("QC-1").Job));
        Assert.Equal(["QC-1"], await Missing(before.CommitSha, QuickMarkTargets.Master));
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
    public async Task A_tested_Master_waits_for_Beta_only_while_the_project_declares_one()
    {
        StaticMaster();
        await LiveInMasterAsync("QC-1");
        TestRun("full", Integrate("QC-1"), "green");
        Live.Advance();
        Assert.Equal(QuickChangeStates.Tested, Quick("QC-1").State);
        using var client = Client();
        const string url = $"/api/projects/{Project}/deploy/quick-changes/QC-1";
        Assert.True((await client.GetFromJsonAsync<JsonElement>(url)).GetProperty("waitForBeta").GetBoolean());

        File.Delete(Path.Combine(_repo, "docs/deployments/environments/stage.json"));
        Assert.False((await client.GetFromJsonAsync<JsonElement>(url)).GetProperty("waitForBeta").GetBoolean());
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

    // ---- The Master of Studio itself (AGT-5570) ------------------------------

    private const string Second = "one\ntwo\nthree\nfour\nfive\nsix\nSEVEN\n";
    private string? _link;

    private QuickMasterService Master => _factory!.Services.GetRequiredService<QuickMasterService>();
    private InstanceDeployService Instance => _factory!.Services.GetRequiredService<InstanceDeployService>();
    private string? InterfaceCommit => _factory!.Services.GetRequiredService<QuickChangeLiveVersion>().Read(Project, QuickMarkTargets.Master);

    [Theory]
    [InlineData("ShowBoard", "ShowBoard", true)]
    [InlineData("ShowBoard", "ShowTitle", true)]
    [InlineData("ShowTitle", "ShowBoard", true)]
    [InlineData("ShowTitle", "ShowTitle", false)]
    public void A_method_named_by_another_route_file_on_either_side_blocks_the_delivery(
        string before, string after, bool refused)
    {
        const string file = "backend/Features/Board/Board.cs";
        Write("backend/Host/Routes.cs", "app.MapGet(pattern, Board.ShowBoard);");
        Write(file, $"class Board {{ public static int {before}(int id) => id; }}");
        StudioMaster();
        Deploy.SaveDeploySettings(Project, new(null, null, QuickScope: QuickScopes.InterfaceAndServer), Owner);
        Deliver("QC-1", () => Write(file, $"class Board {{ public static long {after}(long id) => id; }}"),
            target: QuickMarkTargets.Master);

        var record = Prepare("QC-1");
        if (refused)
        {
            Assert.Equal(QuickChangeStates.Refused, record.State);
            Assert.Contains(file, record.Reason);
            Assert.Contains("route handler", record.Reason);
            Assert.Null(record.QuickCommit);
        }
        else Assert.Equal(QuickChangeStates.Prepared, record.State);
    }

    [Fact]
    public void A_handler_still_used_only_on_the_live_version_blocks_the_replay()
    {
        const string file = "backend/Features/Board/Board.cs";
        const string routes = "backend/Host/Routes.cs";
        Write(routes, "app.MapGet(pattern, Board.ShowBoard);");
        Write(file, "class Board { public static int ShowBoard() => 1; }");
        StudioMaster();
        Deploy.SaveDeploySettings(Project, new(null, null, QuickScope: QuickScopes.InterfaceAndServer), Owner);
        Write(routes, "app.MapGet(pattern, Other.ShowTitle);");
        Commit("replace the handler on develop");
        Git("push", "-q", "origin", "develop");
        Deliver("QC-1", () => Write(file, "class Board { public static int ShowBoard() => 2; }"),
            target: QuickMarkTargets.Master);

        var record = Prepare("QC-1");
        Assert.Equal(QuickChangeStates.Refused, record.State);
        Assert.Contains("route handler", record.Reason);
        Assert.NotNull(record.BaseCommit);
        Assert.Null(record.QuickCommit);
        Assert.Empty(Git("for-each-ref", "refs/agent-studio/quick/"));
    }

    [Fact]
    public void The_second_server_card_waits_but_an_interface_delivery_can_go_on()
    {
        StudioMaster();
        Assert.Equal(DeployOutcomeKind.Ok, Deploy.SaveDeploySettings(Project,
            new(null, null, QuickScope: QuickScopes.InterfaceAndServer), Owner).Kind);
        const string feature = "backend/Features/Tasks/Title.cs";
        Deliver("QC-1", () => Write(feature, "class Title { }"), target: QuickMarkTargets.Master);
        var first = Prepare("QC-1");
        Assert.True(first.Server, first.Reason);
        Assert.Equal(QuickChangeStates.Prepared, first.State);
        Deliver("QC-2", () => Write("backend/Features/Tasks/Label.cs", "class Label { }"), target: QuickMarkTargets.Master);
        Assert.Equal(QuickChangeStates.Waiting, Prepare("QC-2").State);
        Deliver("QC-3", () =>
        {
            for (var i = 0; i < 5; i++) Write($"src/app/other-{i}.ts", "export const title = 1;");
        }, target: QuickMarkTargets.Master);
        Assert.Equal(QuickChangeStates.Prepared, Prepare("QC-3").State);
        Store.SaveQuickChange(first with { State = QuickChangeStates.Tested });
        Assert.Equal(QuickChangeStates.Prepared, Prepare("QC-2").State);
    }

    [Theory]
    [InlineData("gate")]
    [InlineData("refused")]
    [InlineData("cause")]
    [InlineData("undo")]
    public async Task Every_server_rollback_switches_to_the_previous_healthy_commit(string cause)
    {
        var original = StudioMaster();
        Deploy.SaveDeploySettings(Project, new(null, null, QuickScope: QuickScopes.InterfaceAndServer), Owner);
        var green = await GreenAsync("QC-1", "class Title { }", QuickMarkTargets.Master, server: true);
        Assert.True(green.Server);
        Assert.True(QuickCheckPolicy.ServerStepsPassed(green.Check!.Steps));
        var job = Master.Claim()!;
        Assert.Equal((original, green.QuickCommit), (job.PreviousServerCommit, job.ServerCommit));
        Assert.Equal("switching", Master.Report(job.Id, new("switching")).Value);
        foreach (var step in new[] { "trial", "waiting", "restart" })
            for (var i = 0; i < 2; i++) Assert.Equal("switching", Master.Report(job.Id, new(step)).Value);
        var source = Master.ServerSource(job.Id);
        Assert.NotNull(source);
        using (var bundle = _factory!.Services.GetRequiredService<GitService>().QuickBundle(Project,
                   source.CardKey, source.QuickCommit!, source.CheckedServerBase!))
        {
            Assert.NotNull(bundle);
            Assert.True(bundle.Length > 0);
        }
        Assert.True(Master.Restarting());
        Assert.Equal(DeployOutcomeKind.Conflict, Master.Report(job.Id, new("succeeded", ServerCommit: original)).Kind);
        _clock.Advance(TimeSpan.FromMinutes(1));
        ApiOnly("run-server", green.QuickCommit!);
        Assert.Equal(job.Id, Master.Claim()!.Id);
        Assert.Equal("succeeded", Master.Report(job.Id, new("succeeded", ServerCommit: green.QuickCommit)).Value);
        Assert.False(Master.Restarting());
        Assert.Equal(QuickChangeStates.Live, Quick("QC-1").State);
        Assert.Equal(3, Quick("QC-1").States.Count(entry => entry.State is
            "Trial start" or "Waiting for a quiet moment" or "Restart"));
        if (cause == "undo")
            Assert.NotNull(Master.Undo(_factory!.Services.GetRequiredService<QuickChangeService>(), Project, "QC-1", "Owner", []));
        else Turn(cause, "QC-1");
        Master.Advance();
        var reverse = Master.Claim()!;
        Assert.Equal(("take-back", original), (reverse.Kind, reverse.ServerCommit));
        Assert.Equal("switching", Master.Report(reverse.Id, new("switching")).Value);
        foreach (var step in new[] { "trial", "waiting", "restart" })
            Assert.Equal(DeployOutcomeKind.Ok, Master.Report(reverse.Id, new(step)).Kind);
        ApiOnly("run-back-server", original);
        var restored = Master.Report(reverse.Id, new("succeeded", ServerCommit: original));
        Assert.Equal(DeployOutcomeKind.Ok, restored.Kind);
        Assert.Equal("succeeded", restored.Value);
        Assert.Equal(QuickChangeStates.TakenBack, Quick("QC-1").State);
        Assert.Equal(original, InterfaceCommit);
    }

    private void ApiOnly(string id, string commit)
    {
        _clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(DeployOutcomeKind.Ok, Instance.Start(new(id, commit, "0.9.5") { Kind = DeployKinds.ServerOnly }, "scripts").Kind);
        Instance.ReportStep(id, "server_switch", new("succeeded"));
        Assert.Equal(DeployOutcomeKind.Ok, Instance.Finish(id, new("succeeded")).Kind);
    }

    [Fact]
    public async Task Two_quick_changes_go_live_in_Master_and_the_version_names_both_commits()
    {
        var server = StudioMaster();
        Assert.Equal((server, null), await Version(server));
        var first = await GreenAsync("QC-1", target: QuickMarkTargets.Master);
        Assert.Equal(server, first.BaseCommit);

        var job = Master.Claim()!;
        Assert.Equal(new(job.Id, "switch", "QC-1", first.Check!.SiteSha256, null, server), job);
        Assert.Equal("site of QC-1", File.ReadAllText(Master.Site(job.Id).Value!));
        Assert.Equal(QuickChangeStates.CheckGreen, Quick("QC-1").State);
        Assert.Equal(DeployOutcomeKind.Conflict, Master.Report(job.Id, new("succeeded", job.SiteSha256)).Kind);
        // Before the link changes, a deploy without the change would remove it.
        Assert.Empty(await Missing(server, QuickMarkTargets.Master));
        Assert.Equal("switching", Master.Report(job.Id, new("switching")).Value);
        Assert.Equal(["QC-1"], await Missing(server, QuickMarkTargets.Master));
        // The answer got lost: the same report again changes nothing.
        for (var i = 0; i < 2; i++) Assert.Equal("succeeded", Master.Report(job.Id, new("succeeded", job.SiteSha256)).Value);
        _link = job.SiteSha256;

        var live = Quick("QC-1");
        Assert.Equal((QuickChangeStates.Live, null), (live.State, live.Reason));
        Assert.Equal(new QuickChangeLive(null, Now, null, null), live.Live);
        Assert.Equal(1, live.States.Count(entry => entry.State == QuickChangeStates.Live));
        Assert.Equal(first.QuickCommit, InterfaceCommit);
        Assert.Equal((server, first.QuickCommit), await Version(server));
        Assert.Single(Store.ReadAudit(Project, 20), entry => entry.Action == "quick-change-live");
        Assert.Equal(DeployOutcomeKind.NotFound, Master.Site(job.Id).Kind);

        var second = await GreenAsync("QC-2", Second, QuickMarkTargets.Master);
        Assert.Equal(first.QuickCommit, second.BaseCommit);
        Assert.Equal([Page], Names(server, second.QuickCommit!));
        Assert.Equal("ONE\ntwo\nthree\nfour\nfive\nsix\nSEVEN\n", Git("show", $"{second.QuickCommit}:{Page}"));
        Work();

        Assert.Equal(first.Check.SiteSha256, Quick("QC-2").Live!.PreviousSiteSha256);
        Assert.Equal((server, second.QuickCommit), await Version(server));
        Assert.Null(Master.Claim());
        // Records load again after a restart, and the next round changes nothing.
        var before = JsonSerializer.Serialize(Quick("QC-2"));
        _factory!.Dispose();
        _factory = null;
        Start();
        Master.Advance();
        Assert.Equal(before, JsonSerializer.Serialize(Quick("QC-2")));
        Assert.Equal(second.QuickCommit, InterfaceCommit);
    }

    [Theory]
    [InlineData("beta", QuickReleasePolicy.NotToMaster)]
    [InlineData("off", QuickReleasePolicy.Off)]
    [InlineData("hold", QuickReleasePolicy.OnHold)]
    [InlineData("deploy", QuickMasterPolicy.DeployRunning)]
    [InlineData("uncertain", QuickMasterPolicy.VersionUnknown)]
    [InlineData("program", QuickMasterPolicy.NoProgram)]
    public async Task A_missing_condition_offers_no_job_and_the_record_names_it_until_it_is_met(string obstacle, string reason)
    {
        var server = StudioMaster();
        await GreenAsync("QC-1", target: QuickMarkTargets.Master);
        switch (obstacle)
        {
            case "beta" or "off": Settings("K2", quickChanges: obstacle); break;
            case "hold": Settings("K2", hold: true); break;
            case "deploy":
                Assert.Equal(DeployOutcomeKind.Ok, Instance.Start(new("run-2", server, "0.9.6"), "scripts").Kind);
                break;
            case "uncertain":
                Instance.Start(new("run-2", server, "0.9.6"), "scripts");
                Instance.ReportStep("run-2", "server_switch", new("failed"));
                break;
            case "program": _clock.Advance(QuickMasterPolicy.ProgramAsksEvery + TimeSpan.FromSeconds(1)); break;
        }

        if (obstacle != "program") Assert.Null(Master.Claim());
        Master.Advance();

        Assert.Equal((QuickChangeStates.CheckGreen, reason), (Quick("QC-1").State, Quick("QC-1").Reason));
        Assert.Null(Quick("QC-1").Job);

        switch (obstacle)
        {
            case "beta" or "off" or "hold": Settings("K2"); break;
            case "deploy" or "uncertain":
                Instance.ReportStep("run-2", "server_switch", new("succeeded"));
                Instance.Finish("run-2", new("succeeded"));
                break;
        }
        Work();
        Assert.Equal((QuickChangeStates.Live, null), (Quick("QC-1").State, Quick("QC-1").Reason));
    }

    [Fact]
    public async Task Only_a_green_change_for_the_Master_of_the_source_project_on_the_live_commit_is_offered()
    {
        StudioMaster();
        var green = await GreenAsync("QC-1", target: QuickMarkTargets.Master);
        foreach (var other in new[] { green with { Target = QuickMarkTargets.Beta }, green with { State = QuickChangeStates.CheckRed },
                     green with { State = QuickChangeStates.Checking }, green with { State = QuickChangeStates.Refused } })
        {
            Store.SaveQuickChange(other);
            Assert.Null(Master.Claim());
        }
        Store.SaveQuickChange(green);
        Write("src/app/other.html", "a normal change\n");
        NormalDeploy("run-2", Commit("a normal change"));

        Assert.Null(Master.Claim());

        Assert.Equal((QuickChangeStates.Refused, QuickMasterPolicy.BaseChanged), (Quick("QC-1").State, Quick("QC-1").Reason));
    }

    [Theory]
    [InlineData("red")]
    [InlineData("no files")]
    public async Task A_change_with_a_red_result_or_without_its_files_is_not_offered(string obstacle)
    {
        StudioMaster();
        var green = await GreenAsync("QC-1", target: QuickMarkTargets.Master);
        if (obstacle == "red") Gate("QC-1", BuildTestGateFailureKind.Code);
        else File.Delete(_factory!.Services.GetRequiredService<QuickCheckOutputStore>().Open(green.Check!.RunId!, QuickCheckRuns.SiteFile)!);

        Assert.Null(Master.Claim());

        Assert.Equal((QuickChangeStates.Refused, obstacle == "red" ? QuickChangeWatchPolicy.GateRed : QuickChangeLiveService.NoFiles),
            (Quick("QC-1").State, Quick("QC-1").Reason));
    }

    [Fact]
    public async Task A_refused_server_offer_cannot_be_claimed_or_started_after_the_host_returns()
    {
        StudioMaster();
        Deploy.SaveDeploySettings(Project, new(null, null, QuickScope: QuickScopes.InterfaceAndServer), Owner);
        await GreenAsync("QC-1", "class Title { }", QuickMarkTargets.Master, server: true);
        var offer = Master.Claim()!;
        Gate("QC-1", BuildTestGateFailureKind.Code);
        Master.Advance();
        Assert.Equal(QuickChangeStates.Refused, Quick("QC-1").State);

        await GreenAsync("QC-2", Second, QuickMarkTargets.Master);
        Assert.Equal("QC-2", Master.Claim()!.CardKey);
        Assert.NotEqual(DeployOutcomeKind.Ok, Master.Report(offer.Id, new("switching")).Kind);
        Assert.Equal(QuickChangeStates.Refused, Quick("QC-1").State);
    }

    [Fact]
    public async Task Studio_looks_again_before_the_link_changes()
    {
        StudioMaster();
        await GreenAsync("QC-1", target: QuickMarkTargets.Master);
        var held = Master.Claim()!;
        Settings("K2", hold: true);

        Assert.Equal((DeployOutcomeKind.Conflict, QuickReleasePolicy.OnHold), Refused(held, null));
        Assert.Equal((QuickChangeStates.CheckGreen, QuickReleasePolicy.OnHold), (Quick("QC-1").State, Quick("QC-1").Reason));

        Settings("K2");
        _clock.Advance(QuickMasterPolicy.RetryAfter);
        var older = Master.Claim()!;
        // A new question replaces an offer that never began.
        var offer = Master.Claim()!;
        Assert.Equal(DeployOutcomeKind.NotFound, Master.Report(older.Id, new("switching")).Kind);
        Assert.Equal((DeployOutcomeKind.Conflict, QuickMasterPolicy.LinkChanged), Refused(offer, new string('f', 64)));
        Assert.Equal((QuickChangeStates.Refused, QuickMasterPolicy.LinkChanged), (Quick("QC-1").State, Quick("QC-1").Reason));
    }

    [Fact]
    public async Task A_held_deploy_lock_is_tried_again_and_a_failed_switch_ends_the_quick_way()
    {
        StudioMaster();
        await GreenAsync("QC-1", target: QuickMarkTargets.Master);

        var busy = Master.Claim()!;
        Assert.Equal(DeployOutcomeKind.Ok, Master.Report(busy.Id, new("busy")).Kind);
        Assert.Equal((QuickChangeStates.CheckGreen, QuickMasterPolicy.DeployRunning), (Quick("QC-1").State, Quick("QC-1").Reason));
        Assert.Null(Master.Claim());
        Master.Advance();
        Assert.Equal(QuickMasterPolicy.DeployRunning, Quick("QC-1").Reason);

        _clock.Advance(QuickMasterPolicy.RetryAfter);
        var job = Master.Claim()!;
        Assert.Null(Quick("QC-1").Reason);
        Master.Report(job.Id, new("switching"));
        Assert.Equal(DeployOutcomeKind.Ok, Master.Report(job.Id, new("failed", null, "The start page\nis wrong.")).Kind);

        Assert.Equal((QuickChangeStates.Refused, "The start page is wrong."), (Quick("QC-1").State, Quick("QC-1").Reason));
        Assert.Null(Quick("QC-1").Live);
        Assert.Null(Master.Claim());
    }

    [Fact]
    public async Task A_program_that_stopped_after_the_switch_gets_the_same_job_and_ends_it()
    {
        StudioMaster();
        await GreenAsync("QC-1", target: QuickMarkTargets.Master);
        var job = Master.Claim()!;
        Master.Report(job.Id, new("switching"));
        _factory!.Dispose();
        _factory = null;
        Start();
        // The round of the worker does not touch a change whose link is being set.
        Master.Advance();

        Assert.Equal(job, Master.Claim());
        Assert.Equal("switching", Master.Report(job.Id, new("switching", job.SiteSha256)).Value);
        Assert.Equal("succeeded", Master.Report(job.Id, new("succeeded", job.SiteSha256)).Value);
        Assert.Equal(QuickChangeStates.Live, Quick("QC-1").State);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_deploy_that_holds_the_lock_after_a_stop_in_the_switch_keeps_the_job_open(bool deployed)
    {
        var server = StudioMaster();
        await GreenAsync("QC-1", target: QuickMarkTargets.Master);
        var job = Master.Claim()!;
        Master.Report(job.Id, new("switching"));

        // The link is set, and the program that started again finds the lock held.
        Assert.Equal("switching", Master.Report(job.Id, new("busy", job.SiteSha256)).Value);
        Assert.Equal((QuickChangeStates.CheckGreen, QuickMasterPolicy.DeployRunning), (Quick("QC-1").State, Quick("QC-1").Reason));
        Assert.Equal(job, Master.Claim());

        if (deployed)
        {
            Write("src/app/other.html", "a normal change\n");
            NormalDeploy("run-2", Commit("a normal change"));
            Assert.Equal((DeployOutcomeKind.Conflict, QuickMasterPolicy.BaseChanged), Refused(job, null));
            Assert.Equal(QuickChangeStates.Refused, Quick("QC-1").State);
            return;
        }
        Assert.Equal("switching", Master.Report(job.Id, new("switching", job.SiteSha256)).Value);
        Assert.Equal("succeeded", Master.Report(job.Id, new("succeeded", job.SiteSha256)).Value);
        Assert.Equal((QuickChangeStates.Live, null), (Quick("QC-1").State, Quick("QC-1").Reason));
        Assert.Equal((server, Quick("QC-1").QuickCommit), await Version(server));
    }

    [Theory]
    [InlineData("gate", QuickChangeWatchPolicy.GateRed)]
    [InlineData("refused", "The integration was refused: Build gate failed.")]
    [InlineData("cause", QuickChangeWatchPolicy.NamedAsCause)]
    public async Task Each_red_result_takes_the_change_in_Master_back_to_no_link(string cause, string reason)
    {
        var server = StudioMaster();
        await GreenAsync("QC-1", target: QuickMarkTargets.Master);
        Work();
        Master.Advance();
        Assert.Null(Quick("QC-1").Reason);

        Turn(cause, "QC-1");
        Master.Advance();
        // The host still shows the change, so the record does not say otherwise yet.
        Assert.Equal((QuickChangeStates.Live, reason), (Quick("QC-1").State, Quick("QC-1").Reason));
        Assert.Empty(await Missing(server, QuickMarkTargets.Master));
        var job = Work();

        Assert.Equal(("take-back", null), (job.Kind, job.SiteSha256));
        Assert.Equal((QuickChangeStates.TakenBack, reason), (Quick("QC-1").State, Quick("QC-1").Reason));
        Assert.Null(_link);
        Assert.Equal(server, InterfaceCommit);
        Assert.Equal((server, null), await Version(server));
        Assert.Null(Master.Claim());
    }

    [Fact]
    public async Task Changes_in_Master_built_on_each_other_are_taken_back_to_the_link_before_the_red_one()
    {
        var server = StudioMaster();
        await GreenAsync("QC-1", target: QuickMarkTargets.Master);
        Work();
        await GreenAsync("QC-2", Second, QuickMarkTargets.Master);
        Work();
        await GreenAsync("QC-3", "one\ntwo\nthree\nFOUR\nfive\nsix\nseven\n", QuickMarkTargets.Master);
        Work();

        Gate("QC-3", BuildTestGateFailureKind.Code);
        Master.Advance();
        Work();
        Assert.Equal(Quick("QC-2").Check!.SiteSha256, _link);
        Assert.Equal(Quick("QC-2").QuickCommit, InterfaceCommit);

        // A change that waits is not put on top of one that is on its way out.
        await GreenAsync("QC-4", "one\ntwo\nthree\nfour\nFIVE\nsix\nseven\n", QuickMarkTargets.Master);
        Gate("QC-1", BuildTestGateFailureKind.Code);
        Master.Advance();
        var failed = Master.Claim()!;
        Assert.Equal(("take-back", "QC-1", null), (failed.Kind, failed.CardKey, failed.SiteSha256));
        Master.Report(failed.Id, new("failed", _link, "No space left."));
        Assert.Null(Master.Claim());
        Assert.Equal((QuickChangeStates.Live, QuickChangeWatchPolicy.GateRed, "No space left."),
            (Quick("QC-1").State, Quick("QC-1").Reason, Quick("QC-1").Job!.Problem));
        _clock.Advance(QuickMasterPolicy.RetryAfter);
        Work();

        Assert.Null(_link);
        Assert.Equal((QuickChangeStates.TakenBack, QuickChangeWatchPolicy.GateRed), (Quick("QC-1").State, Quick("QC-1").Reason));
        Assert.Equal((QuickChangeStates.TakenBack, "It was built on QC-1, which was taken back."), (Quick("QC-2").State, Quick("QC-2").Reason));
        Assert.Null(Master.Claim());
        Assert.Equal((QuickChangeStates.Refused, QuickMasterPolicy.BaseChanged), (Quick("QC-4").State, Quick("QC-4").Reason));
        Assert.Equal(server, InterfaceCommit);
    }

    [Fact]
    public async Task After_a_normal_deploy_its_commit_is_live_and_the_change_stays_live_until_its_tests_are_done()
    {
        var server = StudioMaster();
        await GreenAsync("QC-1", target: QuickMarkTargets.Master);
        Work();
        // A deploy that went back restored the link, so the quick change is still the interface.
        Instance.Start(new("run-back", server, "0.9.5"), "scripts");
        Instance.ReportStep("run-back", "server_switch", new("succeeded"));
        Instance.Finish("run-back", new("rolled-back"));
        Assert.Equal(Quick("QC-1").QuickCommit, InterfaceCommit);

        var deployed = Integrate("QC-1");
        NormalDeploy("run-2", deployed);

        Assert.Equal(deployed, InterfaceCommit);
        Assert.Equal((deployed, null), await Version(deployed));
        Master.Advance();
        Assert.Equal((QuickChangeStates.Live, null), (Quick("QC-1").State, Quick("QC-1").Reason));
        TestRun("full", deployed, "green");
        Master.Advance();
        Assert.Equal((QuickChangeStates.Tested, null), (Quick("QC-1").State, Quick("QC-1").Reason));
        Assert.Equal(deployed, InterfaceCommit);
        using var client = Client();
        var card = await client.GetFromJsonAsync<JsonElement>($"/api/projects/{Project}/deploy/quick-changes/QC-1");
        Assert.False(card.GetProperty("waitForBeta").GetBoolean());
    }

    [Fact]
    public async Task A_red_change_that_a_deploy_already_replaced_needs_no_job()
    {
        StudioMaster();
        await GreenAsync("QC-1", target: QuickMarkTargets.Master);
        Work();
        NormalDeploy("run-2", Integrate("QC-1"));
        Gate("QC-1", BuildTestGateFailureKind.Code);

        Master.Advance();

        Assert.Equal((QuickChangeStates.TakenBack, QuickChangeWatchPolicy.GateRed), (Quick("QC-1").State, Quick("QC-1").Reason));
        Assert.Null(Master.Claim());
    }

    [Fact]
    public async Task A_deploy_that_Studio_did_not_hear_of_ends_the_take_back_without_a_change()
    {
        StudioMaster();
        await GreenAsync("QC-1", target: QuickMarkTargets.Master);
        Work();
        await GreenAsync("QC-2", Second, QuickMarkTargets.Master);
        Work();
        Gate("QC-2", BuildTestGateFailureKind.Code);
        Master.Advance();
        var job = Master.Claim()!;

        Assert.Equal((DeployOutcomeKind.Conflict, QuickMasterPolicy.NoLongerLive), Refused(job, null));

        Assert.Equal(QuickChangeStates.TakenBack, Quick("QC-2").State);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_change_without_a_release_is_left_alone_when_the_source_of_Studio_changed(bool reasonStored)
    {
        StudioMaster();
        await GreenAsync("QC-1", target: QuickMarkTargets.Master);
        Work();
        Gate("QC-1", BuildTestGateFailureKind.Code);
        if (reasonStored) Master.Advance();
        var before = Quick("QC-1");
        Assert.Equal((QuickChangeStates.Live, null, reasonStored ? QuickChangeWatchPolicy.GateRed : null),
            (before.State, before.Live!.ReleaseId, before.Reason));

        RestartWithSource("another project");
        Live.Advance();

        // The host still shows the change, so nothing may say that it was taken back.
        var after = Quick("QC-1");
        Assert.Equal((before.State, before.Reason, before.Live), (after.State, after.Reason, after.Live));
        Assert.Empty(QuickJobs);

        RestartWithSource(Project);
        Master.Claim();
        Master.Advance();
        Assert.Equal("take-back", Work().Kind);
        Assert.Equal((QuickChangeStates.TakenBack, QuickChangeWatchPolicy.GateRed), (Quick("QC-1").State, Quick("QC-1").Reason));
    }

    private void RestartWithSource(string project)
    {
        _factory!.Dispose();
        _factory = null;
        _sourceOfStudio = project;
        Start();
    }

    /// <summary>The running Studio is built from the test project, and the program on its host asks for work.</summary>
    private string StudioMaster()
    {
        _sourceOfStudio = Project;
        Write(QuickCheckRuns.Script, "exit 0\n");
        var commit = Commit("the running version");
        Git("push", "-q", "origin", "develop");
        Start();
        Settings("K2");
        NormalDeploy("run-1", commit);
        Assert.Null(Master.Claim());
        return commit;
    }

    /// <summary>A deploy with run reports. It replaces the web container and removes the link.</summary>
    private void NormalDeploy(string id, string commit)
    {
        _clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(DeployOutcomeKind.Ok, Instance.Start(new(id, commit, "0.9.5"), "scripts").Kind);
        Instance.ReportStep(id, "server_switch", new("succeeded"));
        Assert.Equal(DeployOutcomeKind.Ok, Instance.Finish(id, new("succeeded")).Kind);
        _link = null;
        _clock.Advance(TimeSpan.FromMinutes(1));
        Master.Claim();
    }

    /// <summary>The program does the next job like on the host.</summary>
    private QuickMasterJobOffer Work()
    {
        var job = Master.Claim();
        Assert.NotNull(job);
        Assert.Equal(_link, job.PreviousSiteSha256);
        Assert.Equal(DeployOutcomeKind.Ok, Master.Report(job.Id, new("switching", _link)).Kind);
        _link = job.SiteSha256;
        Assert.Equal(DeployOutcomeKind.Ok, Master.Report(job.Id, new("succeeded", _link)).Kind);
        _clock.Advance(TimeSpan.FromSeconds(1));
        return job;
    }

    private (DeployOutcomeKind, string?) Refused(QuickMasterJobOffer job, string? link)
    {
        var answer = Master.Report(job.Id, new("switching", link));
        return (answer.Kind, answer.Error);
    }

    private void Turn(string cause, string key)
    {
        switch (cause)
        {
            case "gate": Gate(key, BuildTestGateFailureKind.Code); break;
            case "refused": Refuse(key, "gate-failed", TaskStates.HumanReview); break;
            case "cause": Blame(key); break;
        }
    }

    /// <summary>The server commit of the deploy record, and what the version route says about the interface.</summary>
    private async Task<(string? Server, string? Interface)> Version(string server)
    {
        using var client = Client();
        var about = await client.GetFromJsonAsync<JsonElement>("/api/system/version");
        Assert.Equal(server, Instance.View(Project)!.Live!.CommitSha);
        return (server, about.GetProperty("interfaceCommit").GetString());
    }
}
