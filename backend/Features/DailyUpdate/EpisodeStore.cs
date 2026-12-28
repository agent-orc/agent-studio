using System.Globalization;
using System.Text.Json;

namespace AgentStudio.DailyUpdate;

/// <summary>When the episodes are written, as local wall time <c>HH:mm</c>.</summary>
internal sealed record DailyUpdateSettings(int SchemaVersion, TimeOnly Time)
{
    internal const int CurrentSchemaVersion = 1;
    internal static readonly TimeOnly DefaultTime = new(6, 45);
}

/// <summary>
/// The episodes of the last week and the time they are written, under <c>.metadata/daily-update/</c> of the
/// installation task repository: one file per local day and <c>settings.json</c>. The files are runtime state;
/// workspace commits exclude them.
/// </summary>
internal sealed class EpisodeStore(IConfiguration configuration, ILogger<EpisodeStore> logger)
{
    /// <summary>An episode is kept for this many local days, its own day included.</summary>
    internal const int RetentionDays = 7;
    private const string DateFormat = "yyyy-MM-dd";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly string? _root = configuration["TaskRepository"] is { Length: > 0 } repository
        ? Path.Combine(repository, ".metadata", "daily-update") : null;

    internal bool Available => _root is not null;

    internal bool Has(DateOnly date) => _root is not null && File.Exists(PathOf(date));

    /// <summary>The kept days, the newest first. An unreadable file costs its own day only.</summary>
    internal IReadOnlyList<EpisodeDay> Days(DateOnly today) => [.. Files().Where(date => date > today.AddDays(-RetentionDays))
        .OrderDescending().Select(Load).OfType<EpisodeDay>()];

    /// <summary>Stores a day and deletes the expired ones.</summary>
    internal void Write(EpisodeDay day)
    {
        if (_root is null) throw new InvalidOperationException("The daily update requires the installation task repository.");
        DurableFile.WriteAllText(PathOf(day.Date), JsonSerializer.Serialize(day, Json));
        foreach (var expired in Files().Where(date => date <= day.Date.AddDays(-RetentionDays)).ToArray())
        {
            try { File.Delete(PathOf(expired)); }
            // The next day tries again; an expired day is never read.
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(exception, "daily-update-delete-failed date={Date}", expired);
            }
        }
    }

    /// <exception cref="InvalidDataException">The stored settings cannot be read.</exception>
    internal DailyUpdateSettings Settings()
    {
        if (_root is null || !File.Exists(SettingsPath)) return new(DailyUpdateSettings.CurrentSchemaVersion, DailyUpdateSettings.DefaultTime);
        try
        {
            return JsonSerializer.Deserialize<DailyUpdateSettings>(File.ReadAllText(SettingsPath), Json)
                is { SchemaVersion: DailyUpdateSettings.CurrentSchemaVersion } settings
                ? settings : throw new InvalidDataException("The settings of the daily update have an unknown format.");
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("The settings of the daily update are not valid JSON.", exception);
        }
    }

    internal void SetTime(TimeOnly time)
    {
        if (_root is null) throw new InvalidOperationException("The daily update requires the installation task repository.");
        DurableFile.WriteAllText(SettingsPath, JsonSerializer.Serialize(new DailyUpdateSettings(DailyUpdateSettings.CurrentSchemaVersion, time), Json));
    }

    private string SettingsPath => Path.Combine(_root!, "settings.json");

    private string PathOf(DateOnly date) => Path.Combine(_root!, date.ToString(DateFormat, CultureInfo.InvariantCulture) + ".json");

    private IEnumerable<DateOnly> Files() => _root is null || !Directory.Exists(_root) ? []
        : Directory.EnumerateFiles(_root, "*.json").Select(path => DateOnly.TryParseExact(Path.GetFileNameWithoutExtension(path), DateFormat,
            CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : (DateOnly?)null).OfType<DateOnly>();

    private EpisodeDay? Load(DateOnly date)
    {
        try
        {
            if (JsonSerializer.Deserialize<EpisodeDay>(File.ReadAllText(PathOf(date)), Json)
                is { SchemaVersion: EpisodeDay.CurrentSchemaVersion, Projects.Count: > 0, Episodes: not null } day && day.Date == date) return day;
            logger.LogWarning("daily-update-unreadable date={Date}", date);
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(exception, "daily-update-unreadable date={Date}", date);
        }
        return null;
    }
}
