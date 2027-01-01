namespace AgentRunner;

/// <summary>
/// Exit codes a role adapter reports to the host agent supervisor (AGT-5333).
/// Exit 4 means the Task Server could not be reached or answered an error; the
/// supervisor restarts that adapter. Only a confirmed release or protocol
/// mismatch exits with <see cref="CompatibilityHeld"/>, which the supervisor
/// holds until a host-agent restart.
/// </summary>
public static class HostAdapterExitCodes
{
    public const int TaskServerUnavailable = 4;
    public const int CompatibilityHeld = 5;

    /// <summary>
    /// HTTP 426 is the Task Server's answer for an unsupported runner release
    /// or protocol, both from protocol negotiation and from the protocol
    /// middleware on later requests.
    /// </summary>
    public static bool IsCompatibilityRefusal(TaskServerException exception)
        => exception.StatusCode == 426;

    /// <summary>True when the supervisor must not restart the role adapter.</summary>
    public static bool HoldsUntilHostRestart(int exitCode) => exitCode == CompatibilityHeld;
}

/// <summary>
/// Startup steps of a role adapter that wait instead of exiting, so a short
/// Task Server outage or a surviving earlier adapter does not end in a restart
/// loop or a held role (AGT-5333 D9, D10).
/// </summary>
public static class HostAdapterStartup
{
    /// <summary>
    /// Negotiate the protocol, retrying while the Task Server is unreachable or
    /// answers 5xx. A 4xx answer, including the 426 compatibility refusal,
    /// propagates at once.
    /// </summary>
    public static async Task EnsureCompatibleWithRetryAsync(
        Func<CancellationToken, Task> negotiate,
        int pollSeconds,
        Action<string> log,
        CancellationToken ct,
        Func<int, TimeSpan>? retryDelay = null)
    {
        retryDelay ??= attempt => TaskServerConnectivityMonitor.RetryDelay(pollSeconds, attempt);
        for (var attempt = 1; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await negotiate(ct);
                if (attempt > 1)
                    log($"task server protocol negotiation succeeded after {attempt} attempts");
                return;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && RemoteRunnerDaemon.IsTransientServerFault(ex))
            {
                var delay = retryDelay(attempt);
                log($"task server protocol negotiation unavailable attempt={attempt} " +
                    $"retryInSeconds={delay.TotalSeconds:F0}: {ex.Message}");
                await Task.Delay(delay, ct);
            }
        }
    }

    /// <summary>
    /// Take the role-local adapter lock, waiting while another process holds
    /// it. An adapter that outlived a killed host agent keeps the lock until it
    /// exits; the replacement waits for it instead of exiting and being
    /// restarted every five seconds. The replacement still never registers or
    /// reattaches while the earlier adapter is alive.
    /// </summary>
    public static async Task<FileStream> AcquireAdapterLockAsync(
        string path,
        Action<string> log,
        CancellationToken ct,
        TimeSpan? retry = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var waitingSince = (DateTime?)null;
        var lastLog = DateTime.MinValue;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                if (waitingSince is { } since)
                    log($"host adapter lock acquired after waiting {(DateTime.UtcNow - since).TotalSeconds:F0}s path={path}");
                return stream;
            }
            catch (IOException ex) when (ex is not (FileNotFoundException or DirectoryNotFoundException or PathTooLongException))
            {
                var now = DateTime.UtcNow;
                waitingSince ??= now;
                if (now - lastLog >= TimeSpan.FromMinutes(1))
                {
                    lastLog = now;
                    log($"host adapter lock held by an earlier adapter; waiting for it to exit path={path}: {ex.Message}");
                }
            }
            await Task.Delay(retry ?? TimeSpan.FromSeconds(2), ct);
        }
    }
}
