namespace AgentStudio.Diagnostics;

/// <summary>
/// AGT-4651: writes the memory footprint census to the backend log every few
/// minutes, so a slow growth of the Task Server names its owner in the
/// routine log without a heap dump of the production process. The latest
/// report is also served by <c>/api/diagnostics/memory-footprint</c>.
/// </summary>
public sealed class MemoryFootprintCensusService : BackgroundService
{
    internal static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);
    internal const int LoggedOwners = 10;

    private readonly MemoryFootprintCensus _census;
    private readonly ILogger<MemoryFootprintCensusService> _logger;

    public MemoryFootprintCensusService(MemoryFootprintCensus census, ILogger<MemoryFootprintCensusService> logger)
    {
        _census = census;
        _logger = logger;
    }

    public MemoryFootprintReport? Latest { get; private set; }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(Interval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            try
            {
                LogCensus();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "memory-footprint census failed");
            }
        }
    }

    internal MemoryFootprintReport LogCensus()
    {
        var report = _census.Take(LoggedOwners);
        Latest = report;
        _logger.LogInformation(
            "memory-footprint gen2={Gen2Mib:F1}MiB heap={HeapMib:F1}MiB allocated={AllocatedMib:F0}MiB "
                + "owners={Owners} singletons={Singletons} took={TookMs}ms largest={Largest}",
            report.Gen2HeapBytes / 1048576.0,
            report.TotalHeapBytes / 1048576.0,
            report.TotalAllocatedBytes / 1048576.0,
            report.OwnersScanned,
            report.SingletonsAvailable,
            (long)report.Duration.TotalMilliseconds,
            string.Join("; ", report.Largest.Select(e =>
                $"{e.Owner}.{e.Field} items={e.Items} est={e.EstimatedBytes / 1048576.0:F1}MiB")));
        return report;
    }
}
