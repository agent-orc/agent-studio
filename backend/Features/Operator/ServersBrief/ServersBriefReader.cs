using System.Collections.Frozen;
using AgentStudio.Clients;
using AgentStudio.Gates;
using AgentStudio.Management;
using AgentStudio.Registry;
using AgentStudio.Runner;
using AgentStudio.Runtime;
using AgentStudio.Shared;
using AgentStudio.Tasks;

namespace AgentStudio.Operator;

/// <summary>
/// Joins the reports the Studio already holds into one row per machine. It asks no machine and writes nothing;
/// <see cref="ServerHistoryCollector"/> stores the days.
/// </summary>
internal sealed class ServersBriefReader(StructureSnapshotService structure, StructurePlacementSource placement,
    ClientIdentityStore clients, HostTelemetryStore telemetry, SshGateHostProbe sshGate, GateSlotUsageTracker gateSlots,
    ShardedRemoteGateTransport shardedGates, HostPreparationPauses pauses, TaskScannerService scanner, ProjectRegistry projects,
    ProjectSettingsService settings, ServerBackupSource backups, ServerHistoryStore store, WorkspaceRegistry workspaces,
    WorkspaceSettingsService workspaceSettings, TimeProvider clock, ILogger<ServersBriefReader> logger)
{
    internal async Task<ServersBriefResponse> ReadAsync(CancellationToken ct)
    {
        var (now, machines, inputs) = await MachinesAsync(ct);
        var coding = CodingCapacityService.Hosts(now, clients.ListPublished().ToArray(), inputs.Hosts);
        var board = scanner.TryGetPublishedBoard();
        var zone = Zone();
        return new(now, ServersBriefRules.Order(machines.Select(machine =>
        {
            var (cards, running) = Cards(machine, inputs.Context.RunningCards, board);
            return ServersBriefRules.Describe(new(machine.Id, machine.Name, machine.Roles, machine.LastSeenAt, Reading(machine, now),
                cards, running, FreePlaces(machine, coding), ServerSources.HoldOf(machine, now),
                machine.Studio ? backups.Read() : null, History(machine.Id)), now, zone);
        })));
    }

    internal async Task<(DateTime Now, IReadOnlyList<ServerMachine> Machines, StructureObservedInputs Inputs)> MachinesAsync(CancellationToken ct)
    {
        var inputs = await structure.InputsAsync(ct);
        var now = clock.GetUtcNow().UtcDateTime;
        var names = (placement.Read().Placement?.Machines ?? []).DistinctBy(machine => machine.Id)
            .ToFrozenDictionary(machine => machine.Id, machine => machine.Name, StringComparer.Ordinal);
        var sources = ServerSources.From(inputs, clients.ListPublished().ToArray(), GateHosts(), pauses.Of,
            telemetry.Latest("api-host") is { } disk ? [ServerReading.Of(disk)] : [], now);
        return (now, ServerMachines.Join(sources, names), inputs);
    }

    internal static ServerReading? Reading(ServerMachine machine, DateTime now)
        => ServerReading.Newest(machine.Sources.SelectMany(source => source.Readings), now);

    private IReadOnlyList<ReachedGateHost> GateHosts()
    {
        var hosts = new List<ReachedGateHost>();
        if (sshGate.Host is { } primary)
        {
            var probe = sshGate.LatestDisk is { } disk && disk.Id == "gate-ssh:" + primary
                ? new ServerReading(disk.ObservedAt, null, null, ServerReading.Fullest(disk.Filesystems)) : null;
            hosts.Add(Host(primary, gateSlots, probe));
        }
        hosts.AddRange(shardedGates.AdditionalGateHosts.DistinctBy(shard => shard.Name, StringComparer.OrdinalIgnoreCase)
            .Where(shard => !OperatorPressureProjection.Same(shard.Name, sshGate.Host)).Select(shard => Host(shard.Name, shard.Slots, null)));
        return hosts;

        ReachedGateHost Host(string host, GateSlotUsageTracker slots, ServerReading? probe)
        {
            ServerReading[] readings = [.. probe is null ? Array.Empty<ServerReading>() : [probe],
                .. telemetry.Latest("gate-ssh:" + host) is { } stored ? [ServerReading.Of(stored)] : Array.Empty<ServerReading>()];
            var usage = slots.RemoteObservation()?.Usage;
            return new(host, readings.Select(reading => (DateTime?)reading.At).Append(slots.LastReachedAt?.UtcDateTime).Max(),
                readings, usage is null ? null : Math.Max(0, usage.Total - usage.Busy));
        }
    }

    /// <summary>The cards that run on the machine; null when it is not known or when no cards are worked on there.</summary>
    private (IReadOnlyList<ServerCard>? Cards, int? Running) Cards(ServerMachine machine,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? byRunner, TaskIndexPublication? board)
    {
        if (byRunner is null || board is null || machine.Sources.All(source => source.Role == "gate")) return (null, null);
        var keys = machine.Sources.Select(source => source.RunnerId).OfType<string>()
            .SelectMany(id => byRunner.GetValueOrDefault(id) ?? []).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var cards = board.Live.Where(task => !task.Fixture && (keys.Contains(task.TaskKey) || task.Key is { } key && keys.Contains(key)
                || machine.Studio && task.State == TaskStates.Progress
                    && ProjectExecutionPolicy.IsLocalExecution(settings.Get(task.ProjectName))))
            .DistinctBy(CodingCapacityProjection.Key, StringComparer.OrdinalIgnoreCase)
            .Select(task => new ServerCard(CodingCapacityProjection.Key(task), OperatorNowProjection.Plain(task.Title),
                (projects.FindByStorageLocation(task.WatchPath) ?? projects.FindByIdOrDisplayName(task.ProjectName))?.DisplayName
                    ?? task.ProjectName))
            .OrderBy(card => card.Key, StringComparer.Ordinal).ToArray();
        return (cards, cards.Length);
    }

    private static int? FreePlaces(ServerMachine machine, IReadOnlyList<CapacityHost> coding)
    {
        if (machine.Sources.Any(source => source.Role == ServerSources.Coding))
        {
            var runners = machine.Sources.Select(source => source.RunnerId).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
            var hosts = coding.Where(host => runners.Contains(host.Id)).ToArray();
            return hosts.Length == 0 ? null : CodingCapacityService.Totals(hosts).Admissible;
        }
        var places = machine.Sources.Select(source => source.FreePlaces).OfType<int>().ToArray();
        return places.Length == 0 ? null : places.Sum();
    }

    private ServerHistoryDocument? History(string id)
    {
        try
        {
            return store.Load(id);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(exception, "server-history read failed server={Server}", id);
            return null;
        }
    }

    private TimeZoneInfo Zone()
    {
        try
        {
            return OperatorTimeZone.Read(workspaces, workspaceSettings);
        }
        catch (Exception exception) when (exception is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            logger.LogWarning(exception, "servers-brief time zone is unknown; days follow UTC");
            return TimeZoneInfo.Utc;
        }
    }
}

/// <summary>
/// The last good backup from the read model of <c>/api/operator/backups</c>. That read can ask the off-host
/// target, so its answer is kept for a while.
/// </summary>
internal sealed class ServerBackupSource(StudioBackupService backups, TimeProvider clock, ILogger<ServerBackupSource> logger)
{
    private static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(10);
    private readonly object _gate = new();
    private (DateTimeOffset At, ServerBackupReading Reading)? _last;

    /// <param name="fresh">True for the background pass, so a request normally finds a kept answer.</param>
    internal ServerBackupReading Read(bool fresh = false)
    {
        lock (_gate)
        {
            var now = clock.GetUtcNow();
            if (!fresh && _last is { } kept && now - kept.At < MaxAge) return kept.Reading;
            ServerBackupReading reading;
            try
            {
                reading = new(true, backups.Overview().LastGood is { } good ? BackupSchedulePolicy.Parse(good.CreatedAt).UtcDateTime : null);
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "servers-brief could not read the backups; the next pass repeats it");
                reading = new(false, _last?.Reading.LastGoodAt);
            }
            _last = (now, reading);
            return reading;
        }
    }
}
