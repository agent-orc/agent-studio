using System.Globalization;
using System.Text.Json;

namespace AgentStudio.MorningRound;

/// <summary>The share of a week quota that expired unused at a reset.</summary>
internal sealed record ExpiredQuota(string Subscription, DateTime ResetUtc, double UnusedPercent);

/// <summary>
/// The values of one local day that no service keeps a history of. <paramref name="ExpiredQuotas"/> goes from day
/// to day, because the quota readings themselves are kept for two weeks only.
/// </summary>
internal sealed record RoundFigureDay(int SchemaVersion, DateOnly Date, IReadOnlyDictionary<string, double> Values,
    IReadOnlyList<ExpiredQuota> ExpiredQuotas)
{
    public const int CurrentSchemaVersion = 1;
}

/// <summary>The keys of <see cref="RoundFigureDay.Values"/>.</summary>
internal static class RoundFigureKeys
{
    internal const string OpenQuestions = "questions.open";
    internal const string DueToday = "questions.due";
    internal const string GoalsOnCourse = "goals.on-course";
    internal const string GoalsOnWatch = "goals.watch";
    internal const string SystemsRunning = "systems.running";
    internal const string QuotaExpected = "quota.expected";
}

/// <summary>
/// One small file per project and local day under
/// <c>.metadata/morning-rounds/&lt;workspace&gt;/&lt;project&gt;/figures/&lt;date&gt;.json</c>, next to the stored rounds
/// and like them kept out of the workspace commits. A day that cannot be read counts as a missing day.
/// </summary>
internal sealed class RoundFigureStore(IConfiguration configuration, ILogger<RoundFigureStore> logger)
{
    /// <summary>A file is kept for this many local days, its own day included.</summary>
    internal const int RetentionDays = 35;
    /// <summary>One more than the seven weeks the board shows, for a subscription that resets twice in a week.</summary>
    private const int ExpiredPerSubscription = 8;
    private const string DateFormat = "yyyy-MM-dd";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly string? _root = MorningRoundStore.RootOf(configuration);
    private readonly object _gate = new();

    internal RoundFigureDay? Read(string workspaceId, string projectId, DateOnly date, DateOnly today)
        => _root is null || !Keeps(date, today) ? null : Load(PathFor(Folder(workspaceId, projectId), date));

    /// <summary>
    /// Adds the values to the file of today. A stored value stays, unless the end of a round replaces it. A value
    /// that is not measured now never removes a stored one. Returns the day as stored.
    /// </summary>
    internal RoundFigureDay Record(string workspaceId, string projectId, DateOnly today,
        IReadOnlyDictionary<string, double> values, IReadOnlyList<ExpiredQuota> expired, bool replace)
    {
        if (_root is null) return new(RoundFigureDay.CurrentSchemaVersion, today, values, expired);
        var folder = Folder(workspaceId, projectId);
        lock (_gate)
        {
            var stored = Load(PathFor(folder, today));
            var earlier = stored ?? Newest(folder, today);
            var merged = new SortedDictionary<string, double>(StringComparer.Ordinal);
            foreach (var (key, value) in stored?.Values ?? new Dictionary<string, double>()) merged[key] = value;
            foreach (var (key, value) in values)
                if (replace || !merged.ContainsKey(key)) merged[key] = value;
            var day = new RoundFigureDay(RoundFigureDay.CurrentSchemaVersion, today, merged, Merge(earlier?.ExpiredQuotas ?? [], expired));
            if (stored is not null && Same(stored, day)) return stored;
            DurableFile.WriteAllText(PathFor(folder, today), JsonSerializer.Serialize(day, Json));
            if (stored is null) Prune(folder, today);
            return day;
        }
    }

    /// <summary>A later reading of the same reset replaces the earlier one.</summary>
    internal static IReadOnlyList<ExpiredQuota> Merge(IReadOnlyList<ExpiredQuota> stored, IReadOnlyList<ExpiredQuota> found)
    {
        var merged = stored.Where(old => !found.Any(next => next.Subscription == old.Subscription
            && (next.ResetUtc - old.ResetUtc).Duration() < TimeSpan.FromDays(1))).Concat(found);
        return [.. merged.GroupBy(row => row.Subscription, StringComparer.Ordinal).OrderBy(group => group.Key, StringComparer.Ordinal)
            .SelectMany(group => group.OrderBy(row => row.ResetUtc).TakeLast(ExpiredPerSubscription))];
    }

    private static bool Same(RoundFigureDay a, RoundFigureDay b)
        => a.Values.Count == b.Values.Count && a.Values.All(row => b.Values.TryGetValue(row.Key, out var value) && value.Equals(row.Value))
            && a.ExpiredQuotas.SequenceEqual(b.ExpiredQuotas);

    private RoundFigureDay? Newest(string folder, DateOnly today) => Days(folder)
        .Where(row => row.Date < today && Keeps(row.Date, today)).OrderByDescending(row => row.Date)
        .Select(row => Load(row.Path)).FirstOrDefault(day => day is not null);

    private RoundFigureDay? Load(string path)
    {
        if (!File.Exists(path)) return null;
        try
        {
            return JsonSerializer.Deserialize<RoundFigureDay>(File.ReadAllText(path), Json)
                is { SchemaVersion: RoundFigureDay.CurrentSchemaVersion, Values: not null, ExpiredQuotas: not null } day ? day
                : throw new JsonException("The format is unknown.");
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(exception, "morning-round-figures-unreadable path={Path}", path);
            return null;
        }
    }

    private void Prune(string folder, DateOnly today)
    {
        try
        {
            foreach (var (path, _) in Days(folder).Where(row => row.Date <= today && !Keeps(row.Date, today)).ToArray()) File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The day itself is stored; the first write of the next day tries again.
            logger.LogWarning(exception, "morning-round-figures-prune-failed");
        }
    }

    private static bool Keeps(DateOnly date, DateOnly today) => date > today.AddDays(-RetentionDays);

    private static IEnumerable<(string Path, DateOnly Date)> Days(string folder)
    {
        if (!Directory.Exists(folder)) yield break;
        foreach (var path in Directory.EnumerateFiles(folder, "*.json"))
            if (DateOnly.TryParseExact(Path.GetFileNameWithoutExtension(path), DateFormat, CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var date)) yield return (path, date);
    }

    private static string PathFor(string folder, DateOnly date) =>
        Path.Combine(folder, date.ToString(DateFormat, CultureInfo.InvariantCulture) + ".json");

    private string Folder(string workspaceId, string projectId)
        => Path.Combine(MorningRoundStore.ProjectFolder(_root!, workspaceId, projectId), "figures");
}
