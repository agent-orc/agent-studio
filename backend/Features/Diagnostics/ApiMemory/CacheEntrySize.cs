using System.Collections;
using System.Collections.Concurrent;
using System.Reflection;

namespace AgentStudio.Diagnostics;

/// <summary>
/// Estimated retained bytes of one cache value (AGT-4798). The byte-budgeted
/// caches store answers of many shapes (diffs, file contents, commit lists with
/// message bodies, file indexes, dictionaries of sets), so a per-type rule of
/// thumb undercounts whichever shape it did not foresee: a fixed allowance per
/// commit missed commit bodies of several kilobytes. The value graph is walked
/// once when it is stored:
/// <list type="bullet">
/// <item>a string costs 22 + 2 bytes per UTF-16 character;</item>
/// <item>an array costs 24 + its length times the element size, plus what its elements reference;</item>
/// <item>a <c>System.Collections</c> collection costs 64 + 24 per item, plus each item;</item>
/// <item>any other object costs 16 + the inline size of its fields (8 per reference), plus what they reference.</item>
/// </list>
/// Every object counts once per value. Delegates, reflection objects and tasks
/// are charged a flat 64 bytes and not followed: they point at shared runtime
/// structures, not at cached data. The walk stops after
/// <see cref="MaxObjects"/> objects; the estimate is then already far above
/// every per-entry limit.
/// </summary>
public static class CacheEntrySize
{
    public const string Method =
        "walked value graph: 2 bytes per string char, array lengths, 24 bytes per collection item, 8 per reference";

    internal const int MaxObjects = 1_000_000;
    private const int MaxDepth = 32;
    private const long ObjectHeader = 16;
    private const long ArrayHeader = 24;
    private const long StringHeader = 22;
    private const long CollectionHeader = 64;
    private const long ItemOverhead = 24;
    private const long Reference = 8;
    private const long Opaque = 64;
    private const BindingFlags DeclaredInstanceFields =
        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

    private static readonly ConcurrentDictionary<Type, FieldInfo[]> FieldsByType = new();
    private static readonly ConcurrentDictionary<Type, long> PureValueSizeByType = new();

    /// <summary>Estimated bytes <paramref name="value"/> keeps alive, at least 0.</summary>
    public static long Of(object? value) => new Walk().Measure(value, 0);

    /// <summary>A board body or other byte payload: its length plus the array header.</summary>
    public static long OfBytes(byte[]? bytes) => bytes is null ? 0 : ArrayHeader + bytes.LongLength;

    /// <summary>A UTF-16 string: 2 bytes per character plus the header.</summary>
    public static long OfString(string? text) => text is null ? 0 : StringHeader + 2L * text.Length;

    private sealed class Walk
    {
        private readonly HashSet<object> _seen = new(ReferenceEqualityComparer.Instance);
        private int _objects;

        private bool Exhausted => _objects >= MaxObjects;

        public long Measure(object? value, int depth)
        {
            if (value is null) return 0;
            var type = value.GetType();
            if (type.IsPrimitive || type.IsEnum) return PrimitiveSize(type);
            if (type.IsValueType) return InlineFields(value, type, depth);
            if (!_seen.Add(value)) return 0;
            if (Exhausted || depth > MaxDepth) return ObjectHeader;
            _objects++;
            switch (value)
            {
                case string text: return OfString(text);
                case Array array: return MeasureArray(array, depth);
                case Delegate or MemberInfo or Assembly or Module or Task or IServiceProvider: return Opaque;
            }
            if (value is IEnumerable items
                && type.Namespace?.StartsWith("System.Collections", StringComparison.Ordinal) == true)
                return MeasureCollection(items, depth);
            return ObjectHeader + InlineFields(value, type, depth);
        }

        private long MeasureArray(Array array, int depth)
        {
            var element = array.GetType().GetElementType()!;
            var length = array.LongLength;
            var pure = PureValueSize(element);
            if (pure >= 0) return ArrayHeader + length * pure;
            long total = ArrayHeader + (element.IsValueType ? 0 : length * Reference);
            foreach (var item in array)
            {
                if (Exhausted) break;
                total += element.IsValueType ? InlineFields(item, element, depth + 1) : Measure(item, depth + 1);
            }
            return total;
        }

        private long MeasureCollection(IEnumerable items, int depth)
        {
            var total = CollectionHeader;
            try
            {
                foreach (var item in items)
                {
                    if (Exhausted) break;
                    total += ItemOverhead + Measure(item, depth + 1);
                }
            }
            catch (InvalidOperationException ex)
            {
                // A collection changed while it was read; keep the items counted so far.
                SilentCatch.Note(ex, "A cached collection changed while its size was estimated.");
            }
            return total;
        }

        /// <summary>Inline size of the fields of <paramref name="type"/>, plus the objects they reference.</summary>
        private long InlineFields(object? value, Type type, int depth)
        {
            var pure = PureValueSize(type);
            if (pure >= 0) return pure;
            if (value is null) return Reference;
            long total = 0;
            foreach (var field in FieldsOf(type))
            {
                var fieldType = field.FieldType;
                var fieldPure = PureValueSize(fieldType);
                if (fieldPure >= 0)
                {
                    total += fieldPure;
                    continue;
                }
                object? fieldValue;
                try { fieldValue = field.GetValue(value); }
                catch (Exception ex) when (ex is FieldAccessException or NotSupportedException or ArgumentException)
                {
                    total += Reference;
                    continue;
                }
                total += fieldType.IsValueType
                    ? InlineFields(fieldValue, fieldType, depth + 1)
                    : Reference + Measure(fieldValue, depth + 1);
            }
            return total;
        }
    }

    private static long PrimitiveSize(Type type)
    {
        if (type.IsEnum) type = Enum.GetUnderlyingType(type);
        return Type.GetTypeCode(type) switch
        {
            TypeCode.Boolean or TypeCode.Byte or TypeCode.SByte => 1,
            TypeCode.Char or TypeCode.Int16 or TypeCode.UInt16 => 2,
            TypeCode.Int32 or TypeCode.UInt32 or TypeCode.Single => 4,
            TypeCode.Decimal => 16,
            _ => 8,
        };
    }

    /// <summary>
    /// Inline size of a type that holds no reference (primitives, enums,
    /// <see cref="DateTime"/>, <see cref="Guid"/>), or -1 when it holds one.
    /// </summary>
    private static long PureValueSize(Type type) => PureValueSizeByType.GetOrAdd(type, static t =>
    {
        if (t.IsPrimitive || t.IsEnum) return PrimitiveSize(t);
        if (t.IsPointer) return Reference;
        if (!t.IsValueType) return -1;
        long size = 0;
        foreach (var field in FieldsOf(t))
        {
            if (field.FieldType == t) return -1;
            var inner = PureValueSize(field.FieldType);
            if (inner < 0) return -1;
            size += inner;
        }
        return Math.Max(1, size);
    });

    private static FieldInfo[] FieldsOf(Type type) => FieldsByType.GetOrAdd(type, static t =>
    {
        var fields = new List<FieldInfo>();
        for (var current = t; current is not null && current != typeof(object); current = current.BaseType)
            fields.AddRange(current.GetFields(DeclaredInstanceFields).Where(field => !field.IsLiteral));
        return fields.ToArray();
    });
}
