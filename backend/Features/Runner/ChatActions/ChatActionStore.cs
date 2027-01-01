using System.Collections.Concurrent;
using System.Text.Json;
using AgentStudio.Orchestrator;

namespace AgentStudio.Runner;

/// <summary>
/// Studio-side store of chat action proposals, one append-only JSONL file per
/// chat context under <c>&lt;watchPath&gt;/.orchestrator/chat-actions/</c>.
/// Each line is a full snapshot of one proposal; the last snapshot of an id
/// wins. Transcript turns stay unchanged in both transcript stores (local
/// JSONL and the Task Server); reads attach the proposals to their turn by
/// turn id.
/// </summary>
public sealed class ChatActionStore
{
    private static readonly ConcurrentDictionary<string, object> Gates = new(StringComparer.Ordinal);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly ILogger<ChatActionStore> _logger;

    public ChatActionStore(ILogger<ChatActionStore> logger) => _logger = logger;

    internal static string PathFor(string watchPath, string contextKey)
        => Path.Combine(watchPath, ".orchestrator", "chat-actions", OrchestratorContextKey.Encode(contextKey) + ".jsonl");

    public void Add(string watchPath, string contextKey, IEnumerable<ChatActionProposal> proposals)
    {
        var path = PathFor(watchPath, contextKey);
        lock (Gate(path))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            foreach (var proposal in proposals)
                File.AppendAllText(path, JsonSerializer.Serialize(proposal, Json) + "\n");
        }
    }

    public IReadOnlyList<ChatActionProposal> Read(string watchPath, string contextKey)
    {
        var path = PathFor(watchPath, contextKey);
        lock (Gate(path)) return ReadUnlocked(path).Values.ToArray();
    }

    public ChatActionProposal? Find(string watchPath, string contextKey, string id)
    {
        var path = PathFor(watchPath, contextKey);
        lock (Gate(path)) return ReadUnlocked(path).GetValueOrDefault(id);
    }

    /// <summary>
    /// Applies <paramref name="change"/> to the current snapshot under the
    /// file's lock. A null change writes nothing. Returns the snapshot after
    /// the call and whether this call wrote it, so exactly one of two
    /// concurrent approvals wins a status transition.
    /// </summary>
    public (ChatActionProposal? Current, bool Applied) Update(
        string watchPath, string contextKey, string id, Func<ChatActionProposal, ChatActionProposal?> change)
    {
        var path = PathFor(watchPath, contextKey);
        lock (Gate(path))
        {
            var current = ReadUnlocked(path).GetValueOrDefault(id);
            if (current is null) return (null, false);
            var next = change(current);
            if (next is null) return (current, false);
            File.AppendAllText(path, JsonSerializer.Serialize(next, Json) + "\n");
            return (next, true);
        }
    }

    private Dictionary<string, ChatActionProposal> ReadUnlocked(string path)
    {
        var result = new Dictionary<string, ChatActionProposal>(StringComparer.Ordinal);
        if (!File.Exists(path)) return result;
        foreach (var line in File.ReadLines(path))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            try
            {
                if (JsonSerializer.Deserialize<ChatActionProposal>(line, Json) is { Id.Length: > 0 } proposal)
                {
                    // Keep the first position of an id so proposals stay in reply order.
                    result[proposal.Id] = proposal;
                }
            }
            catch (JsonException exception)
            {
                _logger.LogWarning(exception, "[chat-actions] skipped an unreadable line in {Path}", path);
            }
        }
        return result;
    }

    private static object Gate(string path) => Gates.GetOrAdd(path, _ => new object());
}
