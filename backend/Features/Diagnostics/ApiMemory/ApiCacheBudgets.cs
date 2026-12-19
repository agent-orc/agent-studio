using System.Globalization;

namespace AgentStudio.Diagnostics;

/// <summary>
/// Byte budgets of the API caches whose entries can be large strings or byte
/// arrays (AGT-4798). A count limit alone did not bound them: 24 board bodies
/// of 8.5 MB each pin about 200 MB. Each budget is configurable in MiB under
/// <c>ApiMemory:CacheBudgets</c>; the memory monitor shows the combined total.
/// </summary>
public sealed record ApiCacheBudgets(
    long GitShaRangeBytes,
    long GitHeadKeyedBytes,
    long BoardBodiesBytes,
    long SearchTaskTextBytes)
{
    public const string Section = "ApiMemory:CacheBudgets";
    private const long MiB = 1024L * 1024;

    /// <summary>The card defaults: 64 MiB for each Git cache and the board bodies, 128 MiB for search text.</summary>
    public static ApiCacheBudgets Default { get; } = new(64 * MiB, 64 * MiB, 64 * MiB, 128 * MiB);

    public long TotalBytes => GitShaRangeBytes + GitHeadKeyedBytes + BoardBodiesBytes + SearchTaskTextBytes;

    /// <summary>
    /// Reads <c>GitShaRangeMiB</c>, <c>GitHeadKeyedMiB</c>, <c>BoardBodiesMiB</c>
    /// and <c>SearchTaskTextMiB</c>. A missing, unreadable or negative value keeps
    /// the default; 0 keeps nothing in that cache.
    /// </summary>
    public static ApiCacheBudgets From(IConfiguration? config)
    {
        if (config is null) return Default;
        var section = config.GetSection(Section);
        return new ApiCacheBudgets(
            Read(section, "GitShaRangeMiB", Default.GitShaRangeBytes),
            Read(section, "GitHeadKeyedMiB", Default.GitHeadKeyedBytes),
            Read(section, "BoardBodiesMiB", Default.BoardBodiesBytes),
            Read(section, "SearchTaskTextMiB", Default.SearchTaskTextBytes));
    }

    private static long Read(IConfigurationSection section, string key, long fallback)
        => long.TryParse(section[key], NumberStyles.Integer, CultureInfo.InvariantCulture, out var mib)
           && mib >= 0 && mib <= int.MaxValue
            ? mib * MiB
            : fallback;
}

/// <summary>One byte-budgeted cache as the memory monitor reports it.</summary>
public sealed record ApiCacheReading(
    string Name,
    string Owner,
    int Entries,
    long EstimatedBytes,
    long BudgetBytes,
    string EstimateMethod);

/// <summary>A service that owns byte-budgeted caches and reports them to the memory monitor.</summary>
public interface IApiBudgetedCache
{
    IEnumerable<ApiCacheReading> CacheReadings();
}
