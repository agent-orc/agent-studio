namespace AgentStudio.Runner;

/// <summary>The CLI, model and effort a chat turn is configured to run with.</summary>
public sealed record ChatModelRoute(string CliType, string Model, string? ThinkingLevel);

/// <summary>An allowed <see cref="Route"/>, or the <see cref="Refusal"/> the person sees.</summary>
public sealed record ChatModelDecision(ChatModelRoute? Route, string? Refusal);

/// <summary>
/// Decides whether a requested chat route is on the allow-list (CH-10,
/// decision CH-D4). The composer picker and the backend read the same list,
/// so a choice the picker offers is never refused here.
/// </summary>
public static class ChatModelPolicy
{
    /// <summary>
    /// Resolve the requested route. A blank request takes the list default;
    /// a model without a CLI takes the CLI whose list names it; a CLI without
    /// a model takes the default model, or the CLI's first listed model. A
    /// missing effort takes the default effort when the CLI allows it,
    /// otherwise the CLI's first listed effort.
    /// </summary>
    public static ChatModelDecision Resolve(
        ChatModelAllowList list, string? cliType, string? model, string? thinkingLevel)
    {
        var cli = string.IsNullOrWhiteSpace(cliType) ? null : ChatModelAllowList.NormalizeCli(cliType);
        var requestedModel = string.IsNullOrWhiteSpace(model) ? null : model.Trim();
        var thinking = string.IsNullOrWhiteSpace(thinkingLevel) ? null : thinkingLevel.Trim().ToLowerInvariant();

        if (cli is null && requestedModel is null)
        {
            cli = list.Default.CliType;
            requestedModel = list.Default.Model;
        }

        var entry = cli is null
            ? list.Entries.FirstOrDefault(item => Matches(item, requestedModel!))
            : list.Find(cli);
        if (entry is null)
            return Refuse(cli is null
                ? $"The chat model allow-list does not include '{requestedModel}'."
                : $"The chat model allow-list does not include the {cli} CLI.");

        requestedModel ??= entry.CliType == list.Default.CliType
            ? list.Default.Model
            : entry.Models.FirstOrDefault(item => !item.EndsWith('*'));
        if (requestedModel is null)
            return Refuse($"The chat model allow-list names no model for the {entry.CliType} CLI.");
        if (!Matches(entry, requestedModel))
            return Refuse($"The chat model allow-list does not include '{requestedModel}' for the {entry.CliType} CLI.");

        if (entry.ThinkingLevels.Count == 0)
            return Allow(entry.CliType, requestedModel, null);
        if (thinking is null)
        {
            var defaultThinking = entry.CliType == list.Default.CliType ? list.Default.ThinkingLevel : null;
            return Allow(entry.CliType, requestedModel,
                defaultThinking is not null && entry.ThinkingLevels.Contains(defaultThinking)
                    ? defaultThinking
                    : entry.ThinkingLevels[0]);
        }
        return entry.ThinkingLevels.Contains(thinking)
            ? Allow(entry.CliType, requestedModel, thinking)
            : Refuse($"The chat model allow-list does not include effort '{thinking}' for the {entry.CliType} CLI.");
    }

    private static bool Matches(ChatModelAllowListEntry entry, string model)
        => entry.Models.Any(allowed => allowed.EndsWith('*')
            ? model.StartsWith(allowed[..^1], StringComparison.OrdinalIgnoreCase)
            : string.Equals(allowed, model, StringComparison.OrdinalIgnoreCase));

    private static ChatModelDecision Allow(string cli, string model, string? thinking)
        => new(new ChatModelRoute(cli, model, thinking), null);

    private static ChatModelDecision Refuse(string reason) => new(null, reason);
}
