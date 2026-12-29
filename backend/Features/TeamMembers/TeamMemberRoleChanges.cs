using System.Text.Json;
using System.Text.Json.Nodes;

namespace AgentStudio.TeamMembers;

/// <summary>One changed descriptor field, for example <c>budget.tokensPerWeek</c>, with both values.</summary>
public sealed record TeamMemberRoleFieldChange(string Field, JsonNode? From, JsonNode? To);

/// <summary>The kind of a role revision for one member and the fields that decided it.</summary>
public sealed record TeamMemberRoleChange(string Kind, IReadOnlyList<TeamMemberRoleFieldChange> Fields);

/// <summary>
/// AGT-5654: whether a newer role revision changes only knowledge or needs the Owner. Both
/// descriptors carry the Owner's settings already. The allowlist names what counts as
/// knowledge; every other field, also one added later, needs the Owner.
/// </summary>
public static class TeamMemberRoleChanges
{
    public const string Knowledge = "knowledge";
    public const string NeedsOwner = "needs-owner";
    /// <summary>The Owner's settings no longer fit the revision, so no field comparison is possible.</summary>
    public const string SettingsField = "settings";

    public const string Newer = "newer";
    public const string Older = "older";
    /// <summary>The revisions are equal although the content differs, or one of them is not year.month.sequence.</summary>
    public const string UnknownOrder = "unknown";

    // Role prompts ship with the deploy today; an `instructions` field of the descriptor would be text as well.
    private static readonly HashSet<string> KnowledgeFields = new(["title", "charter", "instructions"], StringComparer.Ordinal);

    /// <summary>Where the revision <paramref name="next"/> stands to <paramref name="current"/> in the catalogue's year.month.sequence order.</summary>
    public static string Order(string? current, string? next)
        => Parse(current) is not { } from || Parse(next) is not { } to || from == to ? UnknownOrder : to > from ? Newer : Older;

    private static Version? Parse(string? revision)
        => revision is not null && TeamMemberDescriptorValidator.RevisionPattern().IsMatch(revision)
            && Version.TryParse(revision, out var parsed) ? parsed : null;

    public static TeamMemberRoleChange Compare(TeamMemberDescriptorV1 current, TeamMemberDescriptorV1 next)
        => Compare(Json(current), Json(next));

    internal static TeamMemberRoleChange Compare(JsonObject current, JsonObject next)
    {
        var knowledge = new List<TeamMemberRoleFieldChange>();
        var owner = new List<TeamMemberRoleFieldChange>();
        foreach (var field in Names(current, next))
        {
            // The revision names the change and is not part of it.
            if (field == "revision") continue;
            if (field == "skills") Skills(current[field] as JsonArray, next[field] as JsonArray, knowledge, owner);
            else Collect(field, current[field], next[field], KnowledgeFields.Contains(field) ? knowledge : owner);
        }
        return owner.Count > 0 ? new(NeedsOwner, owner) : new(Knowledge, knowledge);
    }

    private static JsonObject Json(TeamMemberDescriptorV1 descriptor)
        => JsonSerializer.SerializeToNode(descriptor, TeamMemberDescriptorJson.Options)!.AsObject();

    private static IEnumerable<string> Names(JsonObject? left, JsonObject? right)
        => (left ?? []).Concat(right ?? []).Select(pair => pair.Key).Distinct(StringComparer.Ordinal);

    private static void Collect(string path, JsonNode? from, JsonNode? to, List<TeamMemberRoleFieldChange> changes)
    {
        if (JsonNode.DeepEquals(from, to)) return;
        // Focus weights share one total, so they change as one field.
        if (path != "attributes.focus" && from is null or JsonObject && to is null or JsonObject)
        {
            foreach (var name in Names(from as JsonObject, to as JsonObject))
                Collect(path + "." + name, (from as JsonObject)?[name], (to as JsonObject)?[name], changes);
            return;
        }
        changes.Add(new(path, from?.DeepClone(), to?.DeepClone()));
    }

    /// <summary>Only the version of a skill both revisions declare is knowledge.</summary>
    private static void Skills(JsonArray? from, JsonArray? to, List<TeamMemberRoleFieldChange> knowledge,
        List<TeamMemberRoleFieldChange> owner)
    {
        static string[] Ids(JsonArray? skills) => (skills ?? []).Select(skill => skill!["id"]!.GetValue<string>()).ToArray();
        static JsonArray List(string[] ids) => new([.. ids.Select(id => (JsonNode)id)]);
        var before = Ids(from);
        var after = Ids(to);
        if (!before.SequenceEqual(after, StringComparer.Ordinal)) owner.Add(new("skills", List(before), List(after)));
        foreach (var id in before.Intersect(after, StringComparer.Ordinal))
        {
            var old = from![Array.IndexOf(before, id)]!.AsObject();
            var current = to![Array.IndexOf(after, id)]!.AsObject();
            foreach (var name in Names(old, current))
                Collect($"skills.{id}.{name}", old[name], current[name], name == "version" ? knowledge : owner);
        }
    }
}
