using Microsoft.Extensions.Caching.Memory;

namespace AgentStudio.Shared;

/// <summary>Shares a parsed file while its identity and contents' metadata are unchanged.</summary>
internal sealed class FileVersionedReadCache<T>(int capacity = 8192) where T : class
{
    private readonly MemoryCache _values = new(new MemoryCacheOptions { SizeLimit = capacity });
    private readonly object _gate = new();

    private readonly record struct Stamp(long Length, long Written, long Created);
    private sealed record Entry(Stamp Stamp, T Value);

    public T? Read(string path, Func<string, T?> read)
    {
        var stamp = ReadStamp(path);
        if (stamp is null) return read(path);
        if (stamp.Value.Length < 0) return null;
        if (_values.TryGetValue<Entry>(path, out var entry) && entry!.Stamp == stamp)
            return entry.Value;

        lock (_gate)
        {
            // Re-observe after waiting. An older reader must not overwrite a newer value.
            stamp = ReadStamp(path);
            if (stamp is null) return read(path);
            if (stamp.Value.Length < 0) return null;
            if (_values.TryGetValue<Entry>(path, out entry) && entry!.Stamp == stamp)
                return entry.Value;
            var value = read(path);
            if (value is not null && stamp == ReadStamp(path))
                _values.Set(path, new Entry(stamp.Value, value), new MemoryCacheEntryOptions { Size = 1 });
            return value;
        }
    }

    public void Invalidate(string path)
    {
        lock (_gate) _values.Remove(path);
    }

    private static Stamp? ReadStamp(string path)
    {
        try
        {
            TaskIndexWork.Stat();
            var file = new FileInfo(path);
            return file.Exists ? new(file.Length, file.LastWriteTimeUtc.Ticks, file.CreationTimeUtc.Ticks)
                : new(-1, 0, 0);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SilentCatch.Note(ex, "FileVersionedReadCache: file metadata unavailable");
            return null;
        }
    }
}
