using System.Text.Json;
using System.Text.Json.Nodes;

namespace AgentStudio.DecisionRecords;

/// <summary>Who made a watched change (owner decision E54, AGT-4976).</summary>
public static class StudioChangeActorKinds
{
    public const string Owner = "owner";
    public const string TeamMember = "team-member";
    public const string Operator = "operator";
    public const string Engine = "engine";
    public const string OutsideStudio = "outside-studio";

    /// <summary>
    /// The actor kind of a stored identity: <c>human:</c> and plain user IDs are the Owner,
    /// <c>team-member:</c> and instance IDs a team member, <c>engine</c>, <c>system</c> and <c>studio</c> the engine.
    /// </summary>
    internal static string Of(string? identity) => identity switch
    {
        null or "" or AgentStudio.TeamMembers.TeamMemberActivationStore.StudioActor => Engine,
        _ when identity.StartsWith("human:", StringComparison.Ordinal) => Owner,
        _ when identity.StartsWith("team-member:", StringComparison.Ordinal)
            || identity.StartsWith("prs_", StringComparison.Ordinal) => TeamMember,
        _ when identity.StartsWith("engine", StringComparison.OrdinalIgnoreCase)
            || identity.StartsWith("system", StringComparison.OrdinalIgnoreCase) => Engine,
        _ when identity.StartsWith("operator", StringComparison.OrdinalIgnoreCase)
            || identity.StartsWith("service-account:", StringComparison.Ordinal) => Operator,
        _ => Owner,
    };
}

/// <summary>The actor and reason a Studio save hands to the version store with the new version.</summary>
public sealed record StudioChangeActor(string Kind, string Identity, string? Reason = null, string? CommitAuthor = null)
{
    /// <summary>A diff the save computed itself, when the kept contents of two versions differ in shape.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public StudioChangeDiff? Diff { get; init; }

    /// <summary>The consequences the save showed before it was confirmed (AGT-4977).</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public StudioChangePreview? ConsequencesShown { get; init; }

    /// <summary>A version first read outside a Studio save: a commit, a hand edit or a deploy.</summary>
    internal static StudioChangeActor Outside(string? commitAuthor = null) => new(StudioChangeActorKinds.OutsideStudio,
        commitAuthor is { Length: > 0 } ? "commit:" + commitAuthor : StudioChangeActorKinds.OutsideStudio,
        null, commitAuthor is { Length: > 0 } ? commitAuthor : null);

    internal static StudioChangeActor From(string? identity, string? reason = null)
    {
        var kind = StudioChangeActorKinds.Of(identity);
        var stored = identity is { Length: > 0 } ? identity : StudioChangeActorKinds.Engine;
        if (kind == StudioChangeActorKinds.Owner && !stored.StartsWith("human:", StringComparison.Ordinal)) stored = "human:" + stored;
        return new(kind, stored, string.IsNullOrWhiteSpace(reason) ? null : reason.Trim());
    }
}

/// <summary>Changed fields of structured content; lines added and removed for text.</summary>
public sealed record StudioChangeDiff(IReadOnlyList<string> Fields, int? LinesAdded = null, int? LinesRemoved = null)
{
    internal static readonly StudioChangeDiff Empty = new([]);
}

/// <summary>
/// The changed object of a <c>change</c> record, and the same fields on a <c>team-change</c>
/// record (AGT-4976). Versions use the version set identity of AGT-4975.
/// </summary>
public sealed record StudioChange(string ObjectKind, string ObjectId, string? BeforeVersion, string? AfterVersion,
    string ActorKind, string Actor, StudioChangeDiff Diff)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? CommitAuthor { get; init; }
}

/// <summary>Which version set kinds are watched, and the short diff between two kept contents.</summary>
public static class StudioChanges
{
    public const string Kind = "change";
    public const string TeamChangeKind = "team-change";

    /// <summary>
    /// Deliberate changes (E54). A charter is part of its agent role descriptor and changes
    /// as one <c>agent-role</c> revision. Notes, documents, model and platform are not watched,
    /// and neither are instructions the Studio assembles per run.
    /// </summary>
    public static bool Watched(string kind, string id) => kind switch
    {
        StudioVersionKinds.Team or StudioVersionKinds.TeamMember or StudioVersionKinds.OwnerPreference
            or StudioVersionKinds.Rule or StudioVersionKinds.AgentRole or StudioVersionKinds.Goal
            or StudioVersionKinds.Skill => true,
        StudioVersionKinds.Prompt => !id.StartsWith(StudioVersionCapture.TeamMemberPrompt + ":", StringComparison.Ordinal),
        _ => false,
    };

    internal static string Label(string kind) => kind switch
    {
        StudioVersionKinds.Team => "team",
        StudioVersionKinds.TeamMember => "team member settings",
        StudioVersionKinds.OwnerPreference => "owner preferences",
        StudioVersionKinds.Rule => "rule",
        StudioVersionKinds.AgentRole => "agent role",
        StudioVersionKinds.Goal => "goal",
        StudioVersionKinds.Prompt => "prompt",
        StudioVersionKinds.Skill => "skill",
        _ => kind,
    };

    /// <summary>Top-level fields that differ for JSON content, else lines added and removed.</summary>
    public static StudioChangeDiff Diff(string? before, string? after)
    {
        if (before is null || after is null) return StudioChangeDiff.Empty;
        if (Fields(before, after) is { } fields) return new(fields);
        var (added, removed) = Lines(before, after);
        return new([], added, removed);
    }

    private static readonly HashSet<string> Bookkeeping = new(StringComparer.OrdinalIgnoreCase)
        { "history", "updatedAt", "updated", "activationRevision" };

    private static IReadOnlyList<string>? Fields(string before, string after)
    {
        JsonObject? left, right;
        try
        {
            left = JsonNode.Parse(before) as JsonObject;
            right = JsonNode.Parse(after) as JsonObject;
        }
        catch (JsonException) { return null; }
        if (left is null || right is null) return null;
        var fields = new List<string>();
        Compare(left, right, "", 0, fields);
        return fields.Take(40).ToArray();
    }

    /// <summary>Changed paths such as <c>attributes.modelCategory</c>, three levels deep at most.</summary>
    private static void Compare(JsonObject left, JsonObject right, string prefix, int depth, List<string> fields)
    {
        foreach (var key in left.Select(pair => pair.Key).Union(right.Select(pair => pair.Key), StringComparer.Ordinal))
        {
            if (depth == 0 && Bookkeeping.Contains(key)) continue;
            var a = left.TryGetPropertyValue(key, out var x) ? x : null;
            var b = right.TryGetPropertyValue(key, out var y) ? y : null;
            if (JsonNode.DeepEquals(a, b)) continue;
            if (depth < 2 && a is JsonObject nestedLeft && b is JsonObject nestedRight)
                Compare(nestedLeft, nestedRight, prefix + key + ".", depth + 1, fields);
            else
                fields.Add(prefix + key);
        }
    }

    /// <summary>A multiset line comparison: enough for "+3 −1", not a patch.</summary>
    internal static (int Added, int Removed) Lines(string before, string after)
    {
        static Dictionary<string, int> Count(string text)
        {
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var line in text.Replace("\r\n", "\n").Split('\n'))
                counts[line] = counts.GetValueOrDefault(line) + 1;
            return counts;
        }
        var left = Count(before);
        var right = Count(after);
        var added = right.Sum(pair => Math.Max(0, pair.Value - left.GetValueOrDefault(pair.Key)));
        var removed = left.Sum(pair => Math.Max(0, pair.Value - right.GetValueOrDefault(pair.Key)));
        return (added, removed);
    }

    internal static StudioChangeDiff Diff(JsonElement? before, JsonElement? after) =>
        Diff(before?.GetRawText(), after?.GetRawText());
}
