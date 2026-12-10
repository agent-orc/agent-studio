using System.Text.Json;
using AgentStudio.Git;
using AgentStudio.Management;
using AgentStudio.Pipeline;
using AgentStudio.Infrastructure.Persistence;
using AgentStudio.Runner;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

public sealed class TaskServerCpuMonitorTests : IDisposable
{
    private static readonly TimeSpan Cadence = TimeSpan.FromSeconds(15);
    private readonly FakeTimeProvider _clock = new();
    private readonly IncidentLog _log = new();
    private readonly string _stateRoot = Path.Combine(Path.GetTempPath(), $"task-server-cpu-tests-{Guid.NewGuid():N}");
    private TaskServerCpuMonitor _monitor;
    private long _usage;

    public TaskServerCpuMonitorTests()
    {
        _monitor = CreateMonitor();
        Observe();
    }

    private TaskServerCpuMonitor CreateMonitor(IAtomicJsonFileWriter? writer = null, string host = "run-host")
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [StudioSelfObserver.MachineIdKey] = host,
        }).Build();
        return new(_clock, new StudioSelfObserver(configuration, _clock), _log,
            writer ?? new AtomicJsonFileWriter(), _stateRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_stateRoot)) Directory.Delete(_stateRoot, recursive: true);
    }

    [Fact]
    public void Host_contention_and_short_startup_burst_do_not_open_an_incident()
    {
        Next(12);
        Repeat(7, 0.1);
        var snapshot = Snapshot();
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
        Assert.Equal(272d / 120, Snapshot().MeanCores!.Value, precision: 5);
        Next(2);
        Assert.Equal(242d / 120, Snapshot().MeanCores!.Value, precision: 5);
        Assert.Single(_log.Entries);
    }

    [Fact]
    public void Opens_once_at_two_cores_and_recovers_only_after_a_full_minute_strictly_below_recovery_threshold()
    {
        Repeat(7, 2);
        Assert.Null(Snapshot().Incident);
        Next(2);
        var opened = Snapshot().Incident!;
        Assert.Equal("run-host", opened.HostId);
        Assert.Equal("task-server", opened.Service);

        Observe();
        Repeat(12, 4);
        Repeat(3, 1.49);
        Next(1.5);
        Repeat(3, 1.49);
        Assert.Equal(opened, Snapshot().Incident);
        Assert.Single(_log.Entries);
        Next(1.49);
        Assert.Null(Snapshot().Incident);
        Assert.Equal(2, _log.Entries.Count);
        Assert.Contains("pipeline_health_alarm_cleared kind=task-server-cpu", _log.Entries[1]);

        Next(1);
        Assert.Null(Snapshot().Incident);
        Repeat(8, 2);
        Assert.NotEqual(opened, Snapshot().Incident);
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
        var opened = Snapshot().Incident;
        Repeat(3, 1);
        _clock.Advance(interruption == "stale" ? Cadence * 2 : Cadence);
        if (interruption == "stale")
        {
            var stale = Snapshot();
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

        var gap = Snapshot();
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
        Assert.Equal(opened, Snapshot().Incident);
        Next(1, scope: scope);
        Assert.Null(Snapshot().Incident);
        Assert.Equal(2, _log.Entries.Count);
    }

    [Fact]
    public void Snapshot_keeps_zero_values_and_reports_elapsed_sample_age_and_sampled_git_totals()
    {
        Next(0);
        _clock.Advance(TimeSpan.FromSeconds(7));
        var snapshot = Snapshot();
        Assert.Equal(0, snapshot.CoresUsed);
        Assert.Equal(7, snapshot.SampleAgeSeconds);
        Assert.Equal(new GitSpawnCounters(30, 2), snapshot.Git);
        Assert.Null(snapshot.MeanCores);
        Assert.Null(snapshot.Incident);
    }

    [Fact]
    public void Restart_restores_the_same_host_incident_and_requires_a_new_minute_of_recovery()
    {
        Repeat(8, 3);
        var opened = Assert.IsType<TaskServerCpuIncident>(Snapshot().Incident);
        Repeat(3, 1);

        _monitor = CreateMonitor();
        var restored = Snapshot();
        Assert.Equal(opened, restored.Incident);
        Assert.Equal("missing", restored.SampleState);
        Assert.Null(restored.SampleAgeSeconds);
        Assert.Null(CreateMonitor(host: "other-host").Snapshot()!.Incident);
        Observe();
        Repeat(3, 1);
        Assert.Equal(opened, Snapshot().Incident);
        Repeat(8, 3);
        Assert.Equal(opened, Snapshot().Incident);
        Assert.Single(_log.Entries);

        Repeat(3, 1);
        Assert.Equal(opened, Snapshot().Incident);
        Next(1);
        Assert.Null(Snapshot().Incident);
        Assert.Equal(2, _log.Entries.Count);
        Assert.Null(CreateMonitor().Snapshot()!.Incident);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Failed_writes_leave_transitions_unpublished_until_the_same_write_is_durable(bool afterRename)
    {
        var writer = new InterruptibleWriter { FailNextWrite = true, AfterRename = afterRename };
        _monitor = CreateMonitor(writer);
        Observe();
        Repeat(8, 3);
        Assert.Null(Snapshot().Incident);
        Assert.DoesNotContain(_log.Entries, entry => entry.StartsWith("pipeline_health_alarm kind="));

        Next(3);
        var opened = Assert.IsType<TaskServerCpuIncident>(Snapshot().Incident);
        Assert.Equal(_clock.GetUtcNow() - Cadence, opened.OpenedAt);
        Assert.Equal(opened, CreateMonitor().Snapshot()!.Incident);
        Assert.Single(_log.Entries, entry => entry.StartsWith("pipeline_health_alarm kind="));

        writer.FailNextWrite = true;
        Repeat(4, 1);
        Assert.Equal(opened, Snapshot().Incident);
        Assert.DoesNotContain(_log.Entries, entry => entry.StartsWith("pipeline_health_alarm_cleared"));

        Next(1);
        Assert.Null(Snapshot().Incident);
        Assert.Null(CreateMonitor().Snapshot()!.Incident);
        Assert.Single(_log.Entries, entry => entry.StartsWith("pipeline_health_alarm_cleared"));
    }

    [Fact]
    public void Restart_confirms_the_visible_recovery_rename_before_exposing_or_publishing_it()
    {
        if (OperatingSystem.IsWindows()) return;

        Repeat(8, 3);
        var opened = Assert.IsType<TaskServerCpuIncident>(Snapshot().Incident);
        using (AtomicJsonFileWriter.OverrideDirectoryOperationsForTests(
            directory => Path.GetFileName(directory) == "task-server-cpu" ? 1 : 0,
            descriptor => descriptor == 1 ? -1 : 0,
            _ => { }))
        {
            Repeat(4, 1);
            Assert.Equal(opened, Snapshot().Incident);

            _monitor = CreateMonitor();
            Assert.Null(_monitor.Snapshot());
            Observe();
            Assert.DoesNotContain(_log.Entries, entry => entry.StartsWith("pipeline_health_alarm_cleared"));
        }

        Next(1);
        Assert.Null(Snapshot().Incident);
        Assert.Single(_log.Entries, entry => entry.StartsWith("pipeline_health_alarm_cleared"));
    }

    [Theory]
    [InlineData(false, "pipeline_health_alarm kind=task-server-cpu")]
    [InlineData(true, "pipeline_health_alarm_cleared kind=task-server-cpu")]
    public void Restart_publishes_a_durable_transition_interrupted_before_publication(bool recovery, string message)
    {
        var writer = new ExitAfterWrite();
        _monitor = CreateMonitor(writer);
        Observe();
        Repeat(recovery ? 8 : 7, 3);
        if (recovery) Repeat(3, 1);

        writer.ExitOnNextWrite = true;
        Assert.Throws<SimulatedExit>(() => Next(recovery ? 1 : 3));
        Assert.DoesNotContain(_log.Entries, entry => entry.StartsWith(message));

        _monitor = CreateMonitor();
        Observe();
        var incident = Snapshot().Incident;
        if (recovery) Assert.Null(incident);
        else Assert.Equal(_clock.GetUtcNow(), Assert.IsType<TaskServerCpuIncident>(incident).OpenedAt);
        Assert.Single(_log.Entries, entry => entry.StartsWith(message));

        _monitor = CreateMonitor();
        Observe();
        Assert.Single(_log.Entries, entry => entry.StartsWith(message));
    }

    [Fact]
    public void Restart_loads_a_legacy_incident_without_republishing_its_opening()
    {
        Repeat(8, 3);
        var opened = Assert.IsType<TaskServerCpuIncident>(Snapshot().Incident);
        var statePath = Assert.Single(Directory.GetFiles(_stateRoot, "*.json", SearchOption.AllDirectories));
        new AtomicJsonFileWriter().Write(statePath, JsonSerializer.Serialize(opened));

        _monitor = CreateMonitor();
        Observe();
        Assert.Equal(opened, Snapshot().Incident);
        Assert.Single(_log.Entries);
    }

    [Fact]
    public void Failed_publication_acknowledgement_retries_without_republishing_in_the_same_process()
    {
        var writer = new InterruptibleWriter();
        _monitor = CreateMonitor(writer);
        Observe();
        _log.OnEntry = entry =>
        {
            if (entry.StartsWith("pipeline_health_alarm kind=task-server-cpu")) writer.FailNextWrite = true;
        };

        Repeat(8, 3);
        var incident = Assert.IsType<TaskServerCpuIncident>(Snapshot().Incident);
        Assert.Contains(_log.Entries, entry => entry.StartsWith("Could not acknowledge"));
        Next(3);
        Assert.Equal(incident, Snapshot().Incident);

        _monitor = CreateMonitor();
        Observe();
        Assert.Equal(incident, Snapshot().Incident);
        Assert.Single(_log.Entries, entry => entry.StartsWith("pipeline_health_alarm kind=task-server-cpu"));
    }

    [Fact]
    public void Unreadable_state_cannot_report_recovery_or_be_overwritten_by_new_observations()
    {
        Repeat(8, 3);
        var statePath = Assert.Single(Directory.GetFiles(_stateRoot, "*.json", SearchOption.AllDirectories));
        var saved = File.ReadAllText(statePath);
        File.WriteAllText(statePath, "{");
        _monitor = CreateMonitor();
        Assert.Null(_monitor.Snapshot());
        Observe();
        Repeat(8, 3);
        Assert.Equal("{", File.ReadAllText(statePath));

        new AtomicJsonFileWriter().Write(statePath, saved);
        Assert.NotNull(Snapshot().Incident);
        Assert.Single(_log.Entries, entry => entry.StartsWith("pipeline_health_alarm kind="));
    }

    [Theory]
    [InlineData("/system.slice/agent-studio-api.service", false, false, true)]
    [InlineData("/system.slice/other.service", false, true, false)]
    [InlineData("/user.slice/user-1000.slice/user@1000.service/app.slice/session-42.scope", false, true, false)]
    [InlineData("/user.slice/session-42.scope", true, true, false)]
    [InlineData("/studio.slice/docker-{id}.scope", true, false, true)]
    [InlineData("/studio.slice/docker-{id}.scope", false, false, false)]
    [InlineData("/docker/{id}", true, false, true)]
    [InlineData("/", true, true, true)]
    [InlineData("/", false, true, false)]
    [InlineData("/", true, false, false)]
    [InlineData("/../agent-studio-api.service", false, true, false)]
    public void Reads_only_the_API_cgroup(string scope, bool isDockerInit, bool scopedRoot, bool expected)
    {
        scope = scope.Replace("{id}", new string('a', 64), StringComparison.Ordinal);
        var counterPath = "/sys/fs/cgroup" + scope.TrimEnd('/') + "/cpu.stat";
        var result = TaskServerCgroupCpu.Read(path => path switch
        {
            "/proc/self/cgroup" => $"2:cpu:/api.service\n0::{scope}\n",
            "/sys/fs/cgroup/cgroup.type" => scopedRoot ? "domain" : null,
            _ when path == counterPath => "user_usec 20\nusage_usec 123\n",
            _ => null,
        }, isDockerInit);
        Assert.Equal(expected ? 123L : (long?)null, result?.Reading.CpuUsageMicroseconds);
    }

    private TaskServerCpuStatus Snapshot() => Assert.IsType<TaskServerCpuStatus>(_monitor.Snapshot());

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

    private sealed class SimulatedExit : Exception;

    private sealed class ExitAfterWrite : IAtomicJsonFileWriter
    {
        private readonly AtomicJsonFileWriter _writer = new();
        public bool ExitOnNextWrite { get; set; }

        public void Write(string path, string content)
        {
            _writer.Write(path, content);
            if (ExitOnNextWrite) throw new SimulatedExit();
        }
    }

    private sealed class InterruptibleWriter : IAtomicJsonFileWriter
    {
        private readonly AtomicJsonFileWriter _writer = new();
        public bool FailNextWrite { get; set; }
        public bool AfterRename { get; init; }

        public void Write(string path, string content)
        {
            if (!FailNextWrite)
            {
                _writer.Write(path, content);
                return;
            }
            FailNextWrite = false;
            if (!AfterRename) throw new IOException("Injected write failure.");
            _writer.Write(path, content);
            throw new DirectoryDurabilityException(path, Path.GetDirectoryName(path)!, "fsync", 5);
        }
    }

    private sealed class IncidentLog : ILogger<PipelineHealthService>
    {
        public List<string> Entries { get; } = [];
        public Action<string>? OnEntry { get; set; }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var message = formatter(state, exception);
            Entries.Add(message);
            OnEntry?.Invoke(message);
        }
    }
}
