using AgentStudio.Clients;
using AgentStudio.Runner;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Operator;

/// <summary>One model-acceptance probe of a runner role, as its last advertisement stated it.</summary>
public sealed record OperatorHostAcceptance(string Cli, string Model, string Status, string? Detail,
    DateTime? ProbedAt, DateTime AdvertisedAt, bool Fresh);

/// <summary>
/// The claim load gate a runner reported in its heartbeat. <see cref="State"/>
/// is null when the role does not report one (an older runner).
/// <see cref="Reason"/> (AGT-4234) names what closed a closed gate, one of
/// <see cref="ClaimGateReasons"/>; null while open or from an older runner.
/// An open gate reads <c>worker-throttled</c> while <see cref="ThrottledWorker"/>
/// (AGT-5623) alone explains the host's memory pressure.
/// </summary>
public sealed record OperatorHostLoadGate(string? State, double? LoadPerCore, double? Threshold,
    string? ThresholdSource, DateTime? Since, long? SustainedSeconds, DateTime? ObservedAt, string? Reason = null,
    string? ThrottledWorker = null);

/// <summary>
/// AGT-4781: the facts of one runner role that <c>/api/clients</c> and the
/// coding capacity read do not carry: its kind, the heartbeat of its current
/// instance, the load gate with its threshold, and model acceptance per CLI.
/// </summary>
public sealed record OperatorHostRunner(string RunnerId, string Name, string HostId, string Kind,
    string InstanceId, string RunnerVersion, DateTime RegisteredAt, DateTime LastSeenAt, int? ActiveSlots,
    int? RoleMaxParallelism, double? CentralClaimMaxLoadPerCore, OperatorHostLoadGate LoadGate,
    IReadOnlyList<OperatorHostAcceptance> Acceptance, RunnerClaimHoldDto? ClaimHold = null,
    HostCodingPause? CodingPause = null);

public static class OperatorHostsEndpoints
{
    private const string AcceptancePrefix = "model-acceptance:";

    public static void MapOperatorHostsEndpoints(this WebApplication app)
    {
        app.MapGet("/api/operator/hosts", (V1ReviewExecutorRegistry registry, ClientIdentityStore clients,
            HostPreparationPauses pauses, TimeProvider clock) =>
        {
            var now = clock.GetUtcNow().UtcDateTime;
            return Results.Ok(new
            {
                observedAtUtc = now,
                runners = Project(registry.ListCapabilitySnapshots(), id => clients.Find(id)?.RunnerClaimMaxLoadPerCore, now, pauses.Of),
            });
        });
    }

    internal static IReadOnlyList<OperatorHostRunner> Project(IEnumerable<RunnerCapabilitySnapshotDto> snapshots,
        Func<string, double?> centralThreshold, DateTime now, Func<string, HostCodingPause?>? codingPause = null)
        => snapshots.Select(snapshot =>
        {
            var gate = snapshot.Telemetry?.ClaimLoadGate;
            var telemetry = snapshot.Telemetry;
            return new OperatorHostRunner(snapshot.RunnerId, snapshot.Name, snapshot.HostId, KindOf(snapshot),
                snapshot.InstanceId, snapshot.RunnerVersion, snapshot.RegisteredAt, snapshot.LastSeenAt,
                telemetry?.ActiveSlots, snapshot.RoleMaxParallelism, centralThreshold(snapshot.RunnerId),
                new OperatorHostLoadGate(gate?.State,
                    gate?.LoadPerCore ?? (telemetry is { Load1: { } load, CpuCores: > 0 } ? Math.Round(load / telemetry.CpuCores, 2) : null),
                    gate?.Threshold, gate?.ThresholdSource, gate?.Since, gate?.SustainedSeconds, telemetry?.ObservedAt,
                    gate?.Reason, gate?.ThrottledWorker),
                snapshot.Capabilities.Where(capability => capability.Key.StartsWith(AcceptancePrefix, StringComparison.Ordinal))
                    .Select(capability => Acceptance(capability, now)).OfType<OperatorHostAcceptance>()
                    .OrderBy(item => item.Cli, StringComparer.Ordinal).ThenBy(item => item.Model, StringComparer.Ordinal)
                    .ToArray(),
                telemetry?.ClaimHold is { } hold && hold.IsFresh(now) ? hold : null,
                codingPause?.Invoke(snapshot.RunnerId));
        }).ToArray();

    private static OperatorHostAcceptance? Acceptance(CapabilityHealthDto capability, DateTime now)
    {
        var parts = capability.Key[AcceptancePrefix.Length..].Split(':', 2);
        if (parts.Length != 2) return null;
        var fresh = capability.IsFresh && capability.FreshUntil > now;
        // A provider refusal or health drain the server holds wins over the runner's own verdict.
        var status = !fresh ? "unknown"
            : capability.HealthState != CapabilityHealthStates.Healthy ? "unavailable"
            : capability.AdvertisedStatus is "ready" or "unavailable" ? capability.AdvertisedStatus : "unknown";
        return new(parts[0], parts[1], status, capability.Reason ?? capability.Detail,
            capability.CredentialObservedAt, capability.AdvertisedAt, fresh);
    }

    private static string KindOf(RunnerCapabilitySnapshotDto snapshot)
    {
        bool Has(string key) => snapshot.Capabilities.Any(capability => capability.Key == key);
        return Has(CapabilityProtocol.CodingExecutor) ? "coding"
            : Has(CapabilityProtocol.ReviewExecutor) ? "review"
            : Has(GateCapabilities.Executor) ? "gate"
            : Has(IntegrationCapabilities.Executor) ? "integration"
            : Has(PostWorkCapabilities.Executor) ? "post"
            : "runner";
    }
}
