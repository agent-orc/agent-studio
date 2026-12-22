using System.Text.Json;
using System.Text.Json.Serialization;
using AgentStudio.StudioData;

namespace AgentStudio.TeamMembers;

internal sealed record TeamScope(string WorkspaceId, string? ProjectId = null)
{
    internal string Path => ProjectId is null
        ? $"workspaces/{StudioDataRepository.Segment(WorkspaceId)}/team.json"
        : $"workspaces/{StudioDataRepository.Segment(WorkspaceId)}/projects/{StudioDataRepository.Segment(ProjectId)}/team.json";

    internal TeamScope Workspace => new(WorkspaceId);

    internal static TeamScope? FromPath(string path) => path.Split('/') switch
    {
        ["workspaces", var workspace, var file] when IsTeamFile(file) => new(workspace),
        ["workspaces", var workspace, "projects", var project, var file] when IsTeamFile(file) => new(workspace, project),
        _ => null,
    };

    private static bool IsTeamFile(string file) => file.StartsWith("team.", StringComparison.Ordinal);
}

internal sealed record TeamDefinition(
    int SchemaVersion,
    IReadOnlyList<string> Members,
    IReadOnlyList<TeamRelation> Relations,
    IReadOnlyList<TeamDecisionRight> Rights,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] JsonElement? NamingStrategy = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] decimal? WeeklyBudgetUsd = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyDictionary<string, TeamMemberSettings>? MemberSettings = null)
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
    };

    internal static TeamDefinition Parse(string content)
    {
        var definition = JsonSerializer.Deserialize<TeamDefinition>(content, Json)
            ?? throw new JsonException("A team definition must be a JSON object.");
        TeamMemberNamingStrategy.Parse(definition.NamingStrategy);
        return definition;
    }

    internal string? Top()
    {
        var reporting = Relations.Where(relation => relation?.Kind == TeamRelation.ReportsTo)
            .Select(relation => relation.From).ToHashSet(StringComparer.Ordinal);
        var roots = Members.Where(member => !reporting.Contains(member)).Take(2).ToArray();
        return roots is [var top] ? top : null;
    }
}

/// <summary>
/// Settings of one listed member, keyed by instance ID in <see cref="TeamDefinition.MemberSettings"/>.
/// Settings of an instance ID that the file does not list are ignored.
/// </summary>
internal sealed record TeamMemberSettings(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] TeamMemberChatSetting? Chat = null);

/// <summary>
/// The member's chat model (AGT-5166, owner decision E2): chats addressed to the
/// member run on it unless the person switched the conversation. The values must
/// be on the chat model allow-list; a missing effort takes the list's effort.
/// </summary>
internal sealed record TeamMemberChatSetting(string Cli, string Model,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Effort = null);

internal sealed record TeamRelation(string Kind, string From, string To,
    string? TargetTeam = null, string? What = null, string? When = null)
{
    internal const string ReportsTo = "reports-to";
    internal const string EscalatesTo = "escalates-to";
    internal const string SecondOpinionFor = "second-opinion-for";
    internal const string DecidesDisputesOf = "decides-disputes-of";
    internal const string Informs = "informs";
    internal const string HandsOffTo = "hands-off-to";

    internal bool IsWorkspaceEscalation => Kind == EscalatesTo && TargetTeam == "workspace";
}

internal sealed record TeamDecisionRight(string DecisionKind, string Right, string Holder, TeamScope Team,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Mode = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? OwnerKeptCardKinds = null)
{
    internal const string Shadow = "shadow";
    internal const string Act = "act";
    internal const string Alone = "alone";
    internal const string WithSecondOpinion = "with-second-opinion";
    internal const string UpwardOnly = "upward-only";
    internal const string OwnerOnly = "owner-only";
    internal const string Owner = "owner";
}

internal sealed record TeamDefinitionIssue(string Severity, string Code, string Message, params string[] MemberIds);
