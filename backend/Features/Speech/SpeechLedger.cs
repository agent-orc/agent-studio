using System.Globalization;
using System.Text.Json;

namespace AgentStudio.Speech;

/// <summary>The monthly limit and what the sounds of the month cost at list price. The month is the calendar month in UTC.</summary>
internal sealed record SpeechBudget(int SchemaVersion, decimal MonthlyLimitUsd, string Month, decimal UsedUsd)
{
    internal const int CurrentSchemaVersion = 1;
    internal const decimal DefaultLimitUsd = 5;
    internal const decimal HighestLimitUsd = 1_000;
    internal bool Reached => UsedUsd >= MonthlyLimitUsd;
}

/// <summary>
/// The one budget of the workspace in <c>.metadata/speech/budget.json</c>. An unreadable file throws:
/// an unknown amount is never read as zero.
/// </summary>
internal sealed class SpeechLedger(IConfiguration configuration, TimeProvider clock)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly string? _path = SpeechStore.SpeechFolder(configuration) is { } folder ? Path.Combine(folder, "budget.json") : null;
    private readonly object _gate = new();
    private SpeechBudget? _budget;

    /// <exception cref="InvalidDataException">The stored budget cannot be read.</exception>
    internal SpeechBudget Read()
    {
        lock (_gate)
        {
            var month = clock.GetUtcNow().UtcDateTime.ToString("yyyy-MM", CultureInfo.InvariantCulture);
            _budget ??= Load() ?? new(SpeechBudget.CurrentSchemaVersion, SpeechBudget.DefaultLimitUsd, month, 0);
            return _budget.Month == month ? _budget : _budget = _budget with { Month = month, UsedUsd = 0 };
        }
    }

    internal SpeechBudget SetLimit(decimal monthlyLimitUsd)
    {
        lock (_gate)
        {
            var changed = Read() with { MonthlyLimitUsd = monthlyLimitUsd };
            Save(changed);
            return _budget = changed;
        }
    }

    /// <summary>Counts a sound that Google has already spoken. The amount counts in this process even when the write fails.</summary>
    internal void Add(decimal usd)
    {
        lock (_gate)
        {
            var budget = Read();
            _budget = budget with { UsedUsd = budget.UsedUsd + usd };
            Save(_budget);
        }
    }

    private SpeechBudget? Load()
    {
        if (_path is null || !File.Exists(_path)) return null;
        try
        {
            return JsonSerializer.Deserialize<SpeechBudget>(File.ReadAllText(_path), Json)
                is { SchemaVersion: SpeechBudget.CurrentSchemaVersion, Month: not null, MonthlyLimitUsd: >= 0, UsedUsd: >= 0 } budget
                ? budget : throw new InvalidDataException("The speech budget has an unknown format.");
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("The speech budget is not valid JSON.", exception);
        }
    }

    private void Save(SpeechBudget budget)
    {
        if (_path is null) throw new InvalidOperationException("Speech requires the installation task repository.");
        DurableFile.WriteAllText(_path, JsonSerializer.Serialize(budget, Json));
    }
}
