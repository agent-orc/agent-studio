using System.Globalization;
using System.Text.Json;
using AgentStudio.Infrastructure.Persistence;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.Runner;
using AgentStudio.Shared;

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

    private sealed record Pending(DateTime At, ToolUseDigest Digest, List<ToolUseOutlierEvent>? Deferred = null);

    // The intent precedes the digest. A torn append has no matching row. If publication succeeded
    // before interruption, the journal's evaluation key makes the retry a no-op.
    private List<ToolUseOutlierEvent> RecoverPending(Func<DateTime, bool> canDefer)
    {
        if (!File.Exists(PendingPath)) return [];
        var pending = JsonSerializer.Deserialize<Pending>(File.ReadAllText(PendingPath), Json)
            ?? throw new InvalidDataException("Missing tool-use evaluation.");
        var events = pending.Deferred ?? [];
        events.AddRange(Evaluate(pending));
        var deferred = new List<ToolUseOutlierEvent>();
        foreach (var day in events.GroupBy(row => row.At.Date).OrderBy(group => group.Key))
        {
            try
            {
                PublishDay(day.Key, day);
            }
            catch (Exception ex) when (IsPublicationFailure(ex) && canDefer(day.Key))
            {
                SilentCatch.Warn(ex, "ToolUseDigestStore: retaining unpublished crossings for retry.");
                deferred.AddRange(day);
            }
        }
        // Keep the original intent until all days publish or the next append carries the failures forward.
        if (deferred.Count == 0) File.Delete(PendingPath);
        return deferred;
    }

    private static bool IsPublicationFailure(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException;

    private List<ToolUseOutlierEvent> Evaluate(Pending pending)
    {
        var digest = pending.Digest;
        var now = pending.At;
        var reference = $"{ToolUseOutlierPolicy.EventType}:{digest.AttemptId}:{Utc(digest.ComputedAt).Ticks}";
        if (pending.Deferred?.Any(row => row.Ref == reference) == true) return [];

        // The store uses [from, to). The 24-hour sample is (now - window, now].
        var attempts = Read((now - ToolUseOutlierPolicy.Window).AddTicks(1), now.AddTicks(1), digest.WatchPath);
        if (!attempts.Any(row => row.AttemptId == digest.AttemptId && row.ComputedAt == Utc(digest.ComputedAt)))
            return [];
        var crossings = MonolithTransitionAdapter.ToolUseCrossings(attempts.Count, ToolUseWeeklyFold.Measures(attempts));
        if (crossings.Count == 0) return [];

        var calibration = MonolithTransitionAdapter.ToolUseRecordingOnly(DeployedAt, now);
        return crossings.Select(measure => new ToolUseOutlierEvent(ToolUseOutlierPolicy.EventType,
            reference, now, digest.WatchPath, measure.Id, measure.Value, measure.Threshold,
            attempts.Count, calibration)).ToList();
    }

    private void PublishDay(DateTime day, IEnumerable<ToolUseOutlierEvent> crossings)
    {
        // An attempt can be evaluated on either UTC day touched by its 24-hour window.
        var events = ReadDay(day);
        var published = events.Concat(ReadDay(day.AddDays(-1))).Select(row => row.Ref).ToHashSet();
        var before = events.Count;
        events.AddRange(crossings.Where(row => !published.Contains(row.Ref)));
        if (events.Count > before) _writer.WriteJson(DayPath(day), events, Json);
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
            // A failed publication on a requested day would make the result incomplete.
            RecoverPending(day => day < since.Date || day > until.Date);
            var events = new List<ToolUseOutlierEvent>();
            for (var day = since.Date; day <= until.Date; day = day.AddDays(1))
                events.AddRange(ReadDay(day).Where(row => row.At >= since && row.At <= until));
            return events;
        }
    }
}
