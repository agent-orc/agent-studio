using AgentStudio.Diagnostics;

using Microsoft.Extensions.DependencyInjection;

using Xunit;

namespace AgentStudio.Tests;

public sealed class MemoryFootprintCensusTests
{
    private sealed class GrowingOwner
    {
        public readonly List<string> Items = new();
    }

    private sealed class NeverResolvedOwner
    {
        public static int Created;
        public NeverResolvedOwner() => Created++;
    }

    [Fact]
    public void Census_names_the_owner_field_and_size_of_a_resolved_singletons_collection()
    {
        var services = new ServiceCollection();
        services.AddSingleton<GrowingOwner>();
        services.AddSingleton<NeverResolvedOwner>();
        using var provider = services.BuildServiceProvider();
        var owner = provider.GetRequiredService<GrowingOwner>();
        for (var i = 0; i < 5_000; i++) owner.Items.Add(new string('x', 100) + i);

        var report = new MemoryFootprintCensus(provider).Take(50);
        // Registered as in the host: the census receives the root scope.
        var fromScope = provider.GetRequiredService<IServiceProvider>();
        Assert.True(new MemoryFootprintCensus(fromScope).Take().SingletonsAvailable);

        Assert.True(report.SingletonsAvailable);
        var entry = Assert.Single(report.Largest, e => e.Owner == nameof(GrowingOwner) && e.Field == "Items");
        Assert.Equal(5_000, entry.Items);
        // 5,000 strings of about 100 chars retain about 1 MiB; the estimate must be of that order.
        Assert.InRange(entry.EstimatedBytes, 500_000, 4_000_000);
        Assert.Equal(0, NeverResolvedOwner.Created);
    }

    [Fact]
    public void Census_survives_a_collection_mutated_while_it_is_sampled()
    {
        var services = new ServiceCollection();
        services.AddSingleton<GrowingOwner>();
        using var provider = services.BuildServiceProvider();
        var owner = provider.GetRequiredService<GrowingOwner>();
        using var stop = new CancellationTokenSource();
        var writer = Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                lock (owner.Items) { owner.Items.Add("x"); if (owner.Items.Count > 1_000) owner.Items.Clear(); }
            }
        });
        var census = new MemoryFootprintCensus(provider);
        for (var i = 0; i < 200; i++) census.Take();
        stop.Cancel();
        writer.Wait();
    }

    [Fact]
    public void Census_reports_unavailable_singletons_for_a_foreign_container()
    {
        var report = new MemoryFootprintCensus(new ForeignProvider()).Take();
        Assert.False(report.SingletonsAvailable);
    }

    private sealed class ForeignProvider : IServiceProvider
    {
        public object? GetService(Type serviceType) => null;
    }
}
