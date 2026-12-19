using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentStudio.Security;
using AgentStudio.StudioData;

namespace AgentStudio.TeamMembers;

internal sealed record TeamTemplateRef(string Id, int Version);
internal sealed record TeamTemplateMember(string Id, string RoleId, string Role,
    TeamMemberActivationSettingsV1 Settings, IReadOnlyList<TeamTemplatePreference> OwnerPreferences);
internal sealed record TeamTemplatePreference(string Id, DateOnly Created, DateOnly? Expires, string[] Areas, string Text)
{
    internal TeamMemberNote Note => new(Id, TeamMemberNote.OwnerPreference, "owner", Created, Expires, Areas, Text);
    internal static TeamTemplatePreference FromNote(TeamMemberNote note) =>
        new(note.Id, note.Created, note.Expires, note.Areas, note.Text);
}

internal sealed record TeamTemplateRight(string Holder, string DecisionKind, string Right,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Mode = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? OwnerKeptCardKinds = null);
internal sealed record TeamTemplateShape(IReadOnlyList<TeamTemplateMember> Members,
    IReadOnlyList<TeamRelation> Relations, IReadOnlyList<TeamTemplateRight> Rights);

internal sealed record TeamTemplate(int SchemaVersion, string Id, int Version, string Name, Guid SaveId, TeamTemplateShape Shape,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? Purpose = null)
{
    internal const string Root = "installation/team-templates/";
    internal TeamTemplateRef Reference => new(Id, Version);
    internal static string IdFor(string name) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(name.ToUpperInvariant())))[..24];
    internal static string PathFor(TeamTemplateRef reference) =>
        $"{Root}{reference.Id}/{reference.Version.ToString(CultureInfo.InvariantCulture)}.json";
    internal static TeamTemplate Parse(string content) => JsonSerializer.Deserialize<TeamTemplate>(content, TeamDefinition.Json)
        ?? throw new JsonException("A team template must be a JSON object.");
}

internal sealed record TeamTemplateOrigin(TeamTemplateRef Template, IReadOnlyDictionary<string, string> Members, Guid? PlacementId)
{
    internal static string PathFor(TeamScope scope) => scope.Path[..^"team.json".Length] + "team-template.json";
    internal static TeamTemplateOrigin Parse(string content) =>
        JsonSerializer.Deserialize<TeamTemplateOrigin>(content, TeamDefinition.Json) ?? throw new JsonException("Template origin is required.");
}

internal sealed class TeamTemplateValidator : IStudioDataValidator
{
    public bool Matches(string path) => path.Split('/') is ["installation", "team-templates", _, _]
        or ["workspaces", _, "team-template.json"] or ["workspaces", _, "projects", _, "team-template.json"];

    public string? Error(string path, string content)
    {
        try
        {
            if (!path.StartsWith(TeamTemplate.Root, StringComparison.Ordinal))
            {
                var origin = TeamTemplateOrigin.Parse(content);
                return (Valid(origin.Template) || ShippedTeamTemplates.Find(origin.Template) is not null)
                    && origin.Members.All(pair => pair.Key.Length > 0 && !string.IsNullOrWhiteSpace(pair.Value))
                    && origin.Members.Values.Distinct(StringComparer.Ordinal).Count() == origin.Members.Count
                    ? null : "Invalid team template origin.";
            }
            var template = TeamTemplate.Parse(content);
            if (template.SchemaVersion != 1 || template.SaveId == Guid.Empty || !Valid(template.Reference)
                || !ValidName(template.Name) || TeamTemplate.IdFor(template.Name) != template.Id
                || TeamTemplate.PathFor(template.Reference) != path)
                return "Invalid template identity, version or path.";
            return ShapeError(template.Shape);
        }
        catch (JsonException error) { return $"Invalid team template JSON. {error.Message}"; }
    }

    private static bool Valid(TeamTemplateRef reference) =>
        reference.Version > 0 && reference.Id.Length == 24 && reference.Id.All(Uri.IsHexDigit);

    internal static bool ValidName(string name) =>
        name.Length is >= 1 and <= 100 && name.Trim() == name && !name.Any(char.IsControl);

    internal static string? ShapeError(TeamTemplateShape shape)
    {
        if (shape.Members.Any(slot => slot is null || string.IsNullOrWhiteSpace(slot.Id) || slot.Id == TeamDecisionRight.Owner
            || string.IsNullOrWhiteSpace(slot.RoleId) || string.IsNullOrWhiteSpace(slot.Role)
            || slot.Settings.Scope?.Projects is not null
            || slot.OwnerPreferences.Count > TeamMemberNotesMarkdown.MaxNotes
            || slot.OwnerPreferences.Any(preference => preference is null || TeamMemberNotesMarkdown.Normalize(preference.Note) is null)
            || slot.OwnerPreferences.Select(preference => preference.Id).Distinct().Count() != slot.OwnerPreferences.Count))
            return "Invalid portable team member, settings or owner preferences.";
        if (shape.Rights.Any(right => right is null)) return "Every template right must be an object.";
        var identifiers = shape.Members.Select(member => member.Id).ToArray();
        var aliases = identifiers.Distinct(StringComparer.Ordinal).Select((id, index) => (id, handle: $"@member-{index}"))
            .ToDictionary(item => item.id, item => item.handle, StringComparer.Ordinal);
        aliases[TeamDecisionRight.Owner] = TeamDecisionRight.Owner;
        if (shape.Rights.Any(right => !aliases.ContainsKey(right.Holder)
            || (right.Holder == TeamDecisionRight.Owner || !TeamDefinitionValidator.CanDelegate(right.DecisionKind))
                && right.Right != TeamDecisionRight.OwnerOnly))
            return "A template right refers to a missing member or exceeds the owner's limits.";
        if (shape.Rights.GroupBy(right => (right.Holder, right.DecisionKind)).Any(group => group.Count() > 1))
            return "A template member has multiple rights for one decision kind.";
        var scope = new TeamScope("template", "template");
        var team = new TeamDefinition(1, identifiers, shape.Relations,
            shape.Rights.Select(right => new TeamDecisionRight(right.DecisionKind, right.Right, aliases[right.Holder], scope, right.Mode, right.OwnerKeptCardKinds)).ToArray());
        return TeamDefinitionValidator.CheckStructure(scope, team).FirstOrDefault()?.Message;
    }

    public StudioDataValidationError? CandidateError(IReadOnlyDictionary<string, string> previous,
        IReadOnlyDictionary<string, string> candidate)
    {
        foreach (var (path, content) in previous)
            if (path.StartsWith(TeamTemplate.Root, StringComparison.Ordinal) && candidate.GetValueOrDefault(path) != content)
                return new(path, "Published template versions are immutable. Add a new version file.");
        foreach (var (path, content) in candidate)
        {
            if (!path.EndsWith("/team-template.json", StringComparison.Ordinal) || !Matches(path)) continue;
            var reference = TeamTemplateOrigin.Parse(content).Template;
            if (ShippedTeamTemplates.Find(reference) is null && !candidate.ContainsKey(TeamTemplate.PathFor(reference)))
                return new(path, "The team origin must identify a version in the template catalog.");
        }
        return null;
    }
}
