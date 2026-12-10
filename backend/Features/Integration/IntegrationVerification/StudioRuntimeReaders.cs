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
    public async Task<RuntimeReaderCohort> ReadAsync(CancellationToken ct)
    {
        var local = ReadLocal();
        if (!TaskServerPlaneProxy.IsConfigured(configuration)) return local;
        using var client = clients.CreateClient(TaskServerPlaneProxy.ClientName);
        var server = await client.GetFromJsonAsync<RuntimeReaderCohort>("/api/v1/integrations/runtime-readers", ct);
        if (server is null || !server.Readers.Any(reader => reader.Role == RuntimeReaderRoles.TaskServer))
            throw new InvalidDataException("Active Task Server identity is unavailable.");
        return new([.. local.Readers, .. server.Readers]);
    }

    internal RuntimeReaderCohort ReadLocal()
    {
        var readers = new List<RuntimeReaderIdentity>
        {
            FromBuild(RuntimeReaderRoles.Studio, "studio", build, published),
        };
        var snapshots = registry.ListCapabilitySnapshots();
        readers.AddRange(snapshots.Select(host => new RuntimeReaderIdentity(RuntimeReaderRoles.Runner,
            host.RunnerId + "/" + host.InstanceId, host.Release?.ReleaseId, host.Release?.Commit,
            host.Release?.ImageRef, host.Capabilities.Select(capability =>
                $"{capability.Key}:{capability.AdvertisedStatus}:{capability.HealthState}:{capability.Version}:{capability.IsFresh}")
                .ToArray())));
        readers.AddRange(authority.ListActiveReviewAttempts(includeExpired: true)
            .Where(attempt => attempt.Lease is not null)
            .Select(attempt => ReviewWorkerReader(attempt.Lease!, snapshots))
            .OfType<RuntimeReaderIdentity>()
            .DistinctBy(reader => reader.Instance));
        readers.AddRange(gates.RuntimeReaders());
        var sshHosts = configuration.GetSection("RemoteGate:ShardHosts").GetChildren()
            .Select(section => section["SshHost"]).Append(configuration["RemoteGate:SshHost"])
            .OfType<string>().Where(host => !string.IsNullOrWhiteSpace(host)).Distinct(StringComparer.Ordinal);
        foreach (var host in sshHosts)
        {
            var installation = configuration.GetSection($"RuntimeCompatibility:SshReleases:{host}");
            readers.Add(new(RuntimeReaderRoles.Gate, "ssh:" + host, installation["Release"],
                installation["Revision"], installation["Integrity"], ["ssh-gate"]));
        }
        return new(readers);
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
