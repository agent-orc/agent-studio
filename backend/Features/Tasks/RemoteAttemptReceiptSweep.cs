using AgentStudio.Runner;

namespace AgentStudio.Tasks;

/// <summary>
/// AGT-4660: writes the usage receipt, or the explicit unpriced marker, of
/// every remote coding attempt that ended without its completion reaching the
/// server. The completion endpoint covers earlier attempts of a card only when
/// a later attempt of the same card completes; the last lost attempt of a
/// card, or one whose successor was lost too, is covered here. An attempt
/// counts as ended once the Attempt Authority holds it terminal or its lease
/// expired more than <see cref="LeaseGrace"/> ago.
/// </summary>
public sealed class RemoteAttemptReceiptSweep : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan Lookback = TimeSpan.FromDays(14);
    public static readonly TimeSpan LeaseGrace = TimeSpan.FromMinutes(30);

    private readonly AttemptAuthorityService _authority;
    private readonly TaskScannerService _scanner;
    private readonly RemoteTokenReceiptService _receipts;
    private readonly ILogger<RemoteAttemptReceiptSweep> _logger;
    // Attempts whose receipt is known to exist; pruned to the lookback each pass.
    private HashSet<string> _settled = new(StringComparer.Ordinal);

    public RemoteAttemptReceiptSweep(
        AttemptAuthorityService authority,
        TaskScannerService scanner,
        RemoteTokenReceiptService receipts,
        ILogger<RemoteAttemptReceiptSweep> logger)
    {
        _authority = authority;
        _scanner = scanner;
        _receipts = receipts;
        _logger = logger;
    }

    /// <summary>One pass; returns the number of receipt rows written.</summary>
    public int RunOnce(DateTime nowUtc)
    {
        var ended = _authority.EndedRunAttempts(nowUtc - Lookback, nowUtc - LeaseGrace);
        var settled = new HashSet<string>(StringComparer.Ordinal);
        var written = 0;
        foreach (var group in ended.GroupBy(item => item.TaskKey, StringComparer.OrdinalIgnoreCase))
        {
            var attempts = group.Select(item => item.AttemptId).ToHashSet(StringComparer.Ordinal);
            if (attempts.All(_settled.Contains))
            {
                settled.UnionWith(attempts);
                continue;
            }
            var task = _scanner.FindJob(group.Key);
            if (task is null) continue;
            var (count, complete) = _receipts.PersistEndedAttemptReceipts(task, attempts);
            written += count;
            if (complete) settled.UnionWith(attempts);
        }
        _settled = settled;
        if (written > 0)
            _logger.LogInformation("remote-attempt-receipt-sweep wrote={Written}", written);
        return written;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await timer.WaitForNextTickAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }

            try
            {
                RunOnce(DateTime.UtcNow);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "remote-attempt-receipt-sweep failed");
            }
        }
    }
}
