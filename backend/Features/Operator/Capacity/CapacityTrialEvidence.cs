using AgentStudio.Clients;
using AgentStudio.Host;
using AgentStudio.Projects;
using AgentStudio.Registry;
using AgentStudio.Runner;
using AgentStudio.Shared;
using AgentStudio.Tasks;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Operator;

internal sealed class CapacityTrialEvidence(IConfiguration configuration, V1ReviewExecutorRegistry executors,
    ProjectRegistry projects, ProjectSettingsService settings, TaskScannerService scanner, AiOperatorDecisionGateway decisions)
{
    private static readonly TimeSpan PressureFreshness = TimeSpan.FromMinutes(2);

    internal CapacityTrialObservation Read(OperatorFamilyScope scope, CapacityTrialPlan plan,
        ClientIdentity? client, DateTimeOffset now)
    {
        if (TaskServerPlaneProxy.IsConfigured(configuration))
            return Unknown("capacity-authority-not-supported");
        if (client is null || client.Kind == ClientIdentityKind.Retired || client.RunnerDaemonState != "running")
            return Unknown("runner-not-available");

        var host = executors.ListCapabilitySnapshots().SingleOrDefault(row =>
            string.Equals(row.RunnerId, client.Id, StringComparison.OrdinalIgnoreCase));
        if (host is null || string.IsNullOrWhiteSpace(host.HostId) || string.IsNullOrWhiteSpace(host.InstanceId))
            return Unknown("host-revision-unavailable");

        var project = projects.FindByIdOrDisplayName(scope.Project);
        var queue = scanner.TryGetPublishedBoard()?.Live
            .Where(task => !task.Fixture && task.State == TaskStates.Ready && project is not null
                && (string.Equals(task.WatchPath, project.StorageLocation, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(task.ProjectName, project.Id, StringComparison.OrdinalIgnoreCase)))
            .DistinctBy(CodingCapacityProjection.Key, StringComparer.OrdinalIgnoreCase).Count();
        var telemetry = host.Telemetry;
        var gate = telemetry?.ClaimLoadGate;
        var revision = OperatorAdmissionJournal.Digest(new
        {
            host.HostId, host.InstanceId, host.RegisteredAt, host.RunnerVersion, host.RoleMaxParallelism,
            LocalLoadLimit = gate?.Threshold,
        });
        var ceiling = host.EffectiveMaxParallelism ?? client.RunnerEffectiveMaxParallelism;
        if (ceiling is { } effective && host.RoleMaxParallelism is { } role)
            ceiling = Math.Min(effective, role);

        var assigned = project is { Archived: false } && project.WorkspaceId == scope.Workspace &&
            CodingCapacityService.Assigned(settings.Get(project.Id),
                new(host.RunnerId, host.Name, host.HostId, 0, 0,
                    host.Capabilities.Where(cap => cap.IsFresh).Select(cap => cap.Key).ToHashSet(StringComparer.Ordinal)));
        var fresh = telemetry is not null && Fresh(telemetry.ObservedAt, now) && Fresh(host.LastSeenAt, now);
        var load = fresh && telemetry is { CpuCores: > 0, Load1: { } load1 } ? load1 / telemetry.CpuCores : (double?)null;
        double? memory = fresh && telemetry is { MemoryUsedBytes: >= 0, MemoryTotalBytes: > 0 }
            ? telemetry.MemoryUsedBytes * 100d / telemetry.MemoryTotalBytes : null;
        var refusal = !assigned ? "runner-outside-project"
            : !host.Capabilities.Any(cap => cap.IsFresh && cap.Key == CapabilityProtocol.CodingExecutor) ? "coding-capability-unavailable"
            : host.Status != "active" || host.HostAdmission.AdmissionState != "open" ||
                client.DrainRequestedAt is not null || client.RetireRequestedAt is not null ? "host-admission-held"
            : !fresh || memory is null ? "host-pressure-unavailable"
            : decisions.ReadCapacityTrialPressure(load, gate?.Threshold, gate?.State, plan.StopLoadPerCore)
                ?? (ceiling is not > 0 ? "effective-host-ceiling-unavailable" : queue is null ? "ready-queue-unavailable" : null);
        return new(host.HostId, revision, telemetry?.ObservedAt, fresh ? ceiling : null, fresh ? telemetry?.ActiveSlots : null,
            load, gate?.Threshold, gate?.State, memory, queue, refusal);

        CapacityTrialObservation Unknown(string reason) => new(plan.Host, "unknown", null, null, null,
            null, null, null, null, null, reason);
    }

    private static bool Fresh(DateTime at, DateTimeOffset now) =>
        at <= now.UtcDateTime && now.UtcDateTime - at <= PressureFreshness;
}
