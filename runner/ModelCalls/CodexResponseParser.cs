using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentStudio.TaskServer.Contracts;

namespace AgentRunner;

internal sealed record CodexFileCursor(long Offset = 0, string? Anchor = null, string? Thread = null,
    string? Turn = null, string? Model = null, string? Level = null, bool Prose = false,
    string? ToolKind = null, string[]? RecentStatus = null, bool Baseline = false);

internal static partial class CodexResponseParser
{
    internal static CodexFileCursor Read(JsonElement frame, CodexFileCursor cursor, CodexCallLaunch launch,
        long position, long sequence, out CodexCallEvent? call, out bool rejected)
    {
        call = null;
        rejected = false;
        var payload = Property(frame, "payload");
        var type = Text(frame, "type");
        if (type != "token_usage_record" && type != "turn_context" && type != "response_item" &&
            !(type == "event_msg" && Text(payload, "type") == "task_started"))
            return cursor;

        if (!DateTimeOffset.TryParse(Text(frame, "timestamp"), System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal, out var timestamp))
        {
            rejected = true;
            return cursor;
        }
        var at = timestamp.ToUnixTimeMilliseconds();
        if (at < launch.StartedAtMs) return cursor;
        if (Text(payload, "thread_id") is { } thread && ThreadId(thread) != cursor.Thread)
        {
            rejected = true;
            return cursor;
        }

        if (type == "turn_context" || type == "event_msg")
        {
            var turn = ThreadId(Text(payload, "turn_id"));
            if (turn is null) return cursor;
            if (type == "event_msg")
                return cursor with { Turn = turn, Model = null, Level = null, Prose = false, ToolKind = null, RecentStatus = null };
            var model = Text(payload, "model");
            var level = Text(payload, "effort");
            return cursor with
            {
                Turn = turn,
                Model = model is { Length: <= 64 } && ModelId().IsMatch(model) ? model : null,
                Level = level is "none" or "minimal" or "low" or "medium" or "high" or "xhigh" ? level : null,
            };
        }

        if (type == "response_item")
        {
            var kind = Text(payload, "type");
            if (kind == "message" && Text(payload, "role") == "assistant")
                return cursor with { Prose = true };
            if (kind is "function_call" or "custom_tool_call")
                return ClassifyTool(payload, cursor);
            return cursor;
        }

        var next = cursor with { Prose = false, ToolKind = null };
        var usage = Property(payload, "usage");
        if (usage.ValueKind != JsonValueKind.Object)
        {
            rejected = true;
            return next;
        }
        var prompt = Counter(usage, "input_tokens", ref rejected);
        var cached = Counter(usage, "cached_input_tokens", ref rejected);
        var output = Counter(usage, "output_tokens", ref rejected);
        var reasoning = Counter(usage, "reasoning_output_tokens", ref rejected);
        if (cached > prompt || reasoning > output) rejected = true;
        // Codex reports this counter without establishing how it relates to
        // input or which retention tariff applies.
        var cacheWrite = Counter(usage, "cache_write_input_tokens", ref rejected);
        if (rejected) return next;

        var response = Text(payload, "response_id");
        var alias = response is { Length: <= 133 } && ResponseId().IsMatch(response)
            ? Hash($"codex-response-v1:{response}") : null;
        if (response is not null && alias is null) rejected = true;
        if (rejected) return next;

        var sameTurn = cursor.Turn is not null && ThreadId(Text(payload, "turn_id")) == cursor.Turn;
        var (kindLabel, reason) = sameTurn && (cursor.Prose || cursor.ToolKind is "work")
            ? ("work", "work-item")
            : sameTurn && cursor.ToolKind is "wait" ? ("wait", "wait-operation")
            : sameTurn && cursor.ToolKind is "status" ? ("status", "repeated-status")
            : ("unknown", "ambiguous");
        var session = Hash($"codex-thread-v1:{cursor.Thread}");
        var key = alias ?? Hash(FormattableString.Invariant(
            $"codex-position-v1:{session}:{position}:{Hash(frame.GetRawText())}"));
        call = new(sequence, key, alias, session, at, kindLabel, reason, sameTurn ? cursor.Model : null,
            sameTurn ? cursor.Level : null, prompt, cached, output, reasoning,
            PricingFacts: cacheWrite is > 0 and { } written
                ? new ModelCallPricingFacts(CacheWrite: new ModelCallCacheWrite(written, null, null))
                : null);
        return next;
    }

    private static CodexFileCursor ClassifyTool(JsonElement tool, CodexFileCursor cursor)
    {
        var name = Text(tool, "name");
        var input = Text(tool, "input") ?? Text(tool, "arguments") ?? "";
        var status = Array.Empty<string>();
        var kind = "work";
        if (name is "wait" or "sleep" or "wait_agent" && !input.Contains("terminate", StringComparison.Ordinal))
            kind = "wait";
        else if (name == "write_stdin" && EmptyInput(input))
            kind = "wait";
        else if (name == "exec" && input.Length <= 16_384)
        {
            var names = CodeTool().Matches(input).Select(m => m.Groups[1].Value).ToArray();
            if (names is { Length: 1 } && names[0] == "write_stdin" && EmptyChars().IsMatch(input)
                && CodeSingleCall().IsMatch(input))
                kind = "wait";
            else if (names is { Length: 1 } && names[0] == "exec_command" && CodeSingleCall().IsMatch(input)
                && LiteralCommand().Match(input) is { Success: true } command)
                status = StatusTargets(command.Groups[2].Value);
        }
        else if (name is "exec_command" or "shell_command")
        {
            try
            {
                using var arguments = JsonDocument.Parse(input);
                status = StatusTargets(Text(arguments.RootElement, "cmd") ?? Text(arguments.RootElement, "command") ?? "");
            }
            catch (JsonException) { }
        }

        if (status.Length > 0 && status.Any((cursor.RecentStatus ?? []).Contains))
            kind = "status";
        var history = (cursor.RecentStatus ?? []).Concat(status).TakeLast(12).ToArray();
        var combined = cursor.ToolKind switch
        {
            null => kind,
            "work" => "work",
            _ when kind == "work" => "work",
            "status" => "status",
            _ => kind,
        };
        return cursor with { ToolKind = combined, RecentStatus = history };
    }

    // AGT-4375 classifies repeated read-only probes after the first observation.
    // Match the documented subset without evaluating shell or tool code.
    private static string[] StatusTargets(string command)
    {
        var parts = command.Split(['|', ';', '&', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0 || parts.Any(part => !StatusCommand().IsMatch(part))) return [];
        return parts.Where(part => !part.StartsWith("date", StringComparison.Ordinal))
            .Select(part => Hash("codex-status-target-v1:" + part)).ToArray();
    }

    private static bool EmptyInput(string input)
    {
        try
        {
            using var args = JsonDocument.Parse(input);
            return Text(args.RootElement, "chars") == "";
        }
        catch (JsonException) { return false; }
    }

    private static long? Counter(JsonElement usage, string key, ref bool rejected)
    {
        var value = Property(usage, key);
        if (value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number)
            && number is >= 0 and <= 100_000_000) return number;
        rejected = true;
        return null;
    }

    internal static JsonElement Property(JsonElement value, string name)
        => value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var result) ? result : default;

    internal static string? Text(JsonElement value, string key)
        => Property(value, key) is { ValueKind: JsonValueKind.String } text ? text.GetString() : null;

    internal static string? ThreadId(string? value)
        => Guid.TryParseExact(value, "D", out var id) ? id.ToString("D") : null;

    internal static string Hash(string value) => Hash(Encoding.UTF8.GetBytes(value));
    internal static string Hash(ReadOnlySpan<byte> value) => Convert.ToHexStringLower(SHA256.HashData(value));

    [GeneratedRegex(@"\Agpt-[a-z0-9][a-z0-9.-]*\z", RegexOptions.CultureInvariant)]
    private static partial Regex ModelId();
    [GeneratedRegex(@"\Aresp_[a-zA-Z0-9_-]{1,128}\z", RegexOptions.CultureInvariant)]
    private static partial Regex ResponseId();
    [GeneratedRegex(@"\btools\.(\w+)\(", RegexOptions.CultureInvariant)]
    private static partial Regex CodeTool();
    [GeneratedRegex("""\A\s*(?:await\s+|(?:const|let)\s+\w+\s*=\s*await\s+)tools\.\w+\(\{[^\r\n]*\}\);?\s*(?:text\(\w+(?:\.output)?\);?\s*)?\z""",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex CodeSingleCall();
    [GeneratedRegex("""\b["']?chars["']?\s*:\s*(?:""|'')""", RegexOptions.CultureInvariant)]
    private static partial Regex EmptyChars();
    [GeneratedRegex("""\b["']?cmd["']?\s*:\s*(["'`])([^"'\x60\\]+)\1""", RegexOptions.CultureInvariant)]
    private static partial Regex LiteralCommand();
    [GeneratedRegex("""\A(?:(?:ps|pgrep|pstree|jobs|date)(?:\s+[-a-zA-Z0-9_./:=]+)*|(?:tail|head|wc|stat)(?:\s+[-a-zA-Z0-9_./:=]+)*\s+[-a-zA-Z0-9_./]+\.log)\z""",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex StatusCommand();
}
