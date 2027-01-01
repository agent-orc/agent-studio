using AgentStudio.DecisionRecords;
using AgentStudio.Registry;
using AgentStudio.TeamMembers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

// clock-independent: fixed timestamps only order the stored change, its effect and the department's steps.

/// <summary>AGT-4980: the event queue, the verdict rules and the idempotent steps of the Organisation department.</summary>
public sealed class OrganisationChangeWatchTests : IDisposable
{
    private static readonly DateTime At = new(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc);
    private readonly string _root = Directory.CreateTempSubdirectory("studio-change-watch-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void A_change_queues_its_event_and_a_closing_window_queues_one_more_once()
    {
        var store = Store();
        store.KeepVersion(StudioVersionKinds.Prompt, "brief-check", "v1", At.AddDays(-20), "Check the brief.");
        store.KeepVersion(StudioVersionKinds.Prompt, "brief-check", "v2", At, "Check the brief twice.",
            actor: StudioChangeActor.From("human:owner"));
        var decision = Assert.Single(store.ChangeHistory(StudioVersionKinds.Prompt, "brief-check")).DecisionId;
        Assert.Equal([StudioChangeWatch.ChangeEvent], store.WatchEvents(decision));

        Assert.True(store.KeepEffect(Effect(decision, StudioChangeEffectStates.Measuring, null, StudioEffectMovements.Unknown)));
        Assert.Equal([StudioChangeWatch.ChangeEvent], store.WatchEvents(decision));
        Assert.True(store.KeepEffect(Effect(decision, StudioChangeEffectStates.Closed, StudioChangeOutcomes.Worse, StudioEffectMovements.Worse)));
        Assert.Equal([StudioChangeWatch.ChangeEvent, StudioChangeWatch.WindowClosedEvent], store.WatchEvents(decision));

        // A team handles each event once; the step and the done marker commit together.
        var pending = store.PendingWatchEvents("ws:alpha", At.AddDays(-400));
        Assert.Equal([StudioChangeWatch.ChangeEvent, StudioChangeWatch.WindowClosedEvent], pending.Select(item => item.Kind));
        var step = new StudioDecisionStep(StudioChangeWatch.ExpectedEffectKind, At, StudioDecisionStatuses.Decided, null,
            "Expected.", [new("team-member", "team-member:prs_org", StudioChangeWatch.ExpectedEffectKind, At)]);
        store.FinishWatch(pending[0], "ws:alpha", "expected", step);
        store.FinishWatch(pending[0], "ws:alpha", "expected", step);
        Assert.Equal([StudioChangeWatch.WindowClosedEvent], store.PendingWatchEvents("ws:alpha", At.AddDays(-400)).Select(item => item.Kind));
        Assert.Equal(2, store.PendingWatchEvents("ws:beta", At.AddDays(-400)).Count);
        var record = store.Read(decision)!;
        Assert.Single(record.Timeline, entry => entry.Kind == StudioChangeWatch.ExpectedEffectKind);
        // The department's step does not change the record's status.
        Assert.Equal((StudioDecisionStatuses.Decided, "apply"), (record.Status, record.Choice));
        Assert.Equal([decision], store.WatchedChanges("ws:alpha").Select(entry => entry.Id));
    }

    [Theory]
    [InlineData(StudioChangeOutcomes.Worse, StudioEffectMovements.Worse, StudioChangeRecommendations.Revert, "missed")]
    [InlineData(StudioChangeOutcomes.Better, StudioEffectMovements.Better, StudioChangeRecommendations.Keep, "met")]
    [InlineData(StudioChangeOutcomes.NotAttributable, StudioEffectMovements.Better, StudioChangeRecommendations.WatchLonger, "met")]
    [InlineData(StudioChangeOutcomes.NoVisibleEffect, StudioEffectMovements.Unknown, StudioChangeRecommendations.WatchLonger, "unknown")]
    [InlineData(StudioChangeOutcomes.NoVisibleEffect, StudioEffectMovements.WithinVariation, StudioChangeRecommendations.Keep, "missed")]
    public void The_verdict_compares_the_expected_figures_with_the_movement(string outcome, string movement,
        string recommendation, string result)
    {
        var effect = Effect("DEC-INST-1", StudioChangeEffectStates.Closed, outcome, movement);
        var expected = new StudioExpectedEffect("ws:alpha", "prs_org",
            [new(MemberFigures.Overrides, "Owner overrides", StudioEffectMovements.Better, "Fewer overrides.")], "Expected.", At, false);
        var verdict = OrganisationChangeWatch.Judge(effect, expected, "ws:alpha", "prs_org", At.AddDays(15));
        Assert.Equal((outcome, recommendation), (verdict.Outcome, verdict.Recommendation));
        Assert.Equal(result, Assert.Single(verdict.Comparison).Result);
        Assert.Equal(effect.Overlaps, verdict.AlsoChanged);
        Assert.Contains("1 platform deploy", verdict.Reason, StringComparison.Ordinal);
        // Without an expectation the verdict says so.
        Assert.Contains("No expectation was written",
            OrganisationChangeWatch.Judge(effect, null, "ws:alpha", "prs_org", At).Reason, StringComparison.Ordinal);
    }

    private StudioDecisionStore Store()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["TaskRepository"] = Path.Combine(_root, "studio") }).Build();
        return new StudioDecisionStore(config, new ProjectRegistry(config, NullLogger<ProjectRegistry>.Instance));
    }

    private static StudioChangeEffect Effect(string decision, string state, string? outcome, string movement) =>
        new(decision, At, new("instruction", StudioVersionKinds.Prompt, "brief-check", [], ["prs_a"]),
            new(At.AddDays(-14), At, 20), new(At, At.AddDays(14), 21), state, outcome, "Measured.",
            [new(MemberFigures.Overrides, "Owner overrides", "per 100 decisions", true, 5, 20, 8, 20, [4, 6], 2, movement)],
            [new("platform", At.AddDays(3), "Platform 1.2", null, false)], At.AddDays(14));
}
