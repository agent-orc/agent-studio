using AgentStudio.Clients;
using AgentStudio.Operator;

namespace AgentStudio.Projects;

internal sealed class DailyUseWorker(ServersBriefReader servers, HostTelemetryStore telemetry, RunTimeStore attempts,
    DailyUseStore store, TimeProvider clock, ILogger<DailyUseWorker> logger) : BackgroundService
{
    public override Task StartAsync(CancellationToken cancellationToken)
    {
        // Load the retained summaries before serving the first report, even while the runner inventory warms up.
        try { store.Snapshot(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            logger.LogWarning(ex, "Daily use startup read failed, retrying during collection");
        }
        return base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var collector = new DailyUseCollector(telemetry, attempts, store);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var (now, machines, _) = await servers.MachinesAsync(stoppingToken);
                collector.Refresh(now, machines, stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Daily use collection failed, retrying on the next pass");
            }
            await Task.Delay(TimeSpan.FromMinutes(15), clock, stoppingToken);
        }
    }
}

internal sealed class DailyUseCollector(HostTelemetryStore telemetry, RunTimeStore attempts, DailyUseStore store)
{
    private DateTime? _lastCollection;

    internal void Refresh(DateTime now, IReadOnlyList<ServerMachine> machines, CancellationToken ct = default)
    {
        var today = now.Date;
        var known = store.Snapshot();
        var sources = new DailyUseSources(machines);
        // The inventory can warm up after the first pass, even with no change to the run files.
        var regroup = new Dictionary<DateOnly, HashSet<string>>();
        foreach (var (day, document) in known)
        {
            foreach (var row in document.Rows)
            {
                var current = sources.Current(row.Machine);
                if (current.Id == row.Machine.Id) continue;
                if (!regroup.TryGetValue(day, out var ids)) regroup[day] = ids = [];
                ids.Add(current.Id);
            }
        }
        var hosts = _lastCollection == today && regroup.Count == 0 ? [] : ReadHosts(sources, today, known, regroup, ct);
        var files = attempts.StoredDays().Where(entry => entry.Day < today)
            .ToDictionary(entry => DateOnly.FromDateTime(entry.Day), entry => entry.File);
        foreach (var day in hosts.Keys.Union(files.Keys).Union(regroup.Keys).Order())
        {
            ct.ThrowIfCancellationRequested();
            var previous = known.GetValueOrDefault(day);
            var file = files.GetValueOrDefault(day);
            var stamp = file is null ? null : new DailyRunStamp(file.Length, file.LastWriteTimeUtc.Ticks);
            var additions = hosts.GetValueOrDefault(day) ?? [];
            var rejoin = regroup.ContainsKey(day);
            if (previous?.Input == stamp && additions.Count == 0 && !rejoin) continue;
            // A temporarily missing run file cannot supply the joined percentiles. Retry with the saved day intact.
            if (previous?.Input is not null && file is null) continue;

            var rows = (previous?.Rows ?? []).ToDictionary(row => row.Machine.Id);
            if (rejoin)
            {
                // Replay the attempts below. Saved percentiles cannot be combined across runners.
                rows = rows.Values.Where(row => row.Host is not null).GroupBy(row => sources.Current(row.Machine))
                    .ToDictionary(group => group.Key.Id, group =>
                    {
                        // Keep the most complete saved day. Prefer the joined machine on equal coverage.
                        var best = group.OrderByDescending(row => row.Host!.Hours)
                            .ThenByDescending(row => row.Machine.Id == group.Key.Id).First();
                        return best with { Machine = group.Key, Runs = [] };
                    });
            }
            foreach (var row in additions)
            {
                var saved = rows.GetValueOrDefault(row.Machine.Id)?.Host;
                if (saved is not null && (row.Host is null || !DailyUse.PreservesHistory(saved, row.Host))) continue;
                rows[row.Machine.Id] = row;
            }
            if (stamp != previous?.Input || rejoin && file is not null)
            {
                // A late append or recomputation replaces the run projection, never the saved host readings.
                rows = rows.Values.Where(row => row.Host is not null)
                    .ToDictionary(row => row.Machine.Id, row => row with { Runs = [] });
                var runs = attempts.ReadDay(day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc))
                    .Where(run => run.Kind is RunTimeAttemptKinds.Coding or RunTimeAttemptKinds.Review);
                foreach (var group in runs.GroupBy(sources.Of))
                {
                    var machine = group.Key;
                    var row = rows.GetValueOrDefault(machine.Id) ?? new DailyUseRow(day, machine, null, []);
                    rows[machine.Id] = row with
                    {
                        Runs = group.GroupBy(run => run.Kind).OrderBy(kind => kind.Key, StringComparer.Ordinal)
                            .Select(kind => DailyUse.Attempts(kind.Key, kind)).ToArray(),
                    };
                }
            }
            store.Save(day, new(stamp, rows.Values.OrderBy(row => row.Machine.Id, StringComparer.Ordinal).ToArray()));
        }
        _lastCollection = today;
    }

    private Dictionary<DateOnly, List<DailyUseRow>> ReadHosts(DailyUseSources sources, DateTime today,
        IReadOnlyDictionary<DateOnly, DailyUseDocument> known, Dictionary<DateOnly, HashSet<string>> regroup, CancellationToken ct)
    {
        var days = new Dictionary<DateOnly, List<DailyUseRow>>();
        foreach (var machine in telemetry.StoredSeries().Order(StringComparer.Ordinal).Select(sources.Series)
                     .GroupBy(source => source.Machine))
        {
            ct.ThrowIfCancellationRequested();
            var samples = machine.SelectMany(source => telemetry.DailyHistory(source.Id)
                .Where(sample => sample.Timestamp < today && (sample.CpuPercent.HasValue || sample.MemoryUsedBytes.HasValue
                    || sample.Load1.HasValue || source.Coding))
                .Select(sample => new DailyUse.Reading(source.Id, source.Coding, sample)));
            foreach (var group in samples.GroupBy(reading => DateOnly.FromDateTime(reading.Sample.Timestamp)))
            {
                var old = known.GetValueOrDefault(group.Key)?.Rows.FirstOrDefault(row => row.Machine.Id == machine.Key.Id);
                if (old?.Host is not null && regroup.GetValueOrDefault(group.Key)?.Contains(machine.Key.Id) != true) continue;
                if (!days.TryGetValue(group.Key, out var rows)) days[group.Key] = rows = [];
                rows.Add(new(group.Key, machine.Key, DailyUse.Host(group), old?.Runs ?? []));
            }
        }
        return days;
    }
}

internal sealed class DailyUseSources
{
    internal sealed record Source(string Id, DailyUseMachine Machine, bool Coding);
    private readonly Dictionary<string, DailyUseMachine> _names = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Source> _series = new(StringComparer.OrdinalIgnoreCase);

    internal DailyUseSources(IReadOnlyList<ServerMachine> machines)
    {
        foreach (var server in machines)
        {
            var machine = new DailyUseMachine(server.Id, server.Name);
            foreach (var source in server.Sources)
            {
                _names[server.Id] = machine;
                _names[server.Name] = machine;
                _names[source.HostId] = machine;
                _names[source.Name] = machine;
                if (source.ParentId is { } parent) _names[parent] = machine;
                if (source.RunnerId is { } runner) _names[runner] = machine;
                var id = source.RunnerId ?? (source.Studio ? "api-host" : "gate-ssh:" + source.HostId);
                var series = HostTelemetryStore.FileStem(id);
                _names[series] = machine;
                _series[series] = new(series, machine, source.Role == ServerSources.Coding);
            }
        }
        // A saved fallback can be the public digest of a runner or host id.
        foreach (var (name, machine) in _names.ToArray()) _names.TryAdd(ServerMachines.PublicId(name), machine);
        foreach (var server in machines) _names[server.Id] = new(server.Id, server.Name);
    }

    internal Source Series(string id) => _series.GetValueOrDefault(id) ?? new(id, Resolve(id), true);

    internal DailyUseMachine Current(DailyUseMachine saved) => _names.GetValueOrDefault(saved.Id) ?? saved;

    internal DailyUseMachine Of(RunTimeBreakdown run)
    {
        if (run.RunnerId is { } runner && _names.TryGetValue(runner, out var machine)) return machine;
        if (run.Host is { } host && _names.TryGetValue(host, out var known)) return known;
        return Resolve(run.RunnerId ?? run.Host ?? "unknown");
    }

    private DailyUseMachine Resolve(string id)
    {
        if (_names.TryGetValue(id, out var machine)) return machine;
        var key = ServerMachines.PublicId(id);
        return new(key, ServerMachines.PublicName(id) ?? key);
    }
}
