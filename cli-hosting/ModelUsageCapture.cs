using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.CliHosting;

public sealed class ModelUsageCapture(string cli)
{
    private readonly Dictionary<string, OneShotResponseUsage> responses = new(StringComparer.Ordinal);

    private OneShotTurnCoverage? turn;
    internal bool Truncated { get; private set; }

    public (OneShotTurnCoverage? Turn, IReadOnlyList<OneShotResponseUsage> Responses) Snapshot()
    {
        lock (responses) return (turn, responses.Values.ToArray());
    }

    public bool ReadLine(ReadOnlyMemory<byte> line)
    {
        if (cli is not ("claude" or "codex") || line.Length == 0) return false;
        try
        {
            using var json = JsonDocument.Parse(line);
            var frame = json.RootElement;
            var type = Text(frame, "type");
            if ((cli == "claude" && type == "result") || (cli == "codex" && type is "turn.completed" or "turn.failed"))
            {
                if (frame.TryGetProperty("usage", out var total) && total.ValueKind == JsonValueKind.Object)
                {
                    var receipt = ReadTurn(frame, total);
                    if (receipt is { PromptTokens: null, FreshInput: null, CachedInput: null,
                        CacheWrite: null, Output: null, Reasoning: null }) return false;
                    lock (responses)
                    {
                        if (turn == receipt) return false;
                        turn = receipt;
                    }
                    return true;
                }
                return false;
            }

            if (cli != "claude" || type != "assistant" || !frame.TryGetProperty("message", out var message) ||
                Text(message, "id") is not { Length: > 4 and <= 160 } id ||
                !id.StartsWith("msg_", StringComparison.Ordinal) ||
                !id.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '_' or '-') ||
                !message.TryGetProperty("usage", out var usage) || usage.ValueKind != JsonValueKind.Object)
                return false;

            return AddResponse(ReadClaudeResponse(id, Model(message), usage, singleRequest: false));
        }
        catch (JsonException)
        {
            // Diagnostics on stdout are outside the response protocol.
            return false;
        }
    }

    internal bool AddResponse(OneShotResponseUsage response)
    {
        lock (responses)
        {
            if (responses.TryGetValue(response.Alias, out var previous))
            {
                if (previous == response) return false;
            }
            else if (responses.Count >= CodexCallBatch.MaxEvents)
            {
                if (Truncated) return false;
                Truncated = true;
                return true;
            }
            responses[response.Alias] = response;
            return true;
        }
    }

    private static OneShotResponseUsage ReadClaudeResponse(string id, string? model, JsonElement usage,
        bool singleRequest, long? requestedAt = null)
    {
        var writes = Count(usage, "cache_creation_input_tokens");
        string? policy = null;
        if (writes is > 0 && usage.TryGetProperty("cache_creation", out var creation) &&
            Count(creation, "ephemeral_5m_input_tokens") is { } shortWrite &&
            Count(creation, "ephemeral_1h_input_tokens") is { } longWrite)
            policy = (shortWrite, longWrite) == (writes.Value, 0L) ? "5m"
                : (shortWrite, longWrite) == (0L, writes.Value) ? "1h" : null;

        var tier = Text(usage, "service_tier");
        if (tier is not ("standard" or "priority" or "batch")) tier = null;
        var output = Count(usage, "output_tokens");
        var reasoning = usage.ValueKind == JsonValueKind.Object ? ClaudeOneShotLimits.ReadReasoningTokens(usage) : null;
        return new OneShotResponseUsage(Alias("anthropic-message-v1", id), model, Count(usage, "input_tokens"),
            Count(usage, "cache_read_input_tokens"), writes, output,
            reasoning is >= 0 and <= 100_000_000 && (output is null || reasoning <= output) ? reasoning : null,
            tier, policy, singleRequest, RequestStartedAtMs: requestedAt);
    }

    public static OneShotResponseUsage? ReadSingleResponse(string cli, JsonElement frame, long requestedAt)
    {
        var id = Text(frame, "id");
        var prefix = cli == "claude" ? "msg_" : "resp_";
        if (id is not { Length: > 4 and <= 160 } || !id.StartsWith(prefix, StringComparison.Ordinal) ||
            !id.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '_' or '-')) return null;
        frame.TryGetProperty("usage", out var usage);
        if (cli == "claude") return ReadClaudeResponse(id, Model(frame), usage, singleRequest: true, requestedAt);

        usage = usage.ValueKind == JsonValueKind.Object ? usage : default;
        var prompt = Count(usage, "input_tokens");
        var cache = usage.ValueKind == JsonValueKind.Object && usage.TryGetProperty("input_tokens_details", out var inputDetails)
            ? Count(inputDetails, "cached_tokens") : null;
        if (cache > prompt) cache = null;
        var output = Count(usage, "output_tokens");
        var reasoning = usage.ValueKind == JsonValueKind.Object && usage.TryGetProperty("output_tokens_details", out var outputDetails)
            ? Count(outputDetails, "reasoning_tokens") : null;
        var tier = Text(frame, "service_tier") switch
        {
            "default" => "standard",
            "priority" => "priority",
            "flex" => "flex",
            _ => null,
        };
        return new OneShotResponseUsage(Alias("openai-response-v1", id), Model(frame), prompt - cache, cache, null,
            output, reasoning > output ? null : reasoning, tier, SingleRequest: true, PromptTokens: prompt,
            RequestStartedAtMs: requestedAt);
    }

    private static string Alias(string source, string id) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{source}:{id}")));

    private OneShotTurnCoverage ReadTurn(JsonElement frame, JsonElement usage)
    {
        var input = Count(usage, "input_tokens");
        var output = Count(usage, "output_tokens");
        if (cli == "claude")
        {
            var cached = Count(usage, "cache_read_input_tokens");
            var written = Count(usage, "cache_creation_input_tokens");
            var thought = ClaudeOneShotLimits.ReadReasoningTokens(usage);
            return new(input + cached + written, input, cached, written, output,
                thought is < 0 or > 100_000_000 || thought > output ? null : thought, Model(frame));
        }

        var cache = Count(usage, "cached_input_tokens");
        if (cache > input) cache = null;
        var reasoning = Count(usage, "reasoning_output_tokens");
        if (reasoning is null && usage.TryGetProperty("output_tokens_details", out var details))
            reasoning = Count(details, "reasoning_output_tokens");

        return new(input, input - cache, cache, Count(usage, "cache_write_input_tokens"), output,
            reasoning > output ? null : reasoning, Model(frame));
    }

    private static string? Model(JsonElement frame)
    {
        var model = Text(frame, "model");
        return model is { Length: > 0 and <= 64 } && char.IsAsciiLetterOrDigit(model[0]) &&
            model.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '.' or '-' or '_' or ':') ? model : null;
    }

    private static string? Text(JsonElement node, string key) =>
        node.ValueKind == JsonValueKind.Object && node.TryGetProperty(key, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static long? Count(JsonElement node, string key) =>
        node.ValueKind == JsonValueKind.Object && node.TryGetProperty(key, out var value) &&
        value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var count) &&
        count is >= 0 and <= 100_000_000 ? count : null;
}
