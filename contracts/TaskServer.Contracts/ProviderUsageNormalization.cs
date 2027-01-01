namespace AgentStudio.TaskServer.Contracts;

/// <summary>
/// Canonical token dimensions derived from a provider usage frame.
/// <paramref name="InputTokens"/> is always uncached input after normalization,
/// while <paramref name="ContextInputTokens"/> is the complete input loaded into
/// the model context. <paramref name="CacheWriteTokens"/> is disjoint from
/// <paramref name="InputTokens"/>, as TokenEconomy prices cache writes.
/// </summary>
public readonly record struct NormalizedProviderUsage(
    long InputTokens,
    long CacheReadTokens,
    long ContextInputTokens,
    bool InputIncludesCached,
    long CacheWriteTokens = 0);

/// <summary>
/// Shared provider-boundary normalization used by both Studio and the remote
/// runner. OpenAI reports cached input as a subset of <c>input_tokens</c>.
/// Codex's <c>cache_write_input_tokens</c> are part of the same prompt, as the
/// model-call pricing reads them (fresh input = prompt - cached - written).
/// </summary>
public static class ProviderUsageNormalization
{
    public const string OpenAiInputIncludesCachedV1 = "openai-input-includes-cached-v1";

    public static NormalizedProviderUsage OpenAi(long inputTokens, long cachedInputTokens, long cacheWriteTokens = 0)
    {
        var input = Math.Max(0, inputTokens);
        var cached = Math.Max(0, cachedInputTokens);
        var uncached = Math.Max(0, input - cached);
        var written = Math.Clamp(cacheWriteTokens, 0, uncached);
        return new NormalizedProviderUsage(
            InputTokens: uncached - written,
            CacheReadTokens: cached,
            ContextInputTokens: input,
            InputIncludesCached: true,
            CacheWriteTokens: written);
    }

    public static bool IsOpenAiModel(string? model)
    {
        if (string.IsNullOrWhiteSpace(model)) return false;
        var value = model.Trim();
        return value.StartsWith("gpt", StringComparison.OrdinalIgnoreCase)
               || value.StartsWith("o1", StringComparison.OrdinalIgnoreCase)
               || value.StartsWith("o3", StringComparison.OrdinalIgnoreCase)
               || value.StartsWith("o4", StringComparison.OrdinalIgnoreCase)
               || value.StartsWith("codex", StringComparison.OrdinalIgnoreCase)
               || value.StartsWith("openai", StringComparison.OrdinalIgnoreCase);
    }
}
