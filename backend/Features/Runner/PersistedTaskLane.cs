using System.Buffers;
using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace AgentStudio.Runner;

/// <summary>
/// The persisted <c>state</c> of a card's task.json, keyed by the file stamp
/// (last write time and length). An unchanged file is never read again; a
/// changed stamp or a removed file is seen on the next check, so a lane move
/// or a folder removal cannot leave a stale index entry current. Bounded: the
/// cache is cleared when it reaches <see cref="MaxEntries"/>.
/// </summary>
internal static class PersistedTaskLane
{
    internal const int MaxEntries = 8192;

    private static readonly ConcurrentDictionary<string, Entry> Entries = new(StringComparer.Ordinal);

    /// <summary>Observes task.json reads of the current async flow; tests only.</summary>
    internal static readonly AsyncLocal<ConcurrentQueue<string>?> ReadProbe = new();

    /// <summary>Stands for a state that is not a JSON string; it equals no lane.</summary>
    private const string NonStringState = "\0non-string";

    private sealed record Entry(DateTime LastWriteUtc, long Length, bool HasState, string? State);

    /// <summary>
    /// True when the task.json in <paramref name="folder"/> carries
    /// <paramref name="lane"/> as its state, or no state at all. False when the
    /// file is missing or unreadable.
    /// </summary>
    internal static bool Matches(string folder, string? lane)
    {
        var file = Path.Combine(folder, "task.json");
        try
        {
            // Stat before the read: a write between both forces one more read
            // on the next check, never a stale hit.
            var info = new FileInfo(file);
            if (!info.Exists)
            {
                Entries.TryRemove(file, out _);
                return false;
            }
            var (lastWrite, length) = (info.LastWriteTimeUtc, info.Length);
            if (!Entries.TryGetValue(file, out var entry) || entry.LastWriteUtc != lastWrite || entry.Length != length)
            {
                var (hasState, state) = ReadState(file);
                entry = new Entry(lastWrite, length, hasState, state);
                if (Entries.Count >= MaxEntries) Entries.Clear();
                Entries[file] = entry;
            }
            return !entry.HasState || entry.State == lane;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            Entries.TryRemove(file, out _);
            SilentCatch.Note(ex, "Overlap comparison: current lane unavailable");
            return false;
        }
    }

    /// <summary>
    /// Reads only the root <c>state</c> property into a pooled buffer. The
    /// whole document is still validated, as a full parse would; the last
    /// definition of a repeated property wins, as with <see cref="JsonElement"/>.
    /// A non-string state can never equal a lane.
    /// </summary>
    private static (bool HasState, string? State) ReadState(string file)
    {
        ReadProbe.Value?.Enqueue(file);
        using var handle = File.OpenHandle(file, FileMode.Open, FileAccess.Read, FileShare.Read);
        var length = RandomAccess.GetLength(handle);
        if (length > int.MaxValue) throw new IOException($"{file} is too large");
        var buffer = ArrayPool<byte>.Shared.Rent(Math.Max(1, (int)length));
        try
        {
            var read = ReadAll(handle, buffer.AsSpan(0, (int)length));
            ReadOnlySpan<byte> json = buffer.AsSpan(0, read);
            if (json.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF])) json = json[3..];
            var reader = new Utf8JsonReader(json);
            var found = (HasState: false, State: (string?)null);
            if (!reader.Read()) throw new JsonException($"{file} is empty");
            if (reader.TokenType != JsonTokenType.StartObject)
            {
                // A non-object root has no state property; validate the rest.
                reader.Skip();
                while (reader.Read()) { }
                return found;
            }
            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                var isState = reader.ValueTextEquals("state"u8);
                reader.Read();
                if (isState)
                    found = (true, reader.TokenType switch
                    {
                        JsonTokenType.String => reader.GetString(),
                        JsonTokenType.Null => null,
                        _ => NonStringState,
                    });
                reader.Skip();
            }
            while (reader.Read()) { }
            return found;
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private static int ReadAll(SafeFileHandle handle, Span<byte> target)
    {
        var total = 0;
        while (total < target.Length)
        {
            var read = RandomAccess.Read(handle, target[total..], total);
            if (read == 0) break;
            total += read;
        }
        return total;
    }
}
