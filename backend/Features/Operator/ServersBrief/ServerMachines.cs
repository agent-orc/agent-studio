using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Operator;

/// <summary>One reading of a machine in percent; <see cref="Disk"/> is the fullest file system.</summary>
internal sealed record ServerReading(DateTime At, double? Processor, double? Memory, double? Disk)
{
    internal bool Empty => Processor is null && Memory is null && Disk is null;

    /// <summary>
    /// What several sources say about one machine: the newest processor and memory value and the fullest disk,
    /// from readings of the same quarter of an hour. A reading from a clock that runs a little ahead counts as now.
    /// Null when nothing was measured.
    /// </summary>
    internal static ServerReading? Newest(IEnumerable<ServerReading> readings, DateTime now)
    {
        var usable = readings.Where(reading => !reading.Empty && reading.At <= now + ServersBriefRules.ClockLead)
            .Select(reading => reading.At > now ? reading with { At = now } : reading).OrderByDescending(reading => reading.At).ToArray();
        if (usable.Length == 0) return null;
        var same = usable.TakeWhile(reading => usable[0].At - reading.At <= ServersBriefRules.ReportAge).ToArray();
        return new(usable[0].At, same.Select(reading => reading.Processor).FirstOrDefault(value => value is not null),
            same.Select(reading => reading.Memory).FirstOrDefault(value => value is not null), same.Max(reading => reading.Disk));
    }

    internal static ServerReading Of(HostTelemetrySnapshotDto telemetry) => new(telemetry.ObservedAt, Percent(telemetry.CpuPercent),
        Share(telemetry.MemoryUsedBytes, telemetry.MemoryTotalBytes),
        Fullest(telemetry.Filesystems) ?? Share(telemetry.DiskTotalBytes - telemetry.DiskFreeBytes, telemetry.DiskTotalBytes));

    internal static ServerReading Of(HostTelemetrySample sample) => new(sample.Timestamp, Percent(sample.CpuPercent),
        Share(sample.MemoryUsedBytes, sample.MemoryTotalBytes), Fullest(sample.Filesystems));

    internal static double? Fullest(IEnumerable<HostFilesystemUsageDto>? disks)
        => disks?.Select(disk => Share(disk.TotalBytes - disk.FreeBytes, disk.TotalBytes)).Max();

    internal static double? Share(long? used, long? total)
        => used is >= 0 && total is > 0 && used <= total ? 100d * used.Value / total.Value : null;

    internal static double? Percent(double? value) => value is >= 0 and <= 100 ? value : null;
}

/// <param name="Since">Null when the source names no start.</param>
internal sealed record ServerHold(string Reason, DateTime? Since);

/// <summary>What one process, gate worker or probe says about the machine it runs on.</summary>
/// <param name="Keys">Everything that identifies the machine; two sources with one common key are one machine.</param>
/// <param name="HostId">The preferred key; the public id comes from it.</param>
internal sealed record ServerSource(string HostId, string Name, string Role, DateTime? LastSeenAt)
{
    public IReadOnlyList<string> Keys { get; init; } = [];
    public string? RunnerId { get; init; }
    /// <summary>The API runs here: this machine holds the workspace and needs the backup.</summary>
    public bool Studio { get; init; }
    /// <summary>The source runs in a container of the machine with this id.</summary>
    public string? ParentId { get; init; }
    public IReadOnlyList<ServerReading> Readings { get; init; } = [];
    public ServerHold? Hold { get; init; }
    /// <summary>Places of a source that does no coding work.</summary>
    public int? FreePlaces { get; init; }
}

/// <summary>One machine with everything that reports from it.</summary>
internal sealed record ServerMachine(string Id, string Name, IReadOnlyList<ServerSource> Sources)
{
    internal bool Studio => Sources.Any(source => source.Studio);
    internal IReadOnlyList<string> Roles => Sources.Select(source => source.Role).Distinct(StringComparer.Ordinal).ToArray();
    internal DateTime? LastSeenAt => Sources.Max(source => source.LastSeenAt);
}

/// <summary>Joins what reports into machines and gives each one a name and an id without an address.</summary>
internal static partial class ServerMachines
{
    internal static IReadOnlyList<ServerMachine> Join(IEnumerable<ServerSource> sources, IReadOnlyDictionary<string, string> declaredNames)
    {
        var groups = new List<(HashSet<string> Keys, List<ServerSource> Sources)>();
        foreach (var source in sources)
        {
            var keys = source.Keys.Append("host:" + source.HostId).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var members = new List<ServerSource> { source };
            foreach (var group in groups.Where(group => group.Keys.Overlaps(keys)).ToArray())
            {
                keys.UnionWith(group.Keys);
                members.InsertRange(0, group.Sources);
                groups.Remove(group);
            }
            groups.Add((keys, members));
        }
        var machines = groups.Select(group =>
        {
            var main = Main(group.Sources);
            var declared = group.Sources.Select(source => source.HostId).Prepend(main).Select(id => declaredNames.GetValueOrDefault(id))
                .FirstOrDefault(name => !string.IsNullOrWhiteSpace(name));
            var named = group.Sources.FirstOrDefault(source => source.HostId == main) ?? group.Sources[0];
            var fallback = group.Sources.All(source => source.Role == "gate") ? "Test server" : "Server";
            return new ServerMachine(PublicId(main), PublicName(declared ?? named.Name) ?? PublicName(main) ?? fallback, group.Sources);
        }).ToArray();
        // Two machines without a name of their own stay apart.
        return machines.GroupBy(machine => machine.Name, StringComparer.OrdinalIgnoreCase).SelectMany(same => same
            .OrderBy(machine => machine.Id, StringComparer.Ordinal)
            .Select((machine, index) => index == 0 ? machine : machine with { Name = $"{machine.Name} {index + 1}" })).ToArray();
    }

    /// <summary>The id that survives a restart of one of the processes: the Studio server, then the machine around the containers.</summary>
    private static string Main(IReadOnlyList<ServerSource> sources)
        => sources.FirstOrDefault(source => source.Studio)?.HostId
            ?? sources.Select(source => source.ParentId).OfType<string>().Order(StringComparer.Ordinal).FirstOrDefault()
            ?? sources.Select(source => source.HostId).Order(StringComparer.Ordinal).First();

    /// <summary>The host id where it is a plain word, else a short digest: it can be an address or carry a user name.</summary>
    internal static string PublicId(string hostId) => PlainId().IsMatch(hostId)
        && !IPAddress.TryParse(hostId, out _) && !Address().IsMatch(hostId) ? hostId
        : "server-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(hostId)))[..10];

    /// <summary>A name a person may read: no user, no path, no domain and no address. Null when nothing is left.</summary>
    internal static string? PublicName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var text = name.Trim();
        text = text[(text.LastIndexOf('@') + 1)..];
        if (text.Contains('/') || text.Contains('\\') || Address().IsMatch(text) || text.Count(sign => sign == ':') > 1) return null;
        // A host name with a domain keeps its first word; a label with spaces, such as "Server 1.5", is no host name.
        if (!text.Contains(' ')) text = text.Split('.', ':')[0];
        return text.Length == 0 ? null : OperatorNowProjection.Cut(text, 60);
    }

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9_-]{0,63}$")]
    private static partial Regex PlainId();

    [GeneratedRegex(@"\d{1,3}([.-])\d{1,3}\1\d{1,3}\1\d{1,3}")]
    private static partial Regex Address();
}
