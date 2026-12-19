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

    internal static string WorkspacePreferences(string workspace, string instance) =>
        $"workspaces/{StudioDataRepository.Segment(workspace)}/members/{StudioDataRepository.Segment(instance)}/owner-preferences.md";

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
    public bool Matches(string path) => path.Split('/') is ["workspaces", _, "projects", _, "members", _, "notes.md"]
        or ["workspaces", _, "members", _, "owner-preferences.md"];

    public string? Error(string path, string content)
    {
        try
        {
            var workspace = path.EndsWith("/owner-preferences.md", StringComparison.Ordinal);
            if (!workspace) TeamMemberNotesMarkdown.RequireHandle(path.Split('/')[5]);
            var notes = TeamMemberNotesMarkdown.Parse(content, enforceLimit: true);
            if (workspace && notes.Any(note => note.Kind != TeamMemberNote.OwnerPreference))
                return "Workspace preference files contain only owner preferences.";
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
