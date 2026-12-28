namespace AgentStudio.Cli;

/// <summary>
/// The output of one CLI run at one moment. <see cref="FirstLine"/> is the
/// number of the first entry of <see cref="Lines"/> since the run started, so
/// a line keeps its number after older lines were dropped.
/// </summary>
public sealed record CliOutputSnapshot(string RunId, long FirstLine, List<CliOutputLine> Lines);

internal static class CliOutputSnapshots
{
    /// <summary>Lines without a tracked run; their first timestamp tells two runs apart.</summary>
    internal static CliOutputSnapshot Persisted(List<CliOutputLine> lines)
        => new(lines.Count == 0 ? string.Empty : $"persisted-{lines[0].Timestamp.Ticks}", 0, lines);
}

/// <summary>
/// The bounded in-memory output of one run. The reader threads of the CLI
/// append while API requests read, so both go through one lock.
/// </summary>
internal sealed class CliOutputBuffer
{
    internal const int Capacity = 5000;

    private readonly object _gate = new();
    private readonly List<CliOutputLine> _lines = [];
    private readonly string _runId = Guid.NewGuid().ToString("N");
    private long _dropped;

    public void Add(CliOutputLine line)
    {
        lock (_gate)
        {
            _lines.Add(line);
            var excess = _lines.Count - Capacity;
            if (excess <= 0) return;
            _lines.RemoveRange(0, excess);
            _dropped += excess;
        }
    }

    /// <summary>Restores recovered lines in full; the next <see cref="Add"/> applies the bound.</summary>
    public void AddRange(IEnumerable<CliOutputLine> lines)
    {
        lock (_gate) _lines.AddRange(lines);
    }

    public List<CliOutputLine> ToList()
    {
        lock (_gate) return [.. _lines];
    }

    public CliOutputSnapshot Snapshot()
    {
        lock (_gate) return new(_runId, _dropped, [.. _lines]);
    }
}
