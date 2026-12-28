using System.Globalization;
using System.Text.Json;
using AgentRunner.WorkContainers;

namespace AgentRunner;

/// <summary>The running worker a watch looks after. A relaunched worker is another subject.</summary>
internal sealed record WorkerMemorySubject(string WorkerDirectory, int ProcessId, DateTime ProcessStartedAtUtc)
{
    public static WorkerMemorySubject? From(string workerDirectory, int? processId, DateTime? startedAtUtc)
        => processId is > 0 && startedAtUtc is { } started ? new(workerDirectory, processId.Value, started) : null;
}

/// <summary>
/// The raises one worker process received, in its worker directory, so a
/// replacement daemon keeps counting. Written before the limit changes:
/// <see cref="MemoryMaxBytes"/> above the limit in force means that raise
/// never took effect and does not count.
/// </summary>
internal sealed record WorkerMemoryRaises(int ProcessId, DateTime ProcessStartedAtUtc, int Raises, long MemoryMaxBytes)
{
    internal const string FileName = "memory-raises.json";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static int CountFor(WorkerMemorySubject subject, long maxBytes)
    {
        var path = Path.Combine(subject.WorkerDirectory, FileName);
        if (!File.Exists(path)) return 0;
        WorkerMemoryRaises? recorded;
        try { recorded = JsonSerializer.Deserialize<WorkerMemoryRaises>(File.ReadAllText(path), Json); }
        // The ceiling must hold, so an unreadable record allows no further raise.
        catch (JsonException) { return WorkerMemoryRaisePolicy.MaximumRaises; }
        if (recorded is null || recorded.ProcessId != subject.ProcessId
            || (recorded.ProcessStartedAtUtc - subject.ProcessStartedAtUtc).Duration() > ProcessSignalPolicy.StartTimeTolerance)
            return 0;
        return maxBytes < recorded.MemoryMaxBytes ? recorded.Raises - 1 : recorded.Raises;
    }

    public void Save(string workerDirectory)
    {
        var path = Path.Combine(workerDirectory, FileName);
        var temporary = path + $".{Environment.ProcessId}.tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(this, Json));
        File.Move(temporary, path, overwrite: true);
    }
}

/// <summary>
/// Looks after the memory limit of one running worker from the daemon
/// (AGT-5623). It cannot run inside the worker, because the kernel slows down
/// every process of a throttled cgroup. A throttled worker gets a higher limit
/// while the host has memory to spare; otherwise its largest command ends after
/// five minutes. Each raise and each stop is one line for the journal and the
/// run evidence. A worker without a memory limit or without PSI is left alone.
/// </summary>
internal sealed class WorkerMemoryThrottleWatch : IAsyncDisposable
{
    private readonly Func<WorkerMemorySubject?> _subject;
    private readonly string _attemptId;
    private readonly IReadOnlyList<string> _cliBinaries;
    private readonly Action<string> _journal;
    private readonly Action<string> _evidence;
    private readonly Func<HostMemory> _readHost;
    private readonly TimeProvider _clock;
    private readonly WorkerThrottleWindow _window = new();
    private readonly CancellationTokenSource _stop = new();
    private Task _loop = Task.CompletedTask;
    private WorkerMemorySubject? _current;
    private DateTime? _waitingSince;
    private bool _raiseRefused;
    private bool _disposed;

    internal WorkerMemoryThrottleWatch(
        Func<WorkerMemorySubject?> subject, string attemptId, IReadOnlyList<string> cliBinaries,
        Action<string> journal, Action<string> evidence,
        Func<HostMemory>? readHost = null, TimeProvider? clock = null)
    {
        _subject = subject;
        _attemptId = attemptId;
        _cliBinaries = cliBinaries;
        _journal = journal;
        _evidence = evidence;
        _readHost = readHost ?? HostMemory.Read;
        _clock = clock ?? TimeProvider.System;
    }

    public static WorkerMemoryThrottleWatch Start(
        Func<WorkerMemorySubject?> subject, string attemptId, RunnerOptions options,
        Action<string> journal, Action<string> evidence)
    {
        var watch = new WorkerMemoryThrottleWatch(subject, attemptId,
            [options.ClaudeCliBin, options.CodexCliBin, options.AgyCliBin], journal, evidence);
        if (WorkerCgroup.IsSupported) watch._loop = watch.RunAsync();
        return watch;
    }

    private async Task RunAsync()
    {
        try
        {
            while (true)
            {
                await Task.Delay(WorkerThrottleWindow.SampleInterval, _clock, _stop.Token);
                try { Sample(); }
                catch (Exception exception)
                {
                    // The next sample gets another chance; the run itself must not fail here.
                    _journal($"[runner] worker-memory-throttle attempt={_attemptId} sample failed: "
                        + $"{exception.GetType().Name}: {exception.Message}");
                }
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
    }

    /// <summary>One observation and at most one action.</summary>
    internal void Sample()
    {
        var subject = _subject();
        if (subject != _current)
        {
            _current = subject;
            StartOver();
        }
        if (subject is null || WorkerCgroup.DirectoryFor(subject.WorkerDirectory) is not { } cgroup) return;
        if (WorkerCgroup.ReadMemory(cgroup) is not { MaxBytes: > 0, HighBytes: > 0, HighEvents: >= 0 } reading)
        {
            StartOver();
            return;
        }

        var now = _clock.GetUtcNow().UtcDateTime;
        if (!_window.Observe(now, reading))
        {
            _waitingSince = null;
            _raiseRefused = false;
            return;
        }

        var host = _readHost();
        var raises = WorkerMemoryRaises.CountFor(subject, reading.MaxBytes);
        var decision = WorkerMemoryRaisePolicy.Decide(reading.MaxBytes, reading.HighBytes, raises, host,
            _raiseRefused, now - (_waitingSince ?? now));
        switch (decision.Action)
        {
            case WorkerMemoryAction.Raise:
                Raise(subject, cgroup, reading, decision, raises, host);
                break;
            case WorkerMemoryAction.Stop:
                StopLargestCommand(subject, cgroup, reading, decision, host, now);
                break;
            default:
                _waitingSince ??= now;
                break;
        }
    }

    private void Raise(WorkerMemorySubject subject, string cgroup, WorkerMemoryReading reading,
        WorkerMemoryDecision decision, int raises, HostMemory host)
    {
        string? refusal;
        try
        {
            new WorkerMemoryRaises(subject.ProcessId, subject.ProcessStartedAtUtc, raises + 1, decision.MaxBytes)
                .Save(subject.WorkerDirectory);
            refusal = WorkerCgroup.RaiseMemoryLimit(cgroup, reading.MaxBytes, decision.MaxBytes, decision.HighBytes);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            refusal = exception.Message;
        }
        if (refusal is not null)
        {
            // Stays throttled, so the next sample waits for the stop instead of retrying.
            _raiseRefused = true;
            _journal($"{Head("raise-failed", cgroup)} {Limits(reading, reading.MaxBytes, reading.HighBytes, host)} reason={refusal}");
            return;
        }
        StartOver();
        Report($"{Head("raised", cgroup)} {Limits(reading, decision.MaxBytes, decision.HighBytes, host)} "
            + $"raise={raises + 1}/{WorkerMemoryRaisePolicy.MaximumRaises} "
            + $"The kernel slowed this worker down at {WorkerResourceEnvelope.FormatBytes(reading.HighBytes)} for a minute "
            + "and the host had memory to spare, so the limit was raised.");
    }

    private void StopLargestCommand(WorkerMemorySubject subject, string cgroup, WorkerMemoryReading reading,
        WorkerMemoryDecision decision, HostMemory host, DateTime now)
    {
        var limits = Limits(reading, reading.MaxBytes, reading.HighBytes, host);
        var command = WorkerCommandTree.FindLargest(cgroup, subject.ProcessId, _cliBinaries);
        // Read before the stop: afterwards the process is gone.
        var name = command is null ? null : WorkerMemoryWatch.ReadCommand(command.LargestPid);
        if (command is null || !WorkerCommandTree.Stop(cgroup, command, _journal))
        {
            _waitingSince = now;
            _journal($"{Head("stop-failed", cgroup)} {limits} obstacle={decision.Obstacle} "
                + (command is null ? "The worker runs no command that could be stopped."
                    : $"pid={command.Roots[0]} The command could not be stopped."));
            return;
        }
        StartOver();
        Report($"{Head("stopped", cgroup)} {limits} obstacle={decision.Obstacle} "
            + $"pid={command.Roots[0]} processes={command.Pids.Count} rss={WorkerResourceEnvelope.FormatBytes(command.RssBytes)} "
            + $"The kernel slowed this worker down at {WorkerResourceEnvelope.FormatBytes(reading.HighBytes)} for more than "
            + $"{WorkerMemoryRaisePolicy.WaitForMemory.TotalMinutes:0} minutes and "
            + (decision.Obstacle switch
            {
                WorkerMemoryRaisePolicy.RaisesUsed => "its limit had been raised as often as allowed",
                WorkerMemoryRaisePolicy.RaiseRefused => "its limit could not be raised",
                _ => "the host had no memory to spare",
            })
            + $", so the runner stopped its largest command '{name}'. The agent keeps running. "
            + "Run fewer builds side by side or a narrower test selection.");
    }

    private void StartOver()
    {
        _window.Reset();
        _waitingSince = null;
        _raiseRefused = false;
    }

    private void Report(string line)
    {
        _journal(line);
        try { _evidence(line); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _journal($"[runner] worker-memory-throttle attempt={_attemptId} run evidence not written: {exception.Message}");
        }
    }

    private string Head(string action, string cgroup)
        => $"[runner] worker-memory-throttle action={action} attempt={_attemptId} worker={Path.GetFileName(cgroup)}";

    private static string Limits(WorkerMemoryReading before, long maxBytes, long highBytes, HostMemory host)
        => string.Create(CultureInfo.InvariantCulture,
            $"memoryMaxBefore={WorkerResourceEnvelope.FormatBytes(before.MaxBytes)} memoryMaxAfter={WorkerResourceEnvelope.FormatBytes(maxBytes)} "
            + $"memoryHighBefore={WorkerResourceEnvelope.FormatBytes(before.HighBytes)} memoryHighAfter={WorkerResourceEnvelope.FormatBytes(highBytes)} "
            + $"memoryAvailable={WorkerResourceEnvelope.FormatBytes(host.AvailableBytes)} pressureAvg60={before.SomeAvg60:0.0}%");

    /// <summary>Ends the watch and waits for a running sample. Must precede the release of the worker's cgroup.</summary>
    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await _stop.CancelAsync();
        await _loop;
        _stop.Dispose();
    }
}
