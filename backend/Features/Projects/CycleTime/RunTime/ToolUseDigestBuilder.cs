using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentStudio.TaskServer.Contracts;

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
    public const int Version = 1;

    /// <summary>A tool result at or above this size counts as a large output (G6).</summary>
    public const long LargeOutputBytes = 40_000;

    /// <summary>How many later calls count as a retry window after a failure (G2).</summary>
    private const int RetryWindow = 10;

    private sealed class Call
    {
        public required string Id;
        public required string Class;
        public required string Fingerprint;
        public string? Path;
        public string? CheckFamily;
        public string? SessionId;
        public bool IsCheck;
        public required DateTime Start;
        public DateTime? End;
        public int? ExitCode;
        public bool TimedOut;
        public bool IsError;
        public long? OutputBytes;

        public bool Failed => !TimedOut && (IsError || ExitCode is not null and not 0);
    }

    private enum PollingKind { Status, Tail, Sleep, EmptyWriteStdin }

    private sealed record PollingEvent(string CheckFamily, PollingKind Kind);

    private delegate bool OpenCall(string id, string name, string toolClass, string? argument, string? path,
        DateTime ts, string? sessionId = null);

    public static ToolUseDigest Build(
        CodingAttemptFacts facts,
        IEnumerable<(DateTime Timestamp, string Stream, string Text)> lines,
        Func<string, string> redact,
        DateTime computedAt)
    {
        var segments = new List<(DateTime Start, DateTime? End)>();
        var openById = new Dictionary<string, Call>(StringComparer.Ordinal);
        var finished = new List<Call>();
        var openChecks = new List<Call>();
        var polling = new List<PollingEvent>();
        string? cli = null, outcome = null;
        DateTime? lastLine = null;
        StatusCommandSummary? statusCommands = null;
        var framesSkipped = 0;
        var redactionsApplied = 0;

        string RedactCounting(string? text)
        {
            if (string.IsNullOrEmpty(text)) return string.Empty;
            var result = redact(text);
            if (!string.Equals(result, text, StringComparison.Ordinal)) redactionsApplied++;
            return result;
        }

        bool Open(string id, string toolName, string toolClass, string? primaryArgument, string? path, DateTime ts,
            string? sessionId = null)
        {
            if (openById.ContainsKey(id)) return false;
            // A shell fingerprint keeps the Do item 3 shape (executable, subcommand, repo-relative
            // paths); a non-shell tool is named, because its argument alone (a path, a pattern) would not say which tool ran.
            var normalizedPath = path is null ? null : ToolUseFingerprint.NormalizePath(path);
            var fingerprint = RedactCounting(toolClass == ToolUseClasses.Shell
                ? ToolUseFingerprint.Shape(primaryArgument)
                : ToolUseFingerprint.OfToolCall(toolName, normalizedPath ?? primaryArgument));
            var isCheck = toolClass == ToolUseClasses.Shell && RunTimeClassifier.Classify(primaryArgument).IsCheck;
            var family = isCheck ? ToolUseFingerprint.CheckFamily(primaryArgument) : null;
            var call = new Call
            {
                Id = id, Class = toolClass, Fingerprint = fingerprint,
                Path = normalizedPath is null ? null : RedactCounting(normalizedPath),
                CheckFamily = family, IsCheck = isCheck, Start = ts, SessionId = sessionId,
            };
            openById[id] = call;
            if (family is not null) openChecks.Add(call);
            DetectPolling(toolClass, primaryArgument, sessionId);
            return true;
        }

        void Close(string id, DateTime ts, int? exitCode, bool isError, bool timedOut, long? outputBytes)
        {
            if (!openById.TryGetValue(id, out var call) || call.End is not null) return;
            call.End = ts;
            call.ExitCode = exitCode;
            call.IsError = isError;
            call.TimedOut = timedOut || exitCode is { } code && CodingRunTimeBuilder.TimeoutExitCodes.Contains(code);
            call.OutputBytes = outputBytes;
            openChecks.RemoveAll(c => c.Id == id);
        }

        void DetectPolling(string toolClass, string? primaryArgument, string? sessionId)
        {
            if (toolClass != ToolUseClasses.Shell || string.IsNullOrWhiteSpace(primaryArgument)) return;
            var kind = SleepPattern().IsMatch(primaryArgument) ? PollingKind.Sleep
                : TailPattern().IsMatch(primaryArgument) ? PollingKind.Tail
                : StatusPattern().IsMatch(primaryArgument) ? PollingKind.Status
                : (PollingKind?)null;
            if (kind is null) return;
            polling.Add(new PollingEvent(WaitedFamily(openChecks, sessionId), kind.Value));
        }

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
                switch (typeElement.GetString())
                {
                    case "assistant":
                        ReadClaudeToolUse(root, ts, Open);
                        break;
                    case "user":
                        ReadClaudeToolResult(root, ts, openById, Close);
                        break;
                    case "item.started" or "item.completed" or "item.updated":
                        ReadCodexItem(root, typeElement.GetString()!, ts, Open, Close, polling, openChecks);
                        break;
                }
            }
        }

        finished.AddRange(openById.Values);
        var fromSession = segments.Count == 0 && facts.SessionStartedAt is not null;
        if (fromSession) segments.Add((facts.SessionStartedAt!.Value, facts.SessionFinishedAt));
        var attemptEnd = segments.LastOrDefault().End ?? facts.SessionFinishedAt ?? lastLine ?? segments.LastOrDefault().Start;
        var killedByRunner = string.Equals(outcome, "Timeout", StringComparison.OrdinalIgnoreCase);
        foreach (var call in finished)
        {
            if (call.End is not null) continue;
            // An open check whose attempt was killed by the runner timeout counts as timed out, like CodingRunTimeBuilder.
            if (call.IsCheck && killedByRunner) call.TimedOut = true;
        }

        var ordered = finished.OrderBy(c => c.Start).ToList();
        var windows = segments.Select(s => (s.Start, End: s.End ?? attemptEnd)).Where(s => s.End > s.Start).ToList();
        var checks = ordered.Where(c => c.IsCheck).Select(c => new RunTimeSpan(c.Start, c.End ?? attemptEnd, c.Class));
        var checkSeconds = RunTimeIntervals.UnionSeconds(RunTimeIntervals.Clip(checks, windows).Select(s => (s.Start, s.End)));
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
            Polling = BuildPolling(polling),
            StatusCommands = statusCommands,
            TimeoutReruns = BuildTimeoutReruns(ordered),
            LargeOutputs = BuildLargeOutputs(ordered),
            WallSecondsByClass = BuildWallTime(windows, ordered, attemptEnd),
            Waste = BuildWaste(ordered, attemptEnd),
            MedianOutputBytes = MedianOf(ordered.Where(c => c.OutputBytes is not null).Select(c => (double)c.OutputBytes!.Value).ToList()),
            CheckCalls = ordered.Count(c => c.IsCheck),
            CheckWallSeconds = Math.Round(checkSeconds, 1),
            Coverage = new ToolUseCoverage(cli ?? facts.Cli, Version, framesSkipped, redactionsApplied),
            BuilderVersion = Version,
            ComputedAt = computedAt,
        };
    }

    // ---- Claude frames ----

    private static void ReadClaudeToolUse(JsonElement root, DateTime ts, OpenCall open)
    {
        foreach (var block in ContentBlocks(root))
        {
            if (Str(block, "type") != "tool_use") continue;
            var id = Str(block, "id");
            var name = Str(block, "name");
            if (id is null || name is null) continue;
            var input = block.TryGetProperty("input", out var i) && i.ValueKind == JsonValueKind.Object ? i : default;
            var (toolClass, primary, path) = ClassifyClaudeTool(name, input);
            open(id, name, toolClass, primary, path, ts);
        }
    }

    private static void ReadClaudeToolResult(JsonElement root, DateTime ts,
        Dictionary<string, Call> open, Action<string, DateTime, int?, bool, bool, long?> close)
    {
        foreach (var block in ContentBlocks(root))
        {
            if (Str(block, "type") != "tool_result") continue;
            var id = Str(block, "tool_use_id");
            if (id is null || !open.ContainsKey(id)) continue;
            var isError = block.TryGetProperty("is_error", out var error) && error.ValueKind == JsonValueKind.True;
            var content = ResultText(block);
            var exitCode = isError
                ? ClaudeExitPattern().Match(content) is { Success: true } exit
                    && int.TryParse(exit.Groups["code"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var code)
                    ? code : 1
                : 0;
            var timedOut = isError && content.Contains("timed out", StringComparison.OrdinalIgnoreCase)
                           || AgentCheckTimeoutPattern().IsMatch(content);
            close(id, ts, exitCode, isError, timedOut, Encoding.UTF8.GetByteCount(content));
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

    private static void ReadCodexItem(JsonElement root, string type, DateTime ts,
        OpenCall open,
        Action<string, DateTime, int?, bool, bool, long?> close,
        List<PollingEvent> polling, List<Call> openChecks)
    {
        if (!root.TryGetProperty("item", out var item) || item.ValueKind != JsonValueKind.Object) return;
        var itemType = Str(item, "type");
        var id = Str(item, "id");
        if (id is null) return;

        if (itemType == "command_execution")
        {
            var command = Str(item, "command");
            var session = SessionId(item);
            if (!open(id, "command_execution", ToolUseClasses.Shell, command, null, ts, session)
                && session is not null && openChecks.Find(c => c.Id == id) is { } check)
                check.SessionId = session;
            if (type == "item.completed")
            {
                var output = Str(item, "aggregated_output") ?? string.Empty;
                var exitCode = item.TryGetProperty("exit_code", out var exit) && exit.ValueKind == JsonValueKind.Number
                    && exit.TryGetInt32(out var code) ? code : (int?)null;
                var timedOut = AgentCheckTimeoutPattern().IsMatch(output);
                close(id, ts, exitCode, exitCode is not null and not 0, timedOut, Encoding.UTF8.GetByteCount(output));
            }
            return;
        }

        if (itemType == "function_call")
        {
            var name = Str(item, "name") ?? "function";
            var isNewCall = open(id, name, ToolUseClasses.Other, name, null, ts);
            // The same call id repeats across item.started, item.updated and item.completed;
            // count its poll only the first time this id is seen, or a started/completed pair
            // for one empty write_stdin call would otherwise count as two polls.
            if (isNewCall && name == "write_stdin" && IsEmptyWriteStdin(item, out var session))
            {
                polling.Add(new PollingEvent(WaitedFamily(openChecks, session), PollingKind.EmptyWriteStdin));
            }
            if (type == "item.completed")
            {
                var output = Str(item, "output") ?? string.Empty;
                var hasError = item.TryGetProperty("error", out var err) && err.ValueKind is not JsonValueKind.Null and not JsonValueKind.Undefined;
                var exitCode = item.TryGetProperty("exit_code", out var exit) && exit.ValueKind == JsonValueKind.Number
                    && exit.TryGetInt32(out var code) ? code : (int?)null;
                close(id, ts, exitCode, hasError || exitCode is not null and not 0, false, Encoding.UTF8.GetByteCount(output));
            }
        }
    }

    private static string WaitedFamily(List<Call> checks, string? session)
    {
        // Older frames omit the session. Only a single open check is unambiguous then.
        var check = session is null
            ? (checks.Count == 1 ? checks[0] : null)
            : checks.FindLast(c => (c.SessionId ?? c.Id) == session);
        return check?.CheckFamily ?? ToolUsePolling.NoOpenCheck;
    }

    private static string? SessionId(JsonElement item)
        => item.ValueKind == JsonValueKind.Object && item.TryGetProperty("session_id", out var value)
           && value.ValueKind is JsonValueKind.Number or JsonValueKind.String ? value.ToString() : null;

    private static bool IsEmptyWriteStdin(JsonElement item, out string? session)
    {
        session = SessionId(item);
        if (!item.TryGetProperty("arguments", out var arguments)) return Str(item, "chars") == "";
        if (arguments.ValueKind == JsonValueKind.String)
        {
            try
            {
                using var parsed = JsonDocument.Parse(arguments.GetString()!);
                arguments = parsed.RootElement.Clone();
            }
            catch (JsonException) { return false; }
        }
        session ??= SessionId(arguments);
        return (Str(item, "chars") ?? Str(arguments, "chars")) == "";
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

    private static IReadOnlyList<ToolUsePolling> BuildPolling(IReadOnlyList<PollingEvent> events)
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
