using System.Globalization;
using System.Text.Json;
using AgentStudio.Infrastructure.Persistence;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.Runner;

namespace AgentStudio.Projects;

// One event per crossed class. Classes from a single evaluation share an alarm reference.
internal sealed record ToolUseOutlierEvent(string Type, string Ref, DateTime At, string Project,
    string Class, double Value, double Threshold, int Attempts, bool Calibration);

public sealed partial class ToolUseDigestStore
{
    private readonly TimeProvider _time;
    private readonly AtomicJsonFileWriter _writer = new();
    private string OutlierRoot => Path.Combine(_root, "outliers");
    private string PendingPath => Path.Combine(OutlierRoot, "pending.json");
    private string DayPath(DateTime day) => Path.Combine(OutlierRoot,
        day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".json");

    internal DateTime DeployedAt { get; }

    private DateTime DeploymentTime()
    {
        var path = Path.Combine(OutlierRoot, "deployed.json");
        if (File.Exists(path)) return JsonSerializer.Deserialize<DateTime>(File.ReadAllText(path), Json);
        var now = _time.GetUtcNow().UtcDateTime;
        _writer.WriteJson(path, now, Json);
        return now;
    }

    private static bool InWindow(ToolUseDigest row, DateTime now) =>
        Utc(row.StartedAt) > now - ToolUseOutlierPolicy.Window && Utc(row.StartedAt) <= now;

    private sealed record Pending(DateTime At, ToolUseDigest Digest);

    // The intent precedes the digest. A torn append has no matching row. If publication succeeded
    // before interruption, the journal's evaluation key makes the retry a no-op.
    private void RecoverPending()
    {
        if (!File.Exists(PendingPath)) return;
        var pending = JsonSerializer.Deserialize<Pending>(File.ReadAllText(PendingPath), Json)
            ?? throw new InvalidDataException("Missing tool-use evaluation.");
        var digest = pending.Digest;
        var path = PathFor(DayOf(digest.StartedAt));
        if (File.Exists(path) && ReadFile(path).Any(row =>
            row.AttemptId == digest.AttemptId && row.ComputedAt == Utc(digest.ComputedAt)))
            Evaluate(digest, pending.At);
        File.Delete(PendingPath);
    }

    private void Evaluate(ToolUseDigest digest, DateTime now)
    {
        // The store uses [from, to). The 24-hour sample is (now - window, now].
        var attempts = Read((now - ToolUseOutlierPolicy.Window).AddTicks(1), now.AddTicks(1), digest.WatchPath);
        if (!attempts.Any(row => row.AttemptId == digest.AttemptId && row.ComputedAt == Utc(digest.ComputedAt)))
            return;
        var crossings = MonolithTransitionAdapter.ToolUseCrossings(attempts.Count, ToolUseWeeklyFold.Measures(attempts));
        if (crossings.Count == 0) return;

        var events = ReadDay(now);
        var reference = $"{ToolUseOutlierPolicy.EventType}:{digest.AttemptId}:{Utc(digest.ComputedAt).Ticks}";
        if (events.Any(row => row.Ref == reference)) return;
        var calibration = MonolithTransitionAdapter.ToolUseRecordingOnly(DeployedAt, now);
        foreach (var measure in crossings)
            events.Add(new(ToolUseOutlierPolicy.EventType, reference, now, digest.WatchPath,
                measure.Id, measure.Value, measure.Threshold, attempts.Count, calibration));
        _writer.WriteJson(DayPath(now), events, Json);
    }

    private List<ToolUseOutlierEvent> ReadDay(DateTime day)
    {
        var path = DayPath(day);
        return File.Exists(path) ? JsonSerializer.Deserialize<List<ToolUseOutlierEvent>>(File.ReadAllText(path), Json)
            ?? throw new InvalidDataException("Missing tool-use events.") : [];
    }

    internal IReadOnlyList<ToolUseOutlierEvent> Outliers(DateTime since, DateTime until)
    {
        lock (_writeGate)
        {
            RecoverPending();
            var events = new List<ToolUseOutlierEvent>();
            for (var day = since.Date; day <= until.Date; day = day.AddDays(1))
                events.AddRange(ReadDay(day).Where(row => row.At >= since && row.At <= until));
            return events;
        }
    }
}
