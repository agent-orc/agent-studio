using System.Text.Json;

namespace AgentStudio.Cli;

/// <summary>
/// Renders Codex <c>codex exec --json</c> JSONL frames into the SAME marker-line
/// vocabulary <see cref="ClaudeOutputRenderer"/> emits, so the frontend
/// activity-log <c>classifyAction</c> buckets a Codex run identically to a Claude
/// run. Before this existed Codex had no <c>TransformReadLine</c> override and raw
/// JSONL leaked into the Activity Log unfiltered.
///
/// <para>
/// <b>Deliberate marker equivalences (AC#3, frame-level, not byte-level).</b>
/// Codex's frame catalogue differs from Claude's, so the marker TEXT differs, but
/// each maps to a verb <c>classifyAction</c> already understands:
/// </para>
/// <list type="bullet">
///   <item><c>thread.started</c> / <c>session_meta</c> -&gt; <c>● Session {id}</c>
///   (Claude emits <c>● Session init {id}</c>; both classify as the session marker).</item>
///   <item><c>item.completed</c> agent_message -&gt; model text, multi-line split
///   (identical to Claude's assistant text path).</item>
///   <item>command items -&gt; <c>● Run {cmd}</c> (reuses Claude's Bash verb).</item>
///   <item>file_change -&gt; <c>● Edit {path}</c>; web_search -&gt; <c>● Search web {q}</c>;
///   update_plan -&gt; <c>● Todo update</c> (reuse Claude's verbs verbatim).</item>
///   <item><c>turn.completed</c> -&gt; <c>● Turn completed (tokens: N)</c>
///   (Codex analogue of Claude's <c>● Result (success)</c>).</item>
///   <item><c>turn.failed</c> -&gt; <c>● Turn failed: {reason}</c> on stderr.</item>
/// </list>
///
/// <para>
/// Pure and stateless like its typed-event twin
/// <see cref="Adapters.CodexEventAdapter"/> - no session-id capture here. Codex
/// session capture reads the RAW line in the driver's <c>MapLineToRunEvents</c>
/// hook, never the rendered marker, so the thread-id payload is not lost to the
/// <c>● Session</c> rewrite.
/// </para>
/// </summary>
public sealed class CodexOutputRenderer : ICliOutputRenderer
{
    private const string ToolRouterDiagnosticPrefix = "codex_core::tools::router: error=Exit code:";

    public IEnumerable<CliOutputLine> Render(CliOutputLine raw)
    {
        // codex-cli duplicates every non-zero command result on stderr as an
        // internal router diagnostic. The authoritative command_execution
        // item.completed frame follows with the command, captured output and
        // exit_code, so projecting this line creates a second, malformed tool
        // event ("expected: tool-result") between otherwise valid tool frames.
        // Suppress only the exact Codex router prefix; genuine stderr remains
        // visible and the completed item still renders as a failed Run marker.
        if (raw.Stream == "stderr" && IsToolRouterExitDiagnostic(raw.Text))
        {
            yield break;
        }

        // Other stderr (and non-JSON stdout) passes through unchanged.
        if (raw.Stream != "stdout" || string.IsNullOrWhiteSpace(raw.Text) || raw.Text[0] != '{')
        {
            yield return raw;
            yield break;
        }

        JsonDocument? doc = null;
        try { doc = JsonDocument.Parse(raw.Text); }
        catch (Exception __ex) { SilentCatch.Note(__ex, "CodexOutputRenderer: swallow; handled below"); /* swallow; handled below */ }

        if (doc == null)
        {
            yield return raw;
            yield break;
        }

        using var _ = doc;
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            yield return raw;
            yield break;
        }

        var type = root.TryGetProperty("type", out var t) ? t.GetString() : null;
        switch (type)
        {
            case "thread.started":
            {
                var id = root.TryGetProperty("thread_id", out var tid) ? tid.GetString() : null;
                yield return raw with { Text = $"● Session {id}".TrimEnd() };
                yield break;
            }
            case "session_meta":
            {
                yield return raw with { Text = $"● Session {SessionMetaId(root)}".TrimEnd() };
                yield break;
            }
            case "turn.started":
                // No visible marker; the first item frame carries the signal.
                yield break;
            case "turn.completed":
            {
                long tokens = 0;
                if (root.TryGetProperty("usage", out var u) && u.ValueKind == JsonValueKind.Object)
                {
                    var input  = u.TryGetProperty("input_tokens",  out var i) && i.TryGetInt64(out var iv) ? iv : 0;
                    var output = u.TryGetProperty("output_tokens", out var o) && o.TryGetInt64(out var ov) ? ov : 0;
                    tokens = input + output;
                    yield return raw with { Text = $"● Turn completed (tokens: {tokens})" };
                }
                else
                {
                    yield return raw with { Text = "● Turn completed" };
                }
                yield break;
            }
            case "turn.failed":
            {
                var reason = root.TryGetProperty("error", out var e)
                          && e.ValueKind == JsonValueKind.Object
                          && e.TryGetProperty("message", out var m)
                    ? (m.GetString() ?? "error")
                    : "error";
                yield return raw with { Text = $"● Turn failed: {CliMarkerFormat.TrimSingleLine(reason)}", Stream = "stderr" };
                yield break;
            }
            case "item.started":
                // todo_list is a living item: retain its raw transport frame
                // for Trace while the dedicated plan projection renders it as
                // one in-place checklist. Other started items are suppressed
                // because item.completed renders the same item.
                if (IsTodoList(root)) yield return raw;
                yield break;
            case "item.updated":
                // todo_list snapshots remain in the raw buffer for Trace and
                // are removed from readable projections by their dedicated
                // living checklist. Unknown updated items stay compact.
                yield return IsTodoList(root)
                    ? raw
                    : raw with { Text = "● Item updated" };
                yield break;
            case "item.completed":
            {
                foreach (var line in RenderItem(raw, root))
                    yield return line;
                yield break;
            }
            default:
                // Catch-all: surface the frame type as a marker. Never leak raw
                // JSON into the activity log - that would break the marker
                // classifier downstream. New Codex frame types should still get
                // an explicit case above when they carry useful info.
                yield return raw with { Text = $"● {type ?? "frame"}" };
                yield break;
        }
    }

    private static bool IsToolRouterExitDiagnostic(string text)
    {
        var trimmed = text.TrimStart();
        if (trimmed.StartsWith(ToolRouterDiagnosticPrefix, StringComparison.Ordinal)) return true;

        // Current codex-cli prefixes tracing diagnostics with an RFC3339
        // timestamp and level. Keep that wrapper part of the contract instead
        // of using Contains(), which could hide command-owned stderr that only
        // quotes the diagnostic text.
        var marker = trimmed.IndexOf(" ERROR ", StringComparison.Ordinal);
        return marker >= 0
            && trimmed.AsSpan(marker + " ERROR ".Length)
                .StartsWith(ToolRouterDiagnosticPrefix, StringComparison.Ordinal);
    }

    private static IEnumerable<CliOutputLine> RenderItem(CliOutputLine raw, JsonElement root)
    {
        var item = ReadItem(root)!;
        switch (item.Kind)
        {
            case CodexItemKinds.AgentMessage:
                // Multi-line model text: split so the parser groups it as
                // continuation lines on the same MESSAGES group (mirrors Claude).
                foreach (var line in CliMarkerFormat.SplitLines(item.Text ?? ""))
                    yield return raw with { Text = line };
                yield break;
            case CodexItemKinds.Reasoning:
                // Skip Codex reasoning blocks in the visible buffer - the
                // marker-line twin of Claude's suppressed "thinking" parts.
                yield break;
            case CodexItemKinds.Plan when item.ItemType is "update_plan" or "todo":
                // The typed PlanUpdated event owns the readable checklist.
                // Suppress the legacy marker so repeated snapshots do not add
                // one Activity row per update. Raw bytes remain in RunLogStore.
                yield break;
            case CodexItemKinds.Command or CodexItemKinds.Read or CodexItemKinds.Search
                or CodexItemKinds.FileChange or CodexItemKinds.WebSearch:
                yield return raw with
                {
                    Text = $"● {item.Label}".TrimEnd(),
                    Stream = item.Failed ? "stderr" : raw.Stream
                };
                yield break;
            default:
                yield return raw with { Text = $"● {item.ItemType ?? "item"}" };
                yield break;
        }
    }

    /// <summary>
    /// The one Codex item mapping. Activity-log markers (<see cref="Render"/>)
    /// and the streamed chat step events both read it, so a Codex frame gets
    /// the same kind and label wherever it is shown. Returns null for frames
    /// that are not <c>item.started</c>, <c>item.updated</c> or
    /// <c>item.completed</c>.
    /// </summary>
    public static CodexItem? ReadItem(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return null;
        var phase = (root.TryGetProperty("type", out var t) ? t.GetString() : null) switch
        {
            "item.started" => "started",
            "item.updated" => "updated",
            "item.completed" => "completed",
            _ => null,
        };
        if (phase is null) return null;
        if (!root.TryGetProperty("item", out var item) || item.ValueKind != JsonValueKind.Object)
            return new CodexItem(phase, null, null, CodexItemKinds.Other, "item", "item", null, false);

        return ReadItem(item, phase);
    }

    internal static CodexItem ReadItem(JsonElement item, string phase)
    {
        var id = item.TryGetProperty("id", out var idElement) && idElement.ValueKind == JsonValueKind.String
            ? idElement.GetString()
            : null;
        var itemType = item.TryGetProperty("type", out var ity) ? ity.GetString() : null;
        switch (itemType)
        {
            case "agentMessage":
            case "agent_message":
                return new CodexItem(phase, id, itemType, CodexItemKinds.AgentMessage, "Answer", "Answer",
                    ItemString(item, "text"), false);
            case "reasoning":
                return new CodexItem(phase, id, itemType, CodexItemKinds.Reasoning, "Reasoning", "Reasoning",
                    ItemString(item, "text"), false);
            case "commandExecution":
            case "command_execution":
            case "command_call":
            case "local_shell_call":
            {
                var command = ItemString(item, "command");
                var failed = (item.TryGetProperty("exit_code", out var ec) || item.TryGetProperty("exitCode", out ec))
                             && ec.ValueKind == JsonValueKind.Number
                             && ec.TryGetInt64(out var code) && code != 0;
                failed |= ItemString(item, "status") is "failed" or "declined";
                var label = $"Run {CliMarkerFormat.TrimSingleLine(command)}".TrimEnd();
                var (kind, stepLabel) = CommandStep(command);
                return new CodexItem(phase, id, itemType, kind, label, stepLabel, null, failed);
            }
            case "fileChange":
            case "file_change":
            {
                var label = $"Edit {FileChangePath(item)}".TrimEnd();
                return new CodexItem(phase, id, itemType, CodexItemKinds.FileChange, label, label, null, false);
            }
            case "webSearch":
            case "web_search":
            {
                var label = $"Search web {ItemString(item, "query")}".TrimEnd();
                return new CodexItem(phase, id, itemType, CodexItemKinds.WebSearch, label, label, null, false);
            }
            case "mcpToolCall":
            case "mcp_tool_call":
            {
                var tool = string.Join('.', new[] { ItemString(item, "server"), ItemString(item, "tool") }
                    .Where(part => part.Length > 0));
                var failed = item.TryGetProperty("error", out var error)
                             && error.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined);
                return new CodexItem(phase, id, itemType, CodexItemKinds.ToolCall, itemType,
                    $"Tool {tool}".TrimEnd(), null, failed);
            }
            case "plan":
            case "update_plan":
            case "todo":
            case "todo_list":
                return new CodexItem(phase, id, itemType, CodexItemKinds.Plan, itemType, "Plan update", null, false);
            case "error":
                return new CodexItem(phase, id, itemType, CodexItemKinds.Error, itemType,
                    $"Error {CliMarkerFormat.TrimSingleLine(ItemString(item, "message"), StepLabelLength)}".TrimEnd(),
                    null, true);
            case null:
                return new CodexItem(phase, id, null, CodexItemKinds.Other, "item", "item", null, false);
            default:
                return new CodexItem(phase, id, itemType, CodexItemKinds.Other, itemType, itemType, null, false);
        }
    }

    private const int StepLabelLength = 120;
    private static readonly string[] ShellWrappers = ["bash", "sh", "zsh"];
    private static readonly HashSet<string> ReadCommands = new(StringComparer.Ordinal)
        { "cat", "sed", "head", "tail", "nl", "less", "more", "bat", "Get-Content" };
    private static readonly HashSet<string> SearchCommands = new(StringComparer.Ordinal)
        { "rg", "grep", "find", "fd", "ls", "tree", "Select-String", "Get-ChildItem" };

    /// <summary>
    /// Codex reports file reads and searches as shell commands. Classify the
    /// unwrapped command by its program so a chat step can say "Read" or
    /// "Search" instead of repeating the shell wrapper.
    /// </summary>
    private static (string Kind, string Label) CommandStep(string command)
    {
        var inner = UnwrapShell(command);
        var words = inner.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var program = words.Length == 0 ? "" : Path.GetFileName(words[0]);
        if (ReadCommands.Contains(program))
        {
            var target = words.Skip(1).LastOrDefault(word => !word.StartsWith('-'))?.Trim('\'', '"');
            if (!string.IsNullOrEmpty(target))
                return (CodexItemKinds.Read, $"Read {CliMarkerFormat.TrimSingleLine(target, StepLabelLength)}");
        }
        if (SearchCommands.Contains(program))
            return (CodexItemKinds.Search, $"Search {CliMarkerFormat.TrimSingleLine(inner, StepLabelLength)}");
        return (CodexItemKinds.Command, $"Run {CliMarkerFormat.TrimSingleLine(inner, StepLabelLength)}".TrimEnd());
    }

    private static string UnwrapShell(string command)
    {
        var text = command.Trim();
        foreach (var shell in ShellWrappers)
        {
            foreach (var prefix in new[] { $"/bin/{shell} -lc ", $"/bin/{shell} -c ", $"/usr/bin/{shell} -lc ",
                         $"/usr/bin/{shell} -c ", $"{shell} -lc ", $"{shell} -c " })
            {
                if (!text.StartsWith(prefix, StringComparison.Ordinal)) continue;
                var inner = text[prefix.Length..].Trim();
                if (inner.Length >= 2 && (inner[0] == '"' || inner[0] == '\'') && inner[^1] == inner[0])
                    inner = inner[1..^1];
                return inner;
            }
        }
        return text;
    }

    private static bool IsTodoList(JsonElement root)
        => root.TryGetProperty("item", out var item)
           && item.ValueKind == JsonValueKind.Object
           && item.TryGetProperty("type", out var itemType)
           && string.Equals(itemType.GetString(), "todo_list", StringComparison.Ordinal);

    /// <summary>
    /// Read a string-ish item field: a plain string, the first string in an
    /// array, or a number/other rendered via <c>ToString</c>. Mirrors the
    /// tolerance in <see cref="Adapters.CodexEventAdapter"/>.<c>ClassifyItem</c>.
    /// </summary>
    private static string ItemString(JsonElement item, string key)
    {
        if (!item.TryGetProperty(key, out var v)) return "";
        return v.ValueKind switch
        {
            JsonValueKind.String => v.GetString() ?? "",
            JsonValueKind.Array  => v.EnumerateArray()
                                     .Where(e => e.ValueKind == JsonValueKind.String)
                                     .Select(e => e.GetString() ?? "")
                                     .FirstOrDefault() ?? "",
            JsonValueKind.Null   => "",
            _                    => v.ToString()
        };
    }

    /// <summary>
    /// A <c>file_change</c> item may carry the path under <c>path</c> or
    /// <c>file_path</c>; fall back to the first changed entry's path if present.
    /// </summary>
    private static string FileChangePath(JsonElement item)
    {
        foreach (var key in new[] { "path", "file_path" })
        {
            var s = ItemString(item, key);
            if (!string.IsNullOrEmpty(s)) return s;
        }
        if (item.TryGetProperty("changes", out var ch) && ch.ValueKind == JsonValueKind.Array)
            foreach (var entry in ch.EnumerateArray())
                if (entry.ValueKind == JsonValueKind.Object)
                {
                    var s = ItemString(entry, "path");
                    if (!string.IsNullOrEmpty(s)) return s;
                }
        return "";
    }

    /// <summary>
    /// Legacy <c>session_meta</c> carries the id either at the root
    /// (<c>session_id</c>) or nested under <c>payload.id</c>.
    /// </summary>
    private static string? SessionMetaId(JsonElement root)
    {
        if (root.TryGetProperty("session_id", out var sid) && sid.ValueKind == JsonValueKind.String)
            return sid.GetString();
        if (root.TryGetProperty("payload", out var p) && p.ValueKind == JsonValueKind.Object
            && p.TryGetProperty("id", out var pid) && pid.ValueKind == JsonValueKind.String)
            return pid.GetString();
        return null;
    }
}

/// <summary>Kinds of a Codex item, shared by activity markers and chat step events.</summary>
public static class CodexItemKinds
{
    public const string Command = "command";
    public const string Read = "read";
    public const string Search = "search";
    public const string FileChange = "file_change";
    public const string WebSearch = "web_search";
    public const string ToolCall = "tool_call";
    public const string Reasoning = "reasoning";
    public const string AgentMessage = "agent_message";
    public const string Plan = "plan";
    public const string Error = "error";
    public const string Other = "other";
}

/// <summary>
/// One Codex <c>item.*</c> frame in typed form. <see cref="Label"/> is the
/// activity marker text without the bullet; <see cref="StepLabel"/> is the
/// short label a chat step shows. <see cref="Text"/> carries agent message
/// and reasoning summary text.
/// </summary>
public sealed record CodexItem(
    string Phase,
    string? Id,
    string? ItemType,
    string Kind,
    string Label,
    string StepLabel,
    string? Text,
    bool Failed);
