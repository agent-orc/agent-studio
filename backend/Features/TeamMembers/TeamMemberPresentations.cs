using System.Text.Json;
using System.Text.Json.Serialization;
using AgentStudio.StudioData;

namespace AgentStudio.TeamMembers;

/// <summary>What a page shows of a member's presentation: the line under the name and the address of the picture.</summary>
public sealed record TeamMemberPresentationView(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Line = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? PortraitUrl = null);

/// <summary>The presentation a team file sets for its members (AGT-5549), read by the round, the Team page and the chat.</summary>
public interface ITeamMemberPresentations
{
    /// <summary>The presentations that apply in a project, or in the workspace without one.</summary>
    TeamMemberPresentationLookup For(string workspaceId, string? projectId);
}

/// <summary>One read of the published team files for one place. A member without values has none.</summary>
public sealed class TeamMemberPresentationLookup
{
    internal static readonly TeamMemberPresentationLookup None = new(StudioDataSnapshot.Empty.Files, "none", null);

    private readonly IReadOnlyDictionary<string, string> _files;
    private readonly string _workspaceId;
    private readonly TeamMemberSettingLookup _settings;

    internal TeamMemberPresentationLookup(IReadOnlyDictionary<string, string> files, string workspaceId, string? projectId)
    {
        (_files, _workspaceId) = (files, workspaceId);
        _settings = new(files, workspaceId, projectId);
    }

    public TeamMemberPresentationView? View(string instanceId)
    {
        if (Find(instanceId) is not { } presentation) return null;
        var url = presentation.Portrait is { } portrait && _files.ContainsKey(TeamPortrait.PathFor(_workspaceId, portrait))
            ? TeamPortrait.UrlFor(_workspaceId, portrait) : null;
        return presentation.Line is null && url is null ? null : new(presentation.Line, url);
    }

    /// <summary>The note about wording for a place; null when the member has no voice and no answer length there.</summary>
    public string? StyleNote(string instanceId, TeamMemberPlaceOfAnswer place) => TeamMemberStyleNote.For(Find(instanceId), place);

    /// <summary>The same note as if the member had <paramref name="voice"/>, or none when it is null.</summary>
    internal string? StyleNoteWith(string instanceId, string? voice, TeamMemberPlaceOfAnswer place) =>
        TeamMemberStyleNote.For((Find(instanceId) ?? new()) with { Voice = voice }, place);

    /// <summary>The voice, the speed and the length a member has in the spoken round; null for what the team file leaves open.</summary>
    internal (string? Voice, decimal? Rate, int? Parts) Speech(string instanceId)
    {
        var presentation = Find(instanceId);
        return (presentation?.Speech?.Voice, presentation?.Speech?.Rate, presentation?.AnswerLength?.Round);
    }

    private TeamMemberPresentation? Find(string instanceId) => _settings.Find(instanceId, settings => settings.Presentation);
}

internal sealed class TeamMemberPresentations(StudioProjectData data, ILogger<TeamMemberPresentations> logger) : ITeamMemberPresentations
{
    public TeamMemberPresentationLookup For(string workspaceId, string? projectId)
    {
        try
        {
            return new(data.Published().Files, workspaceId, projectId);
        }
        // The look of a member never keeps a page or an answer from appearing.
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            logger.LogWarning(error, "team-member-presentation-unreadable workspace={Workspace} project={Project}", workspaceId, projectId);
            return TeamMemberPresentationLookup.None;
        }
    }

    /// <summary>
    /// The members with what a page shows of them: in the named project, or each in the place it holds.
    /// </summary>
    internal static IReadOnlyList<TeamMemberActivationV1> Attach(ITeamMemberPresentations presentations, string workspaceId,
        IReadOnlyList<TeamMemberActivationV1> members, string? projectId = null)
    {
        var lookups = new Dictionary<string, TeamMemberPresentationLookup>(StringComparer.Ordinal);
        return members.Select(member =>
        {
            var project = projectId ?? (member.Place is { Kind: TeamMemberPlaces.Project } place ? place.Id : null);
            if (!lookups.TryGetValue(project ?? "", out var lookup))
                lookups.Add(project ?? "", lookup = presentations.For(workspaceId, project));
            return lookup.View(member.InstanceId ?? member.TeamMemberId) is { } view ? member with { Presentation = view } : member;
        }).ToArray();
    }
}
