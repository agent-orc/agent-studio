using System.Text.Json;
using AgentStudio.Infrastructure.Persistence;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Integration;

/// <summary>The project's durable result publication receipts and operator dispositions.</summary>
public sealed class ResultPushJournal
{
    internal const string DeliveryKind = "result-push-unsecured";
    internal const string IncidentKind = "result-push-incident";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly TimeSpan IncidentWindow = TimeSpan.FromMinutes(10);
    private readonly object _gate = new();
    // One projection per project journal, valid while the file is unchanged (AGT-5413).
    private readonly Dictionary<string, (long Length, long WriteTicks, ResultPushProjection Projection)> _projections =
        new(FileSystemPathComparer.Instance);

    internal void Record(string watchPath, string taskKey, ResultPushReceipt receipt, long? cursor = null)
    {
        lock (_gate)
        {
            var row = new JournalEntry(receipt.AtUtc, taskKey, receipt, Cursor: cursor);
            Append(watchPath, row, previous => cursor is not null
                ? previous.Cursor == cursor
                : previous.Receipt is { } prior && previous.Cursor is null
                    && ReceiptId(prior) == ReceiptId(receipt) && (prior.Refusal is null) == (receipt.Refusal is null));
        }
    }

    internal long Cursor(string watchPath)
    {
        lock (_gate) return Read(watchPath).Select(row => row.Cursor ?? 0).DefaultIfEmpty().Max();
    }

    internal bool DisposeDelivery(string watchPath, string deliveryId, string actor, string reason, DateTime atUtc)
    {
        lock (_gate)
        {
            var rows = Read(watchPath);
            if (rows.Any(row => row.DispositionId == deliveryId)) return true;
            if (!Project(rows).Deliveries.Any(delivery => delivery.Id == deliveryId && delivery.IsOpen))
                return false;
            Append(watchPath, new JournalEntry(atUtc, null, null, deliveryId, actor, reason),
                row => row.DispositionId == deliveryId);
            return true;
        }
    }

    internal ResultPushProjection Project(string watchPath)
    {
        lock (_gate)
        {
            var file = new FileInfo(PathFor(watchPath));
            if (!file.Exists)
            {
                _projections.Remove(watchPath);
                return new([], []);
            }
            var (length, writeTicks) = (file.Length, file.LastWriteTimeUtc.Ticks);
            if (_projections.TryGetValue(watchPath, out var known) && known.Length == length && known.WriteTicks == writeTicks)
                return known.Projection;
            var projection = Project(Read(watchPath));
            _projections[watchPath] = (length, writeTicks, projection);
            return projection;
        }
    }

    private static ResultPushProjection Project(IReadOnlyList<JournalEntry> rows)
    {
        var deliveries = new Dictionary<string, ResultPushDelivery>(StringComparer.Ordinal);
        var open = new Dictionary<PushTarget, List<ResultPushDelivery>>();
        var recentFailures = new Dictionary<PushTarget, List<ResultPushDelivery>>();
        var incidents = new List<ResultPushIncident>();
        var active = new Dictionary<PushTarget, ResultPushIncident>();

        // Dispositions are appended after the rejection they acknowledge. A
        // runner clock ahead of the server must not reverse that dependency.
        var rejectedAt = rows.Where(row => row.Receipt?.Refusal is not null)
            .GroupBy(row => ReceiptId(row.Receipt!))
            .ToDictionary(group => group.Key, group => group.Min(row => row.AtUtc), StringComparer.Ordinal);
        var priorRejectionTimes = new Dictionary<PushRef, DateTime>();
        var verifications = new HashSet<ResultPushReceipt>();
        // Compute dependencies in append order before sorting by event time.
        // A verification appended after a matching rejection may carry an
        // earlier timestamp if the runner clock moved backwards.
        var replay = rows
            .Where(row => row.Receipt is not { Refusal: null } verified || verifications.Add(verified))
            .Select(row => (Row: row, At: ReplayTime(row)))
            .OrderBy(item => item.At);
        foreach (var (row, replayTime) in replay)
        {
            if (row.DispositionId is { } disposition)
            {
                if (deliveries.TryGetValue(disposition, out var delivery) && delivery.IsOpen)
                    Resolve(delivery, replayTime, $"Disposition by {row.Actor}. {row.Reason}");
                continue;
            }

            if (row.Receipt is not { } receipt) continue;
            var target = TargetOf(receipt);
            if (receipt.Refusal is null)
            {
                if (!open.TryGetValue(target, out var pending)) continue;
                foreach (var delivery in pending.Where(item => item.Receipt.Ref == receipt.Ref
                             && item.Receipt.LocalSha == receipt.LocalSha).ToArray())
                    Resolve(delivery, replayTime, "The remote ref was verified at the retained commit.");
                continue;
            }

            var id = ReceiptId(receipt);
            if (deliveries.ContainsKey(id)) continue;
            var failed = new ResultPushDelivery(id, row.TaskKey!, receipt);
            deliveries.Add(id, failed);
            if (!open.TryGetValue(target, out var unresolved))
                open.Add(target, unresolved = []);
            unresolved.Add(failed);
            if (active.TryGetValue(target, out var incident))
            {
                incident.Deliveries.Add(failed);
                continue;
            }

            if (!recentFailures.TryGetValue(target, out var recent))
                recentFailures.Add(target, recent = []);
            recent.RemoveAll(item => row.AtUtc - item.Receipt.AtUtc > IncidentWindow);
            var corroborated = recent.Any(item => item.Receipt.AttemptId != receipt.AttemptId);
            recent.Add(failed);
            if (!corroborated) continue;
            var opened = new ResultPushIncident("result-push-incident:" + id,
                receipt.Repository, receipt.Remote, row.AtUtc, unresolved.Union(recent).ToList());
            active.Add(target, opened);
            incidents.Add(opened);
        }

        return new([.. deliveries.Values], incidents);

        DateTime ReplayTime(JournalEntry row)
        {
            if (row.DispositionId is { } id && rejectedAt.TryGetValue(id, out var rejected))
                return rejected > row.AtUtc ? rejected : row.AtUtc;
            if (row.Receipt is not { } receipt) return row.AtUtc;

            var target = new PushRef(TargetOf(receipt), receipt.Ref, receipt.LocalSha);
            var prior = priorRejectionTimes.GetValueOrDefault(target);
            if (receipt.Refusal is not null)
            {
                var firstRejection = rejectedAt[ReceiptId(receipt)];
                if (firstRejection > prior) priorRejectionTimes[target] = firstRejection;
                return row.AtUtc;
            }
            return prior > row.AtUtc ? prior : row.AtUtc;
        }

        void Resolve(ResultPushDelivery delivery, DateTime atUtc, string reason)
        {
            delivery.ResolvedAtUtc = atUtc;
            delivery.Resolution = reason;
            var target = TargetOf(delivery.Receipt);
            var pending = open[target];
            pending.Remove(delivery);
            if (pending.Count == 0 && active.Remove(target, out var incident))
            {
                incident.ClosedAtUtc = atUtc;
                recentFailures.Remove(target);
            }
        }
    }

    private static PushTarget TargetOf(ResultPushReceipt receipt) => new(receipt.Repository, receipt.Remote);

    private static string ReceiptId(ResultPushReceipt receipt) => AttemptAuthorityService.Hash(
        $"{receipt.AttemptId}\n{receipt.Repository}\n{receipt.Remote}\n{receipt.Ref}\n{receipt.LocalSha}");

    private static string PathFor(string watchPath) => Path.Combine(watchPath, ".orchestrator", "result-push.jsonl");

    private static void Append(string watchPath, JournalEntry row, Predicate<JournalEntry> matches)
    {
        var path = PathFor(watchPath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        DurableJsonlProjection.AppendOnce(path, row, matches, Json, Json);
    }

    private static IReadOnlyList<JournalEntry> Read(string watchPath)
    {
        var path = PathFor(watchPath);
        if (!File.Exists(path)) return [];
        var rows = new List<JournalEntry>();
        foreach (var line in File.ReadLines(path))
        {
            try
            {
                if (JsonSerializer.Deserialize<JournalEntry>(line, Json) is { } row) rows.Add(row);
            }
            catch (JsonException ex)
            {
                SilentCatch.Note(ex, "Result push journal can contain a torn receipt after restart.");
            }
        }
        return rows;
    }

    private readonly record struct PushTarget(string Repository, string Remote);
    private readonly record struct PushRef(PushTarget Target, string Ref, string LocalSha);
    private sealed record JournalEntry(DateTime AtUtc, string? TaskKey, ResultPushReceipt? Receipt,
        string? DispositionId = null, string? Actor = null, string? Reason = null, long? Cursor = null);
}

internal sealed record ResultPushProjection(
    IReadOnlyList<ResultPushDelivery> Deliveries, IReadOnlyList<ResultPushIncident> Incidents);

internal sealed record ResultPushDelivery(string Id, string TaskKey, ResultPushReceipt Receipt)
{
    public DateTime? ResolvedAtUtc { get; set; }
    public string? Resolution { get; set; }
    public bool IsOpen => ResolvedAtUtc is null;
}

internal sealed record ResultPushIncident(
    string Id, string Repository, string Remote, DateTime OpenedAtUtc, List<ResultPushDelivery> Deliveries)
{
    public DateTime? ClosedAtUtc { get; set; }
}
