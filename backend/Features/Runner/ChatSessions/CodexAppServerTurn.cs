using System.Text;
using System.Text.Json;
using AgentStudio.Cli;
using AgentStudio.Orchestrator;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Runner;

/// <summary>Projects notifications for one active turn onto the shared chat stream.</summary>
internal sealed class CodexAppServerTurn(ChatRuntimeTurn turn)
{
    private readonly TaskCompletionSource<JsonElement> _completed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Dictionary<string, Answer> _answers = new(StringComparer.Ordinal);
    private string? _turnId;
    private OrchestratorTokenUsage? _usage;

    internal Task<JsonElement> Completed => _completed.Task;

    internal void Observe(string method, JsonElement payload)
    {
        if (_completed.Task.IsCompleted) return;
        var terminal = method == "turn/completed";
        var id = terminal ? payload.GetProperty("turn").GetProperty("id").GetString() : String(payload, "turnId");
        if (id is null)
        {
            if (method != "turn/started") return;
            id = payload.GetProperty("turn").GetProperty("id").GetString();
        }
        _turnId ??= id;
        if (_turnId != id) return;

        switch (method)
        {
            case "item/agentMessage/delta":
                var itemId = payload.GetProperty("itemId").GetString()!;
                var answer = GetAnswer(itemId);
                var visible = answer.Append(payload.GetProperty("delta").GetString()!);
                if (visible.Length > 0) turn.Stream!.ObserveCodexDelta(itemId, visible);
                break;
            case "item/started":
            case "item/completed":
                var item = CodexOutputRenderer.ReadItem(payload.GetProperty("item"),
                    method == "item/started" ? "started" : "completed");
                if (item.ItemType != "userMessage") turn.Stream!.ObserveCodexItem(item);
                break;
            case "thread/tokenUsage/updated":
                var usage = payload.GetProperty("tokenUsage").GetProperty("last");
                _usage = new OrchestratorTokenUsage
                {
                    Model = turn.Model,
                    ThinkingLevel = turn.ThinkingLevel,
                    CliType = CliTypes.Codex,
                    InputTokens = Count(usage, "inputTokens"),
                    OutputTokens = Count(usage, "outputTokens"),
                    CacheReadTokens = Count(usage, "cachedInputTokens"),
                    CacheCreationTokens = Count(usage, "cacheWriteInputTokens"),
                    ReasoningTokens = Count(usage, "reasoningOutputTokens"),
                    InputIncludesCached = true,
                };
                break;
            case "turn/completed":
                _completed.TrySetResult(payload.GetProperty("turn").Clone());
                break;
        }
    }

    internal OrchestratorDecisionResult Result(JsonElement terminal, string threadId)
    {
        var status = String(terminal, "status");
        var success = status == "completed";
        if (status == "interrupted") turn.Stream!.MarkRuntimeInterrupted();
        var error = terminal.TryGetProperty("error", out var detail) && detail.ValueKind == JsonValueKind.Object
            ? String(detail, "message") : null;
        return new OrchestratorDecisionResult(success, turn.Stream!.PartialText, turn.Model, _usage, null,
            success ? null : error ?? "The Codex app-server turn did not complete.")
        {
            CliType = CliTypes.Codex,
            ProviderThreadId = threadId,
        };
    }

    private Answer GetAnswer(string id)
    {
        if (!_answers.TryGetValue(id, out var answer)) _answers[id] = answer = new Answer();
        return answer;
    }

    private static string? String(JsonElement item, string key)
        => item.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static int Count(JsonElement item, string key)
        => item.TryGetProperty(key, out var value) && value.TryGetInt32(out var count) ? count : 0;

    // Proposals (CH-7) and a question (CH-9) follow the answer. Hold a possible
    // opening fence until it is disambiguated, including when its text arrives
    // across several deltas.
    private sealed class Answer
    {
        private static readonly string[] HiddenFences = ["studio-action", "studio-question"];
        private readonly StringBuilder _linePrefix = new();
        private bool _inText;
        private bool _hide;

        internal string Append(string delta)
        {
            var visible = new StringBuilder();
            foreach (var character in delta)
            {
                if (_hide) break;
                if (_inText)
                {
                    visible.Append(character);
                    if (character == '\n') _inText = false;
                    continue;
                }

                _linePrefix.Append(character);
                var prefix = _linePrefix.ToString().TrimStart(' ', '\t').AsSpan();
                if (prefix.StartsWith("```", StringComparison.Ordinal))
                {
                    prefix = prefix[3..].TrimStart(" \t".AsSpan());
                    if (StartsWithHiddenFence(prefix))
                    {
                        _hide = true;
                        break;
                    }
                    if (MayBecomeHiddenFence(prefix)) continue;
                }
                else if ("```".AsSpan().StartsWith(prefix, StringComparison.Ordinal)) continue;

                visible.Append(_linePrefix);
                _linePrefix.Clear();
                _inText = character != '\n';
            }
            return visible.ToString();
        }

        private static bool StartsWithHiddenFence(ReadOnlySpan<char> prefix)
        {
            foreach (var fence in HiddenFences)
                if (prefix.StartsWith(fence, StringComparison.Ordinal)) return true;
            return false;
        }

        private static bool MayBecomeHiddenFence(ReadOnlySpan<char> prefix)
        {
            foreach (var fence in HiddenFences)
                if (fence.AsSpan().StartsWith(prefix, StringComparison.Ordinal)) return true;
            return false;
        }
    }
}
