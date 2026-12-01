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

    [Fact]
    public void Census_terminates_on_a_self_referencing_collection()
    {
        var services = new ServiceCollection();
        services.AddSingleton<CyclicOwner>();
        using var provider = services.BuildServiceProvider();
        var owner = provider.GetRequiredService<CyclicOwner>();
        var inner = new List<object?>();
        inner.Add(inner);
        var array = new object?[1];
        array[0] = array;
        owner.Items.Add(inner);
        owner.Items.Add(array);
        owner.Items.Add(owner.Items);

        var report = new MemoryFootprintCensus(provider).Take(10_000);

        Assert.Contains(report.Largest, e => e.Owner == nameof(CyclicOwner) && e.Field == "Items");
    }

    [Fact]
    public void Census_charges_byte_arrays_one_byte_per_element()
    {
        var services = new ServiceCollection();
        services.AddSingleton<BufferOwner>();
        using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<BufferOwner>();

        var report = new MemoryFootprintCensus(provider).Take(50);

        var entry = Assert.Single(report.Largest, e => e.Owner == nameof(BufferOwner) && e.Field == "Buffer");
        Assert.InRange(entry.EstimatedBytes, 100_000, 110_000);
    }

    [Fact]
    public void Census_samples_large_reference_arrays_instead_of_walking_every_slot()
    {
        var services = new ServiceCollection();
        services.AddSingleton<CyclicOwner>();
        using var provider = services.BuildServiceProvider();
        var owner = provider.GetRequiredService<CyclicOwner>();
        // Every slot points back at the array: summing all slots at each depth
        // would be 100,000^depth visits and never finish; sampling keeps it to a few per level.
        var array = new object?[100_000];
        Array.Fill(array, array);
        owner.Items.Add(array);

        var report = new MemoryFootprintCensus(provider).Take(10_000);

        Assert.Contains(report.Largest, e => e.Owner == nameof(CyclicOwner) && e.Field == "Items");
    }

    private sealed class CyclicOwner
    {
        public readonly List<object?> Items = new();
    }

    private sealed class BufferOwner
    {
        public readonly byte[] Buffer = new byte[100_000];
    }

    private sealed class ForeignProvider : IServiceProvider
    {
        public object? GetService(Type serviceType) => null;
    }
}
