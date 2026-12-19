using System.Text.Json;

namespace AgentStudio.TeamMembers;

internal sealed record TeamTemplateChange(string Category, string Change, string Subject, string? Before, string? After);

internal static class TeamTemplateComparison
{
    internal static IReadOnlyList<TeamTemplateChange> Compare(TeamTemplateShape before, TeamTemplateShape after)
    {
        var changes = new List<TeamTemplateChange>();
        var names = before.Members.Concat(after.Members).ToLookup(member => member.Id);
        string Name(string id)
        {
            if (id == TeamDecisionRight.Owner) return "Owner";
            var role = names[id].LastOrDefault()?.Role ?? id;
            return id.LastIndexOf(':') is var separator && separator >= 0 && id[(separator + 1)..] != "1"
                ? $"{role} ({id[(separator + 1)..]})" : role;
        }

        Diff("Member", before.Members, after.Members, member => member.Id, member => Name(member.Id), MemberValue,
            (left, right) => string.Join(", ", new[]
            {
                left.RoleId != right.RoleId || left.Role != right.Role ? "Agent role changed" : null,
                !Same(left.Settings, right.Settings) ? "Settings changed" : null,
                !Same(left.OwnerPreferences, right.OwnerPreferences) ? "Owner preferences changed" : null,
            }.OfType<string>()));
        Diff("Relation", before.Relations, after.Relations, relation => (relation.Kind, relation.From, relation.To, relation.TargetTeam),
            relation => $"{Name(relation.From)} → {Name(relation.To)}", RelationValue);
        Diff("Right", before.Rights, after.Rights, right => (right.Holder, right.DecisionKind),
            right => $"{Name(right.Holder)} · {right.DecisionKind}", right =>
                string.Join(" · ", new[] { right.Right, right.Mode,
                    right.OwnerKeptCardKinds is { Count: > 0 } kept ? "Owner keeps " + string.Join(", ", kept) : null }.OfType<string>()));
        return changes;

        void Diff<T, TKey>(string category, IEnumerable<T> left, IEnumerable<T> right, Func<T, TKey> identity,
            Func<T, string> subject, Func<T, string> value, Func<T, T, string>? describe = null)
        {
            var old = left.ToLookup(identity);
            var next = right.ToLookup(identity);
            foreach (var key in old.Select(group => group.Key).Union(next.Select(group => group.Key)))
            {
                var added = next[key].ToList();
                var removed = new List<T>();
                foreach (var item in old[key])
                {
                    var match = added.FindIndex(candidate => Same(item, candidate));
                    if (match >= 0) added.RemoveAt(match);
                    else removed.Add(item);
                }
                var matched = Math.Min(removed.Count, added.Count);
                for (var index = 0; index < matched; index++)
                {
                    var item = added[index];
                    changes.Add(new(category, "Changed", subject(item), value(removed[index]),
                        describe?.Invoke(removed[index], item) is { Length: > 0 } detail ? $"{value(item)} · {detail}" : value(item)));
                }
                changes.AddRange(removed.Skip(matched).Select(item => new TeamTemplateChange(category, "Removed", subject(item), value(item), null)));
                changes.AddRange(added.Skip(matched).Select(item => new TeamTemplateChange(category, "Added", subject(item), null, value(item))));
            }
        }
    }

    private static string MemberValue(TeamTemplateMember member) => member.Role;
    private static string RelationValue(TeamRelation relation) =>
        string.Join(" · ", new[] { relation.Kind, relation.TargetTeam == "workspace" ? "Workspace team" : null, relation.What, relation.When }.OfType<string>());

    private static bool Same<T>(T before, T after) =>
        JsonSerializer.Serialize(before, TeamDefinition.Json) == JsonSerializer.Serialize(after, TeamDefinition.Json);
}
