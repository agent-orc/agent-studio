using System.Text.Json;

namespace AgentStudio.DecisionRecords;

internal static class StudioDecisionWriter
{
    internal static string Source(string kind, params string?[] identity) => kind + ":" + JsonSerializer.Serialize(identity);

    internal static string Open(this StudioDecisionStore store, string source, string? project,
        string question, DateTime at, string? cardKey = null, string? teamMember = null,
        IReadOnlyList<StudioDecisionOption>? options = null) =>
        store.Create(source, project, question, options ?? [], new StudioDecisionPlaces
        {
            CardKeys = cardKey is null ? [] : [cardKey],
            TeamMemberIds = teamMember is null ? [] : [teamMember],
        }, new("model-requested", at, StudioDecisionStatuses.Open, null, null, []))!;

    internal static StudioDecisionStep Step(string kind, DateTime at, string? choice, string? reason,
        string actor, string actorKind = "operator", string status = StudioDecisionStatuses.Decided, bool shadow = false)
    {
        var decider = new StudioDecisionDecider(actorKind, actor, choice ?? kind, at, shadow);
        if (actorKind == "engine") decider = decider.WithSources([]);
        return new(kind, at, status, choice, reason, [decider]);
    }

    internal static string? WriteChoice(this StudioDecisionStore? store, string source, string? project,
        string question, string? cardKey, StudioDecisionStep step, Func<string, bool>? link = null,
        IReadOnlyList<StudioDecisionOption>? options = null) =>
        store?.Create(source, project, question, options ?? [],
            new StudioDecisionPlaces { CardKeys = cardKey is { Length: > 0 } ? [cardKey] : [] }, step, link);

    internal static StudioDecisionPlaces DossierPlace(string path, string entryId, string kind,
        IReadOnlyList<string>? cards = null, IReadOnlyList<string>? goalKeys = null) => new()
    {
        DossierPaths = [path],
        DocumentPaths = [path],
        DossierEntries = [new(path, entryId, kind)],
        CardKeys = cards ?? [],
        GoalKeys = goalKeys ?? [],
    };
}
