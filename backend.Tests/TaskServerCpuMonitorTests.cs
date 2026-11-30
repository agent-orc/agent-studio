using AgentStudio.Git;
using AgentStudio.Management;
using AgentStudio.Pipeline;
using AgentStudio.Runner;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

public sealed class TaskServerCpuMonitorTests
{
    private static readonly TimeSpan Cadence = TimeSpan.FromSeconds(15);
    private readonly FakeTimeProvider _clock = new();
    private readonly IncidentLog _log = new();
    private readonly TaskServerCpuMonitor _monitor;
    private long _usage;

    public TaskServerCpuMonitorTests()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [StudioSelfObserver.MachineIdKey] = "run-host",
        }).Build();
        _monitor = new(_clock, new StudioSelfObserver(configuration, _clock), _log);
        Observe();
    }

    [Fact]
    public void Host_contention_and_short_startup_burst_do_not_open_an_incident()
    {
        Next(12);
        Repeat(7, 0.1);
        var snapshot = _monitor.Snapshot();
        Assert.Equal(99, snapshot.HostCpuPercent);
        Assert.Equal(12, snapshot.HostCores);
        Assert.Equal(1.5875, snapshot.MeanCores!.Value, precision: 4);
        Assert.Null(snapshot.Incident);
        Assert.Empty(_log.Entries);
    }

    [Fact]
    public void Threshold_uses_actual_elapsed_time_and_clips_the_oldest_delta_to_the_window()
    {
        Next(4, 16);
        Next(2, 14);
        Repeat(6, 2);
        Assert.Equal(272d / 120, _monitor.Snapshot().MeanCores!.Value, precision: 5);
        Next(2);
        Assert.Equal(242d / 120, _monitor.Snapshot().MeanCores!.Value, precision: 5);
        Assert.Single(_log.Entries);
    }

    [Fact]
    public void Opens_once_at_two_cores_and_recovers_only_after_a_full_minute_strictly_below_recovery_threshold()
    {
        Repeat(7, 2);
        Assert.Null(_monitor.Snapshot().Incident);
        Next(2);
        var opened = _monitor.Snapshot().Incident!;
        Assert.Equal("run-host", opened.HostId);
        Assert.Equal("task-server", opened.Service);

        Observe();
        Repeat(12, 4);
        Repeat(3, 1.49);
        Next(1.5);
        Repeat(3, 1.49);
        Assert.Equal(opened, _monitor.Snapshot().Incident);
        Assert.Single(_log.Entries);
        Next(1.49);
        Assert.Null(_monitor.Snapshot().Incident);
        Assert.Equal(2, _log.Entries.Count);
        Assert.Contains("pipeline_health_alarm_cleared kind=task-server-cpu", _log.Entries[1]);

        Next(1);
        Assert.Null(_monitor.Snapshot().Incident);
        Repeat(8, 2);
        Assert.NotEqual(opened, _monitor.Snapshot().Incident);
        Assert.Equal(3, _log.Entries.Count);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("reset")]
    [InlineData("scope-changed")]
    [InlineData("stale")]
    public void Interrupted_sampling_invalidates_both_windows_without_confirming_recovery(string interruption)
    {
        Repeat(8, 2.32);
        var opened = _monitor.Snapshot().Incident;
        Repeat(3, 1);
        _clock.Advance(interruption == "stale" ? Cadence * 2 : Cadence);
        if (interruption == "stale")
        {
            var stale = _monitor.Snapshot();
            Assert.Equal("stale", stale.SampleState);
            Assert.Null(stale.CoresUsed);
            Assert.Equal(30, stale.SampleAgeSeconds);
        }
        if (interruption == "reset") _usage = 0;
        var scope = interruption == "scope-changed" ? "/new-service" : "/service";
        if (interruption == "missing")
            _monitor.Observe(null, Cadence, 12, 99);
        else
            Observe(scope);

        var gap = _monitor.Snapshot();
        Assert.Equal(interruption == "missing" ? "missing" : "warming", gap.SampleState);
        Assert.Null(gap.CoresUsed);
        Assert.Null(gap.MeanCores);
        Assert.Equal(opened, gap.Incident);

        if (interruption == "missing")
        {
            _clock.Advance(Cadence);
            Observe();
        }
        for (var i = 0; i < 3; i++) Next(1, scope: scope);
        Assert.Equal(opened, _monitor.Snapshot().Incident);
        Next(1, scope: scope);
        Assert.Null(_monitor.Snapshot().Incident);
        Assert.Equal(2, _log.Entries.Count);
    }

    [Fact]
    public void Snapshot_keeps_zero_values_and_reports_elapsed_sample_age_and_sampled_git_totals()
    {
        Next(0);
        _clock.Advance(TimeSpan.FromSeconds(7));
        var snapshot = _monitor.Snapshot();
        Assert.Equal(0, snapshot.CoresUsed);
        Assert.Equal(7, snapshot.SampleAgeSeconds);
        Assert.Equal(new GitSpawnCounters(30, 2), snapshot.Git);
        Assert.Null(snapshot.MeanCores);
        Assert.Null(snapshot.Incident);
    }

    [Theory]
    [InlineData("0::/studio.slice/api.service", "/sys/fs/cgroup/studio.slice/api.service/cpu.stat", true, 123)]
    [InlineData("0::/", "/sys/fs/cgroup/cpu.stat", true, 123)]
    [InlineData("0::/", "/sys/fs/cgroup/cpu.stat", false, null)]
    [InlineData("0::/../api.service", "/sys/fs/cgroup/../api.service/cpu.stat", true, null)]
    [InlineData("2:cpu:/api.service", "/sys/fs/cgroup/api.service/cpu.stat", true, null)]
    public void Reads_only_the_API_cgroup(string membership, string counterPath, bool scopedRoot, int? expected)
    {
        var result = TaskServerCgroupCpu.Read(path => path switch
        {
            "/proc/self/cgroup" => membership + "\n",
            "/sys/fs/cgroup/cgroup.type" => scopedRoot ? "domain" : null,
            _ when path == counterPath => "user_usec 20\nusage_usec 123\n",
            _ => null,
        });
        Assert.Equal((long?)expected, result?.Reading.CpuUsageMicroseconds);
    }

    private void Repeat(int intervals, double cores)
    {
        for (var i = 0; i < intervals; i++) Next(cores);
    }

    private void Next(double cores, int seconds = 15, string scope = "/service")
    {
        _clock.Advance(TimeSpan.FromSeconds(seconds));
        _usage += (long)Math.Round(cores * seconds * 1_000_000);
        Observe(scope);
    }

    private void Observe(string scope = "/service")
        => _monitor.Observe((scope, new(_usage, null)), Cadence, 12, 99, new(30, 2));

    private sealed class IncidentLog : ILogger<PipelineHealthService>
    {
        public List<string> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Entries.Add(formatter(state, exception));
    }
}
