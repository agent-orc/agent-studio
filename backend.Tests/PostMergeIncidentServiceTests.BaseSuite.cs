using AgentStudio.Integration;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.Registry;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5690: a base suite always runs and is never selected, so its passes must still end a stop.</summary>
public sealed partial class PostMergeIncidentServiceTests
{
    private const string BaseSuite = "backend-base";

    [Fact]
    public void Two_green_runs_with_a_passed_base_suite_end_its_line_stop()
    {
        var (project, clock, _, _, _, store, service) = Setup(containsRepair: true);
        Record(store, service, project, BaseRed());
        Assert.Contains("Demo.Tests.Fails", store.Read(project.Id).LineStop);

        Pass("green-1");
        Assert.NotNull(store.Read(project.Id).LineStop);
        Assert.Equal("red", store.Read(project.Id).DevelopState);

        Pass("green-2");
        var state = store.Read(project.Id);
        Assert.Null(state.LineStop);
        Assert.Equal("green", state.DevelopState);
        Assert.NotNull(Assert.Single(state.Incidents!).ResolvedAtUtc);

        void Pass(string id)
        {
            clock.Advance(TimeSpan.FromMinutes(1));
            Record(store, service, project, BaseGreen(id, clock.GetUtcNow()));
        }
    }

    [Theory]
    [InlineData("failed")]
    [InlineData("not executed")]
    [InlineData("no standard envelope")]
    [InlineData("missing envelope")]
    [InlineData("without the repair")]
    public void A_run_that_does_not_prove_the_base_suite_leaves_the_line_stop(string defect)
    {
        var (project, clock, scanner, mutations, states, store, _) = Setup();
        var service = new PostMergeIncidentService(store, mutations, scanner, states, clock,
            NullLogger<PostMergeIncidentService>.Instance, containsRepair: (_, _, tip) => tip == Repaired);
        Record(store, service, project, BaseRed());
        clock.Advance(TimeSpan.FromMinutes(1));
        Record(store, service, project, BaseGreen("green-1", clock.GetUtcNow()));
        clock.Advance(TimeSpan.FromMinutes(1));
        var run = BaseGreen("defect", clock.GetUtcNow());
        Record(store, service, project, defect switch
        {
            // Another test of the same base suite failed, so the receipt has no verdict for the stopped test.
            "failed" => run with
            {
                Status = "red", Verdicts = [run.Verdicts[0] with { ExitCode = 1 }, run.Verdicts[1]],
                TestVerdicts = [new("Demo.Tests.Another", BaseSuite, ProjectTestSuiteCategories.Base,
                    [new("initial", "fail", null, Repaired), new("repeat", "fail", 10, Repaired)], "ambiguous")],
            },
            "not executed" => run with { Commands = [run.Commands[1]], Verdicts = [run.Verdicts[1]] },
            "no standard envelope" => run with { FingerprintMatchesReference = false },
            "missing envelope" => run with { EnvelopeCanaryPassed = false },
            _ => run with { TipSha = Tip },
        });

        Assert.NotNull(store.Read(project.Id).LineStop);
        Assert.Null(store.Read(project.Id).Incidents!.Single(item => item.TestId == "Demo.Tests.Fails").ResolvedAtUtc);
    }

    [Fact]
    public void A_routine_suite_outside_the_selection_does_not_end_a_line_stop()
    {
        var (project, clock, _, _, _, store, service) = Setup(containsRepair: true);
        for (var i = 1; i <= 4; i++)
            Record(store, service, project, TypedRed(test: "Tests.Fail" + i) with { Id = "red-" + i });
        Assert.Contains("Tests.Fail4", store.Read(project.Id).LineStop);

        foreach (var id in new[] { "green-1", "green-2" })
        {
            clock.Advance(TimeSpan.FromMinutes(1));
            var run = BaseGreen(id, clock.GetUtcNow());
            Record(store, service, project, run with
            {
                Commands = [run.Commands[1]], Verdicts = [run.Verdicts[1]],
                SuiteSelection = run.SuiteSelection! with { SelectedSuites = ["runner-routine"] },
            });
        }

        Assert.Contains("Tests.Fail4", store.Read(project.Id).LineStop);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_stored_base_stop_that_older_green_runs_did_not_end_ends_without_an_edit(bool poll)
    {
        var (project, clock, scanner, mutations, states, store, blind) = Setup();
        // The earlier rule left these receipts journaled as applied, with the stop in place.
        Record(store, blind, project, BaseRed());
        foreach (var id in new[] { "green-1", "green-2" })
        {
            clock.Advance(TimeSpan.FromMinutes(1));
            Record(store, blind, project, BaseGreen(id, clock.GetUtcNow()));
        }
        Assert.NotNull(store.Read(project.Id).LineStop);

        var restarted = new PostMergeRunStore(store.Root);
        var service = new PostMergeIncidentService(restarted, mutations, scanner, states, clock,
            NullLogger<PostMergeIncidentService>.Instance, containsRepair: (_, _, _) => true);
        clock.Advance(TimeSpan.FromHours(1));
        if (poll) service.AskOwnerWhenOverdue(project);
        else Record(restarted, service, project, BaseGreen("green-3", clock.GetUtcNow()));

        Assert.Null(restarted.Read(project.Id).LineStop);
        Assert.Equal("green", restarted.Read(project.Id).DevelopState);
    }

    [Fact]
    public void A_base_stop_counts_its_own_suite_when_its_repair_card_also_serves_a_routine_test()
    {
        var (project, clock, _, _, _, store, service) = Setup(containsRepair: true);
        var red = BaseRed();
        Record(store, service, project, red with
            { TestVerdicts = [red.TestVerdicts![0], TypedRed(test: "Demo.Tests.Other").TestVerdicts![0]] });
        Assert.Single(store.Read(project.Id).Incidents!.Select(item => item.RepairCardId).Distinct());

        foreach (var id in new[] { "green-1", "green-2" })
        {
            clock.Advance(TimeSpan.FromMinutes(1));
            var run = BaseGreen(id, clock.GetUtcNow());
            Record(store, service, project, run with
                { SuiteSelection = run.SuiteSelection! with { SelectedSuites = ["runner-routine"] } });
        }

        Assert.Null(store.Read(project.Id).LineStop);
        Assert.Equal("Demo.Tests.Other", Assert.Single(service.ActiveQuarantines(project)).Test);
    }

    [Fact]
    public void A_held_quarantine_of_a_base_test_has_lift_evidence_from_two_passed_base_suites()
    {
        var (project, clock, _, _, _, store, service) = Setup(containsRepair: true);
        Record(store, service, project, BaseRed());
        var incident = Assert.Single(store.Read(project.Id).Incidents!);
        // An owner can hold a test before any receipt shows that it is a base test.
        var now = clock.GetUtcNow();
        var held = Quarantines(store).Start(project.Id, new("held-base", incident.TestId!, incident.RepairCardId,
            DateOnly.FromDateTime(now.AddDays(1).UtcDateTime), null, "Held by the owner.", "held", "owner", now,
            now.AddDays(1), incident.Fingerprint, [], []) { SuiteId = BaseSuite }, [], owner: true);

        foreach (var id in new[] { "green-1", "green-2" })
        {
            clock.Advance(TimeSpan.FromMinutes(1));
            Record(store, service, project, BaseGreen(id, clock.GetUtcNow()));
        }

        var covering = service.CoveringRuns(project, held);
        Assert.Equal(["green-1", "green-2"], covering.Select(item => item.RunId));
        Assert.Null(TestQuarantineLifecyclePolicy.LiftRefusal(owner: false, covering.Select(item => item.Fact).ToArray()));
    }

    private static PostMergeRunRecord BaseRed()
    {
        var red = TypedRed(category: ProjectTestSuiteCategories.Base);
        return red with { TestVerdicts = [red.TestVerdicts![0] with { SuiteId = BaseSuite }] };
    }

    /// <summary>The receipt shape of a green merge window: base suites have verdicts and are not selected.</summary>
    private static PostMergeRunRecord BaseGreen(string id, DateTimeOffset now)
        => Green(id, now) with
        {
            TipSha = Repaired,
            Commands = ["dotnet test --filter Category=Guard", "dotnet test"],
            Verdicts =
            [
                new("dotnet test --filter Category=Guard", 0, false) { SuiteId = BaseSuite },
                new("dotnet test", 0, false) { SuiteId = "backend-routine" },
            ],
            SuiteSelection = new(["backend-routine", "runner-routine"], [], [])
            {
                SuiteCommands = new Dictionary<string, string>
                    { [BaseSuite] = "dotnet test --filter Category=Guard", ["backend-routine"] = "dotnet test" },
                AttemptedSuites = [BaseSuite, "backend-routine"],
            },
        };
}
