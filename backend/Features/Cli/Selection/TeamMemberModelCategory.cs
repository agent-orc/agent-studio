using AgentStudio.TaskServer.Contracts;
using AgentStudio.Tokens;
using TokenEconomy;

namespace AgentStudio.Cli;

/// <summary>Catalogue facts for category-based role routing.</summary>
public static class TeamMemberModelCategory
{
    internal const string Default = nameof(CapabilityTier.Balanced);
    internal const string DefaultThinking = "medium";
    private static readonly ModelRoutingKnowledgeBase Knowledge = ModelRoutingKnowledgeBase.Default;

    public static IReadOnlyList<string> Categories { get; } =
        Array.AsReadOnly(Enum.GetNames<CapabilityTier>());

    public static bool IsValid(string? category) => Categories.Contains(category, StringComparer.Ordinal);

    internal static IEnumerable<TeamMemberModelCandidate> Rank(string category, string thinking,
        DateTime now, ITokenPricing? pricing, string? preferredProvider)
        => Knowledge.Models
            .Where(model => model.CapabilityTier.ToString() == category && !model.TestOnly
                && model.RoutingStatus == ModelRoutingStatus.Selectable
                && model.CanonicalId != CodexRoutingPolicy.StandardModel
                && model.SupportedThinkingLevels.Contains(thinking, StringComparer.Ordinal))
            .Select(model => (Cli: ModelEquivalenceCatalog.NormalizeCli(model.CliId),
                Model: model.CanonicalId, PriceId: model.PriceCatalogId))
            .Concat(CurrentCodexRoutes(category, thinking))
            .Distinct()
            .Select(model =>
            {
                var releaseDate = TokenEconomyPriceProvider.FindListing(model.PriceId)?.ReleaseDate;
                var price = pricing?.Estimate(model.PriceId, 0, 0, 0, 0, now).PriceBasis;
                return new TeamMemberModelCandidate(
                    new(model.Cli, model.Model, thinking),
                    releaseDate, price is null ? null : price.InputPerMillion + price.OutputPerMillion);
            })
            .Where(candidate => candidate.PricePerMillion is not null)
            .OrderByDescending(candidate => candidate.ReleaseDate)
            .ThenBy(candidate => candidate.PricePerMillion)
            .ThenByDescending(candidate => candidate.Route.CliType == preferredProvider)
            .ThenBy(candidate => candidate.Route.Model, StringComparer.Ordinal);

    // TokenEconomy 0.6.0 puts both GPT-6.2 models in Frontier. Studio uses Sol
    // for Balanced and Astra for Frontier, including Codex's full thinking ladder.
    private static IEnumerable<(string Cli, string Model, string PriceId)> CurrentCodexRoutes(
        string category, string thinking)
    {
        if (!CodexRoutingPolicy.ThinkingLevels.Contains(thinking)) yield break;
        var model = category switch
        {
            nameof(CapabilityTier.Balanced) => CodexRoutingPolicy.StandardModel,
            nameof(CapabilityTier.Frontier) => CodexRoutingPolicy.StrongModel,
            _ => null,
        };
        if (model is not null) yield return (CliTypes.Codex, model, model);
    }
}

internal sealed record TeamMemberModelCandidate(SelectionRoute Route, DateOnly? ReleaseDate, decimal? PricePerMillion);

/// <summary>Selection evidence stored with a team member claim and shown in routing previews.</summary>
public sealed record TeamMemberRouteEvidence(
    string Category, DateOnly? ReleaseDate, decimal? PricePerMillion, string Reason);
