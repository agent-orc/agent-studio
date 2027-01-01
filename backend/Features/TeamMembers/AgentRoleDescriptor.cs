using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace AgentStudio.TeamMembers;

public record AgentRoleDescriptorV1(int SchemaVersion, string Id)
{
    [DisallowNull, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<RoleSkillDeclaration>? Skills { get; init; }
}

public sealed record DeveloperRoleDescriptorV1(int SchemaVersion, string Id, string Revision, string Kind, string Charter)
    : AgentRoleDescriptorV1(SchemaVersion, Id);

public static class AgentRoleDescriptorJson
{
    // Legacy role policies have role-specific fields beyond the shared envelope.
    private static readonly JsonSerializerOptions Options = new(TeamMemberDescriptorJson.Options)
    {
        TypeInfoResolver = new DefaultJsonTypeInfoResolver
        {
            Modifiers =
            {
                type =>
                {
                    if (typeof(AgentRoleDescriptorV1).IsAssignableFrom(type.Type))
                        type.UnmappedMemberHandling = JsonUnmappedMemberHandling.Skip;
                },
            },
        },
    };

    public static T Read<T>(JsonElement json) where T : AgentRoleDescriptorV1
        => Read<T>(json, fromPolicy: false);

    internal static T Read<T>(JsonElement json, bool fromPolicy) where T : AgentRoleDescriptorV1
    {
        var role = json.Deserialize<T>(Options) ?? throw new JsonException("An Agent role descriptor is a JSON object.");
        var errors = new List<string>();
        if (role.SchemaVersion != 1) errors.Add("schemaVersion must be 1.");
        if (!RoleSkillValidator.IsRoleId(role.Id))
            errors.Add("id must be a lowercase slug of at most 64 characters.");
        RoleSkillValidator.Validate(role.Skills, errors, fromPolicy);
        if (errors.Count > 0) throw new JsonException(string.Join(" ", errors));
        return role;
    }

    public static T ReadBuiltIn<T>(string id) where T : AgentRoleDescriptorV1
    {
        using var stream = typeof(AgentRoleDescriptorJson).Assembly
            .GetManifestResourceStream($"Policies.team-members.{id}.role.v1.json")
            ?? throw new InvalidOperationException($"Agent role '{id}' is missing.");
        using var document = JsonDocument.Parse(stream);
        return Read<T>(document.RootElement, fromPolicy: true);
    }
}
