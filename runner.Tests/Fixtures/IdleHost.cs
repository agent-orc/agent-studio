using AgentStudio.TaskServer.Contracts;

namespace AgentRunner.Tests;

/// <summary>
/// Telemetry of an idle host. A test whose subject is not claim admission uses
/// it, so the load and free memory of the real host cannot keep the daemon
/// from claiming the test's card.
/// </summary>
internal static class IdleHost
{
    private const long Gibibyte = 1024L * 1024 * 1024;

    /// <summary>A sample taken now, with the load and memory of an idle host.</summary>
    public static HostTelemetrySample Sample(int activeSlots, TaskServerConnectivitySnapshot? connectivity)
        => new HostTelemetrySampler().SampleNow(activeSlots, connectivity) with
        {
            CpuPercent = 1,
            Load1 = 0.1,
            Load5 = 0.1,
            Load15 = 0.1,
            MemoryUsedBytes = 2 * Gibibyte,
            MemoryTotalBytes = 16 * Gibibyte,
            MemoryAvailableBytes = 14 * Gibibyte,
            CpuPressureAvg10 = 0,
            MemoryPressureAvg10 = 0,
            IoPressureAvg10 = 0,
        };
}
