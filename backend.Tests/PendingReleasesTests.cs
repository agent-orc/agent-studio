using AgentStudio.Operator;
using AgentStudio.Shared;
using AgentStudio.Tasks;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5389: one Needs-you item per finished card whose missing release holds back open cards.</summary>
public sealed class PendingReleasesTests
{
    private static readonly DateTime Now = new(2026, 12, 27, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void One_waiting_card_gives_one_item_that_names_both_cards()
    {
        var fact = Assert.Single(Find(Finished("AGT-5274") with { Title = "Store layout", Summary = "Moves the store." },
            Waiting("AGT-5300", "AGT-5274") with { Title = "Use the store" }));

        Assert.Equal(OperatorDecisionTypes.ReleasePending, fact.Type);
        Assert.StartsWith("release.pending|studio|AGT-5274|", fact.Key);
        Assert.Equal(("AGT-5274", "Store layout"), (fact.CardKey, fact.Title));
        Assert.Equal("AGT-5274 is finished but not released. 1 card waits for its release, 1 in Ready.", fact.Reason);
        var release = fact.PendingRelease!;
        Assert.Equal(("AGT-5274", "Moves the store."), (release.JobId, release.Summary));
        Assert.Equal((1, 1, 1), (release.WaitingCount, release.FreedCount, release.ReadyCount));
        var waiting = Assert.Single(release.WaitingCards);
        Assert.Equal(("AGT-5300", "Use the store", TaskStates.Ready, true), (waiting.Key, waiting.Title, waiting.State, waiting.Freed));
    }

    [Fact]
    public void Three_waiting_cards_give_one_item_with_the_ready_count_and_the_longest_wait()
    {
        var fact = Assert.Single(Find(Finished("AGT-1", Now.AddHours(-10)),
            Waiting("AGT-2", "AGT-1") with { EnteredLaneAt = Now.AddHours(-30) },
            Waiting("AGT-3", "AGT-1") with { EnteredLaneAt = Now.AddHours(-2) },
            Waiting("AGT-4", "AGT-1") with { State = TaskStates.Backlog, EnteredLaneAt = Now.AddHours(-90) }));

        var release = fact.PendingRelease!;
        Assert.Equal((3, 3, 2), (release.WaitingCount, release.FreedCount, release.ReadyCount));
        Assert.Equal(["AGT-2", "AGT-3", "AGT-4"], release.WaitingCards.Select(card => card.Key));
        // A card cannot wait for the release before the work it waits for is finished.
        Assert.Equal([Now.AddHours(-10), Now.AddHours(-2), Now.AddHours(-10)], release.WaitingCards.Select(card => card.WaitingSince));
        Assert.Equal(Now.AddHours(-10), fact.ObservedAtUtc);
    }

    [Fact]
    public void Released_unfinished_and_no_longer_awaited_cards_give_no_item()
    {
        Assert.Empty(Find(Finished("AGT-1") with { Released = true }, Waiting("AGT-2", "AGT-1")));
        Assert.Empty(Find(Card("AGT-1", TaskStates.HumanReview, Now), Waiting("AGT-2", "AGT-1")));
        Assert.Empty(Find(Finished("AGT-1"), Waiting("AGT-2", "AGT-1") with { State = TaskStates.Completed },
            Waiting("AGT-3", "AGT-1") with { State = TaskStates.Archive }));
        Assert.Empty(Find(Finished("AGT-1"), Card("AGT-2", TaskStates.Ready, Now) with
            { References = new() { DependsOn = [new("AGT-1")] } }));
    }

    [Fact]
    public void An_archived_card_gives_an_item_dated_from_its_completion()
    {
        var archived = Card("AGT-1", TaskStates.Archive, Now.AddHours(-1));
        var waiting = Waiting("AGT-2", "AGT-1") with { EnteredLaneAt = Now.AddHours(-90) };

        var dated = Assert.Single(Find([archived, waiting], _ => Now.AddHours(-50)));
        Assert.Equal(Now.AddHours(-50), dated.ObservedAtUtc);
        // No recorded completion: the archive time is the latest it can have been.
        Assert.Equal(Now.AddHours(-1), Assert.Single(Find([archived, waiting], _ => null)).ObservedAtUtc);
    }

    [Fact]
    public void A_card_that_also_waits_for_unfinished_work_does_not_ask_for_the_release()
        => Assert.Empty(Find(Finished("AGT-1"), Card("AGT-3", TaskStates.Progress, Now), Waiting("AGT-2", "AGT-1", "AGT-3")));

    [Fact]
    public void A_card_behind_two_missing_releases_appears_on_both_and_is_freed_by_neither_alone()
    {
        var facts = Find(Finished("AGT-1"), Finished("AGT-2"), Waiting("AGT-3", "AGT-1", "AGT-2"), Waiting("AGT-4", "AGT-1"));

        Assert.Equal(["AGT-1", "AGT-2"], facts.Select(fact => fact.CardKey));
        Assert.Equal((2, 1), (facts[0].PendingRelease!.WaitingCount, facts[0].PendingRelease!.FreedCount));
        Assert.Equal((1, 0), (facts[1].PendingRelease!.WaitingCount, facts[1].PendingRelease!.FreedCount));
    }

    [Fact]
    public void The_list_drops_the_item_as_soon_as_the_card_is_released_reopened_or_no_longer_awaited()
    {
        var archived = Card("AGT-1", TaskStates.Archive, Now);
        var waiting = Waiting("AGT-2", "AGT-1");
        var fact = Assert.Single(Find(archived, waiting));

        var item = Assert.Single(Attention(fact, archived, waiting));
        Assert.True(item.IsDecision);
        Assert.Equal(1, item.PendingRelease!.WaitingCount);
        Assert.Empty(Attention(fact, archived with { Released = true }, waiting));
        Assert.Empty(Attention(fact, archived with { State = TaskStates.Progress }, waiting));
        Assert.Empty(Attention(fact, archived, waiting with { State = TaskStates.Completed }));
        Assert.Empty(Attention(fact, archived, waiting with { References = new() }));
    }

    [Fact]
    public void A_scoped_reader_sees_only_waiting_cards_of_its_projects_and_the_full_counts()
    {
        var fact = Assert.Single(Find(Finished("AGT-1"), Waiting("AGT-2", "AGT-1"),
            Waiting("SHOP-7", "AGT-1") with { ProjectName = "shop" }));
        var scoped = new OperatorDecisionReader(false, project => project == "studio");

        var item = Assert.Single(OperatorAttention.Project([fact], scoped).Items);

        Assert.Equal(["AGT-2"], item.PendingRelease!.WaitingCards.Select(card => card.Key));
        Assert.Equal(2, item.PendingRelease.WaitingCount);
        Assert.DoesNotContain("SHOP-7", System.Text.Json.JsonSerializer.Serialize(item));
    }

    [Fact]
    public void The_occurrence_keeps_its_id_while_the_waiting_cards_change_and_gets_a_new_one_after_another_completion()
    {
        TaskInfo[] cards = [Finished("AGT-1"), Waiting("AGT-2", "AGT-1")];
        string Id(IReadOnlyList<TaskInfo> input, DateTime completed) => Assert.Single(Find(input, _ => completed)).Key;

        Assert.Equal(Id(cards, Now), Id([.. cards, Waiting("AGT-3", "AGT-1")], Now));
        Assert.NotEqual(Id(cards, Now), Id(cards, Now.AddHours(1)));
    }

    [Fact]
    public void The_source_reads_an_archived_completion_once_and_reports_nothing_before_a_board_exists()
    {
        TaskInfo[] cards = [Card("AGT-1", TaskStates.Archive, Now), Waiting("AGT-2", "AGT-1")];
        var references = TaskReferenceIndex.Build(cards);
        TaskIndexPublication? board = null;
        var reads = 0;
        var source = new PendingReleaseFactSource(() => board, _ => new Dictionary<string, TaskIntegrationStatus>(), _ => null,
            _ => { reads++; return Now.AddHours(-5); });
        Assert.Null(source.Collect(Now));

        board = new([cards[1]], [cards[0]], references, references, 1);

        Assert.Equal("AGT-1", Assert.Single(source.Collect(Now)!).CardKey);
        Assert.Single(source.Collect(Now)!);
        Assert.Equal(1, reads);
    }

    private static IReadOnlyList<OperatorAttentionItem> Attention(OperatorDecisionFact fact, params TaskInfo[] cards)
        => OperatorAttention.Project([fact], OperatorDecisionReader.Everything,
            board: new OperatorAttentionBoard(cards, _ => null, _ => null, resolve: TaskReferenceIndex.Build(cards).Resolve)).Items;

    private static IReadOnlyList<OperatorDecisionFact> Find(params TaskInfo[] cards) => Find(cards, card => card.EnteredLaneAt);

    private static IReadOnlyList<OperatorDecisionFact> Find(IReadOnlyList<TaskInfo> cards, Func<TaskInfo, DateTime?> completedAt)
    {
        var references = TaskReferenceIndex.Build(cards);
        return PendingReleases.Find(cards, card => references.EvaluateWaitsOn(card), references.Resolve, completedAt);
    }

    private static TaskInfo Finished(string key, DateTime? completed = null) => Card(key, TaskStates.Completed, completed ?? Now.AddHours(-20));

    private static TaskInfo Waiting(string key, params string[] gates) => Card(key, TaskStates.Ready, Now.AddHours(-10)) with
    {
        References = new() { DependsOn = gates.Select(gate => new TaskDependencyReference(gate, true)).ToList() },
    };

    private static TaskInfo Card(string key, string state, DateTime enteredLaneAt) => new()
    {
        Id = key, Key = key, TaskKey = key, Title = key, ProjectName = "studio", State = state, EnteredLaneAt = enteredLaneAt,
    };
}
