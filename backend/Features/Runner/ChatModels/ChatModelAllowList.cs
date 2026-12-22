using Microsoft.Extensions.Configuration;

namespace AgentStudio.Runner;

/// <summary>
/// One CLI the Orchestrator chat may run (CH-10, decision CH-D4). A model
/// entry ending in <c>*</c> allows every model id with that prefix. An empty
/// <see cref="ThinkingLevels"/> list means the CLI takes no effort choice;
/// its model ids carry the effort themselves.
/// </summary>
public sealed record ChatModelAllowListEntry(
    string CliType, IReadOnlyList<string> Models, IReadOnlyList<string> ThinkingLevels);

/// <summary>
/// Which CLIs, models and efforts the Orchestrator chat may use, read from
/// <c>Orchestrator:ChatModelAllowList</c> and <c>Orchestrator:ChatDefaultModel</c>.
/// Without configuration the built-in list applies: Claude, Codex and agy as
/// decided on 19 December 2026, default <c>claude</c> / <c>claude-opus-5-6</c> / <c>low</c>
/// (Opus 5.6 replaced Opus 5.5 as the default on 21 December 2026).
/// </summary>
public sealed record ChatModelAllowList(IReadOnlyList<ChatModelAllowListEntry> Entries, ChatModelRoute Default)
{
    public const string SectionKey = "Orchestrator:ChatModelAllowList";
    public const string DefaultKey = "Orchestrator:ChatDefaultModel";

    private static readonly string[] StandardEfforts = ["low", "medium", "high"];

    public static ChatModelAllowList Builtin { get; } = new(
        [
            new(CliTypes.Claude,
                [ModelIds.ClaudeOpus56, ModelIds.ClaudeSonnet56, ModelIds.ClaudeOpus55, ModelIds.ClaudeSonnet55,
                    ModelIds.ClaudeHaiku55, ModelIds.ClaudeFable52],
                StandardEfforts),
            new(CliTypes.Codex,
                [ModelIds.Gpt62Sol, ModelIds.Gpt61Sol, ModelIds.Gpt6Astra, ModelIds.Gpt6Luna],
                StandardEfforts),
            new(CliTypes.Gemini,
                ["gemini-4-hydrogen-low", "gemini-4-carbon-low", "gemini-4-neon-low"],
                []),
        ],
        new ChatModelRoute(CliTypes.Claude, ModelIds.ClaudeOpus56, "low"));

    /// <summary>
    /// Studio CLI type for a configured or requested CLI name. Antigravity
    /// runs as the <c>gemini</c> CLI type, so <c>agy</c> names the same entry.
    /// </summary>
    public static string NormalizeCli(string cliType)
    {
        var cli = cliType.Trim().ToLowerInvariant();
        return cli == CliTypes.Agy ? CliTypes.Gemini : cli;
    }

    public ChatModelAllowListEntry? Find(string cliType)
    {
        var cli = NormalizeCli(cliType);
        return Entries.FirstOrDefault(entry => entry.CliType == cli);
    }

    /// <summary>
    /// The configured list, or <see cref="Builtin"/> when the section names no
    /// model. A configured default outside the list falls back to the first
    /// listed model, so the default can never route around the list.
    /// </summary>
    public static ChatModelAllowList FromConfiguration(IConfiguration config)
    {
        var entries = config.GetSection(SectionKey).GetChildren()
            .Select(section => new ChatModelAllowListEntry(
                NormalizeCli(section.Key),
                Values(section.GetSection("Models")),
                Values(section.GetSection("ThinkingLevels")).Select(level => level.ToLowerInvariant()).ToArray()))
            .Where(entry => entry.Models.Count > 0)
            .GroupBy(entry => entry.CliType)
            .Select(group => group.First())
            .ToArray();
        var list = entries.Length == 0 ? Builtin : new ChatModelAllowList(entries, Builtin.Default);
        var configured = config.GetSection(DefaultKey);
        string? cli = configured["CliType"], model = configured["Model"], thinking = configured["ThinkingLevel"];
        var fallback = list with { Default = FirstListed(list) };
        var route = string.IsNullOrWhiteSpace(cli) && string.IsNullOrWhiteSpace(model) && string.IsNullOrWhiteSpace(thinking)
            ? ChatModelPolicy.Resolve(list, list.Default.CliType, list.Default.Model, list.Default.ThinkingLevel).Route
            : ChatModelPolicy.Resolve(fallback, cli, model, thinking).Route;
        return list with { Default = route ?? fallback.Default };
    }

    /// <summary>
    /// The first concretely listed model. A list of prefixes only takes the
    /// CLI's catalogue default when a prefix allows it; configure
    /// <c>Orchestrator:ChatDefaultModel</c> to choose one explicitly.
    /// </summary>
    private static ChatModelRoute FirstListed(ChatModelAllowList list)
    {
        var entry = list.Entries.FirstOrDefault(item => item.Models.Any(model => !model.EndsWith('*')))
            ?? list.Entries[0];
        var catalogueDefault = ModelMetadataRegistry.DefaultForCli(entry.CliType);
        var model = entry.Models.FirstOrDefault(item => !item.EndsWith('*'))
            ?? (catalogueDefault is not null && entry.Models.Any(prefix =>
                catalogueDefault.StartsWith(prefix[..^1], StringComparison.OrdinalIgnoreCase))
                ? catalogueDefault
                : entry.Models[0][..^1]);
        return new ChatModelRoute(entry.CliType, model, entry.ThinkingLevels.FirstOrDefault());
    }

    private static string[] Values(IConfigurationSection section)
        => section.GetChildren()
            .Select(child => child.Value?.Trim())
            .Where(value => !string.IsNullOrEmpty(value))
            .Select(value => value!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
}
