namespace AgentStudio.TeamMembers;

public sealed record TeamMemberDecisionOutcomeV1(string Outcome, string Reason, string? Actor, DateTime AtUtc)
{
    /// <summary>The option of a decision request the Owner chose; null when the answer named none.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ChosenOption { get; init; }
}

public sealed record TeamMemberDecisionV1(string Id, string InstanceId, string Kind, string Title,
    string Text, IReadOnlyList<string> Links, DateTime CreatedAtUtc, string State,
    TeamMemberDecisionOutcomeV1? OwnerDecision, string? MeasuredResult = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string? DecisionId = null)
{
    internal static bool Includes(TeamMemberItemV1 item) => item.Kind is
        TeamMemberItemKinds.Proposal or TeamMemberItemKinds.DecisionRequest or TeamMemberItemKinds.Objection;

    internal static TeamMemberDecisionV1 FromItem(TeamMemberItemV1 item)
    {
        var recorded = item.DecisionOutcome;
        if (recorded is null && item.State is "accepted" or "rejected" or "resolved" &&
            item.History.LastOrDefault(change => change.Reason == "owner-" + item.State) is { } legacy)
        {
            // Previous item revisions stored the reason in the occurrence field and did not store an actor.
            recorded = new(item.State == "resolved" ? "changed" : item.State,
                legacy.OccurrenceKey, null, legacy.AtUtc);
        }
        var links = item.Evidence.Select(e => e.Ref)
            .Concat(new[] { item.DossierKey, item.PromotedTaskKey }.OfType<string>())
            .Distinct(StringComparer.Ordinal).ToArray();
        return new(item.Id, item.InstanceId!, item.DraftCard ? "draft-card" : item.Kind,
            item.Title, item.Body, links, item.CreatedAtUtc, item.State, recorded, item.MeasuredResult, item.DecisionId);
    }
}
