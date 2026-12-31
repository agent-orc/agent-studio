using System.Net;

namespace AgentStudio.TaskServer.Contracts;

/// <summary>All members share the sampler, timestamp and expiry of this reading. Missing readings are null.</summary>
public sealed record HostStructureReading(DateTime ObservedAt, string ObservedBy, DateTime FreshUntil,
    string DisplayName, string Role, string? DmiProduct, IReadOnlyList<HostBlockDevice> Devices,
    CgroupReading? Service, IReadOnlyList<HostWorkerReading> Workers, IReadOnlyList<StudioContainerReading>? StudioContainers,
    IReadOnlyList<HostUnitReading> PostMergeUnits, int? SlotLimit = null, int? EffectiveSlotLimit = null);

/// <summary>Non-secret settings that explain the Task Server's current work placement.</summary>
public sealed record WorkPlacementModesDto(string? DynamicPlacementMode, string? GateAdmissionMode,
    bool? AttemptCredentialCanaryEnabled, IReadOnlyList<string>? DynamicPlacementCanaryHostIds = null,
    IReadOnlyList<string>? GateGrantCanaryHostIds = null, bool? AccountAwareAdmission = null,
    string? DynamicPlacementCanaryProjectId = null)
{
    public static bool HasCodingPlacementCohort(string? projectId, IReadOnlyList<string>? hosts) =>
        !string.IsNullOrWhiteSpace(projectId) && hosts is [var first, var second]
        && !string.IsNullOrWhiteSpace(first) && !string.IsNullOrWhiteSpace(second) && first != second;

    public static bool EnforcesCodingPlacement(string? mode, IReadOnlyList<string> canaryHosts, string hostId) =>
        mode == "canary" && canaryHosts.Contains(hostId, StringComparer.Ordinal);
}

public sealed record HostBlockDevice(string Device, long? SizeBytes, string? RaidLevel, IReadOnlyList<string> Members,
    IReadOnlyList<HostFilesystemUsageDto> Filesystems)
{
    // A partition may be mounted outside the installation paths sampled for usage.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? Mounted { get; init; }
}

/// <summary>Storage visible to a runner, also applied to readings from older collectors.</summary>
public static class HostStorage
{
    public static bool IsDataDevice(HostBlockDevice disk)
    {
        // Older reports have the kernel name and size but no major number or mount table.
        if (Numbered(disk.Device, "ram") || Numbered(disk.Device, "zram") || Numbered(disk.Device, "loop"))
            return false;
        // A Kata guest can boot from a small, unmounted virtio image. Keep even a
        // small disk when it has a mount, a sampled filesystem or array members.
        return disk.Mounted == true || disk.Filesystems.Count > 0 || disk.Members.Count > 0
            || disk.Device != "vda"
            || disk.SizeBytes is not (> 0 and <= 128 * 1024 * 1024);
    }

    private static bool Numbered(string name, string prefix) =>
        name.StartsWith(prefix, StringComparison.Ordinal) && name.Length > prefix.Length
        && !name.AsSpan(prefix.Length).ContainsAnyExceptInRange('0', '9');

    public static HostBlockDevice? WorkFilesystem(IEnumerable<HostBlockDevice> devices,
        IReadOnlyList<HostFilesystemUsageDto>? mounts)
    {
        var work = mounts?.FirstOrDefault(m => m.Purpose == "runner work" && m.TotalBytes > 0);
        if (work is null || devices.Any(d => d.Filesystems.Any(m => m.Path == work.Path))) return null;
        return new("Runner work", work.TotalBytes, null, [], [work]) { Mounted = true };
    }
}

public sealed record CgroupReading(long? CpuUsageMicroseconds, long? MemoryBytes, double? CpuCoresUsed = null);
public sealed record HostWorkerReading(string? CardKey, CgroupReading? Resources);
public sealed record HostUnitReading(string Unit, CgroupReading Resources);
public sealed record StudioContainerReading(string Id, string? Role, CgroupReading Resources, double? UptimeSeconds,
    string? ImageTag, int? Restarts);

/// <summary>Class of the connection the receiving server saw. Stores no network address.</summary>
public sealed record HeartbeatPeer(string AddressClass, string Scheme, DateTime ObservedAt)
{
    public static CapabilityAdvertisementRequest Stamp(CapabilityAdvertisementRequest request, IPAddress? address,
        string scheme, DateTime now)
    {
        if (request.Telemetry is not { } telemetry) return request;
        if (address?.IsIPv4MappedToIPv6 == true) address = address.MapToIPv4();
        var kind = address?.GetAddressBytes() switch
        {
            null => null,
            _ when IPAddress.IsLoopback(address!) => "loopback",
            [10, _, _, _] or [172, >= 16 and <= 31, _, _] or [192, 168, _, _] => "private",
            [100, >= 64 and <= 127, _, _] => "shared",
            [169, 254, _, _] => "link-local",
            _ when address!.IsIPv6LinkLocal => "link-local",
            _ when address!.IsIPv6UniqueLocal => "private",
            _ => "public",
        };
        return request with { Telemetry = telemetry with { Peer = kind is null ? null : new(kind, scheme, now) } };
    }
}
