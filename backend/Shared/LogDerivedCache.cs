namespace AgentStudio.Shared;

/// <summary>
/// One small result computed from the rows of one log. Declare it once in a
/// static field: <paramref name="Name"/> is part of the cache identity, so two
/// derivations of the same log need two names.
/// </summary>
/// <param name="Derive">Computes the result from the rows a fresh read returns. It depends on nothing else.</param>
/// <param name="EstimateBytes">Bytes the result keeps alive, without the cache's own overhead.</param>
internal sealed record LogDerivation<TRow, TResult>(
    string Name,
    Func<IReadOnlyList<TRow>, TResult> Derive,
    Func<TResult, long> EstimateBytes);

/// <summary>
/// Keeps the small result a caller derives from a log, with the length, write
/// time and creation time of that log (AGT-5681). A pass over all cards needs
/// more parsed logs than <see cref="AppendOnlyLogCache"/> holds, so each log is
/// evicted before the next pass asks for it. The derived results of the same
/// pass fit, and a log is read again only when its file changed.
///
/// <para>
/// A truncated, replaced or rewritten log has another stamp and is read again,
/// the same file facts <see cref="AppendOnlyLogCache"/> compares. The stamp is
/// taken before the read, and a result is kept only when the file still has it
/// afterwards. A missing log is never kept. Results are shared between callers
/// and must not be mutated.
/// </para>
///
/// <para>
/// Bounded by estimated bytes and by entries; the least recently used result
/// leaves first. Thread-safe. Two callers that miss at the same time both read.
/// </para>
/// </summary>
internal sealed class LogDerivedCache(long budgetBytes, int maxEntries)
{
    // Entry, stamp, list node and dictionary slot; the key text is added per entry.
    private const long EntryOverheadBytes = 256;

    private readonly ByteBudgetLruCache<Entry> _entries =
        new(budgetBytes, FileSystemPathComparer.Instance, maxEntries: maxEntries);

    /// <summary>The kept result of <paramref name="derivation"/>, or the one derived from <paramref name="read"/>.</summary>
    public TResult Get<TRow, TResult>(string path, LogDerivation<TRow, TResult> derivation,
        Func<IReadOnlyList<TRow>> read)
    {
        var key = path + "\0" + derivation.Name;
        var stamp = Stamp.Of(path);
        if (_entries.TryGet(key, entry => entry.Stamp == stamp && entry is Entry<TResult>, out var known))
            return ((Entry<TResult>)known).Result;
        var result = derivation.Derive(read());
        if (stamp.Exists && stamp == Stamp.Of(path))
            _entries.Set(key, new Entry<TResult>(stamp, result),
                EntryOverheadBytes + 2L * key.Length + derivation.EstimateBytes(result));
        return result;
    }

    /// <summary>Drops the results of every log directly inside <paramref name="directory"/>.</summary>
    public void ForgetDirectory(string directory) => _entries.RemoveWhere((key, _) =>
        FileSystemPathComparer.Instance.Equals(Path.GetDirectoryName(key[..key.IndexOf('\0')]), directory));

    public void Clear() => _entries.RemoveWhere((_, _) => true);

    public long BudgetBytes => _entries.BudgetBytes;

    public int MaxEntries { get; } = maxEntries;

    /// <summary>Entry count, estimated bytes and the counters since creation.</summary>
    public (int Entries, long UsedBytes, long Hits, long Misses, long Evictions) Usage() => _entries.Usage();

    private readonly record struct Stamp(bool Exists, long Length, long Written, long Created)
    {
        public static Stamp Of(string path)
        {
            var file = new FileInfo(path);
            return file.Exists
                ? new(true, file.Length, file.LastWriteTimeUtc.Ticks, file.CreationTimeUtc.Ticks)
                : default;
        }
    }

    private abstract record Entry(Stamp Stamp);

    private sealed record Entry<TResult>(Stamp Stamp, TResult Result) : Entry(Stamp);
}
