using System.Runtime.ExceptionServices;

namespace AgentRunner;

/// <summary>
/// The isolated resources one running tool step of a review attempt holds
/// (AGT-4654): its own <c>TMPDIR</c>, its own part of the attempt's port
/// range, and its share of the attempt's test-envelope cores. Two steps that
/// run at the same time never hold the same lane.
/// </summary>
internal sealed record ReviewToolStepLane(int Index, string TempPath, int PortBase, int PortCount, int Cores)
{
    public int PortEnd => PortBase + PortCount - 1;

    public bool SharesResourcesWith(ReviewToolStepLane other)
        => Index == other.Index
           || string.Equals(TempPath, other.TempPath, StringComparison.Ordinal)
           || (PortBase <= other.PortEnd && other.PortBase <= PortEnd);
}

/// <summary>
/// Hands out <see cref="ReviewToolStepLane"/>s inside one attempt's resource
/// envelope: at most <see cref="LaneCount"/> steps at once, disjoint port
/// ranges inside the attempt's leased range, and cores that never add up to
/// more than the envelope.
/// </summary>
internal sealed class ReviewToolStepLanes
{
    /// <summary>
    /// Ports leased to one review attempt. The Task Server and the monolith
    /// allocate attempt port bases eight apart (TaskServerReviewStore,
    /// AttemptAuthorityService), so a lane never leaves this range.
    /// </summary>
    public const int AttemptPortCount = 8;

    /// <summary>Two ports per lane is the smallest range a step gets.</summary>
    public const int MaximumLanes = AttemptPortCount / 2;

    private readonly Func<int, string> _tempPath;
    private readonly int _portBase;
    private readonly bool[] _busy;
    private int _freeCores;

    public ReviewToolStepLanes(int parallelism, int envelopeCores, int portBase, Func<int, string> tempPath)
    {
        Cores = Math.Max(1, envelopeCores);
        LaneCount = Math.Clamp(parallelism, 1, Math.Min(MaximumLanes, Cores));
        PortCount = AttemptPortCount / LaneCount;
        _portBase = portBase;
        _tempPath = tempPath;
        _busy = new bool[LaneCount];
        _freeCores = Cores;
    }

    public int LaneCount { get; }
    public int Cores { get; }
    public int PortCount { get; }
    public int FreeCores => _freeCores;
    public int FreeLanes => _busy.Count(busy => !busy);

    /// <summary>
    /// Takes a lane for the first of <paramref name="startable"/> steps that
    /// may start now. The first step gets at least two cores when starting
    /// with the full envelope. It leaves one core for each of the others
    /// where possible, so the earliest step (usually the .NET build) gets the most.
    /// Null when no lane or core is free.
    /// </summary>
    public ReviewToolStepLane? TryAcquire(int startable)
    {
        var index = Array.IndexOf(_busy, false);
        if (index < 0 || _freeCores < 1) return null;
        var others = Math.Max(0, Math.Min(startable, FreeLanes) - 1);
        var minimum = _freeCores == Cores ? Math.Min(2, _freeCores) : 1;
        var cores = Math.Max(minimum, _freeCores - others);
        _busy[index] = true;
        _freeCores -= cores;
        return new ReviewToolStepLane(index, _tempPath(index), _portBase + index * PortCount, PortCount, cores);
    }

    public void Release(ReviewToolStepLane lane)
    {
        if (!_busy[lane.Index]) throw new InvalidOperationException($"Lane {lane.Index} is not held.");
        _busy[lane.Index] = false;
        _freeCores += lane.Cores;
    }
}

/// <summary>
/// Runs the tool steps of one review attempt in dependency order with at most
/// <see cref="ReviewToolStepLanes.LaneCount"/> at once (AGT-4654). Ready steps
/// start in plan order, so one lane is exactly the serial loop it replaces.
/// The first failure stops the attempt like the serial loop did: no further
/// step starts, running steps are cancelled, and that failure is the one
/// exception the caller sees.
/// </summary>
internal static class ReviewToolStepScheduler
{
    /// <param name="predecessors">For each unit, the indexes of earlier units it waits for.</param>
    public static async Task RunAsync<T>(
        IReadOnlyList<T> units,
        IReadOnlyList<IReadOnlyCollection<int>> predecessors,
        ReviewToolStepLanes lanes,
        Func<T, ReviewToolStepLane, CancellationToken, Task> run,
        CancellationToken ct)
    {
        if (predecessors.Count != units.Count)
            throw new ArgumentException("Every unit needs its predecessor list.", nameof(predecessors));
        for (var index = 0; index < units.Count; index++)
            if (predecessors[index].Any(predecessor => predecessor < 0 || predecessor >= index))
                throw new ArgumentException($"Unit {index} may only wait for earlier units.", nameof(predecessors));

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var started = new bool[units.Count];
        var finished = new bool[units.Count];
        var running = new Dictionary<Task, (int Index, ReviewToolStepLane Lane)>();
        ExceptionDispatchInfo? failure = null;
        try
        {
            while (true)
            {
                if (failure is null && !ct.IsCancellationRequested)
                {
                    while (true)
                    {
                        var ready = Enumerable.Range(0, units.Count)
                            .Where(index => !started[index] && predecessors[index].All(item => finished[item]))
                            .ToArray();
                        if (ready.Length == 0) break;
                        var lane = lanes.TryAcquire(ready.Length);
                        if (lane is null) break;
                        var index = ready[0];
                        started[index] = true;
                        running[StartAsync(units[index], lane, run, stop.Token)] = (index, lane);
                    }
                }
                if (running.Count == 0) break;
                var completed = await Task.WhenAny(running.Keys);
                var (completedIndex, completedLane) = running[completed];
                running.Remove(completed);
                lanes.Release(completedLane);
                finished[completedIndex] = true;
                if (completed.IsFaulted || completed.IsCanceled)
                {
                    var exception = completed.Exception?.InnerException
                                    ?? new OperationCanceledException(stop.Token);
                    // A cancellation caused by the stop is not a second failure.
                    if (failure is null && !(exception is OperationCanceledException && stop.IsCancellationRequested))
                    {
                        failure = ExceptionDispatchInfo.Capture(exception);
                        stop.Cancel();
                    }
                }
            }
        }
        finally
        {
            if (running.Count > 0)
            {
                stop.Cancel();
                try { await Task.WhenAll(running.Keys); }
                catch (Exception) when (running.Keys.All(task => task.IsCompleted)) { /* reported below */ }
            }
        }
        ct.ThrowIfCancellationRequested();
        failure?.Throw();
    }

    private static Task StartAsync<T>(T unit, ReviewToolStepLane lane,
        Func<T, ReviewToolStepLane, CancellationToken, Task> run, CancellationToken ct)
        => Task.Run(() => run(unit, lane, ct), CancellationToken.None);
}

/// <summary>
/// The turn one tool step holds on the attempt's shared state (AGT-4654).
/// Everything a step does except its own command process runs while it holds
/// the turn: subject checks, dependency preparation, baseline comparisons,
/// repeats, evidence and the ledgers keep the order and the single writer
/// the serial loop gave them. Only the command process itself, inside
/// <see cref="OutsideAsync{T}"/>, overlaps with other steps.
/// </summary>
internal sealed class ReviewToolStepTurn(SemaphoreSlim gate)
{
    public bool Held { get; private set; }

    public async Task EnterAsync(CancellationToken ct)
    {
        if (Held) return;
        await gate.WaitAsync(ct);
        Held = true;
    }

    public void Exit()
    {
        if (!Held) return;
        Held = false;
        gate.Release();
    }

    public async Task<T> OutsideAsync<T>(Func<Task<T>> run)
    {
        if (!Held) return await run();
        Exit();
        try
        {
            return await run();
        }
        finally
        {
            // Taken back even when cancelled, so the step's own cleanup and
            // ledger merge still run as the single writer.
            await gate.WaitAsync(CancellationToken.None);
            Held = true;
        }
    }
}

/// <summary>
/// What one running tool step holds: its lane, its turn, the envelope of its
/// last command, and a task that completes once every earlier unit in plan
/// order has finished. The scheduler always gives the next free lane to the
/// earliest ready unit, so the earliest unfinished unit never waits on this
/// and a step that does wait cannot block the attempt.
/// </summary>
internal sealed class ReviewToolStepScope(ReviewToolStepLane lane, ReviewToolStepTurn turn, Task earlierUnitsFinished)
{
    public ReviewToolStepLane Lane { get; } = lane;
    public ReviewToolStepTurn Turn { get; } = turn;
    public Task EarlierUnitsFinished { get; } = earlierUnitsFinished;
    public AgentStudio.TaskServer.Contracts.PostMergeEnvelopeFingerprint? LastEnvelope { get; set; }
}
