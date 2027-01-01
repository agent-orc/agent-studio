using System.Text;
using AgentStudio.Projects;
using AgentStudio.Telemetry;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

public sealed class OperationsTelemetryReaderTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "operations-telemetry-" + Guid.NewGuid().ToString("N"));
    private readonly DateTimeOffset _now = new(2026, 11, 16, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Collector_cpu_memory_volume_and_traffic_use_kubelet_metric_semantics()
    {
        var options = new TelemetryOptions { StoreRoot = _root };
        var store = new TelemetryStore(options, NullLogger<TelemetryStore>.Instance);
        var now = _now.AddMinutes(10);
        var start = TelemetryAdmissionPolicy.UnixNanos(now.AddMinutes(-10));
        var first = TelemetryAdmissionPolicy.UnixNanos(now.AddMinutes(-5));
        var last = TelemetryAdmissionPolicy.UnixNanos(now.AddMinutes(-4));
        static MetricSample Gauge(string name, string unit, TelemetryAttributes attributes, long time, double value)
            => new(name, unit, MetricKind.Gauge, MetricTemporality.Unspecified, attributes, time, 0, value, 1, null, null);
        static MetricSample Traffic(TelemetryAttributes attributes, long start, long time, long value)
            => new("k8s.pod.network.io", "By", MetricKind.Sum, MetricTemporality.Cumulative, attributes, time, start,
                value, 1, null, null, true);
        var web = TelemetryAttributes.From([KeyValuePair.Create("k8s.pod.uid", "web")]);
        var worker = TelemetryAttributes.From([KeyValuePair.Create("k8s.pod.uid", "worker")]);
        store.Write(new("shop", "prod"), [
            Gauge("k8s.pod.cpu.usage", "{cpu}", web, first, 0.1),
            Gauge("k8s.pod.cpu.usage", "{cpu}", web, last, 0.75),
            Gauge("k8s.pod.cpu.usage", "{cpu}", worker, last, 0.50),
            Gauge("process.cpu.utilization", "1", web, last, 4),
            Gauge("k8s.pod.memory.usage", "By", web, last, 1024),
            Gauge("k8s.pod.memory.usage", "By", worker, last, 2048),
            Gauge("k8s.pod.volume.usage", "By", web, first, 2048),
            Gauge("k8s.pod.volume.usage", "By", web, last, 4096),
            Traffic(web, start, first, 1000), Traffic(web, start, last, 1072),
            Traffic(worker, start, first, 2000), Traffic(worker, start, last, 2008)
        ], [], now);
        var result = new StoreOperationsTelemetryReader(store, options).ReadMetrics("shop", "prod", _now.AddHours(-1), now)!;
        Assert.Equal(1.25, result.CpuCores);
        Assert.Equal(3072, result.MemoryBytes);
        Assert.Equal(4096, result.DiskBytes);
        Assert.Equal(80, result.NetworkBytes);
    }

    [Fact]
    public void Otlp_json_is_visible_in_the_correct_environment()
    {
        var options = new TelemetryOptions { StoreRoot = _root };
        var store = new TelemetryStore(options, NullLogger<TelemetryStore>.Instance);
        var time = TelemetryAdmissionPolicy.UnixNanos(_now.AddMinutes(-5)).ToString();
        var metrics = """
            {"resourceMetrics":[{"scopeMetrics":[{"metrics":[
              {"name":"http.server.request.duration","unit":"s","histogram":{"aggregationTemporality":1,"dataPoints":[
                {"timeUnixNano":"__TIME__","count":"4","sum":0.4,"min":0.01,"max":0.3,"bucketCounts":["2","1","1"],"explicitBounds":[0.02,0.1],"attributes":[{"key":"http.response.status_code","value":{"stringValue":"500"}},{"key":"http.route","value":{"stringValue":"/orders"}}]}]}},
              {"name":"system.filesystem.usage","unit":"By","gauge":{"dataPoints":[{"timeUnixNano":"__TIME__","asDouble":4096}]}}
            ]}]}]}
            """.Replace("__TIME__", time);
        var logs = """
            {"resourceLogs":[{"resource":{"attributes":[{"key":"service.version","value":{"stringValue":"v2"}}]},"scopeLogs":[{"logRecords":[
              {"timeUnixNano":"__TIME__","severityNumber":17,"body":{"stringValue":"upstream timeout"}}
            ]}]}]}
            """.Replace("__TIME__", time);
        var factory = new OtlpRecordFactory(OtlpLimits.From(options), TelemetryAdmissionPolicy.UnixNanos(_now));
        var decodedMetrics = OtlpJsonDecoder.DecodeMetrics(Encoding.UTF8.GetBytes(metrics), factory).Items;
        var decodedLogs = OtlpJsonDecoder.DecodeLogs(Encoding.UTF8.GetBytes(logs),
            new OtlpRecordFactory(OtlpLimits.From(options), TelemetryAdmissionPolicy.UnixNanos(_now))).Items;
        store.Write(new("shop", "prod"), decodedMetrics, decodedLogs, _now);

        var reader = new StoreOperationsTelemetryReader(store, options);
        var result = reader.ReadMetrics("shop", "prod", _now.AddHours(-1), _now);
        Assert.NotNull(result);
        Assert.Equal(4, result.Requests);
        Assert.Equal(1, result.ErrorRate);
        Assert.Equal(4096, result.DiskBytes);
        Assert.Equal(20, result.ResponseP50Ms);
        Assert.Equal(300, result.ResponseP95Ms);
        Assert.Null(reader.ReadMetrics("shop", "stage", _now.AddHours(-1), _now)?.Requests);
        var page = reader.SearchLogs(new("shop", "prod", _now.AddHours(-1), _now, "ERROR", "v2", "timeout", 100, null));
        Assert.Equal("upstream timeout", Assert.Single(page!.Lines).Message);
    }

    [Fact]
    public void Log_search_filters_release_and_level_and_pages_past_100()
    {
        var options = new TelemetryOptions { StoreRoot = _root };
        var store = new TelemetryStore(options, NullLogger<TelemetryStore>.Instance);
        var key = new TelemetryEnvironmentKey("shop", "prod");
        var attributes = TelemetryAttributes.From([KeyValuePair.Create("release.id", "v2")]);
        var now = TelemetryAdmissionPolicy.UnixNanos(_now);
        var logs = Enumerable.Range(0, 125).Select(index => new TelemetryLogRecord(
            now - (index + 1) * MetricBucketPolicy.NanosPerSecond, 17, "ERROR", "disk full " + index,
            attributes, null, null, null)).ToArray();
        store.Write(key, [], logs, _now);
        var reader = new StoreOperationsTelemetryReader(store, options);
        OperationsLogQuery Query(string? cursor, string? release = "v2")
            => new("shop", "prod", _now.AddHours(-1), _now, "error", release, "disk full", 100, cursor);
        var first = reader.SearchLogs(Query(null))!;
        Assert.Equal(100, first.Lines.Count);
        Assert.NotNull(first.NextCursor);
        var second = reader.SearchLogs(Query(first.NextCursor))!;
        Assert.Equal(25, second.Lines.Count);
        Assert.Null(second.NextCursor);
        Assert.True(first.Lines[^1].At > second.Lines[0].At);
        Assert.Empty(reader.SearchLogs(Query(null, "v3"))!.Lines);
    }

    [Fact]
    public void Failed_store_read_is_named_instead_of_unavailable()
    {
        var options = new TelemetryOptions { StoreRoot = _root };
        var store = new TelemetryStore(options, NullLogger<TelemetryStore>.Instance);
        var database = store.DatabasePath(new("shop", "prod"));
        Directory.CreateDirectory(Path.GetDirectoryName(database)!);
        File.WriteAllText(database, "not a SQLite database");
        var reader = new StoreOperationsTelemetryReader(store, options);
        var error = Assert.Throws<OperationsTelemetryReadException>(() =>
            reader.ReadMetrics("shop", "prod", _now.AddHours(-1), _now));
        Assert.Equal("Operations telemetry store read failed.", error.Message);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
