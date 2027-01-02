using AgentStudio.Clients;
using AgentStudio.Gates;
using AgentStudio.Management;
using AgentStudio.Shared;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Operator;

/// <summary>A gate host the Studio reaches itself; it never sends a report.</summary>
/// <param name="LastReachedAt">Null while it never answered.</param>
internal sealed record ReachedGateHost(string Host, DateTime? LastReachedAt, IReadOnlyList<ServerReading> Readings, int? FreePlaces);

/// <summary>Translates runner reports, gate workers and the Studio itself into sources of a machine. Pure.</summary>
internal static class ServerSources
{
    internal const string Studio = "studio";
    internal const string Coding = "coding";
    private const string Gate = "gate";

    internal static IReadOnlyList<ServerSource> From(StructureObservedInputs inputs, IReadOnlyList<ClientIdentity> clients,
        IReadOnlyList<ReachedGateHost> gates, Func<string, HostCodingPause?> pauseOf, IReadOnlyList<ServerReading> studioReadings, DateTime now)
    {
        var known = clients.DistinctBy(client => client.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(client => client.Id, StringComparer.OrdinalIgnoreCase);
        var sources = new List<ServerSource>();
        if (inputs.Context.Studio is { } self)
            sources.Add(new(self.MachineId, self.MachineLabel, Studio, now)
            {
                Studio = true, Keys = Kernel(self.Placement),
                Readings = [.. self.Performance is { } facts ? [Reading(facts)] : Array.Empty<ServerReading>(), .. studioReadings],
            });
        foreach (var report in inputs.Hosts)
        {
            if (known.GetValueOrDefault(report.RunnerId) is { Kind: ClientIdentityKind.Retired }) continue;
            var placement = report.Telemetry?.Placement;
            var parent = placement?.Kind == HostPlacementKinds.Container ? placement.ParentMachineId : null;
            var role = ObservedStructureProjection.RoleOf(report);
            var places = report.EffectiveMaxParallelism ?? report.RoleMaxParallelism;
            sources.Add(new(report.HostId, report.HostId, role, report.LastSeenAt)
            {
                RunnerId = report.RunnerId, ParentId = parent,
                Keys = [.. Kernel(placement), .. parent is null ? Array.Empty<string>() : ["host:" + parent]],
                Readings = report.Telemetry is { } telemetry ? [ServerReading.Of(telemetry)] : [],
                Hold = Hold(report, known.GetValueOrDefault(report.RunnerId), role == Coding ? pauseOf(report.RunnerId) : null, now),
                FreePlaces = role != Coding && places is { } total && report.Telemetry is { } used
                    ? Math.Max(0, total - Math.Max(used.ActiveSlots, report.ActiveGateCount)) : null,
            });
        }
        // Runners that only send the older heartbeat.
        var reported = inputs.Hosts.Select(report => report.RunnerId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var client in known.Values.Where(client => client.RunnerDaemonState is not null
                     && client.Kind != ClientIdentityKind.Retired && !reported.Contains(client.Id)))
            sources.Add(new(client.Id, client.DisplayName, Coding, client.LastSeenAt)
            {
                RunnerId = client.Id, Hold = Asked(client) ?? Pause(pauseOf(client.Id)),
            });
        sources.AddRange(inputs.Gates.Select(gate => new ServerSource(gate.Id, gate.Name, Gate, gate.LastHeartbeat.UtcDateTime)
        {
            FreePlaces = Math.Max(0, gate.Slots - gate.Busy),
        }));
        sources.AddRange(gates.Select(gate => new ServerSource(gate.Host, gate.Host, Gate, gate.LastReachedAt)
        {
            Readings = gate.Readings, FreePlaces = gate.FreePlaces,
        }));
        return sources;
    }

    /// <summary>
    /// Why the machine takes no new work: every process that would take it is held. Where cards are coded
    /// only that work counts, so a paused review does not close a machine that still codes.
    /// </summary>
    internal static ServerHold? HoldOf(ServerMachine machine, DateTime now)
    {
        var workers = machine.Sources.Where(source => !source.Studio).ToArray();
        if (workers.Any(source => source.Role == Coding)) workers = workers.Where(source => source.Role == Coding).ToArray();
        if (workers.Length == 0) return null;
        var holds = workers.Select(source => source.LastSeenAt is { } seen && now - seen <= ServersBriefRules.ReportAge ? source.Hold
            : new("the program that does the work does not report", source.LastSeenAt)).ToArray();
        if (holds.Any(hold => hold is null)) return null;
        // The machine is closed since the last of them closed.
        return holds.Any(hold => hold!.Since is null) ? holds.First(hold => hold!.Since is null) : holds.MaxBy(hold => hold!.Since);
    }

    private static ServerHold? Hold(RunnerCapabilitySnapshotDto report, ClientIdentity? client, HostCodingPause? pause, DateTime now)
    {
        var admission = report.HostAdmission;
        if (client is not null && Asked(client) is { } asked) return asked;
        if (admission.OperatorDrainAt is not null || admission.AdmissionState == "operator-drain") return Person(admission.OperatorDrainAt);
        if (!string.IsNullOrWhiteSpace(admission.AdmissionState) && admission.AdmissionState != "open")
            return new("the same check failed here several times", admission.AutomaticDrainAt);
        if (Pause(pause) is { } paused) return paused;
        if (report.Telemetry?.ClaimHold is { } hold && hold.IsFresh(now)) return new(Reason(hold.Code), hold.Since);
        return report.Telemetry?.ClaimLoadGate is { State: "closed" } gate ? new(gate.Reason switch
        {
            ClaimGateReasons.MemoryAvailable or ClaimGateReasons.MemoryPressure => LittleMemory,
            _ => Busy,
        }, gate.Since) : null;
    }

    private const string LittleMemory = "there is too little free memory";
    private const string Busy = "it is too busy";

    /// <summary>The runner's own text can name paths, so only its code decides the words.</summary>
    private static string Reason(string code) => code switch
    {
        "host-disk-pressure" => "the disk is nearly full",
        "host-load-gate" => Busy,
        "load-telemetry-unavailable" => "nobody can say how busy it is",
        "post-merge-reservation" => "it keeps its place for work after a delivery",
        _ when code.Contains("memory", StringComparison.Ordinal) => LittleMemory,
        _ => "the server holds it back",
    };

    private static ServerHold? Asked(ClientIdentity client)
        => (client.DrainRequestedAt ?? client.RetireRequestedAt) is { } since ? Person(since) : null;

    private static ServerHold Person(DateTime? since) => new("a person paused it", since);

    private static ServerHold? Pause(HostCodingPause? pause)
        => pause is null ? null : new("several cards could not start here", pause.StartedAt);

    private static string[] Kernel(HostPlacementDto? placement)
        => placement?.KernelId is { Length: > 0 } kernel ? ["kernel:" + kernel] : [];

    private static ServerReading Reading(StructurePerformanceFacts facts) => new(facts.ObservedAt,
        ServerReading.Percent(facts.CpuPercent), ServerReading.Share(facts.MemoryUsedBytes, facts.MemoryTotalBytes),
        facts.Disks?.Select(disk => ServerReading.Share(disk.TotalBytes - disk.FreeBytes, disk.TotalBytes)).Max());
}
