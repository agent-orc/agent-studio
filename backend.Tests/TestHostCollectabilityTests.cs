using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.Hosting;
using AgentStudio.TestSupport;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// A stopped test host must not stay in memory (AGT-4719). The full
/// OrchestratorApi.Tests run boots thousands of hosts in one process. An
/// active timer, thread or process event subscription created by a host keeps
/// that host's whole service graph reachable. With the periodic reconciliation
/// timer of <c>TaskIndexCache</c> never disposed, every host stayed alive, the
/// test host grew past 20 GB, and the kernel OOM killer ended it during
/// release checks ("Test host process crashed").
/// </summary>
[Trait("Category", "Guard")]
public class TestHostCollectabilityTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_disposed_test_host_can_be_collected(bool hostedServices)
    {
        using var root = new TempWorkspace("test-host-collectable");
        // Process-wide lazy singletons capture the execution context of the
        // first host that uses them, for example the pruning timer of
        // Microsoft.Data.Sqlite's connection pool. That costs one host per
        // process, so the first host warms them up and only the second counts.
        await BootAndDisposeAsync(root, hostedServices);
        var host = await BootAndDisposeAsync(root, hostedServices);

        for (var attempt = 0; attempt < 10 && host.IsAlive; attempt++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            await Task.Delay(200);
        }

        Assert.False(host.IsAlive,
            "A disposed test host is still reachable. Dispose every timer, thread and process event "
            + "subscription its services own when the host stops.");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<WeakReference> BootAndDisposeAsync(TempWorkspace root, bool hostedServices)
    {
        await using var baseFactory = new TestHostFactory();
        await using var factory = baseFactory.WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.UseSetting("TaskRepository", root.Directory("tasks"));
            builder.UseSetting("Startup:HostedServices", hostedServices ? "true" : "false");
        });
        using (var client = factory.CreateClient())
            await client.GetAsync("/api/health");
        return new WeakReference(factory.Services);
    }
}
