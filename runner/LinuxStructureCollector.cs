using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using AgentStudio.TaskServer.Contracts;

namespace AgentRunner;

/// <summary>Read-only observations from the runner's namespaces and the Studio slice.</summary>
internal sealed class LinuxStructureCollector(string proc, string sys, string dockerData, long clockTicks)
{
    private Dictionary<string, (long Usage, DateTime At)> _previous = new(StringComparer.Ordinal);
    private Dictionary<string, (long Usage, DateTime At)> _current = new(StringComparer.Ordinal);
    private DateTime _at;
    public static LinuxStructureCollector Local() => new("/proc", "/sys", "/var/lib/docker", sysconf(2));

    public HostStructureReading Sample(RunnerOptions options, HostTelemetrySnapshotDto telemetry, int effectiveLimit)
    {
        var cards = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            if (options.Role == "coding" && Directory.Exists(options.StateDir))
                foreach (var slot in new RunnerStateStore(options.StateDir).LoadAll())
                    cards[WorkerCgroup.WorkerPrefix + WorkerCgroup.NameFor(slot.WorkerDirectory)] = slot.TaskKey;
            if (options.Role == "review" && Directory.Exists(Path.Combine(options.StateDir, "reviews")))
                foreach (var slot in new ReviewStateStore(options.StateDir).LoadAll())
                    cards[WorkerCgroup.WorkerPrefix + WorkerCgroup.NameFor(slot.WorkerDirectory)] = slot.Claim.Attempt!.TaskId;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            // State can disappear during settlement. The cgroup counters remain independently readable.
        }
        lock (this)
            return Read(DateTime.UtcNow, options.RunnerId, options.RunnerName, options.Role, telemetry.Filesystems ?? [], cards)
                with { SlotLimit = options.HostMaxParallelism, EffectiveSlotLimit = effectiveLimit };
    }

    internal HostStructureReading Read(DateTime at, string reporter, string name, string role,
        IReadOnlyList<HostFilesystemUsageDto> mounts, IReadOnlyDictionary<string, string> cards)
    {
        (_previous, _current) = (_current, _previous);
        _current.Clear();
        _at = at;
        var groups = Path.Combine(sys, "fs/cgroup");
        var relative = ReadFile(Path.Combine(proc, "self/cgroup"))?.Split('\n')
            .FirstOrDefault(line => line.StartsWith("0::/", StringComparison.Ordinal))?[4..];
        // A cgroup namespace can expose an ancestor using "..". Never follow it outside the mount.
        var own = relative is null || relative.Split('/').Contains("..") ? null : Path.Combine(groups, relative);
        var unit = Path.GetFileName(own) == WorkerCgroup.DaemonLeafName ? Path.GetDirectoryName(own) : own;
        var workers = new Dictionary<string, HostWorkerReading>();
        foreach (var (worker, card) in cards) workers[worker] = new(card, null);
        foreach (var dir in Dirs(unit, WorkerCgroup.WorkerPrefix + "*"))
            workers[Path.GetFileName(dir)] = new(cards.GetValueOrDefault(Path.GetFileName(dir)), Counters(dir));

        var studio = Path.Combine(groups, "studio.slice");
        var containers = Directories(studio, "docker-*.scope")?.Select(dir => Container(dir)!).ToArray();
        // Standalone deployments can leave Task Server in Docker's default system slice.
        if (containers?.Any(container => container.Role == "task-server") != true)
        {
            var taskServers = Dirs(Path.Combine(groups, "system.slice"), "docker-*.scope").Take(64)
                .Select(dir => Container(dir, taskServerOnly: true)).OfType<StudioContainerReading>().ToArray();
            if (taskServers.Length > 0) containers = [.. containers ?? [], .. taskServers];
        }
        var postSlice = Path.Combine(groups, "system.slice", @"system-agent\x2dpost\x2dmerge\x2dwindow.slice");
        var post = Dirs(postSlice, "agent-post-merge-window@*.service")
            .Select(dir => new HostUnitReading(Path.GetFileName(dir), Counters(dir))).ToArray();
        if (post.Length == 0 && Directory.Exists(postSlice))
            post = [new("post-merge-window", Counters(postSlice))];
        return new(at, reporter, at.AddSeconds(90), name, role, ReadFile(Path.Combine(sys, "class/dmi/id/product_name"))?.Trim(),
            Devices(mounts), unit is null || !Directory.Exists(unit) ? null : Counters(unit), workers.Values.ToArray(), containers, post);
    }

    private HostBlockDevice[] Devices(IReadOnlyList<HostFilesystemUsageDto> mounts)
    {
        var sources = new Dictionary<string, string>(StringComparer.Ordinal);
        var disks = new List<(string Dir, long Sectors, HashSet<string> Numbers)>();
        foreach (var dir in Dirs(Path.Combine(sys, "block"), "*"))
        {
            var number = ReadFile(Path.Combine(dir, "dev"))?.Trim();
            // Linux reserves block majors 1 and 7 for RAM disks and loop devices.
            var sectors = Long(ReadFile(Path.Combine(dir, "size")));
            if (number?.Split(':')[0] is "1" or "7" || File.Exists(Path.Combine(dir, "loop/backing_file"))
                || sectors is not > 0) continue;
            var numbers = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entry in Dirs(dir, "*").Prepend(dir))
            {
                var dev = entry == dir ? number : ReadFile(Path.Combine(entry, "dev"))?.Trim();
                if (string.IsNullOrEmpty(dev)) continue;
                numbers.Add(dev);
                sources["/dev/" + Path.GetFileName(entry)] = dev;
            }
            if (number != null && ReadFile(Path.Combine(dir, "dm/name"))?.Trim() is { Length: > 0 } name)
                sources["/dev/mapper/" + name] = number;
            disks.Add((dir, sectors.Value, numbers));
        }

        var mountInfo = (ReadFile(Path.Combine(proc, "self/mountinfo")) ?? "").Split('\n')
            .Select(line => line.Split(' ')).Where(fields => fields.Length > 6)
            .Select(row => (Number: MountNumber(row, sources), Path: row[4].Replace(@"\040", " ")))
            .OrderByDescending(row => row.Path.Length).ToArray();
        // Resolve once across all mounts so a parent disk cannot claim a nested filesystem.
        var usage = mounts.Select(sample => (Sample: sample, Number: mountInfo
            .FirstOrDefault(row => HostStorage.ContainsPath(row.Path, sample.Path)).Number)).ToArray();
        var result = new List<HostBlockDevice>();
        foreach (var (dir, sectors, numbers) in disks)
        {
            var mounted = mountInfo.Any(row => numbers.Contains(row.Number));
            var disk = new HostBlockDevice(Path.GetFileName(dir), sectors * 512,
                ReadFile(Path.Combine(dir, "md/level"))?.Trim(), Dirs(Path.Combine(dir, "slaves"), "*").Select(Path.GetFileName).OfType<string>().ToArray(),
                usage.Where(m => numbers.Contains(m.Number)).Select(m => m.Sample).ToArray()) { Mounted = mounted };
            if (HostStorage.IsDataDevice(disk)) result.Add(disk);
        }
        // A shared filesystem such as virtiofs has a mount but no entry in /sys/block.
        var shared = usage.Where(m => m.Number?.StartsWith("0:", StringComparison.Ordinal) == true).Select(m => m.Sample);
        if (HostStorage.WorkFilesystem(shared) is { } work) result.Add(work);
        return result.ToArray();
    }

    private static string MountNumber(string[] row, IReadOnlyDictionary<string, string> sources)
    {
        // Btrfs can report an anonymous filesystem number. The source follows
        // the filesystem type after the variable-length optional fields.
        if (!row[2].StartsWith("0:", StringComparison.Ordinal)) return row[2];
        var separator = Array.IndexOf(row, "-", 6);
        if (separator < 0 || separator + 2 >= row.Length) return row[2];
        var source = row[separator + 2].Replace(@"\040", " ").Replace(@"\134", @"\");
        return sources.GetValueOrDefault(source, row[2]);
    }

    private StudioContainerReading? Container(string dir, bool taskServerOnly = false)
    {
        var id = Path.GetFileName(dir)[7..^6];
        string? role = null;
        double? age = null;
        foreach (var pid in (ReadFile(Path.Combine(dir, "cgroup.procs")) ?? "").Split('\n').Take(128))
        {
            if (!int.TryParse(pid, out var processId) || processId <= 0) continue;
            var process = Path.Combine(proc, pid);
            var namespaceIds = ReadFile(Path.Combine(process, "status"))?.Split('\n')
                .FirstOrDefault(line => line.StartsWith("NSpid:", StringComparison.Ordinal))?.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (namespaceIds?.LastOrDefault() != "1") continue;
            var args = ReadFile(Path.Combine(process, "cmdline"))?.Split('\0') ?? [];
            var mounts = ReadFile(Path.Combine(process, "mountinfo")) ?? "";
            if (args.Any(arg => Path.GetFileName(arg) == "OrchestratorApi.dll")) role = "api";
            else if (args.Any(arg => Path.GetFileName(arg) is "task-server.dll" or "task-server")) role = "task-server";
            else if (args.Any(arg => Path.GetFileName(arg) == "orchestrator-engine.dll")) role = "engine";
            else if (mounts.Contains("/Caddyfile.frontend /etc/caddy/Caddyfile ", StringComparison.Ordinal)) role = "web";
            else if (mounts.Split('\n').Any(line => new[] {"public", "private", "cloudflare"}.Any(mode =>
                line.Contains($"/Caddyfile.{mode} /etc/caddy/Caddyfile ", StringComparison.Ordinal)))) role = "edge";
            var stat = ReadFile(Path.Combine(process, "stat"));
            if (stat?.LastIndexOf(')') is >= 0 and var end && clockTicks > 0 &&
                Long(stat[(end + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries).ElementAtOrDefault(19)) is { } start &&
                double.TryParse(ReadFile(Path.Combine(proc, "uptime"))?.Split(' ')[0], CultureInfo.InvariantCulture, out var up))
                age = Math.Max(0, up - (double)start / clockTicks);
            break;
        }
        if (taskServerOnly && role != "task-server") return null;
        string? image = null;
        int? restarts = null;
        if (ReadFile(Path.Combine(dockerData, "containers", id, "config.v2.json")) is { } metadata)
        {
            try
            {
                using var json = JsonDocument.Parse(metadata);
                var root = json.RootElement;
                if (root.TryGetProperty("Config", out var config) && config.TryGetProperty("Image", out var tag))
                    image = tag.GetString();
                if (root.TryGetProperty("RestartCount", out var count) && count.TryGetInt32(out var n)) restarts = n;
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException) { /* Other counters survive. */ }
        }
        return new(id, role, Counters(dir), age, image, restarts);
    }

    private CgroupReading Counters(string dir)
    {
        var usage = CgroupCpuCounter.ParseMicroseconds(ReadFile(Path.Combine(dir, "cpu.stat")));
        double? cores = null;
        if (usage is { } value)
        {
            if (_previous.TryGetValue(dir, out var previous) && _at > previous.At && value >= previous.Usage)
                cores = (value - previous.Usage) / ((_at - previous.At).TotalSeconds * 1_000_000);
            _current[dir] = (value, _at);
        }
        return new(usage, Long(ReadFile(Path.Combine(dir, "memory.current"))), cores);
    }

    private static long? Long(string? value) => long.TryParse(value, out var n) && n >= 0 ? n : null;
    private static string[] Dirs(string? dir, string pattern) => Directories(dir, pattern) ?? [];
    private static string[]? Directories(string? dir, string pattern)
    {
        try { return dir is null ? null : Directory.GetDirectories(dir, pattern).Order(StringComparer.Ordinal).ToArray(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static string? ReadFile(string path)
    {
        try { return File.Exists(path) ? File.ReadAllText(path) : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    [DllImport("libc")] private static extern long sysconf(int name);
}
