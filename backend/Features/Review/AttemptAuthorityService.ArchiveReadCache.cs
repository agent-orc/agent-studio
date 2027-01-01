using System.Text.Json;
using AgentStudio.Shared;

namespace AgentStudio.Review;

/// <summary>
/// Archive reads served from a byte-bounded cache of per-card history
/// (AGT-4793). A completed card keeps its current run and review pointers
/// after terminal-lane compaction moved those attempts into an archive shard,
/// so ordinary board and claim reads of such a card resolve its current
/// attempts from the archive. Each read used to deserialize every shard of
/// the card through a four-shard cache, which missed for almost every read
/// with hundreds of shards. The card cache keeps only the DTOs of one task
/// and checks, per read, that every shard it was built from is unchanged.
/// </summary>
public sealed partial class AttemptAuthorityService
{
    /// <summary>Default estimated-byte budget of the per-card archive history cache.</summary>
    public const long DefaultArchiveCardCacheBytes = 64L * 1024 * 1024;

    /// <summary>
    /// Default estimated-byte budget of the whole-shard cache. A miss of the
    /// card cache reads every shard of the card; this cache lets cards of the
    /// same busy hour share one parse during a cold pass, such as the first
    /// board pass after a restart. The budget holds the five largest
    /// production shards (32, 24, 16, 12, and 8 MB of text). On the
    /// production-shaped benchmark the first pass over 200 cards allocated
    /// 13.3 GB without this cache, 12.2 GB at 32 MiB, 4.7 GB at 128 MiB, and
    /// 0.9 GB at 256 MiB. Idle shards leave after
    /// <see cref="ArchiveShardCacheIdleLifetime"/>, so the budget is held only
    /// during cold passes. A shard estimated above the budget is parsed but not kept.
    /// </summary>
    public const long DefaultArchiveShardCacheBytes = 256L * 1024 * 1024;

    /// <summary>
    /// Whole shards unused this long are dropped. Once the cards of a shard
    /// are in the card cache, the shard is no longer read, so a cold pass
    /// does not leave its shards resident.
    /// </summary>
    internal static readonly TimeSpan ArchiveShardCacheIdleLifetime = TimeSpan.FromMinutes(10);

    internal const string ArchiveCardCacheBytesKey = "AttemptAuthority:ArchiveCardCacheBytes";
    internal const string ArchiveShardCacheBytesKey = "AttemptAuthority:ArchiveShardCacheBytes";

    /// <summary>Estimated object, list, and dictionary overhead per cached DTO.</summary>
    private const long ArchivedDtoOverheadBytes = 256;
    private const long ArchivedDtoFallbackBytes = 16 * 1024;

    private static readonly JsonSerializerOptions SizeEstimateJsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly IReadOnlyDictionary<string, ArchiveIndexEntry> EmptyArchiveIndex =
        new Dictionary<string, ArchiveIndexEntry>(FileSystemPathComparer.Instance);

    private readonly ByteBudgetLruCache<ArchivedTaskHistory> _archiveCardCache;
    private readonly ByteBudgetLruCache<CachedArchiveShard> _archiveShardCache;

    /// <summary>
    /// Serializes shard parses so concurrent card misses never hold more than
    /// one whole shard graph in flight. Card cache hits never take it, and no
    /// path takes <see cref="_gate"/> while holding it.
    /// </summary>
    private readonly object _archiveShardLoadGate = new();

    /// <summary>Bumped after every archive write or expiry.</summary>
    private long _archiveWritesVersion;
    private MergedArchiveIndex? _mergedArchiveIndex;

    private static long ArchiveCacheBudget(Microsoft.Extensions.Configuration.IConfiguration configuration,
        string key, long fallback)
    {
        var raw = configuration[key];
        if (string.IsNullOrWhiteSpace(raw)) return fallback;
        if (!long.TryParse(raw, System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out var value) || value < 0)
            throw new InvalidDataException($"{key} must be a byte count of zero or more.");
        return value;
    }

    /// <summary>Counters of both archive read caches, for tests and diagnostics.</summary>
    internal ArchiveReadCacheStatistics ArchiveReadCaches()
        => new(_archiveCardCache.Statistics(), _archiveShardCache.Statistics());

    /// <summary>
    /// Archived runs and reviews of <paramref name="taskKey"/> in the order a
    /// scan of its shards by ordinal path yields them. A cached history is used
    /// only when the index entry, length, and write time of every shard of the
    /// card still match; any change rebuilds it from the shards.
    /// </summary>
    private ArchivedTaskHistory ArchivedHistory(
        string taskKey, IReadOnlyDictionary<string, ArchiveIndexEntry> index,
        Func<ArchiveIndexEntry, bool>? containsAttempt = null)
    {
        var version = Interlocked.Read(ref _archiveWritesVersion);
        _archiveShardCache.RemoveIdle(_utcNow().Subtract(ArchiveShardCacheIdleLifetime).Ticks);
        var stamps = ArchiveShardStamps(taskKey, index);
        if (stamps.Count == 0)
        {
            _archiveCardCache.Remove(taskKey);
            return ArchivedTaskHistory.Empty;
        }
        if (_archiveCardCache.TryGet(taskKey, cached => cached.BuiltFrom(stamps), out var hit))
            return hit;

        // A single attempt can be read even if another shard of this card is damaged.
        // Keep the ordinal order of duplicate copies and never cache a partial card.
        var partial = containsAttempt is not null && stamps.RemoveAll(stamp => !containsAttempt(stamp.Index)) > 0;
        var runs = new List<RunAttemptDto>();
        var reviews = new List<ReviewAttemptDto>();
        foreach (var stamp in stamps)
        {
            var archive = LoadArchiveShard(stamp);
            if (archive is null) continue;
            foreach (var run in archive.RunAttempts)
                if (Same(run.TaskKey, taskKey)) runs.Add(ToDto(run));
            foreach (var review in archive.ReviewAttempts)
                if (Same(review.TaskKey, taskKey)) reviews.Add(ToDto(review));
        }
        var history = new ArchivedTaskHistory(stamps, runs, reviews);
        if (partial) return history;
        var bytes = EstimateRetainedBytes(history);
        lock (_archiveShardLoadGate)
        {
            // Expiry may have invalidated the cache during this card read.
            if (version == Interlocked.Read(ref _archiveWritesVersion))
                _archiveCardCache.Set(taskKey, history, bytes);
        }
        return history;
    }

    private static List<ArchiveShardStamp> ArchiveShardStamps(
        string taskKey, IReadOnlyDictionary<string, ArchiveIndexEntry> index)
    {
        List<string>? paths = null;
        foreach (var (path, entry) in index)
            if (entry.TaskKeys.Contains(taskKey))
                (paths ??= []).Add(path);
        if (paths is null) return [];
        paths.Sort(StringComparer.Ordinal);
        var stamps = new List<ArchiveShardStamp>(paths.Count);
        foreach (var path in paths)
        {
            var info = new FileInfo(path);
            if (info.Exists)
                stamps.Add(new ArchiveShardStamp(path, index[path], info.Length, info.LastWriteTimeUtc.Ticks));
        }
        return stamps;
    }

    private AuthorityArchive? LoadArchiveShard(ArchiveShardStamp stamp)
    {
        lock (_archiveShardLoadGate)
        {
            if (!File.Exists(stamp.Path)) return null;
            if (_archiveShardCache.TryGet(stamp.Path, cached => cached.Stamp.SameVersion(stamp), out var hit))
                return hit.Archive;
            var archive = LoadArchive(stamp.Path, out var textLength);
            if (_archiveShardCache.BudgetBytes > 0)
                _archiveShardCache.Set(stamp.Path, new CachedArchiveShard(stamp, archive), textLength * 2);
            return archive;
        }
    }

    private RunAttemptDto? FindArchivedRun(string attemptId)
    {
        var index = ArchiveIndex("attempt-read", waitForBuild: false);
        foreach (var taskKey in ArchivedAttemptTaskKeys(index, entry => entry.RunTaskKeys, attemptId))
            if (ArchivedHistory(taskKey, index, entry => entry.RunTaskKeys.ContainsKey(attemptId))
                .Runs.FirstOrDefault(run => Same(run.AttemptId, attemptId)) is { } run)
                return run;
        return null;
    }

    private ReviewAttemptDto? FindArchivedReview(string attemptId, bool allowBuild = true)
    {
        var index = ArchiveIndex("attempt-read", allowBuild: allowBuild, waitForBuild: false);
        foreach (var taskKey in ArchivedAttemptTaskKeys(index, entry => entry.ReviewTaskKeys, attemptId))
            if (ArchivedHistory(taskKey, index, entry => entry.ReviewTaskKeys.ContainsKey(attemptId))
                .Reviews.FirstOrDefault(review => Same(review.AttemptId, attemptId)) is { } review)
                return review;
        return null;
    }

    /// <summary>Task keys of the shards indexing <paramref name="attemptId"/>, by ordinal shard path.</summary>
    private static List<string> ArchivedAttemptTaskKeys(
        IReadOnlyDictionary<string, ArchiveIndexEntry> index,
        Func<ArchiveIndexEntry, IReadOnlyDictionary<string, string>> attempts,
        string attemptId)
    {
        List<(string Path, string TaskKey)>? found = null;
        foreach (var (path, entry) in index)
            if (attempts(entry).TryGetValue(attemptId, out var taskKey))
                (found ??= []).Add((path, taskKey));
        if (found is null) return [];
        return found.OrderBy(item => item.Path, StringComparer.Ordinal)
            .Select(item => item.TaskKey)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Drops cached reads a shard write or expiry makes stale: the whole shard,
    /// every card history built from it, and every card a new shard holds, whose
    /// history now spans one more shard. The per-read stamp check covers the
    /// same cases; dropping here releases the memory at once.
    /// </summary>
    private void InvalidateArchiveShard(string path, ArchiveIndexEntry? written = null)
    {
        _archiveShardCache.Remove(path);
        _archiveCardCache.RemoveWhere((taskKey, history) =>
            history.Holds(path) || written?.TaskKeys.Contains(taskKey) == true);
    }

    /// <summary>
    /// Disk index with this process's shard writes laid over it. The merged
    /// view is rebuilt only when either side changed, not on every read.
    /// </summary>
    private IReadOnlyDictionary<string, ArchiveIndexEntry> MergeArchiveWrites(
        IReadOnlyDictionary<string, ArchiveIndexEntry>? fromDisk)
    {
        fromDisk ??= EmptyArchiveIndex;
        if (_archiveWrites.IsEmpty) return fromDisk;
        var version = Interlocked.Read(ref _archiveWritesVersion);
        if (Volatile.Read(ref _mergedArchiveIndex) is { } cached
            && ReferenceEquals(cached.FromDisk, fromDisk) && cached.WritesVersion == version)
            return cached.Merged;
        var merged = new Dictionary<string, ArchiveIndexEntry>(fromDisk, FileSystemPathComparer.Instance);
        foreach (var (path, entry) in _archiveWrites)
            merged[path] = entry;
        // Entries written after the version read may already be included; the
        // next read sees a newer version and merges again.
        Volatile.Write(ref _mergedArchiveIndex, new MergedArchiveIndex(fromDisk, version, merged));
        return merged;
    }

    private static long EstimateRetainedBytes(ArchivedTaskHistory history)
    {
        var count = history.Runs.Count + history.Reviews.Count;
        using var counter = new CountingStream();
        try
        {
            JsonSerializer.Serialize(counter, history.Runs, SizeEstimateJsonOptions);
            JsonSerializer.Serialize(counter, history.Reviews, SizeEstimateJsonOptions);
        }
        catch (Exception ex) when (ex is NotSupportedException or JsonException or InvalidOperationException)
        {
            return count * ArchivedDtoFallbackBytes;
        }
        // Strings dominate the DTOs; UTF-16 doubles the UTF-8 text.
        return counter.Length * 2 + (count + history.Shards.Count) * ArchivedDtoOverheadBytes;
    }

    internal sealed record ArchiveReadCacheStatistics(
        ByteBudgetLruCacheStatistics Cards,
        ByteBudgetLruCacheStatistics Shards);

    /// <summary>Version of one shard as a read observed it.</summary>
    private sealed record ArchiveShardStamp(string Path, ArchiveIndexEntry Index, long Length, long LastWriteUtcTicks)
    {
        public bool SameVersion(ArchiveShardStamp other)
            => FileSystemPathComparer.Instance.Equals(Path, other.Path)
               && ReferenceEquals(Index, other.Index)
               && Length == other.Length
               && LastWriteUtcTicks == other.LastWriteUtcTicks;
    }

    private sealed class ArchivedTaskHistory(
        IReadOnlyList<ArchiveShardStamp> shards,
        IReadOnlyList<RunAttemptDto> runs,
        IReadOnlyList<ReviewAttemptDto> reviews)
    {
        public static readonly ArchivedTaskHistory Empty = new([], [], []);

        public IReadOnlyList<ArchiveShardStamp> Shards { get; } = shards;
        public IReadOnlyList<RunAttemptDto> Runs { get; } = runs;
        public IReadOnlyList<ReviewAttemptDto> Reviews { get; } = reviews;

        public bool BuiltFrom(IReadOnlyList<ArchiveShardStamp> current)
        {
            if (current.Count != Shards.Count) return false;
            for (var i = 0; i < current.Count; i++)
                if (!Shards[i].SameVersion(current[i])) return false;
            return true;
        }

        public bool Holds(string path)
            => Shards.Any(shard => FileSystemPathComparer.Instance.Equals(shard.Path, path));
    }

    private sealed record CachedArchiveShard(ArchiveShardStamp Stamp, AuthorityArchive Archive);

    private sealed record MergedArchiveIndex(
        IReadOnlyDictionary<string, ArchiveIndexEntry> FromDisk,
        long WritesVersion,
        IReadOnlyDictionary<string, ArchiveIndexEntry> Merged);

    /// <summary>Write-only stream that counts bytes, for size estimates without a buffer.</summary>
    private sealed class CountingStream : Stream
    {
        private long _length;
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => _length;
        public override long Position { get => _length; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => _length += count;
        public override void Write(ReadOnlySpan<byte> buffer) => _length += buffer.Length;
    }
}
