using AgentStudio.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

public sealed class ApiLatencyMonitorTests : IDisposable
{
    private readonly string _workspace = Path.Combine(Path.GetTempPath(), "api-latency-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Warns_once_per_route_and_rearms_after_fifteen_healthy_minutes()
    {
        var clock = new FakeTimeProvider(ApiLatencyStoreTests.Start);
        var options = new ApiLatencyOptions();
        var samples = new ApiLatencyStore(clock, options);
        var logger = new WarningLogger();
        var feed = new AgentMessageBusStore();
        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        var bridge = new AgentMessageBusBridge(feed, config, NullLogger<AgentMessageBusBridge>.Instance, clock);
        using var monitor = new ApiLatencyMonitor(logger, clock, samples, options, bridge);

        Record(ApiLatencyOptions.BoardRead, 2000.1, 9);
        Record(ApiLatencyOptions.CardMove, 5000.1, 2);
        await monitor.EvaluateAsync(default);
        Assert.All(monitor.Read().Warnings, row => Assert.Equal("ok", row.Status));
        Assert.Empty(logger.Warnings);

        clock.Advance(TimeSpan.FromMinutes(1));
        Record(ApiLatencyOptions.BoardRead, 2000.1, 1);
        Record(ApiLatencyOptions.CardMove, 5000.1, 1);
        await monitor.EvaluateAsync(default);
        Assert.All(monitor.Read().Warnings, row => Assert.Equal("warning", row.Status));
        Assert.Equal(2, logger.Warnings.Count);

        // A missing workspace prevents the append. Both crossings remain pending
        // and are delivered once the bus can accept them.
        config["TaskRepository"] = _workspace;
        clock.Advance(TimeSpan.FromMinutes(1));
        await monitor.EvaluateAsync(default);
        await monitor.EvaluateAsync(default);
        Assert.Equal(2, logger.Warnings.Count);
        var events = feed.Recent(_workspace, null, 20).Where(m => m.Topic == "api_latency_warning").ToArray();
        Assert.Equal(2, events.Length);
        Assert.All(events, item =>
        {
            Assert.Null(item.Project);
            Assert.Equal("Warn", item.Severity);
            Assert.Contains("installation", item.Tags!);
        });
        Assert.Contains(events, item => item.Summary!.Contains("GET /api/tasks/grouped", StringComparison.Ordinal));
        Assert.Contains(events, item => item.Summary!.Contains("POST /api/tasks/{jobId}/move", StringComparison.Ordinal));

        // The slow requests age out. Start the recovery interval with a
        // qualifying window and verify that it cannot clear one minute early.
        for (var minute = 3; minute <= 30; minute++)
        {
            clock.Advance(TimeSpan.FromMinutes(1));
            Record(ApiLatencyOptions.BoardRead, 2000, 10);
            Record(ApiLatencyOptions.CardMove, 5000, 3);
            await monitor.EvaluateAsync(default);
            if (minute == 29)
                Assert.All(monitor.Read().Warnings, row => Assert.Equal("warning", row.Status));
        }
        Assert.All(monitor.Read().Warnings, row =>
        {
            Assert.Equal("ok", row.Status);
            Assert.Null(row.RaisedAtUtc);
        });
        Assert.Equal(2, logger.Warnings.Count);

        Record(ApiLatencyOptions.BoardRead, 2010, 25);
        await monitor.EvaluateAsync(default);
        Assert.Equal("warning", monitor.Read().Warnings[0].Status);
        Assert.Equal("ok", monitor.Read().Warnings[1].Status);
        Assert.Equal(3, logger.Warnings.Count);
        Assert.Equal(3, feed.Recent(_workspace, null, 20).Count(m => m.Topic == "api_latency_warning"));

        void Record(RouteDefinition route, double duration, int count)
        {
            for (var i = 0; i < count; i++) samples.Record(route, duration);
        }
    }

    [Fact]
    public async Task Custom_thresholds_and_minimums_apply_without_histogram_rounding_false_positives()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ApiLatency:BoardReadThresholdMs"] = "1743",
            ["ApiLatency:BoardReadMinimumCount"] = "2",
            ["ApiLatency:CardMoveThresholdMs"] = "830",
            ["ApiLatency:CardMoveMinimumCount"] = "1",
        }).Build();
        var options = ApiLatencyOptions.FromConfiguration(configuration);
        var clock = new FakeTimeProvider(ApiLatencyStoreTests.Start);
        var store = new ApiLatencyStore(clock, options);
        var logger = new WarningLogger();
        var sent = new List<ApiLatencyCrossing>();
        using var monitor = new ApiLatencyMonitor(logger, clock, store, options, (crossing, _) =>
        {
            sent.Add(crossing);
            return Task.FromResult(true);
        });

        store.Record(ApiLatencyOptions.BoardRead, 1744);
        store.Record(ApiLatencyOptions.CardMove, 830);
        await monitor.EvaluateAsync(default);
        Assert.Empty(sent);
        store.Record(ApiLatencyOptions.BoardRead, 1742);
        store.Record(ApiLatencyOptions.CardMove, 829);
        await monitor.EvaluateAsync(default);
        var board = Assert.Single(sent);
        Assert.Equal((1743d, 2L), (board.ThresholdMs, board.Count));

        store.Record(ApiLatencyOptions.CardMove, 831);
        await monitor.EvaluateAsync(default);
        Assert.Equal((830d, 3L), (sent[1].ThresholdMs, sent[1].Count));
        Assert.Equal(2, logger.Warnings.Count);
    }

    public void Dispose()
    {
        if (Directory.Exists(_workspace)) Directory.Delete(_workspace, recursive: true);
    }

    private sealed class WarningLogger : ILogger<ApiLatencyMonitor>
    {
        public List<string> Warnings { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel == LogLevel.Warning;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel)) Warnings.Add(formatter(state, exception));
        }
    }
}
