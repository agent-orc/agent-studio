namespace AgentStudio.Diagnostics;

/// <summary>
/// Process-global safety net that marks every
/// <see cref="TaskScheduler.UnobservedTaskException"/> as observed even when
/// no backend host is running.
///
/// <para>
/// A fire-and-forget task whose exception is never awaited raises this event
/// when the GC finalizes the faulted task's exception holder.
/// <see cref="ProcessCrashHandlers"/> records such exceptions while a host
/// is running. An exception escaping an event subscriber is fatal on the
/// finalizer thread, so this permanent subscriber only marks the event observed.
/// </para>
///
/// <para>
/// This is deliberately separate from that per-run recording handler. Under a
/// test host, <c>WebApplicationFactory&lt;Program&gt;</c> detaches the per-run
/// handlers when each host stops (so per-boot recorders bound to since-deleted
/// temp directories don't accumulate). Observing independently of the recorder
/// covers the interval between hosts and during failed starts.
/// </para>
/// </summary>
public static class ProcessGlobalTaskSafety
{
    private static int _installed;

    /// <summary>
    /// Idempotently install the never-detached safety handler. Safe to call on
    /// every host boot; only the first call subscribes.
    /// </summary>
    public static void EnsureUnobservedTaskExceptionsAreObserved()
    {
        if (Interlocked.Exchange(ref _installed, 1) == 1) return;
        TaskScheduler.UnobservedTaskException += static (_, e) =>
        {
            // Observing is the whole job. It only flips a flag on the args and
            // does not throw; the guard is pure belt-and-suspenders because this
            // runs on the finalizer thread where an escaping exception is fatal.
            try { e.SetObserved(); }
            catch { return; }
        };
    }
}
