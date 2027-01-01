using System.Text.Json;
using CodingAgentRunner.Adapters;

namespace AgentStudio.Cli;

internal sealed class AgyOutputRenderer : ICliOutputRenderer
{
    public IEnumerable<CliOutputLine> Render(CliOutputLine raw)
    {
        if (raw.Stream != "stdout" || string.IsNullOrWhiteSpace(raw.Text) || !raw.Text.TrimStart().StartsWith('{'))
        {
            yield return raw;
            yield break;
        }

        using var doc = ParseFrame(raw.Text);
        if (doc?.RootElement is not { ValueKind: JsonValueKind.Object } root)
        {
            yield return raw;
            yield break;
        }

        // Old output logs still use the conversation JSON format.
        if (!root.TryGetProperty("event", out var eventProperty)
            || eventProperty.ValueKind != JsonValueKind.String)
        {
            foreach (var line in RenderHistoricalLine(raw, root))
                yield return line;
            yield break;
        }

        var kind = eventProperty.GetString()!;
        foreach (var evt in AgyEventAdapter.Map(raw.Text, string.Empty))
        {
            switch (evt)
            {
                case CliRunEvent.SessionStarted session when kind == "init":
                    yield return raw with { Text = $"● Session init {session.SessionId}" };
                    break;
                case CliRunEvent.OutputDelta delta:
                    foreach (var line in CliMarkerFormat.SplitLines(delta.Text))
                        yield return raw with { Text = line };
                    break;
                case CliRunEvent.ToolStarted tool:
                    yield return raw with { Text = FormatToolStart(tool) };
                    break;
                case CliRunEvent.ToolCompleted { IsError: true } tool:
                    yield return raw with { Text = $"  tool_result: error {CliMarkerFormat.TrimSingleLine(tool.FirstLine ?? "")}".TrimEnd() };
                    break;
                case CliRunEvent.TurnCompleted:
                    yield return raw with { Text = "● Result success" };
                    break;
                case CliRunEvent.TurnFailed failure:
                    yield return raw with { Text = $"● Result error {failure.Reason}" };
                    break;
                case CliRunEvent.Interrupt:
                    yield return raw with { Text = "● Result interrupted" };
                    break;
                case CliRunEvent.Unknown when kind is not ("init" or "step_update"):
                    yield return raw with { Text = $"● {CliMarkerFormat.TrimSingleLine(kind)}" };
                    break;
            }
        }
    }

    private static JsonDocument? ParseFrame(string text)
    {
        try { return JsonDocument.Parse(text); }
        catch (JsonException ex)
        {
            SilentCatch.Note(ex, "AgyOutputRenderer: invalid JSON frame");
            return null;
        }
    }

    private static string FormatToolStart(CliRunEvent.ToolStarted tool)
    {
        var verb = tool.ToolName switch
        {
            "read_file" or "view_file" => "Read",
            "write_file" or "write_to_file" => "Write",
            "replace" or "replace_file_content" or "multi_replace_file_content" => "Edit",
            "run_shell_command" or "run_command" => "Run",
            "glob" or "find_by_name" or "grep_search" => "Search",
            "web_fetch" or "read_url_content" => "Fetch",
            _ => tool.ToolName,
        };
        return $"● {verb} {CliMarkerFormat.TrimSingleLine(tool.Argument ?? "")}".TrimEnd();
    }

    private static IEnumerable<CliOutputLine> RenderHistoricalLine(CliOutputLine raw, JsonElement root)
    {
        var cid = GeminiTryFindConversationId(root);
        if (!string.IsNullOrEmpty(cid))
        {
            yield return raw with { Text = $"● Session init {cid} (gemini-3)".TrimEnd() };
        }

        var type = root.TryGetProperty("type", out var t) ? t.GetString() : null;
        if (type != null)
        {
            switch (type)
            {
                case "message":
                    var role = root.TryGetProperty("role", out var r) ? r.GetString() : null;
                    if (role != "user")
                    {
                        var content = root.TryGetProperty("content", out var c) ? c.GetString() ?? "" : "";
                        if (!string.IsNullOrEmpty(content))
                        {
                            foreach (var line in CliMarkerFormat.SplitLines(content))
                                yield return raw with { Text = line };
                        }
                    }
                    yield break;
                case "tool_call":
                case "tool_use":
                    var name = root.TryGetProperty("tool_name", out var tn) ? tn.GetString() ?? "Tool"
                             : root.TryGetProperty("name",      out var n)  ? n.GetString()  ?? "Tool"
                             : "Tool";
                    var args = root.TryGetProperty("parameters", out var p) ? p
                             : root.TryGetProperty("input",      out var i) ? i
                             : root.TryGetProperty("args",       out var a) ? a : default;
                    yield return raw with { Text = GeminiFormatToolUse(name, args) };
                    yield break;
                case "tool_result":
                    var status = root.TryGetProperty("status", out var st) ? st.GetString() : null;
                    if (status != null && status != "success")
                        yield return raw with { Text = $"  tool_result: {status}" };
                    yield break;
                case "result":
                    var resStatus = root.TryGetProperty("status", out var rest) ? rest.GetString() : "result";
                    yield return raw with { Text = $"● Result {resStatus}" };
                    yield break;
            }
        }

        if (root.TryGetProperty("response", out var resp))
        {
            var text = resp.TryGetProperty("text", out var tx) ? tx.GetString() : null;
            if (text == null && resp.TryGetProperty("content", out var cn)) text = cn.GetString();
            if (text != null)
            {
                foreach (var line in CliMarkerFormat.SplitLines(text))
                    yield return raw with { Text = line };
                yield break;
            }
        }

        yield return raw;
    }

    private static string? GeminiTryFindConversationId(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in element.EnumerateObject())
            {
                if (prop.Value.ValueKind == JsonValueKind.String)
                {
                    if (prop.Name == "conversationId" || prop.Name == "conversation_id")
                    {
                        return prop.Value.GetString();
                    }
                    if (prop.Name == "id" && (element.TryGetProperty("conversationMetadata", out _) || element.TryGetProperty("metadata", out _)))
                    {
                        return prop.Value.GetString();
                    }
                }
                var sub = GeminiTryFindConversationId(prop.Value);
                if (sub != null) return sub;
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var subEl in element.EnumerateArray())
            {
                var sub = GeminiTryFindConversationId(subEl);
                if (sub != null) return sub;
            }
        }
        return null;
    }

    private static string GeminiFormatToolUse(string name, JsonElement input)
    {
        string Get(string key) =>
            input.ValueKind == JsonValueKind.Object && input.TryGetProperty(key, out var v) ? v.ToString() : "";

        return name switch
        {
            "read_file"     or "ReadFile"     => $"● Read {Get("absolute_path")}{Get("path")}".TrimEnd(),
            "write_file"    or "WriteFile"    => $"● Write {Get("absolute_path")}{Get("path")}".TrimEnd(),
            "edit"          or "Edit"
                            or "replace"      => $"● Edit {Get("file_path")}{Get("path")}".TrimEnd(),
            "glob"          or "Glob"         => $"● Search glob {Get("pattern")}".TrimEnd(),
            "search_file_content"
                            or "Grep"         => $"● Search {Get("pattern")}".TrimEnd(),
            "run_shell_command"
                            or "Shell"
                            or "Bash"         => $"● Run {CliMarkerFormat.TrimSingleLine(Get("command"))}".TrimEnd(),
            "web_fetch"     or "WebFetch"     => $"● Fetch {Get("url")}".TrimEnd(),
            "google_web_search"
                            or "WebSearch"    => $"● Search web {Get("query")}".TrimEnd(),
            _                                  => $"● {name}"
        };
    }

}
