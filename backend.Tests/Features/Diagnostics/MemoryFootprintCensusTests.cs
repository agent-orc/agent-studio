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

    private sealed class CacheOwner : IBoundedCacheOwner
    {
        public IEnumerable<BoundedCacheReading> BoundedCaches() =>
        [
            new(nameof(CacheOwner), "records", 12, 96L * 1024 * 1024, 128L * 1024 * 1024, null, "file"),
        ];
    }

    private sealed class NeverResolvedCacheOwner : IBoundedCacheOwner
    {
        public static int Created;
        public NeverResolvedCacheOwner() => Created++;
        public IEnumerable<BoundedCacheReading> BoundedCaches() => throw new InvalidOperationException();
    }

    /// <summary>
    /// AGT-4799: a bounded cache is no collection the reflection walk can
    /// count, so it reports itself; the census never creates its owner.
    /// </summary>
    [Fact]
    public void Census_reads_the_bounded_caches_of_resolved_singletons_only()
    {
        var services = new ServiceCollection();
        services.AddSingleton<CacheOwner>();
        services.AddSingleton<NeverResolvedCacheOwner>();
        using var provider = services.BuildServiceProvider();
        _ = provider.GetRequiredService<CacheOwner>();
        var census = new MemoryFootprintCensus(provider);

        var reading = Assert.Single(census.BoundedCaches());
        Assert.Equal((nameof(CacheOwner), "records", 12L, 96L * 1024 * 1024), (reading.Owner, reading.Cache,
            reading.Entries, reading.EstimatedBytes));
        var entry = Assert.Single(census.Take(5).Largest, e => e.Owner == nameof(CacheOwner));
        Assert.Equal(("records", MemoryFootprintCensus.BoundedCacheType, 12L, 96L * 1024 * 1024),
            (entry.Field, entry.CollectionType, entry.Items, entry.EstimatedBytes));
        Assert.Equal(0, NeverResolvedCacheOwner.Created);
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

        var entry = Assert.Single(report.Largest, e => e.Owner == nameof(CyclicOwner) && e.Field == "Items");
        Assert.InRange(entry.EstimatedBytes, 800_000, 801_000);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Census_counts_shared_reference_array_payloads_once_per_estimate(bool direct)
    {
        var inner = new object?[256];
        Array.Fill(inner, new byte[4_096]);
        inner[1] = new byte[4_096];
        var outer = new object?[64];
        Array.Fill(outer, inner);
        var owner = new SharedArrayOwner(direct ? outer : new List<object?> { outer });
        using var provider = new ServiceCollection().AddSingleton(owner).BuildServiceProvider();
        provider.GetRequiredService<SharedArrayOwner>();

        var report = new MemoryFootprintCensus(provider).Take(10_000);

        var payload = Assert.Single(report.Largest, e => e.Owner == nameof(SharedArrayOwner) && e.Field == nameof(owner.Payload));
        var buffer = Assert.Single(report.Largest, e => e.Owner == nameof(SharedArrayOwner) && e.Field == nameof(owner.Buffer));
        // Two arrays contain 320 slots, and the sample reaches two distinct 4 KiB buffers.
        Assert.InRange(payload.EstimatedBytes, 10_752, 11_000);
        Assert.True(buffer.EstimatedBytes > payload.EstimatedBytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Census_charges_an_object_shared_by_every_list_slot_once(bool nested)
    {
        // 1,000 slots that all reference one 4 KiB buffer retain about 4 KiB
        // plus the slots, not 1,000 extrapolated copies of the buffer.
        var shared = new byte[4_096];
        var slots = Enumerable.Repeat<object?>(shared, 1_000).ToList();
        var owner = new SharedArrayOwner(nested ? new List<object?> { slots } : slots);
        using var provider = new ServiceCollection().AddSingleton(owner).BuildServiceProvider();
        provider.GetRequiredService<SharedArrayOwner>();

        var report = new MemoryFootprintCensus(provider).Take(10_000);

        var payload = Assert.Single(report.Largest, e => e.Owner == nameof(SharedArrayOwner) && e.Field == nameof(owner.Payload));
        var buffer = Assert.Single(report.Largest, e => e.Owner == nameof(SharedArrayOwner) && e.Field == nameof(owner.Buffer));
        Assert.InRange(payload.EstimatedBytes, 4_096, 60_000);
        Assert.True(buffer.EstimatedBytes > payload.EstimatedBytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Census_charges_an_object_shared_by_distinct_list_items_once(bool nested)
    {
        // 1,000 distinct holders that all reference one 64 KiB buffer retain
        // about 64 KiB plus small holders, not the buffer per extrapolated slot.
        var shared = new byte[65_536];
        var holders = Enumerable.Range(0, 1_000).Select(_ => (object?)new SharedHolder(shared)).ToList();
        var owner = new SharedArrayOwner(nested ? new List<object?> { holders } : holders);
        using var provider = new ServiceCollection().AddSingleton(owner).BuildServiceProvider();
        provider.GetRequiredService<SharedArrayOwner>();

        var report = new MemoryFootprintCensus(provider).Take(10_000);

        var payload = Assert.Single(report.Largest, e => e.Owner == nameof(SharedArrayOwner) && e.Field == nameof(owner.Payload));
        Assert.InRange(payload.EstimatedBytes, 65_536, 200_000);
    }

    private sealed class SharedHolder(byte[] data)
    {
        public readonly byte[] Data = data;
    }

    private sealed class SharedArrayOwner(object payload)
    {
        public readonly object Payload = payload;
        public readonly byte[] Buffer = new byte[100_000];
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
