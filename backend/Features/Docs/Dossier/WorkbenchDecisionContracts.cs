using System.Text.Json.Serialization;

namespace AgentStudio.Docs;

/// <summary>
/// The shared, dependency-free contract of a Workbench decision (AGT-2375).
/// Both the read side (<see cref="WorkbenchCatalogueService"/>, when it projects
/// a stored <c>decision</c> receipt) and the write side
/// (<see cref="WorkbenchDecisionService"/>) validate through exactly these
/// rules, so a receipt that was accepted on write can never be rejected on the
/// next read.
/// </summary>
public static class WorkbenchDecisionContracts
{
    /// <summary>
    /// Operation ids are client-generated idempotency keys. They are echoed into
    /// the durable receipt, so they must stay filename- and log-safe.
    /// </summary>
    public static bool SafeOperationId(string? value) =>
        value is { Length: >= 8 and <= 128 }
        && value.All(character =>
            char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.');

    /// <summary>
    /// Lanes a decision draft may target. A Workbench decision hands work to the
    /// intake, never straight into execution, so the draft cannot name a running
    /// or reviewing lane.
    /// </summary>
    private static readonly string[] AllowedInitialLanes =
        [TaskStates.Backlog, TaskStates.Preparation, TaskStates.Ready];

    private static readonly string[] AllowedDecisionKinds = ["single", "multi", "confirm"];

    /// <summary>
    /// File-scoped content wins over repository provenance. A HEAD-only caller
    /// keeps the legacy fallback, while a caller that names the descriptor +
    /// HTML fingerprint is unaffected by commits to other files.
    /// </summary>
    public static string? StalenessError(
        string? expectedRevision,
        string? expectedFingerprint,
        string? currentRevision,
        string? currentFingerprint)
    {
        if (expectedRevision == null && expectedFingerprint == null)
            return "A decision must name the revision or fingerprint it was taken on.";
        if (expectedFingerprint != null)
            return expectedFingerprint == currentFingerprint
                ? null
                : "The Dossier content changed since the decision was taken.";
        return expectedRevision == currentRevision
            ? null
            : "The Dossier revision changed since the decision was taken.";
    }

    public static string? ValidateResponses(
        IReadOnlyList<WorkbenchDecisionResponse>? responses,
        bool allowPartial = false)
    {
        if (responses == null || responses.Count > 100)
            return "responses must contain at most 100 decision points.";
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var response in responses)
        {
            if (!SafeMarkupId(response.DecisionId) || !ids.Add(response.DecisionId))
                return "responses contain a malformed or duplicate decisionId.";
            if (!AllowedDecisionKinds.Contains(response.Kind, StringComparer.Ordinal))
                return $"response kind '{response.Kind}' is invalid.";
            if (response.OwnAnswer)
            {
                if (response.Kind == "confirm")
                    return $"response '{response.DecisionId}' confirms the document and takes no own answer.";
                if (response.SelectedOptionIds.Count > 0)
                    return $"response '{response.DecisionId}' needs an option or an own answer, not both.";
                if (string.IsNullOrWhiteSpace(response.Comment))
                    return $"response '{response.DecisionId}' needs the text of the own answer in its comment.";
            }
            if ((!allowPartial && !response.OwnAnswer && response.SelectedOptionIds.Count == 0)
                || response.SelectedOptionIds.Count > 100
                || response.SelectedOptionIds.Any(optionId => !SafeMarkupId(optionId))
                || response.SelectedOptionIds.Distinct(StringComparer.Ordinal).Count()
                    != response.SelectedOptionIds.Count)
                return $"response '{response.DecisionId}' needs unique, safe selected option ids.";
            if (response.Kind is "single" or "confirm"
                && response.SelectedOptionIds.Count != 1
                && !((allowPartial || response.OwnAnswer) && response.SelectedOptionIds.Count == 0))
                return $"response '{response.DecisionId}' requires exactly one selected option.";
            if (response.Comment is { Length: > 20_000 })
                return $"response '{response.DecisionId}' comment is too long.";
        }
        return null;
    }

    /// <summary>
    /// The answer set as it is written: every new comment carries who wrote it and when, and the
    /// comment of an answer recorded before is only ever extended (AGT-5555). A request that leaves
    /// that comment out keeps it, one that puts text after it adds a paragraph, and one that changes
    /// it is refused. An answer in own words is the answer itself and no comment (AGT-5592), so another
    /// answer may replace it, and it may replace an option with its comment.
    /// <paramref name="keepOmitted"/> also keeps the commented answers the request does not name,
    /// because a recorded answer set replaces the one before it. Entries sent by the caller are never read.
    /// </summary>
    public static (List<WorkbenchDecisionResponse> Responses, string? Error) KeepComments(
        IReadOnlyList<WorkbenchDecisionResponse> recorded,
        IReadOnlyList<WorkbenchDecisionResponse> responses,
        string actor, string at, bool keepOmitted)
    {
        var written = new List<WorkbenchDecisionResponse>();
        foreach (var response in responses)
        {
            var before = recorded.FirstOrDefault(candidate => candidate.DecisionId == response.DecisionId);
            var earlier = before?.Comment?.Trim() ?? "";
            var text = response.Comment?.Trim() ?? "";
            var extended = earlier.Length > 0 && text.StartsWith(earlier, StringComparison.Ordinal)
                && text.Length > earlier.Length && char.IsWhiteSpace(text[earlier.Length]);
            if (earlier.Length > 0 && (text == earlier || text.Length == 0 && before is { IsAnswered: true, OwnAnswer: false }))
                written.Add(response with { Comment = before!.Comment, CommentEntries = before.CommentEntries });
            else if (earlier.Length == 0 || before is not { IsAnswered: true } || response.OwnAnswer || before.OwnAnswer && !extended)
                written.Add(response with
                {
                    CommentEntries = text.Length == 0 ? null : [new(text, actor, at)],
                });
            else if (extended)
            {
                var added = text[earlier.Length..].Trim();
                written.Add(response with
                {
                    Comment = $"{earlier}\n\n{added}",
                    CommentEntries = [.. before.CommentEntries ?? [], new(added, actor, at)],
                    // A client that does not know the mark added a paragraph to the own answer.
                    OwnAnswer = before.OwnAnswer && response.SelectedOptionIds.Count == 0,
                });
            }
            else
                return ([], $"The earlier comment on '{response.DecisionId}' cannot be changed. Add a paragraph to it instead.");
        }
        if (keepOmitted)
            written.AddRange(recorded.Where(before => before.IsAnswered && !string.IsNullOrWhiteSpace(before.Comment)
                && responses.All(response => response.DecisionId != before.DecisionId)));
        return (written, null);
    }

    private static bool SafeMarkupId(string? value) =>
        value is { Length: >= 1 and <= 80 }
        && value.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');

    /// <summary>
    /// Returns null when the draft is a well-formed task request, otherwise a
    /// single human-readable reason. The draft is only ever a *request*: the
    /// decision service never creates the card itself (the client owns creation
    /// through the existing task API), so validation here is about bounding the
    /// text that gets written into the durable receipt.
    /// </summary>
    public static string? ValidateTaskDraft(WorkbenchTaskDraft? draft)
    {
        if (draft == null)
            return "task draft is missing.";
        if (string.IsNullOrWhiteSpace(draft.Title) || draft.Title.Trim().Length > 240)
            return "task.title is required and must be at most 240 characters.";
        if (string.IsNullOrWhiteSpace(draft.Goal) || draft.Goal.Trim().Length > 20_000)
            return "task.goal is required and must be at most 20000 characters.";
        if (draft.AcceptanceCriteria.Count is 0 or > 100
            || draft.AcceptanceCriteria.Any(item =>
                string.IsNullOrWhiteSpace(item) || item.Trim().Length > 2000))
            return "task.acceptanceCriteria needs 1-100 non-empty bounded items.";
        if (draft.EvidenceLinks.Count > 100
            || draft.EvidenceLinks.Any(item =>
                string.IsNullOrWhiteSpace(item) || item.Trim().Length > 2000))
            return "task.evidenceLinks contains an invalid item.";
        if (draft.RelatedTaskKeys.Count > 100
            || draft.RelatedTaskKeys.Any(item =>
                string.IsNullOrWhiteSpace(item) || item.Trim().Length > 100))
            return "task.relatedTaskKeys contains an invalid item.";
        if (draft.ChosenOption is { Length: > 2000 })
            return "task.chosenOption is too long.";
        if (!AllowedInitialLanes.Contains(draft.InitialLane, StringComparer.Ordinal))
            return "task.initialLane is invalid.";
        if (!TaskModes.IsValid(draft.Mode))
            return "task.mode is invalid.";
        if (!TaskTypes.All.Contains(draft.TaskType, StringComparer.Ordinal))
            return "task.taskType is invalid.";
        return null;
    }
}

public sealed record WorkbenchDecisionResponse
{
    public string DecisionId { get; init; } = "";
    public string Kind { get; init; } = "";
    public List<string> SelectedOptionIds { get; init; } = [];
    /// <summary>The whole comment; its paragraphs are <see cref="CommentEntries"/>.</summary>
    public string? Comment { get; init; }
    /// <summary>AGT-5592: <see cref="Comment"/> is the answer in the Owner's own words, and no option counts as chosen.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool OwnAnswer { get; init; }
    [JsonIgnore]
    internal bool IsAnswered => OwnAnswer || SelectedOptionIds.Count > 0;
    /// <summary>Who wrote which part of the comment and when. Written by the server only.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<WorkbenchDecisionComment>? CommentEntries { get; init; }
    /// <summary>
    /// When the chosen options or the own answer were confirmed, an ISO UTC timestamp; a later comment on
    /// an option does not move it.
    /// Absent without an answer. Written by the server only.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AnsweredAt { get; init; }
}

/// <summary>One part of a comment on an answer; <see cref="At"/> is an ISO UTC timestamp.</summary>
public sealed record WorkbenchDecisionComment(string Text, string By, string At);

/// <summary>
/// The task a feature decision asks for. It is stored verbatim in the decision
/// receipt and handed back to the caller; the backend does not turn it into a
/// card (see <see cref="WorkbenchDecisionService"/>).
/// </summary>
public sealed record WorkbenchTaskDraft
{
    public string Title { get; init; } = "";
    public string Goal { get; init; } = "";
    public List<string> AcceptanceCriteria { get; init; } = [];
    public List<string> EvidenceLinks { get; init; } = [];
    public string? ChosenOption { get; init; }
    public List<string> RelatedTaskKeys { get; init; } = [];
    public string? TargetProject { get; init; }
    public string InitialLane { get; init; } = TaskStates.Preparation;
    public string Mode { get; init; } = TaskModes.Coding;
    public string TaskType { get; init; } = TaskTypes.Feature;
}
