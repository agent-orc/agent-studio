using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using AgentStudio.Shared;

namespace AgentStudio.Tasks;

/// <summary>Opt-in, process-local work counters for task-index readers.</summary>
internal sealed class TaskIndexWork
{
    private static readonly AsyncLocal<Scope?> Current = new();
    private readonly ConcurrentDictionary<string, Counter> _callers = new(StringComparer.Ordinal);

    public IDisposable? Begin(string caller, bool onlyIfUnattributed = false)
    {
        var previous = Current.Value;
        if (onlyIfUnattributed && previous is { Active: true }) return null;
        return Current.Value = new Scope(_callers.GetOrAdd(caller, static _ => new()), previous);
    }

    public IReadOnlyDictionary<string, TaskIndexWorkTotals> Snapshot() =>
        _callers.ToDictionary(pair => pair.Key, pair => pair.Value.Snapshot(), StringComparer.Ordinal);

    private static Counter? ActiveCounter => Current.Value is { Active: true } scope ? scope.Counter : null;

    public static void SnapshotRows(int count) => ActiveCounter?.AddSnapshotRows(count);
    public static void FilterRows(int count) => ActiveCounter?.AddFilterRows(count);
    public static void IdentityRows(int count) => ActiveCounter?.AddIdentityRows(count);
    public static void FolderRows(int count) => ActiveCounter?.AddFolderRows(count);
    public static void MarkerRow() => ActiveCounter?.AddMarkerRow();
    public static void Stat(int count = 1) => ActiveCounter?.AddStats(count);
    public static void Read(long bytes) => ActiveCounter?.AddRead(bytes);

    public static void Read(Stream stream)
    {
        if (ActiveCounter is { } counter) counter.AddRead(stream.Position);
    }

    public static byte[] ReadBytes(string path)
    {
        var bytes = File.ReadAllBytes(path);
        Read(bytes.LongLength);
        return bytes;
    }

    public static bool Exists(string path)
    {
        Stat();
        return File.Exists(path);
    }

    public static string ReadText(string path)
    {
        var counter = ActiveCounter;
        if (counter is null) return File.ReadAllText(path);
        using var reader = new StreamReader(path, Encoding.UTF8);
        var text = reader.ReadToEnd();
        counter.AddRead(reader.BaseStream.Position);
        return text;
    }

    public static string? ReadBoundedText(string path, int maxBytes)
    {
        if (!BoundedFileRead.TryReadAllText(path, maxBytes, out var text, out var bytesRead)) return null;
        Read(bytesRead);
        return text;
    }

    private sealed class Scope(Counter counter, Scope? previous) : IDisposable
    {
        private readonly long _start = Stopwatch.GetTimestamp();
        private int _closed;
        public Counter Counter { get; } = counter;
        public bool Active => Volatile.Read(ref _closed) == 0;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _closed, 1) != 0) return;
            Counter.Complete(Stopwatch.GetElapsedTime(_start).Ticks);
            Current.Value = previous;
        }
    }

    private sealed class Counter
    {
        private long _calls, _elapsedTicks, _snapshotRows, _filterRows, _identityRows, _folderRows, _markerRows;
        private long _stats, _reads, _bytes;

        public void Complete(long ticks)
        {
            Interlocked.Add(ref _elapsedTicks, ticks);
            Interlocked.Increment(ref _calls);
        }

        public void AddSnapshotRows(int count) => Interlocked.Add(ref _snapshotRows, count);
        public void AddFilterRows(int count) => Interlocked.Add(ref _filterRows, count);
        public void AddIdentityRows(int count) => Interlocked.Add(ref _identityRows, count);
        public void AddFolderRows(int count) => Interlocked.Add(ref _folderRows, count);
        public void AddMarkerRow() => Interlocked.Increment(ref _markerRows);
        public void AddStats(int count) => Interlocked.Add(ref _stats, count);

        public void AddRead(long bytes)
        {
            Interlocked.Increment(ref _reads);
            Interlocked.Add(ref _bytes, bytes);
        }

        public TaskIndexWorkTotals Snapshot() => new(
            Interlocked.Read(ref _calls), Interlocked.Read(ref _elapsedTicks),
            Interlocked.Read(ref _snapshotRows), Interlocked.Read(ref _filterRows), Interlocked.Read(ref _identityRows),
            Interlocked.Read(ref _folderRows), Interlocked.Read(ref _markerRows), Interlocked.Read(ref _stats),
            Interlocked.Read(ref _reads), Interlocked.Read(ref _bytes));
    }
}

internal readonly record struct TaskIndexWorkTotals(
    long Calls, long ElapsedTicks, long SnapshotRows, long FilterRows, long IdentityRows, long FolderRows,
    long MarkerRows, long FileStats, long Reads, long Bytes)
{
    public static TaskIndexWorkTotals operator -(TaskIndexWorkTotals end, TaskIndexWorkTotals start) => new(
        end.Calls - start.Calls, end.ElapsedTicks - start.ElapsedTicks, end.SnapshotRows - start.SnapshotRows,
        end.FilterRows - start.FilterRows, end.IdentityRows - start.IdentityRows, end.FolderRows - start.FolderRows,
        end.MarkerRows - start.MarkerRows, end.FileStats - start.FileStats, end.Reads - start.Reads, end.Bytes - start.Bytes);
}
