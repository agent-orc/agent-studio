using Xunit;

namespace AgentStudio.Tests;

public sealed class TestRunAncestryCacheTests : IDisposable
{
    private readonly string _repo = AgentStudio.TestSupport.TestTempRoot.Create("test-run-ancestry");
    private readonly TestRunAncestryCache _cache = new();
    private int _graphReads;

    public TestRunAncestryCacheTests()
    {
        // The cache reads only the refs from the directory; the graph is synthetic.
        Directory.CreateDirectory(Path.Combine(_repo, ".git"));
    }

    public void Dispose() => Directory.Delete(_repo, recursive: true);

    [Fact]
    public void PairAnswers_EqualTheFullMaps_OnAHistoryWithMerges()
    {
        var graph = MergedHistory(30);
        var commits = graph.Keys.ToArray();
        var cards = commits.Select(commit => new CardAncestryQuery(commit, [], commits)).ToArray();

        var reviews = Read(graph, [], cards);
        var runs = new TestRunAncestryCache().Read(_repo, commits, cards, (_, _) => graph);
        // One run per read, so the reverse pairs are walked from the run through child edges.
        var single = commits.ToDictionary(run => run, run => new TestRunAncestryCache().Read(_repo, [run], cards, (_, _) => graph));

        var contained = 0;
        foreach (var source in commits)
        {
            var map = FullMap(graph, source);
            foreach (var target in commits)
            {
                int? expected = map.TryGetValue(target, out var distance) ? distance : null;
                Assert.Equal(expected, reviews.Between(source, target));
                Assert.Equal(expected, runs.Between(source, target));
                Assert.Equal(expected, single[source].Between(source, target));
                Assert.Equal(expected, single[target].Between(source, target));
                if (expected is not null) contained++;
            }
        }
        Assert.InRange(contained, commits.Length + 1, commits.Length * commits.Length / 2);
    }

    [Fact]
    public void NotContainedPair_IsAnsweredFromTheCache()
    {
        var graph = MergedHistory(20);
        var card = new CardAncestryQuery(Id(9), [], [Id(3)]);

        Assert.Null(Read(graph, [], card).Between(Id(3), Id(9)));
        Assert.Equal((1L, 1), (_cache.Computations, _graphReads));

        Assert.Null(Read(graph, [], card).Between(Id(3), Id(9)));
        Assert.Equal((1L, 1), (_cache.Computations, _graphReads));
    }

    [Fact]
    public void NewRun_ComputesOnlyPairsOfThisRun()
    {
        var graph = MergedHistory(40);
        var cards = Enumerable.Range(5, 20).Select(index => new CardAncestryQuery(Id(index), [], [])).ToArray();
        Read(graph, [Id(12)], cards);
        // One walk to the ancestors of the run and one to its descendants.
        Assert.Equal(2, _cache.Computations);

        Read(graph, [Id(12), Id(18)], cards);
        Assert.Equal(4, _cache.Computations);

        Read(graph, [Id(18)], cards);
        Assert.Equal(4, _cache.Computations);
    }

    [Fact]
    public void RunOfAReviewedCommit_SharesTheWalkOfTheReview()
    {
        var graph = MergedHistory(20);
        var card = new CardAncestryQuery(Id(4), [], [Id(8)]);

        Assert.NotNull(Read(graph, [Id(8)], card).Between(Id(8), Id(4)));
        Assert.Equal(1, _cache.Computations);

        Assert.NotNull(Read(graph, [Id(8)], card).Between(Id(8), Id(4)));
        Assert.Equal((1L, 1), (_cache.Computations, _graphReads));
    }

    [Fact]
    public void IntegrationMerge_IsAnsweredWhenTheAnchorIsNotContained()
    {
        var graph = MergedHistory(20);
        var missing = Id(999_999);
        var card = new CardAncestryQuery(missing, [Id(4)], [Id(8)]);

        var expected = FullMap(graph, Id(8))[Id(4)];
        Assert.Equal(expected, Read(graph, [], card).Between(Id(8), Id(4)));
        Assert.Equal(1, _cache.Computations);

        // A merge that appears later needs its own answer although the anchor is known.
        var later = card with { IntegrationMerges = [Id(4), Id(2)] };
        var second = Read(graph, [], later);
        Assert.Equal(expected, second.Between(Id(8), Id(4)));
        Assert.Equal(FullMap(graph, Id(8))[Id(2)], second.Between(Id(8), Id(2)));
        Assert.Equal(2, _cache.Computations);
    }

    [Fact]
    public void UnknownCommit_IsAskedAgain_WithoutAWalk()
    {
        var graph = MergedHistory(20);
        var card = new CardAncestryQuery(Id(4), [], [Id(19)]);
        Assert.Null(Read(new Dictionary<string, IReadOnlyList<string>>(), [], card).Between(Id(19), Id(4)));
        Assert.Equal(0, _cache.Computations);

        // The commit arrives with a later fetch.
        Assert.NotNull(Read(graph, [], card).Between(Id(19), Id(4)));
        Assert.Equal(1, _cache.Computations);
    }

    [Theory]
    [InlineData("shallow")]
    [InlineData("info/grafts")]
    [InlineData("reftable/tables.list")]
    public void UntrackedHistoryView_StaysUncached(string marker)
    {
        var path = Path.Combine(_repo, ".git", marker);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "");
        var graph = MergedHistory(20);
        var card = new CardAncestryQuery(Id(4), [], [Id(8)]);

        Read(graph, [], card);
        Read(graph, [], card);

        Assert.Equal(2, _cache.Computations);
        Assert.All(_cache.BoundedCaches(), reading => Assert.Equal(0, reading.Entries));
    }

    [Fact]
    public void KnownPairs_AreNotWalkedAgain_OnALargeBoard()
    {
        const int cardCount = 2_000;
        var graph = MergedHistory(9_400);
        Assert.InRange(graph.Count, 13_000, 14_000);
        int[] offsets = [1, 0, -2];
        var cards = Enumerable.Range(0, cardCount).Select(card => new CardAncestryQuery(Id(7_000 + card), [],
            offsets.Take(card < 1_000 ? 3 : 2).Select(offset => Id(7_000 + card + offset)).ToArray())).ToArray();
        Assert.Equal(5_000, cards.Sum(card => card.ReviewCommits.Count));

        Read(graph, [], cards);
        // One walk per distinct review commit: neighbouring cards share most of them.
        Assert.Equal((2_003L, 1), (_cache.Computations, _graphReads));

        Read(graph, [], cards);
        WritePackedRefs($"{Id(1)} refs/heads/develop");
        Read(graph, [], cards);
        Assert.Equal((2_003L, 1), (_cache.Computations, _graphReads));

        cards[7] = cards[7] with { ReviewCommits = [.. cards[7].ReviewCommits, Id(9_300)] };
        Assert.NotNull(Read(graph, [], cards).Between(Id(9_300), cards[7].Anchor));
        Assert.Equal((2_004L, 2), (_cache.Computations, _graphReads));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NewReplaceRef_ComputesThePairAgain(bool packed)
    {
        var graph = MergedHistory(20);
        var card = new CardAncestryQuery(Id(4), [], [Id(8)]);
        WritePackedRefs($"{Id(1)} refs/heads/develop");
        Assert.NotNull(Read(graph, [], card).Between(Id(8), Id(4)));

        var replaceRef = $"refs/replace/{Id(8)}";
        var loose = Path.Combine(_repo, ".git", replaceRef);
        if (packed) WritePackedRefs($"{Id(1)} refs/heads/develop", $"{Id(0)} {replaceRef}");
        else
        {
            Directory.CreateDirectory(Path.GetDirectoryName(loose)!);
            File.WriteAllText(loose, Id(0) + "\n");
        }
        graph[Id(8)] = [];
        Assert.Null(Read(graph, [], card).Between(Id(8), Id(4)));
        Assert.Equal(2, _cache.Computations);

        // Packing the same replace ref does not change the history.
        WritePackedRefs($"{Id(2)} refs/heads/develop", $"{Id(0)} {replaceRef}");
        if (!packed) File.Delete(loose);
        Assert.Null(Read(graph, [], card).Between(Id(8), Id(4)));
        Assert.Equal(2, _cache.Computations);
    }

    private void WritePackedRefs(params string[] refs) => File.WriteAllLines(
        Path.Combine(_repo, ".git", "packed-refs"), ["# pack-refs with: peeled fully-peeled sorted ", .. refs]);

    private TestRunDistances Read(
        IReadOnlyDictionary<string, IReadOnlyList<string>> graph, string[] runs, params CardAncestryQuery[] cards) =>
        _cache.Read(_repo, runs, cards, (_, _) =>
        {
            _graphReads++;
            return graph;
        });

    private static string Id(int index) => (index + 1).ToString("x40");

    /// <summary>Main line with a side branch of two commits that merges back every fifth commit, and one open branch.</summary>
    private static Dictionary<string, IReadOnlyList<string>> MergedHistory(int count)
    {
        var graph = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase) { [Id(0)] = [] };
        for (var index = 1; index < count; index++)
        {
            var merge = index % 5 == 4 && index > 4;
            if (merge)
            {
                graph[Id(100_000 + index)] = [Id(index - 4)];
                graph[Id(200_000 + index)] = [Id(100_000 + index)];
            }
            graph[Id(index)] = merge ? [Id(index - 1), Id(200_000 + index)] : [Id(index - 1)];
        }
        graph[Id(300_000)] = [Id(count / 2)];
        return graph;
    }

    /// <summary>The map computation the pair answers replaced (AGT-4950), kept as the reference.</summary>
    private static Dictionary<string, int> FullMap(
        IReadOnlyDictionary<string, IReadOnlyList<string>> graph, string start)
    {
        var distances = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { [start] = 0 };
        var queue = new Queue<string>();
        queue.Enqueue(start);
        while (queue.TryDequeue(out var current))
        {
            if (!graph.TryGetValue(current, out var parents)) continue;
            foreach (var parent in parents)
                if (distances.TryAdd(parent, distances[current] + 1)) queue.Enqueue(parent);
        }
        return distances;
    }
}
