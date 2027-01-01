using System.Collections.Concurrent;
using AgentStudio.Clients;
using AgentStudio.Deploy;
using AgentStudio.Diagnostics;
using AgentStudio.Pipeline;
using AgentStudio.Projects;
using AgentStudio.Registry;
using AgentStudio.Runner;
using AgentStudio.Runtime;
using AgentStudio.Security;

namespace AgentStudio.Operator;

/// <summary>
/// Joins existing read models for <c>GET /api/operator/now</c>: the published
/// board, the attention list, the host snapshots, the instance deploy record,
/// the pending crash recoveries, the figures of the quick changes and the quota cache. It never refreshes the task index. Each part fails on
/// its own and is then named as unavailable.
/// </summary>
internal sealed class OperatorNowReader(TaskScannerService scanner, TimelineLog timeline, PipelineExecutionLog pipeline,
    TaskLiveStatusProjection liveStatus, OperatorAttentionReadModel attention, ApiStallDetector stalls,
    V1ReviewExecutorRegistry executors, ClientIdentityStore clients, InstanceDeployService instance, BuildIdentity identity,
    QuotaService quota, CrashRecoveryService recovery, QuickChangeFigures figures, ProjectRegistry projects, WorkspaceRegistry workspaces, WorkspaceSettingsService workspaceSettings,
    TimeProvider clock, ILogger<OperatorNowReader> logger)
{
    /// <summary>
    /// Completion time per card folder. An entry holds as long as the card stays
    /// in its lane, so only a card that moved since the last read opens its timeline.
    /// </summary>
    private readonly ConcurrentDictionary<string, (string State, DateTime EnteredAt, DateTime? CompletedAt)> _completions =
        new(StringComparer.Ordinal);

    private sealed record CardPart(IReadOnlyList<NowRunningCard> Running, int Waiting, int InReview, int Ready);

    public Task<OperatorNowResponse> ReadAsync(HttpContext context, CancellationToken ct)
        => ReadAsync(context, context.Items[AccessSecurityMiddleware.RequestAccessItem] is not RequestAccess access
                || access.Allows(IamPermissions.WorkspaceOperate, PermissionTarget.WorkspaceWide),
            project => ProjectAccessAuthorization.AllowsTasks(context, [project], IamPermissions.ProjectRead, projects), ct);

    /// <summary>The same answer for a reader without a request (AGT-5594): the cards of the projects it allows.</summary>
    /// <param name="installation">Whether the facts of the installation belong to the answer: its version, hosts and subscriptions.</param>
    internal async Task<OperatorNowResponse> ReadAsync(AccessViewer viewer, bool installation, Func<string, bool> allowsProject, CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var unavailable = new List<string>();
        var allowed = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        bool Allows(string project)
        {
            if (!allowed.TryGetValue(project, out var allows))
                allowed[project] = allows = allowsProject(project);
            return allows;
        }

        var zone = Part("timeZone", () => Zone(workspaces, workspaceSettings), unavailable) ?? TimeZoneInfo.Utc;
        var board = scanner.TryGetPublishedBoard();
        var cards = Part("running", () => board is null ? null : Cards(board, Allows, now), unavailable);
        if (cards is null) unavailable.Add("counts");
        var days = Part("days", () => board is null ? null : Days(board, Allows, now, zone), unavailable);
        var health = await HealthAsync(viewer, installation, cards?.Ready ?? 0, now, unavailable, ct);
        var version = Part("version", () => OperatorNowProjection.Version(
            instance.SourceProject is { } source && (installation || Allows(source)) ? instance.View(source) : null,
            identity.Version, identity.Commit), unavailable);
        // Subscriptions belong to the installation: a project reader gets none, which is not a failure.
        var subscriptions = !installation ? []
            : Part("subscriptions", () => OperatorNowProjection.Subscriptions(quota.GetWithBackgroundRefresh(ct), now), unavailable);
        var recoveries = !installation ? null : Part("recoveries", () => recovery.GetPendingOrphanRecoveries(), unavailable);
        var quickChanges = Part("quickChanges", () => OperatorNowProjection.Sureness(projects.List()
            .Where(project => !project.Archived && Allows(project.DisplayName))
            .Select(project => (project.DisplayName, figures.Read(project.DisplayName)))), unavailable);

        return new(now, zone.Id, health,
            cards is null ? null : new(cards.Running.Count, cards.Waiting, cards.InReview, days?[^1].Finished),
            days, cards?.Running.Take(OperatorNowProjection.MaxRunning).ToArray(), version, subscriptions, unavailable)
        {
            Recoveries = recoveries is null ? null : OperatorNowProjection.Recoveries(recoveries),
            QuickChanges = quickChanges,
        };
    }

    private CardPart Cards(TaskIndexPublication board, Func<string, bool> allows, DateTime now)
    {
        var ready = 0;
        var active = new List<TaskInfo>();
        foreach (var task in board.Live)
        {
            if (task.State is not (TaskStates.Ready or TaskStates.Progress or TaskStates.AutoReview)
                || task.Fixture || !allows(task.ProjectName)) continue;
            if (task.State != TaskStates.Ready) active.Add(task);
            else if (task.OperatorPark is null) ready++;
        }
        var live = liveStatus.BuildLookup(active, publishedRunnerStatus: true);
        var running = active.Select(task => OperatorNowProjection.Running(new(task, ProjectName(task),
                live.GetValueOrDefault(task.TaskKey), pipeline.Read(task.FolderPath)), now)).OfType<NowRunningCard>()
            .OrderByDescending(card => card.Steps[^1].StartedAt).ThenBy(card => card.Key, StringComparer.Ordinal).ToArray();
        return new(running, OperatorNowProjection.Waiting(ready, active, running.Length),
            active.Count(task => task.State == TaskStates.AutoReview), ready);
    }

    private IReadOnlyList<NowDay> Days(TaskIndexPublication board, Func<string, bool> allows, DateTime now, TimeZoneInfo zone)
    {
        var days = OperatorNowProjection.Days(now, zone);
        // A card enters its present lane at or after its completion, so an
        // older entry cannot belong to a completion inside the seven days.
        var recent = board.Live.Where(task => task.State == TaskStates.Completed).Concat(board.Archive)
            .Where(task => Utc(task.EnteredLaneAt) >= days[0].StartUtc && !task.Fixture).ToArray();
        var kept = recent.Select(task => task.FolderPath).ToHashSet(StringComparer.Ordinal);
        foreach (var folder in _completions.Keys.Where(folder => !kept.Contains(folder))) _completions.TryRemove(folder, out _);
        var completed = recent.Where(task => allows(task.ProjectName)).Select(CompletedAt).OfType<DateTime>().ToArray();
        return OperatorNowProjection.Finished(days, completed);
    }

    private DateTime? CompletedAt(TaskInfo task)
    {
        if (_completions.TryGetValue(task.FolderPath, out var known)
            && known.State == task.State && known.EnteredAt == task.EnteredLaneAt) return known.CompletedAt;
        CompletionAnchors.Result anchors;
        try
        {
            anchors = CompletionAnchors.Find(timeline.ReadAll(task.FolderPath));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Not kept, so the next read tries again; the lane entry counts until then.
            logger.LogWarning(exception, "operator-now-timeline-read-failed card={Card}", task.Id);
            return CompletionAnchors.CompletedAt(task, new([], []));
        }
        var completedAt = CompletionAnchors.CompletedAt(task, anchors);
        // The board can publish a move before the timeline has its row.
        if (anchors.LastReal is not null || task.State == TaskStates.Archive)
            _completions[task.FolderPath] = (task.State, task.EnteredLaneAt, completedAt);
        return completedAt;
    }

    private async Task<NowHealth?> HealthAsync(AccessViewer viewer, bool installation, int ready, DateTime now,
        List<string> unavailable, CancellationToken ct)
    {
        var missing = new List<string>();
        IReadOnlyList<OperatorAttentionItem>? items = null;
        try
        {
            items = (await attention.Read(viewer, ct)).Items;
        }
        // A source's own timeout is a missing part; only a caller that left ends the read.
        catch (Exception exception) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(exception, "operator-now-part-unavailable part=attention");
            missing.Add("attention");
        }
        // The server, its hosts and their load are facts of the installation.
        var hosts = installation ? Part("hosts", () => OperatorNowProjection.Hosts(now, clients.ListPublished().ToArray(),
            executors.ListCapabilitySnapshots()), missing) : null;
        var stalled = installation && Part("stalls", () => stalls.Snapshot().Recent, missing) is { } recent
            && OperatorNowProjection.Stalled(recent.Select(stall => stall.DetectedAtUtc.UtcDateTime), now);
        // Without every source "good" would be a guess, so the page says that a check is missing.
        if (missing.Count > 0) unavailable.Add("health");
        if (items is null && hosts is null) return null;
        return OperatorNowProjection.Health(items ?? [], hosts, stalled, ready,
            name => projects.FindByIdOrDisplayName(name)?.DisplayName ?? name);
    }

    /// <summary>The zone the workspace counts its days in; UTC while none is set.</summary>
    internal static TimeZoneInfo Zone(WorkspaceRegistry workspaces, WorkspaceSettingsService workspaceSettings)
        => OperatorTimeZone.Read(workspaces, workspaceSettings);

    private string ProjectName(TaskInfo task)
        => (projects.FindByStorageLocation(task.WatchPath) ?? projects.FindByIdOrDisplayName(task.ProjectName))?.DisplayName
            ?? task.ProjectName;

    private T? Part<T>(string name, Func<T?> read, List<string> unavailable) where T : class
    {
        try
        {
            if (read() is { } value) return value;
        }
        catch (Exception exception)
        {
            // These reads take no request token, so a cancellation here is a source's own timeout.
            logger.LogWarning(exception, "operator-now-part-unavailable part={Part}", name);
        }
        unavailable.Add(name);
        return null;
    }

    private static DateTime Utc(DateTime value)
        => value.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(value, DateTimeKind.Utc) : value.ToUniversalTime();
}
