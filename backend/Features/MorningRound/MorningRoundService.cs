using System.Text.Json.Serialization;
using AgentStudio.TeamMembers;

namespace AgentStudio.MorningRound;

/// <summary>
/// The answer of <c>GET /api/projects/{projectName}/morning-round</c>. Without a stored round the date is null
/// and there are no members. It carries references only; the page reads card titles and lanes live.
/// </summary>
public sealed record MorningRoundResponse(string ProjectId, DateOnly? Date, IReadOnlyList<RoundMember> Members)
{
    /// <inheritdoc cref="RoundDay.Objections"/>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RoundObjections? Objections { get; init; }
}

/// <summary>Reads and stores the morning rounds of a project in the local days of its workspace.</summary>
internal sealed class MorningRoundService(MorningRoundStore store, TaskScannerService scanner, ProjectRegistry projects,
    WorkspaceSettingsService settings, RoundSpeechSignal speech, TimeProvider? clock = null, RoundBoardService? board = null,
    ILogger<MorningRoundService>? logger = null) : IHostedService
{
    /// <summary>How long a stopping Studio waits for <see cref="RoundEnd"/>, so a source that hangs leaves time for the other services.</summary>
    internal static readonly TimeSpan StopWait = TimeSpan.FromSeconds(5);

    private readonly object _endGate = new();
    private readonly CancellationTokenSource _endStopped = new();
    private bool _stopping;

    /// <summary>The unfinished writes of the board's values after the last member; they run beside the round.</summary>
    internal Task RoundEnd { get; private set; } = Task.CompletedTask;

    /// <summary>The round of a day, by default the newest; null for an unknown project.</summary>
    internal MorningRoundResponse? Read(string projectName, DateOnly? date)
    {
        if (FindProject(projectName) is not { } project) return null;
        var day = Read(project, date);
        return new MorningRoundResponse(project.Id, day?.Date, day?.Members ?? []) { Objections = day?.Objections };
    }

    /// <inheritdoc cref="MorningRoundStore.Read"/>
    internal RoundDay? Read(ProjectRecord project, DateOnly? date)
        => store.Read(project.WorkspaceId, project.Id, date, Today(project));

    /// <summary>The project behind the name of a route; null for an unknown one.</summary>
    internal ProjectRecord? FindProject(string projectName) => ProjectWikiSourceResolver.ResolveProject(projectName, scanner, projects);

    /// <inheritdoc cref="MorningRoundStore.WriteText"/>
    /// <remarks>A stored text wakes the preparation of its sound, which runs in the background.</remarks>
    internal IReadOnlyList<RoundTextRefusal> WriteText(ProjectRecord project, RoundTextV1 text, IReadOnlyList<RoundFact> sessionFacts)
    {
        var refusals = store.WriteText(project.WorkspaceId, project.Id, text, sessionFacts, Today(project));
        if (refusals.Count == 0)
        {
            speech.Wake();
            EndRound(project, text.Date);
        }
        return refusals;
    }

    /// <inheritdoc cref="MorningRoundStore.WriteObjection"/>
    internal IReadOnlyList<RoundTextRefusal> WriteObjection(ProjectRecord project, DateOnly date, string instanceId,
        RoundObjection? objection, IReadOnlyList<RoundFact> sessionFacts)
        => store.WriteObjection(project.WorkspaceId, project.Id, date, instanceId, objection, sessionFacts, Today(project));

    /// <inheritdoc cref="MorningRoundStore.WriteObjections"/>
    internal void WriteObjections(ProjectRecord project, DateOnly date, RoundObjections objections)
        => store.WriteObjections(project.WorkspaceId, project.Id, date, objections, Today(project));

    /// <inheritdoc cref="MorningRoundStore.WriteState"/>
    internal bool WriteState(ProjectRecord project, DateOnly date, string roleId, string? instanceId, string state, string? reason = null)
    {
        var stored = store.WriteState(project.WorkspaceId, project.Id, date, roleId, instanceId, state, reason, Today(project));
        if (stored) EndRound(project, date);
        return stored;
    }

    /// <summary>A round of today ends when none of the six roles is missing or still running.</summary>
    private void EndRound(ProjectRecord project, DateOnly date)
    {
        if (board is null || date != Today(project)) return;
        var members = store.Read(project.WorkspaceId, project.Id, date, date)?.Members ?? [];
        if (!RoundWidgetCatalog.Roles.All(role => members.Any(member => member.RoleId == role.RoleId))
            || members.Any(member => member.State == RoundMemberStates.Running)) return;
        lock (_endGate)
        {
            // Nobody would wait for a write that starts now; the board keeps the values it has.
            if (_stopping) return;
            var write = Task.Run(() => RecordEndAsync(board, project));
            RoundEnd = RoundEnd.IsCompleted ? write : Task.WhenAll(RoundEnd, write);
        }
    }

    private async Task RecordEndAsync(RoundBoardService values, ProjectRecord project)
    {
        try
        {
            await values.RecordRoundEnd(project, _endStopped.Token);
        }
        catch (OperationCanceledException) when (_endStopped.IsCancellationRequested)
        {
            logger?.LogWarning("morning-round-end-values-not-stored project={Project}; Studio stopped before its sources were read", project.Id);
        }
        catch (Exception exception)
        {
            // The round is stored; the board keeps the values of its first read of the day.
            logger?.LogError(exception, "morning-round-end-values-not-stored project={Project}", project.Id);
        }
    }

    Task IHostedService.StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>Waits for the values of an ended round. After it returns, nothing writes them any more.</summary>
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        Task open;
        lock (_endGate)
        {
            _stopping = true;
            open = RoundEnd;
        }
        try
        {
            await open.WaitAsync(StopWait, clock ?? TimeProvider.System, cancellationToken);
        }
        catch (Exception exception) when (exception is TimeoutException or OperationCanceledException)
        {
            // The cancelled write logs what is missing. It ends without waiting for its sources.
            await _endStopped.CancelAsync();
            await open;
        }
    }

    /// <summary>The current day in the time zone of the project's workspace.</summary>
    internal DateOnly Today(ProjectRecord project) => DateOnly.FromDateTime(
        TimeZoneInfo.ConvertTimeFromUtc((clock ?? TimeProvider.System).GetUtcNow().UtcDateTime, Zone(project)));

    internal TimeZoneInfo Zone(ProjectRecord project) => TeamMemberSchedulingService.WorkspaceZone(settings, project.WorkspaceId);
}
