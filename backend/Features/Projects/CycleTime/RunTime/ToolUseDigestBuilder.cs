using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentStudio.TaskServer.Contracts;
using FrameTime = (System.DateTime Time, int Sequence);

namespace AgentStudio.Projects;

/// <summary>
/// Builds the per-attempt tool-use digest (AGT-5769, Dossier
/// <c>docs/tool-use-inspection/</c>, classes G1 to G8) from the same
/// <c>cli-output.log</c> lines <see cref="CodingRunTimeBuilder"/> reads for
/// the run-time breakdown. Shares that builder's frame shapes (Claude
/// <c>assistant</c>/<c>user</c> tool blocks, Codex <c>item.*</c> frames) and
/// its interval math (<see cref="RunTimeIntervals"/>), and adds Claude
/// <c>Read</c>, <c>Grep</c>, <c>Glob</c>, <c>Edit</c>, <c>Write</c> and web
/// tool calls plus Codex <c>function_call</c> items. Every field is a count,
/// a duration or a fingerprint; no call argument or result text is stored,
/// only measured in the pass that builds this digest.
/// </summary>
public static partial class ToolUseDigestBuilder
{
    public const int Version = 2;

    /// <summary>A tool result at or above this size counts as a large output (G6).</summary>
    public const long LargeOutputBytes = 40_000;

    /// <summary>How many later calls count as a retry window after a failure (G2).</summary>
    private const int RetryWindow = 10;

    private sealed class Call
    {
        public required string Id;
        public required string Class;
        public required FrameTime First;
        public FrameTime? Completed;
        public string? Name;
        public string? Argument;
        public string? Path;
        public string? SessionId;
        public FrameTime? FirstEmpty;
        public bool HasTextInput;
        public string Fingerprint = string.Empty;
        public string? CheckFamily;
        public bool IsCheck => CheckFamily is not null;
        public DateTime Start => First.Time;
        public DateTime? End => Completed?.Time;
        public int? ExitCode;
        public bool TimedOut;
        public bool IsError;
        public long? OutputBytes;

        public bool Failed => !TimedOut && (IsError || ExitCode is not null and not 0);
    }

    private enum PollingKind { Status, Tail, Sleep, EmptyWriteStdin }

    private sealed record PollingEvent(string CheckFamily, PollingKind Kind);

    private sealed record Poll(FrameTime At, string? SessionId, PollingKind Kind);

    private sealed record ParsedAttempt(List<Call> Ordered, DateTime AttemptEnd,
        List<(DateTime Start, DateTime? End)> Segments, string? Cli, int FramesSkipped,
        StatusCommandSummary? StatusCommands, IReadOnlyList<ToolUsePolling> Polling, int RedactionsApplied);

    private static ParsedAttempt Parse(CodingAttemptFacts facts,
        IEnumerable<(DateTime Timestamp, string Stream, string Text)> lines, Func<string, string> redact)
    {
        var segments = new List<(DateTime Start, DateTime? End)>();
        var calls = new Dictionary<string, Call>(StringComparer.Ordinal);
        var sequence = 0;
        string? cli = null, outcome = null;
        DateTime? lastLine = null;
        StatusCommandSummary? statusCommands = null;
        var framesSkipped = 0;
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
                }
                else if (ExitedPattern().Match(text) is { Success: true } exited)
                {
                    if (segments.Count > 0 && segments[^1].End is null) segments[^1] = (segments[^1].Start, ts);
                    outcome = exited.Groups["outcome"].Value;
                }
                else if (StatusCommandRunSummary.FromLogLine(text) is { } summary
                         && string.Equals(summary.AttemptId, facts.AttemptId, StringComparison.Ordinal))
                {
                    statusCommands = summary.Commands;
                }
                continue;
            }
            if (!string.Equals(stream, "stdout", StringComparison.OrdinalIgnoreCase)) continue;
            var trimmed = text.AsSpan().TrimStart();
            if (trimmed.Length == 0 || trimmed[0] != '{') continue;

            JsonDocument document;
            try { document = JsonDocument.Parse(text); }
            catch (JsonException) { framesSkipped++; continue; }
            using (document)
            {
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("type", out var typeElement)
                    || typeElement.ValueKind != JsonValueKind.String) { continue; }
                // Log order breaks ties when multiple frames share the same timestamp.
                FrameTime at = (ts, sequence++);
                switch (typeElement.GetString())
                {
                    case "assistant":
                        ReadClaudeToolUse(root, at, calls);
                        break;
                    case "user":
                        ReadClaudeToolResult(root, at, calls);
                        break;
                    case "item.started" or "item.completed" or "item.updated":
                        ReadCodexItem(root, typeElement.GetString()!, at, calls);
                        break;
                }
            }
        }

        var fromSession = segments.Count == 0 && facts.SessionStartedAt is not null;
        if (fromSession) segments.Add((facts.SessionStartedAt!.Value, facts.SessionFinishedAt));
        var attemptEnd = segments.LastOrDefault().End ?? facts.SessionFinishedAt ?? lastLine ?? segments.LastOrDefault().Start;
        var killedByRunner = string.Equals(outcome, "Timeout", StringComparison.OrdinalIgnoreCase);
        // A sparse completion can supply the last missing field of an earlier call.
        var ordered = calls.Values.OrderBy(c => c.First).ToList();
        var (polling, redactionsApplied) = EvaluateCalls(ordered, killedByRunner, redact);
        return new(ordered, attemptEnd, segments, cli, framesSkipped, statusCommands, polling, redactionsApplied);
    }

    /// <summary>Project metadata in memory only. Neither arguments nor output cross this boundary.</summary>
    internal static IReadOnlyList<ToolUseCallDetail> Sequence(CodingAttemptFacts facts,
        IEnumerable<(DateTime Timestamp, string Stream, string Text)> lines, Func<string, string> redact, string fingerprint)
    {
        var calls = Parse(facts, lines, redact).Ordered;
        var match = calls.FindIndex(call => call.Fingerprint == fingerprint);
        if (match < 0) return [];
        const int count = 10;
        var start = Math.Clamp(match - count / 2, 0, Math.Max(0, calls.Count - count));
        return calls.Skip(start).Take(count).Select(call => new ToolUseCallDetail(
            call.Fingerprint, call.Class, call.ExitCode,
            call.End is { } end ? Math.Max(0, (end - call.Start).TotalMilliseconds) : null,
            call.OutputBytes)).ToArray();
    }

    public static ToolUseDigest Build(
        CodingAttemptFacts facts,
        IEnumerable<(DateTime Timestamp, string Stream, string Text)> lines,
        Func<string, string> redact,
        DateTime computedAt)
    {
        var (ordered, attemptEnd, segments, cli, framesSkipped, statusCommands, polling, redactionsApplied) =
            Parse(facts, lines, redact);
        var windows = segments.Select(s => (s.Start, End: s.End ?? attemptEnd)).Where(s => s.End > s.Start).ToList();
        var checks = ordered.Where(c => c.IsCheck).ToArray();
        var families = checks.GroupBy(c => c.CheckFamily!, StringComparer.Ordinal).ToArray();
        double Seconds(IEnumerable<Call> calls)
        {
            var spans = calls.Select(c => new RunTimeSpan(c.Start, c.End ?? attemptEnd, c.Class));
            return Math.Round(RunTimeIntervals.UnionSeconds(RunTimeIntervals.Clip(spans, windows)
                .Select(s => (s.Start, s.End))), 1);
        }
        return new ToolUseDigest
        {
            AttemptId = facts.AttemptId,
            TaskKey = facts.TaskKey,
            WatchPath = facts.WatchPath,
            StartedAt = segments.Count > 0 ? segments[0].Start : facts.SessionStartedAt ?? computedAt,
            Calls = BuildCalls(ordered),
            FailedCalls = BuildFailedCalls(ordered),
            Retries = BuildRetries(ordered),
            RepeatedReads = BuildRepeatedReads(ordered),
            Polling = polling,
            StatusCommands = statusCommands,
            TimeoutReruns = BuildTimeoutReruns(ordered),
            LargeOutputs = BuildLargeOutputs(ordered),
            WallSecondsByClass = BuildWallTime(windows, ordered, attemptEnd),
            Waste = BuildWaste(ordered, attemptEnd),
            MedianOutputBytes = MedianOf(ordered.Where(c => c.OutputBytes is not null).Select(c => (double)c.OutputBytes!.Value).ToList()),
            CheckCalls = checks.Length,
            ChecksByFamily = families.ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal),
            FailedChecksByFamily = families.ToDictionary(g => g.Key, g => g.Count(c => c.Failed), StringComparer.Ordinal),
            CheckSecondsByFamily = families.ToDictionary(g => g.Key, g => Seconds(g), StringComparer.Ordinal),
            CheckWallSeconds = Seconds(checks),
            Coverage = new ToolUseCoverage(cli ?? facts.Cli, Version, framesSkipped, redactionsApplied),
            BuilderVersion = Version,
            ComputedAt = computedAt,
        };
    }

    private static Call Collect(Dictionary<string, Call> calls, string id, string toolClass, FrameTime at)
    {
        if (!calls.TryGetValue(id, out var call))
        {
            call = new Call { Id = id, Class = toolClass, First = at };
            calls.Add(id, call);
        }
        return call;
    }

    // ---- Claude frames ----

    private static void ReadClaudeToolUse(JsonElement root, FrameTime at, Dictionary<string, Call> calls)
    {
        foreach (var block in ContentBlocks(root))
        {
            if (Str(block, "type") != "tool_use") continue;
            var id = Str(block, "id");
            var name = Str(block, "name");
            if (id is null || name is null) continue;
            var input = block.TryGetProperty("input", out var i) && i.ValueKind == JsonValueKind.Object ? i : default;
            var (toolClass, primary, path) = ClassifyClaudeTool(name, input);
            var call = Collect(calls, id, toolClass, at);
            if (call.Completed is not null) continue;
            call.Name ??= name;
            call.Argument ??= primary;
            call.Path ??= path;
        }
    }

    private static void ReadClaudeToolResult(JsonElement root, FrameTime at, Dictionary<string, Call> calls)
    {
        foreach (var block in ContentBlocks(root))
        {
            if (Str(block, "type") != "tool_result") continue;
            var id = Str(block, "tool_use_id");
            if (id is null || !calls.TryGetValue(id, out var call) || call.Completed is not null) continue;
            var isError = block.TryGetProperty("is_error", out var error) && error.ValueKind == JsonValueKind.True;
            var content = ResultText(block);
            var exitCode = isError
                ? ClaudeExitPattern().Match(content) is { Success: true } exit
                    && int.TryParse(exit.Groups["code"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var code)
                    ? code : 1
                : 0;
            var timedOut = isError && content.Contains("timed out", StringComparison.OrdinalIgnoreCase)
                           || AgentCheckTimeoutPattern().IsMatch(content);
            call.Completed = at;
            call.ExitCode = exitCode;
            call.IsError = isError;
            call.TimedOut = timedOut;
            call.OutputBytes = Encoding.UTF8.GetByteCount(content);
        }
    }

    private static (string Class, string? Primary, string? Path) ClassifyClaudeTool(string name, JsonElement input) => name switch
    {
        "Bash" => (ToolUseClasses.Shell, Str(input, "command"), null),
        "Read" => (ToolUseClasses.Read, Str(input, "file_path"), Str(input, "file_path")),
        "Grep" => (ToolUseClasses.Search, Str(input, "pattern"), null),
        "Glob" => (ToolUseClasses.Search, Str(input, "pattern"), null),
        "Edit" or "MultiEdit" or "NotebookEdit" => (ToolUseClasses.Edit, Str(input, "file_path"), Str(input, "file_path")),
        "Write" => (ToolUseClasses.Write, Str(input, "file_path"), Str(input, "file_path")),
        "WebFetch" => (ToolUseClasses.Web, Str(input, "url"), null),
        "WebSearch" => (ToolUseClasses.Web, Str(input, "query"), null),
        _ => (ToolUseClasses.Other, null, null),
    };

    // ---- Codex frames ----

    private static void ReadCodexItem(JsonElement root, string type, FrameTime at, Dictionary<string, Call> calls)
    {
        if (!root.TryGetProperty("item", out var item) || item.ValueKind != JsonValueKind.Object) return;
        var itemType = Str(item, "type");
        var id = Str(item, "id");
        if (id is null || itemType is not ("command_execution" or "function_call")) return;

        var isCommand = itemType == "command_execution";
        var call = Collect(calls, id, isCommand ? ToolUseClasses.Shell : ToolUseClasses.Other, at);
        if (call.Completed is not null) return;

        if (isCommand)
        {
            call.SessionId = SessionId(item) ?? call.SessionId;
            if (string.IsNullOrWhiteSpace(call.Argument)) call.Argument = Str(item, "command");
        }
        else
        {
            call.Name ??= Str(item, "name");
            // Codex uses the function name as both the tool and the primary argument.
            call.Argument = call.Name ?? "function";
            ReadFunctionInput(item, call, at);
        }
        if (item.TryGetProperty("exit_code", out var exit) && exit.ValueKind == JsonValueKind.Number
            && exit.TryGetInt32(out var code))
            call.ExitCode = code;
        if (type != "item.completed") return;

        var output = Str(item, isCommand ? "aggregated_output" : "output") ?? string.Empty;
        call.Completed = at;
        call.IsError = !isCommand && item.TryGetProperty("error", out var err)
            && err.ValueKind is not JsonValueKind.Null and not JsonValueKind.Undefined;
        call.TimedOut = isCommand && AgentCheckTimeoutPattern().IsMatch(output);
        call.OutputBytes = Encoding.UTF8.GetByteCount(output);
    }

    private static string? SessionId(JsonElement item)
        => item.ValueKind == JsonValueKind.Object && item.TryGetProperty("session_id", out var value)
           && value.ValueKind is JsonValueKind.Number or JsonValueKind.String ? value.ToString() : null;

    private static void ReadFunctionInput(JsonElement item, Call call, FrameTime at)
    {
        item.TryGetProperty("arguments", out var arguments);
        if (arguments.ValueKind == JsonValueKind.String)
        {
            try
            {
                using var parsed = JsonDocument.Parse(arguments.GetString()!);
                arguments = parsed.RootElement.Clone();
            }
            catch (JsonException) { arguments = default; }
        }
        call.SessionId ??= SessionId(item) ?? SessionId(arguments);
        var chars = Str(item, "chars") ?? Str(arguments, "chars");
        if (chars == "") call.FirstEmpty ??= at;
        if (chars is { Length: > 0 }) call.HasTextInput = true;
    }

    // ---- Call classification and polling ----

    private static (IReadOnlyList<ToolUsePolling> Polling, int Redactions) EvaluateCalls(
        IReadOnlyList<Call> ordered, bool killedByRunner, Func<string, string> redact)
    {
        var redactions = 0;
        var checks = new List<Call>();
        var polls = new List<Poll>();

        string RedactCounting(string text)
        {
            if (text.Length == 0) return string.Empty;
            var result = redact(text);
            if (!string.Equals(result, text, StringComparison.Ordinal)) redactions++;
            return result;
        }

        foreach (var call in ordered)
        {
            if (call.ExitCode is { } code && CodingRunTimeBuilder.TimeoutExitCodes.Contains(code))
                call.TimedOut = true;
            if (call.Class != ToolUseClasses.Shell)
            {
                var path = call.Path is null ? null : ToolUseFingerprint.NormalizePath(call.Path);
                var name = call.Name ?? "function";
                call.Fingerprint = RedactCounting(ToolUseFingerprint.OfToolCall(name, path ?? call.Argument));
                call.Path = path is null ? null : RedactCounting(path);
                if (name == "write_stdin" && !call.HasTextInput && call.FirstEmpty is { } at)
                    polls.Add(new Poll(at, call.SessionId, PollingKind.EmptyWriteStdin));
                continue;
            }

            if (string.IsNullOrWhiteSpace(call.Argument)) continue;
            call.Fingerprint = RedactCounting(ToolUseFingerprint.Shape(call.Argument));
            var classification = RunTimeClassifier.Classify(call.Argument);
            if (classification.IsCheck)
            {
                call.CheckFamily = classification.Name;
                if (call.End is null && killedByRunner) call.TimedOut = true;
                checks.Add(call);
            }
            var kind = SleepPattern().IsMatch(call.Argument) ? PollingKind.Sleep
                : TailPattern().IsMatch(call.Argument) ? PollingKind.Tail
                : StatusPattern().IsMatch(call.Argument) ? PollingKind.Status
                : (PollingKind?)null;
            if (kind is not null) polls.Add(new Poll(call.First, call.SessionId, kind.Value));
        }
        return (BuildPolling(MatchPolls(checks, polls)), redactions);
    }

    private static IEnumerable<PollingEvent> MatchPolls(IReadOnlyList<Call> checks, IEnumerable<Poll> polls)
    {
        // Sweep the check intervals at each poll's input time. A late session ID
        // identifies the process, but does not move the poll to a later interval.
        var active = new List<Call>();
        var next = 0;
        foreach (var poll in polls.OrderBy(p => p.At))
        {
            while (next < checks.Count && checks[next].First.CompareTo(poll.At) <= 0)
                active.Add(checks[next++]);
            active.RemoveAll(c => c.Completed is { } end && end.CompareTo(poll.At) <= 0);

            // Older frames omit the session. Only a single open check is unambiguous then.
            var check = poll.SessionId is { } session
                ? active.FindLast(c => (c.SessionId ?? c.Id) == session)
                : active.Count == 1 ? active[0] : null;
            yield return new PollingEvent(check?.CheckFamily ?? ToolUsePolling.NoOpenCheck, poll.Kind);
        }
    }

    // ---- G1 to G8 ----

    private static IReadOnlyList<ToolUseCallCount> BuildCalls(IReadOnlyList<Call> calls)
        => ToolUseClasses.All
            .Select(cls => (Class: cls, Items: calls.Where(c => c.Class == cls).ToList()))
            .Where(g => g.Items.Count > 0)
            .Select(g => new ToolUseCallCount(g.Class, g.Items.Count, g.Items.Count(c => c.Failed)))
            .ToList();

    private static IReadOnlyList<ToolUseFailure> BuildFailedCalls(IReadOnlyList<Call> calls)
        => calls.Where(c => c.Failed)
            .GroupBy(c => (c.Fingerprint, c.Class))
            .Select(g => new ToolUseFailure(g.Key.Fingerprint, g.Key.Class, g.Count()))
            .OrderByDescending(f => f.Count).ThenBy(f => f.Fingerprint, StringComparer.Ordinal)
            .ToList();

    private static IReadOnlyList<ToolUseRetry> BuildRetries(IReadOnlyList<Call> calls)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < calls.Count; i++)
        {
            if (!calls[i].Failed) continue;
            var fingerprint = calls[i].Fingerprint;
            for (var j = i + 1; j < calls.Count && j <= i + RetryWindow; j++)
            {
                if (calls[j].Fingerprint != fingerprint) continue;
                counts[fingerprint] = counts.GetValueOrDefault(fingerprint) + 1;
                break;
            }
        }
        return counts.Select(p => new ToolUseRetry(p.Key, p.Value))
            .OrderByDescending(r => r.Count).ThenBy(r => r.Fingerprint, StringComparer.Ordinal).ToList();
    }

    private static IReadOnlyList<ToolUseRepeatedRead> BuildRepeatedReads(IReadOnlyList<Call> calls)
    {
        var streak = new Dictionary<string, int>(StringComparer.Ordinal);
        var max = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var call in calls)
        {
            if (call.Path is not { Length: > 0 } path) continue;
            if (call.Class is ToolUseClasses.Edit or ToolUseClasses.Write) { streak[path] = 0; continue; }
            if (call.Class != ToolUseClasses.Read) continue;
            var next = streak.GetValueOrDefault(path) + 1;
            streak[path] = next;
            if (next > max.GetValueOrDefault(path)) max[path] = next;
        }
        return max.Where(p => p.Value >= 3).Select(p => new ToolUseRepeatedRead(p.Key, p.Value))
            .OrderByDescending(r => r.Count).ThenBy(r => r.Path, StringComparer.Ordinal).ToList();
    }

    private static IReadOnlyList<ToolUsePolling> BuildPolling(IEnumerable<PollingEvent> events)
        => events.GroupBy(e => e.CheckFamily, StringComparer.Ordinal)
            .Select(g => new ToolUsePolling(g.Key,
                g.Count(e => e.Kind == PollingKind.Status), g.Count(e => e.Kind == PollingKind.Tail),
                g.Count(e => e.Kind == PollingKind.Sleep), g.Count(e => e.Kind == PollingKind.EmptyWriteStdin)))
            .OrderBy(p => p.CheckFamily, StringComparer.Ordinal)
            .ToList();

    private static IReadOnlyList<ToolUseTimeoutRerun> BuildTimeoutReruns(IReadOnlyList<Call> calls)
    {
        var result = new Dictionary<string, (int Timeouts, int Reruns)>(StringComparer.Ordinal);
        for (var i = 0; i < calls.Count; i++)
        {
            if (!calls[i].IsCheck || !calls[i].TimedOut || calls[i].CheckFamily is not { } family) continue;
            var entry = result.GetValueOrDefault(family);
            var rerun = calls[i].End is { } end && calls.Skip(i + 1).Any(c => c.CheckFamily == family && c.Start > end);
            result[family] = (entry.Timeouts + 1, entry.Reruns + (rerun ? 1 : 0));
        }
        return result.Select(p => new ToolUseTimeoutRerun(p.Key, p.Value.Timeouts, p.Value.Reruns))
            .OrderByDescending(r => r.Timeouts).ThenBy(r => r.CheckFamily, StringComparer.Ordinal).ToList();
    }

    private static IReadOnlyList<ToolUseLargeOutput> BuildLargeOutputs(IReadOnlyList<Call> calls)
        => calls.Where(c => c.OutputBytes is >= LargeOutputBytes)
            .GroupBy(c => c.Fingerprint, StringComparer.Ordinal)
            .Select(g => new ToolUseLargeOutput(g.Key, g.Count(), g.Sum(c => c.OutputBytes!.Value)))
            .OrderByDescending(o => o.TotalBytes).ToList();

    /// <summary>
    /// A failed call, the retry call that followed it (G2's own match), and a
    /// timed-out check all count as wasted; grouped and summed by fingerprint.
    /// </summary>
    private static IReadOnlyList<ToolUseWaste> BuildWaste(IReadOnlyList<Call> calls, DateTime attemptEnd)
    {
        var wasted = new HashSet<Call>();
        for (var i = 0; i < calls.Count; i++)
        {
            if (!calls[i].Failed) continue;
            wasted.Add(calls[i]);
            for (var j = i + 1; j < calls.Count && j <= i + RetryWindow; j++)
            {
                if (calls[j].Fingerprint != calls[i].Fingerprint) continue;
                wasted.Add(calls[j]);
                break;
            }
        }
        foreach (var call in calls.Where(c => c.IsCheck && c.TimedOut)) wasted.Add(call);
        return wasted.GroupBy(c => (c.Fingerprint, c.Class))
            .Select(g => new ToolUseWaste(g.Key.Fingerprint, g.Key.Class, g.Count(),
                Math.Round(g.Sum(c => Math.Max(0, ((c.End ?? attemptEnd) - c.Start).TotalSeconds)), 1)))
            .OrderByDescending(w => w.WastedSeconds).ThenBy(w => w.Fingerprint, StringComparer.Ordinal)
            .ToList();
    }

    private static double? MedianOf(IReadOnlyList<double> values)
        => values.Count == 0 ? null : Math.Round(CycleTimeStatistics.Median(values.OrderBy(v => v).ToList()), 1);

    private static IReadOnlyDictionary<string, double> BuildWallTime(
        IReadOnlyList<(DateTime Start, DateTime End)> windows, IReadOnlyList<Call> calls, DateTime attemptEnd)
    {
        if (windows.Count == 0) return new Dictionary<string, double>();
        var spans = calls.Select(c =>
        {
            var end = c.End ?? attemptEnd;
            if (end < c.Start) end = c.Start;
            return new RunTimeSpan(c.Start, end, c.Class);
        });
        const string model = "model";
        var attributed = RunTimeIntervals.Attribute(windows, spans, model);
        return attributed.ToDictionary(p => p.Key, p => Math.Round(p.Value, 1), StringComparer.Ordinal);
    }

    // ---- shared helpers ----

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

    [GeneratedRegex(@"^\[(?:runner|taskboard)\] Started (?<cli>\S+) CLI \(PID [^)]*\)", RegexOptions.CultureInvariant)]
    private static partial Regex StartedPattern();

    [GeneratedRegex(@"^\[runner\] CLI exited [^;]*;.*?\btypedOutcome=(?<outcome>\S+)", RegexOptions.CultureInvariant)]
    private static partial Regex ExitedPattern();

    [GeneratedRegex(@"^(?:Error: )?Exit code (?<code>\d+)", RegexOptions.CultureInvariant | RegexOptions.Multiline)]
    private static partial Regex ClaudeExitPattern();

    [GeneratedRegex(@"agent-check [a-z][a-z0-9-]*(?: [^|\n]*)? \| TIMEOUT after", RegexOptions.CultureInvariant)]
    private static partial Regex AgentCheckTimeoutPattern();

    [GeneratedRegex(@"(?:^|[;&|\s])sleep\s+[\d.]+", RegexOptions.CultureInvariant)]
    private static partial Regex SleepPattern();

    [GeneratedRegex(@"\btail\b", RegexOptions.CultureInvariant)]
    private static partial Regex TailPattern();

    [GeneratedRegex(@"\b(?:git\s+status|ps\s+(?:aux|-ef|-p\b)|docker\s+ps|jobs)\b", RegexOptions.CultureInvariant)]
    private static partial Regex StatusPattern();
}
