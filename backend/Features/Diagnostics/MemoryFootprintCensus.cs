using System.Collections;
using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace AgentStudio.Diagnostics;

/// <summary>One collection held by a long-lived owner: item count and an estimated retained size.</summary>
public sealed record MemoryFootprintEntry(string Owner, string Field, string CollectionType, long Items, long EstimatedBytes);

/// <summary>Result of one census pass, largest owners first.</summary>
public sealed record MemoryFootprintReport(
    DateTimeOffset TakenAt,
    long Gen2HeapBytes,
    long TotalHeapBytes,
    long TotalAllocatedBytes,
    int OwnersScanned,
    bool SingletonsAvailable,
    TimeSpan Duration,
    IReadOnlyList<MemoryFootprintEntry> Largest)
{
    public AgentStudio.Runner.ChatSessionDiagnostics? ChatSessions { get; init; }
}

/// <summary>
/// AGT-4651: attributes long-lived memory to its owner without a heap dump.
/// It walks the collections held in static fields of this assembly and in the
/// instance fields of the singletons the root service provider has already
/// created, reads their item counts and estimates their retained size from a
/// small sample of items. The walk never creates a service and never mutates a
/// collection, so it is safe to run periodically in production.
/// </summary>
public sealed class MemoryFootprintCensus
{
    private const int SampleItems = 8;
    private const int ObjectDepth = 2;
    private const int EntryOverheadBytes = 48;
    private const int ReferenceBytes = 8;
    private const int ObjectHeaderBytes = 24;
    private const BindingFlags InstanceFields =
        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private static readonly ConcurrentDictionary<Type, FieldInfo[]> FieldsByType = new();
    private static readonly ConcurrentDictionary<Type, PropertyInfo?> CountByType = new();
    private static readonly Lazy<FieldInfo[]> StaticCollectionFields = new(FindStaticCollectionFields);

    private readonly IServiceProvider _services;

    public MemoryFootprintCensus(IServiceProvider services) => _services = services;

    public MemoryFootprintReport Take(int top = 15)
    {
        var started = System.Diagnostics.Stopwatch.StartNew();
        var entries = new List<MemoryFootprintEntry>();
        var seenCollections = new HashSet<object>(ReferenceEqualityComparer.Instance);

        foreach (var field in StaticCollectionFields.Value)
        {
            object? value;
            try { value = field.GetValue(null); }
            catch { continue; }
            Add(entries, seenCollections, Name(field.DeclaringType!), field.Name, value);
        }

        var singletons = ResolvedSingletons(_services);
        var owners = StaticCollectionFields.Value.Length;
        if (singletons is not null)
        {
            var seenOwners = new HashSet<object>(ReferenceEqualityComparer.Instance);
            foreach (var owner in singletons)
            {
                if (owner is null || !seenOwners.Add(owner)) continue;
                owners++;
                var ownerName = Name(owner.GetType());
                // A singleton registered as a collection is its own owner.
                Add(entries, seenCollections, ownerName, "(service)", owner);
                foreach (var field in FieldsOf(owner.GetType()))
                {
                    object? value;
                    try { value = field.GetValue(owner); }
                    catch { continue; }
                    Add(entries, seenCollections, ownerName, field.Name, value);
                }
            }
        }

        // AGT-4799: a bounded cache reports its own entries and bytes; the
        // reflection walk cannot count a cache that is not a collection.
        foreach (var reading in BoundedCaches(singletons))
            entries.Add(new MemoryFootprintEntry(reading.Owner, reading.Cache, BoundedCacheType,
                reading.Entries, reading.EstimatedBytes));

        var info = GC.GetGCMemoryInfo();
        var gen2 = info.GenerationInfo.Length > 2 ? info.GenerationInfo[2].SizeAfterBytes : 0;
        return new MemoryFootprintReport(
            DateTimeOffset.UtcNow,
            gen2,
            info.HeapSizeBytes,
            GC.GetTotalAllocatedBytes(),
            owners,
            singletons is not null,
            started.Elapsed,
            entries
                .OrderByDescending(e => e.EstimatedBytes)
                .ThenByDescending(e => e.Items)
                .Take(Math.Max(1, top))
                .ToList());
    }

    /// <summary>Collection type of census entries that a bounded cache reported itself.</summary>
    public const string BoundedCacheType = "bounded-cache";

    /// <summary>
    /// The readings of every bounded cache held by a singleton the container
    /// already created (AGT-4799). Never creates a service; an owner whose
    /// reading throws is skipped.
    /// </summary>
    public IReadOnlyList<BoundedCacheReading> BoundedCaches() => BoundedCaches(ResolvedSingletons(_services));

    private static List<BoundedCacheReading> BoundedCaches(IReadOnlyList<object?>? singletons)
    {
        var readings = new List<BoundedCacheReading>();
        if (singletons is null) return readings;
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
        foreach (var owner in singletons)
        {
            if (owner is not IBoundedCacheOwner caches || !seen.Add(owner)) continue;
            try { readings.AddRange(caches.BoundedCaches()); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                SilentCatch.Note(ex, "MemoryFootprintCensus: bounded cache reading failed");
            }
        }
        return readings;
    }

    private static void Add(
        List<MemoryFootprintEntry> entries, HashSet<object> seen, string owner, string field, object? value)
    {
        if (value is null || value is string || !seen.Add(value)) return;
        var count = CountOf(value);
        if (count is null or <= 0) return;
        long bytes;
        if (value is Array array && array.GetType().GetElementType() is { IsPrimitive: true } element)
        {
            // Primitive arrays hold their elements inline.
            bytes = ObjectHeaderBytes + count.Value * System.Runtime.InteropServices.Marshal.SizeOf(element == typeof(char) ? typeof(short) : element == typeof(bool) ? typeof(byte) : element);
        }
        else
        {
            var sampledObjects = new HashSet<object>(ReferenceEqualityComparer.Instance);
            if (value is object?[] objects)
            {
                bytes = EstimateObjectBytes(objects, ObjectDepth, sampledObjects);
            }
            else
            {
                sampledObjects.Add(value);
                bytes = count.Value * EntryOverheadBytes + EstimateItemsBytes(value, count.Value, ObjectDepth, sampledObjects);
            }
        }
        entries.Add(new MemoryFootprintEntry(owner, field, Name(value.GetType()), count.Value, bytes));
    }

    internal static long? CountOf(object value)
    {
        switch (value)
        {
            case Array array: return array.LongLength;
            case ICollection collection: return collection.Count;
        }
        var property = CountByType.GetOrAdd(value.GetType(), static type =>
            type.GetInterfaces()
                .Where(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IReadOnlyCollection<>))
                .Select(i => i.GetProperty("Count"))
                .FirstOrDefault(p => p is not null));
        if (property is null) return null;
        try { return Convert.ToInt64(property.GetValue(value)); }
        catch { return null; }
    }

    // Estimated retained size of all items. The sample is charged as measured.
    // Unsampled items are extrapolated at the average cost of the sampled items
    // after the first: an object the first item shares with the others is charged
    // to the first item only, so it is counted once, not once per unsampled slot
    // at every nested level. Items that only alias already sampled objects cost 0.
    // Enumeration of a collection that another thread mutates may throw; the
    // census then keeps the entry overhead only instead of failing the pass.
    private static long EstimateItemsBytes(object collection, long count, int depth, HashSet<object> sampledObjects)
    {
        if (collection is not IEnumerable enumerable) return 0;
        long total = 0;
        long firstCost = 0;
        var sampled = 0;
        try
        {
            foreach (var item in enumerable)
            {
                var cost = EstimateObjectBytes(Unwrap(item), depth, sampledObjects);
                if (sampled == 0) firstCost = cost;
                total += cost;
                if (++sampled >= SampleItems) break;
            }
        }
        catch
        {
            return 0;
        }
        if (sampled == 0 || count <= sampled) return total;
        var perItem = sampled == 1 ? total : (total - firstCost) / (double)(sampled - 1);
        return total + (long)((count - sampled) * perItem);
    }

    private static object? Unwrap(object? item)
    {
        if (item is DictionaryEntry entry) return new object?[] { entry.Key, entry.Value };
        var type = item?.GetType();
        if (type is { IsGenericType: true } && type.GetGenericTypeDefinition() == typeof(KeyValuePair<,>))
            return new[] { type.GetProperty("Key")!.GetValue(item), type.GetProperty("Value")!.GetValue(item) };
        return item;
    }

    private static long EstimateObjectBytes(object? value, int depth, HashSet<object> sampledObjects)
    {
        if (value is null || !sampledObjects.Add(value)) return 0;
        switch (value)
        {
            case string text: return ObjectHeaderBytes + 2L * text.Length;
            case byte[] bytes: return ObjectHeaderBytes + bytes.LongLength;
            case object?[] objects:
                // Every slot takes space. Count only the distinct objects
                // reached by the sample because unsampled slots may alias them.
                var arrayBytes = ObjectHeaderBytes + objects.LongLength * ReferenceBytes;
                if (depth <= 0) return arrayBytes;
                var take = Math.Min(objects.Length, SampleItems);
                for (var i = 0; i < take; i++)
                    arrayBytes += EstimateObjectBytes(objects[i], depth - 1, sampledObjects);
                return arrayBytes;
        }
        var type = value.GetType();
        if (type.IsPrimitive || type.IsEnum) return ReferenceBytes;
        if (value is Array array)
            return ObjectHeaderBytes + array.LongLength * ReferenceBytes;
        if (depth <= 0) return ObjectHeaderBytes;
        if (value is IEnumerable && CountOf(value) is { } count)
            return ObjectHeaderBytes + count * EntryOverheadBytes
                + (depth > 1 ? EstimateItemsBytes(value, count, depth - 1, sampledObjects) : 0);
        long size = ObjectHeaderBytes;
        foreach (var field in FieldsOf(type))
        {
            size += ReferenceBytes;
            if (field.FieldType.IsValueType) continue;
            object? child;
            try { child = field.GetValue(value); }
            catch { continue; }
            size += EstimateObjectBytes(child, depth - 1, sampledObjects);
        }
        return size;
    }

    private static FieldInfo[] FieldsOf(Type type) => FieldsByType.GetOrAdd(type, static t =>
    {
        var fields = new List<FieldInfo>();
        for (var current = t; current is not null && current != typeof(object); current = current.BaseType)
            fields.AddRange(current.GetFields(InstanceFields | BindingFlags.DeclaredOnly)
                .Where(f => !f.FieldType.IsPointer && !f.FieldType.IsByRefLike));
        return fields.ToArray();
    });

    private static FieldInfo[] FindStaticCollectionFields()
    {
        Type[] types;
        try { types = typeof(MemoryFootprintCensus).Assembly.GetTypes(); }
        catch (ReflectionTypeLoadException ex) { types = ex.Types.Where(t => t is not null).ToArray()!; }
        return types
            .Where(t => !t.IsGenericTypeDefinition && !t.ContainsGenericParameters)
            .SelectMany(t => t.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            .Where(f => !f.IsLiteral && !f.FieldType.IsValueType && f.FieldType != typeof(string)
                        && (typeof(IEnumerable).IsAssignableFrom(f.FieldType) || f.FieldType == typeof(object)))
            .Where(f => f.GetCustomAttribute<CompilerGeneratedAttribute>() is null)
            .ToArray();
    }

    // The default service provider keeps each created singleton on its call
    // site (CallSiteFactory._callSiteCache -> ServiceCallSite.Value) and the
    // services resolved from the root scope in Root.ResolvedServices. Both are
    // internal, so the census reads them through reflection and reports
    // SingletonsAvailable=false when the container is a different
    // implementation or its shape changed. Reading Value never creates a service.
    internal static IReadOnlyList<object?>? ResolvedSingletons(IServiceProvider services)
    {
        const BindingFlags Internal = BindingFlags.Instance | BindingFlags.NonPublic;
        try
        {
            // A service that asks for IServiceProvider gets the root scope;
            // its RootProvider is the provider that owns the call sites.
            if (services.GetType().GetProperty("RootProvider", Internal)?.GetValue(services) is IServiceProvider owner)
                services = owner;
            var type = services.GetType();
            var factory = type.GetProperty("CallSiteFactory", Internal)?.GetValue(services);
            if (factory?.GetType().GetField("_callSiteCache", Internal)?.GetValue(factory) is not IDictionary callSites)
                return null;
            var instances = new List<object?>();
            foreach (var callSite in callSites.Values.Cast<object?>().ToList())
            {
                if (callSite?.GetType().GetProperty("Value", InstanceFields)?.GetValue(callSite) is { } value)
                    instances.Add(value);
            }
            var root = type.GetProperty("Root", Internal)?.GetValue(services);
            if (root?.GetType().GetProperty("ResolvedServices", Internal)?.GetValue(root) is IDictionary resolved)
            {
                lock (resolved)
                    instances.AddRange(resolved.Values.Cast<object?>());
            }
            return instances;
        }
        catch
        {
            return null;
        }
    }

    private static string Name(Type type)
    {
        if (!type.IsGenericType) return type.Name;
        var name = type.Name;
        var tick = name.IndexOf('`');
        if (tick >= 0) name = name[..tick];
        return $"{name}<{string.Join(",", type.GetGenericArguments().Select(Name))}>";
    }
}
