using AgentStudio.Clients;
using AgentStudio.Host;
using AgentStudio.Management;
using AgentStudio.Operator;
using AgentStudio.Runner;
using AgentStudio.Security;
using AgentStudio.Shared;
using AgentStudio.Supervisor;
using AgentStudio.Tasks;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.Watcher;

namespace AgentStudio.Personas;

public sealed record WardenExecutor(string Id, DateTime RegisteredAtUtc, bool Retired,
    DateTime? HeartbeatAtUtc, string Heartbeat, string Capability, DateTime? AdvertisedAtUtc,
    DateTime? FreshUntilUtc, string Disk, IReadOnlyList<WardenDisk> Filesystems, DateTime? SampledAtUtc,
    double? MemoryUsedPercent, double? SwapBytesPerSecond, string Memory, double? LoadPerCore, double? LoadLimit,
    bool LoadHeld)
{
    public bool AdmissionAutomaticallyHeld { get; init; }
}

public sealed record WardenDisk(long FreeBytes, long TotalBytes, double FreePercent);

public sealed record WardenHost(string Id, IReadOnlyList<WardenExecutor> Executors);

public sealed record WardenLease(string Host, string Id, string Role, DateTime ExpiresAtUtc,
    DateTime? LastProgressAtUtc, DateTime? ProgressDueAtUtc, string State);

public sealed record WardenHosts(DateTime ObservedAtUtc, bool RegistryRead, bool LeasesRead,
    IReadOnlyList<WardenHost> Hosts, IReadOnlyList<WardenLease> Stalls,
    HostDiskPressureThresholds DiskThresholds, double MemoryLimit, double SwapLimit, int HeartbeatLimitMinutes)
{
    public IReadOnlyList<string> LeaseCoverageGaps { get; init; } = [];
}

public sealed record WardenSecurityFinding(string Id, string Severity, string Owner,
    DateTime FirstSeenAtUtc, DateTime? DueAtUtc, bool Overdue);

public sealed record WardenAssurance(string State, string? Evidence, DateTime? VerifiedAtUtc, decimal? AgeHours,
    bool Complete);

public sealed record WardenBackupCoverage(int Locations, int BackedUp, int WithoutCopy, bool Observed);

public sealed record WardenSecurityBackup(DateTime ObservedAtUtc, bool SecurityRead, bool SecurityComplete,
    IReadOnlyList<WardenSecurityFinding> Findings, int? ExpiredCredentials, int? ExpiringCredentials,
    WardenAssurance OffHostCopy, WardenAssurance RestoreDrill, DateTime? LastUploadUtc,
    DateTime? LastLocalVerificationUtc, double CopyMaximumAgeHours, WardenBackupCoverage Storage);

public sealed class InstallationOperationsSources(OperatorPressureReader fleet, ClientIdentityStore identities,
    HostTelemetryStore telemetry, AttemptAuthorityService attempts, TaskScannerService scanner,
    SecurityPostureService security, StudioBackupService backup, StructureSnapshotService structure,
    IConfiguration configuration, TimeProvider clock, ILogger<InstallationOperationsSources> logger)
{
    internal async Task<WardenHosts> HostsAsync(CancellationToken ct)
    {
        var remote = TaskServerPlaneProxy.IsConfigured(configuration);
        var registry = fleet.ReadHostInventoryAsync(ct);
        var leaseRead = remote
            ? fleet.ReadRemoteAsync<AttemptVisibilitySnapshotDto>("/api/v1/management/attempt-visibility", ct)
            : Task.FromResult<AttemptVisibilitySnapshotDto?>(null);
        await Task.WhenAll(registry, leaseRead);
        var inventory = await registry;
        var leases = await leaseRead;
        var now = clock.GetUtcNow().UtcDateTime;
        var thresholds = WatcherOptions.FromConfiguration(configuration).OperationalThresholds;
        var progressBudget = HardCheckThresholds.FromConfiguration(configuration).NoProgressThreshold;
        var clients = remote ? [] : identities.ListPublished().Where(row => row.RunnerDaemonState is not null).ToArray();
        var legacy = clients.ToDictionary(row => row.Id, StringComparer.OrdinalIgnoreCase);
        var hosts = new List<(string Host, WardenExecutor Executor)>();
        foreach (var row in inventory ?? [])
        {
            legacy.Remove(row.RunnerId, out var client);
            hosts.Add((row.HostId, ObserveExecutor(row.RunnerId, row.RegisteredAt, row.LastSeenAt,
                row.Status is "retired" or "revoked" || client?.Kind == ClientIdentityKind.Retired,
                row, client?.RunnerTargetLoadPercent, row.HostId, thresholds, now)));
        }
        foreach (var client in legacy.Values)
            hosts.Add((client.Id, ObserveExecutor(client.Id, client.RegisteredAt, client.LastSeenAt,
                client.Kind == ClientIdentityKind.Retired, null, client.RunnerTargetLoadPercent, client.Id, thresholds, now)));

        var stalls = remote
            ? (leases?.Attempts ?? []).Where(row => row.LeaseState is "active" or "stale" or "process-unknown")
                .Select(row => Stall(row.HostId, row.LeaseId, row.Role, row.LeaseExpiresAt,
                    null, progressBudget, now, row.LeaseState == "process-unknown")).OfType<WardenLease>().ToArray()
            : LocalStalls(now, progressBudget);

        return new(now, inventory is not null, !remote || leases is not null,
            hosts.GroupBy(item => item.Host, StringComparer.OrdinalIgnoreCase)
                .Select(group => new WardenHost(Redact(group.Key), group.Select(item => item.Executor)
                    .OrderBy(item => item.Id, StringComparer.Ordinal).ToArray()))
                .OrderBy(row => row.Id, StringComparer.Ordinal).ToArray(),
            stalls.OrderBy(row => row.Id, StringComparer.Ordinal).ToArray(),
            telemetry.DiskThresholds, thresholds.MemoryUsedPercent, thresholds.SwapBytesPerSecond,
            thresholds.HostHeartbeatMinutes)
        {
            // The standalone attempt visibility view supplies coding lease deadlines. Host report
            // activity records phase transitions and cannot prove that worker progress stopped.
            LeaseCoverageGaps = remote ? ["standalone-review-lease-deadlines", "standalone-worker-progress"] : [],
        };
    }

    private WardenExecutor ObserveExecutor(string id, DateTime registered, DateTime? lastSeen, bool retired,
        RunnerCapabilitySnapshotDto? row, int? loadTarget, string host, OperationalStallThresholds thresholds, DateTime now)
    {
        var pressure = fleet.ReadHostPosture(host, id, lastSeen, row?.Telemetry, now);
        var caps = row?.Capabilities.Where(cap => cap.Key is CapabilityProtocol.CodingExecutor
            or CapabilityProtocol.ReviewExecutor or GateCapabilities.Executor).ToArray() ?? [];
        var heartbeat = lastSeen is null || lastSeen > now || lastSeen == default(DateTime) ? "unknown"
            : now - lastSeen <= TimeSpan.FromMinutes(thresholds.HostHeartbeatMinutes) ? "fresh" : "stale";
        var capability = row is not null && !TaskServerProtocol.Supports(row.ProtocolVersion) ? "unavailable"
            : caps.Length == 0 ? "unknown"
            : caps.Any(cap => cap.AdvertisedAt <= now && cap.FreshUntil > now && cap.AdvertisedStatus == "ready"
                && cap.HealthState == CapabilityHealthStates.Healthy) ? "fresh"
            : caps.All(cap => cap.FreshUntil <= now) ? "stale" : "unavailable";
        var memory = pressure.MemoryTotalBytes > 0 && pressure.MemoryUsedBytes >= 0
            ? 100d * pressure.MemoryUsedBytes / pressure.MemoryTotalBytes : null;
        var swap = pressure.SwapInBytesPerSecond is { } input && pressure.SwapOutBytesPerSecond is { } output
            ? (double?)input + output : null;
        var memoryState = memory > thresholds.MemoryUsedPercent || swap > thresholds.SwapBytesPerSecond ? "pressure"
            : memory is null ? "unknown" : "healthy";
        var limit = pressure.ClaimLoadGate?.Threshold ?? (loadTarget ?? thresholds.HostTargetPercent) / 100d;
        return new(Redact(id), registered, retired, lastSeen, heartbeat, capability,
            caps.Select(cap => (DateTime?)cap.AdvertisedAt).Max(), caps.Select(cap => (DateTime?)cap.FreshUntil).Max(),
            pressure.DiskLevel, pressure.Disk?.Select(disk => new WardenDisk(disk.FreeBytes, disk.TotalBytes, disk.FreePercent))
                .ToArray() ?? [], pressure.ObservedAt, memory, swap, memoryState, pressure.LoadPerCore, limit,
            pressure.ClaimLoadGate?.State == "closed")
        {
            AdmissionAutomaticallyHeld = row?.HostAdmission.AdmissionState == "automatic-drain",
        };
    }

    private WardenLease[] LocalStalls(DateTime now, TimeSpan budget)
    {
        var runs = attempts.ReadBoardAuthoritySnapshot().Runs;
        var coding = scanner.ScanAllAutomationJobs().Where(row => row.State == TaskStates.Progress)
            .Select(task =>
            {
                var key = string.IsNullOrWhiteSpace(task.Key) ? task.Id : task.Key;
                if (runs is null || !runs.TryGetValue(key, out var run) || run.State != AttemptLifecycleState.Leased)
                    return null;
                var lease = run.Lease;
                DateTime? progress = TaskJsonFile.TryReadStringField(task.FolderPath, "lastProgressAt", logger, out var raw)
                    && DateTimeOffset.TryParse(raw, out var at) && at.UtcDateTime >= lease.AcquiredAt ? at.UtcDateTime : null;
                return Stall(lease.HostId, lease.LeaseId, "coding", lease.ExpiresAt, progress, budget, now);
            });
        var reviews = attempts.ListActiveReviewAttempts(includeExpired: true).Where(row => row.Lease is not null)
            .Select(row => Stall(row.Lease!.HostId, row.Lease.LeaseId, "review", row.Lease.ExpiresAt, null, budget, now));
        return coding.Concat(reviews).OfType<WardenLease>().ToArray();
    }

    private static WardenLease? Stall(string host, string id, string role, DateTime expiry, DateTime? lastProgress,
        TimeSpan budget, DateTime now, bool processUnknown = false)
    {
        if (lastProgress > now || lastProgress == default(DateTime)) lastProgress = null;
        var due = lastProgress + budget;
        var state = processUnknown || expiry <= now ? "lease-expired" : due <= now ? "progress-overdue" : null;
        return state is null ? null : new(Redact(host), Redact(id), role, expiry, lastProgress, due, state);
    }

    internal async Task<WardenSecurityBackup> SecurityBackupAsync(WardenSecurityBackup? previous, CancellationToken ct)
    {
        SecurityPostureResponse? posture = null;
        var coverage = previous?.Storage ?? new WardenBackupCoverage(0, 0, 0, false);
        try { posture = await security.ReadAsync(ct); }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        { logger.LogWarning(ex, "Installation security findings unavailable"); }
        if (previous is null || InstallationOperationsDuty.Slot(previous.ObservedAtUtc) !=
            InstallationOperationsDuty.Slot(clock.GetUtcNow().UtcDateTime))
        {
            try { coverage = BackupCoverage((await structure.ReadAsync(null, null, ct)).Response); }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                coverage = coverage with { Observed = false };
                logger.LogWarning(ex, "Installation Structure backup coverage unavailable");
            }
        }
        var now = clock.GetUtcNow().UtcDateTime;
        var active = (posture?.Findings ?? []).Where(row => row.Severity is "high" or "critical")
            .Select(row =>
            {
                var id = InstallationResearchCards.Hash(row.Id);
                var seen = previous?.Findings.FirstOrDefault(prior => prior.Id == id)?.FirstSeenAtUtc
                    ?? posture!.GeneratedAt;
                return new WardenSecurityFinding(id, row.Severity, "Security officer", seen,
                    row.DueAt, row.DueAt < now);
            }).ToArray();
        var credentials = posture?.Credentials;
        var expiries = (credentials?.Tokens.Where(row => row.State is not ("disabled" or "revoked"))
                .Select(row => row.ExpiresAt) ?? [])
            .Concat(credentials?.Inventory.Select(row => row.ExpiresAt) ?? []).ToArray();
        var (assurance, upload, local, stale) = ReadBackup();
        return new(now, posture is not null, posture is not null
            && posture.Versions.HostSource != SecurityPostureSources.Unavailable
            && posture.Credentials.InventorySource != SecurityPostureSources.Unavailable,
            active, credentials is null ? null : expiries.Count(at => at <= now),
            credentials is null ? null : expiries.Count(at => at > now && at <= now.AddDays(14)),
            LastProof(assurance, now, "off-host-copy", stale), LastProof(assurance, now, "isolated-restore", 30 * 24),
            upload, local, stale, coverage);
    }

    private (BackupAssuranceEvidence Assurance, DateTime? Upload, DateTime? Local, double StaleHours) ReadBackup()
    {
        try { return backup.ReadAssurance(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BackupException)
        {
            logger.LogWarning(ex, "Installation backup catalog unavailable");
            return (new(false, []), null, null, 0);
        }
    }

    internal static WardenBackupCoverage BackupCoverage(StructureResponse? structure)
    {
        // Match Structure's installation coverage: every reporting host and one row per existing location id.
        var locations = (structure?.Nodes ?? []).SelectMany(node => node.Facts?.DataLocations ?? [])
            .Where(location => location.Exists).DistinctBy(location => location.Id).ToArray();
        return new(locations.Length, locations.Count(row => row.Coverage is "backup" or "both"),
            locations.Count(row => row.Coverage == "none"), structure is not null && locations.Length > 0);
    }

    internal static WardenAssurance LastProof(BackupAssuranceEvidence inventory, DateTime cutoff, string kind,
        double maximumHours)
    {
        var proof = inventory.Proofs.Where(row => row.Kind == kind && row.VerifiedAtUtc <= cutoff
                && row.OffHostChecksumVerified && (kind != "isolated-restore" || row.Isolated && row.DataRecovered && row.KeysRecovered))
            .MaxBy(row => row.VerifiedAtUtc);
        if (proof is null) return new(inventory.Complete ? "none" : "unknown", null, null, null, inventory.Complete);
        var hours = (decimal)(cutoff - proof.VerifiedAtUtc).TotalHours;
        return new(hours > (decimal)maximumHours ? inventory.Complete ? "overdue" : "unknown" : "current",
            InstallationResearchCards.Hash(proof.Id), proof.VerifiedAtUtc, hours, inventory.Complete);
    }

    private static string Redact(string id) => OperatorCoordinationStore.Redact(id);
}
