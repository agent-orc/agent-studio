using System.Runtime.InteropServices;
using AgentStudio.Diagnostics;

namespace AgentStudio.TestRuns;

/// <summary>
/// What one card asks the history: does a review commit or a test run contain
/// <paramref name="Anchor"/>, or else one of <paramref name="IntegrationMerges"/>?
/// </summary>
internal sealed record CardAncestryQuery(
    string Anchor,
    IReadOnlyList<string> IntegrationMerges,
    IReadOnlyList<string> ReviewCommits);

/// <summary>Distances per pair of commits that one read answered.</summary>
internal sealed class TestRunDistances
{
    private readonly Dictionary<(string Source, string Target), int?> _pairs = [];

    /// <summary>
    /// Parent edges from <paramref name="source"/> to <paramref name="target"/>,
    /// or null when the source does not contain the target.
    /// </summary>
    public int? Between(string source, string target) => Same(source, target)
        ? 0
        : _pairs.GetValueOrDefault(Pair(source, target));

    internal bool Knows(string source, string target) =>
        Same(source, target) || _pairs.ContainsKey(Pair(source, target));

    internal void Set(string source, string target, int? distance) => _pairs[Pair(source, target)] = distance;

    private static bool Same(string source, string target) =>
        string.Equals(source, target, StringComparison.OrdinalIgnoreCase);

    private static (string, string) Pair(string source, string target) =>
        (source.ToLowerInvariant(), target.ToLowerInvariant());
}

/// <summary>
/// Keeps one small answer per pair of commits. The history behind a full
/// commit id does not change, so an answer stays valid for the process.
/// </summary>
internal sealed class TestRunAncestryCache
{
    // 16 MB together. Test runs ask for every card, review reports only for
    // their own card. Separate shares keep many test runs from evicting the
    // answers of the reports, which need one walk per report to rebuild.
    internal const long ReviewBudgetBytes = 4L * 1024 * 1024;
    internal const long RunBudgetBytes = 12L * 1024 * 1024;

    private readonly ByteBudgetLruCache<PairAnswer> _reviewPairs = new(ReviewBudgetBytes);
    private readonly ByteBudgetLruCache<PairAnswer> _runPairs = new(RunBudgetBytes);
    private long _computations;

    /// <summary>Number of history walks since the start of the process.</summary>
    internal long Computations => Interlocked.Read(ref _computations);

    /// <summary>The pair answers with their counters for the memory monitor (AGT-5414).</summary>
    public IEnumerable<BoundedCacheReading> BoundedCaches()
    {
        yield return Reading("review-ancestry-pairs", _reviewPairs);
        yield return Reading("run-ancestry-pairs", _runPairs);
    }

    /// <summary>
    /// Answers for each card whether its review commits and the test runs
    /// contain it, and for the runs that do not, whether the card contains the
    /// run. Only pairs without a cached answer are computed.
    /// </summary>
    public TestRunDistances Read(
        string repo,
        IEnumerable<string> runCommits,
        IReadOnlyCollection<CardAncestryQuery> cards,
        Func<string, IReadOnlyCollection<string>, IReadOnlyDictionary<string, IReadOnlyList<string>>> readGraph)
    {
        var result = new TestRunDistances();
        var runs = runCommits.Where(IsPresent).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (runs.Length == 0 && cards.All(card => card.ReviewCommits.Count == 0)) return result;

        var view = GitHistoryView.Capture(repo);
        var reviews = new PairReader(_reviewPairs, view, result);
        var runPairs = new PairReader(_runPairs, view, result);
        var openReviews = OpenCards(reviews,
            cards.SelectMany(card => card.ReviewCommits.Where(IsPresent).Select(commit => (commit, card))));
        var openRuns = OpenCards(runPairs, runs.SelectMany(run => cards.Select(card => (run, card))));
        // An open run pair may turn out as not contained, so the one graph read
        // already covers the history behind the card.
        var openAnchors = OpenReversePairs(runPairs, runs, cards).Select(pair => pair.Anchor);
        var tips = openReviews.Keys.Concat(openRuns.Keys).Concat(openAnchors)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (tips.Length == 0) return result;

        var graph = new CommitGraphIndex(readGraph(repo, tips));
        var publish = view is not null && view == GitHistoryView.Capture(repo);
        ComputeCards(reviews, openReviews, graph, publish);
        ComputeCards(runPairs, openRuns, graph, publish);
        ComputeReversePairs(runPairs, OpenReversePairs(runPairs, runs, cards), graph, publish);
        return result;
    }

    /// <summary>Cards by source commit for which the cached answers do not decide the match.</summary>
    private static Dictionary<string, List<CardAncestryQuery>> OpenCards(
        PairReader pairs, IEnumerable<(string Source, CardAncestryQuery Card)> requests)
    {
        var open = new Dictionary<string, List<CardAncestryQuery>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (source, card) in requests)
        {
            if (!OpenTargets(pairs, source, card).Any()) continue;
            if (!open.TryGetValue(source, out var cards)) open.Add(source, cards = []);
            cards.Add(card);
        }
        return open;
    }

    // The integration merges matter only when the source does not contain the
    // anchor. An open anchor alone is enough: if the walk does not find it, the
    // walk has seen the whole history and also answers the merges.
    private static IEnumerable<string> OpenTargets(PairReader pairs, string source, CardAncestryQuery card)
    {
        if (!pairs.TryRead(source, card.Anchor)) return [card.Anchor];
        return pairs.Result.Between(source, card.Anchor) is null
            ? card.IntegrationMerges.Where(merge => !pairs.TryRead(source, merge))
            : [];
    }

    private void ComputeCards(
        PairReader pairs, Dictionary<string, List<CardAncestryQuery>> open, CommitGraphIndex graph, bool publish)
    {
        foreach (var (source, cards) in open)
        {
            var targets = cards.SelectMany(card => OpenTargets(pairs, source, card)).ToArray();
            // A run of a reviewed commit may already be answered by the review pairs.
            if (targets.Length == 0) continue;
            var distance = Walk(graph, source, targets);
            var store = publish && distance is not null;
            foreach (var card in cards)
            {
                pairs.Add(source, card.Anchor, distance?.Invoke(card.Anchor), store);
                if (pairs.Result.Between(source, card.Anchor) is not null) continue;
                foreach (var merge in card.IntegrationMerges)
                    pairs.Add(source, merge, distance?.Invoke(merge), store);
            }
        }
    }

    /// <summary>Unanswered pairs from a card to a run that contains neither the card nor its merges.</summary>
    private static List<(string Anchor, string Run)> OpenReversePairs(
        PairReader pairs, string[] runs, IReadOnlyCollection<CardAncestryQuery> cards)
    {
        var open = new List<(string, string)>();
        foreach (var run in runs)
            foreach (var card in cards)
                if (pairs.Result.Between(run, card.Anchor) is null
                    && card.IntegrationMerges.All(merge => pairs.Result.Between(run, merge) is null)
                    && !pairs.TryRead(card.Anchor, run))
                    open.Add((card.Anchor, run));
        return open;
    }

    private void ComputeReversePairs(
        PairReader pairs, List<(string Anchor, string Run)> open, CommitGraphIndex graph, bool publish)
    {
        // A path from a card to a run has the same length from either end.
        // Walk from the side with fewer commits: from a few new cards to their
        // ancestors, or from a few runs to their descendants.
        var byAnchor = open.ToLookup(pair => pair.Anchor, pair => pair.Run, StringComparer.OrdinalIgnoreCase);
        var byRun = open.ToLookup(pair => pair.Run, pair => pair.Anchor, StringComparer.OrdinalIgnoreCase);
        var children = byRun.Count < byAnchor.Count;
        foreach (var group in children ? byRun : byAnchor)
        {
            var distance = Walk(graph, group.Key, group, children);
            foreach (var other in group)
            {
                var (anchor, run) = children ? (other, group.Key) : (group.Key, other);
                pairs.Add(anchor, run, distance?.Invoke(other), publish && graph.Contains(anchor));
            }
        }
    }

    /// <summary>One counted walk, or null when Git does not know the start commit.</summary>
    private Func<string, int?>? Walk(
        CommitGraphIndex graph, string start, IEnumerable<string> targets, bool children = false)
    {
        if (!graph.Contains(start)) return null;
        Interlocked.Increment(ref _computations);
        return graph.Walk(start, targets, children);
    }

    private static BoundedCacheReading Reading(string name, ByteBudgetLruCache<PairAnswer> cache) =>
        BoundedCacheReading.Of(nameof(TestRunService), name, cache, "Git (commit graph read and walk)");

    private static bool IsPresent(string commit) => !string.IsNullOrWhiteSpace(commit);

    private sealed record PairAnswer(int? Distance)
    {
        public static readonly PairAnswer NotContained = new((int?)null);
    }

    /// <summary>Reads and writes the answers of one cache under one view of the history.</summary>
    private sealed class PairReader(ByteBudgetLruCache<PairAnswer> cache, string? view, TestRunDistances result)
    {
        // Upper estimate for the string header, dictionary slot with growth
        // reserve, list node, entry and answer. The key text comes on top.
        private const long EntryOverheadBytes = 200;

        private readonly Dictionary<string, string?> _packed = new(StringComparer.Ordinal);

        public TestRunDistances Result => result;

        public bool TryRead(string source, string target)
        {
            if (result.Knows(source, target)) return true;
            if (Key(source, target) is not { } key) return false;
            if (cache.TryGet(key, static _ => true, out var answer))
            {
                result.Set(source, target, answer.Distance);
                return true;
            }
            // History has no cycles: a target that contains the source is not
            // contained in it. One entry answers both directions.
            if (!cache.TryGet(Key(target, source)!, static _ => true, out var opposite) || opposite.Distance is null)
                return false;
            result.Set(source, target, null);
            return true;
        }

        public void Add(string source, string target, int? distance, bool store)
        {
            if (result.Knows(source, target)) return;
            result.Set(source, target, distance);
            if (!store || Key(source, target) is not { } key) return;
            cache.Set(key, distance is null ? PairAnswer.NotContained : new PairAnswer(distance),
                EntryOverheadBytes + 2L * key.Length);
            if (distance is not null) cache.Remove(Key(target, source)!);
        }

        private string? Key(string source, string target) =>
            view is not null && Pack(source) is { } from && Pack(target) is { } to ? view + from + to : null;

        // Commit ids are packed as bytes, which keeps a key at a third of its
        // hex text. Null for a name that is not a full commit id.
        private string? Pack(string commit)
        {
            if (!_packed.TryGetValue(commit, out var packed))
            {
                packed = IsObjectId(commit) ? new string(MemoryMarshal.Cast<byte, char>(Convert.FromHexString(commit))) : null;
                _packed.Add(commit, packed);
            }
            return packed;
        }

        private static bool IsObjectId(string value) => value.Length is 40 or 64 && value.All(char.IsAsciiHexDigit);
    }
}
