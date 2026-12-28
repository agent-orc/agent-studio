using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AgentStudio.Goals;

/// <summary>
/// Goal objects (AGT-4768, Owner decision 07.12.2026, concept "Dokumente und
/// Ziele" E3 to E6). An Outcome is achieved, a Guardrail is held. Every goal
/// has exactly one owner team member; further team members contribute. Guardrails
/// carry a fixed rank, and security and recoverability are hard limits that no
/// team member weighs against other goals.
/// </summary>
public static partial class GoalContracts
{
    public const string Draft = "draft";
    public const string Rejected = "rejected";
    public const string Outcome = "outcome";
    public const string Guardrail = "guardrail";
    public const int SchemaVersion = 1;
    public const string ThresholdProposed = "proposed";
    public const string ThresholdConfirmed = "confirmed";
    public const string DefaultActor = "Operator";
    public const int MaxContributors = 20;
    public const int MaxRank = 999;
    public const int MaxMilestones = 20;
    public const int MaxMilestoneCriteria = 20;

    [GeneratedRegex(@"\AM[1-9][0-9]*\z", RegexOptions.CultureInvariant)]
    private static partial Regex MilestoneIdPattern();

    [GeneratedRegex(@"\AC[1-9][0-9]*\z", RegexOptions.CultureInvariant)]
    private static partial Regex CriterionIdPattern();

    public static readonly IReadOnlyList<string> OutcomeStates = ["proposed", "active", "paused", "achieved", "closed", "dropped"];
    public static readonly IReadOnlyList<string> GuardrailStates = ["defined", "healthy", "at-risk", "breached"];

    /// <summary>Allowed state moves. The Owner brings an achieved or closed Outcome back (AGT-5558); Dropped is final. A breached Guardrail returns to Healthy.</summary>
    private static readonly Dictionary<string, string[]> OutcomeMoves = new(StringComparer.Ordinal)
    {
        ["proposed"] = ["active", "dropped"],
        ["active"] = ["achieved", "paused", "dropped"],
        ["paused"] = ["active", "dropped"],
        ["achieved"] = ["closed", "active"],
        ["closed"] = ["active"],
        ["dropped"] = [],
    };

    private static readonly Dictionary<string, string[]> GuardrailMoves = new(StringComparer.Ordinal)
    {
        ["defined"] = ["healthy"],
        ["healthy"] = ["at-risk"],
        ["at-risk"] = ["healthy", "breached"],
        ["breached"] = ["healthy"],
    };

    /// <summary>AGT-5558: an achieved, closed or dropped Outcome is in the archive; a Guardrail never is.</summary>
    public static bool IsArchived(string? type, string? state) =>
        type == Outcome && state is "achieved" or "closed" or "dropped";

    /// <summary>The Owner's move of an achieved or closed Outcome back to active.</summary>
    public static bool IsReturn(string? from, string? to) => to == "active" && from is "achieved" or "closed";

    public static string InitialState(string type) => type == Outcome ? "proposed" : "defined";

    public static bool IsType(string? type) => type is Outcome or Guardrail;

    public static bool IsState(string type, string? state) =>
        state is Draft or Rejected || state != null && (type == Outcome ? OutcomeStates : GuardrailStates).Contains(state);

    public static IReadOnlyList<string> NextStates(string type, string state) =>
        (type == Outcome ? OutcomeMoves : GuardrailMoves).GetValueOrDefault(state) ?? [];

    public static bool CanMove(string type, string from, string to) => NextStates(type, from).Contains(to);

    [GeneratedRegex("^[A-Z][A-Z0-9]{1,5}-G([0-9]{1,6})$", RegexOptions.CultureInvariant)]
    private static partial Regex KeyPattern();

    [GeneratedRegex("^[a-z][a-z0-9-]{1,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex TeamMemberIdPattern();

    [GeneratedRegex("^[A-Za-z][A-Za-z0-9._:-]{0,79}$", RegexOptions.CultureInvariant)]
    private static partial Regex ActorPattern();

    [GeneratedRegex("^[0-9]{4}-[0-9]{2}-[0-9]{2}$", RegexOptions.CultureInvariant)]
    private static partial Regex DatePattern();

    /// <summary>True for a goal key in the form <c>AGT-G12</c>.</summary>
    public static bool IsKey(string? key) => key != null && KeyPattern().IsMatch(key);

    /// <summary>The number of a goal key of <paramref name="shortCode"/>, or false for another project's key.</summary>
    public static bool TryKeyNumber(string? key, string shortCode, out int number)
    {
        number = 0;
        if (key == null) return false;
        var match = KeyPattern().Match(key);
        return match.Success
            && key.StartsWith(shortCode + "-G", StringComparison.Ordinal)
            && int.TryParse(match.Groups[1].Value, out number);
    }

    /// <summary>A key's number for ordering; keys of any project sort by their number.</summary>
    public static int KeyNumber(string key)
    {
        var match = KeyPattern().Match(key);
        return match.Success && int.TryParse(match.Groups[1].Value, out var number) ? number : int.MaxValue;
    }

    [GeneratedRegex("^@[a-z0-9]+(?:-[a-z0-9]+)*$", RegexOptions.CultureInvariant)]
    private static partial Regex TeamMemberHandlePattern();

    public static bool IsTeamMemberHandle(string? handle) =>
        handle is { Length: <= 64 } && TeamMemberHandlePattern().IsMatch(handle);

    public static bool IsTeamMemberId(string? id) => id != null && TeamMemberIdPattern().IsMatch(id);

    public static string? NormalizeActor(string? actor)
    {
        var value = string.IsNullOrWhiteSpace(actor) ? DefaultActor : actor.Trim();
        return ActorPattern().IsMatch(value) ? value : null;
    }

    /// <summary>A calendar date <c>yyyy-MM-dd</c>; null or blank is allowed by callers that treat it as absent.</summary>
    public static bool IsDate(string value) =>
        DatePattern().IsMatch(value)
        && DateOnly.TryParseExact(value, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None, out _);

    /// <summary>The schema error of a goal file's text, or null for a valid goal named by <paramref name="fileKey"/>.</summary>
    internal static string? FileError(string text, string fileKey)
    {
        try
        {
            if (JsonNode.Parse(text) is not JsonObject goal)
                return "A goal file holds one JSON object.";
            Validate(goal, fileKey);
            return null;
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException
            or InvalidOperationException or FormatException)
        {
            return ex.Message;
        }
    }

    /// <summary>Checks one goal object against the goal schema; the key must match the file name.</summary>
    internal static void Validate(JsonObject goal, string fileKey)
    {
        if (goal["schemaVersion"]?.GetValue<int>() != SchemaVersion)
            throw new InvalidDataException($"schemaVersion must be {SchemaVersion}.");
        var key = goal["key"]?.GetValue<string>();
        if (!IsKey(key) || key != fileKey)
            throw new InvalidDataException("key must use the form 'PROJECT-G<number>' and match the file name.");
        var type = goal["type"]?.GetValue<string>();
        if (!IsType(type)) throw new InvalidDataException("type must be outcome or guardrail.");
        if (string.IsNullOrWhiteSpace(goal["title"]?.GetValue<string>())) throw new InvalidDataException("title is required.");
        if (!IsState(type!, goal["state"]?.GetValue<string>()))
            throw new InvalidDataException($"state is not a {type} state.");
        if (goal.ContainsKey("mode") && Text(goal["mode"]) is not ("shadow" or "active"))
            throw new InvalidDataException("mode must be shadow or active.");
        if (goal.ContainsKey("shadowSince"))
        {
            ValidateTimestamp(goal["shadowSince"], "shadowSince", required: true);
            if (!Text(goal["shadowSince"])!.EndsWith("Z", StringComparison.Ordinal)
                && !Text(goal["shadowSince"])!.EndsWith("+00:00", StringComparison.Ordinal))
                throw new InvalidDataException("shadowSince must be UTC.");
        }
        if (goal["pausedUntil"] is { } pausedUntil
            && (Text(goal["state"]) != "paused" || Text(pausedUntil) is not { } date || !IsDate(date)))
            throw new InvalidDataException("pausedUntil must be a date yyyy-MM-dd on a paused Outcome.");
        if (!IsTeamMemberReference(Text(goal["owner"])))
            throw new InvalidDataException("owner must be one team member handle or legacy role id.");
        if (goal["contributors"] is not (null or JsonArray) || Strings(goal["contributors"]).Any(id => !IsTeamMemberReference(id)))
            throw new InvalidDataException("contributors must be an array of team member references.");
        if (OutcomeTeamError(goal) is { } teamError)
            throw new InvalidDataException(teamError);
        if (type == Guardrail && Text(goal["state"]) is not (Draft or Rejected))
        {
            if (goal["rank"]?.GetValue<int>() is not (>= 1 and <= MaxRank))
                throw new InvalidDataException("A Guardrail needs a rank.");
            if (goal["check"] is not JsonObject check || string.IsNullOrWhiteSpace(check["what"]?.GetValue<string>()))
                throw new InvalidDataException("A Guardrail needs a check.");
            if (goal["threshold"] is not JsonObject threshold
                || threshold["status"]?.GetValue<string>() is not (ThresholdProposed or ThresholdConfirmed))
                throw new InvalidDataException("A Guardrail needs a threshold with status proposed or confirmed.");
        }
        if (goal["hardLimit"] is { } hardLimit && (hardLimit is not JsonValue flag || !flag.TryGetValue<bool>(out _)))
            throw new InvalidDataException("hardLimit must be true or false.");
        if (goal["rank"] is { } rankNode && (rankNode is not JsonValue rankValue || !rankValue.TryGetValue<int>(out _)))
            throw new InvalidDataException("rank must be a whole number.");
        if (goal["history"] is not (null or JsonArray)) throw new InvalidDataException("history must be an array.");
        if (goal.ContainsKey("limits"))
        {
            if (type != Outcome) throw new InvalidDataException("Only Outcomes may have limits.");
            if (goal["limits"] is not JsonObject limits)
                throw new InvalidDataException("limits must be an object.");
            ValidateActionList(limits, "ownerOnly");
            ValidateActionList(limits, "forbidden");
        }
        if (goal.ContainsKey("milestones"))
        {
            if (type != Outcome) throw new InvalidDataException("Only Outcomes may have milestones.");
            ValidateMilestones(goal["milestones"]);
        }
    }

    private static void ValidateActionList(JsonObject limits, string field)
    {
        if (!limits.ContainsKey(field)) return;
        if (limits[field] is not JsonArray actions)
            throw new InvalidDataException($"limits.{field} must be an array.");
        foreach (var action in actions)
        {
            ValidateLine(action, $"limits.{field} action");
            if (Text(action) is { } id && id != id.Trim())
                throw new InvalidDataException($"limits.{field} action must not have surrounding whitespace.");
        }
    }

    private static void ValidateMilestones(JsonNode? node)
    {
        if (node is not JsonArray milestones || milestones.Count > MaxMilestones)
            throw new InvalidDataException($"milestones must be an array of at most {MaxMilestones} items.");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in milestones)
        {
            if (item is not JsonObject milestone)
                throw new InvalidDataException("Each milestone must be an object.");
            var id = Text(milestone["id"]);
            if (id == null || !MilestoneIdPattern().IsMatch(id) || !ids.Add(id))
                throw new InvalidDataException("Milestone ids must be unique and use the form M<number>.");
            ValidateLine(milestone["title"], "milestone title", 200);
            ValidateDate(milestone["due"], "milestone due");
            var state = Text(milestone["state"]);
            if (state is not ("planned" or "reached" or "missed"))
                throw new InvalidDataException("Milestone state must be planned, reached or missed.");
            if (milestone["criteria"] is not JsonArray criteria || criteria.Count > MaxMilestoneCriteria)
                throw new InvalidDataException($"criteria must be an array of at most {MaxMilestoneCriteria} items.");
            var criterionIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entry in criteria)
            {
                if (entry is not JsonObject criterion)
                    throw new InvalidDataException("Each milestone criterion must be an object.");
                var criterionId = Text(criterion["id"]);
                if (criterionId == null || !CriterionIdPattern().IsMatch(criterionId) || !criterionIds.Add(criterionId))
                    throw new InvalidDataException("Criterion ids must be unique within a milestone and use the form C<number>.");
                ValidateLine(criterion["text"], "criterion text", 300);
                if (criterion["done"] is not JsonValue flag || !flag.TryGetValue<bool>(out var done))
                    throw new InvalidDataException("Criterion done must be true or false.");
                if (state == "reached" && !done)
                    throw new InvalidDataException("A reached milestone needs all criteria done.");
                ValidateOptionalLine(criterion["evidenceRef"], "criterion evidenceRef");
                ValidateOptionalLine(criterion["checkedBy"], "criterion checkedBy");
                ValidateTimestamp(criterion["checkedAt"], "criterion checkedAt");
            }
            if (milestone["moves"] is not JsonArray moves)
                throw new InvalidDataException("Milestone moves must be an array.");
            foreach (var entry in moves)
            {
                if (entry is not JsonObject move)
                    throw new InvalidDataException("Each milestone move must be an object.");
                ValidateTimestamp(move["at"], "move at", required: true);
                ValidateLine(move["actor"], "move actor");
                ValidateDate(move["fromDue"], "move fromDue");
                ValidateDate(move["toDue"], "move toDue");
                ValidateLine(move["reason"], "move reason");
            }
            ValidateTimestamp(milestone["reachedAt"], "milestone reachedAt", required: state == "reached");
            ValidateOptionalLine(milestone["reachedBy"], "milestone reachedBy");
            ValidateOptionalLine(milestone["chronicleMilestoneId"], "milestone chronicleMilestoneId");
        }
    }

    private static void ValidateLine(JsonNode? node, string field, int? max = null)
    {
        var value = Text(node);
        if (string.IsNullOrWhiteSpace(value) || value.Contains('\r') || value.Contains('\n'))
            throw new InvalidDataException($"{field} must be a non-empty single line.");
        if (value.Length > max)
            throw new InvalidDataException($"{field} must be at most {max} characters.");
    }

    private static void ValidateOptionalLine(JsonNode? node, string field)
    {
        if (node != null) ValidateLine(node, field);
    }

    private static void ValidateDate(JsonNode? node, string field)
    {
        if (Text(node) is not { } date || !IsDate(date))
            throw new InvalidDataException($"{field} must be a date yyyy-MM-dd.");
    }

    private static void ValidateTimestamp(JsonNode? node, string field, bool required = false)
    {
        if (node == null && !required) return;
        if (Text(node) is { } timestamp && timestamp.Contains('T'))
        {
            using var document = JsonDocument.Parse(node!.ToJsonString());
            if (document.RootElement.TryGetDateTimeOffset(out _)) return;
        }
        throw new InvalidDataException($"{field} must be an ISO 8601 timestamp.");
    }

    internal static string? OutcomeTeamError(JsonObject goal)
    {
        if (Text(goal["type"]) != Outcome && new[] { "humanOwner", "team", "teamLeadRole" }.Any(field => goal[field] is not null))
            return "humanOwner, team and teamLeadRole apply to Outcomes.";
        if (goal["humanOwner"] is not null && LineError(Text(goal["humanOwner"]), "humanOwner", 200) is { } error)
            return error;
        if (goal["team"] is not null && Text(goal["team"]) is not ("workspace" or "project"))
            return "team must be workspace or project.";
        if (goal["teamLeadRole"] is not null && (!IsTeamMemberId(Text(goal["teamLeadRole"])) || Text(goal["team"]) is null))
            return "teamLeadRole must be a role id in the named team.";
        return null;
    }

    private static bool IsTeamMemberReference(string? value) => IsTeamMemberId(value) || IsTeamMemberHandle(value);

    private static IEnumerable<string?> Strings(JsonNode? node) =>
        node is JsonArray array
            ? array.Select(item => item is JsonValue value && value.TryGetValue<string>(out var text) ? text : null) : [];

    private static string? Text(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    /// <summary>One line of text between 1 and <paramref name="max"/> characters, or an error naming <paramref name="field"/>.</summary>
    public static string? LineError(string? value, string field, int max)
    {
        if (string.IsNullOrWhiteSpace(value)) return $"{field} is required.";
        var trimmed = value.Trim();
        if (trimmed.Length > max) return $"{field} must be at most {max} characters.";
        if (trimmed.Contains('\n') || trimmed.Contains('\r')) return $"{field} must be one line.";
        return null;
    }
}

public sealed record GoalMilestoneCriterion(string Id, string Text, bool Done,
    string? EvidenceRef = null, string? CheckedBy = null, string? CheckedAt = null);

public sealed record GoalMilestoneMove(string At, string Actor, string FromDue, string ToDue, string Reason);

public sealed record GoalMilestone(string Id, string Title, string Due, GoalMilestoneCriterion[] Criteria,
    string State, GoalMilestoneMove[] Moves, string? ReachedAt = null, string? ReachedBy = null,
    string? ChronicleMilestoneId = null)
{
    public string DisplayState { get; init; } = State;

    public string DisplayStateOn(DateOnly utcToday) =>
        State != "planned" ? State
            : string.CompareOrdinal(Due, utcToday.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)) < 0
                ? "overdue"
                : Moves.Length > 0 ? "moved" : "planned";
}

public sealed record GoalLimits(string[] OwnerOnly, string[] Forbidden);

public sealed record GoalCheck(string What, string Frequency);

public sealed record GoalThreshold(string Value, string Status);

public sealed record GoalHistoryEntry(string At, string Actor, string Reason, string? From, string To)
{
    /// <summary>Null for a state change; <c>rank</c>, <c>hardLimit</c> or <c>threshold</c> for an Owner governance change.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Field { get; init; }
}

/// <summary>A Dossier that names the goal in its <c>goals</c> field.</summary>
public sealed record GoalDocumentLink(string Id, string? Key, string Title, string Status, string EntryPath);

/// <summary>The document of the kind <c>goal</c> the goal page shows (AGT-5554).</summary>
public sealed record GoalPageLink(string Id, string Title, string EntryPath);

public sealed record GoalReportView(DateTime AtUtc, string State, string Trend);

public sealed record GoalDecisionResponse(string Id, string Question, string Status, string? Choice,
    string? DecidedByKind, DateTime AtUtc);

/// <summary>
/// The one member that answers for a goal (AGT-5559): the resolved team lead of an Outcome, else the resolved
/// owner. <see cref="Filled"/> is false when no member resolves; the role then stays named and the other fields are null.
/// </summary>
public sealed record GoalResponsible(string? Handle, string? Name, string? Role, bool Filled)
{
    /// <summary>The member's stable id, which also gives its avatar colour; null for the Owner.</summary>
    public string? InstanceId { get; init; }
}

public sealed record GoalView
{
    public string Key { get; init; } = "";
    public string Type { get; init; } = "";
    public string Title { get; init; } = "";
    public string State { get; init; } = "";
    public string Owner { get; init; } = "";
    public string? OwnerName { get; init; }
    public GoalResponsible Responsible { get; init; } = new(null, null, null, false);
    public string[] ContributorNames { get; init; } = [];
    [System.Text.Json.Serialization.JsonIgnore]
    internal string? OwnerInstanceId { get; init; }
    internal string? OwnerRoleId { get; init; }
    public string[] Contributors { get; init; } = [];
    public string? HumanOwner { get; init; }
    public string? Team { get; init; }
    public string? TeamLeadRole { get; init; }
    public string? TeamLeadInstance { get; init; }
    public string Mode { get; init; } = "shadow";
    public string? ShadowSince { get; init; }
    public string? Measure { get; init; }
    public string? TargetDate { get; init; }
    /// <summary>The stored hand-set health of older Outcomes; readable, no longer writable (owner decision E3).</summary>
    public string? Health { get; init; }
    /// <summary>
    /// The computed state of an active or paused Outcome in the goal list (AGT-5282): <c>running</c>,
    /// <c>waiting-for-owner</c>, <c>at-risk</c>, <c>stalled</c> or <c>paused</c>; absent otherwise.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ComputedState { get; init; }
    /// <summary>The number of the goal's problems in the goal list (AGT-5283); absent on a single goal read.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? ProblemCount { get; init; }
    public string? PausedUntil { get; init; }
    /// <summary>The time of the move to achieved, closed or dropped, read from the history; null for a goal outside the archive.</summary>
    public string? ArchivedAt { get; init; }
    public string? HeldAs { get; init; }
    public GoalCheck? Check { get; init; }
    public GoalThreshold? Threshold { get; init; }
    public string? Consequence { get; init; }
    public string? ReviewDate { get; init; }
    public int? Rank { get; init; }
    public bool HardLimit { get; init; }
    public string? ContinuesOutcome { get; init; }
    public GoalLimits? Limits { get; init; }
    public GoalMilestone[] Milestones { get; init; } = [];
    public GoalHistoryEntry[] History { get; init; } = [];
    public GoalHistoryEntry? LastStateChange { get; init; }
    public GoalReportView? LastReport { get; init; }
    public bool Stale { get; init; }
    public GoalDocumentLink[] Documents { get; init; } = [];
    /// <summary>The goal's own document of the kind <c>goal</c>; null without one.</summary>
    public GoalPageLink? Page { get; init; }
    public string Path { get; init; } = "";
    public string Revision { get; init; } = "";
}

public sealed record GoalFileError(string Path, string Error);

/// <summary>AGT-5281: a paused Outcome as the goal file stores it; dates are the stored text.</summary>
internal sealed record PausedOutcome(string Key, string? PausedAt, string? PausedUntil);

public sealed record GoalList(string ProjectName, string Folder, int Count, List<GoalView> Items, List<GoalFileError> Invalid);

public sealed record GoalWriteResult(bool Success, string? ErrorCode, string? Error, GoalView? Goal)
{
    /// <summary>The updated Outcome of a continue-as-guardrail write; <see cref="Goal"/> is the new Guardrail.</summary>
    public GoalView? Outcome { get; init; }

    public static GoalWriteResult Failure(string code, string error) => new(false, code, error, null);
}

public sealed record CreateGoalRequest
{
    public string? Type { get; init; }
    public string? Title { get; init; }
    public string? Owner { get; init; }
    public List<string>? Contributors { get; init; }
    public string? HumanOwner { get; init; }
    public string? Team { get; init; }
    public string? TeamLeadRole { get; init; }
    public string? Measure { get; init; }
    public string? TargetDate { get; init; }
    public string? CheckWhat { get; init; }
    public string? CheckFrequency { get; init; }
    public string? Threshold { get; init; }
    public string? Consequence { get; init; }
    public string? ReviewDate { get; init; }
    public int? Rank { get; init; }
    public bool? HardLimit { get; init; }
    public string? Actor { get; init; }
    public string? Reason { get; init; }
}

/// <summary>Field write. Absent (null) fields stay as they are; rank, hard limit and threshold confirmation are Owner governance.</summary>
public sealed record SetGoalFieldsRequest
{
    public string? ExpectedRevision { get; init; }
    public string? Title { get; init; }
    public string? Owner { get; init; }
    public List<string>? Contributors { get; init; }
    public string? HumanOwner { get; init; }
    public string? Team { get; init; }
    public string? TeamLeadRole { get; init; }
    public string? Measure { get; init; }
    public string? TargetDate { get; init; }
    public string? Health { get; init; }
    public string? CheckWhat { get; init; }
    public string? CheckFrequency { get; init; }
    public string? Threshold { get; init; }
    public string? Consequence { get; init; }
    public string? ReviewDate { get; init; }
}

public sealed record MoveGoalRequest
{
    public string? To { get; init; }
    public string? PausedUntil { get; init; }
    public string? Reason { get; init; }
    public string? Actor { get; init; }
    public string? ExpectedRevision { get; init; }
}

public sealed record ContinueAsGuardrailRequest
{
    public string? Title { get; init; }
    public string? CheckWhat { get; init; }
    public string? CheckFrequency { get; init; }
    public string? Threshold { get; init; }
    public string? Consequence { get; init; }
    public string? ReviewDate { get; init; }
    public int? Rank { get; init; }
    public bool? HardLimit { get; init; }
    public string? Reason { get; init; }
    public string? Actor { get; init; }
    public string? ExpectedRevision { get; init; }
}

public sealed record SetGoalGovernanceRequest
{
    public int? Rank { get; init; }
    public bool? HardLimit { get; init; }
    public bool? ConfirmThreshold { get; init; }
    public string? Reason { get; init; }
    public string? Actor { get; init; }
    public string? ExpectedRevision { get; init; }
}

public sealed record GoalDraftRequest(string? Project, string? Title, string? Type, string? Measure, string? Threshold);

public sealed record DecideGoalDraftRequest
{
    public string? ExpectedRevision { get; init; }
    public string? Outcome { get; init; }
    public string? Reason { get; init; }
    public string? Title { get; init; }
    public string? Owner { get; init; }
    public string? Measure { get; init; }
    public string? Threshold { get; init; }
    public string? CheckFrequency { get; init; }
    public string? Consequence { get; init; }
    public int? Rank { get; init; }
}

public sealed record AddGoalMilestoneRequest(string? Title, string? Due, string?[]? Criteria, string? ExpectedRevision);
public sealed record EditGoalMilestoneRequest(string? Title, string? Due, Dictionary<string, string?>? Criteria, string? ExpectedRevision);
public sealed record CheckGoalMilestoneCriterionRequest(bool? Done, string? EvidenceRef, string? ExpectedRevision);
public sealed record MoveGoalMilestoneRequest(string? ToDue, string? Reason, string? ExpectedRevision);
public sealed record ReachGoalMilestoneRequest(string? ExpectedRevision);
public sealed record MissGoalMilestoneRequest(string? Reason, string? ExpectedRevision);
