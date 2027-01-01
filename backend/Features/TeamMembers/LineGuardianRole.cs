using System.Text.Json;

namespace AgentStudio.TeamMembers;

/// <summary>The guardian uses the DS-5 role contract, independent of dispatcher strategies.</summary>
public static class LineGuardianRole
{
    public static JsonElement Descriptor { get; } = LoadDescriptor();
    public static JsonElement Rights { get; } = Load("grants");
    private static JsonElement LoadDescriptor()
    {
        var descriptor = Load("role");
        AgentRoleDescriptorJson.Read<AgentRoleDescriptorV1>(descriptor, fromPolicy: true);
        return descriptor;
    }

    private static JsonElement Load(string name)
    {
        using var stream = typeof(LineGuardianRole).Assembly.GetManifestResourceStream(
            $"Policies.team-members.line-guardian.{name}.v1.json")!;
        using var document = JsonDocument.Parse(stream);
        return document.RootElement.Clone();
    }
}
