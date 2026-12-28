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
        if (ProjectWikiSourceResolver.ResolveProject(projectName, scanner, projects) is not { } project) return null;
        var day = store.Read(project.WorkspaceId, project.Id, date, Today(project));
        return new MorningRoundResponse(project.Id, day?.Date, day?.Members ?? []);
    }

    /// <inheritdoc cref="MorningRoundStore.WriteText"/>
    internal IReadOnlyList<RoundTextRefusal> WriteText(ProjectRecord project, RoundTextV1 text, IReadOnlyList<RoundFact> sessionFacts)
        => store.WriteText(project.WorkspaceId, project.Id, text, sessionFacts, Today(project));

    /// <inheritdoc cref="MorningRoundStore.WriteState"/>
    internal bool WriteState(ProjectRecord project, DateOnly date, string roleId, string? instanceId, string state, string? reason = null)
        => store.WriteState(project.WorkspaceId, project.Id, date, roleId, instanceId, state, reason, Today(project));

    private DateOnly Today(ProjectRecord project) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(
        (clock ?? TimeProvider.System).GetUtcNow().UtcDateTime, TeamMemberSchedulingService.WorkspaceZone(settings, project.WorkspaceId)));
}
