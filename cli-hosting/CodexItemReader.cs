using System.Text.Json;

namespace AgentStudio.Cli;

public static class CodexItemReader
{
    /// <summary>
    /// Activity-log markers and streamed chat step events both read this
    /// mapping, so a Codex frame gets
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

    public static CodexItem ReadItem(JsonElement item, string phase)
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

    /// <summary>
    /// Read a string-ish item field: a plain string, the first string in an
    /// array, or a number/other rendered via <c>ToString</c>. Mirrors the
    /// tolerance in the CAR Codex event adapter.<c>ClassifyItem</c>.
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
