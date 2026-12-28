using System.Collections.Concurrent;
using System.Text.Json;
using AgentStudio.Infrastructure.Persistence;

namespace AgentStudio.Operator;

/// <summary>
/// One JSON file per subject under <c>&lt;TaskRepository&gt;/&lt;folder&gt;/</c> with its values per day.
/// Requests read the copy in memory.
/// </summary>
internal abstract class DayHistoryStore<TDocument>(IConfiguration configuration, IAtomicJsonFileWriter writer,
    ILogger logger, string folder) where TDocument : class
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly ConcurrentDictionary<string, TDocument?> _documents = new(StringComparer.Ordinal);
    private readonly object _gate = new();

    /// <summary>False for a file that is JSON but lacks a part.</summary>
    protected abstract bool Complete(TDocument document);

    /// <summary><paramref name="previous"/> with the time of <paramref name="next"/>, so equal values are not written again.</summary>
    protected abstract TDocument At(TDocument previous, TDocument next);

    /// <summary>
    /// Null before the first measurement. A file that is no valid document is kept beside the new one.
    /// A file that cannot be read now throws, so a passing fault never replaces the history.
    /// </summary>
    internal TDocument? Load(string id)
    {
        if (_documents.TryGetValue(id, out var known)) return known;
        lock (_gate)
        {
            if (_documents.TryGetValue(id, out known)) return known;
            var path = PathFor(id);
            TDocument? document = null;
            if (File.Exists(path))
            {
                try
                {
                    document = JsonSerializer.Deserialize<TDocument>(File.ReadAllText(path), Json);
                    if (document is null || !Complete(document)) throw new JsonException("The stored history is incomplete.");
                }
                catch (JsonException exception)
                {
                    document = null;
                    File.Copy(path, path + ".unreadable", overwrite: true);
                    logger.LogWarning(exception, "{Folder} file unreadable id={Id}; a copy is kept and the history starts again",
                        folder, id);
                }
            }
            return _documents[id] = document;
        }
    }

    /// <summary>Makes a measurement visible after it is stored. Equal values are not written again.</summary>
    internal void Save(string id, TDocument document)
    {
        lock (_gate)
        {
            if (Load(id) is not { } previous || Text(At(previous, document)) != Text(document))
            {
                var path = PathFor(id);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                try
                {
                    writer.Write(path, Text(document));
                }
                catch
                {
                    // The file may hold either version now, so the next reader asks the disk.
                    _documents.TryRemove(id, out _);
                    throw;
                }
            }
            _documents[id] = document;
        }
    }

    private static string Text(TDocument document) => JsonSerializer.Serialize(document, Json);

    private string PathFor(string id) => Path.Combine(configuration["TaskRepository"]
        ?? throw new InvalidOperationException("TaskRepository is required."), folder,
        Uri.EscapeDataString(id) + ".json");
}
