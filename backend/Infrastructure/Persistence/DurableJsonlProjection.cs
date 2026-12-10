using System.Text;
using System.Text.Json;

namespace AgentStudio.Infrastructure.Persistence;

/// <summary>Projects a recorded action to a JSONL ledger and recognizes a replay by its receipt ID.</summary>
internal static class DurableJsonlProjection
{
    public static void AppendOnce<T>(string path, T entry, Predicate<T> matches,
        JsonSerializerOptions writeOptions, JsonSerializerOptions readOptions)
    {
        var (exists, needsNewline) = Inspect(path, matches, readOptions);
        using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
        if (needsNewline || !exists)
        {
            var text = needsNewline ? "\n" : "";
            if (!exists) text += JsonSerializer.Serialize(entry, writeOptions) + "\n";
            stream.Write(Encoding.UTF8.GetBytes(text));
        }

        stream.Flush(flushToDisk: AtomicJsonFileWriter.FlushesToDisk);
        AtomicJsonFileWriter.FlushDirectory(path);
    }

    private static (bool Exists, bool NeedsNewline) Inspect<T>(string path, Predicate<T> matches,
        JsonSerializerOptions readOptions)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
            var exists = false;
            while (reader.ReadLine() is { } line)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                T? previous;
                try { previous = JsonSerializer.Deserialize<T>(line, readOptions); }
                catch (JsonException) { continue; } // An append may have been interrupted.
                if (previous is null || !matches(previous)) continue;
                exists = true;
                break;
            }

            // Keep a torn final row from consuming the first intact row after a restart.
            if (stream.Length == 0) return (exists, false);
            stream.Seek(-1, SeekOrigin.End);
            return (exists, stream.ReadByte() != '\n');
        }
        catch (FileNotFoundException) { return (false, false); }
    }
}
