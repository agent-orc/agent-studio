using System.Text.Json;
using AgentStudio.StudioData;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.TeamMembers;

internal static class TeamMemberNotesData
{
    internal static readonly string[] LegacyRoots =
        [TeamMemberNotesMarkdown.Root, TeamMemberDataNames.CurrentToken(TeamMemberNotesMarkdown.Root)];

    internal static string LegacyQueueRef(string project) => "refs/agent-studio/persona-notes/" + project;

    internal static string PathFor(string workspace, string project, string handle)
    {
        TeamMemberNotesMarkdown.RequireHandle(handle);
        return $"workspaces/{StudioDataRepository.Segment(workspace)}/projects/{StudioDataRepository.Segment(project)}/members/{handle}/notes.md";
    }

    internal static string ReceiptPath(string workspace, string project) =>
        $"installation/migrations/team-member-notes/{StudioDataRepository.Segment(workspace)}/{StudioDataRepository.Segment(project)}.json";

    internal static string? LegacyHandle(string path)
    {
        var segments = path.Split('/');
        return segments is [".agent-studio", _, var handle, "notes.md"] &&
            LegacyRoots.Contains(string.Join('/', segments[..2]), StringComparer.Ordinal) &&
            TeamMemberNotesMarkdown.IsHandle(handle) ? handle : null;
    }

    internal static Dictionary<string, string> ReadReceipt(string content)
    {
        try
        {
            var entries = JsonSerializer.Deserialize<Dictionary<string, string>>(content);
            if (entries is not null && entries.Count > 0 && entries.All(pair =>
                LegacyHandle(pair.Key) is not null && pair.Value is { Length: 40 or 64 } id && id.All(Uri.IsHexDigit)))
                return entries;
        }
        catch (JsonException error)
        {
            throw new TeamMemberNotesFormatException("The legacy notes migration receipt is invalid.", error);
        }
        throw new TeamMemberNotesFormatException("The legacy notes migration receipt has an invalid path or Git object ID.");
    }
}

internal sealed class TeamMemberNotesDataValidator : IStudioDataValidator
{
    public bool Matches(string path) => path.Split('/') is ["workspaces", _, "projects", _, "members", _, "notes.md"];

    public string? Error(string path, string content)
    {
        try
        {
            TeamMemberNotesMarkdown.RequireHandle(path.Split('/')[5]);
            TeamMemberNotesMarkdown.Parse(content, enforceLimit: true);
            return null;
        }
        catch (IOException error) { return error.Message; }
    }
}

internal sealed class TeamMemberNotesMigrationValidator : IStudioDataValidator
{
    public bool Immutable => true;
    public bool Matches(string path) => path.Split('/') is ["installation", "migrations", "team-member-notes", _, _];

    public string? Error(string path, string content)
    {
        try { TeamMemberNotesData.ReadReceipt(content); return null; }
        catch (TeamMemberNotesFormatException error) { return error.Message; }
    }
}
