using System.Text.Json;
using AgentStudio.Runner;
using AgentStudio.StudioData;

namespace AgentStudio.TeamMembers;

/// <summary>The chat model a team file sets for a member (AGT-5166), read by the member chat.</summary>
public interface ITeamMemberChatModels
{
    ChatModelChoice? Find(string workspaceId, string? projectId, string instanceId);
}

/// <summary>
/// Reads a member's chat model from the published team files (AGT-5166): the
/// project team first, then the workspace team. A member without a setting,
/// or a data repository that cannot be read, has no chat model, so the chat
/// applies the allow-list default.
/// </summary>
internal sealed class TeamMemberChatModels(StudioDataRepository data, ILogger<TeamMemberChatModels> logger)
    : ITeamMemberChatModels
{
    public ChatModelChoice? Find(string workspaceId, string? projectId, string instanceId)
    {
        try
        {
            var snapshot = data.Published ?? data.ReadSnapshot(refreshRemote: false);
            return Find(snapshot.Files, workspaceId, projectId, instanceId);
        }
        catch (Exception error) when (error is IOException or JsonException or InvalidOperationException)
        {
            logger.LogWarning(error, "team-member-chat-model-unreadable workspace={Workspace} project={Project} member={Member}",
                workspaceId, projectId, instanceId);
            return null;
        }
    }

    internal static ChatModelChoice? Find(IReadOnlyDictionary<string, string> files,
        string workspaceId, string? projectId, string instanceId)
    {
        TeamScope[] scopes = projectId is null ? [new(workspaceId)] : [new(workspaceId, projectId), new(workspaceId)];
        foreach (var scope in scopes)
        {
            if (!files.TryGetValue(scope.Path, out var content)) continue;
            var team = TeamDefinition.Parse(content);
            if (team.Members.Contains(instanceId, StringComparer.Ordinal)
                && team.MemberSettings?.GetValueOrDefault(instanceId)?.Chat is { } chat)
                return new(chat.Cli, chat.Model, chat.Effort);
        }
        return null;
    }
}
