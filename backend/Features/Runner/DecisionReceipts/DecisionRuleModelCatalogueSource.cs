using AgentStudio.OrchestrationDecisions;
using AgentStudio.TaskServer.Contracts;
using TokenEconomy;

namespace AgentStudio.Runner;

/// <summary>
/// Projects the Token Economy model catalogue for rule validation. A model
/// clears the trusted decision floor when the catalogue rates it frontier and
/// selectable; the configured decision CLI must be the CLI that serves it.
/// </summary>
public static class DecisionRuleModelCatalogueSource
{
    private static readonly IReadOnlyList<DecisionModelOptionV1> Published = ModelRoutingKnowledgeBase.Default.Models
        .SelectMany(model => new[] { model.CanonicalId }.Concat(model.Aliases ?? [])
            .Select(id => new DecisionModelOptionV1(id, NormalizeCli(model.CliId), Trusted(model))))
        .ToArray();

    private static readonly IReadOnlyList<DecisionModelOptionV1> Options = Published
        .Concat(new[] { CodexCliRelease.Gpt62Sol, CodexCliRelease.Gpt62Astra, CodexCliRelease.Gpt63Astra }
            .Select(id => new DecisionModelOptionV1(id, CliTypes.Codex, true)))
        // Until Token Economy lists the Claude 5.6 models (TE-124), each keeps the rating of its 5.5 predecessor.
        .Concat(new[] { (ClaudeCliRelease.Opus56, ClaudeCliRelease.Opus55), (ClaudeCliRelease.Sonnet56, ClaudeCliRelease.Sonnet55) }
            .Select(pair => new DecisionModelOptionV1(pair.Item1, CliTypes.Claude, Published.Any(option =>
                string.Equals(option.Model, pair.Item2, StringComparison.OrdinalIgnoreCase) && option.Trusted))))
        .DistinctBy(option => option.Model, StringComparer.OrdinalIgnoreCase)
        .ToArray();

    public static DecisionRuleModelCatalogue For(IConfiguration configuration)
        => For(DecisionGroundsCollector.Route(configuration).Cli);

    public static DecisionRuleModelCatalogue For(string cli) => new(NormalizeCli(cli), Options);

    private static bool Trusted(ModelRoutingModel model)
        => model.CapabilityTier == CapabilityTier.Frontier
            && string.Equals(model.RoutingStatus.ToString(), "Selectable", StringComparison.OrdinalIgnoreCase)
            && ModelMetadataRegistry.Find(model.CanonicalId)?.Deprecated != true;

    private static string NormalizeCli(string? cli)
        => cli?.Trim().ToLowerInvariant() switch
        {
            "claude-code" or "claude" => CliTypes.Claude,
            "codex" => CliTypes.Codex,
            var value => value ?? string.Empty,
        };
}
