using System.Net.Http.Json;
using AgentStudio.Host;
using AgentStudio.Runner;
using AgentStudio.Runtime;
using AgentStudio.Shared;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Integration;

public sealed class StudioRuntimeReaders(BuildIdentity build, PublishedArtifactSha published,
    V1ReviewExecutorRegistry registry, AttemptAuthorityService authority, PullGateStore gates,
    IConfiguration configuration, IHttpClientFactory clients)
{
    internal sealed record ObservedReader(RuntimeReaderIdentity Identity, string Source);

    public async Task<RuntimeReaderCohort> ReadAsync(CancellationToken ct)
        => new((await ReadWithSourcesAsync(ct)).Select(reader => reader.Identity).ToArray());

    internal async Task<IReadOnlyList<ObservedReader>> ReadWithSourcesAsync(CancellationToken ct)
    {
        var local = ObserveLocal();
        if (!TaskServerPlaneProxy.IsConfigured(configuration)) return local;
        using var client = clients.CreateClient(TaskServerPlaneProxy.ClientName);
        var server = await client.GetFromJsonAsync<RuntimeReaderCohort>("/api/v1/integrations/runtime-readers", ct);
        if (server is null || !server.Readers.Any(reader => reader.Role == RuntimeReaderRoles.TaskServer))
            throw new InvalidDataException("Active Task Server identity is unavailable.");
        local.AddRange(server.Readers.Select(reader => new ObservedReader(reader,
            reader.Role == RuntimeReaderRoles.TaskServer ? "build" : "task-server")));
        return local;
    }

    internal RuntimeReaderCohort ReadLocal()
        => new(ObserveLocal().Select(reader => reader.Identity).ToArray());

    private List<ObservedReader> ObserveLocal()
    {
        var readers = new List<ObservedReader>
        {
            new(FromBuild(RuntimeReaderRoles.Studio, "studio", build, published), "build"),
        };
        var snapshots = registry.ListCapabilitySnapshots();
        readers.AddRange(snapshots.Select(host => new ObservedReader(new RuntimeReaderIdentity(RuntimeReaderRoles.Runner,
            host.RunnerId + "/" + host.InstanceId, host.Release?.ReleaseId, host.Release?.Commit,
            host.Release?.ImageRef, host.Capabilities.Select(capability =>
                $"{capability.Key}:{capability.AdvertisedStatus}:{capability.HealthState}:{capability.Version}:{capability.IsFresh}")
                .ToArray()), "runner-snapshot")));
        readers.AddRange(authority.ListActiveReviewAttempts(includeExpired: true)
            .Where(attempt => attempt.Lease is not null)
            .Select(attempt => ReviewWorkerReader(attempt.Lease!, snapshots))
            .OfType<RuntimeReaderIdentity>()
            .DistinctBy(reader => reader.Instance)
            .Select(reader => new ObservedReader(reader, "review-lease")));
        readers.AddRange(gates.RuntimeReaders().Select(reader => new ObservedReader(reader, "pull-gate")));
        var sshHosts = configuration.GetSection("RemoteGate:ShardHosts").GetChildren()
            .Select(section => section["SshHost"]).Append(configuration["RemoteGate:SshHost"])
            .OfType<string>().Where(host => !string.IsNullOrWhiteSpace(host)).Distinct(StringComparer.Ordinal);
        foreach (var host in sshHosts)
        {
            var installation = configuration.GetSection($"RuntimeCompatibility:SshReleases:{host}");
            readers.Add(new(new(RuntimeReaderRoles.Gate, "ssh:" + host, installation["Release"],
                installation["Revision"], installation["Integrity"], ["ssh-gate"]), "ssh-gate"));
        }
        return readers;
    }

    /// <summary>
    /// The reader a leased review worker adds to the cohort, or null when a live
    /// runner reader already covers it. A lease of a live instance is that
    /// instance's reader. AGT-4805: a lease handed off at a planned restart keeps
    /// the old instance as its identity and records the adopting instance and
    /// the worker release at registration. A worker that runs the adopter's
    /// release is covered by the adopter; a worker on another release, for
    /// example an older one left running across a promotion, is a reader of its
    /// own release. A lease without a recorded worker release stays an unknown
    /// reader, which refuses publication.
    /// </summary>
    internal static RuntimeReaderIdentity? ReviewWorkerReader(AttemptLeaseDto lease,
        IReadOnlyList<RunnerCapabilitySnapshotDto> snapshots)
    {
        if (snapshots.Any(host => host.RunnerId == lease.ExecutorId && host.InstanceId == lease.ClientId))
            return null;
        var instance = lease.ExecutorId + "/" + lease.ClientId;
        if (lease.WorkerRelease is not { } worker)
            return new(RuntimeReaderRoles.Runner, instance, null, null, null, []);
        var adopter = lease.AdoptedByInstanceId is { } adopterId
            ? snapshots.FirstOrDefault(host => host.RunnerId == lease.ExecutorId && host.InstanceId == adopterId)
            : null;
        if (adopter?.Release is { } release
            && string.Equals(release.ReleaseId, worker.ReleaseId, StringComparison.Ordinal)
            && string.Equals(release.Commit, worker.Commit, StringComparison.OrdinalIgnoreCase)
            && (worker.ImageRef is null || string.Equals(release.ImageRef, worker.ImageRef, StringComparison.Ordinal)))
            return null;
        return new(RuntimeReaderRoles.Runner, instance, worker.ReleaseId, worker.Commit, worker.ImageRef,
            ["review-worker"]);
    }

    internal static RuntimeReaderIdentity FromBuild(string role, string instance, BuildIdentity identity,
        PublishedArtifactSha published)
        => new(role, instance, identity.Tag, identity.Dirty && !identity.Legacy ? null : published.Value ?? identity.Commit,
            identity.Legacy ? null : identity.Integrity, [role]);
}
