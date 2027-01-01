using System.Globalization;
using System.Text.Json;
using AgentStudio.Infrastructure.Persistence;

namespace AgentStudio.Projects;

internal sealed record DailyRunStamp(long Bytes, long Written);
internal sealed record DailyUseDocument(DailyRunStamp? Input, DailyUseRow[] Rows);

/// <summary>One atomic replacement covers the entire day, including the input revision it reflects.
/// Only the worker publishes updates. Readers see immutable snapshots of completed writes.</summary>
internal sealed class DailyUseStore(string root, IAtomicJsonFileWriter writer)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly object _gate = new();
    private Dictionary<DateOnly, DailyUseDocument>? _days;

    internal IReadOnlyDictionary<DateOnly, DailyUseDocument> Snapshot()
    {
        lock (_gate)
        {
            if (_days is not null) return _days;
            var loaded = new Dictionary<DateOnly, DailyUseDocument>();
            if (Directory.Exists(root))
            {
                foreach (var path in Directory.EnumerateFiles(root, "*.json"))
                {
                    if (!DateOnly.TryParseExact(Path.GetFileNameWithoutExtension(path), "yyyy-MM-dd",
                            CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)) continue;
                    loaded[day] = JsonSerializer.Deserialize<DailyUseDocument>(File.ReadAllBytes(path), Json)
                        ?? throw new JsonException($"Empty daily use record for {day}.");
                }
            }
            return _days = loaded;
        }
    }

    internal void Save(DateOnly day, DailyUseDocument document)
    {
        var path = Path.Combine(root, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".json");
        writer.WriteJson(path, document, Json);
        lock (_gate)
        {
            if (_days is not null) _days = new(_days) { [day] = document };
        }
    }
}

internal sealed record DailyUseResponse(DateOnly Since, DateOnly Until, DailyUseMachine[] Machines, DailyUseRow[] Days);

internal static class DailyUseEndpoint
{
    internal static IResult Read(DailyUseStore daily, DateTimeOffset now, string? machine, string? kind, string? period)
    {
        var until = DateOnly.FromDateTime(now.UtcDateTime);
        if (kind is not (null or RunTimeAttemptKinds.Coding or RunTimeAttemptKinds.Review))
            return Results.BadRequest(new { error = "Use kind coding or review." });
        var days = daily.Snapshot();
        var since = period switch
        {
            null or "30d" => until.AddDays(-30),
            "90d" => until.AddDays(-90),
            "1y" => until.AddYears(-1),
            "all" => days.Keys.DefaultIfEmpty(until).Min(),
            _ => (DateOnly?)null,
        };
        if (since is null)
            return Results.BadRequest(new { error = "Use period 30d, 90d, 1y or all." });
        var rows = days.Where(pair => pair.Key >= since && pair.Key < until).OrderBy(pair => pair.Key)
            .SelectMany(pair => pair.Value.Rows).ToArray();
        var machines = rows.Reverse().Select(row => row.Machine).DistinctBy(m => m.Id).OrderBy(m => m.Name).ToArray();
        var selected = rows.Where(row => machine is null || row.Machine.Id == machine)
            .Select(row => kind is null ? row : row with { Runs = row.Runs.Where(r => r.Kind == kind).ToArray() }).ToArray();
        return Results.Ok(new DailyUseResponse(since.Value, until, machines, selected));
    }
}
