using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentRunner.WorkContainers;
using AgentStudio.TaskServer.Contracts;

namespace AgentRunner.Execution;

/// <summary>One fenced attempt as the Task Server issued it.</summary>
public sealed record AttemptExecutionKey(string AttemptId, string LeaseId, long Fence);

/// <summary>What a caller submits: the attempt, its role and the choice persisted before launch.</summary>
public sealed record AttemptExecutionRequest(string Role, AttemptExecutionKey Key, AttemptExecutionChoice Choice);

/// <summary>
/// <see cref="Choice"/> is null only for a ledger entry written before the
/// choice existed; such an entry still loads and reports its state.
/// </summary>
public sealed record AttemptExecutionStatus(
    AttemptExecutionKey Key, string Executor, AttemptExecutionState State,
    AttemptExecutionChoice? Choice, string? Reason, DateTime UpdatedAtUtc);

/// <summary>The executor's result for one fence. <see cref="Digest"/> identifies it across duplicates and restarts.</summary>
public sealed record AttemptExecutionResult(
    AttemptExecutionKey Key, string Executor, string Outcome, int? ExitCode, string Digest, string Payload);

public sealed class AttemptExecutionException(AttemptExecutionErrorClass error, string message) : Exception(message)
{
    public AttemptExecutionErrorClass Error { get; } = error;
    public string Code => AttemptExecutionContract.Code(Error);
}

/// <summary>
/// The shared execution contract (AGT-5038). Every operation is keyed by the
/// attempt, lease and fence; a lower fence is stale and a duplicate call
/// returns the recorded state instead of acting twice. Reference:
/// <c>docs/areas/execution-and-runner/execution-contract.md</c>.
/// </summary>
public interface IAttemptExecutor
{
    string Kind { get; }
    Task<AttemptExecutionStatus> LookupAsync(AttemptExecutionKey key, CancellationToken ct);
    Task<AttemptExecutionStatus> CancelAsync(AttemptExecutionKey key, string reason, CancellationToken ct);
    /// <summary>Null while the attempt still runs.</summary>
    Task<AttemptExecutionResult?> CollectResultAsync(AttemptExecutionKey key, CancellationToken ct);
    Task<AttemptExecutionStatus> AcknowledgeAsync(AttemptExecutionKey key, string resultDigest, CancellationToken ct);
}

/// <summary>Submit carries the executor-specific work description.</summary>
public interface IAttemptExecutor<in TWork> : IAttemptExecutor
{
    Task<AttemptExecutionStatus> SubmitAsync(AttemptExecutionRequest request, TWork work, CancellationToken ct);
}

/// <summary>What a backend run produced; <see cref="Payload"/> is the executor's own receipt.</summary>
public sealed record AttemptExecutionOutput(string Outcome, int? ExitCode, string Payload);

/// <summary>
/// The durable part every executor shares. A host-local ledger entry per
/// attempt records the choice before the backend starts, then the state, the
/// result digest and the acknowledgement. A replacement executor instance
/// (after a daemon restart) never adopts a run it did not start: an entry that
/// was still submitted or running under another instance is reported
/// <see cref="AttemptExecutionState.Lost"/>, the typed infrastructure outcome.
/// </summary>
public abstract class DurableAttemptExecutor<TWork> : IAttemptExecutor<TWork>, IAsyncDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
    };
    private readonly string _directory;
    private readonly TimeProvider _clock;
    private readonly Action<string> _log;
    private readonly string _instance = Guid.NewGuid().ToString("N");
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ConcurrentDictionary<string, ActiveRun> _active = new(StringComparer.Ordinal);

    private sealed record ActiveRun(long Fence, CancellationTokenSource Stop, Task Completion);

    internal sealed record Entry(
        string AttemptId, string Role, string LeaseId, long Fence, string Executor,
        AttemptExecutionState State, string Instance, DateTime UpdatedAtUtc)
    {
        public AttemptExecutionChoice? Choice { get; init; }
        public string? Reason { get; init; }
        public string? Outcome { get; init; }
        public int? ExitCode { get; init; }
        public string? ResultDigest { get; init; }
    }

    protected DurableAttemptExecutor(string stateDirectory, TimeProvider? clock, Action<string>? log)
    {
        _directory = stateDirectory;
        _clock = clock ?? TimeProvider.System;
        _log = log ?? (_ => { });
    }

    public abstract string Kind { get; }

    /// <summary>Runs the backend for one attempt. Cancellation means the attempt was cancelled or superseded.</summary>
    protected abstract Task<AttemptExecutionOutput> RunAsync(AttemptExecutionRequest request, TWork work, CancellationToken ct);

    public async Task<AttemptExecutionStatus> SubmitAsync(AttemptExecutionRequest request, TWork work, CancellationToken ct)
    {
        AttemptExecutionContract.Validate(request.Choice);
        if (request.Choice.Executor != Kind)
            throw new AttemptExecutionException(AttemptExecutionErrorClass.ExecutorUnavailable,
                $"The choice names the {request.Choice.Executor} executor; this is the {Kind} executor.");
        var key = request.Key;
        await _gate.WaitAsync(ct);
        try
        {
            if (Read(key.AttemptId) is { } existing)
            {
                if (key.Fence < existing.Fence || key.Fence == existing.Fence && key.LeaseId != existing.LeaseId)
                    throw Stale(key, existing);
                if (key.Fence == existing.Fence)
                {
                    if (existing.Choice is { } recorded && !recorded.SameBinding(request.Choice))
                        throw new AttemptExecutionException(AttemptExecutionErrorClass.ChoiceConflict,
                            $"Attempt {key.AttemptId} fence {key.Fence} already chose another executor or capability.");
                    // A repeated submit (the caller lost the reply) never launches twice.
                    return Status(Observe(existing));
                }
                // A higher fence takes the attempt over; the older run loses its authority.
                if (_active.TryGetValue(key.AttemptId, out var older)) older.Stop.Cancel();
            }
            var entry = Write(new Entry(key.AttemptId, request.Role, key.LeaseId, key.Fence, Kind,
                AttemptExecutionState.Submitted, _instance, Now) { Choice = request.Choice });
            var stop = new CancellationTokenSource();
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var completion = Task.Run(async () =>
            {
                await started.Task;
                await ExecuteAsync(request, work, stop);
            }, CancellationToken.None);
            _active[key.AttemptId] = new ActiveRun(key.Fence, stop, completion);
            started.SetResult();
            return Status(entry);
        }
        finally { _gate.Release(); }
    }

    public async Task<AttemptExecutionStatus> LookupAsync(AttemptExecutionKey key, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try { return Status(Observe(Require(key))); }
        finally { _gate.Release(); }
    }

    public async Task<AttemptExecutionStatus> CancelAsync(AttemptExecutionKey key, string reason, CancellationToken ct)
    {
        Entry entry;
        ActiveRun? active = null;
        await _gate.WaitAsync(ct);
        try
        {
            entry = Observe(Require(key));
            // Cancellation is idempotent: a terminal or collected attempt keeps its state.
            if (!AttemptExecutionContract.CanMove(entry.State, AttemptExecutionState.Cancelled)) return Status(entry);
            entry = Write(entry with { State = AttemptExecutionState.Cancelled, Reason = reason, UpdatedAtUtc = Now });
            if (_active.TryGetValue(key.AttemptId, out var run) && run.Fence == key.Fence)
            {
                active = run;
                run.Stop.Cancel();
            }
        }
        finally { _gate.Release(); }
        // Return only after the backend has stopped and cleaned up its run.
        if (active is not null) await active.Completion.WaitAsync(ct);
        return Status(entry);
    }

    public async Task<AttemptExecutionResult?> CollectResultAsync(AttemptExecutionKey key, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var entry = Observe(Require(key));
            switch (entry.State)
            {
                case AttemptExecutionState.Submitted or AttemptExecutionState.Running:
                    return null;
                case AttemptExecutionState.Cancelled or AttemptExecutionState.Lost:
                    throw new AttemptExecutionException(AttemptExecutionErrorClass.ResultMissing,
                        $"Attempt {key.AttemptId} fence {key.Fence} ended {entry.State.ToString().ToLowerInvariant()} without a result.");
            }
            var payload = ReadPayload(entry);
            if (entry.State == AttemptExecutionState.Exited)
                entry = Write(entry with { State = AttemptExecutionState.Collected, UpdatedAtUtc = Now });
            // Collecting again returns the same digest: a duplicate never produces a second result.
            return new AttemptExecutionResult(key, entry.Executor, entry.Outcome ?? "unknown", entry.ExitCode,
                entry.ResultDigest!, payload);
        }
        finally { _gate.Release(); }
    }

    public async Task<AttemptExecutionStatus> AcknowledgeAsync(AttemptExecutionKey key, string resultDigest, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var entry = Observe(Require(key));
            if (entry.State is not (AttemptExecutionState.Collected or AttemptExecutionState.Acknowledged))
                throw new AttemptExecutionException(AttemptExecutionErrorClass.ResultMissing,
                    $"Attempt {key.AttemptId} fence {key.Fence} has no collected result to acknowledge.");
            if (!string.Equals(entry.ResultDigest, resultDigest, StringComparison.Ordinal))
                throw new AttemptExecutionException(AttemptExecutionErrorClass.ResultConflict,
                    $"Attempt {key.AttemptId} fence {key.Fence} recorded another result digest.");
            if (entry.State == AttemptExecutionState.Collected)
                entry = Write(entry with { State = AttemptExecutionState.Acknowledged, UpdatedAtUtc = Now });
            return Status(entry);
        }
        finally { _gate.Release(); }
    }

    /// <summary>Waits until this instance's run of the attempt has ended, then reports its state.</summary>
    public async Task<AttemptExecutionStatus> WaitAsync(AttemptExecutionKey key, CancellationToken ct)
    {
        if (_active.TryGetValue(key.AttemptId, out var run) && run.Fence == key.Fence)
            await run.Completion.WaitAsync(ct);
        return await LookupAsync(key, ct);
    }

    /// <summary>
    /// A stopping host stops its runs without settling them. Their entries stay
    /// submitted or running, so a replacement instance reports them lost.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        var runs = _active.Values.ToArray();
        foreach (var run in runs) run.Stop.Cancel();
        await Task.WhenAll(runs.Select(run => run.Completion));
        GC.SuppressFinalize(this);
    }

    private async Task ExecuteAsync(AttemptExecutionRequest request, TWork work, CancellationTokenSource stop)
    {
        var key = request.Key;
        try
        {
            if (!await TryMoveAsync(key, AttemptExecutionState.Running, entry => entry with { State = AttemptExecutionState.Running }))
                return;
            AttemptExecutionOutput? output = null;
            string? failure = null;
            try { output = await RunAsync(request, work, stop.Token); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                failure = $"executor-failed: {ex.GetType().Name}: {ex.Message}";
            }
            if (stop.IsCancellationRequested)
            {
                // A cancelled or superseded run never reports a result.
                _log($"attempt-execution discarded executor={Kind} attempt={key.AttemptId} fence={key.Fence}");
                return;
            }
            if (output is null)
            {
                await TryMoveAsync(key, AttemptExecutionState.Lost, entry => entry with
                {
                    State = AttemptExecutionState.Lost,
                    Reason = Truncate(failure ?? "executor-failed"),
                });
                return;
            }
            var digest = "sha256:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(output.Payload))).ToLowerInvariant();
            await TryMoveAsync(key, AttemptExecutionState.Exited, entry =>
            {
                // The payload is durable before the entry names its digest.
                WriteAtomically(PayloadPath(entry), output.Payload);
                return entry with
                {
                    State = AttemptExecutionState.Exited,
                    Outcome = output.Outcome,
                    ExitCode = output.ExitCode,
                    ResultDigest = digest,
                };
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            // The entry stays submitted or running, so the next lookup reports the run lost.
            _log($"attempt-execution ledger write failed executor={Kind} attempt={key.AttemptId} fence={key.Fence}: {ex.Message}");
        }
        finally
        {
            // Remove only this run; a higher fence may already own the attempt.
            if (_active.TryGetValue(key.AttemptId, out var run) && ReferenceEquals(run.Stop, stop))
                _active.TryRemove(new KeyValuePair<string, ActiveRun>(key.AttemptId, run));
        }
    }

    /// <summary>Applies a transition for this instance's current fence only; a late writer changes nothing.</summary>
    private async Task<bool> TryMoveAsync(AttemptExecutionKey key, AttemptExecutionState to, Func<Entry, Entry> change)
    {
        await _gate.WaitAsync(CancellationToken.None);
        try
        {
            var entry = Read(key.AttemptId);
            if (entry is null || entry.Fence != key.Fence || entry.Instance != _instance
                || !AttemptExecutionContract.CanMove(entry.State, to))
                return false;
            Write(change(entry) with { UpdatedAtUtc = Now });
            return true;
        }
        finally { _gate.Release(); }
    }

    /// <summary>A run that no live executor of this instance owns cannot finish any more.</summary>
    private Entry Observe(Entry entry)
    {
        if (!AttemptExecutionContract.IsActive(entry.State)) return entry;
        if (entry.Instance == _instance && _active.TryGetValue(entry.AttemptId, out var run) && run.Fence == entry.Fence)
            return entry;
        return Write(entry with
        {
            State = AttemptExecutionState.Lost,
            Reason = "executor-lost: no live executor owns this attempt after a restart.",
            UpdatedAtUtc = Now,
        });
    }

    private Entry Require(AttemptExecutionKey key)
    {
        var entry = Read(key.AttemptId)
            ?? throw new AttemptExecutionException(AttemptExecutionErrorClass.UnknownAttempt,
                $"This {Kind} executor has no record of attempt {key.AttemptId}.");
        if (key.Fence < entry.Fence || key.Fence == entry.Fence && key.LeaseId != entry.LeaseId) throw Stale(key, entry);
        if (key.Fence > entry.Fence)
            throw new AttemptExecutionException(AttemptExecutionErrorClass.UnknownAttempt,
                $"This {Kind} executor has no record of attempt {key.AttemptId} fence {key.Fence}.");
        return entry;
    }

    private static AttemptExecutionException Stale(AttemptExecutionKey key, Entry entry)
        => new(AttemptExecutionErrorClass.StaleFence,
            $"Attempt {key.AttemptId} fence {key.Fence} lease {key.LeaseId} is superseded by fence {entry.Fence}.");

    private string ReadPayload(Entry entry)
    {
        string payload;
        try { payload = File.ReadAllText(PayloadPath(entry)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new AttemptExecutionException(AttemptExecutionErrorClass.ResultMissing,
                $"The result of attempt {entry.AttemptId} fence {entry.Fence} is not readable: {ex.Message}");
        }
        var digest = "sha256:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload))).ToLowerInvariant();
        if (!string.Equals(digest, entry.ResultDigest, StringComparison.Ordinal))
            throw new AttemptExecutionException(AttemptExecutionErrorClass.ResultConflict,
                $"The stored result of attempt {entry.AttemptId} fence {entry.Fence} does not match its digest.");
        return payload;
    }

    private AttemptExecutionStatus Status(Entry entry)
        => new(new AttemptExecutionKey(entry.AttemptId, entry.LeaseId, entry.Fence), entry.Executor, entry.State,
            entry.Choice, entry.Reason, entry.UpdatedAtUtc);

    private DateTime Now => _clock.GetUtcNow().UtcDateTime;

    private string EntryPath(string attemptId) => Path.Combine(_directory, WorkerCgroup.Sanitize(attemptId) + ".json");

    private string PayloadPath(Entry entry)
        => Path.Combine(_directory, $"{WorkerCgroup.Sanitize(entry.AttemptId)}-f{entry.Fence}.result");

    private Entry? Read(string attemptId)
    {
        var path = EntryPath(attemptId);
        if (!File.Exists(path)) return null;
        return JsonSerializer.Deserialize<Entry>(File.ReadAllText(path), Json)
            ?? throw new InvalidDataException($"Execution ledger entry {path} is empty.");
    }

    private Entry Write(Entry entry)
    {
        WriteAtomically(EntryPath(entry.AttemptId), JsonSerializer.Serialize(entry, Json));
        return entry;
    }

    private void WriteAtomically(string path, string content)
    {
        Directory.CreateDirectory(_directory);
        var temporary = $"{path}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write))
        {
            stream.Write(Encoding.UTF8.GetBytes(content));
            stream.Flush(flushToDisk: true);
        }
        File.Move(temporary, path, overwrite: true);
    }

    private static string Truncate(string value) => value.Length <= 400 ? value : value[..400];
}

/// <summary>Work for the bounded process executor (<see cref="WorkProcessExecutor"/>).</summary>
public sealed record ProcessAttemptWork(
    string WorkingDirectory, string FileName, IReadOnlyList<string> Arguments, WorkContainerLimits Limits,
    IReadOnlyDictionary<string, string?>? Environment = null);

/// <summary>The process route: a bounded process tree (Linux cgroup or process group, Windows Job Object).</summary>
public sealed class ProcessAttemptExecutor(string stateDirectory, TimeProvider? clock = null, Action<string>? log = null)
    : DurableAttemptExecutor<ProcessAttemptWork>(stateDirectory, clock, log)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public override string Kind => AttemptExecutorKinds.Process;

    protected override async Task<AttemptExecutionOutput> RunAsync(
        AttemptExecutionRequest request, ProcessAttemptWork work, CancellationToken ct)
    {
        var result = await WorkProcessExecutor.RunAsync(work.WorkingDirectory, work.FileName, work.Arguments,
            work.Limits, work.Environment, ct);
        return new AttemptExecutionOutput(result.ExitCode == 0 ? "succeeded" : "failed", result.ExitCode,
            JsonSerializer.Serialize(result, Json));
    }
}

/// <summary>Work for the Docker or Podman work-container executor (<see cref="WorkContainerExecutor"/>).</summary>
public sealed record ContainerAttemptWork(WorkContainerAttempt Attempt, string Image, WorkContainerGrant Grant);

/// <summary>The Docker route: one fresh work container per attempt, its receipt is the result payload.</summary>
public sealed class ContainerAttemptExecutor(
    WorkContainerExecutor executor, string stateDirectory, TimeProvider? clock = null, Action<string>? log = null)
    : DurableAttemptExecutor<ContainerAttemptWork>(stateDirectory, clock, log)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public override string Kind => AttemptExecutorKinds.Container;

    protected override async Task<AttemptExecutionOutput> RunAsync(
        AttemptExecutionRequest request, ContainerAttemptWork work, CancellationToken ct)
    {
        if (work.Attempt.AttemptId != request.Key.AttemptId || work.Attempt.LeaseId != request.Key.LeaseId
            || work.Attempt.Fence != request.Key.Fence)
            throw new ArgumentException("The container attempt does not match the submitted attempt key.");
        var receipt = await executor.RunAsync(work.Attempt, work.Image, work.Grant, ct);
        return new AttemptExecutionOutput(receipt.Outcome, receipt.ExitCode, JsonSerializer.Serialize(receipt, Json));
    }
}
