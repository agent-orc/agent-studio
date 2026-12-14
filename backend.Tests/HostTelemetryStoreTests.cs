using System.Text.Json;
using AgentStudio.Operator;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

using Xunit;

namespace AgentStudio.Tests;

public sealed class HostTelemetryStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "host-telemetry-" + Guid.NewGuid().ToString("N"));
    public void Dispose() { try { Directory.Delete(_root, true); } catch { } }

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly DateTimeOffset Start = new(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
    private string SeriesPath => Path.Combine(_root, "telemetry", "runner-01.jsonl");
    private string LegacyPath => Path.Combine(_root, "telemetry", "runner-01.json");

    private HostTelemetryStore Store(TimeProvider? time = null, ILogger<HostTelemetryStore>? logger = null) => new(
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["TaskRepository"] = _root }).Build(),
        logger ?? NullLogger<HostTelemetryStore>.Instance, time);

    private HostTelemetryStore FixedStore() => Store(new FakeTimeProvider(Start));

    [Fact]
    public async Task Warm_operator_disk_sweeps_over_eight_clients_read_no_telemetry_bytes()
    {
        var clock = new FakeTimeProvider(Start);
        var now = Start.UtcDateTime;
        var registry = new V1ReviewExecutorRegistry(clock);
        var runners = Enumerable.Range(1, 6).Select(i => $"runner-{i:00}").ToArray();
        foreach (var id in runners)
            registry.Register(id, new RegisterRunnerRequest(id, id, "instance-1", "fixture",
                TaskServerProtocol.Current, [ReviewCapabilities.CodingExecutor]));
        var gate = new SshGateHostProbe(new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["RemoteGate:SshHost"] = "gate-host",
                ["RemoteGate:Root"] = "/srv/gates",
                ["RemoteGate:WorkerPath"] = "/opt/gate.dll",
            }).Build(), (_, _, _, _, _, output) =>
        {
            output!("6 246 1073741824");
            return Task.CompletedTask;
        });
        var gateDisk = await gate.ReadDiskAsync(default);
        var hosts = runners.Append("api-host").Append(gateDisk!.Id).ToArray();
        var low = Sample(now.AddMinutes(-1)) with { Filesystems = [new("work", "/work", 10L << 30, 200L << 30)] };
        var previous = Store(clock);
        foreach (var host in hosts) previous.Append(host, low);

        var restarted = Store(clock);
        var source = new OperatorHostDiskFactSource(registry, restarted, gate);
        // The first four hosts report after restart. Their compaction read also warms the sweep.
        foreach (var host in hosts.Take(4)) restarted.Append(host, low with { Timestamp = now });
        var compactionBytes = restarted.BytesRead;
        Assert.True(compactionBytes > 0);
        Assert.Equal(8, source.Collect(now).Count);
        var lazyBytes = restarted.BytesRead - compactionBytes;
        Assert.Equal(compactionBytes, lazyBytes);
        var warmed = restarted.BytesRead;

        Assert.Equal(8, source.Collect(now).Count);
        Assert.Equal(warmed, restarted.BytesRead);
    }

    [Theory]
    [InlineData("1h")]
    [InlineData("6h")]
    public void Short_windows_match_disk_points_and_findings_after_append(string window)
    {
        var now = Start.UtcDateTime;
        var store = FixedStore();
        foreach (var minutes in new[] { -361, -360, -61, -60, -3, -2, -1 })
            store.Append("runner-01", Sample(now.AddMinutes(minutes), steal: 8));
        var sample = Sample(now.AddMinutes(5), steal: 8) with { Filesystems = [new("work", "/work", 2L << 30, 200L << 30)] };
        store.Append("runner-01", sample);
        var bytes = store.BytesRead;
        var since = now.AddHours(window == "1h" ? -1 : -6);
        var expected = FixedStore().Query("runner-01", "48h", since.AddHours(48));
        var actual = store.Query("runner-01", window);

        Assert.Equal(JsonSerializer.Serialize(expected.Points, Json),
            JsonSerializer.Serialize(actual.Points, Json));
        Assert.Equal(expected.Findings, actual.Findings);
        Assert.Contains(actual.Findings, f => f.Kind == "vm-throttled" && f.Since == since);
        Assert.Contains(actual.Findings, f => f.Kind == "disk-pressure");
        Assert.Equal(sample.Timestamp, store.Latest("runner-01")?.Timestamp);
        Assert.Equal(bytes, store.BytesRead);
    }

    [Fact]
    public void Long_windows_share_a_cache_and_refresh_on_length_or_write_time_change()
    {
        var now = Start.UtcDateTime;
        var store = FixedStore();
        store.Append("runner-01", Sample(now.AddMinutes(-1), cpu: 20));
        Assert.Equal(20, Assert.Single(store.Query("runner-01", "48h").Points).CpuPercent);
        var bytes = store.BytesRead;
        Assert.Single(store.Query("runner-01", "14d").Points);
        Assert.Single(store.History("runner-01"));
        Assert.Equal(bytes, store.BytesRead);

        var originalWrite = File.GetLastWriteTimeUtc(SeriesPath);
        File.AppendAllText(SeriesPath, JsonSerializer.Serialize(Sample(now, cpu: 30), Json) + "\n");
        File.SetLastWriteTimeUtc(SeriesPath, originalWrite);
        Assert.Equal(30, store.Query("runner-01", "14d").Points[^1].CpuPercent);
        Assert.True(store.BytesRead > bytes);
        bytes = store.BytesRead;
        var length = new FileInfo(SeriesPath).Length;
        var lastWrite = File.GetLastWriteTimeUtc(SeriesPath);
        File.WriteAllText(SeriesPath, File.ReadAllText(SeriesPath).Replace("\"cpuPercent\":30", "\"cpuPercent\":40",
            StringComparison.Ordinal));
        File.SetLastWriteTimeUtc(SeriesPath, lastWrite.AddSeconds(5));
        Assert.Equal(length, new FileInfo(SeriesPath).Length);

        Assert.Equal(40, store.Query("runner-01", "48h").Points[^1].CpuPercent);
        Assert.True(store.BytesRead > bytes);
    }

    [Fact]
    public async Task Append_can_write_while_the_same_clients_long_window_read_is_open()
    {
        var now = Start.UtcDateTime;
        var logger = new BlockingReadLogger();
        var store = Store(new FakeTimeProvider(Start), logger);
        store.Append("runner-01", Sample(now.AddMinutes(-2)));
        File.AppendAllText(SeriesPath, "invalid line\n");
        var read = Task.Run(() => store.Query("runner-01", "48h"));
        var sample = Sample(now.AddMinutes(-1), cpu: 90);
        var limit = TimeSpan.FromSeconds(10);
        Task append = Task.CompletedTask;
        try
        {
            await logger.ReadOpened.Task.WaitAsync(limit);
            append = Task.Run(() => store.Append("runner-01", sample));
            await append.WaitAsync(limit);
        }
        finally
        {
            logger.ResumeRead.TrySetResult();
            await Task.WhenAll(read, append).WaitAsync(limit);
        }
        Assert.Equal(sample, store.Latest("runner-01"));
        Assert.Equal(sample, store.Query("runner-01", "14d").Points[^1]);
    }

    [Fact]
    public void Five_second_raw_sampling_and_minute_advertisements_explain_the_size_ratio()
    {
        var now = Start.UtcDateTime;
        List<HostTelemetrySample> RetainedAtCadence(int seconds)
        {
            var source = Enumerable.Range(0, 15 * 24 * 3600 / seconds)
                .Select(i => Sample(now.AddDays(-15).AddSeconds(i * seconds))).ToList();
            return HostTelemetryStore.Compact(source, now);
        }

        var coding = RetainedAtCadence(5);
        var review = RetainedAtCadence(60);
        var boundary = now.AddHours(-48);
        Assert.Equal(3456, coding.Count(p => p.Timestamp < boundary));
        Assert.Equal(3456, review.Count(p => p.Timestamp < boundary));
        Assert.Equal(6 * review.Count, coding.Count);
    }

    private sealed class BlockingReadLogger : ILogger<HostTelemetryStore>
    {
        public readonly TaskCompletionSource ReadOpened = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource ResumeRead = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!formatter(state, exception).StartsWith("host-telemetry-lines-skipped", StringComparison.Ordinal)) return;
            ReadOpened.TrySetResult();
            ResumeRead.Task.GetAwaiter().GetResult();
        }
    }

    [Fact]
    public void Append_PersistsAcrossStoreRestart_AndEmitsSustainedFinding()
    {
        var now = DateTime.UtcNow;
        var store = Store();
        for (var i = 3; i >= 0; i--)
            store.Append("runner-01", Sample(now.AddSeconds(-i * 30), steal: 7));

        var restarted = Store().Query("runner-01", "1h");

        Assert.Equal(4, restarted.Points.Count);
        Assert.Contains(restarted.Findings, finding => finding.Kind == "vm-throttled");
        Assert.True(File.Exists(SeriesPath));
    }

    [Fact]
    public void Append_after_the_first_sample_neither_reads_nor_rewrites_the_series()
    {
        var clock = new FakeTimeProvider(Start);
        var now = clock.GetUtcNow().UtcDateTime;
        // About 42 hours of 30-second samples, as a legacy file, so the store starts from a realistic size.
        WriteLegacy(Enumerable.Range(1, 5000).Select(i => Sample(now.AddSeconds(-30 * i))).Reverse());
        var store = Store(clock);
        store.Append("runner-01", Sample(now));
        var (read, written, length) = (store.BytesRead, store.BytesWritten, new FileInfo(SeriesPath).Length);
        Assert.True(read > 1_000_000, $"the first sample after a restart compacts once, read {read}");

        for (var i = 1; i <= 100; i++)
        {
            clock.Advance(TimeSpan.FromSeconds(30));
            store.Append("runner-01", Sample(clock.GetUtcNow().UtcDateTime));
        }

        Assert.Equal(read, store.BytesRead);
        var appended = new FileInfo(SeriesPath).Length - length;
        Assert.Equal(appended, store.BytesWritten - written);
        Assert.True(appended < 100 * 1024, $"100 samples wrote {appended} bytes");
        Assert.Equal(5001 + 100, File.ReadLines(SeriesPath).Count());
        Assert.Equal(5001 + 100, store.History("runner-01").Count);
    }

    [Fact]
    public void Compaction_applies_retention_and_downsampling_when_it_runs_hourly()
    {
        var clock = new FakeTimeProvider(Start);
        var start = clock.GetUtcNow().UtcDateTime;
        var store = Store(clock);
        foreach (var cpu in new[] { 10d, 20d, 30d })
        {
            store.Append("runner-01", Sample(clock.GetUtcNow().UtcDateTime, cpu: cpu));
            clock.Advance(TimeSpan.FromSeconds(30));
        }

        clock.Advance(TimeSpan.FromDays(3));
        var beforeCompaction = store.BytesRead;
        store.Append("runner-01", Sample(clock.GetUtcNow().UtcDateTime, cpu: 90));
        Assert.True(store.BytesRead > beforeCompaction, "an hour after the last compaction the next sample compacts");
        var downsampled = StoredLines();
        Assert.Equal(2, downsampled.Count);
        Assert.Equal(20, downsampled[0].CpuPercent);
        Assert.Equal(0, downsampled[0].Timestamp.Ticks % TimeSpan.FromMinutes(5).Ticks);
        Assert.Equal(90, downsampled[1].CpuPercent);

        clock.Advance(TimeSpan.FromMinutes(30));
        store.Append("runner-01", Sample(clock.GetUtcNow().UtcDateTime, cpu: 95));
        Assert.Equal(3, StoredLines().Count);

        clock.Advance(TimeSpan.FromDays(15));
        store.Append("runner-01", Sample(clock.GetUtcNow().UtcDateTime, cpu: 70));
        var retained = Assert.Single(StoredLines());
        Assert.Equal(70, retained.CpuPercent);
        Assert.Equal(retained, Assert.Single(Store(clock).Query("runner-01", "14d").Points));
        Assert.True(retained.Timestamp > start.AddDays(14));
    }

    [Fact]
    public void Compaction_runs_before_the_hour_when_the_file_has_doubled()
    {
        var clock = new FakeTimeProvider(Start);
        var store = Store(clock);
        var filesystems = Enumerable.Range(0, 60)
            .Select(i => new HostFilesystemUsageDto($"volume {i}", $"/mnt/volume-{i}", 900_000_000_000, 1_000_000_000_000)).ToList();
        store.Append("runner-01", Sample(clock.GetUtcNow().UtcDateTime) with { Filesystems = filesystems });
        var read = store.BytesRead;

        var lineBytes = new FileInfo(SeriesPath).Length;
        var samples = (int)(HostTelemetryStore.MinCompactionGrowthBytes / lineBytes) + 2;
        for (var i = 0; i < samples; i++)
        {
            clock.Advance(TimeSpan.FromSeconds(5));
            store.Append("runner-01", Sample(clock.GetUtcNow().UtcDateTime) with { Filesystems = filesystems });
        }

        Assert.True(clock.GetUtcNow() - Start < HostTelemetryStore.CompactionInterval);
        Assert.True(store.BytesRead > read, "growth past the size bound compacts without waiting for the hour");
        Assert.Equal(samples + 1, store.History("runner-01").Count);
    }

    [Fact]
    public void Legacy_json_array_files_are_read_and_migrated_without_losing_points()
    {
        var now = Start.UtcDateTime;
        var fiveMinuteTicks = TimeSpan.FromMinutes(5).Ticks;
        var bucket = new DateTime(now.AddHours(-72).Ticks - now.AddHours(-72).Ticks % fiveMinuteTicks, DateTimeKind.Utc);
        var legacy = new[] { Sample(bucket, cpu: 25) }
            .Concat(Enumerable.Range(1, 10).Select(i => Sample(now.AddMinutes(-i), cpu: i)).Reverse()).ToList();
        WriteLegacy(legacy);

        Assert.Equal(legacy, FixedStore().Query("runner-01", "14d").Points);

        var store = FixedStore();
        store.Append("runner-01", Sample(now, cpu: 99));

        Assert.False(File.Exists(LegacyPath));
        Assert.Equal(legacy.Append(Sample(now, cpu: 99)), StoredLines());
        Assert.Equal(legacy.Append(Sample(now, cpu: 99)), FixedStore().Query("runner-01", "14d").Points);
    }

    [Fact]
    public void Reads_merge_a_legacy_file_left_by_an_interrupted_migration_and_skip_torn_lines()
    {
        var now = Start.UtcDateTime;
        var legacy = Enumerable.Range(1, 4).Select(i => Sample(now.AddMinutes(-10 + i), cpu: i)).ToList();
        WriteLegacy(legacy);
        var later = Sample(now.AddMinutes(-1), cpu: 50);
        File.WriteAllText(SeriesPath, string.Concat(legacy.Append(later).Select(p => JsonSerializer.Serialize(p, Json) + "\n"))
            + JsonSerializer.Serialize(Sample(now, cpu: 60), Json)[..40]);

        Assert.Equal(legacy.Append(later), FixedStore().Query("runner-01", "1h").Points);

        var store = FixedStore();
        store.Append("runner-01", Sample(now, cpu: 70));
        Assert.False(File.Exists(LegacyPath));
        Assert.Equal(legacy.Append(later).Append(Sample(now, cpu: 70)), StoredLines());
    }

    [Fact]
    public void Reads_between_compactions_return_the_compacted_series()
    {
        var now = Start.UtcDateTime;
        var fiveMinuteTicks = TimeSpan.FromMinutes(5).Ticks;
        var bucket = new DateTime(now.AddHours(-72).Ticks - now.AddHours(-72).Ticks % fiveMinuteTicks, DateTimeKind.Utc);
        var raw = new List<HostTelemetrySample>
        {
            Sample(now.AddDays(-15)),
            Sample(bucket.AddMinutes(1), cpu: 20),
            Sample(bucket.AddMinutes(2), cpu: 40),
            Sample(now.AddMinutes(-1), cpu: 60),
        };
        Directory.CreateDirectory(Path.GetDirectoryName(SeriesPath)!);
        File.WriteAllLines(SeriesPath, raw.Select(p => JsonSerializer.Serialize(p, Json)));

        Assert.Equal(HostTelemetryStore.Compact(raw, raw[^1].Timestamp), FixedStore().History("runner-01"));
    }

    [Fact]
    public void Displacement_and_oversubscription_findings_match_between_legacy_and_appended_series()
    {
        var start = Start.UtcDateTime.AddMinutes(-20);
        var pattern = new[]
        {
            (Load: 20d, Steal: 7d, IoWait: 12d), (20, 7, 12), (20, 7, 12), (12, 0, 2), (12, 0, 2), (12, 0, 2),
            (20, 0, 12), (12, 0, 2), (20, 0, 12), (20, 0, 12), (12, 0, 2), (12, 0, 2), (12, 0, 2),
            (6, 7, 2), (6, 7, 2), (6, 7, 2), (6, 7, 2),
        };
        var points = pattern.Select((p, i) => Sample(start.AddSeconds(i * 30), load: p.Load, steal: p.Steal, ioWait: p.IoWait))
            .Select((p, i) => i % 5 == 0 ? p with { SwapInBytesPerSecond = 128 * 1024 } : p).ToList();
        var expected = HostTelemetryStore.Findings(points);
        Assert.Contains(expected, f => f.Kind == "oversubscribed");
        Assert.Contains(expected, f => f.Kind == "vm-throttled" && f.IsActive);

        WriteLegacy(points);
        var fromLegacy = FixedStore().Query("runner-01", "1h");
        File.Delete(LegacyPath);
        var store = FixedStore();
        foreach (var point in points) store.Append("runner-01", point);
        var appended = FixedStore().Query("runner-01", "1h");

        Assert.Equal(expected, fromLegacy.Findings);
        Assert.Equal(expected, appended.Findings);
        Assert.Equal(fromLegacy.Points, appended.Points);
    }

    [Fact]
    public void Concurrent_heartbeats_from_several_hosts_keep_every_series_complete_and_ordered()
    {
        var now = Start.UtcDateTime;
        var store = FixedStore();
        var hosts = Enumerable.Range(1, 6).Select(i => $"runner-{i:00}").ToList();

        Parallel.ForEach(hosts, new ParallelOptions { MaxDegreeOfParallelism = hosts.Count }, host =>
        {
            for (var i = 60; i >= 1; i--) store.Append(host, Sample(now.AddSeconds(-i * 5), cpu: i));
        });

        foreach (var host in hosts)
        {
            var points = FixedStore().History(host);
            Assert.Equal(60, points.Count);
            Assert.Equal(points.OrderBy(p => p.Timestamp), points);
            Assert.Equal(60, File.ReadLines(Path.Combine(_root, "telemetry", host + ".jsonl")).Count());
        }
    }

    private void WriteLegacy(IEnumerable<HostTelemetrySample> points)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(LegacyPath)!);
        File.WriteAllText(LegacyPath, JsonSerializer.Serialize(points.ToList(), Json));
    }

    private List<HostTelemetrySample> StoredLines() => File.ReadLines(SeriesPath)
        .Select(line => JsonSerializer.Deserialize<HostTelemetrySample>(line, Json)!).ToList();

    // MachineBound 20.07.: Zeitbasierte Expiry-/Downsampling-Kompaktierung flaked unter Gate-Parallellast (AGT-2177 Gate-22), solo gruen.
    [Trait("Category", "MachineBound")]
    [Fact]
    public void Compact_DropsExpiredPoints_AndDownsamplesHistoricPoints()
    {
        var now = DateTime.UtcNow;
        var fiveMinuteTicks = TimeSpan.FromMinutes(5).Ticks;
        var historicBase = new DateTime(
            now.AddHours(-72).Ticks - now.AddHours(-72).Ticks % fiveMinuteTicks,
            DateTimeKind.Utc);
        var source = new List<HostTelemetrySample>
        {
            Sample(now.AddDays(-15)),
            Sample(historicBase.AddMinutes(1), cpu: 20) with
            {
                Placement = new("vm"),
                NetworkReceiveBytesPerSecond = 200,
            },
            Sample(historicBase.AddMinutes(2), cpu: 40) with
            {
                Placement = new("container"),
                NetworkReceiveBytesPerSecond = 400,
                NetworkTransmitBytesPerSecond = 50,
            },
            Sample(now.AddMinutes(-1), cpu: 60),
        };

        var compacted = HostTelemetryStore.Compact(source, now);

        Assert.Equal(2, compacted.Count);
        Assert.Equal(30, compacted[0].CpuPercent);
        Assert.Equal("container", compacted[0].Placement?.Kind);
        Assert.Equal(300, compacted[0].NetworkReceiveBytesPerSecond);
        Assert.Equal(50, compacted[0].NetworkTransmitBytesPerSecond);
        Assert.Equal(60, compacted[1].CpuPercent);
    }

    [Fact]
    public void Compact_preserves_the_latest_task_server_route_state_in_each_bucket()
    {
        var now = DateTime.UtcNow;
        var fiveMinuteTicks = TimeSpan.FromMinutes(5).Ticks;
        var bucket = new DateTime(
            now.AddHours(-72).Ticks - now.AddHours(-72).Ticks % fiveMinuteTicks,
            DateTimeKind.Utc);
        var source = new List<HostTelemetrySample>
        {
            Sample(bucket.AddMinutes(1)) with
            {
                TaskServerConnectionStatus = "reachable",
                TaskServerConnectionObservedAt = bucket.AddMinutes(1),
            },
            Sample(bucket.AddMinutes(2)) with
            {
                TaskServerConnectionStatus = "unreachable",
                TaskServerConnectionObservedAt = bucket.AddMinutes(2),
                TaskServerConnectionFailureStartedAt = bucket.AddMinutes(1.5),
                TaskServerConnectionConsecutiveFailures = 3,
            },
        };

        var compacted = Assert.Single(HostTelemetryStore.Compact(source, now));

        Assert.Equal("unreachable", compacted.TaskServerConnectionStatus);
        Assert.Equal(3, compacted.TaskServerConnectionConsecutiveFailures);
        Assert.Equal(bucket.AddMinutes(2), compacted.TaskServerConnectionObservedAt);
    }

    [Fact]
    public void Findings_CoalescesFlappingLoadAcrossShortSampleGaps()
    {
        var start = DateTime.UtcNow.AddMinutes(-5);
        var points = new[] { true, true, true, false, true, false, true, true }
            .Select((pressured, index) => Sample(
                start.AddSeconds(index * 30),
                load: pressured ? 20 : 12,
                ioWait: pressured ? 12 : 2))
            .ToList();

        var finding = Assert.Single(HostTelemetryStore.Findings(points),
            candidate => candidate.Kind == "oversubscribed");

        Assert.True(finding.IsActive);
        Assert.Equal(1, finding.Occurrences);
        Assert.Equal(points[0].Timestamp, finding.Since);
        Assert.Equal(points[^1].Timestamp, finding.Until);
    }

    [Fact]
    public void Findings_AggregatesEndedPhasesPerKindWithinWindow()
    {
        var start = DateTime.UtcNow.AddMinutes(-10);
        var pressured = new[]
        {
            true, true, true, false, false, false,
            true, true, true, false, false, false,
            true, true, true, false, false, false,
        };
        var points = pressured.Select((isPressured, index) => Sample(
            start.AddSeconds(index * 30),
            load: isPressured ? 20 : 12,
            ioWait: isPressured ? 12 : 2)).ToList();

        var finding = Assert.Single(HostTelemetryStore.Findings(points),
            candidate => candidate.Kind == "oversubscribed");

        Assert.False(finding.IsActive);
        Assert.Equal(3, finding.Occurrences);
        Assert.Equal(points[0].Timestamp, finding.Since);
        Assert.Equal(points[14].Timestamp, finding.Until);
    }

    [Fact]
    public void Findings_RequiresLoadHeadroomAndDamageSignalForOversubscription()
    {
        var start = DateTime.UtcNow.AddMinutes(-2);
        var quotaBoundReviewLoad = Enumerable.Range(0, 4)
            .Select(index => Sample(start.AddSeconds(index * 30), load: 24, steal: 0, ioWait: 2))
            .ToList();
        var belowHeadroomWithDamage = Enumerable.Range(0, 4)
            .Select(index => Sample(start.AddSeconds(index * 30), load: 17, steal: 0, ioWait: 12))
            .ToList();
        var displaced = Enumerable.Range(0, 4)
            .Select(index => Sample(start.AddSeconds(index * 30), load: 20, steal: 0, ioWait: 12))
            .ToList();

        Assert.DoesNotContain(HostTelemetryStore.Findings(quotaBoundReviewLoad),
            candidate => candidate.Kind == "oversubscribed");
        Assert.DoesNotContain(HostTelemetryStore.Findings(belowHeadroomWithDamage),
            candidate => candidate.Kind == "oversubscribed");
        Assert.Contains(HostTelemetryStore.Findings(displaced),
            candidate => candidate.Kind == "oversubscribed");
    }

    private static HostTelemetrySample Sample(
        DateTime at,
        double? cpu = 50,
        double? steal = 0,
        double? load = 6.4,
        double? ioWait = 2) =>
        new(at, cpu, load, 6, 5, 32_000_000_000, 64_000_000_000, 0, 0, steal, ioWait, 12, 6);
}
