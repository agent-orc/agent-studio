namespace AgentStudio.Tests;

/// <summary>
/// The GPT-only chat allow-list (option A of CH-D4) that the chat tests
/// written before CH-10 assume: every <c>gpt-</c> model on Codex, the
/// complete Codex effort ladder, default <c>gpt-6.2-sol</c> / <c>medium</c>.
/// </summary>
internal static class ChatModelTestSettings
{
    internal static readonly IReadOnlyDictionary<string, string?> GptOnly = new Dictionary<string, string?>
    {
        [$"{ChatModelAllowList.SectionKey}:codex:Models:0"] = "gpt-*",
        [$"{ChatModelAllowList.SectionKey}:codex:ThinkingLevels:0"] = "minimal",
        [$"{ChatModelAllowList.SectionKey}:codex:ThinkingLevels:1"] = "low",
        [$"{ChatModelAllowList.SectionKey}:codex:ThinkingLevels:2"] = "medium",
        [$"{ChatModelAllowList.SectionKey}:codex:ThinkingLevels:3"] = "high",
        [$"{ChatModelAllowList.SectionKey}:codex:ThinkingLevels:4"] = "xhigh",
        [$"{ChatModelAllowList.SectionKey}:codex:ThinkingLevels:5"] = "ultra",
        [$"{ChatModelAllowList.DefaultKey}:CliType"] = "codex",
        [$"{ChatModelAllowList.DefaultKey}:Model"] = ModelIds.Gpt62Sol,
        [$"{ChatModelAllowList.DefaultKey}:ThinkingLevel"] = "medium",
    };
}
