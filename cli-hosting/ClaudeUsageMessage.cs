using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentStudio.CliHosting;

/// <summary>Reads the account usage that Claude Code prints with <c>--output-format stream-json</c>.</summary>
public static class ClaudeUsageMessage
{
    private static readonly Regex Version = new(@"^\d+\.\d+\.\d+", RegexOptions.Compiled);

    /// <summary>
    /// The quota windows of the last <c>rate_limit_event</c> line that has
    /// <c>unifiedWindows</c>, or an empty list when the output has no such line.
    /// </summary>
    public static IReadOnlyList<SubscriptionQuotaWindow> Read(string stdout)
    {
        IReadOnlyList<SubscriptionQuotaWindow> windows = [];
        foreach (var document in Messages(stdout, "rate_limit_event"))
        {
            using (document)
            {
                if (Property(document.RootElement, "rate_limit_info") is not { } info
                    || Property(info, "unifiedWindows", "unified_windows") is not { ValueKind: JsonValueKind.Object } unified)
                    continue;
                windows = new[]
                {
                    Window(unified, "five_hour", "Current session (5h)"),
                    Window(unified, "seven_day", "Weekly (all models)"),
                }.OfType<SubscriptionQuotaWindow>().ToArray();
            }
        }
        return windows;
    }

    /// <summary>The CLI version from the <c>init</c> line of the same output.</summary>
    public static string? ReadCliVersion(string stdout)
    {
        foreach (var document in Messages(stdout, "system"))
        {
            using (document)
            {
                if (Property(document.RootElement, "claude_code_version") is { ValueKind: JsonValueKind.String } value
                    && Version.Match(value.GetString()!) is { Success: true } match)
                    return match.Value;
            }
        }
        return null;
    }

    private static SubscriptionQuotaWindow? Window(JsonElement unified, string key, string label)
    {
        if (Property(unified, key) is not { } window
            || Property(window, "utilization") is not { ValueKind: JsonValueKind.Number } used
            || !used.TryGetDecimal(out var utilization)) return null;
        // Decimal keeps 0.29 at 29 percent; binary floating point would round it down to 28.
        var percent = decimal.Floor(Math.Clamp(utilization, 0m, 1m) * 100m);
        return new(label, (double)percent, ResetAt(window));
    }

    private static DateTime? ResetAt(JsonElement window)
        => Property(window, "resetsAt", "resets_at") is { ValueKind: JsonValueKind.Number } value
            && value.TryGetInt64(out var seconds)
            && seconds >= 0 && seconds <= DateTimeOffset.MaxValue.ToUnixTimeSeconds()
                ? DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime : null;

    private static IEnumerable<JsonDocument> Messages(string stdout, string type)
    {
        foreach (var line in stdout.Split('\n'))
        {
            if (!line.Contains(type, StringComparison.Ordinal)) continue;
            JsonDocument document;
            try { document = JsonDocument.Parse(line); }
            catch (JsonException) { continue; }
            if (Property(document.RootElement, "type") is { ValueKind: JsonValueKind.String } value
                && value.ValueEquals(type)) yield return document;
            else document.Dispose();
        }
    }

    private static JsonElement? Property(JsonElement owner, params ReadOnlySpan<string> names)
    {
        if (owner.ValueKind != JsonValueKind.Object) return null;
        foreach (var name in names)
            if (owner.TryGetProperty(name, out var value)) return value;
        return null;
    }
}
