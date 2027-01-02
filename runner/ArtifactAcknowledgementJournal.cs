using System.Text;
using System.Text.Json;

namespace AgentRunner;

/// <summary>
/// Host-local record of the result files the server acknowledged for one run
/// attempt. A restarted runner sends only the files that are missing here
/// (AGT-5484). It lies beside the evidence copy of the attempt, not inside it.
/// </summary>
internal sealed class ArtifactAcknowledgementJournal
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly string _path;
    private readonly HashSet<Entry> _entries = [];

    private sealed record Entry(string Path, string Sha256);

    private ArtifactAcknowledgementJournal(string path) => _path = path;

    public static ArtifactAcknowledgementJournal Open(string workDir, string taskKey, string attemptId)
    {
        var evidence = RemoteTaskRunner.AttemptEvidenceDir(workDir, taskKey, attemptId);
        var journal = new ArtifactAcknowledgementJournal(
            Path.Combine(Path.GetDirectoryName(evidence)!, "acknowledged.jsonl"));
        if (!File.Exists(journal._path)) return journal;
        foreach (var line in File.ReadLines(journal._path))
        {
            // A line torn by a crash names no file; that file is sent again and
            // the server recognizes it.
            try
            {
                if (JsonSerializer.Deserialize<Entry>(line, Json) is { Path: not null, Sha256: not null } entry)
                    journal._entries.Add(entry);
            }
            catch (JsonException)
            {
            }
        }
        return journal;
    }

    public bool Contains(ArtifactTransferCandidate file)
        => file.Sha256 is not null && _entries.Contains(new Entry(file.RelativePath, file.Sha256));

    public void Record(IEnumerable<ArtifactTransferCandidate> files)
    {
        var added = files.Select(file => new Entry(file.RelativePath, file.Sha256!)).Where(_entries.Add).ToList();
        if (added.Count == 0) return;
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        using var stream = new FileStream(_path, FileMode.Append, FileAccess.Write, FileShare.Read);
        // The leading newline closes a line that a crash tore.
        stream.Write(Encoding.UTF8.GetBytes("\n" + string.Join('\n',
            added.Select(entry => JsonSerializer.Serialize(entry, Json))) + "\n"));
        stream.Flush(flushToDisk: true);
    }
}
