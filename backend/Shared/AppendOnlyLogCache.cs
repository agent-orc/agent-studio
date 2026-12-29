using System.Buffers;
using System.Text;

namespace AgentStudio.Shared;

/// <summary>
/// Parsed rows of append-only JSONL logs with the byte position read so far
/// (AGT-4796). The timeline ledger and the orchestrator journal are read per
/// card or project on many requests, mostly while nothing was appended. An
/// unchanged log returns its cached rows without reading the file; a log that
/// only grew reads and parses the appended bytes.
///
/// <para>
/// A log is one logical byte stream made of ordered parts (one file, or the
/// journal segments). A part is unchanged while its length, write time, and
/// creation time are. Growth is accepted when every part before the read
/// position is unchanged, the part holding the position did not shrink, and
/// the last bytes before the position still match. Anything else, such as a
/// truncation, a replacement, or a rewrite that keeps the length, reads the
/// log again from the start of its window.
/// </para>
///
/// <para>
/// Results equal a fresh read: rows of complete lines in order, then the rows
/// of a trailing line without a line break, which is parsed again after the
/// next append. With a byte window, only lines starting inside the newest
/// <c>window</c> bytes are returned, the contract of
/// <see cref="BoundedFileRead.ReadTailLines(string, int, out bool)"/>.
/// Returned rows are shared between callers and must not be mutated.
/// </para>
///
/// <para>
/// All logs share one budget of estimated retained bytes (twice the source
/// text plus a per-row overhead), configured by
/// <see cref="BudgetBytesKey"/>; least recently used logs are evicted, a log
/// above the budget is read without caching, and <c>0</c> disables the cache.
/// </para>
/// </summary>
public sealed class AppendOnlyLogCache
{
    /// <summary>
    /// 256 MiB (AGT-4821). The old 32 MiB was below a single journal: the
    /// Agent Studio orchestrator journal (18.8 MB, 23,544 lines on 8 December
    /// 2026) is estimated at about 39 MB, so it was never kept and every read
    /// parsed it whole. 256 MiB keeps that journal beside the card timelines
    /// and the smaller project journals until it grows about five-fold, and
    /// is the upper bound of the cache: under 2 % of the 15 GiB heap limit. A log whose estimate exceeds the budget is still read without
    /// caching; raise <see cref="BudgetBytesKey"/> if one does.
    /// </summary>
    public const long DefaultBudgetBytes = 256L * 1024 * 1024;
    internal const string BudgetBytesKey = "AppendOnlyLogCache:BudgetBytes";

    private const int ReadBufferBytes = 64 * 1024;
    private const int FingerprintBytes = 64;
    private const long SnapshotOverheadBytes = 256;
    private const long RowOverheadBytes = 64;

    // A missing optional part reads as these bytes, which end any record
    // spanning the gap as a malformed line.
    private static readonly byte[] MissingPartBytes = "\0\n"u8.ToArray();

    private readonly ByteBudgetLruCache<Snapshot> _snapshots;
    private readonly CacheCallerCounts _callers = new();
    private long _bytesRead;

    public AppendOnlyLogCache(IConfiguration? configuration = null)
        : this(Budget(configuration))
    {
    }

    internal AppendOnlyLogCache(long budgetBytes) =>
        _snapshots = new ByteBudgetLruCache<Snapshot>(budgetBytes, FileSystemPathComparer.Instance);

    /// <summary>Bytes read from log files by this cache since it was created.</summary>
    internal long BytesRead => Interlocked.Read(ref _bytesRead);

    internal ByteBudgetLruCacheStatistics Statistics() => _snapshots.Statistics();

    /// <summary>The callers with the most misses (AGT-5681).</summary>
    internal IReadOnlyList<CacheCallerCount> Callers() => _callers.Top();

    internal void Forget(string key) => _snapshots.Remove(key);

    /// <summary>
    /// Reads the rows of the logical stream formed by <paramref name="parts"/>.
    /// A missing required part throws <see cref="FileNotFoundException"/>.
    /// <paramref name="parse"/> returns null for a line to skip; its exceptions
    /// propagate.
    /// </summary>
    /// <param name="key">Cache identity of the log; the caller keeps it stable per log.</param>
    /// <param name="windowBytes">Newest bytes to read, or <see cref="long.MaxValue"/> for all.</param>
    /// <param name="caller">The code that asked for the log, counted with its misses.</param>
    internal LogRows<T> Read<T>(string key, IReadOnlyList<LogPart> parts, long windowBytes, Func<string, T?> parse,
        CacheCaller caller) where T : class
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(windowBytes);
        var states = Observe(parts);
        var total = states.Sum(state => state.Length);
        var found = _snapshots.TryGet(key, value => value is Snapshot<T>, out var entry);
        _callers.Count(caller, found);
        if (found)
        {
            var cached = (Snapshot<T>)entry;
            if (windowBytes <= cached.WindowBytes && cached.Parts.AsSpan().SequenceEqual(states))
                return cached.Rows(windowBytes);
            if (windowBytes <= cached.WindowBytes && CanExtend(cached, states, total))
                return Extend(key, parts, cached, states, total, windowBytes, parse);
        }
        return ReadWindow(key, parts, states, total, windowBytes, parse);
    }

    private LogRows<T> ReadWindow<T>(string key, IReadOnlyList<LogPart> parts, PartState[] states, long total,
        long windowBytes, Func<string, T?> parse) where T : class
    {
        var truncated = total > windowBytes;
        var reader = new LineReader<T>(parse, truncated ? total - windowBytes : 0, skipping: truncated);
        var complete = Copy(states, reader.LineStart, total, reader.Feed);
        var snapshot = new Snapshot<T>(states, total, windowBytes, reader.LineStart, reader.Fingerprint ?? [],
            [.. reader.Rows], [.. reader.Finish()]);
        Store(key, parts, snapshot, complete && !reader.Skipping);
        return snapshot.Rows(windowBytes);
    }

    private LogRows<T> Extend<T>(string key, IReadOnlyList<LogPart> parts, Snapshot<T> cached, PartState[] states,
        long total, long windowBytes, Func<string, T?> parse) where T : class
    {
        var expected = cached.Fingerprint;
        var actual = new byte[expected.Length];
        var filled = 0;
        Copy(states, cached.Consumed - expected.Length, cached.Consumed, (chunk, _) =>
        {
            chunk.CopyTo(actual.AsSpan(filled));
            filled += chunk.Length;
        });
        if (filled != expected.Length || !actual.AsSpan().SequenceEqual(expected))
            return ReadWindow(key, parts, states, total, windowBytes, parse);

        var reader = new LineReader<T>(parse, cached.Consumed, skipping: false);
        var complete = Copy(states, cached.Consumed, total, reader.Feed);
        var oldest = total > cached.WindowBytes ? total - cached.WindowBytes : -1;
        var rows = cached.Complete.Concat(reader.Rows).Where(row => row.Start > oldest).ToArray();
        var snapshot = new Snapshot<T>(states, total, cached.WindowBytes, reader.LineStart,
            reader.Fingerprint ?? expected, rows, [.. reader.Finish()]);
        Store(key, parts, snapshot, complete);
        return snapshot.Rows(windowBytes);
    }

    /// <summary>
    /// True when the bytes before the cached read position kept their place:
    /// the log grew, parts wholly before the position are unchanged, the part
    /// holding it did not shrink, and the window still covers the position.
    /// The caller then compares the last bytes before the position.
    /// </summary>
    private static bool CanExtend<T>(Snapshot<T> cached, PartState[] states, long total) where T : class
    {
        if (total <= cached.Total || states.Length < cached.Parts.Length) return false;
        if (total > cached.WindowBytes && total - cached.WindowBytes > cached.Consumed) return false;
        long end = 0;
        for (var i = 0; i < cached.Parts.Length; i++)
        {
            var before = cached.Parts[i];
            var start = end;
            end += before.Length;
            if (start >= cached.Consumed) break;
            var now = states[i];
            if (!FileSystemPathComparer.Instance.Equals(now.Path, before.Path)) return false;
            if (end < cached.Consumed ? now != before : now.Length < before.Length) return false;
        }
        return true;
    }

    private void Store<T>(string key, IReadOnlyList<LogPart> parts, Snapshot<T> snapshot, bool complete)
        where T : class
    {
        // A read racing a write is returned but never cached.
        if (complete && Unchanged(parts, snapshot.Parts))
            _snapshots.Set(key, snapshot, snapshot.EstimatedBytes);
        else
            _snapshots.Remove(key);
    }

    private static bool Unchanged(IReadOnlyList<LogPart> parts, PartState[] states)
    {
        try { return Observe(parts).AsSpan().SequenceEqual(states); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private static PartState[] Observe(IReadOnlyList<LogPart> parts)
    {
        var states = new PartState[parts.Count];
        for (var i = 0; i < states.Length; i++)
        {
            var part = parts[i];
            var file = new FileInfo(part.Path);
            if (file.Exists)
                states[i] = new(part.Path, true, file.Length, file.LastWriteTimeUtc.Ticks, file.CreationTimeUtc.Ticks);
            else if (part.Optional)
                states[i] = new(part.Path, false, MissingPartBytes.Length, 0, 0);
            else
                throw new FileNotFoundException($"Could not find file '{part.Path}'.", part.Path);
        }
        return states;
    }

    private delegate void ChunkSink(ReadOnlySpan<byte> chunk, long offset);

    /// <summary>
    /// Feeds the logical bytes in [<paramref name="from"/>, <paramref name="to"/>)
    /// to <paramref name="sink"/>, reading no part beyond its observed length.
    /// Returns false when a part ended early, so the result is not cached.
    /// </summary>
    private bool Copy(PartState[] states, long from, long to, ChunkSink sink)
    {
        if (from >= to) return true;
        var buffer = ArrayPool<byte>.Shared.Rent(ReadBufferBytes);
        try
        {
            var complete = true;
            var offset = from;
            long partStart = 0;
            foreach (var state in states)
            {
                var partEnd = partStart + state.Length;
                if (partEnd > from && partStart < to)
                {
                    var local = Math.Max(from, partStart) - partStart;
                    var remaining = Math.Min(to, partEnd) - partStart - local;
                    if (!state.Exists)
                    {
                        sink(MissingPartBytes.AsSpan((int)local, (int)remaining), offset);
                        offset += remaining;
                    }
                    else
                    {
                        using var stream = new FileStream(state.Path, FileMode.Open, FileAccess.Read,
                            FileShare.ReadWrite | FileShare.Delete, bufferSize: 1, FileOptions.SequentialScan);
                        stream.Seek(local, SeekOrigin.Begin);
                        while (remaining > 0)
                        {
                            var read = stream.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
                            if (read == 0)
                            {
                                complete = false;
                                break;
                            }
                            Interlocked.Add(ref _bytesRead, read);
                            sink(buffer.AsSpan(0, read), offset);
                            offset += read;
                            remaining -= read;
                        }
                    }
                }
                partStart = partEnd;
            }
            return complete;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static long Budget(IConfiguration? configuration)
    {
        var raw = configuration?[BudgetBytesKey];
        if (string.IsNullOrWhiteSpace(raw)) return DefaultBudgetBytes;
        if (!long.TryParse(raw, System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out var value) || value < 0)
            throw new InvalidDataException($"{BudgetBytesKey} must be a byte count of zero or more.");
        return value;
    }

    /// <summary>
    /// Splits bytes into lines at <c>\n</c> and parses each line, splitting it
    /// again at <c>\r</c> like <see cref="StringReader.ReadLine"/>. Each row
    /// keeps the offset of its line so a byte window can drop it later.
    /// </summary>
    private sealed class LineReader<T>(Func<string, T?> parse, long start, bool skipping) where T : class
    {
        private byte[] _pending = [];
        private int _pendingLength;

        /// <summary>Offset of the line being read: everything before it is parsed.</summary>
        public long LineStart { get; private set; } = start;

        /// <summary>True until the first line break when the read began inside a line.</summary>
        public bool Skipping { get; private set; } = skipping;

        /// <summary>The last bytes before <see cref="LineStart"/>, or null when no line ended.</summary>
        public byte[]? Fingerprint { get; private set; }

        public List<Row<T>> Rows { get; } = [];

        public void Feed(ReadOnlySpan<byte> chunk, long offset)
        {
            while (true)
            {
                var newline = chunk.IndexOf((byte)'\n');
                if (newline < 0)
                {
                    if (!Skipping) AppendPending(chunk);
                    return;
                }
                var through = chunk[..(newline + 1)];
                if (Skipping)
                {
                    Skipping = false;
                    Fingerprint = through[Math.Max(0, through.Length - FingerprintBytes)..].ToArray();
                }
                else if (_pendingLength == 0)
                {
                    Parse(chunk[..newline], LineStart, Rows);
                    Fingerprint = through[Math.Max(0, through.Length - FingerprintBytes)..].ToArray();
                }
                else
                {
                    AppendPending(through);
                    var line = _pending.AsSpan(0, _pendingLength);
                    Parse(line[..^1], LineStart, Rows);
                    Fingerprint = line[Math.Max(0, line.Length - FingerprintBytes)..].ToArray();
                    _pendingLength = 0;
                }
                LineStart = offset + newline + 1;
                offset = LineStart;
                chunk = chunk[(newline + 1)..];
            }
        }

        /// <summary>Rows of the trailing line without a line break.</summary>
        public List<Row<T>> Finish()
        {
            var rows = new List<Row<T>>();
            if (!Skipping && _pendingLength > 0) Parse(_pending.AsSpan(0, _pendingLength), LineStart, rows);
            return rows;
        }

        private void AppendPending(ReadOnlySpan<byte> bytes)
        {
            if (_pendingLength + bytes.Length > _pending.Length)
                Array.Resize(ref _pending, Math.Max(_pendingLength + bytes.Length, Math.Max(256, _pending.Length * 2)));
            bytes.CopyTo(_pending.AsSpan(_pendingLength));
            _pendingLength += bytes.Length;
        }

        private void Parse(ReadOnlySpan<byte> line, long lineStart, List<Row<T>> rows)
        {
            if (lineStart == 0 && line.StartsWith("\uFEFF"u8)) line = line[3..];
            var text = Encoding.UTF8.GetString(line);
            foreach (var part in text.Contains('\r') ? text.Split('\r') : [text])
            {
                if (string.IsNullOrWhiteSpace(part)) continue;
                if (parse(part) is { } value) rows.Add(new Row<T>(lineStart, value));
            }
        }
    }

    private readonly record struct PartState(string Path, bool Exists, long Length, long Written, long Created);

    private readonly record struct Row<T>(long Start, T Value);

    private abstract class Snapshot;

    /// <param name="Consumed">Offset after the last line break read; the next read starts here.</param>
    /// <param name="Fingerprint">The bytes before <paramref name="Consumed"/>, compared before an append is read.</param>
    /// <param name="Complete">Rows of complete lines inside the window.</param>
    /// <param name="Trailing">Rows of the line after <paramref name="Consumed"/> that has no line break yet.</param>
    private sealed class Snapshot<T>(
        PartState[] parts, long total, long windowBytes, long consumed, byte[] fingerprint,
        Row<T>[] complete, Row<T>[] trailing) : Snapshot where T : class
    {
        public PartState[] Parts { get; } = parts;
        public long Total { get; } = total;
        public long WindowBytes { get; } = windowBytes;
        public long Consumed { get; } = consumed;
        public byte[] Fingerprint { get; } = fingerprint;
        public Row<T>[] Complete { get; } = complete;

        public long EstimatedBytes
        {
            get
            {
                var retainedFrom = Complete.Length > 0 ? Complete[0].Start : Consumed;
                return SnapshotOverheadBytes + 2 * (Total - retainedFrom)
                    + RowOverheadBytes * (Complete.Length + trailing.Length);
            }
        }

        public LogRows<T> Rows(long windowBytes)
        {
            var truncated = Total > windowBytes;
            var oldest = truncated ? Total - windowBytes : -1;
            var rows = new List<T>(Complete.Length + trailing.Length);
            foreach (var row in Complete)
                if (row.Start > oldest) rows.Add(row.Value);
            foreach (var row in trailing)
                if (row.Start > oldest) rows.Add(row.Value);
            return new LogRows<T>(rows, truncated);
        }
    }
}

/// <summary>One file of a log read by <see cref="AppendOnlyLogCache"/>.</summary>
/// <param name="Optional">A missing optional part reads as a malformed line instead of failing.</param>
internal readonly record struct LogPart(string Path, bool Optional = false);

/// <param name="Truncated">True when older content outside the byte window was left unread.</param>
internal sealed record LogRows<T>(List<T> Rows, bool Truncated);
