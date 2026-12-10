using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentStudio.Git;
using AgentStudio.Management;
using AgentStudio.Infrastructure.Persistence;
using AgentStudio.Pipeline;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Runner;

internal sealed record TaskServerCpuIncident(string HostId, string Service, DateTimeOffset OpenedAt);
internal sealed record TaskServerCpuStatus(string HostId, string Service, int? HostCores, double? HostCpuPercent,
    double? CoresUsed, double? MeanCores, DateTimeOffset? SampledAt, double? SampleAgeSeconds,
    string SampleState, GitSpawnCounters? Git, TaskServerCpuIncident? Incident);

/// <summary>Tracks one CPU warning for the local Task Server API service.</summary>
public sealed class TaskServerCpuMonitor
{
    private const string Service = "task-server";
    private const double WarningCores = 2.0;
    private const double RecoveryCores = 1.5;
    private static readonly TimeSpan WarningWindow = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan RecoveryWindow = TimeSpan.FromMinutes(1);

    private readonly object _gate = new();
    private readonly Queue<CpuInterval> _window = new();
    private readonly TimeProvider _clock;
    private readonly ILogger<PipelineHealthService> _publisher;
    private readonly IAtomicJsonFileWriter _writer;
    private readonly string _incidentPath;
    private readonly long _started;
    private IncidentState? _storedState;
    private bool _commitUncertain;
    private bool _publicationSent;
    private IncidentTransition? _pendingCommit;
    private CounterSample? _previous;
    private TimeSpan? _lastObservation;
    private TimeSpan? _lastDelta;
    private TimeSpan _staleAfter;
    private TimeSpan _belowThreshold;
    private TaskServerCpuStatus _status;

    private sealed record CounterSample(string Scope, long UsageMicroseconds, TimeSpan At);
    private sealed record CpuInterval(TimeSpan Start, TimeSpan End, double Cores);
    private sealed record IncidentTransition(TaskServerCpuStatus Status, DateTimeOffset At, bool Recovered);
    private sealed record IncidentState(TaskServerCpuIncident? Incident, IncidentTransition? PendingPublication);

    public TaskServerCpuMonitor(TimeProvider clock, StudioSelfObserver host, ILogger<PipelineHealthService> publisher,
        IAtomicJsonFileWriter writer)
        : this(clock, host, publisher, writer, LocalStateRoot.Combine("agentstudio"))
    {
    }

    internal TaskServerCpuMonitor(TimeProvider clock, StudioSelfObserver host, ILogger<PipelineHealthService> publisher,
        IAtomicJsonFileWriter writer, string stateRoot)
    {
        _clock = clock;
        _publisher = publisher;
        _writer = writer;
        _started = clock.GetTimestamp();
        var hostId = host.MachineId;
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(hostId)));
        _incidentPath = Path.Combine(stateRoot, "task-server-cpu", key + ".json");
        _status = new(hostId, Service, null, null, null, null, null, null, "missing", null, null);
    }

    internal void Sample(TimeSpan cadence, int? hostCores, double? hostCpuPercent)
        => Observe(TaskServerCgroupCpu.Read(), cadence, hostCores, hostCpuPercent, GitProcessTelemetry.GetSpawnCounters());

    internal void Observe((string Scope, CgroupReading Reading)? sample, TimeSpan cadence, int? hostCores,
        double? hostCpuPercent, GitSpawnCounters? git = null)
    {
        lock (_gate)
        {
            var at = _clock.GetElapsedTime(_started);
            if (at <= _lastObservation) return;
            _lastObservation = at;
            if (!TryRestore() || !TryCommitTransition() || !TryPublishTransition()) return;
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
            var now = _clock.GetUtcNow();
            _lastDelta = at;
            _status = _status with { CoresUsed = cores, MeanCores = mean, SampledAt = now, SampleState = "fresh" };

            if (_status.Incident is null && mean is >= WarningCores)
            {
                _pendingCommit = new(_status with { Incident = new(_status.HostId, Service, now) }, now, Recovered: false);
            }
            else if (_status.Incident is not null)
            {
                _belowThreshold = cores < RecoveryCores ? _belowThreshold + duration : TimeSpan.Zero;
                if (_belowThreshold >= RecoveryWindow)
                    _pendingCommit = new(_status, now, Recovered: true);
            }
            if (TryCommitTransition()) TryPublishTransition();
        }
    }

    private bool TryRestore()
    {
        if (_storedState is not null) return true;
        try
        {
            var state = ReadState();
            if (state is not null)
            {
                // A restart can see a rename whose directory sync failed.
                FlushStateDirectoryParents();
                AtomicJsonFileWriter.FlushDirectory(_incidentPath);
            }
            _storedState = state ?? new(null, null);
            _status = _status with { Incident = _storedState.Incident };
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _publisher.LogWarning(ex, "Could not read Task Server CPU incident state for host {Host}", _status.HostId);
            return false;
        }
    }

    private IncidentState? ReadState()
    {
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(_incidentPath));
            var root = document.RootElement;
            // Earlier versions stored a bare incident or JSON null.
            if (root.ValueKind == JsonValueKind.Null) return new(null, null);
            if (root.ValueKind != JsonValueKind.Object)
                throw new JsonException("Invalid Task Server CPU incident state.");
            var state = root.TryGetProperty(nameof(IncidentState.Incident), out _)
                ? root.Deserialize<IncidentState>()!
                : new(root.Deserialize<TaskServerCpuIncident>(), null);
            if (state.Incident is { } incident && !IsLocalIncident(incident))
                throw new JsonException("Invalid Task Server CPU incident identity.");
            if (state.PendingPublication is { } transition
                && (transition.Status?.Incident is not { } opened || !IsLocalIncident(opened)
                    || transition.Status.HostId != opened.HostId || transition.Status.Service != opened.Service
                    || transition.At == default || state.Incident != (transition.Recovered ? null : opened)))
                throw new JsonException("Invalid Task Server CPU incident transition.");
            return state;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    private bool IsLocalIncident(TaskServerCpuIncident incident)
        => incident.HostId == _status.HostId && incident.Service == Service && incident.OpenedAt != default;

    private void FlushStateDirectoryParents()
    {
        var directory = Path.GetDirectoryName(_incidentPath)!;
        AtomicJsonFileWriter.FlushDirectory(Path.GetDirectoryName(directory)!);
        AtomicJsonFileWriter.FlushDirectory(directory);
    }

    private bool TryCommitTransition()
    {
        if (_pendingCommit is not { } transition) return true;
        var incident = transition.Recovered ? null : transition.Status.Incident;
        var state = new IncidentState(incident, transition);
        try
        {
            if (_commitUncertain)
            {
                var stored = ReadState() ?? new(null, null);
                if (stored != state && stored != _storedState)
                    throw new IOException("Task Server CPU incident state changed during an interrupted write.");
            }
            Directory.CreateDirectory(Path.GetDirectoryName(_incidentPath)!);
            FlushStateDirectoryParents();
            _writer.WriteJson(_incidentPath, state);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _commitUncertain |= ex is DirectoryDurabilityException;
            _publisher.LogWarning(ex, "Could not persist Task Server CPU incident state for host {Host}", _status.HostId);
            return false;
        }

        _commitUncertain = false;
        _pendingCommit = null;
        _storedState = state;
        _status = _status with { Incident = incident };
        if (transition.Recovered)
        {
            // Re-arm with new samples so pre-recovery load cannot reopen the incident.
            _status = _status with { MeanCores = null };
            _window.Clear();
            _belowThreshold = TimeSpan.Zero;
        }
        return true;
    }

    private bool TryPublishTransition()
    {
        if (_storedState?.PendingPublication is not { } transition) return true;
        if (!_publicationSent)
        {
            PipelineHealthService.PublishServiceCpuIncident(_publisher, transition.Status, transition.At, transition.Recovered);
            _publicationSent = true;
        }

        // A restart between publication and acknowledgement can replay the
        // same event, with the original host, service, opening time and phase.
        var acknowledged = _storedState with { PendingPublication = null };
        try
        {
            _writer.WriteJson(_incidentPath, acknowledged);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _publisher.LogWarning(ex, "Could not acknowledge Task Server CPU incident publication for host {Host}", _status.HostId);
            return false;
        }
        _storedState = acknowledged;
        _publicationSent = false;
        return true;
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

    internal TaskServerCpuStatus? Snapshot()
    {
        lock (_gate)
        {
            if (!TryRestore()) return null;
            var age = _lastDelta is { } at ? _clock.GetElapsedTime(_started) - at : (TimeSpan?)null;
            var result = _status with { SampleAgeSeconds = age?.TotalSeconds };
            return age >= _staleAfter && result.SampleState == "fresh"
                ? result with { SampleState = "stale", CoresUsed = null, MeanCores = null }
                : result;
        }
    }
}
