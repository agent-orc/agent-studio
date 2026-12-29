using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.Deploy;
using AgentStudio.Integration;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5585: how sure the live version is decides when a quick change waits.</summary>
public sealed partial class QuickChangeServiceTests
{
    private QuickChangeFigures Figures => _factory!.Services.GetRequiredService<QuickChangeFigures>();
    private QuickChangeTargetFigure Beta => Figures.Read(Project)!.Targets.Single(row => row.Target == QuickMarkTargets.Beta);

    [Fact]
    public async Task At_one_percent_the_tenth_change_goes_live_and_the_eleventh_waits_for_a_full_check()
    {
        StaticBeta();
        OnePercent();
        Open(9);

        await LiveAsync("QC-10");
        var eleventh = Next("QC-11");

        Assert.Equal((QuickChangeStates.Waiting, "Beta would be 89 % sure. The next full check comes first."), (eleventh.State, eleventh.Reason));
        Assert.Null(eleventh.QuickCommit);
        Assert.Equal((90, 10, 1), (Beta.Percent, Beta.Open, Beta.Waiting));
        Assert.True(Figures.ComesFirst(Project));

        // A run that left out a suite is no full check.
        var tip = Integrate("QC-10");
        TestRun("affected", tip, "green", omitted: "integration");
        Live.Advance();
        Round();
        Assert.Equal(QuickChangeStates.Waiting, Quick("QC-11").State);

        TestRun("full", tip, "green");
        Live.Advance();
        Assert.Equal(QuickChangeStates.Tested, Quick("QC-10").State);
        Round();
        Assert.Equal((QuickChangeStates.Prepared, null), (Quick("QC-11").State, Quick("QC-11").Reason));
        Assert.Equal(Quick("QC-10").QuickCommit, Quick("QC-11").BaseCommit);
    }

    [Fact]
    public async Task Without_enough_changes_the_figure_is_an_estimate_and_a_lower_hold_line_starts_a_waiting_change()
    {
        Start();
        Open(5);
        Assert.Equal((QuickChangeStates.Waiting, "Beta would be 88 % sure. The next full check comes first."), (Next("QC-6").State, Quick("QC-6").Reason));
        // The text of a change that already waited under the fixed limit is replaced.
        Store.SaveQuickChange(Quick("QC-6") with { Reason = "Five quick changes are still being tested." });
        Round();
        Assert.Equal("Beta would be 88 % sure. The next full check comes first.", Quick("QC-6").Reason);
        using (var client = Client())
        {
            var figure = await client.GetFromJsonAsync<JsonElement>($"/api/projects/{Project}/deploy/quick-changes/figure");
            Assert.Equal((95, 90), (figure.GetProperty("goal").GetInt32(), figure.GetProperty("holdLine").GetInt32()));
            Assert.Equal((2m, true), (figure.GetProperty("rate").GetProperty("percent").GetDecimal(), figure.GetProperty("rate").GetProperty("estimate").GetBoolean()));
            Assert.Equal(JsonValueKind.Null, figure.GetProperty("lastFullCheckAtUtc").ValueKind);
            var beta = Assert.Single(figure.GetProperty("targets").EnumerateArray());
            Assert.Equal("Beta: 90 % with 5 open and 1 waiting", $"{beta.GetProperty("name")}: {beta.GetProperty("percent")} % with "
                + $"{beta.GetProperty("open")} open and {beta.GetProperty("waiting")} waiting");
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/projects/unknown/deploy/quick-changes/figure")).StatusCode);
        }
        // Longer than a delivery is retried: the tries begin when the change fits.
        _clock.Advance(QuickChangeService.RetryFor + QuickChangeService.RetryFor);
        Assert.Equal(DeployOutcomeKind.Ok, Deploy.SaveDeploySettings(Project, new(null, null, QuickChangeHoldLine: 88), new("owner", true, "Owner")).Kind);

        Round();

        Assert.Equal((QuickChangeStates.Prepared, null), (Quick("QC-6").State, Quick("QC-6").Reason));
    }

    [Fact]
    public async Task A_full_check_closes_a_change_to_the_Master_of_Studio_that_still_waits_to_go_live()
    {
        StudioMaster();
        await GreenAsync("QC-1", target: QuickMarkTargets.Master);
        await GreenAsync("QC-2", Second, QuickMarkTargets.Master);
        Settings("K2", hold: true);
        Master.Advance();
        Assert.Equal(2, QuickChangePlaces.Open(Changes.Records(Project)!, QuickMarkTargets.Master));

        TestRun("full", Integrate("QC-1"), "green");
        Blame("QC-2");
        Master.Advance();

        Assert.Equal((QuickChangeStates.CheckGreen, QuickReleasePolicy.OnHold, true),
            (Quick("QC-1").State, Quick("QC-1").Reason, Quick("QC-1").TestedAtUtc is not null));
        Assert.Equal((QuickChangeStates.Refused, QuickChangeWatchPolicy.NamedAsCause), (Quick("QC-2").State, Quick("QC-2").Reason));
        Assert.Equal(0, QuickChangePlaces.Open(Changes.Records(Project)!, QuickMarkTargets.Master));

        // The closed change still goes live once the hold ends.
        Settings("K2");
        Work();
        Assert.Equal((QuickChangeStates.Live, null), (Quick("QC-1").State, Quick("QC-1").Reason));
        Master.Advance();
        Assert.Equal(QuickChangeStates.Tested, Quick("QC-1").State);
    }

    /// <summary>Open changes that take part in nothing else.</summary>
    private void Open(int count, string project = Project)
    {
        for (var i = 1; i <= count; i++)
            Store.SaveQuickChange(new(project, "OPEN-" + i, QuickMarkTargets.Beta, null, null, null, QuickChangeStates.Live, null,
                [new(QuickChangeStates.Live, Now)]));
    }

    [Fact]
    public async Task Two_hundred_checked_changes_with_two_faults_are_one_percent_when_the_first_check_does_not_say_where_it_began()
    {
        StaticBeta();
        OnePercent(firstCheckNamesItsStart: false);
        Open(5);

        // The estimate of 2 percent would hold the sixth change.
        await LiveAsync("QC-6");

        Assert.Equal((94, 6, 0), (Beta.Percent, Beta.Open, Beta.Waiting));
    }

    [Fact]
    public void When_the_kept_runs_are_younger_than_sixty_days_the_figure_names_their_period()
    {
        StaticBeta();
        OnePercent(firstCheckNamesItsStart: false);
        _clock.Advance(TimeSpan.FromDays(30));
        Assert.Equal((200, 30), (Figures.Read(Project)!.Rate!.Changes, Figures.Read(Project)!.Rate!.CoveredDays));

        // More runs than Studio keeps push out the two that covered the 30 days.
        var tip = Git("rev-parse", "develop").Trim();
        for (var i = 0; i < 512; i++) TestRun("later-" + i, tip, "green", omitted: "integration");
        _clock.Advance(TimeSpan.FromDays(7));

        Assert.Equal(7, Figures.Read(Project)!.Rate!.CoveredDays);
    }

    /// <summary>
    /// 200 changes on develop with a full check; two of them had a confirmed fault.
    /// Without a named start the first change has a check of its own, and that run
    /// does not say where its changes begin.
    /// </summary>
    private void OnePercent(bool firstCheckNamesItsStart = true)
    {
        var from = Git("rev-parse", "develop").Trim();
        var import = string.Concat(Enumerable.Range(1, 200).Select(i =>
            $"commit refs/heads/develop\ncommitter Test <test@example.invalid> {1_700_000_000 + i} +0000\ndata 0\n"
            + (i == 1 ? $"from {from}\n" : "") + "\n"));
        var start = new ProcessStartInfo("git") { WorkingDirectory = _repo, RedirectStandardInput = true, RedirectStandardError = true };
        start.ArgumentList.Add("fast-import");
        start.ArgumentList.Add("--quiet");
        using (var process = Process.Start(start)!)
        {
            process.StandardInput.Write(import);
            process.StandardInput.Close();
            var error = process.StandardError.ReadToEnd();
            process.WaitForExit();
            Assert.True(process.ExitCode == 0, error);
        }
        Git("push", "-q", "origin", "develop");
        var changes = Git("rev-list", from + "..develop").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(200, changes.Length);

        if (!firstCheckNamesItsStart) TestRun("first", changes[^1], "green");
        var started = _clock.GetUtcNow();
        var run = new PostMergeRunRecord("history", Project, "nightly", changes[0], from, null, null, 0, ["true"], [], "running", started, null);
        Assert.NotNull(Tests.Record(ProjectId, run));
        Assert.NotNull(Tests.Record(ProjectId, run with { Status = "green", FinishedAtUtc = started, Verdicts = [new("true", 0, false)] }));
        Tests.UpdateIncidents(ProjectId, incidents => [.. incidents, .. changes.Take(2).Select((merge, i) =>
            new PostMergeIncident("fault-" + i, "repair", "FixForward", started, started, merge, [], [])
            {
                TestId = "Demo.Tests.One",
                MissedFault = new(PostMergeMissedFaultReasons.NotSelected, "Demo.Tests.One", null, null, null, "history", merge, started),
            })]);
        _clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(new FaultRate(200, 2, 0.01m, false), _factory!.Services.GetRequiredService<ProjectFaultRates>().Read(Project));
    }
}
