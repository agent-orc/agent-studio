using System.Text.Json;

namespace AgentStudio.Docs;

/// <summary>
/// The rules of the document kind <c>goal</c> (AGT-5554): such a document
/// belongs to exactly one goal, and a goal has at most one that is not
/// archived. Every write that sets the kind, replaces the goals or takes a
/// goal document out of the archive asks here, and asks again under the
/// repository gate, so two parallel writes cannot both pass.
/// </summary>
internal static class GoalDocumentPolicy
{
    public const string Kind = "goal";

    /// <summary>The error code of a refused write; the routes answer it with 409.</summary>
    public const string ErrorCode = "goal-document";

    /// <summary>Why a document with these goals cannot be a goal document, or null when it can.</summary>
    public static string? Refusal(string id, IReadOnlyList<string> goals, IReadOnlyList<WorkbenchListItem> documents)
    {
        if (goals.Count != 1)
            return $"A Goal document belongs to exactly one goal, but {id} would name "
                + (goals.Count == 0 ? "none." : $"{goals.Count}: {string.Join(", ", goals)}.");
        var other = documents.FirstOrDefault(item => item.Id != id && Serves(item, goals[0]) && !IsArchived(item));
        return other == null ? null
            : $"Goal {goals[0]} already has the Goal document {(other.Key is { } key ? $"{key} " : "")}\"{other.Title}\" ({other.Id}). "
                + "Archive that document or change its kind first.";
    }

    /// <summary>The refusal for the changed descriptor of <paramref name="snapshot"/>; null for every other kind.</summary>
    public static string? Refusal(WorkbenchCatalogueService catalogue, WorkbenchMutationSnapshot snapshot)
    {
        var descriptor = JsonSerializer.SerializeToElement(snapshot.Descriptor);
        if (!descriptor.TryGetProperty("kind", out var kind) || kind.ValueKind != JsonValueKind.String
            || kind.GetString() != Kind) return null;
        return Refusal(snapshot.Item.Id, WorkbenchGoalService.ReadDescriptorGoals(descriptor),
            catalogue.ReadDescriptorCatalogue(snapshot.Root));
    }

    /// <summary>
    /// The document the goal page shows: the goal document that is not
    /// archived, otherwise the latest archived one, so a finished goal keeps its page.
    /// </summary>
    public static WorkbenchListItem? PageOf(string goalKey, IEnumerable<WorkbenchListItem> documents) => documents
        .Where(item => Serves(item, goalKey))
        .OrderBy(IsArchived)
        .ThenByDescending(item => item.UpdatedAtUtc)
        .ThenBy(item => item.Id, StringComparer.Ordinal)
        .FirstOrDefault();

    public static bool IsArchived(WorkbenchListItem item) => item.Column == DocumentLifecycleMap.Archived;

    /// <summary>
    /// The page of a goal takes answers until it is archived, also while the
    /// goal is active (AGT-5555). For every other kind the stored status
    /// <c>decided</c> closes the questions. A schema 2 document that is
    /// documented has no place for a recorded answer.
    /// </summary>
    public static bool TakesAnswers(string? kind, string status, int schemaVersion = 1) =>
        kind == Kind && status != "archived" && (schemaVersion < 2 || status != "documented");

    /// <summary>The questions with a recorded choice.</summary>
    public static HashSet<string> Answered(IEnumerable<WorkbenchDecisionResponse> recorded) =>
        recorded.Where(response => response.SelectedOptionIds.Count > 0)
            .Select(response => response.DecisionId).ToHashSet(StringComparer.Ordinal);

    private static bool Serves(WorkbenchListItem item, string goalKey) =>
        item is { Valid: true, Kind: Kind, Goals: [var only] } && only == goalKey;
}
