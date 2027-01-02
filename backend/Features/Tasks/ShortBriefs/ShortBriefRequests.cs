using System.Collections.Concurrent;
using System.Threading.Channels;

namespace AgentStudio.Tasks;

/// <summary>
/// AGT-5865: finished cards whose short brief a person asked for by opening the Brief tab. One entry
/// per card, so several open pages share one call. <see cref="CardShortVersionWorker"/> serves them.
/// The list lives in memory: after a restart the next opening asks again.
/// </summary>
internal sealed class ShortBriefRequests
{
    /// <summary>A model gets this many tries for one brief. A changed brief starts again.</summary>
    internal const int Tries = 3;

    private readonly ConcurrentDictionary<string, TaskInfo> _waiting = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (string BriefHash, int Count, string? Refusal)> _tries = new(StringComparer.Ordinal);
    private readonly Channel<bool> _wake = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
    { FullMode = BoundedChannelFullMode.DropWrite });

    /// <summary>False on a host that does not run the worker. Nobody would serve a request there.</summary>
    public bool Served { get; set; }

    public bool IsWaiting(string taskKey) => _waiting.ContainsKey(taskKey);
    public IReadOnlyList<TaskInfo> Waiting => _waiting.Values.ToArray();

    public void Add(TaskInfo card)
    {
        if (_waiting.TryAdd(card.TaskKey, card)) _wake.Writer.TryWrite(true);
    }

    public void Remove(TaskInfo card) => _waiting.TryRemove(card.TaskKey, out _);

    public async Task WaitAsync(CancellationToken ct) => await _wake.Reader.ReadAsync(ct);

    /// <summary>Counts an answer that was not stored. <paramref name="refusal"/> is null when the answer itself was good.</summary>
    public void CountTry(TaskInfo card, string briefHash, string? refusal) => _tries.AddOrUpdate(card.TaskKey,
        _ => (briefHash, 1, refusal), (_, last) => (briefHash, last.BriefHash == briefHash ? last.Count + 1 : 1, refusal));

    /// <summary>Why the last answer for this brief was refused. The next call tells the model.</summary>
    public string? LastRefusal(TaskInfo card, string briefHash) =>
        _tries.TryGetValue(card.TaskKey, out var last) && last.BriefHash == briefHash ? last.Refusal : null;

    public bool GaveUp(TaskInfo card, string briefHash) =>
        _tries.TryGetValue(card.TaskKey, out var last) && last.BriefHash == briefHash && last.Count >= Tries;
}
