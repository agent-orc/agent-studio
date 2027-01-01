using AgentStudio.Cli;
using System.Text.Json;
using CodingAgentRunner.Adapters;
using CodingAgentRunner.Events;

namespace AgentRunner;

/// <summary>Maps live CLI frames and captures their arrival times before network delivery.</summary>
internal sealed class RemoteChatOutputTiming
{
    private readonly Dictionary<string, string> _claudeTools = new(StringComparer.Ordinal);
    private string _messageId = "answer";
    private string? _agyToolId;
    private string? _agyToolLabel;
    private int _nextId;

    public DateTime? FirstEventAt { get; private set; }
    public DateTime? FirstTextAt { get; private set; }

    internal IReadOnlyList<RemoteChatProgressEvent> Observe(string line)
    {
        var at = DateTime.UtcNow;
        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            var type = String(root, "type") ?? String(root, "event");
            if (type is null) return [];
            FirstEventAt ??= at;
            var events = new List<RemoteChatProgressEvent>();
            if (type.StartsWith("item.", StringComparison.Ordinal))
                ObserveCodex(root, type, at, events);
            else if (String(root, "event") is not null)
                ObserveAgy(line, at, events);
            else
                ObserveClaude(root, type, at, events);

            if (events.Any(item => item.Type is "text.delta" or "text.completed"
                    && !string.IsNullOrWhiteSpace(item.Text))
                || type == "result" && root.TryGetProperty("result", out var result)
                    && result.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(result.GetString())
                    && (!root.TryGetProperty("is_error", out var error) || error.ValueKind != JsonValueKind.True)
                || type == "result" && root.TryGetProperty("result", out var agyResult)
                    && String(agyResult, "status") == "SUCCESS" && !string.IsNullOrWhiteSpace(String(agyResult, "response")))
                FirstTextAt ??= at;
            return events;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return [];
        }
    }

    private static void ObserveCodex(JsonElement root, string type, DateTime at, List<RemoteChatProgressEvent> events)
    {
        var item = CodexItemReader.ReadItem(root);
        if (item is null) return;
        var id = item.Id ?? item.ItemType ?? "item";
        if (item.Kind == CodexItemKinds.AgentMessage)
        {
            if (item.Phase == "completed" && !string.IsNullOrWhiteSpace(item.Text))
                events.Add(new("text.completed", at, "Answer", id, Text: item.Text));
            return;
        }
        if (type is "item.started" or "item.completed")
            events.Add(new(type == "item.started" ? "step.started" : "step.completed", at,
                item.StepLabel, id, item.Kind,
                Text: item.Kind == CodexItemKinds.Reasoning ? item.Text : null, Failed: item.Failed));
    }

    private void ObserveClaude(JsonElement root, string type, DateTime at, List<RemoteChatProgressEvent> events)
    {
        if (type == "stream_event" && root.TryGetProperty("event", out var frame))
        {
            switch (String(frame, "type"))
            {
                case "message_start":
                    _messageId = frame.TryGetProperty("message", out var message)
                        ? String(message, "id") ?? $"answer-{++_nextId}" : $"answer-{++_nextId}";
                    break;
                case "content_block_delta" when frame.TryGetProperty("delta", out var delta)
                    && String(delta, "type") == "text_delta" && String(delta, "text") is { Length: > 0 } text:
                    events.Add(new("text.delta", at, "Answer", _messageId, Text: text));
                    break;
                case "content_block_start" when frame.TryGetProperty("content_block", out var block):
                    StartClaudeTool(block, at, events);
                    break;
            }
        }
        else if (type is "assistant" or "user" && root.TryGetProperty("message", out var message)
            && message.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
        {
            // The complete assistant message replaces its partial draft.
            var text = string.Concat(content.EnumerateArray().Where(b => String(b, "type") == "text")
                .Select(b => String(b, "text")));
            if (type == "assistant" && text.Length > 0)
                events.Add(new("text.completed", at, "Answer", String(message, "id") ?? _messageId, Text: text));
            foreach (var block in content.EnumerateArray())
            {
                if (type == "assistant") StartClaudeTool(block, at, events);
                else if (String(block, "type") == "tool_result" && String(block, "tool_use_id") is { } id)
                    events.Add(new("step.completed", at, _claudeTools.GetValueOrDefault(id) ?? "Tool finished", id, "tool_call",
                        Failed: block.TryGetProperty("is_error", out var error) && error.ValueKind == JsonValueKind.True));
            }
        }
    }

    private void StartClaudeTool(JsonElement block, DateTime at, List<RemoteChatProgressEvent> events)
    {
        if (String(block, "type") != "tool_use" || String(block, "id") is not { } id) return;
        var label = String(block, "name") ?? "Tool call";
        if (_claudeTools.TryAdd(id, label))
            events.Add(new("step.started", at, label, id, "tool_call"));
    }

    private void ObserveAgy(string line, DateTime at, List<RemoteChatProgressEvent> events)
    {
        foreach (var evt in AgyEventAdapter.Map(line, string.Empty))
        {
            switch (evt)
            {
                case CliRunEvent.OutputDelta { Text.Length: > 0 } delta:
                    events.Add(new("text.delta", at, "Answer", "answer", Text: delta.Text));
                    break;
                case CliRunEvent.ToolStarted tool:
                    _agyToolId = $"tool-{++_nextId}";
                    _agyToolLabel = tool.ToolName;
                    events.Add(new("step.started", at, _agyToolLabel, _agyToolId, "tool_call"));
                    break;
                case CliRunEvent.ToolCompleted tool:
                    events.Add(new("step.completed", at, _agyToolLabel ?? "Tool finished",
                        _agyToolId ?? $"tool-{++_nextId}", "tool_call", Failed: tool.IsError));
                    _agyToolId = _agyToolLabel = null;
                    break;
            }
        }
    }

    internal static string? String(JsonElement node, string key)
        => node.ValueKind == JsonValueKind.Object && node.TryGetProperty(key, out var value)
            && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
