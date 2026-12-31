using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using AgentStudio.TestSupport;
using Xunit;
using Xunit.Sdk;

namespace AgentStudio.Tests;

/// <summary>
/// A stopped test host must not stay in memory (AGT-4719). The full
/// OrchestratorApi.Tests run boots thousands of hosts in one process. An
/// active timer, thread or process event subscription created by a host keeps
/// that host's whole service graph reachable. With the periodic reconciliation
/// timer of <c>TaskIndexCache</c> never disposed, every host stayed alive, the
/// test host grew past 20 GB, and the kernel OOM killer ended it during
/// release checks ("Test host process crashed"). The framework's entry-point
/// thread also keeps each factory reachable until the finalizer processes that
/// thread, so a disposed factory must not keep its host either.
///
/// <para>Process-wide objects keep a host too when a host creates them: a
/// thread or timer captures the execution context of its creator, and that
/// context refers to the host (AGT-5717). Such an object must start without
/// the context, as <see cref="GitPipeDrainThreads"/> and
/// <see cref="PooledSqliteConnection"/> do. Otherwise a parallel test decides
/// which host creates it, and this guard fails now and then.</para>
/// </summary>
[Trait("Category", "Guard")]
public class TestHostCollectabilityTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_disposed_test_host_can_be_collected(bool hostedServices)
    {
        // Lazy singletons of the framework capture the execution context of the
        // first host that uses them, for example the pruning timer of
        // Microsoft.Data.Sqlite's connection factory. That costs one host per
        // process, so the first host warms them up and only the second counts.
        // The second host has its own workspace: what the process keeps per
        // workspace, such as a connection pool, must not keep the host.
        using var warmUpRoot = new TempWorkspace("test-host-warm-up");
        await BootAndDisposeAsync(warmUpRoot, hostedServices);
        using var root = new TempWorkspace("test-host-collectable");
        // The factory stays referenced, as by a thread in the finalizer queue.
        var (factory, host) = await BootAndDisposeAsync(root, hostedServices);

        await AssertCollectedAsync(host);
        Assert.Throws<ObjectDisposedException>(() => factory.Services);
        GC.KeepAlive(factory);
    }

    /// <summary>
    /// The proof that the check above can fail: an active timer that nobody
    /// disposes keeps its host. Once the timer stops, the same host
    /// is collected, so the timer alone was the reason.
    /// </summary>
    [Fact]
    public async Task A_test_host_kept_by_an_active_timer_is_reported()
    {
        using var warmUpRoot = new TempWorkspace("test-host-warm-up");
        await BootAndDisposeAsync(warmUpRoot, hostedServices: false);
        using var root = new TempWorkspace("test-host-kept");
        // Weak, so that only the active timer keeps the owner and its host.
        var owner = new WeakReference<UndisposedTimerOwner>(null!);
        var (factory, host) = await BootAndDisposeAsync(root, hostedServices: false,
            services => owner.SetTarget(new UndisposedTimerOwner(services)));

        await Assert.ThrowsAsync<FalseException>(() => AssertCollectedAsync(host));

        StopTimer(owner);
        await AssertCollectedAsync(host);
        GC.KeepAlive(factory);
    }

    private static async Task AssertCollectedAsync(WeakReference host)
    {
        for (var attempt = 0; attempt < 10 && host.IsAlive; attempt++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            await Task.Delay(200);
        }

        Assert.False(host.IsAlive,
            "A disposed test host is still reachable. Dispose every timer, thread and process event "
            + "subscription its services own when the host stops, and start process-wide ones without "
            + "the execution context of the host.");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<(WebApplicationFactory<Program> Factory, WeakReference Host)> BootAndDisposeAsync(
        TempWorkspace root, bool hostedServices, Action<IServiceProvider>? whileRunning = null)
    {
        var baseFactory = new TestHostFactory();
        var factory = baseFactory.WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.UseSetting("TaskRepository", root.Directory("tasks"));
            builder.UseSetting("Startup:HostedServices", hostedServices ? "true" : "false");
        });
        using (var client = factory.CreateClient())
            await client.GetAsync("/api/health");
        whileRunning?.Invoke(factory.Services);
        var host = new WeakReference(factory.Services);
        await factory.DisposeAsync();
        await baseFactory.DisposeAsync();
        return (factory, host);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void StopTimer(WeakReference<UndisposedTimerOwner> reference)
    {
        Assert.True(reference.TryGetTarget(out var owner));
        owner.Stop();
    }

    /// <summary>The defect on purpose: an active timer that does not stop with the host.</summary>
    private sealed class UndisposedTimerOwner
    {
        private readonly IServiceProvider _services;
        private readonly Timer _timer;

        public UndisposedTimerOwner(IServiceProvider services)
        {
            _services = services;
            _timer = new Timer(_ => Tick(), null, TimeSpan.FromHours(1), TimeSpan.FromHours(1));
        }

        public void Stop() => _timer.Dispose();

        private void Tick() => GC.KeepAlive(_services);
    }
}
