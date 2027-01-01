using AgentStudio.TaskServer.Contracts;

namespace AgentRunner;

/// <summary>
/// AGT-4990: admits the tool commands of one review attempt with the memory
/// their execution stage declares. The capacity is the attempt's worker
/// envelope (<see cref="WorkerResourceEnvelope.MemoryMaxBytes"/>), the memory
/// every command of the attempt already shares. A command with a declaration
/// waits until its reservation fits beside the reservations of the attempt's
/// other running commands; a declaration above the envelope is charged as the
/// whole envelope, so it runs once no other declared command holds memory.
/// A command without a declaration, or a host whose memory is unknown, keeps
/// the host envelope alone, as before.
/// </summary>
/// <remarks>
/// The review host keeps no peak records, so the reservation is the stage's
/// startup <c>memory</c>, the value the Integration check reserves before a
/// peak is recorded. Reservations are released before the command's step
/// takes its turn back, so a waiting command never waits on a step that
/// waits for it.
/// </remarks>
internal sealed class ReviewCommandMemoryBudget(long? capacityBytes)
{
    private readonly object _gate = new();
    private long _reservedBytes;
    private TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public long? CapacityBytes { get; } = capacityBytes is > 0 ? capacityBytes : null;

    public long ReservedBytes
    {
        get { lock (_gate) return _reservedBytes; }
    }

    public static ReviewCommandMemoryBudget ForWorker(RunnerOptions options)
        => new(WorkerResourceEnvelope.FromOptions(options).MemoryMaxBytes);

    public async Task<Reservation> AcquireAsync(ReviewStageMemoryDto? declared, CancellationToken ct)
    {
        if (declared is not { MemoryBytes: > 0 } || CapacityBytes is not { } capacity)
            return new Reservation(this, declared?.MemoryBytes, 0, TimeSpan.Zero);
        var charge = Math.Min(declared.MemoryBytes, capacity);
        var started = DateTime.UtcNow;
        while (true)
        {
            Task released;
            lock (_gate)
            {
                if (capacity - _reservedBytes >= charge)
                {
                    _reservedBytes += charge;
                    return new Reservation(this, declared.MemoryBytes, charge, DateTime.UtcNow - started);
                }
                released = _released.Task;
            }
            await released.WaitAsync(ct);
        }
    }

    private void Release(long charge)
    {
        TaskCompletionSource released;
        lock (_gate)
        {
            _reservedBytes -= charge;
            released = _released;
            _released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        released.TrySetResult();
    }

    /// <summary>Memory one command holds until it is disposed; <see cref="ChargedBytes"/> is 0 without admission.</summary>
    internal sealed class Reservation(ReviewCommandMemoryBudget budget, long? declaredBytes, long chargedBytes, TimeSpan waited)
        : IDisposable
    {
        private int _released;

        public long? DeclaredBytes { get; } = declaredBytes;
        public long ChargedBytes { get; } = chargedBytes;
        public TimeSpan Waited { get; } = waited;

        public string Describe()
            => DeclaredBytes is not { } declared
                ? "declared=none admission=host-envelope"
                : ChargedBytes == 0
                    ? $"declared={WorkerResourceEnvelope.FormatBytes(declared)} admission=host-envelope capacity=unknown"
                    : $"declared={WorkerResourceEnvelope.FormatBytes(declared)} reserved={WorkerResourceEnvelope.FormatBytes(ChargedBytes)} " +
                      $"capacity={WorkerResourceEnvelope.FormatBytes(budget.CapacityBytes!.Value)} waitedMs={(long)Waited.TotalMilliseconds}";

        public void Dispose()
        {
            if (ChargedBytes == 0 || Interlocked.Exchange(ref _released, 1) == 1) return;
            budget.Release(ChargedBytes);
        }
    }
}
