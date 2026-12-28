using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentStudio.Registry;
using AgentStudio.Shared;

namespace AgentStudio.Operator;

/// <summary>Pure rules of the brief: states, verdict, weekly series, totals and size.</summary>
internal static class ProjectBriefRules
{
    internal const int MaxBytes = 58_000;
    internal const int Weeks = 8;
    internal const int NumbersPerStage = 4;

    private static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    internal static string Day(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>Only a target that somebody set and an environment that does not answer can warn.</summary>
    internal static string State(BriefNumberDefinition number, double? value, double? target, bool alarm)
        => alarm ? BriefStates.Warning
            : value is not { } known ? BriefStates.None
            : target is { } wanted && !Reaches(number, known, wanted) ? BriefStates.Warning : BriefStates.Ok;

    internal static string Worst(IEnumerable<string> states)
    {
        var all = states.ToHashSet(StringComparer.Ordinal);
        return all.Contains(BriefStates.Warning) ? BriefStates.Warning
            : all.Contains(BriefStates.Ok) ? BriefStates.Ok : BriefStates.None;
    }

    internal static string Verdict(BriefNumberDefinition number, double? value, double target)
        => value is not { } known ? "not-measured" : Reaches(number, known, target) ? "yes" : "no";

    private static bool Reaches(BriefNumberDefinition number, double value, double target)
        => number.HigherIsBetter ? value >= target : value <= target;

    /// <summary>
    /// The newest value of each of the last eight weeks, oldest first and ending on <paramref name="today"/>.
    /// Weeks before the first value are left out; a gap after it is null.
    /// </summary>
    internal static IReadOnlyList<double?> Series(
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, double>> days, string id, DateOnly today)
    {
        double? Week(int back)
        {
            for (var day = 0; day < 7; day++)
                if (days.TryGetValue(Day(today.AddDays(-7 * back - day)), out var values) && values.TryGetValue(id, out var value))
                    return value;
            return null;
        }
        return Enumerable.Range(0, Weeks).Reverse().Select(Week).SkipWhile(value => value is null).ToArray();
    }

    internal static ProjectBrief Project(ProjectRecord project, ProjectBriefDocument? document, SuccessMeasure? measure)
    {
        // Before the first measurement nothing is known about any stage.
        var unread = document?.Unread ?? BriefStages.Measured;
        var numbers = document?.Numbers ?? [];
        var stages = BriefStages.All.Select(stage => Stage(stage, numbers, document, measure)).ToArray();
        BriefSuccess? success = null;
        if (measure is not null)
        {
            var chosen = numbers.FirstOrDefault(number => number.Id == measure.NumberId);
            if (BriefNumbers.Find(measure.NumberId, chosen?.Environment) is { } definition)
                success = new(definition.Stage, definition.Id, definition.Name, chosen?.Value, definition.Unit,
                    definition.Better, measure.Target, Verdict(definition, chosen?.Value, measure.Target));
        }
        return new(project.Id, project.DisplayName, project.WorkspaceId, success, stages, unread.Count == 0 ? null : unread);
    }

    private static BriefStage Stage(string stage, IReadOnlyList<BriefMeasurement> measured, ProjectBriefDocument? document,
        SuccessMeasure? measure)
    {
        var numbers = measured.Select(item => (Item: item, Definition: BriefNumbers.Find(item.Id, item.Environment)))
            .Where(pair => pair.Definition?.Stage == stage)
            .Select(pair =>
            {
                var (item, definition) = (pair.Item, pair.Definition!);
                var target = measure?.NumberId == item.Id ? measure.Target : (double?)null;
                return new BriefNumber(item.Id, definition.Name, item.Value, definition.Unit, target, definition.Better,
                    State(definition, item.Value, target, item.Alarm), definition.Means, definition.How,
                    Series(document!.Days, item.Id, DateOnly.FromDateTime(document.MeasuredAtUtc.UtcDateTime)));
            }).ToList();
        // Only the incidents of several environments exceed the limit; the chosen number always stays.
        while (numbers.Count > NumbersPerStage)
            numbers.RemoveAt(numbers.FindLastIndex(number => number.Id != measure?.NumberId));
        var state = Worst(numbers.Select(number => number.State));
        return new(stage, state, state == BriefStates.None ? [] : numbers);
    }

    /// <summary>One value per stage: cards and versions add up, the share of answers is the mean of the projects.</summary>
    internal static IReadOnlyList<BriefTotal> Totals(IReadOnlyList<ProjectBrief> projects) => BriefStages.All.Select(stage =>
    {
        var id = stage switch
        {
            BriefStages.Build => BriefNumbers.FinishedCards,
            BriefStages.Release => BriefNumbers.Versions,
            BriefStages.Run => BriefNumbers.Answers,
            _ => null,
        };
        if (BriefNumbers.Find(id) is not { } definition) return new BriefTotal(stage, null, null, null);
        var values = projects.SelectMany(project => project.Stages).Where(item => item.Id == stage)
            .SelectMany(item => item.Numbers).Where(number => number.Id == id).Select(number => number.Value)
            .OfType<double>().ToArray();
        return new(stage, definition.Name, values.Length == 0 ? null
            : definition.Unit == BriefNumbers.Percent ? Math.Round(values.Average(), 2) : values.Sum(), definition.Unit);
    }).ToArray();

    /// <summary>
    /// The answer in at most <see cref="MaxBytes"/>: it leaves out the series first, then the sentences,
    /// then the numbers that neither warn nor measure success. A project and its states always stay.
    /// </summary>
    internal static byte[] Write(ProjectBriefResponse response)
    {
        (string? Name, Func<ProjectBrief, BriefNumber, BriefNumber?> Keep)[] steps =
        [
            (null, (_, number) => number),
            ("series", (_, number) => number with { Series = null }),
            ("how", (_, number) => number with { Series = null, How = null }),
            ("means", (_, number) => number with { Series = null, How = null, Means = null }),
            ("numbers", (project, number) => number.State == BriefStates.Warning || project.Success?.Id == number.Id
                ? number with { Series = null, How = null, Means = null } : null),
        ];
        byte[] bytes = [];
        foreach (var (name, keep) in steps)
        {
            bytes = JsonSerializer.SerializeToUtf8Bytes(response with
            {
                Shortened = name,
                Projects = response.Projects.Select(project => project with
                {
                    Stages = project.Stages.Select(stage => stage with
                    {
                        Numbers = stage.Numbers.Select(number => keep(project, number)).OfType<BriefNumber>().ToArray(),
                    }).ToArray(),
                }).ToArray(),
            }, Wire);
            if (bytes.Length <= MaxBytes) break;
        }
        return bytes;
    }
}
