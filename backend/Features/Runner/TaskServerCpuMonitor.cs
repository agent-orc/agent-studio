using AgentStudio.Git;
using AgentStudio.Management;
using AgentStudio.Pipeline;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Runner;

internal sealed record TaskServerCpuIncident(string HostId, string Service, DateTimeOffset OpenedAt);
internal sealed record TaskServerCpuStatus(string HostId, string Service, int? HostCores, double? HostCpuPercent,
    double? CoresUsed, double? MeanCores, DateTimeOffset? SampledAt, double? SampleAgeSeconds,
    string SampleState, GitSpawnCounters? Git, TaskServerCpuIncident? Incident);

/// <summary>Tracks one CPU warning for the local Task Server API service.</summary>
public sealed class TaskServerCpuMonitor(TimeProvider clock, StudioSelfObserver host, ILogger<PipelineHealthService> publisher)
{
    private const string Service = "task-server";
    private const double WarningCores = 2.0;
    private const double RecoveryCores = 1.5;
    private static readonly TimeSpan WarningWindow = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan RecoveryWindow = TimeSpan.FromMinutes(1);

    private readonly object _gate = new();
    private readonly Queue<CpuInterval> _window = new();
    private readonly long _started = clock.GetTimestamp();
    private CounterSample? _previous;
    private TimeSpan? _lastObservation;
    private TimeSpan? _lastDelta;
    private TimeSpan _staleAfter;
    private TimeSpan _belowThreshold;
    private TaskServerCpuStatus _status = new(host.MachineId, Service, null, null, null, null, null, null, "missing", null, null);

    private sealed record CounterSample(string Scope, long UsageMicroseconds, TimeSpan At);
    private sealed record CpuInterval(TimeSpan Start, TimeSpan End, double Cores);

    internal void Sample(TimeSpan cadence, int? hostCores, double? hostCpuPercent)
        => Observe(TaskServerCgroupCpu.Read(), cadence, hostCores, hostCpuPercent, GitProcessTelemetry.GetSpawnCounters());

    internal void Observe((string Scope, CgroupReading Reading)? sample, TimeSpan cadence, int? hostCores,
        double? hostCpuPercent, GitSpawnCounters? git = null)
    {
        lock (_gate)
        {
            var at = clock.GetElapsedTime(_started);
            if (at <= _lastObservation) return;
            _lastObservation = at;
            _staleAfter = cadence * 2;
            _status = _status with { HostCores = hostCores, HostCpuPercent = hostCpuPercent, Git = git };

            var prior = _previous;
            _previous = sample is { } scoped && scoped.Reading.CpuUsageMicroseconds is >= 0 and var usage
                ? new(scoped.Scope, usage, at) : null;
            if (_previous is not { } current || prior is null || current.Scope != prior.Scope
                || current.UsageMicroseconds < prior.UsageMicroseconds || at - prior.At >= _staleAfter)
            {
                _window.Clear();
                _belowThreshold = TimeSpan.Zero;
                _status = _status with
                {
                    CoresUsed = null, MeanCores = null, SampleState = _previous is null ? "missing" : "warming",
                };
                return;
            }

            var duration = at - prior.At;
            var cores = (current.UsageMicroseconds - prior.UsageMicroseconds) / (duration.TotalSeconds * 1_000_000);
            var mean = UpdateMean(new(prior.At, at, cores));
            var now = clock.GetUtcNow();
            _lastDelta = at;
            _status = _status with { CoresUsed = cores, MeanCores = mean, SampledAt = now, SampleState = "fresh" };

            if (_status.Incident is null && mean is >= WarningCores)
            {
                _status = _status with { Incident = new(_status.HostId, Service, now) };
                PipelineHealthService.PublishServiceCpuIncident(publisher, _status, now, recovered: false);
            }
            else if (_status.Incident is not null)
            {
                _belowThreshold = cores < RecoveryCores ? _belowThreshold + duration : TimeSpan.Zero;
                if (_belowThreshold >= RecoveryWindow)
                {
                    PipelineHealthService.PublishServiceCpuIncident(publisher, _status, now, recovered: true);
                    // Re-arm with new samples so pre-recovery load cannot reopen the incident.
                    _status = _status with { Incident = null, MeanCores = null };
                    _window.Clear();
                    _belowThreshold = TimeSpan.Zero;
                }
            }
        }
    }

    private double? UpdateMean(CpuInterval interval)
    {
        _window.Enqueue(interval);
        var cutoff = interval.End - WarningWindow;
        while (_window.Peek().End <= cutoff)
            _window.Dequeue();
        if (_window.Peek().Start > cutoff) return null;
        return _window.Sum(item => item.Cores * (item.End - (item.Start < cutoff ? cutoff : item.Start)).TotalSeconds)
            / WarningWindow.TotalSeconds;
    }

    internal TaskServerCpuStatus Snapshot()
    {
        lock (_gate)
        {
            var age = _lastDelta is { } at ? clock.GetElapsedTime(_started) - at : (TimeSpan?)null;
            var result = _status with { SampleAgeSeconds = age?.TotalSeconds };
            return age >= _staleAfter && result.SampleState == "fresh"
                ? result with { SampleState = "stale", CoresUsed = null, MeanCores = null }
                : result;
        }
    }
}
