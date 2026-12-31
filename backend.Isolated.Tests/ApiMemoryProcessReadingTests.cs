using AgentStudio.Diagnostics;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// The memory monitor's reading of the running process. The monitor's rules are
/// tested in backend.Tests (<c>ApiMemoryMonitorTests</c>); this test forces a
/// collection.
/// </summary>
public sealed class ApiMemoryProcessReadingTests
{
    [Fact]
    public void A_process_reading_carries_the_running_gc_totals()
    {
        // Other threads of the process allocate too, and the imprecise allocation total also counts the
        // unused part of every thread's allocation context. Each reading is therefore bracketed by the
        // same process-wide running totals, which only grow, instead of expecting an exact growth.
        GC.KeepAlive(new byte[1024 * 1024]);
        var allocatedFloor = GC.GetTotalAllocatedBytes(precise: false);
        var gen2Floor = GC.CollectionCount(2);
        var pauseFloor = GC.GetTotalPauseDuration();
        var before = ApiMemoryMonitor.ReadSample();
        GC.Collect(2, GCCollectionMode.Forced, blocking: true);
        var after = ApiMemoryMonitor.ReadSample();
        var allocatedCeiling = GC.GetTotalAllocatedBytes(precise: false);
        var gen2Ceiling = GC.CollectionCount(2);
        var pauseCeiling = GC.GetTotalPauseDuration();

        Assert.InRange(before.TotalAllocatedBytes, allocatedFloor, after.TotalAllocatedBytes);
        Assert.InRange(after.TotalAllocatedBytes, before.TotalAllocatedBytes, allocatedCeiling);
        Assert.True(after.TotalAllocatedBytes >= 1024 * 1024);
        Assert.InRange(before.Gen2Collections, gen2Floor, after.Gen2Collections - 1);
        Assert.InRange(after.Gen2Collections, before.Gen2Collections + 1, gen2Ceiling);
        Assert.InRange(before.GcPauseTotal, pauseFloor, after.GcPauseTotal);
        Assert.InRange(after.GcPauseTotal, before.GcPauseTotal, pauseCeiling);
    }
}
