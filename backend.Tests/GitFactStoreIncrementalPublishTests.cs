using AgentStudio.TaskServer.Contracts;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-5697: a publish writes only the card rows that differ. The stored set
/// stays complete across partial publishes, failures, other producers, an
/// upgrade from and a rollback to the release that rewrote every row.
/// </summary>
public sealed class GitFactStoreIncrementalPublishTests : IDisposable
{
    private const string Repo = "proj";
    private readonly string _root = AgentStudio.TestSupport.TestTempRoot.Create("git-fact-store-incremental");
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 30, 9, 0, 0, TimeSpan.Zero));

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { /* best-effort */ }
    }

    private string DbPath => Path.Combine(_root, "state", GitFactStoreSchema.FileName);

    [Fact]
    public void Publish_WithOneChangedCardOf500_WritesOneRow()
    {
        var (store, epoch) = OpenStore();
        var cards = Cards(500);
        var first = store.Publish(Publication(epoch, cards));
        Assert.Equal((500, 0), (first.CardRowsWritten, first.CardRowsDeleted));

        cards[250] = cards[250] with { Facts = "{\"V\":1,\"Changed\":true}" };
        var second = store.Publish(Publication(epoch, cards));

        Assert.Equal((1, 0), (second.CardRowsWritten, second.CardRowsDeleted));
        Assert.Equal([$"card-250|{second.Generation}"],
            Query($"SELECT task_key || '|' || generation FROM card_git_facts WHERE generation = {second.Generation}"));
        Assert.Equal(cards, Load(store));

        var third = store.Publish(Publication(epoch, cards));
        Assert.Equal((0, 0), (third.CardRowsWritten, third.CardRowsDeleted));
        Assert.Equal(cards, Load(store));
    }

    [Fact]
    public void Publish_SeesAChangeOfEachColumn()
    {
        var (store, epoch) = OpenStore();
        var card = new CardGitFactRow("a", "sig", null, null);
        store.Publish(Publication(epoch, [card]));
        foreach (var changed in new[]
                 {
                     card with { InputSignature = "sig-2" }, card with { Facts = "" }, card with { ErrorCode = "" },
                     card with { Facts = "x" }, card with { ErrorCode = "x" }, card,
                 })
        {
            Assert.Equal(1, store.Publish(Publication(epoch, [changed])).CardRowsWritten);
            Assert.Equal([changed], Load(store));
        }
    }

    [Fact]
    public void Publish_WithoutARemovedCard_DeletesItsRowAndLeavesTheOthersUnchanged()
    {
        var (store, epoch) = OpenStore();
        var cards = Cards(5);
        store.Publish(Publication(epoch, cards));
        var before = RawRows();

        cards.RemoveAt(2);
        var result = store.Publish(Publication(epoch, cards));

        Assert.Equal((0, 1), (result.CardRowsWritten, result.CardRowsDeleted));
        Assert.Equal(before.Where(row => !row.StartsWith("card-002|", StringComparison.Ordinal)), RawRows());
    }

    [Fact]
    public void LoadCurrent_AfterSeveralPartialPublishes_EqualsOneFullPublish()
    {
        var (store, epoch) = OpenStore();
        var cards = Cards(20);
        store.Publish(Publication(epoch, cards));
        cards[3] = cards[3] with { Facts = null, ErrorCode = CardGitFactsCodec.UnavailableCode };
        store.Publish(Publication(epoch, cards));
        cards.RemoveAt(7);
        cards.Add(new CardGitFactRow("card-new", "sig-new", "{\"V\":1}", null));
        store.Publish(Publication(epoch, cards));
        cards[0] = cards[0] with { InputSignature = "sig-moved" };
        var last = store.Publish(Publication(epoch, cards));

        var full = NewStore(Path.Combine(_root, "full", GitFactStoreSchema.FileName));
        full.Publish(Publication(full.AcquireProducerEpoch(Repo, "p"), cards));

        var reopened = NewStore();
        Assert.Equal("opened", reopened.Open());
        Assert.Equal(last.Generation, reopened.LoadCurrent(Repo)!.Generation.Generation);
        Assert.Equal(Load(full), Load(reopened));
        Assert.Equal(cards.Count, Load(reopened).Count);
    }

    [Fact]
    public void Publish_FirstOfAProcess_WritesOnlyTheDifferenceToTheStoredRows()
    {
        var (store, epoch) = OpenStore();
        var cards = Cards(10);
        store.Publish(Publication(epoch, cards));

        var restarted = NewStore();
        var nextEpoch = restarted.AcquireProducerEpoch(Repo, "producer-restart");
        cards[1] = cards[1] with { Facts = "{\"V\":1,\"Changed\":true}" };
        cards.RemoveAt(9);
        var result = restarted.Publish(Publication(nextEpoch, cards));

        Assert.Equal((1, 1), (result.CardRowsWritten, result.CardRowsDeleted));
        Assert.Equal(cards, Load(restarted));
    }

    [Fact]
    public void Publish_AfterOneThatFailedBeforeTheCommit_StoresTheCompleteSet()
    {
        var (store, epoch) = OpenStore();
        var cards = Cards(10);
        store.Publish(Publication(epoch, cards));
        var before = Load(store);

        cards[4] = cards[4] with { Facts = "{\"V\":1,\"Changed\":true}" };
        cards.RemoveAt(8);
        cards.Add(new CardGitFactRow("card-new", "sig-new", null, null));
        Assert.Throws<InvalidOperationException>(() => store.Publish(Publication(epoch, cards),
            beforeCommit: () => throw new InvalidOperationException("failed before commit")));
        Assert.Equal(before, Load(store));

        var result = store.Publish(Publication(epoch, cards));
        Assert.Equal((2, 1), (result.CardRowsWritten, result.CardRowsDeleted));
        Assert.Equal(cards, Load(store));
    }

    [Fact]
    public void Publish_AfterAnotherProducerWrote_DoesNotTrustTheKeptHashes()
    {
        var (first, epoch) = OpenStore();
        var cards = Cards(3);
        first.Publish(Publication(epoch, cards));
        var second = NewStore();
        var newer = second.AcquireProducerEpoch(Repo, "producer-newer");
        second.Publish(Publication(newer, [cards[0] with { Facts = "other" }]));
        Assert.Equal(GitFactPublishOutcome.RejectedStaleEpoch, first.Publish(Publication(epoch, cards)).Outcome);

        var latest = first.AcquireProducerEpoch(Repo, "producer-first-again");
        Assert.Equal(3, first.Publish(Publication(latest, cards)).CardRowsWritten);
        Assert.Equal(cards, Load(first));

        // Without a rejection in between, the raised generation alone tells it.
        second.Publish(Publication(second.AcquireProducerEpoch(Repo, "producer-newer"), [cards[0]]));
        Assert.Equal(2, first.Publish(Publication(
            first.AcquireProducerEpoch(Repo, "producer-first-again"), cards)).CardRowsWritten);
        Assert.Equal(cards, Load(first));
    }

    [Fact]
    public void PreviousRelease_FindsNoCurrentGenerationInAnIncrementalStore()
    {
        var (store, epoch) = OpenStore();
        var cards = Cards(5);
        store.Publish(Publication(epoch, cards));
        cards[0] = cards[0] with { Facts = "changed" };
        var last = store.Publish(Publication(epoch, cards));

        Assert.Empty(Query(PreviousGenerationQuery));
        Assert.Empty(Query(PreviousRowQuery($"({PreviousGenerationQuery})")));
        // The reason for the separate state: this row query alone restores one of five cards.
        Assert.Single(Query(PreviousRowQuery(last.Generation.ToString())));
    }

    [Fact]
    public void StoreOfThePreviousRelease_IsReadCompletelyAndContinuedIncrementally()
    {
        var (store, epoch) = OpenStore();
        var cards = Cards(5);
        PublishAsPreviousRelease(epoch, cards);

        Assert.Equal(cards, Load(store));
        Assert.Equal(1, store.LoadCurrent(Repo)!.Generation.Generation);
        cards[2] = cards[2] with { Facts = "changed" };
        Assert.Equal(1, store.Publish(Publication(epoch, cards)).CardRowsWritten);
        Assert.Equal(cards, Load(store));
        Assert.Empty(Query(PreviousGenerationQuery));
    }

    [Fact]
    public void ReturnFromARollback_ReadsTheGenerationThePreviousReleaseWroteLast()
    {
        var (store, epoch) = OpenStore();
        var at = _clock.GetUtcNow().UtcDateTime;
        store.Publish(Publication(epoch, Cards(5)));
        // The previous release supersedes only its own state, so both states are live.
        var rolledBack = Cards(3);
        PublishAsPreviousRelease(epoch, rolledBack);
        Assert.Equal(2, Query("SELECT state FROM git_ref_generations WHERE state <> 'superseded'").Count);

        var returned = NewStore();
        Assert.Equal("opened", returned.Open());
        Assert.Equal(2, returned.LoadCurrent(Repo)!.Generation.Generation);
        Assert.Equal(rolledBack, Load(returned));
        var entry = new TaskFileHistoryEntry(new string('a', 40), at, 2, "accept", "review", "agent", null);
        returned.WritePathHistory(new GitPathHistoryFact(Repo, TaskFileSources.Workspace, "/jobs/a", "status.md",
            [entry], []));
        Assert.NotNull(returned.ReadPathHistory(Repo, TaskFileSources.Workspace, "status.md", "/jobs/a"));

        returned.Publish(Publication(returned.AcquireProducerEpoch(Repo, "p"), rolledBack));
        Assert.Single(Query("SELECT state FROM git_ref_generations WHERE state <> 'superseded'"));
        Assert.Null(returned.ReadPathHistory(Repo, TaskFileSources.Workspace, "status.md", "/jobs/a"));
    }

    // The two restore queries of the release before AGT-5697 (df4b3c477).
    private const string PreviousGenerationQuery =
        "SELECT generation FROM git_ref_generations WHERE repo_id = 'proj' AND state = 'current' ORDER BY generation DESC LIMIT 1";

    private static string PreviousRowQuery(string generation)
        => $"SELECT task_key FROM card_git_facts WHERE repo_id = 'proj' AND generation = {generation}";

    /// <summary>The generation and card statements of the release before AGT-5697.</summary>
    private void PublishAsPreviousRelease(long epoch, IReadOnlyList<CardGitFactRow> cards)
    {
        using var connection = new SqliteConnection($"Data Source={DbPath};Pooling=False");
        connection.Open();
        using var transaction = connection.BeginTransaction();
        void Run(string sql, params (string Name, object? Value)[] parameters)
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = sql;
            foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
            command.ExecuteNonQuery();
        }
        const string newest = "(SELECT MAX(generation) FROM git_ref_generations WHERE repo_id = 'proj')";
        Run("UPDATE git_ref_generations SET state = 'superseded' WHERE repo_id = 'proj' AND state = 'current'");
        Run($"""
            INSERT INTO git_ref_generations (repo_id, generation, ref_object_ids, ref_fingerprint, config_generation,
              settings_version, task_input_signature, input_version, producer_id, producer_epoch, published_at, state)
            VALUES ('proj', 1 + COALESCE({newest}, 0), '{"{}"}', 'f', 0, '', 't', 'i', 'p', $epoch, 0, 'current')
            """, ("$epoch", epoch));
        Run("DELETE FROM card_git_facts WHERE repo_id = 'proj'");
        foreach (var card in cards)
            Run($"""
                INSERT INTO card_git_facts (repo_id, task_key, input_signature, generation, facts, error_code)
                VALUES ('proj', $key, $signature, {newest}, $facts, $error)
                """, ("$key", card.TaskKey), ("$signature", card.InputSignature), ("$facts", card.Facts),
                ("$error", card.ErrorCode));
        transaction.Commit();
    }

    private (GitFactStore Store, long Epoch) OpenStore()
    {
        var store = NewStore();
        store.Open();
        return (store, store.AcquireProducerEpoch(Repo, "producer-test"));
    }

    private GitFactStore NewStore(string? path = null) => new(path ?? DbPath, NullLogger.Instance, _clock);

    private static List<CardGitFactRow> Cards(int count) => Enumerable.Range(0, count)
        .Select(i => new CardGitFactRow($"card-{i:D3}", $"sig-{i}", $"{{\"V\":1,\"I\":{i}}}", null)).ToList();

    private GitFactPublication Publication(long epoch, IReadOnlyList<CardGitFactRow> cards)
        => new(new GitRepositoryFacts(Repo, "/repo", "/jobs", null, 1),
            new GitRefGenerationDraft(new Dictionary<string, string>(), "f", 1, "", "tasks", "input", "producer-test",
                epoch, _clock.GetUtcNow()), cards.ToArray());

    private static List<CardGitFactRow> Load(GitFactStore store)
        => store.LoadCurrent(Repo)!.Cards.OrderBy(card => card.TaskKey, StringComparer.Ordinal).ToList();

    private List<string> RawRows() => Query("""
        SELECT task_key || '|' || input_signature || '|' || generation || '|' || COALESCE(facts, '-') || '|'
          || COALESCE(error_code, '-') FROM card_git_facts ORDER BY task_key
        """);

    private List<string> Query(string sql)
    {
        using var connection = new SqliteConnection($"Data Source={DbPath};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        var rows = new List<string>();
        while (reader.Read()) rows.Add(reader.GetString(0));
        return rows;
    }
}
