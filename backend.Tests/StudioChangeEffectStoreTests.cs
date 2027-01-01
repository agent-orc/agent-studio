using AgentStudio.DecisionRecords;
using AgentStudio.Registry;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

// clock-independent: fixed timestamps only order the stored changes and effect windows.

/// <summary>AGT-4978: the effect kept on a change record, and where the magazine shows it.</summary>
public sealed class StudioChangeEffectStoreTests : IDisposable
{
    private static readonly DateTime At = new(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc);
    private readonly string _root = Directory.CreateTempSubdirectory("studio-effects-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void A_closed_effect_is_final_and_the_magazine_reports_it_in_the_period_its_window_closed()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["TaskRepository"] = Path.Combine(_root, "studio") }).Build();
        var store = new StudioDecisionStore(config, new ProjectRegistry(config, NullLogger<ProjectRegistry>.Instance));
        store.KeepVersion(StudioVersionKinds.Prompt, "brief-check", "v1", At.AddDays(-20), "Check the brief.");
        store.KeepVersion(StudioVersionKinds.Prompt, "brief-check", "v2", At, "Check the brief twice.",
            actor: StudioChangeActor.From("human:owner"));
        var decision = Assert.Single(store.ChangeHistory(StudioVersionKinds.Prompt, "brief-check")).DecisionId;

        Assert.True(store.KeepEffect(Effect(decision, StudioChangeEffectStates.Measuring, null, At.AddDays(5), 6)));
        var measuring = Assert.Single(store.TeamChangeStories(null, At.AddDays(-1), At.AddDays(1)));
        Assert.Equal("One new version. Effect: measuring, 6 affected runs so far.", measuring.Summary());

        var closed = Effect(decision, StudioChangeEffectStates.Closed, StudioChangeOutcomes.Better, At.AddDays(16), 24);
        Assert.True(store.KeepEffect(closed));
        // A later computation never replaces a closed window.
        Assert.False(store.KeepEffect(Effect(decision, StudioChangeEffectStates.Measuring, null, At.AddDays(20), 30)));
        Assert.Equal((StudioChangeEffectStates.Closed, StudioChangeOutcomes.Better, 24),
            (store.Effect(decision)!.State, store.Effect(decision)!.Outcome, store.Effect(decision)!.After.Runs));
        Assert.Equal(StudioChangeOutcomes.Better, store.ChangeHistory(StudioVersionKinds.Prompt, "brief-check")[0].Effect?.Outcome);

        // The issue of the week the window closed lists the change made two weeks earlier with its outcome.
        var story = Assert.Single(store.TeamChangeStories(null, At.AddDays(14), At.AddDays(21)));
        Assert.Equal((TeamChangeStory.EffectKind, decision), (story.Kind, story.Id));
        Assert.Equal("Effect: better.", story.Summary());
        Assert.StartsWith("Effect of: Change prompt brief-check", story.Title, StringComparison.Ordinal);
        Assert.Empty(store.TeamChangeStories(null, At.AddDays(21), At.AddDays(28)));
    }

    private static StudioChangeEffect Effect(string decision, string state, string? outcome, DateTime end, int runs) =>
        new(decision, At, new("instruction", StudioVersionKinds.Prompt, "brief-check", [], []),
            new(At - (end - At), At, 10), new(At, end, runs), state, outcome, "fixture", [], [], end);
}
