using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentStudio.TaskServer.Contracts;

namespace AgentRunner;

internal sealed class OneShotUsageCapture(string cli)
{
    private readonly Dictionary<string, OneShotResponseUsage> responses = new(StringComparer.Ordinal);

    private OneShotTurnCoverage? turn;

    internal (OneShotTurnCoverage? Turn, IReadOnlyList<OneShotResponseUsage> Responses) Snapshot()
    {
        lock (responses) return (turn, responses.Values.ToArray());
    }

    internal bool ReadLine(ReadOnlyMemory<byte> line)
    {
        try
        {
            using var json = JsonDocument.Parse(line);
            var frame = json.RootElement;
            var type = Text(frame, "type");
            if ((cli == "claude" && type == "result") || (cli == "codex" && type is "turn.completed" or "turn.failed"))
            {
                if (frame.TryGetProperty("usage", out var total) && total.ValueKind == JsonValueKind.Object)
                {
                    lock (responses) turn = ReadTurn(frame, total);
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

            var alias = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"anthropic-message-v1:{id}")));
            var writes = Count(usage, "cache_creation_input_tokens");
            string? policy = null;
            if (writes is > 0 && usage.TryGetProperty("cache_creation", out var creation) &&
                Count(creation, "ephemeral_5m_input_tokens") is { } shortWrite &&
                Count(creation, "ephemeral_1h_input_tokens") is { } longWrite)
                policy = (shortWrite, longWrite) == (writes.Value, 0L) ? "5m"
                    : (shortWrite, longWrite) == (0L, writes.Value) ? "1h" : null;

            var tier = Text(usage, "service_tier");
            if (tier is not ("standard" or "priority" or "batch")) tier = null;
            var response = new OneShotResponseUsage(alias, Model(message), Count(usage, "input_tokens"),
                Count(usage, "cache_read_input_tokens"), writes, Count(usage, "output_tokens"),
                ServiceTier: tier, CacheWritePolicy: policy);
            lock (responses)
            {
                if (responses.TryGetValue(alias, out var previous) ? previous == response : responses.Count >= 200)
                    return false;
                responses[alias] = response;
                return true;
            }
        }
        catch (JsonException)
        {
            // Diagnostics on stdout are outside the response protocol.
            return false;
        }
    }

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
