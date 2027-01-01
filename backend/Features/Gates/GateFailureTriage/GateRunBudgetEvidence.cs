using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentStudio.Gates;

/// <summary>One selected suite that started before the gate-run budget ran out.</summary>
/// <param name="DurationMs">Summed stage time of the suite's commands, or null when the log records none.</param>
public sealed record GateRunBudgetSuite(string Name, long? DurationMs);

/// <summary>
/// What a merge gate stopped by its own gate-run budget covered (AGT-5316):
/// the limit, the time it used, the suites that ran with their duration, and
/// the selected suites that never started. Read from the gate evidence log
/// written by <see cref="IntegrationGateReceipts.Record"/>; every part is
/// optional, so an older log still yields a sentence.
/// </summary>
public sealed partial record GateRunBudgetEvidence(
    long? LimitMs,
    long? ConsumedMs,
    string? Phase,
    IReadOnlyList<GateRunBudgetSuite> SuitesRan,
    IReadOnlyList<string> SuitesNotStarted)
{
    private const string SelectionSection = "--- test-selection.json ---";
    private const string ResourceSection = "--- resource-evidence.json ---";

    public static GateRunBudgetEvidence Read(string log, string reason)
    {
        var budgetLine = log.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n')
            .FirstOrDefault(line => line.StartsWith("budget=gate-run", StringComparison.Ordinal)) ?? string.Empty;
        var limit = Number(HeaderLimit(), budgetLine) ?? Number(ReasonLimit(), reason);
        var consumed = Number(HeaderConsumed(), budgetLine) ?? Number(ReasonConsumed(), reason);
        var phase = Text(HeaderPhase(), budgetLine) ?? Text(ReasonPhase(), reason);

        var (ran, notStarted, commands) = Selection(log);
        var durations = Durations(log);
        var suites = ran.Select(name => new GateRunBudgetSuite(name,
                commands.TryGetValue(name, out var command) && durations.TryGetValue(command, out var ms) ? ms : null))
            .ToArray();
        return new(limit, consumed, phase, suites, notStarted);
    }

    /// <summary>The card sentence: the limit, what ran for how long, and what never started.</summary>
    public string Describe()
    {
        var limit = LimitMs is { } ms ? $"of {Duration(ms)} " : string.Empty;
        var used = ConsumedMs is { } consumed
            ? $" after {Duration(consumed)}{(Phase is null ? string.Empty : $" in the {Phase} phase")}"
            : string.Empty;
        var text = $"The merge gate {GateFailureTriagePolicy.RunBudgetStopSentence} {limit}without a red test{used}.";
        if (SuitesRan.Count == 0 && SuitesNotStarted.Count == 0)
            return text + " The gate log does not record which suites ran.";
        text += SuitesRan.Count == 0
            ? " No selected suite started."
            : " Suites that ran: " + string.Join(", ", SuitesRan.Select(suite =>
                suite.DurationMs is { } duration ? $"{suite.Name} ({Duration(duration)})" : suite.Name)) + ".";
        text += SuitesNotStarted.Count == 0
            ? " Every selected suite started."
            : " Selected but not started: " + string.Join(", ", SuitesNotStarted) + ".";
        return text;
    }

    internal static string Duration(long milliseconds)
    {
        var span = TimeSpan.FromMilliseconds(milliseconds);
        if (span.TotalMinutes >= 1)
        {
            var minutes = (long)span.TotalMinutes;
            return span.Seconds == 0 ? $"{minutes} min" : $"{minutes} min {span.Seconds} s";
        }
        return $"{Math.Max(0, (long)Math.Round(span.TotalSeconds))} s";
    }

    private static (IReadOnlyList<string> Ran, IReadOnlyList<string> NotStarted, IReadOnlyDictionary<string, string> Commands)
        Selection(string log)
    {
        if (Section(log, SelectionSection) is { } json)
        {
            try
            {
                using var document = JsonDocument.Parse(json);
                var root = document.RootElement;
                if (root.ValueKind == JsonValueKind.Object)
                {
                    var selected = Strings(root, "SelectedSuites");
                    var attempted = Strings(root, "AttemptedSuites");
                    var commands = new Dictionary<string, string>(StringComparer.Ordinal);
                    if (root.TryGetProperty("SuiteCommands", out var map) && map.ValueKind == JsonValueKind.Object)
                        foreach (var entry in map.EnumerateObject())
                            if (entry.Value.ValueKind == JsonValueKind.String)
                                commands[entry.Name] = entry.Value.GetString()!;
                    if (selected.Count > 0 || attempted.Count > 0)
                        return (attempted, selected.Except(attempted, StringComparer.Ordinal).ToArray(), commands);
                }
            }
            catch (JsonException ex)
            {
                SilentCatch.Note(ex, "GateRunBudgetEvidence: an unreadable test selection falls back to the summary line");
            }
        }
        var summary = log.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n')
            .FirstOrDefault(line => line.StartsWith("suites-ran=", StringComparison.Ordinal));
        if (summary is null) return ([], [], new Dictionary<string, string>());
        return (Names(SummaryRan(), summary), Names(SummaryNotStarted(), summary), new Dictionary<string, string>());
    }

    private static IReadOnlyDictionary<string, long> Durations(string log)
    {
        var durations = new Dictionary<string, long>(StringComparer.Ordinal);
        if (Section(log, ResourceSection) is not { } json) return durations;
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Array) return durations;
            foreach (var process in document.RootElement.EnumerateArray())
            {
                if (process.ValueKind != JsonValueKind.Object
                    || !process.TryGetProperty("Command", out var command) || command.ValueKind != JsonValueKind.String
                    || !process.TryGetProperty("Stage", out var stage) || stage.ValueKind != JsonValueKind.Object
                    || !stage.TryGetProperty("DurationMs", out var duration) || !duration.TryGetInt64(out var ms))
                    continue;
                durations[command.GetString()!] = durations.GetValueOrDefault(command.GetString()!) + ms;
            }
        }
        catch (JsonException ex)
        {
            SilentCatch.Note(ex, "GateRunBudgetEvidence: unreadable resource evidence leaves the suite durations out");
        }
        return durations;
    }

    private static string? Section(string log, string header)
    {
        var start = log.IndexOf(header, StringComparison.Ordinal);
        if (start < 0) return null;
        start += header.Length;
        var end = log.IndexOf("\n--- ", start, StringComparison.Ordinal);
        return (end < 0 ? log[start..] : log[start..end]).Trim();
    }

    private static IReadOnlyList<string> Strings(JsonElement root, string property)
        => root.TryGetProperty(property, out var values) && values.ValueKind == JsonValueKind.Array
            ? values.EnumerateArray().Where(value => value.ValueKind == JsonValueKind.String)
                .Select(value => value.GetString()!).ToArray()
            : [];

    private static IReadOnlyList<string> Names(Regex pattern, string line)
    {
        var value = Text(pattern, line);
        return value is null or "none" ? [] : value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    private static long? Number(Regex pattern, string text)
        => Text(pattern, text) is { } value && long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number)
            ? number : null;

    private static string? Text(Regex pattern, string text)
    {
        var match = pattern.Match(text);
        return match.Success ? match.Groups["value"].Value : null;
    }

    [GeneratedRegex(@"\blimitMs=(?<value>\d+)")]
    private static partial Regex HeaderLimit();

    [GeneratedRegex(@"\bconsumedMs=(?<value>\d+)")]
    private static partial Regex HeaderConsumed();

    [GeneratedRegex(@"\bphase=(?<value>[A-Za-z0-9_-]+)")]
    private static partial Regex HeaderPhase();

    [GeneratedRegex(@"violated gate-run budget \(limit=(?<value>\d+)ms")]
    private static partial Regex ReasonLimit();

    [GeneratedRegex(@"violated gate-run budget \(limit=\d+ms, consumed=(?<value>\d+)ms")]
    private static partial Regex ReasonConsumed();

    [GeneratedRegex(@"violated gate-run budget \(limit=\d+ms, consumed=\d+ms, phase=(?<value>[A-Za-z0-9_-]+)\)")]
    private static partial Regex ReasonPhase();

    [GeneratedRegex(@"^suites-ran=(?<value>[^;]*);")]
    private static partial Regex SummaryRan();

    [GeneratedRegex(@"suites-selected-but-not-started=(?<value>[^;]*);")]
    private static partial Regex SummaryNotStarted();
}
