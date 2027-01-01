using System.Text.Json;
using AgentStudio.Git;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-4799: the Git fact catalog of a repository only grew. Its commits,
/// ranges, manifests and in-memory diff objects now keep the least recently
/// used entries within a byte budget; an evicted commit or range is read from
/// the fact store again with the same content, and a store miss is remembered
/// until the producer adds the fact.
/// </summary>
public sealed class GitFactCatalogBoundTests : IDisposable
{
    private const string Repo = "proj";
    private readonly string _root = AgentStudio.TestSupport.TestTempRoot.Create("git-fact-catalog");
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 7, 9, 0, 0, TimeSpan.Zero));

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { /* best-effort */ }
    }

    [Fact]
    public void Batch_reads_cross_the_chunk_boundary_and_keep_repository_and_full_SHA_matching()
    {
        var commits = Enumerable.Range(0, 520).Select(Commit).ToList();
        var store = StoreWith(commits, new Dictionary<string, IReadOnlyList<string>>());
        var shas = commits.Select(commit => commit.Sha.ToUpperInvariant()).ToArray();

        var read = store.ReadCommits(Repo, shas).ToDictionary(commit => commit.Sha);

        Assert.Equal(commits.Count, read.Count);
        foreach (var commit in commits) Assert.Equal(Json(commit), Json(read[commit.Sha]));
        Assert.Empty(store.ReadCommits("another", shas));
        Assert.Empty(store.ReadCommits(Repo, [shas[0][..12]]));
    }

    [Fact]
    public void Known_commit_prefix_must_stay_unique_even_after_eviction()
    {
        var catalog = new GitRepositoryFactCatalog(_ => throw new InvalidOperationException("Unexpected fact read"),
            limits: Limits(commitBytes: 1));
        var first = Commit(0xab0);
        var other = Commit(0xab1);
        var prefix = first.Sha[..7].ToUpperInvariant();
        catalog.AddCommit(first);
        Assert.True(catalog.HasCommit(prefix));
        catalog.AddAbbreviation(prefix, first.Sha);
        catalog.AddCommit(other);
        Assert.False(catalog.HasCommit(prefix));
        Assert.Null(catalog.Commit(prefix));
        Assert.True(catalog.HasCommit(first.Sha.ToUpperInvariant()));
        Assert.True(catalog.HasCommit(other.Sha[..12]));
        Assert.False(catalog.HasCommit(Sha(0xab2)));
        Assert.Equal(0, catalog.CommitCount);
    }

    [Fact]
    public void Commits_stay_within_the_budget_and_an_evicted_commit_reads_back_from_the_store()
    {
        var commits = Enumerable.Range(0, 40).Select(Commit).ToList();
        var store = StoreWith(commits, new Dictionary<string, IReadOnlyList<string>>());
        var budget = 6 * GitRepositoryFactCatalog.EstimatedBytes(commits[0]);
        var reads = 0;
        var catalog = new GitRepositoryFactCatalog(
            sha => { reads++; return store.ReadCommit(Repo, sha); },
            key => store.ReadRange(Repo, key),
            Limits(commitBytes: budget));

        foreach (var commit in commits) catalog.AddCommit(commit);

        var usage = Usage(catalog, "commits");
        Assert.True(usage.Bytes <= budget, $"{usage.Bytes} bytes over a {budget} byte budget.");
        Assert.InRange(usage.Entries, 1, 6);
        Assert.Equal(0, reads);

        // The first commit left memory: the lookup reads the store once, then hits.
        Assert.Equal(Json(commits[0]), Json(catalog.Commit(commits[0].Sha)));
        Assert.Equal(1, reads);
        Assert.Equal(Json(commits[0]), Json(catalog.Commit(commits[0].Sha.ToUpperInvariant())));
        Assert.Equal(1, reads);
        Assert.True(Usage(catalog, "commits").Bytes <= budget);

        // An abbreviation of an evicted commit resolves through the store too.
        Assert.Equal(commits[1].Sha, catalog.Commit(commits[1].Sha[..12])!.Sha);
        Assert.Equal(commits[1].Sha, catalog.Commit(commits[1].Sha[..12])!.Sha);
        Assert.Equal(2, reads);
    }

    [Fact]
    public void Ranges_stay_within_the_budget_and_an_evicted_range_reads_back_from_the_store()
    {
        var ranges = Enumerable.Range(0, 30).ToDictionary(
            index => GitCommitRangeKeys.Sha(Sha(1000 + index), Sha(2000 + index)),
            index => (IReadOnlyList<string>)Enumerable.Range(0, 20).Select(item => Sha(index * 100 + item)).ToArray());
        var store = StoreWith([], ranges);
        var catalog = new GitRepositoryFactCatalog(
            sha => store.ReadCommit(Repo, sha), key => store.ReadRange(Repo, key), Limits(rangeBytes: 8 * 1024));

        foreach (var (key, shas) in ranges) catalog.AddRange(key, shas);

        var usage = Usage(catalog, "ranges");
        Assert.True(usage.Bytes <= 8 * 1024);
        Assert.InRange(usage.Entries, 1, ranges.Count - 1);
        var first = ranges.First();
        Assert.Equal(first.Value, catalog.Range(first.Key));
        Assert.True(catalog.HasRange(ranges.Keys.ElementAt(1)));
        Assert.Null(catalog.Range(GitCommitRangeKeys.Sha(Sha(9998), Sha(9999))));
    }

    [Fact]
    public void A_store_miss_is_remembered_until_the_producer_adds_the_fact()
    {
        var reads = 0;
        var catalog = new GitRepositoryFactCatalog(sha => { reads++; return null; }, key => { reads++; return null; });
        var commit = Commit(7);
        var range = GitCommitRangeKeys.Sha(Sha(1), Sha(2));

        Assert.Null(catalog.Commit(commit.Sha));
        Assert.Null(catalog.Commit(commit.Sha));
        Assert.Null(catalog.Range(range));
        Assert.False(catalog.HasRange(range));
        Assert.Equal(2, reads);

        catalog.AddCommit(commit);
        catalog.AddRange(range, [commit.Sha]);
        Assert.Same(commit, catalog.Commit(commit.Sha));
        Assert.Equal([commit.Sha], catalog.Range(range));
        Assert.Equal(2, reads);
    }

    [Fact]
    public void Without_a_store_an_evicted_commit_is_unknown_so_the_producer_reads_git_again()
    {
        var commits = Enumerable.Range(0, 10).Select(Commit).ToList();
        var catalog = new GitRepositoryFactCatalog(limits: Limits(commitBytes: 2 * GitRepositoryFactCatalog.EstimatedBytes(commits[0])));
        foreach (var commit in commits) catalog.AddCommit(commit);

        Assert.Null(catalog.Commit(commits[0].Sha));
        Assert.False(catalog.IsMissing(commits[0].Sha));
        Assert.Same(commits[^1], catalog.Commit(commits[^1].Sha));
    }

    [Fact]
    public void Missing_shas_and_memory_diff_objects_are_bounded()
    {
        var catalog = new GitRepositoryFactCatalog(limits: Limits(memoryObjectBytes: 64 * 1024, smallEntries: 100));
        for (var index = 0; index < 250; index++) catalog.MarkMissing(Sha(index));
        Assert.InRange(Usage(catalog, "missing").Entries, 1, 100);
        Assert.True(catalog.IsMissing(Sha(249)));

        var patch = "diff --git a/a.cs b/a.cs\n--- a/a.cs\n+++ b/a.cs\n@@ -1 +1 @@\n-x\n+" + new string('y', 8_000) + "\n";
        var diffs = Enumerable.Range(0, 20)
            .Select(index => GitDiffObjectBuilder.FromCommit(Repo, Commit(index), patch, _clock.GetUtcNow()))
            .ToList();
        foreach (var diff in diffs) catalog.AddMemoryObject(diff);

        var usage = Usage(catalog, "memory-diff-objects");
        Assert.True(usage.Bytes <= 64 * 1024, $"{usage.Bytes} bytes of in-memory diff objects.");
        Assert.InRange(usage.Entries, 1, diffs.Count - 1);
        Assert.Null(catalog.MemoryObject(diffs[0].Manifest.ObjectId));
        Assert.Same(diffs[^1], catalog.MemoryObject(diffs[^1].Manifest.ObjectId));
    }

    [Fact]
    public void The_reader_reports_each_published_catalog_for_the_memory_monitor()
    {
        var reader = new GitCardFactReader();
        var catalog = new GitRepositoryFactCatalog();
        catalog.AddCommit(Commit(1));
        reader.Publish("/work/proj", GitPublishedFacts.Unavailable("/work/proj", "develop") with
        {
            RepoId = Repo,
            Catalog = catalog,
        });

        var readings = reader.BoundedCaches().ToList();
        var commits = Assert.Single(readings, reading => reading.Cache == "proj:commits");
        Assert.Equal(nameof(GitRepositoryFactCatalog), commits.Owner);
        Assert.Equal(1, commits.Entries);
        var known = Assert.Single(readings, reading => reading.Cache == "proj:known-commits");
        Assert.Equal(1, known.Entries);
        Assert.True(known.EstimatedBytes > 0);
        Assert.Equal(GitFactCatalogLimits.Default.CommitBytes, commits.LimitBytes);
        Assert.Contains(readings, reading => reading.Cache == "proj:ranges");
    }

    private GitFactStore StoreWith(IReadOnlyCollection<GitCommitFact> commits,
        IReadOnlyDictionary<string, IReadOnlyList<string>> ranges)
    {
        var store = new GitFactStore(Path.Combine(_root, "state", GitFactStoreSchema.FileName), NullLogger.Instance, _clock);
        Assert.Equal("created", store.Open());
        store.WriteCardFacts(new GitCardFactsWrite(Repo, commits, [], ranges, [], [],
            new Dictionary<string, string>(), null), generation: 1);
        return store;
    }

    private static GitFactCatalogLimits Limits(long? commitBytes = null, long? rangeBytes = null,
        long? memoryObjectBytes = null, int? smallEntries = null) => GitFactCatalogLimits.Default with
    {
        CommitBytes = commitBytes ?? GitFactCatalogLimits.Default.CommitBytes,
        RangeBytes = rangeBytes ?? GitFactCatalogLimits.Default.RangeBytes,
        MemoryObjectBytes = memoryObjectBytes ?? GitFactCatalogLimits.Default.MemoryObjectBytes,
        SmallEntries = smallEntries ?? GitFactCatalogLimits.Default.SmallEntries,
    };

    private static (int Entries, long Bytes) Usage(GitRepositoryFactCatalog catalog, string cache)
    {
        var usage = catalog.Usage().Single(item => item.Cache == cache);
        return ((int)usage.Entries, usage.EstimatedBytes);
    }

    private static string Sha(int index) => index.ToString("x8").PadRight(40, 'a');

    private GitCommitFact Commit(int index) => new(Sha(index), Sha(index)[..7], [Sha(index + 50_000)], Sha(index + 90_000),
        _clock.GetUtcNow().UtcDateTime.AddMinutes(index), "Author", $"feat: change {index}",
        new Dictionary<string, string> { ["Run-Index"] = index.ToString() },
        Enumerable.Range(0, 5).Select(file => new GitCommitFileFact("M", $"src/area-{index}/file-{file}.cs", null, 3, 1, false)).ToArray());

    private static string Json(GitCommitFact? fact) => JsonSerializer.Serialize(fact);
}
