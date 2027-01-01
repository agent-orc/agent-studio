using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentStudio.Projects;

/// <summary>Attempt facts that do not come from the CLI log.</summary>
public sealed record CodingAttemptFacts(
    string AttemptId,
    string TaskKey,
    string WatchPath,
    DateTime? SessionStartedAt,
    DateTime? SessionFinishedAt,
    string? Host,
    string? Cli,
    string? Model,
    string? ThinkingLevel,
    /// <summary>False when the session never recorded a finish; <see cref="SessionFinishedAt"/> is then the window end.</summary>
    bool SessionClosed = true);

/// <summary>
/// Builds the run-time breakdown of one coding attempt from its
/// <c>cli-output.log</c> lines. Runs once per attempt, at completion or in the
/// backfill; never on a report request. Wall time runs from each
/// <c>[runner] Started &lt;cli&gt; CLI</c> line to the following
/// <c>[runner] CLI exited</c> line. Commands are Codex
/// <c>command_execution</c> items and Claude <c>Bash</c> tool calls; model time
/// is the wall time no command covers.
/// </summary>
public static partial class CodingRunTimeBuilder
{
    /// <summary>Exit codes of a command killed by <c>timeout</c> or a signal (SIGKILL, SIGTERM, wrapper kill).</summary>
    public static readonly IReadOnlySet<int> TimeoutExitCodes = new HashSet<int> { 124, 137, 143, 144 };

    private sealed class OpenCommand
    {
        public required string Text { get; init; }
        public required DateTime Start { get; init; }
        public DateTime? End { get; set; }
        public int? ExitCode { get; set; }
        public bool TimedOut { get; set; }
    }

    public static RunTimeBreakdown Build(
        CodingAttemptFacts facts,
        IEnumerable<(DateTime Timestamp, string Stream, string Text)> lines,
        Func<string?, DateTime, DateTime, (double? Load1, int? Cores)>? load,
        DateTime computedAt)
    {
        var segments = new List<(DateTime Start, DateTime? End)>();
        var commands = new Dictionary<string, OpenCommand>(StringComparer.Ordinal);
        string? cli = null, model = null, thinking = null, outcome = null;
        double? preparation = null, cpuSeconds = null;
        int? cpuQuota = null;
        long? memoryPeak = null;
        string? method = null;
        DateTime? lastLine = null;

        foreach (var (ts, stream, text) in lines)
        {
            lastLine = ts;
            if (string.Equals(stream, "system", StringComparison.OrdinalIgnoreCase))
            {
                if (StartedPattern().Match(text) is { Success: true } started)
                {
                    if (segments.Count > 0 && segments[^1].End is null) segments[^1] = (segments[^1].Start, ts);
                    segments.Add((ts, null));
                    cli = started.Groups["cli"].Value;
                    model = Blank(started.Groups["model"].Value) ?? model;
                    thinking = Blank(started.Groups["thinking"].Value) ?? thinking;
                }
                else if (ExitedPattern().Match(text) is { Success: true } exited)
                {
                    if (segments.Count > 0 && segments[^1].End is null) segments[^1] = (segments[^1].Start, ts);
                    outcome = Blank(exited.Groups["outcome"].Value) ?? outcome;
                }
                else if (PreparePattern().Match(text) is { Success: true } prepare
                         && long.TryParse(prepare.Groups["ms"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ms))
                {
                    preparation = (preparation ?? 0) + ms / 1000.0;
                }
                else if (EnvelopePattern().Match(text) is { Success: true } envelope
                         && string.Equals(envelope.Groups["attempt"].Value, facts.AttemptId, StringComparison.Ordinal))
                {
                    long? peak = null;
                    string? measuredBy = null;
                    foreach (var token in envelope.Groups["fields"].Value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                    {
                        var pair = token.Split('=', 2);
                        if (pair.Length != 2) continue;
                        var value = pair[1];
                        switch (pair[0])
                        {
                            case "cpuSeconds" when double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture,
                                out var cpu) && double.IsFinite(cpu) && cpu > 0:
                                cpuSeconds = cpu;
                                break;
                            case "cpuQuota" when int.TryParse(value.TrimEnd('%'), CultureInfo.InvariantCulture, out var quota):
                                cpuQuota = quota;
                                break;
                            case "memoryPeakBytes" when long.TryParse(value, CultureInfo.InvariantCulture, out var bytes) && bytes > 0:
                                peak = bytes;
                                break;
                            case "memoryPeak":
                                peak ??= PeakBytes(value);
                                break;
                            case "method" when value is "cgroup" or "process-tree":
                                measuredBy = value;
                                break;
                        }
                    }
                    memoryPeak = peak ?? memoryPeak;
                    if (cpuSeconds is not null || memoryPeak is not null) method = measuredBy;
                }
                continue;
            }
            if (!string.Equals(stream, "stdout", StringComparison.OrdinalIgnoreCase)) continue;
            var trimmed = text.AsSpan().TrimStart();
            if (trimmed.Length == 0 || trimmed[0] != '{') continue;
            ReadCommandFrame(text, ts, commands);
        }

        // An attempt without a CLI start line (old or truncated log) falls back
        // to the fenced session window.
        var fromSession = segments.Count == 0 && facts.SessionStartedAt is not null;
        if (fromSession)
            segments.Add((facts.SessionStartedAt!.Value, facts.SessionFinishedAt));
        var finished = fromSession ? facts.SessionClosed && facts.SessionFinishedAt is not null
            : segments.Count > 0 && segments[^1].End is not null;
        var attemptEnd = segments.LastOrDefault().End ?? facts.SessionFinishedAt ?? lastLine ?? segments.LastOrDefault().Start;
        var windows = segments
            .Select(s => (s.Start, End: s.End ?? attemptEnd))
            .Where(s => s.End > s.Start)
            .ToList();
        var killedByRunner = string.Equals(outcome, "Timeout", StringComparison.OrdinalIgnoreCase);

        var spans = new List<RunTimeSpan>();
        var checks = new List<RunTimeCheck>();
        foreach (var command in commands.Values.OrderBy(c => c.Start))
        {
            var end = command.End ?? attemptEnd;
            if (end < command.Start) end = command.Start;
            var classified = RunTimeClassifier.Classify(command.Text);
            spans.Add(new RunTimeSpan(command.Start, end, classified.Category));
            if (!classified.IsCheck) continue;
            var timedOut = command.TimedOut
                           || command.ExitCode is { } code && TimeoutExitCodes.Contains(code)
                           || command.End is null && killedByRunner;
            var observed = load?.Invoke(facts.Host, command.Start, end);
            checks.Add(new RunTimeCheck(classified.Name, classified.Category, command.Start,
                Round((end - command.Start).TotalSeconds), command.ExitCode, timedOut, command.End is not null)
            {
                Load1 = observed?.Load1 is { } l ? Math.Round(l, 2) : null,
                CpuCores = observed?.Cores,
            });
        }

        var categories = RunTimeIntervals.Attribute(windows, spans, RunTimeCategories.Model);
        var clippedCommands = RunTimeIntervals.Clip(spans, RunTimeIntervals.Union(windows));
        return new RunTimeBreakdown
        {
            Kind = RunTimeAttemptKinds.Coding,
            AttemptId = facts.AttemptId,
            TaskKey = facts.TaskKey,
            WatchPath = facts.WatchPath,
            StartedAt = windows.Count > 0 ? windows[0].Start : facts.SessionStartedAt ?? computedAt,
            FinishedAt = finished ? attemptEnd : facts.SessionFinishedAt,
            Finished = finished,
            Host = facts.Host,
            Cli = Blank(cli) ?? facts.Cli,
            Model = model ?? facts.Model,
            ThinkingLevel = thinking ?? facts.ThinkingLevel,
            Outcome = outcome,
            WallSeconds = Round(RunTimeIntervals.UnionSeconds(windows)),
            Categories = categories.ToDictionary(p => p.Key, p => Round(p.Value), StringComparer.Ordinal),
            HasCommandEvents = commands.Count > 0,
            CommandCount = commands.Count,
            CommandUnionSeconds = Round(RunTimeIntervals.UnionSeconds(clippedCommands.Select(s => (s.Start, s.End)))),
            CommandSumSeconds = Round(clippedCommands.Sum(s => s.Seconds)),
            PreparationSeconds = preparation is null ? null : Round(preparation.Value),
            CpuSeconds = cpuSeconds,
            MemoryPeakBytes = memoryPeak,
            MeasurementMethod = method,
            CpuQuotaPercent = cpuQuota,
            Checks = checks,
            ComputedAt = computedAt,
        };
    }

    private static void ReadCommandFrame(string text, DateTime ts, Dictionary<string, OpenCommand> commands)
    {
        JsonDocument document;
        try { document = JsonDocument.Parse(text); }
        catch (JsonException) { return; }
        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("type", out var typeElement)) return;
            var type = typeElement.ValueKind == JsonValueKind.String ? typeElement.GetString() : null;
            switch (type)
            {
                case "item.started" or "item.completed" or "item.updated":
                    ReadCodexItem(root, type, ts, commands);
                    break;
                case "assistant":
                    foreach (var block in ContentBlocks(root))
                    {
                        if (Str(block, "type") != "tool_use" || Str(block, "name") != "Bash") continue;
                        var id = Str(block, "id");
                        if (id is null || commands.ContainsKey(id)) continue;
                        var command = block.TryGetProperty("input", out var input) ? Str(input, "command") : null;
                        commands[id] = new OpenCommand { Text = command ?? string.Empty, Start = ts };
                    }
                    break;
                case "user":
                    foreach (var block in ContentBlocks(root))
                    {
                        if (Str(block, "type") != "tool_result") continue;
                        var id = Str(block, "tool_use_id");
                        if (id is null || !commands.TryGetValue(id, out var open) || open.End is not null) continue;
                        open.End = ts;
                        var isError = block.TryGetProperty("is_error", out var error) && error.ValueKind == JsonValueKind.True;
                        var content = ResultText(block);
                        open.ExitCode = isError
                            ? ClaudeExitPattern().Match(content) is { Success: true } exit
                                && int.TryParse(exit.Groups["code"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var code)
                                ? code : 1
                            : 0;
                        open.TimedOut = isError && content.Contains("timed out", StringComparison.OrdinalIgnoreCase)
                                        || AgentCheckTimeoutPattern().IsMatch(content);
                    }
                    break;
            }
        }
    }

    private static void ReadCodexItem(JsonElement root, string type, DateTime ts, Dictionary<string, OpenCommand> commands)
    {
        if (!root.TryGetProperty("item", out var item) || item.ValueKind != JsonValueKind.Object) return;
        if (Str(item, "type") != "command_execution") return;
        var id = Str(item, "id");
        if (id is null) return;
        if (!commands.TryGetValue(id, out var open))
        {
            open = new OpenCommand { Text = Str(item, "command") ?? string.Empty, Start = ts };
            commands[id] = open;
        }
        if (type != "item.completed" || open.End is not null) return;
        open.End = ts;
        if (item.TryGetProperty("exit_code", out var exit) && exit.ValueKind == JsonValueKind.Number && exit.TryGetInt32(out var code))
            open.ExitCode = code;
        var output = Str(item, "aggregated_output");
        open.TimedOut = output is not null && AgentCheckTimeoutPattern().IsMatch(output);
    }

    private static IEnumerable<JsonElement> ContentBlocks(JsonElement root)
    {
        if (!root.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object) yield break;
        if (!message.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array) yield break;
        foreach (var block in content.EnumerateArray())
            if (block.ValueKind == JsonValueKind.Object) yield return block;
    }

    private static string ResultText(JsonElement block)
    {
        if (!block.TryGetProperty("content", out var content)) return string.Empty;
        if (content.ValueKind == JsonValueKind.String) return content.GetString() ?? string.Empty;
        if (content.ValueKind != JsonValueKind.Array) return string.Empty;
        return string.Join('\n', content.EnumerateArray()
            .Where(part => part.ValueKind == JsonValueKind.Object)
            .Select(part => Str(part, "text"))
            .OfType<string>());
    }

    private static string? Str(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value)
           && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static long? PeakBytes(string value)
    {
        if (value.Length <= 3) return null;
        var unit = value[^3..] switch { "MiB" => 1L << 20, "GiB" => 1L << 30, _ => 0 };
        return unit > 0 && decimal.TryParse(value.AsSpan(0, value.Length - 3), NumberStyles.AllowDecimalPoint,
                   CultureInfo.InvariantCulture, out var size) && size > 0 && size <= long.MaxValue / unit
            ? (long)Math.Round(size * unit) : null;
    }

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static double Round(double value) => Math.Round(value, 1);

    [GeneratedRegex(@"^\[(?:runner|taskboard)\] Started (?<cli>\S+) CLI \(PID [^)]*\)(?:, model=(?<model>[^,]*))?(?:, thinking(?:Level)?=(?<thinking>\S*))?", RegexOptions.CultureInvariant)]
    private static partial Regex StartedPattern();

    [GeneratedRegex(@"^\[runner\] CLI exited [^;]*;.*?\btypedOutcome=(?<outcome>\S+)", RegexOptions.CultureInvariant)]
    private static partial Regex ExitedPattern();

    [GeneratedRegex(@"project-prepare completed\b.*?\bdurationMs=(?<ms>\d+)", RegexOptions.CultureInvariant)]
    private static partial Regex PreparePattern();

    [GeneratedRegex(@"worker-envelope attempt=(?<attempt>\S+) (?<fields>.*)", RegexOptions.CultureInvariant)]
    private static partial Regex EnvelopePattern();

    [GeneratedRegex(@"^(?:Error: )?Exit code (?<code>\d+)", RegexOptions.CultureInvariant | RegexOptions.Multiline)]
    private static partial Regex ClaudeExitPattern();

    [GeneratedRegex(@"agent-check [a-z][a-z0-9-]*(?: [^|\n]*)? \| TIMEOUT after", RegexOptions.CultureInvariant)]
    private static partial Regex AgentCheckTimeoutPattern();
}
