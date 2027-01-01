using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;

namespace AgentStudio.Shared;

/// <summary>
/// Lifecycle of a decision card. Orthogonal to the lane state: a
/// pending decision waits in <c>1-preparation</c>, a decided one becomes a
/// durable record, and reopening returns it to pending. Persisted as
/// <c>decision.status</c> in <c>task.json</c>; keep values stable.
/// </summary>
public static class DecisionStatuses
{
    /// <summary>Awaiting the decider's choice (the "active" state).</summary>
    public const string Pending = "pending";
    /// <summary>Legacy request status accepted when reading an early card.</summary>
    public const string Requested = "requested";
    /// <summary>A choice was recorded; the card is a durable decision record.</summary>
    public const string Decided = "decided";
    /// <summary>History entry for a reopen; the card status returns to pending.</summary>
    public const string Reopened = "reopened";

    public static readonly string[] All = [Pending, Decided];

    /// <summary>Coerce a free-form value to a known status; unknown / empty becomes pending.</summary>
    public static string Normalize(string? value)
    {
        var v = value?.Trim().ToLowerInvariant();
        return v switch
        {
            Decided => Decided,
            _ => Pending,
        };
    }

    /// <summary>True when the decision is pending.</summary>
    public static bool IsOpen(string? value) => Normalize(value) == Pending;
}

/// <summary>
/// One choosable option on a decision card. The consequences, effort, and risks
/// are structured fields (not free markdown) so board and detail can render them
/// without parsing prose. <see cref="Id"/> is a stable, caller-supplied slug
/// referenced by the recommendation and by the recorded choice.
/// </summary>
public sealed record DecisionOption
{
    public string Id { get; init; } = "";
    public string Label { get; init; } = "";
    public string? Consequences { get; init; }
    public string? Effort { get; init; }
    public string? Risk { get; init; }

    /// <summary>
    /// Implementation requirements that become cards when this option is chosen
    /// and no implementation card is linked (Dossier decision-cards D3=C). Same
    /// item shape as a Dossier implementation task, so the apply step creates
    /// them through the concept promotion mechanism.
    /// </summary>
    public List<ConceptImplementationTask> Requirements { get; init; } = [];
}

/// <summary>
/// Structured content of a <see cref="TaskKinds.Decision"/> card. Persisted as
/// the <c>"decision"</c> object in <c>task.json</c>. The prose question stays
/// possible, but the options are fields, and the recorded choice, rationale,
/// decider, and timestamp make the settled card a durable, linkable record.
/// </summary>
public sealed record DecisionContent
{
    /// <summary>The question the decider must answer.</summary>
    public string Question { get; init; } = "";

    /// <summary>Two to four options, each with structured consequences, effort, and risk.</summary>
    public List<DecisionOption> Options { get; init; } = [];

    /// <summary>Optional id of the recommended option.</summary>
    public string? RecommendedOptionId { get; init; }

    /// <summary>Why the recommendation is made (paired with <see cref="RecommendedOptionId"/>).</summary>
    public string? RecommendationReason { get; init; }

    /// <summary>
    /// Who must decide: a registered client identity id, or the role
    /// <see cref="DecisionDeciders.Operator"/> when any operator may decide.
    /// </summary>
    public string Decider { get; init; } = DecisionDeciders.Operator;

    /// <summary>Optional due date for the decision.</summary>
    public DateTime? DueDate { get; init; }

    /// <summary>Stable keys of the cards blocked by this decision (its dependants).</summary>
    public List<string> Dependants { get; init; } = [];

    /// <summary>
    /// Stable keys of the implementation cards the decision applies to. On
    /// decide each linked card receives a decision block in its prompt and moves
    /// to <c>2-ready</c>; with no linked card the chosen option's
    /// <see cref="DecisionOption.Requirements"/> become new cards instead.
    /// </summary>
    public List<string> AppliesTo { get; init; } = [];

    /// <summary>
    /// UTC instant the overdue reminder fired for the current pending cycle.
    /// Cleared on reopen so a reopened decision can be reminded again.
    /// </summary>
    public DateTime? RemindedAt { get; init; }

    /// <summary>Lifecycle status; see <see cref="DecisionStatuses"/>.</summary>
    public string Status { get; init; } = DecisionStatuses.Pending;

    /// <summary>The chosen option id once decided; null while open.</summary>
    public string? ChosenOptionId { get; init; }

    /// <summary>The decider's rationale for the recorded choice, or the answer itself for an <see cref="OwnAnswer"/>.</summary>
    public string? Rationale { get; init; }

    /// <summary>
    /// AGT-5592: the decider answered in their own words. <see cref="Rationale"/> is the
    /// answer and no option counts as chosen.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool OwnAnswer { get; init; }

    /// <summary>Client id / role that recorded the choice.</summary>
    public string? DecidedBy { get; init; }

    /// <summary>UTC instant the choice was recorded.</summary>
    public DateTime? DecidedAt { get; init; }

    /// <summary>Reason the decision was reopened, when applicable.</summary>
    public string? ReopenNote { get; init; }

    /// <summary>
    /// Project wiki relative path of the ADR-style record written on decide.
    /// </summary>
    public string? RecordPath { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DecisionId { get; init; }

    /// <summary>Append-only decision and reopen entries retained across cycles.</summary>
    public List<DecisionHistoryEntry> History { get; init; } = [];
}

public sealed record DecisionHistoryEntry(
    string Status, string? OptionId, string? Rationale, string Actor,
    DateTime At, string? Note)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DecisionId { get; init; }

    /// <summary>The entry records an answer in the decider's own words; see <see cref="DecisionContent.OwnAnswer"/>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool OwnAnswer { get; init; }

    /// <summary>How the apply step used this choice; see <see cref="DecisionApplyOutcomes"/>.</summary>
    public string? ApplyOutcome { get; init; }

    /// <summary>Keys of the cards the apply step updated or created for this choice.</summary>
    public List<string> AppliedTaskKeys { get; init; } = [];
}

/// <summary>Outcome of applying a recorded choice; persisted on the history entry.</summary>
public static class DecisionApplyOutcomes
{
    /// <summary>Linked implementation cards received the decision block.</summary>
    public const string LinkedCards = "linked-cards";
    /// <summary>Cards were created from the chosen option's requirements.</summary>
    public const string CreatedCards = "created-cards";
    /// <summary>No card was linked and the chosen option names no requirements.</summary>
    public const string Nothing = "nothing-to-apply";
    /// <summary>The apply step failed; the decision itself stands.</summary>
    public const string Failed = "apply-failed";
}

/// <summary>Well-known decider roles for <see cref="DecisionContent.Decider"/>.</summary>
public static class DecisionDeciders
{
    /// <summary>Any operator may decide (not a specific client identity).</summary>
    public const string Operator = "operator";
}

/// <summary>Failure category for a rejected decision-card operation.</summary>
public enum DecisionCardErrorCode
{
    /// <summary>The question is missing.</summary>
    MissingQuestion,
    /// <summary>Fewer than two or more than four options were supplied.</summary>
    OptionCount,
    /// <summary>An option is missing its id or label.</summary>
    OptionShape,
    /// <summary>Two options share the same id.</summary>
    DuplicateOptionId,
    /// <summary>The recommendation names an option id that does not exist.</summary>
    UnknownRecommendation,
    /// <summary>A recommendation needs both an option and a reason.</summary>
    IncompleteRecommendation,
    /// <summary>The choice names an option id that does not exist.</summary>
    UnknownOption,
    /// <summary>The card is not currently open for a decision.</summary>
    NotOpen,
    /// <summary>The card is not currently decided (reopen requires a settled decision).</summary>
    NotDecided,
    /// <summary>Reopening needs an explanation for the audit record.</summary>
    MissingReopenNote,
    /// <summary>An option requirement is missing its title or prompt.</summary>
    RequirementShape,
    /// <summary>An own answer has no text, too much text, or names an option as well.</summary>
    OwnAnswerShape,
}

/// <summary>One reason a decision-card operation was rejected.</summary>
public sealed record DecisionCardError(DecisionCardErrorCode Code, string Message);

/// <summary>
/// Pure, dependency-free policy for decision cards (AGT-2795). Lives in the
/// Shared library so the validation and transition matrix is unit-testable
/// without the web host, per the .NET backend style guide (pure decision first,
/// bounded side effects in the service).
/// </summary>
public static class DecisionCardPolicy
{
    public const int MinOptions = 2;
    public const int MaxOptions = 4;
    /// <summary>The longest answer in the decider's own words; the same limit as a Dossier comment.</summary>
    public const int OwnAnswerLimit = 20_000;

    private static readonly StringComparer IdComparer = StringComparer.OrdinalIgnoreCase;

    public static bool MayDecide(DecisionContent content, string? clientId, string? role)
    {
        var decider = string.IsNullOrWhiteSpace(content.Decider)
            ? DecisionDeciders.Operator : content.Decider.Trim();
        if (IdComparer.Equals(decider, DecisionDeciders.Operator)) return true;
        if (decider.StartsWith("role:", StringComparison.OrdinalIgnoreCase))
            return IdComparer.Equals(decider[5..], role);
        if (IdComparer.Equals(decider, "owner")) return IdComparer.Equals(role, "owner");
        return IdComparer.Equals(decider, clientId?.Trim());
    }

    /// <summary>
    /// Validates the structured content of a decision request. Enforces the
    /// AGT-2795 shape: a question, two to four options with unique ids and
    /// non-empty labels, and a recommendation (if any) that names a real option.
    /// </summary>
    public static IReadOnlyList<DecisionCardError> ValidateContent(DecisionContent? content)
    {
        var errors = new List<DecisionCardError>();
        if (content == null)
        {
            errors.Add(new(DecisionCardErrorCode.MissingQuestion, "A decision card needs a question and options."));
            return errors;
        }

        if (string.IsNullOrWhiteSpace(content.Question))
            errors.Add(new(DecisionCardErrorCode.MissingQuestion, "A decision card needs a question."));

        var options = content.Options ?? [];
        if (options.Count < MinOptions || options.Count > MaxOptions)
            errors.Add(new(DecisionCardErrorCode.OptionCount,
                $"A decision card needs between {MinOptions} and {MaxOptions} options."));

        var seen = new HashSet<string>(IdComparer);
        foreach (var option in options)
        {
            if (string.IsNullOrWhiteSpace(option.Id) || string.IsNullOrWhiteSpace(option.Label))
            {
                errors.Add(new(DecisionCardErrorCode.OptionShape, "Every option needs an id and a label."));
                continue;
            }
            if (!seen.Add(option.Id.Trim()))
                errors.Add(new(DecisionCardErrorCode.DuplicateOptionId,
                    $"Option id '{option.Id.Trim()}' is used more than once."));
            if ((option.Requirements ?? []).Any(requirement =>
                    string.IsNullOrWhiteSpace(requirement.Title)
                    || string.IsNullOrWhiteSpace(requirement.PromptMarkdown)))
                errors.Add(new(DecisionCardErrorCode.RequirementShape,
                    $"Every requirement of option '{option.Id.Trim()}' needs a title and a prompt."));
        }

        if (!string.IsNullOrWhiteSpace(content.RecommendedOptionId)
            && !options.Any(o => IdComparer.Equals(o.Id?.Trim(), content.RecommendedOptionId!.Trim())))
            errors.Add(new(DecisionCardErrorCode.UnknownRecommendation,
                $"The recommended option '{content.RecommendedOptionId!.Trim()}' is not one of the options."));
        if (string.IsNullOrWhiteSpace(content.RecommendedOptionId)
            != string.IsNullOrWhiteSpace(content.RecommendationReason))
            errors.Add(new(DecisionCardErrorCode.IncompleteRecommendation,
                "A recommendation needs both an option id and a reason."));

        return errors;
    }

    /// <summary>
    /// Validates a proposed choice against the current content. The card must be
    /// open and the option must exist. The decider may leave the rationale empty.
    /// An own answer names no option, and its text is required.
    /// </summary>
    public static IReadOnlyList<DecisionCardError> ValidateChoice(
        DecisionContent content, string? optionId, string? rationale, bool ownAnswer = false)
    {
        var errors = new List<DecisionCardError>();
        if (!DecisionStatuses.IsOpen(content.Status))
            errors.Add(new(DecisionCardErrorCode.NotOpen, "This decision has already been decided."));
        if (ownAnswer)
        {
            if (!string.IsNullOrWhiteSpace(optionId))
                errors.Add(new(DecisionCardErrorCode.OwnAnswerShape, "Send an option or your own answer, not both."));
            else if (string.IsNullOrWhiteSpace(rationale) || rationale.Trim().Length > OwnAnswerLimit)
                errors.Add(new(DecisionCardErrorCode.OwnAnswerShape,
                    $"Write your own answer in 1 to {OwnAnswerLimit} characters."));
        }
        else if (string.IsNullOrWhiteSpace(optionId)
            || !(content.Options ?? []).Any(o => IdComparer.Equals(o.Id?.Trim(), optionId!.Trim())))
            errors.Add(new(DecisionCardErrorCode.UnknownOption, "Choose one of the listed options."));
        return errors;
    }

    /// <summary>Returns settled content that records the chosen option, rationale, decider, and timestamp.
    /// A null <paramref name="optionId"/> records the rationale as the decider's own answer.</summary>
    public static DecisionContent Decide(
        DecisionContent content, string? optionId, string rationale, string decidedBy, DateTime nowUtc,
        string? recordPath = null) => content with
    {
        Status = DecisionStatuses.Decided,
        ChosenOptionId = optionId?.Trim(),
        OwnAnswer = optionId is null,
        Rationale = rationale?.Trim(),
        DecidedBy = string.IsNullOrWhiteSpace(decidedBy) ? DecisionDeciders.Operator : decidedBy.Trim(),
        DecidedAt = nowUtc,
        ReopenNote = null,
        RecordPath = recordPath ?? content.RecordPath,
    };

    /// <summary>Validates a reopen request: the card must currently be decided.</summary>
    public static IReadOnlyList<DecisionCardError> ValidateReopen(DecisionContent content, string? note)
    {
        var errors = new List<DecisionCardError>();
        if (!string.Equals(DecisionStatuses.Normalize(content.Status), DecisionStatuses.Decided, StringComparison.Ordinal))
            errors.Add(new(DecisionCardErrorCode.NotDecided, "Only a decided card can be reopened."));
        if (string.IsNullOrWhiteSpace(note))
            errors.Add(new(DecisionCardErrorCode.MissingReopenNote, "Explain why the decision is being reopened."));
        return errors;
    }

    /// <summary>Returns reopened content that clears the recorded choice and re-blocks dependants.</summary>
    public static DecisionContent Reopen(DecisionContent content, string? note) => content with
    {
        Status = DecisionStatuses.Pending,
        ChosenOptionId = null,
        OwnAnswer = false,
        Rationale = null,
        DecidedBy = null,
        DecidedAt = null,
        RecordPath = content.RecordPath,
        ReopenNote = string.IsNullOrWhiteSpace(note) ? null : note.Trim(),
        RemindedAt = null,
    };

    /// <summary>Whether a request repeats the recorded answer, so an interrupted save can resume.</summary>
    public static bool IsSameAnswer(DecisionContent decided, string? optionId, string? rationale, bool ownAnswer) =>
        decided.OwnAnswer == ownAnswer
        && (ownAnswer
            ? string.IsNullOrWhiteSpace(optionId) && string.Equals(decided.Rationale, rationale?.Trim(), StringComparison.Ordinal)
            : string.Equals(decided.ChosenOptionId, optionId?.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>The option the recorded choice points at, or null when open / unknown.</summary>
    public static DecisionOption? ChosenOption(DecisionContent content) =>
        string.IsNullOrWhiteSpace(content.ChosenOptionId)
            ? null
            : (content.Options ?? []).FirstOrDefault(o => IdComparer.Equals(o.Id?.Trim(), content.ChosenOptionId!.Trim()));
}
