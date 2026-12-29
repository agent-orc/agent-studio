using AgentStudio.Shared;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Runner;

/// <summary>Resolve optional continue fields before a route write can substitute a default.</summary>
internal static class ContinueRoutePolicy
{
    internal static (SelectionRoute? Route, string? Error) Resolve(
        TaskInfo card, string? cliType, string? model, string? thinkingLevel)
    {
        if (string.IsNullOrWhiteSpace(cliType) && string.IsNullOrWhiteSpace(model) && thinkingLevel is null)
            return (null, null);
        if (!string.IsNullOrWhiteSpace(cliType) && !CliTypes.IsValid(cliType))
            return (null, "Unknown CLI type.");

        var cli = CliTypes.Normalize(string.IsNullOrWhiteSpace(cliType) ? card.CliType : cliType);
        if (!ModelMetadataRegistry.IsCompatibleWithCli(cli, ModelMetadataRegistry.NormalizeId(model)))
            return (null, "The requested model belongs to another CLI.");

        // A provider-only switch can leave the old model behind. Resolve the
        // thinking level against the model that will actually be written.
        var selectedModel = ModelMetadataRegistry.NormalizeForCli(cli,
            string.IsNullOrWhiteSpace(model) ? card.Model : model);
        var level = ModelMetadataRegistry.ResolveThinkingLevel(cli, selectedModel, thinkingLevel ?? card.ThinkingLevel);
        if (!string.IsNullOrWhiteSpace(thinkingLevel)
            && !string.Equals(level, thinkingLevel.Trim(), StringComparison.OrdinalIgnoreCase))
            return (null, "The requested thinking level is unavailable for this model.");

        return (new SelectionRoute(cli, selectedModel, level), null);
    }
}
