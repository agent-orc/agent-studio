using System.Text.Json;

namespace AgentStudio.TaskServer;

public static class OperatorCaseJournal
{
    public const string ProjectionActor = "operator-case-api";
    // The caller holds its existing operator-log gate. An atomic replacement
    // keeps a failed projection from leaving a partial JSONL line behind.
    public static void Project(string path, string reference, Func<long, object> createEntry)
    {
        long cursor = 0;
        if (File.Exists(path))
        {
            foreach (var line in File.ReadLines(path))
            {
                cursor++;
                using var entry = JsonDocument.Parse(line);
                if (entry.RootElement.GetProperty("Actor").GetString() == ProjectionActor
                    && entry.RootElement.GetProperty("AuditIds").EnumerateArray()
                    .Any(id => id.GetString() == reference)
                    && entry.RootElement.GetProperty("Text").GetString() == $"Operator case {reference}.")
                    return;
            }
        }

        WriteAtomically(path, stream =>
        {
            if (File.Exists(path))
            {
                using var previous = File.OpenRead(path);
                previous.CopyTo(stream);
            }
            JsonSerializer.Serialize(stream, createEntry(cursor + 1));
            stream.WriteByte((byte)'\n');
        });
    }

    internal static void WriteAtomically(string path, Action<FileStream> write)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + ".tmp";
        try
        {
            using (var stream = File.Create(temporary))
            {
                write(stream);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
