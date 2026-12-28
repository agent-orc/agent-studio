using System.Collections.Concurrent;
using System.Text.Json;
using AgentStudio.Infrastructure.Persistence;

namespace AgentStudio.Operator;

/// <summary>
/// The last measurement of one project and one value per number and UTC day.
/// <see cref="Filled"/> names the stages whose past days were already read from existing data.
/// </summary>
internal sealed record ProjectBriefDocument(DateTimeOffset MeasuredAtUtc, IReadOnlyList<BriefMeasurement> Numbers,
    IReadOnlyList<string> Unread, IReadOnlyList<string> Filled,
    IReadOnlyDictionary<string, IReadOnlyDictionary<string, double>> Days);

/// <summary>
/// One file per project under <c>&lt;TaskRepository&gt;/project-brief/</c>, named by the project id so a
/// rename keeps the history. Requests read the copy in memory.
/// </summary>
internal sealed class ProjectBriefStore(IConfiguration configuration, IAtomicJsonFileWriter writer,
    ILogger<ProjectBriefStore> logger)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly ConcurrentDictionary<string, ProjectBriefDocument?> _documents = new(StringComparer.Ordinal);
    private readonly object _gate = new();

    /// <summary>
    /// Null before the first measurement. A file that is no valid document is kept beside the new one.
    /// A file that cannot be read now throws, so a passing fault never replaces the history.
    /// </summary>
    internal ProjectBriefDocument? Load(string projectId)
    {
        if (_documents.TryGetValue(projectId, out var known)) return known;
        lock (_gate)
        {
            if (_documents.TryGetValue(projectId, out known)) return known;
            var path = PathFor(projectId);
            ProjectBriefDocument? document = null;
            if (File.Exists(path))
            {
                try
                {
                    document = JsonSerializer.Deserialize<ProjectBriefDocument>(File.ReadAllText(path), Json);
                    if (document is null or { Numbers: null } or { Unread: null } or { Filled: null } or { Days: null })
                        throw new JsonException("The project brief is incomplete.");
                }
                catch (JsonException exception)
                {
                    document = null;
                    File.Copy(path, path + ".unreadable", overwrite: true);
                    logger.LogWarning(exception, "project-brief file unreadable project={Project}; a copy is kept and the history starts again",
                        projectId);
                }
            }
            return _documents[projectId] = document;
        }
    }

    /// <summary>Makes a measurement visible after it is stored. Equal values are not written again.</summary>
    internal void Save(string projectId, ProjectBriefDocument document)
    {
        lock (_gate)
        {
            if (Load(projectId) is not { } previous
                || Text(previous with { MeasuredAtUtc = document.MeasuredAtUtc }) != Text(document))
            {
                var path = PathFor(projectId);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                try
                {
                    writer.Write(path, Text(document));
                }
                catch
                {
                    // The file may hold either version now, so the next reader asks the disk.
                    _documents.TryRemove(projectId, out _);
                    throw;
                }
            }
            _documents[projectId] = document;
        }
    }

    private static string Text(ProjectBriefDocument document) => JsonSerializer.Serialize(document, Json);

    private string PathFor(string projectId) => Path.Combine(configuration["TaskRepository"]
        ?? throw new InvalidOperationException("TaskRepository is required."), "project-brief",
        Uri.EscapeDataString(projectId) + ".json");
}
