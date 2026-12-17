using System.Text.Json;

namespace AgentStudio.Telemetry;

/// <summary>Durable, atomic intake handoff. A staged file survives a process exit until its store transaction commits.</summary>
internal sealed class TelemetryBatchJournal
{
    private readonly string _root;
    private readonly ITelemetryDurability _durability;
    private long _nextOrder;

    public TelemetryBatchJournal(string root, ITelemetryDurability durability)
    {
        _root = Path.Combine(root, "pending");
        _durability = durability;
        Directory.CreateDirectory(_root);
        _durability.FlushParentDirectory(_root);
        _durability.FlushParentDirectory(Path.GetDirectoryName(_root)!);
        foreach (var temporary in Directory.EnumerateDirectories(_root, "*.group.tmp"))
            Directory.Delete(temporary, recursive: true);
        foreach (var completed in StageFiles("*.done")) File.Delete(completed);
        foreach (var group in Directory.EnumerateDirectories(_root, "*.group"))
            RemoveEmptyGroup(group);
        _nextOrder = StageFiles("*.json").Select(path => OrderOf(Path.GetFileNameWithoutExtension(path)))
            .DefaultIfEmpty().Max();
    }

    private IEnumerable<string> StageFiles(string pattern)
        => Directory.EnumerateFiles(_root, pattern).Concat(
            Directory.EnumerateDirectories(_root, "*.group").SelectMany(group => Directory.EnumerateFiles(group, pattern)));

    public IEnumerable<TelemetryIngestBatch> Recover()
        => StageFiles("*.json").OrderBy(path => OrderOf(Path.GetFileNameWithoutExtension(path)))
            .ThenBy(path => path, StringComparer.Ordinal).Select(Read);

    public IReadOnlyList<TelemetryIngestBatch> Stage(IReadOnlyList<(TelemetryIngestBatch Batch, Func<string, string> Mask)> batches)
    {
        if (batches.Count == 1) return [Stage(batches[0].Batch, batches[0].Mask, null)];

        // Publish the whole request in one rename. Only published groups are
        // recovered, and each child can then use the existing replay protocol.
        var group = $"{Guid.NewGuid():N}.group";
        var destination = Path.Combine(_root, group);
        var temporary = destination + ".tmp";
        Directory.CreateDirectory(temporary);
        try
        {
            var staged = batches.Select(item => Stage(item.Batch, item.Mask, group, temporary)).ToArray();
            _durability.MoveStagedFile(temporary, destination);
            return staged;
        }
        finally
        {
            if (Directory.Exists(temporary)) Directory.Delete(temporary, recursive: true);
        }
    }

    private TelemetryIngestBatch Stage(TelemetryIngestBatch batch, Func<string, string> mask, string? group, string? folder = null)
    {
        var staged = batch with
        {
            Metrics = batch.Metrics.Select(item => item with
                { Attributes = item.Attributes.MapText(mask) }).ToArray(),
            Logs = batch.Logs.Select(item => item with
                { Body = mask(item.Body), SeverityText = mask(item.SeverityText),
                    EventName = item.EventName is null ? null : mask(item.EventName),
                    Attributes = item.Attributes.MapText(mask) }).ToArray(),
            Spans = batch.Spans.Select(item => item with
                { Name = mask(item.Name), Attributes = item.Attributes.MapText(mask) }).ToArray()
        };
        var id = $"{++_nextOrder:D20}-{Guid.NewGuid():N}";
        staged = staged with { StageId = group is null ? id : group + "/" + id };
        var path = Path.Combine(folder ?? _root, id + ".json");
        var temporary = path + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, ToWire(staged));
                stream.Flush(flushToDisk: true);
            }
            _durability.MoveStagedFile(temporary, path);
            return staged;
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    public void Complete(TelemetryIngestBatch batch)
    {
        if (batch.StageId is not null)
        {
            var staged = PathFor(batch.StageId);
            var completed = staged + ".done";
            // Persist the rename before the SQLite replay marker is removed. A
            // crash may leave a .done file, but it cannot replay that batch.
            if (File.Exists(staged)) _durability.MoveStagedFile(staged, completed);
            if (File.Exists(completed)) File.Delete(completed);
            if (batch.StageId.Contains('/')) RemoveEmptyGroup(Path.GetDirectoryName(staged)!);
        }
    }

    private static void RemoveEmptyGroup(string group)
    {
        if (Directory.Exists(group) && !Directory.EnumerateFileSystemEntries(group).Any()) Directory.Delete(group);
    }

    private static long OrderOf(string stageId)
        => stageId.Length > 21 && stageId[20] == '-' && long.TryParse(stageId[..20], out var order)
            ? order : 0; // Legacy UUID stages have no recoverable intake order.

    private TelemetryIngestBatch Read(string path)
    {
        using var stream = File.OpenRead(path);
        var wire = JsonSerializer.Deserialize<BatchWire>(stream) ?? throw new InvalidDataException($"Empty telemetry batch: {path}");
        var id = Path.GetFileNameWithoutExtension(path);
        var folder = Path.GetDirectoryName(path);
        if (folder != _root) id = Path.GetFileName(folder) + "/" + id;
        return new TelemetryIngestBatch(wire.Environment,
            wire.Metrics.Select(item => new MetricSample(item.Name, item.Unit, item.Kind, item.Temporality,
                TelemetryAttributes.ParseJson(item.Attributes), item.TimeUnixNano, item.StartTimeUnixNano,
                item.Value, item.Count, item.Min, item.Max, item.IsMonotonic)).ToList(),
            wire.Logs.Select(item => new TelemetryLogRecord(item.TimeUnixNano, item.SeverityNumber,
                item.SeverityText, item.Body, TelemetryAttributes.ParseJson(item.Attributes), item.TraceId,
            item.SpanId, item.EventName)).ToList(), wire.EstimatedBytes, wire.StoredBytes, id)
        {
            UnmappedNamespaces = wire.UnmappedNamespaces,
            Spans = (wire.Spans ?? []).Select(item => new TelemetrySpanRecord(item.TraceId, item.SpanId,
                item.ParentSpanId, item.Name, item.Kind, item.StartUnixNano, item.EndUnixNano, item.Failed,
                TelemetryAttributes.ParseJson(item.Attributes))).ToList()
        };
    }

    private static BatchWire ToWire(TelemetryIngestBatch batch)
        => new(batch.Environment,
            batch.Metrics.Select(item => new MetricWire(item.Name, item.Unit, item.Kind, item.Temporality,
                item.Attributes.Json, item.TimeUnixNano, item.StartTimeUnixNano, item.Value, item.Count,
                item.Min, item.Max, item.IsMonotonic)).ToArray(),
            batch.Logs.Select(item => new LogWire(item.TimeUnixNano, item.SeverityNumber, item.SeverityText,
                item.Body, item.Attributes.Json, item.TraceId, item.SpanId, item.EventName)).ToArray(),
            batch.EstimatedBytes, batch.StoredBytes,
            batch.Spans.Select(item => new SpanWire(item.TraceId, item.SpanId, item.ParentSpanId,
                item.Name, item.Kind, item.StartUnixNano, item.EndUnixNano, item.Failed, item.Attributes.Json)).ToArray(), batch.UnmappedNamespaces);

    private string PathFor(string id) => Path.Combine(_root, id + ".json");

    private sealed record BatchWire(TelemetryEnvironmentKey Environment, MetricWire[] Metrics, LogWire[] Logs,
        long EstimatedBytes, long StoredBytes, SpanWire[]? Spans, IReadOnlyDictionary<string, int>? UnmappedNamespaces);
    private sealed record MetricWire(string Name, string Unit, MetricKind Kind, MetricTemporality Temporality,
        string Attributes, long TimeUnixNano, long StartTimeUnixNano, double Value, double Count,
        double? Min, double? Max, bool IsMonotonic);
    private sealed record LogWire(long TimeUnixNano, int SeverityNumber, string SeverityText, string Body,
        string Attributes, string? TraceId, string? SpanId, string? EventName);
    private sealed record SpanWire(string TraceId, string SpanId, string? ParentSpanId, string Name, string Kind,
        long StartUnixNano, long EndUnixNano, bool Failed, string Attributes);
}
