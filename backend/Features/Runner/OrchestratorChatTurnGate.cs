namespace AgentStudio.Runner;

/// <summary>
/// Admission gate for local orchestrator chat turns (CH-4, decision CH-D5
/// option A): turns of one chat context run one after another, turns of
/// different contexts run at the same time up to a global limit
/// (<c>Orchestrator:ChatMaxConcurrentTurns</c>, default 2). Waiting turns are
/// admitted in arrival order; a turn whose context is busy does not hold back
/// a later turn of a free context. Remote runner turns do not pass this gate.
/// </summary>
public sealed class OrchestratorChatTurnGate
{
    public const string MaxConcurrentTurnsKey = "Orchestrator:ChatMaxConcurrentTurns";
    public const int DefaultMaxConcurrentTurns = 2;

    /// <summary>Runner id the waiting component shows for a turn on this host.</summary>
    public const string LocalRunnerId = "local";

    private readonly object _gate = new();
    private readonly List<Waiter> _waiting = [];
    private readonly Dictionary<string, Lease> _running = new(StringComparer.Ordinal);

    public OrchestratorChatTurnGate(IConfiguration config)
        : this(ReadLimit(config))
    {
    }

    public OrchestratorChatTurnGate(int maxConcurrentTurns)
    {
        MaxConcurrentTurns = Math.Max(1, maxConcurrentTurns);
    }

    public int MaxConcurrentTurns { get; }

    public static int ReadLimit(IConfiguration config)
    {
        var value = config.GetValue<int?>(MaxConcurrentTurnsKey);
        return value is > 0 ? value.Value : DefaultMaxConcurrentTurns;
    }

    /// <summary>Canonical gate key of a send: the context key, or the project context when none is given.</summary>
    public static string ContextKeyFor(string projectName, string? contextKey)
        => string.IsNullOrWhiteSpace(contextKey) ? "project:" + projectName : contextKey;

    /// <summary>
    /// Wait until the context is free and a global slot is available. The
    /// returned lease frees both when disposed. A cancelled wait leaves the
    /// queue without taking a slot.
    /// </summary>
    public async Task<IDisposable> EnterAsync(
        string contextKey,
        DateTime queuedAt,
        CancellationToken ct)
    {
        var waiter = new Waiter(contextKey, queuedAt);
        lock (_gate)
        {
            _waiting.Add(waiter);
            PumpLocked();
        }

        if (waiter.Admission.Task.IsCompleted)
            return await waiter.Admission.Task.ConfigureAwait(false);

        using (ct.Register(() =>
               {
                   lock (_gate)
                   {
                       if (_waiting.Remove(waiter))
                           waiter.Admission.TrySetCanceled(ct);
                   }
               }))
        {
            return await waiter.Admission.Task.ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The local turn of a context: its newest queued turn with the 1-based
    /// position among all locally waiting turns, else its running turn. Null
    /// when the context has no local turn.
    /// </summary>
    public RemoteChatWorkStatus? GetStatus(string projectName, string? contextKey)
    {
        var key = ContextKeyFor(projectName, contextKey);
        lock (_gate)
        {
            // The newest send of the context is the one the side sheet waits
            // for, so a queued turn wins over a running one of the same context.
            var index = _waiting.FindLastIndex(waiter => string.Equals(waiter.ContextKey, key, StringComparison.Ordinal));
            if (index < 0)
            {
                return _running.TryGetValue(key, out var running)
                    ? new RemoteChatWorkStatus("running", LocalRunnerId, Environment.MachineName,
                        running.QueuedAt, running.StartedAt, null)
                    : null;
            }
            var waiter = _waiting[index];
            var reason = _running.ContainsKey(key)
                ? $"Waiting for the running turn of this chat; position {index + 1} in the queue."
                : _running.Count >= MaxConcurrentTurns
                    ? $"All {MaxConcurrentTurns} chat slots on this host are busy; position {index + 1} in the queue."
                    : $"Waiting behind an earlier turn; position {index + 1} in the queue.";
            return new RemoteChatWorkStatus("queued", LocalRunnerId, Environment.MachineName,
                waiter.QueuedAt, null, reason, index + 1);
        }
    }

    /// <summary>Number of turns that hold a slot (diagnostics and tests).</summary>
    public int RunningCount
    {
        get { lock (_gate) return _running.Count; }
    }

    /// <summary>Number of turns that wait for a slot (diagnostics and tests).</summary>
    public int WaitingCount
    {
        get { lock (_gate) return _waiting.Count; }
    }

    private void PumpLocked()
    {
        for (var i = 0; i < _waiting.Count && _running.Count < MaxConcurrentTurns;)
        {
            var waiter = _waiting[i];
            if (_running.ContainsKey(waiter.ContextKey))
            {
                i++;
                continue;
            }

            _waiting.RemoveAt(i);
            var lease = new Lease(this, waiter.ContextKey, waiter.QueuedAt, DateTime.UtcNow);
            _running[waiter.ContextKey] = lease;
            waiter.Admission.TrySetResult(lease);
        }
    }

    private void Release(Lease lease)
    {
        lock (_gate)
        {
            if (_running.TryGetValue(lease.ContextKey, out var current) && ReferenceEquals(current, lease))
                _running.Remove(lease.ContextKey);
            PumpLocked();
        }
    }

    private sealed class Waiter(string contextKey, DateTime queuedAt)
    {
        public string ContextKey { get; } = contextKey;
        public DateTime QueuedAt { get; } = queuedAt;
        public TaskCompletionSource<IDisposable> Admission { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class Lease(OrchestratorChatTurnGate owner, string contextKey, DateTime queuedAt, DateTime startedAt)
        : IDisposable
    {
        private int _released;
        public string ContextKey { get; } = contextKey;
        public DateTime QueuedAt { get; } = queuedAt;
        public DateTime StartedAt { get; } = startedAt;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
                owner.Release(this);
        }
    }
}
