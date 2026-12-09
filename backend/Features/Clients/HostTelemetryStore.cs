using System.Text.Json;
using System.Text.Json.Serialization;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Clients;

public sealed record HostTelemetrySample(DateTime Timestamp, double? CpuPercent, double? Load1, double? Load5,
    double? Load15, long? MemoryUsedBytes, long? MemoryTotalBytes, long? SwapInBytesPerSecond,
    long? SwapOutBytesPerSecond, double? CpuStealPercent, double? IoWaitPercent, int CpuCores, int ActiveSlots,
    string TaskServerConnectionStatus = "unknown", DateTime? TaskServerConnectionObservedAt = null,
    DateTime? TaskServerConnectionFailureStartedAt = null, int TaskServerConnectionConsecutiveFailures = 0,
    DateTime? TaskServerConnectionEscalatedAt = null, string? TaskServerConnectionLastError = null,
    DateTime? TaskServerConnectionLastRecoveredAt = null,
    IReadOnlyList<HostFilesystemUsageDto>? Filesystems = null,
    long? SwapUsedBytes = null, long? SwapTotalBytes = null,
    // AGT-4234: MemAvailable and the PSI "some avg10" percentages; older runners omit them.
    long? MemoryAvailableBytes = null, double? CpuPressureAvg10 = null,
    double? MemoryPressureAvg10 = null, double? IoPressureAvg10 = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public HostPlacementDto? Placement { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? NetworkReceiveBytesPerSecond { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? NetworkTransmitBytesPerSecond { get; init; }
}

public sealed record HostTelemetryFinding(
    string Kind,
    string Label,
    DateTime Since,
    DateTime Until,
    int Occurrences,
    bool IsActive,
    string? Detail = null);
public sealed record HostTelemetryResponse(string ClientId, string Window, IReadOnlyList<HostTelemetrySample> Points,
    IReadOnlyList<HostTelemetryFinding> Findings);

/// <summary>
/// Durable per-client telemetry series with 48h raw and 14d five-minute retention. Each sample is
/// appended as one JSON line to <c>telemetry/&lt;client-id&gt;.jsonl</c>; recording a sample neither
/// reads nor rewrites the series. Compaction (downsampling and expiry) rewrites the file on the first
/// sample after a restart, then at most once per <see cref="CompactionInterval"/> or when the file
/// has doubled since the last compaction. Legacy <c>&lt;client-id&gt;.json</c> arrays stay readable
/// and are migrated by the first compaction.
/// </summary>
public sealed class HostTelemetryStore(IConfiguration config, ILogger<HostTelemetryStore> logger,
    TimeProvider? time = null)
{
    internal static readonly TimeSpan CompactionInterval = TimeSpan.FromHours(1);
    internal const long MinCompactionGrowthBytes = 1024 * 1024;
    private static readonly TimeSpan CompactionRetryDelay = TimeSpan.FromMinutes(5);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly object _gate = new();
    private readonly Dictionary<string, HostDiskPressureDecision> _diskPaused = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HostDiskPressureLevel> _diskLevels = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SeriesState> _series = new(StringComparer.Ordinal);
    private readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web) { WriteIndented = false };
    private long _bytesRead;
    private long _bytesWritten;
    private string Root => Path.Combine(config["TaskRepository"] ?? Path.Combine(AppContext.BaseDirectory, "workspace"), "telemetry");

    /// <summary>Telemetry file bytes this store has read since it was created.</summary>
    internal long BytesRead => Interlocked.Read(ref _bytesRead);

    /// <summary>Telemetry file bytes this store has written since it was created.</summary>
    internal long BytesWritten => Interlocked.Read(ref _bytesWritten);

    public void Append(string clientId, HostTelemetrySample sample)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        if (sample.Timestamp == default || sample.Timestamp > now.AddMinutes(5)) return;
        lock (_gate)
        {
            var path = PathFor(clientId);
            // The first sample after a restart compacts once; that also learns the last timestamp
            // and repairs a torn last line from a crash during an append.
            if (!_series.TryGetValue(path, out var series) && (series = CompactSeries(clientId, now)) is null) return;
            if (series.LastTimestamp is { } last && sample.Timestamp <= last) return;
            var disk = DiskPressure(clientId, sample.Filesystems);
            if (_diskLevels.GetValueOrDefault(clientId) != disk.Level)
            {
                logger.LogWarning("host-disk-pressure-event clientId={ClientId} level={Level} reason={Reason}",
                    clientId, disk.Level, disk.Reason);
                _diskLevels[clientId] = disk.Level;
            }
            var line = Line(sample);
            Directory.CreateDirectory(Root);
            try
            {
                using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
                stream.Write(line);
            }
            catch
            {
                // A failed write may leave a torn line; the next sample compacts first and drops it.
                _series.Remove(path);
                throw;
            }
            Interlocked.Add(ref _bytesWritten, line.Length);
            series.LastTimestamp = sample.Timestamp;
            series.Length += line.Length;
            logger.LogDebug("host-telemetry-recorded clientId={ClientId} timestamp={Timestamp} bytes={Bytes}", clientId, sample.Timestamp, series.Length);
            if (now >= series.CompactAfter
                || series.Length - series.CompactedLength >= Math.Max(MinCompactionGrowthBytes, series.CompactedLength))
                CompactSeries(clientId, now);
        }
    }

    public AgentStudio.TaskServer.Contracts.HostDiskPressureDecision DiskPressure(string clientId,
        IReadOnlyList<AgentStudio.TaskServer.Contracts.HostFilesystemUsageDto>? filesystems)
    {
        lock (_gate)
        {
            var decision = ReadDiskPressure(clientId, filesystems);
            if (filesystems is { Count: > 0 })
            {
                if (decision.Level == HostDiskPressureLevel.Critical) _diskPaused[clientId] = decision;
                else _diskPaused.Remove(clientId);
            }
            return decision;
        }
    }

    internal HostDiskPressureDecision ReadDiskPressure(string clientId, IReadOnlyList<HostFilesystemUsageDto>? filesystems)
    {
        lock (_gate)
        {
            var previous = _diskPaused.GetValueOrDefault(clientId);
            if (filesystems is null && previous is not null) return previous;
            return HostDiskPressurePolicy.Decide(filesystems, DiskThresholds, previous is not null);
        }
    }

    internal HostDiskPressureThresholds DiskThresholds => new(
        config.GetValue("DiskPressure:WarningFreeBytes", 20L * 1024 * 1024 * 1024),
        config.GetValue("DiskPressure:WarningFreePercent", 15d),
        config.GetValue("DiskPressure:CriticalFreeBytes", 8L * 1024 * 1024 * 1024),
        config.GetValue("DiskPressure:CriticalFreePercent", 5d));

    internal HostTelemetrySample? Latest(string clientId)
    {
        lock (_gate) return Read(clientId).LastOrDefault();
    }

    /// <summary>The stored samples of one client, oldest first, without findings or disk-pressure evaluation.</summary>
    internal IReadOnlyList<HostTelemetrySample> History(string clientId)
    {
        lock (_gate) return Read(clientId);
    }

    public HostTelemetryResponse Query(string clientId, string window, DateTime? nowUtc = null)
    {
        var duration = window switch { "1h" => TimeSpan.FromHours(1), "6h" => TimeSpan.FromHours(6), "14d" => TimeSpan.FromDays(14), _ => TimeSpan.FromHours(48) };
        List<HostTelemetrySample> points;
        lock (_gate) points = Read(clientId).Where(point => point.Timestamp >=
            (nowUtc ?? _time.GetUtcNow().UtcDateTime) - duration).ToList();
        var findings = Findings(points).ToList();
        if (points.LastOrDefault() is { Filesystems: { Count: > 0 } filesystems } latest)
        {
            var disk = DiskPressure(clientId, filesystems);
            if (disk.Level != HostDiskPressureLevel.Healthy)
                findings.Add(new HostTelemetryFinding("disk-pressure",
                    disk.Level == HostDiskPressureLevel.Critical ? "Disk critical" : "Disk low",
                    latest.Timestamp, latest.Timestamp, 1, true, disk.Reason));
        }
        return new HostTelemetryResponse(clientId, window, points, findings);
    }

    /// <summary>The series as the old per-sample compaction left it: compacted relative to its last sample.</summary>
    private List<HostTelemetrySample> Read(string clientId)
    {
        List<HostTelemetrySample> points;
        try { points = ReadStored(clientId); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "host-telemetry-read-failed clientId={ClientId} path={Path}", clientId, PathFor(clientId));
            return [];
        }
        return points.Count == 0 ? points : Compact(points, points[^1].Timestamp);
    }

    /// <summary>
    /// Every stored sample, oldest first: a legacy JSON array file followed by the JSON lines file.
    /// Unparseable content (a corrupt legacy file, a torn last line) is skipped; I/O errors propagate.
    /// </summary>
    private List<HostTelemetrySample> ReadStored(string clientId)
    {
        var points = new List<HostTelemetrySample>();
        var legacy = LegacyPathFor(clientId);
        if (File.Exists(legacy))
        {
            using var stream = File.OpenRead(legacy);
            Interlocked.Add(ref _bytesRead, stream.Length);
            try { points.AddRange(JsonSerializer.Deserialize<List<HostTelemetrySample>>(stream, _json) ?? []); }
            catch (JsonException ex) { logger.LogWarning(ex, "host-telemetry-read-failed clientId={ClientId} path={Path}", clientId, legacy); }
        }
        var path = PathFor(clientId);
        if (!File.Exists(path)) return points;
        var fromLines = new List<HostTelemetrySample>();
        var skipped = 0;
        using (var reader = new StreamReader(path))
        {
            Interlocked.Add(ref _bytesRead, reader.BaseStream.Length);
            while (reader.ReadLine() is { } line)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                try
                {
                    if (JsonSerializer.Deserialize<HostTelemetrySample>(line, _json) is { Timestamp: var at } point && at != default) fromLines.Add(point);
                    else skipped++;
                }
                catch (JsonException) { skipped++; }
            }
        }
        if (skipped > 0)
            logger.LogWarning("host-telemetry-lines-skipped clientId={ClientId} path={Path} lines={Lines}", clientId, path, skipped);
        if (points.Count == 0) return fromLines;
        // Both files exist only when a migration stopped before deleting the legacy file; the lines
        // file then already holds the legacy points, so the later copy of a timestamp wins.
        return points.Concat(fromLines).OrderBy(point => point.Timestamp)
            .GroupBy(point => point.Timestamp).Select(group => group.Last()).ToList();
    }

    /// <summary>
    /// Rewrites the series as compacted JSON lines, migrates a legacy file, and resets the compaction
    /// schedule. Returns null when the series could not be read or written; the next sample retries.
    /// </summary>
    private SeriesState? CompactSeries(string clientId, DateTime now)
    {
        var path = PathFor(clientId);
        var legacy = LegacyPathFor(clientId);
        var current = _series.GetValueOrDefault(path);
        try
        {
            var points = Compact(ReadStored(clientId), now);
            long length = 0;
            if (points.Count > 0 || File.Exists(path) || File.Exists(legacy))
            {
                Directory.CreateDirectory(Root);
                var temporary = path + ".tmp";
                using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    foreach (var point in points) stream.Write(Line(point));
                    length = stream.Length;
                }
                File.Move(temporary, path, true);
                Interlocked.Add(ref _bytesWritten, length);
                if (File.Exists(legacy)) File.Delete(legacy);
            }
            var series = new SeriesState(points.LastOrDefault()?.Timestamp, now + CompactionInterval, length);
            _series[path] = series;
            logger.LogDebug("host-telemetry-compacted clientId={ClientId} points={PointCount} bytes={Bytes}", clientId, points.Count, length);
            return series;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "host-telemetry-compaction-failed clientId={ClientId} path={Path}", clientId, path);
            if (current is not null) current.CompactAfter = now + CompactionRetryDelay;
            return null;
        }
    }

    private byte[] Line(HostTelemetrySample sample)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(sample, _json);
        var line = new byte[json.Length + 1];
        json.CopyTo(line, 0);
        line[^1] = (byte)'\n';
        return line;
    }

    private string PathFor(string clientId) => Path.Combine(Root, FileStem(clientId) + ".jsonl");

    private string LegacyPathFor(string clientId) => Path.Combine(Root, FileStem(clientId) + ".json");

    private static string FileStem(string clientId) => string.Concat(clientId.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_'));

    private sealed class SeriesState(DateTime? lastTimestamp, DateTime compactAfter, long length)
    {
        public DateTime? LastTimestamp { get; set; } = lastTimestamp;
        public DateTime CompactAfter { get; set; } = compactAfter;
        public long Length { get; set; } = length;
        public long CompactedLength { get; } = length;
    }

    internal static List<HostTelemetrySample> Compact(List<HostTelemetrySample> source, DateTime now)
    {
        var retention = now.AddDays(-14); var rawBoundary = now.AddHours(-48);
        var recent = source.Where(p => p.Timestamp >= rawBoundary).ToList();
        var historic = source.Where(p => p.Timestamp >= retention && p.Timestamp < rawBoundary)
            .GroupBy(p => new DateTime(p.Timestamp.Ticks - p.Timestamp.Ticks % TimeSpan.FromMinutes(5).Ticks, DateTimeKind.Utc))
            .Select(group => Average(group.Key, group)).ToList();
        return historic.Concat(recent).OrderBy(p => p.Timestamp).ToList();
    }

    private static HostTelemetrySample Average(DateTime timestamp, IEnumerable<HostTelemetrySample> values)
    {
        var list = values.ToList();
        var latest = list.MaxBy(value => value.Timestamp)!;
        double? D(Func<HostTelemetrySample, double?> get) { var v = list.Select(get).Where(x => x.HasValue).Select(x => x!.Value).ToList(); return v.Count == 0 ? null : Math.Round(v.Average(), 2); }
        long? L(Func<HostTelemetrySample, long?> get) { var v = list.Select(get).Where(x => x.HasValue).Select(x => x!.Value).ToList(); return v.Count == 0 ? null : (long)v.Average(); }
        return new(timestamp, D(x => x.CpuPercent), D(x => x.Load1), D(x => x.Load5), D(x => x.Load15), L(x => x.MemoryUsedBytes),
            L(x => x.MemoryTotalBytes), L(x => x.SwapInBytesPerSecond), L(x => x.SwapOutBytesPerSecond), D(x => x.CpuStealPercent),
            D(x => x.IoWaitPercent), (int)Math.Round(list.Average(x => x.CpuCores)), (int)Math.Round(list.Average(x => x.ActiveSlots)),
            latest.TaskServerConnectionStatus, latest.TaskServerConnectionObservedAt,
            latest.TaskServerConnectionFailureStartedAt, latest.TaskServerConnectionConsecutiveFailures,
            latest.TaskServerConnectionEscalatedAt, latest.TaskServerConnectionLastError,
            latest.TaskServerConnectionLastRecoveredAt, latest.Filesystems,
            L(x => x.SwapUsedBytes), L(x => x.SwapTotalBytes),
            L(x => x.MemoryAvailableBytes), D(x => x.CpuPressureAvg10),
            D(x => x.MemoryPressureAvg10), D(x => x.IoPressureAvg10))
        {
            Placement = latest.Placement,
            NetworkReceiveBytesPerSecond = L(x => x.NetworkReceiveBytesPerSecond),
            NetworkTransmitBytesPerSecond = L(x => x.NetworkTransmitBytesPerSecond),
        };
    }

    internal static IReadOnlyList<HostTelemetryFinding> Findings(List<HostTelemetrySample> points)
    {
        if (points.Count < 3) return [];
        const double oversubscriptionLoadFactor = 1.5;
        const double displacementStealPercent = 5;
        const double displacementIoWaitPercent = 10;
        var findings = new List<HostTelemetryFinding>();
        Add("vm-throttled", "VM throttled", p => p.CpuStealPercent > displacementStealPercent);
        // Review work is cgroup-capped and may remain runnable without harming Coding.
        // Require both substantial load headroom consumption and a measured damage signal.
        Add("oversubscribed", "Oversubscribed", p =>
            p.Load1 > p.CpuCores * oversubscriptionLoadFactor
            && (p.CpuStealPercent > displacementStealPercent || p.IoWaitPercent > displacementIoWaitPercent));
        Add("memory-pressure", "Memory pressure", p => (p.SwapInBytesPerSecond ?? 0) + (p.SwapOutBytesPerSecond ?? 0) > 64 * 1024);
        return findings;

        void Add(string kind, string label, Func<HostTelemetrySample, bool> predicate)
        {
            const int minimumQualifyingSamples = 3;
            const int maximumBridgeGapSamples = 2;
            var phases = new List<(DateTime Since, DateTime Until, bool IsActive)>();
            DateTime? since = null;
            DateTime? until = null;
            var qualifyingSamples = 0;
            var gapSamples = 0;

            foreach (var point in points)
            {
                if (predicate(point))
                {
                    since ??= point.Timestamp;
                    until = point.Timestamp;
                    qualifyingSamples++;
                    gapSamples = 0;
                    continue;
                }

                if (since is null) continue;
                gapSamples++;
                if (gapSamples <= maximumBridgeGapSamples) continue;
                CompletePhase(isActive: false);
            }

            if (since is not null) CompletePhase(isActive: gapSamples <= maximumBridgeGapSamples);

            var ended = phases.Where(phase => !phase.IsActive).ToList();
            if (ended.Count > 0)
                findings.Add(new(kind, label, ended[0].Since, ended[^1].Until, ended.Count, IsActive: false));

            var active = phases.LastOrDefault(phase => phase.IsActive);
            if (active != default)
                findings.Add(new(kind, label, active.Since, active.Until, Occurrences: 1, IsActive: true));

            void CompletePhase(bool isActive)
            {
                if (qualifyingSamples >= minimumQualifyingSamples)
                    phases.Add((since!.Value, until!.Value, isActive));
                since = null;
                until = null;
                qualifyingSamples = 0;
                gapSamples = 0;
            }
        }
    }
}
