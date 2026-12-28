using AgentStudio.TeamMembers;

namespace AgentStudio.MorningRound;

/// <summary>
/// The answer of <c>GET /api/projects/{projectName}/morning-round</c>. Without a stored round the date is null
/// and there are no members. It carries references only; the page reads card titles and lanes live.
/// </summary>
public sealed record MorningRoundResponse(string ProjectId, DateOnly? Date, IReadOnlyList<RoundMember> Members);

/// <summary>Reads and stores the morning rounds of a project in the local days of its workspace.</summary>
internal sealed class MorningRoundService(MorningRoundStore store, TaskScannerService scanner, ProjectRegistry projects,
    WorkspaceSettingsService settings, TimeProvider? clock = null)
{
    /// <summary>The round of a day, by default the newest; null for an unknown project.</summary>
    internal MorningRoundResponse? Read(string projectName, DateOnly? date)
    {
        if (Project(projectName) is not { } project) return null;
        var day = store.Read(project.WorkspaceId, project.Id, date, Today(project));
        return new MorningRoundResponse(project.Id, day?.Date, day?.Members ?? []);
    }

    /// <summary>The project behind the name of a route; null for an unknown one.</summary>
    internal ProjectRecord? Project(string projectName) => ProjectWikiSourceResolver.ResolveProject(projectName, scanner, projects);

    /// <inheritdoc cref="MorningRoundStore.WriteText"/>
    internal IReadOnlyList<RoundTextRefusal> WriteText(ProjectRecord project, RoundTextV1 text, IReadOnlyList<RoundFact> sessionFacts)
        => store.WriteText(project.WorkspaceId, project.Id, text, sessionFacts, Today(project));

    /// <inheritdoc cref="MorningRoundStore.WriteState"/>
    internal bool WriteState(ProjectRecord project, DateOnly date, string roleId, string? instanceId, string state, string? reason = null)
        => store.WriteState(project.WorkspaceId, project.Id, date, roleId, instanceId, state, reason, Today(project));

    /// <summary>The stored round of a day, or null; the one a session of a later day compares itself with.</summary>
    internal RoundDay? Day(ProjectRecord project, DateOnly date) => store.Read(project.WorkspaceId, project.Id, date, Today(project));

    /// <summary>The current day in the time zone of the project's workspace.</summary>
    internal DateOnly Today(ProjectRecord project) => DateOnly.FromDateTime(
        TimeZoneInfo.ConvertTimeFromUtc((clock ?? TimeProvider.System).GetUtcNow().UtcDateTime, Zone(project)));

    internal TimeZoneInfo Zone(ProjectRecord project) => TeamMemberSchedulingService.WorkspaceZone(settings, project.WorkspaceId);
}
