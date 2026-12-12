using AgentStudio.Goals;

namespace AgentStudio.TeamMembers;

internal static class HiringShadow
{
    internal const string Prompt = """
        You are in Shadow. Write findings and report lines, and record decisions as proposals only.
        Describe each action you would attempt under wouldHaveDone, an array of {kind, description}.
        Allowed kinds are card-create, card-move, card-change, message, settings-change, data-change, and decision.
        Use shadowNotes, a list of up to three short observations or lessons, for your own notes.
        You cannot update other members or their records. Leave nextWakeAt unset and use the scheduled rhythm.
        
        """;

    internal static string? Validate(TeamMemberOccurrenceResponseV1 response)
    {
        if (response.WouldHaveDone is { } effects && (effects.Count > 20 || effects.Any(effect =>
                effect is null || effect.Kind is not ("card-create" or "card-move" or "card-change" or
                    "message" or "settings-change" or "data-change" or "decision") ||
                GoalContracts.LineError(effect.Description, "Suppressed effect", 500) is not null)))
            return "shadow-effects-invalid";
        if (response.ShadowNotes is { } notes && (notes.Count > 3 ||
                notes.Any(note => GoalContracts.LineError(note, "Shadow note", 500) is not null)))
            return "shadow-notes-invalid";
        return null;
    }

    internal static TeamMemberShadowEffect[] Effects(TeamMemberOccurrenceResponseV1 response)
    {
        var effects = new List<TeamMemberShadowEffect>(response.WouldHaveDone ?? []);
        foreach (var item in response.Items)
        {
            if (item.DraftCard) effects.Add(new("card-create", item.DraftTitle ?? item.Title));
            if (item.Kind is TeamMemberItemKinds.DecisionRequest or TeamMemberItemKinds.Objection or TeamMemberItemKinds.Proposal)
                effects.Add(new("decision", item.Title));
        }
        foreach (var breach in response.GuardrailBreaches ?? [])
        {
            effects.Add(new("decision", $"Record the Guardrail breach for {breach.Key}."));
            effects.Add(new("card-create", $"Open the follow-up card for {breach.Key}."));
        }
        if (response.NoteChanges is { Count: > 0 })
            effects.Add(new("data-change", "Apply changes to the curated notes repository."));
        return effects.Distinct().ToArray();
    }

    internal static TeamMemberReportItemV1[] ReportItems(TeamMemberOccurrenceResponseV1 response) =>
        response.Items.Select((item, index) => new TeamMemberReportItemV1($"shadow-{index}", item.Title, 0)
        {
            Body = item.Kind is TeamMemberItemKinds.DecisionRequest or TeamMemberItemKinds.Objection or TeamMemberItemKinds.Proposal
                ? "Proposed decision. " + item.Body + (item.RecommendedOption is { } option ? $" Recommended option: {option}." : "")
                : item.Body,
        }).ToArray();
}
