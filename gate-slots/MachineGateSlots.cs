using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace AgentStudio.Pipeline;

/// <summary>Cross-process gate admission. Each slot has its own file lock.</summary>
internal sealed class MachineGateSlots
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> ProcessSlots = new();
    private readonly string _lockPrefix;
    private readonly TimeProvider _clock;

    internal MachineGateSlots(string lockPrefix, TimeProvider? clock = null)
    {
        _lockPrefix = lockPrefix;
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>
    /// Waits for a slot that <see cref="GateSlotFairnessPolicy"/> opens to a
    /// gate of <paramref name="durationClass"/>. The eligible slots are read
    /// again on every pass, so a long gate's wait ages it into the short slot.
    /// While a <paramref name="first"/> gate waits (AGT-5566), the other
    /// waiting gates of this host take no slot; running gates are not touched.
    /// </summary>
    internal async Task<Lease?> AcquireAsync(int count, TimeSpan timeout,
        Action<int, int>? waiting, CancellationToken ct,
        GateDurationClass durationClass = GateDurationClass.Unknown,
        bool reserveFirstSlot = false, bool integrationPriority = false, bool first = false)
    {
        if (count is < 1 or > 64) throw new ArgumentOutOfRangeException(nameof(count));
        if (integrationPriority)
        {
            var merge = await new MachineGateSlots(_lockPrefix + ".integration", _clock)
                .AcquireAsync(1, timeout, (busy, _) => waiting?.Invoke(busy, count + 1), ct)
                .ConfigureAwait(false);
            // Report a distinct lane instead of appearing to hold regular slot zero.
            if (merge is not null) { merge.Slot = count; merge.Count = count + 1; }
            return merge;
        }
        if (reserveFirstSlot && count == 1) return null;
        var started = _clock.GetTimestamp();
        var collision = false;
        var lastReportedBusy = -1;
        using var deadline = new CancellationTokenSource(timeout, _clock);
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        FileStream? turn = null;
        try
        {
            while (true)
            {
                bounded.Token.ThrowIfCancellationRequested();
                if (first) turn ??= TryAnnounceFirst();
                var busy = 0;
                IReadOnlyList<int> eligible = !first && FirstGateWaits() ? [] : GateSlotFairnessPolicy.Eligible(count,
                    durationClass, _clock.GetElapsedTime(started)).Slots;
                if (eligible.Count == 0) busy = count;
                foreach (var slot in reserveFirstSlot ? eligible.Where(slot => slot != 0) : eligible)
                {
                    var lease = await TryTakeAsync(slot, count, started, collision, bounded.Token).ConfigureAwait(false);
                    if (lease is not null) return lease;
                    busy++;
                }
                collision = true;
                if (busy != lastReportedBusy)
                {
                    waiting?.Invoke(busy, count);
                    lastReportedBusy = busy;
                }
                await Task.Delay(TimeSpan.FromMilliseconds(100), _clock, bounded.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
        finally { turn?.Dispose(); }
    }

    /// <summary>
    /// One pass over the slots without waiting (AGT-3232): up to
    /// <paramref name="wanted"/> slots that are free right now. A gate that
    /// already holds a slot borrows these as extra test-shard lanes; each slot
    /// stands for the processors one gate suite is budgeted. A long gate
    /// never borrows the short slot.
    /// </summary>
    internal async Task<IReadOnlyList<Lease>> TryAcquireFreeAsync(int count, int wanted, CancellationToken ct,
        GateDurationClass durationClass = GateDurationClass.Unknown, bool reserveFirstSlot = false)
    {
        if (count is < 1 or > 64) throw new ArgumentOutOfRangeException(nameof(count));
        var started = _clock.GetTimestamp();
        var leases = new List<Lease>();
        if (FirstGateWaits()) return leases;
        try
        {
            foreach (var slot in GateSlotFairnessPolicy.Eligible(count, durationClass, TimeSpan.Zero).Slots)
            {
                if (leases.Count >= wanted) break;
                if (reserveFirstSlot && slot == 0) continue;
                var lease = await TryTakeAsync(slot, count, started, collision: false, ct).ConfigureAwait(false);
                if (lease is not null) leases.Add(lease);
            }
            return leases;
        }
        catch
        {
            foreach (var lease in leases) lease.Dispose();
            throw;
        }
    }

    /// <summary>
    /// AGT-5342: how many of the <paramref name="count"/> slots and the
    /// integration lane are held right now, leases of this process included.
    /// Each probe takes a free lock without waiting and releases it at once.
    /// </summary>
    internal async Task<int> CountHeldAsync(int count, CancellationToken ct)
    {
        if (count is < 1 or > 64) throw new ArgumentOutOfRangeException(nameof(count));
        var started = _clock.GetTimestamp();
        var held = 0;
        for (var slot = 0; slot < count; slot++)
        {
            using var probe = await TryTakeAsync(slot, count, started, collision: false, ct).ConfigureAwait(false);
            if (probe is null) held++;
        }
        using var lane = await new MachineGateSlots(_lockPrefix + ".integration", _clock)
            .TryTakeAsync(0, 1, started, collision: false, ct).ConfigureAwait(false);
        return lane is null ? held + 1 : held;
    }

    private async Task<Lease?> TryTakeAsync(int slot, int count, long started, bool collision, CancellationToken ct)
    {
        var path = SlotPath(slot);
        var semaphore = ProcessSlots.GetOrAdd(path, _ => new SemaphoreSlim(1, 1));
        if (!await semaphore.WaitAsync(0, ct).ConfigureAwait(false)) return null;
        var passedToLease = false;
        try
        {
            var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite,
                OperatingSystem.IsWindows() ? FileShare.None : FileShare.ReadWrite);
            try
            {
                if (!OperatingSystem.IsWindows() && !TryLock(stream))
                {
                    stream.Dispose();
                    return null;
                }
                passedToLease = true;
                return new Lease(slot, count, stream, semaphore,
                    (long)_clock.GetElapsedTime(started).TotalMilliseconds, collision);
            }
            catch { stream.Dispose(); throw; }
        }
        catch (IOException) { return null; }
        finally
        {
            // Ownership passes to the lease only when a stream was returned.
            if (!passedToLease) semaphore.Release();
        }
    }

    internal string SlotPath(int slot) => _lockPrefix + "." + slot + ".lock";

    private string FirstPath => _lockPrefix + ".first.lock";

    /// <summary>Holds the marker that a gate which goes first is waiting; the system frees it when the process ends.</summary>
    private FileStream? TryAnnounceFirst() => OpenLocked(FirstPath, FileMode.OpenOrCreate, LockExclusive);

    /// <summary>Shared probes do not see each other, only the exclusive marker of a waiting first gate.</summary>
    private bool FirstGateWaits()
    {
        if (OperatingSystem.IsWindows() || !File.Exists(FirstPath)) return false;
        using var probe = OpenLocked(FirstPath, FileMode.Open, LockShared);
        return probe is null;
    }

    private static FileStream? OpenLocked(string path, FileMode mode, int operation)
    {
        if (OperatingSystem.IsWindows()) return null;
        FileStream stream;
        // .NET takes a shared lock of its own while it opens a file, so an exclusive holder already shows here.
        try { stream = new FileStream(path, mode, FileAccess.ReadWrite, FileShare.ReadWrite); }
        catch (IOException) { return null; }
        try
        {
            if (TryLock(stream, operation)) return stream;
        }
        catch { stream.Dispose(); throw; }
        stream.Dispose();
        return null;
    }

    private const int LockShared = 1;
    private const int LockExclusive = 2;
    private const int LockNonBlocking = 4;
    [DllImport("libc", EntryPoint = "flock", SetLastError = true)]
    private static extern int Flock(int fd, int operation);

    private static bool TryLock(FileStream stream, int operation = LockExclusive)
    {
        if (Flock(stream.SafeFileHandle.DangerousGetHandle().ToInt32(), operation | LockNonBlocking) == 0)
            return true;
        var error = Marshal.GetLastPInvokeError();
        if (error is 4 or 11 or 35) return false;
        throw new IOException($"Could not acquire a gate slot (flock errno {error}).");
    }

    internal sealed class Lease(int slot, int count, FileStream stream, SemaphoreSlim semaphore,
        long queueWaitMs, bool collision) : IDisposable
    {
        private int _disposed;
        public int Slot { get; internal set; } = slot;
        public int Count { get; internal set; } = count;
        public long QueueWaitMs { get; } = queueWaitMs;
        public bool CollisionDetected { get; } = collision;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            try { stream.Dispose(); }
            finally { semaphore.Release(); }
        }
    }
}
