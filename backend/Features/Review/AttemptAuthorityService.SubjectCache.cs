using AgentStudio.Diagnostics;
using AgentStudio.Shared;

namespace AgentStudio.Review;

/// <summary>
/// Review subjects by content digest, bounded by estimated bytes (AGT-4799).
/// The subject of a review is externalized to
/// <c>attempt-authority.subjects/&lt;digest&gt;.json</c>; reads used to keep the
/// bytes of every subject ever resolved and parse them on every read. The
/// cache now keeps parsed payloads up to a byte budget and evicts the least
/// recently used; a miss reads and verifies the subject file again.
/// </summary>
public sealed partial class AttemptAuthorityService : IBoundedCacheOwner
{
    /// <summary>Default estimated-byte budget of the review subject cache.</summary>
    public const long DefaultSubjectCacheBytes = 64L * 1024 * 1024;

    internal const string SubjectCacheBytesKey = "AttemptAuthority:SubjectCacheBytes";

    /// <summary>Estimated object and list overhead of one parsed subject.</summary>
    private const long SubjectOverheadBytes = 512;

    private readonly ByteBudgetLruCache<ReviewSubjectPayload> _subjectCache;

    /// <summary>Strings dominate a subject; UTF-16 doubles its UTF-8 text.</summary>
    private static long SubjectCacheBytes(long utf8Length) => 2 * utf8Length + SubjectOverheadBytes;

    /// <summary>Counters of the subject cache, for tests and diagnostics.</summary>
    internal ByteBudgetLruCacheStatistics SubjectCache() => _subjectCache.Statistics();

    public IEnumerable<BoundedCacheReading> BoundedCaches()
    {
        yield return Reading("review-subjects", _subjectCache, "attempt-authority.subjects/<digest>.json");
        yield return Reading("archive-cards", _archiveCardCache, "attempt-authority archive shards");
        yield return Reading("archive-shards", _archiveShardCache, "attempt-authority archive shards");
    }

    private static BoundedCacheReading Reading<T>(string cache, ByteBudgetLruCache<T> values, string onMiss)
        where T : class
    {
        var (entries, bytes) = values.Usage();
        return new BoundedCacheReading(nameof(AttemptAuthorityService), cache, entries, bytes,
            values.BudgetBytes, null, onMiss);
    }
}
