using System.Collections.Concurrent;
using AgentStudio.Operator;
using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.Shared;

namespace AgentStudio.TeamMembers;

internal sealed record FleetObservationScope(ProjectRecord Project, TeamMemberActivationV1 Activation, string Actor);

/// <summary>The decision stream wakes a current-fact read. Startup and gaps use the same reconciliation.</summary>
internal sealed class FleetOperatorSubscriber(OperatorDecisionLog decisions, IFleetOperatorFacts facts,
    FleetOperatorJournal journal, FleetOperatorScope scope, FleetDiagnosisGrounds grounds, TimeProvider clock,
    ILogger<FleetOperatorSubscriber> logger) : BackgroundService
{
    private static readonly TimeSpan ReconciliationInterval = TimeSpan.FromMinutes(1);
    private readonly Dictionary<(string Workspace, string TeamMember, string Project), TeamMemberActivationEventV1?> _observed = [];
    private DateTimeOffset _reconcileAt = DateTimeOffset.MinValue;
    private long _cursor;

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
        => Task.WhenAll(ObserveAsync(stoppingToken), RemindAsync(stoppingToken));

    private async Task ObserveAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ReconcileAsync(stoppingToken);
                await decisions.WaitForAppendAsync(_cursor, TimeSpan.FromSeconds(1), stoppingToken);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                logger.LogWarning(error, "Fleet operator reconciliation failed at cursor {Cursor}", _cursor);
                await Task.Delay(TimeSpan.FromSeconds(1), clock, stoppingToken);
            }
        }
    }

    private async Task RemindAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(ReconciliationInterval, clock);
        do
        {
            await ReconcileRemindersAsync(stoppingToken);
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    internal Task ReconcileRemindersAsync(CancellationToken ct)
        => Parallel.ForEachAsync(scope.Active(), new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = 4 },
            async (item, cancellation) =>
            {
                try { await journal.RemindAsync(item, () => scope.StillAuthorized(item), cancellation); }
                catch (Exception error) when (!cancellation.IsCancellationRequested)
                {
                    logger.LogWarning(error, "Fleet operator reminder reconciliation failed for project {ProjectId}", item.Project.Id);
                }
            });

    internal async Task ReconcileAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var scopes = scope.Active();
        var activeKeys = scopes.Select(Key).ToHashSet();
        grounds.Retain(activeKeys);
        foreach (var key in _observed.Keys.Where(key => !activeKeys.Contains(key)).ToArray()) _observed.Remove(key);
        if (scopes.Count == 0)
        {
            _cursor = decisions.Head;
            _reconcileAt = now;
            return;
        }

        var page = decisions.Read(_cursor, 256, row => FleetOperatorPolicy.EventArea(row.Type) is not null);
        var periodic = now >= _reconcileAt;
        var selected = scopes.Where(item => periodic || page.Gap ||
            !_observed.TryGetValue(Key(item), out var previous) || previous != item.Activation.History.LastOrDefault() ||
            page.Events.Any(row => Affects(row, item))).ToArray();

        await Parallel.ForEachAsync(selected, new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = 4 },
            async (item, cancellation) =>
            {
                var current = await facts.ReadAsync(item.Project, item.Activation, now.UtcDateTime, cancellation);
                if (page.Gap && TeamMemberGroundsPolicy.AllowsArea(item.Activation, FleetOperatorPolicy.Cursor))
                {
                    var gap = FleetFact.From(FleetOperatorPolicy.Cursor, "decision-cursor", "operator-decisions",
                        now.UtcDateTime, "gap", FleetAdviceKind.Wait, FleetOperatorPolicy.RoleId,
                        "Reconcile the current sources across the missing decision history.",
                        new { after = _cursor, page.Oldest }, measured: false);
                    await Record(gap);
                }
                var unresolved = new List<TeamMemberGroundsSourceV1>();
                foreach (var fact in current.Where(fact => TeamMemberGroundsPolicy.AllowsArea(item.Activation, fact.Area)
                    && (fact.Host is null || TeamMemberGroundsPolicy.AllowsHost(item.Activation, fact.Host)))
                    .DistinctBy(fact => (fact.Area, fact.Subject, fact.Revision)))
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (await Record(fact) is { } source) unresolved.Add(source);
                }
                if (scope.StillAuthorized(item)) grounds.Set(item, unresolved, now);

                Task<TeamMemberGroundsSourceV1?> Record(FleetFact fact)
                    => journal.RecordAsync(item.Project, item.Actor, item.Activation.ActivatedBy, fact,
                        () => scope.StillAuthorized(item), cancellation);
            });

        foreach (var item in selected) _observed[Key(item)] = item.Activation.History.LastOrDefault();
        _cursor = page.Cursor;
        if (periodic || page.Gap) _reconcileAt = now + ReconciliationInterval;
    }

    private static bool Affects(OperatorDecisionEvent row, FleetObservationScope item)
        => FleetOperatorPolicy.EventArea(row.Type) is { } area && TeamMemberGroundsPolicy.AllowsArea(item.Activation, area)
            && (row.Project is null || SameProject(item.Project, row.Project));

    internal static bool SameProject(ProjectRecord project, string key)
        => string.Equals(project.Id, key, StringComparison.OrdinalIgnoreCase)
            || string.Equals(project.DisplayName, key, StringComparison.OrdinalIgnoreCase);

    internal static (string Workspace, string TeamMember, string Project) Key(FleetObservationScope item)
        => (item.Project.WorkspaceId, item.Activation.TeamMemberId, item.Project.Id);
}

internal sealed class FleetOperatorScope(WorkspaceRegistry workspaces, ProjectRegistry projects,
    TeamMemberActivationStore activations, AccessSecurityStore security)
{
    internal IReadOnlyList<FleetObservationScope> Active()
    {
        var registered = projects.List().Where(project => !project.Archived).ToLookup(project => project.WorkspaceId);
        return workspaces.List().SelectMany(workspace =>
            activations.List(workspace.Id).TeamMembers.Select(entry => entry.Activation).OfType<TeamMemberActivationV1>()
                .Where(FleetOperatorPolicy.Observes)
                .SelectMany(activation => Projects(workspace.Id, activation))).ToArray();

        IEnumerable<FleetObservationScope> Projects(string workspace, TeamMemberActivationV1 activation)
        {
            if (security.FindTeamMemberPrincipal(workspace, activation.TeamMemberId) is not { DisabledAt: null } principal) yield break;
            foreach (var project in registered[workspace].Where(project =>
                         TeamMemberGroundsPolicy.AllowsProject(activation, project.Id, project.DisplayName)))
                yield return new(project, activation, principal.Id);
        }
    }

    internal bool StillAuthorized(FleetObservationScope item)
    {
        var current = activations.List(item.Project.WorkspaceId).TeamMembers
            .FirstOrDefault(teamMember => teamMember.Id == item.Activation.TeamMemberId)?.Activation;
        return current is not null && FleetOperatorPolicy.Observes(current)
            && current.ActivationRevision == item.Activation.ActivationRevision
            && current.History.LastOrDefault() == item.Activation.History.LastOrDefault()
            && security.FindTeamMemberPrincipal(item.Project.WorkspaceId, current.TeamMemberId) is { DisabledAt: null } principal
            && principal.Id == item.Actor
            && projects.FindById(item.Project.Id) is { Archived: false } project
            && project.WorkspaceId == item.Project.WorkspaceId && project.DisplayName == item.Project.DisplayName
            && TeamMemberGroundsPolicy.AllowsProject(current, project.Id, project.DisplayName);
    }
}

public sealed class FleetDiagnosisGrounds(TimeProvider clock)
{
    private sealed record Snapshot(TeamMemberActivationEventV1? ActivationEvent,
        DateTimeOffset ReadAt, IReadOnlyList<TeamMemberGroundsSourceV1> Sources);
    private readonly ConcurrentDictionary<(string Workspace, string TeamMember, string Project), Snapshot> _snapshots = new();

    internal void Retain(HashSet<(string Workspace, string TeamMember, string Project)> active)
    {
        foreach (var key in _snapshots.Keys.Where(key => !active.Contains(key))) _snapshots.TryRemove(key, out _);
    }

    internal void Set(FleetObservationScope item, IReadOnlyList<TeamMemberGroundsSourceV1> sources, DateTimeOffset at)
        => _snapshots[FleetOperatorSubscriber.Key(item)] = new(item.Activation.History.LastOrDefault(), at, sources);

    internal IReadOnlyList<TeamMemberGroundsSourceV1> Read(string workspace, TeamMemberActivationV1 activation,
        IEnumerable<ProjectRecord> allowed)
    {
        var cutoff = clock.GetUtcNow().AddMinutes(-2);
        return allowed.Where(project => project.WorkspaceId == workspace && !project.Archived &&
                TeamMemberGroundsPolicy.AllowsProject(activation, project.Id, project.DisplayName))
            .Select(project => (project.DisplayName, Snapshot: _snapshots.GetValueOrDefault((workspace, activation.TeamMemberId, project.Id))))
            .Where(row => row.Snapshot is not null && row.Snapshot.ReadAt >= cutoff &&
                row.Snapshot.ActivationEvent == activation.History.LastOrDefault())
            .SelectMany(row => row.Snapshot!.Sources.Where(source => source.Project == row.DisplayName))
            .OrderByDescending(source => source.Measured)
            .ThenByDescending(source => source.ObservedAtUtc)
            .ThenBy(source => source.Ref, StringComparer.Ordinal)
            .ToArray();
    }
}
