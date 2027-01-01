using System.Diagnostics;
using System.Text.Json;
using AgentStudio.Git;

namespace AgentStudio.Tasks;

/// <summary>Opt-in, bounded diagnostics for a single task-detail read.</summary>
internal sealed class TaskSwitchTrace
{
    private static readonly AsyncLocal<TaskSwitchTrace?> Ambient = new();
    private static readonly string[] StageNames =
    [
        "index.lookup", "index.wait", "index.refresh", "task.json", "sidecar.status",
        "sidecar.prompt", "sidecar.history", "sidecar.log", "sidecar.evidence",
        "sidecar.other", "commits", "integration", "merge", "publish", "tests",
        "review", "tokens", "runtime", "dependencies", "serialize.write",
        // AGT-3088 board-read stages; "body" covers the shared-build gate wait,
        // the build and the payload serialisation.
        "snapshot", "filter", "git-freshness", "compose", "compose.review-queue",
        "compose.runtime", "compose.runner-status", "compose.cards", "compose.lease", "compose.identity", "body", "body.project", "body.sort", "body.serialize",
        "mutation.lookup", "mutation.read-current", "mutation.write", "mutation.publish", "mutation.lock", "mutation.key",
        // AGT-3709: the two costs inside "mutation.key".
        "mutation.key.floor", "mutation.key.registry",
        "mutation.index", "mutation.timeline",
        // AGT-5318: the parts of a card move, continue or attention mark.
        "lock.claim-gate", "lock.lane", "lock.card-move", "move.prepare", "move.checks", "move.admission",
        "move.lane-write", "move.board-projection", "move.follow-up", "move.provenance",
        "move.events", "move.deferred-enqueue", "continue.write", "continue.transcript", "continue.supersede", "attention.write",
        "lane.order",
        // AGT-5691: the checks inside "move.admission".
        "admission.recovery", "admission.design", "admission.lineage", "admission.content", "admission.batch-gate",
        "admission.integration", "admission.contract", "admission.claim", "admission.evidence"
    ];
    private readonly long _started = Stopwatch.GetTimestamp();
    private readonly double[] _elapsed = new double[StageNames.Length];
    private readonly int[] _counts = new int[StageNames.Length];
    private readonly int[] _fileReads = new int[StageNames.Length];
    private readonly object _gate = new();
    private readonly AsyncLocal<SpanHandle?> _activeSpan = new();
    private readonly TaskSwitchTrace? _previous;
    private int _spanCount;
    private int _workspaceScans;

    private TaskSwitchTrace(string requestId, string switchId)
    {
        RequestId = requestId;
        SwitchId = switchId;
        _previous = Ambient.Value;
        Ambient.Value = this;
    }

    public string RequestId { get; }
    public string SwitchId { get; }
    public static TaskSwitchTrace? Current => Ambient.Value;
    public static bool IsComposing => Ambient.Value?._activeSpan.Value?.Name.StartsWith("compose", StringComparison.Ordinal) == true;
    public static TaskSwitchTrace Begin(string? requestId, string? switchId) =>
        new(ParseId(requestId), ParseId(switchId));

    internal static string ParseId(string? candidate) =>
        Guid.TryParse(candidate, out var parsed) ? parsed.ToString("N") : Guid.NewGuid().ToString("N");

    public static IDisposable Span(string name)
    {
        var trace = Ambient.Value;
        if (trace == null || Array.IndexOf(StageNames, name) < 0 ||
            Interlocked.Increment(ref trace._spanCount) > 128)
            return Noop.Instance;
        var handle = new SpanHandle(trace, name, Stopwatch.GetTimestamp(), trace._activeSpan.Value);
        trace._activeSpan.Value = handle;
        return handle;
    }

    public static T Run<T>(string name, Func<T> operation)
    {
        using var span = Span(name);
        return operation();
    }

    public static void RecordMeasured(string name, long stopwatchTicks)
    {
        if (Ambient.Value is { } trace && stopwatchTicks > 0)
            trace.Record(name, stopwatchTicks * 1000.0 / Stopwatch.Frequency);
    }

    public static void FileRead()
    {
        var trace = Ambient.Value;
        var name = trace?._activeSpan.Value?.Name;
        if (name == null) return;
        var slot = Array.IndexOf(StageNames, name);
        if (slot >= 0) lock (trace!._gate) trace._fileReads[slot]++;
    }

    public static void WorkspaceScan() => Ambient.Value?.RecordWorkspaceScan();

    private void RecordWorkspaceScan() => Interlocked.Increment(ref _workspaceScans);

    public int WorkspaceScans => Volatile.Read(ref _workspaceScans);

    private void Record(string name, double elapsedMs)
    {
        var slot = Array.IndexOf(StageNames, name);
        if (slot < 0) return;
        lock (_gate)
        {
            _elapsed[slot] += Math.Max(0, elapsedMs);
            _counts[slot]++;
        }
    }

    public string Summary(string outcome, int status, long bytes, (int Spawns, long GitMs, int FileReads)? git, int gitTimeouts = 0)
    {
        var stages = new Dictionary<string, object>(StringComparer.Ordinal);
        lock (_gate)
        {
            for (var i = 0; i < StageNames.Length; i++)
                if (_counts[i] > 0) stages[StageNames[i]] = new
                {
                    ms = Math.Round(_elapsed[i], 3), count = _counts[i], files = _fileReads[i]
                };
        }
        return JsonSerializer.Serialize(new
        {
            requestId = RequestId, switchId = SwitchId, outcome, status,
            wallMs = Math.Round(Stopwatch.GetElapsedTime(_started).TotalMilliseconds, 3),
            bytes, gitSpawns = git?.Spawns, gitMs = git?.GitMs, gitTimeouts,
            workspaceScans = WorkspaceScans,
            stages
        });
    }

    public void RecordWrite(long started) => Record("serialize.write", Stopwatch.GetElapsedTime(started).TotalMilliseconds);

    public void Restore() => Ambient.Value = _previous;

    private sealed class SpanHandle(TaskSwitchTrace trace, string name, long started, SpanHandle? parent) : IDisposable
    {
        public string Name => name;
        private int _disposed;
        private double _childMs;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            var wallMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            double childMs;
            lock (this) childMs = _childMs;
            trace.Record(name, wallMs - childMs);
            if (parent != null)
                lock (parent) parent._childMs += wallMs;
            trace._activeSpan.Value = parent;
        }
    }

    private sealed class Noop : IDisposable
    {
        public static readonly Noop Instance = new();
        public void Dispose() { }
    }
}
