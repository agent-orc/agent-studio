using System.Net.Http.Json;
using AgentStudio.CliHosting.RuntimeAssets;
using AgentStudio.Host;
using AgentStudio.Runner;
using AgentStudio.Runtime;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Pipeline;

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
            .Select(attempt => attempt.Lease!)
            .Where(lease => !snapshots.Any(host => host.RunnerId == lease.ExecutorId
                && host.InstanceId == lease.ClientId))
            .Select(lease => new RuntimeReaderIdentity(RuntimeReaderRoles.Runner,
                lease.ExecutorId + "/" + lease.ClientId, null, null, null, []))
            .DistinctBy(reader => reader.Instance));
        readers.AddRange(gates.RuntimeReaders());
        var sshHosts = configuration.GetSection("RemoteGate:ShardHosts").GetChildren()
            .Select(section => section["SshHost"]).Append(configuration["RemoteGate:SshHost"])
            .OfType<string>().Where(host => !string.IsNullOrWhiteSpace(host)).Distinct(StringComparer.Ordinal);
        // AGT-4735: deploy tooling records SSH gate releases beside the catalog; configuration wins.
        var recorded = RuntimeAssetCatalog.ReadSshReleases(configuration["RuntimeCompatibility:ArtifactRoot"]);
        foreach (var host in sshHosts)
        {
            var installation = configuration.GetSection($"RuntimeCompatibility:SshReleases:{host}");
            if (string.IsNullOrWhiteSpace(installation["Release"]) && recorded.TryGetValue(host, out var record))
            {
                readers.Add(new(RuntimeReaderRoles.Gate, "ssh:" + host, record.Release, record.Revision,
                    record.Integrity, ["ssh-gate"]));
                continue;
            }
            readers.Add(new(RuntimeReaderRoles.Gate, "ssh:" + host, installation["Release"],
                installation["Revision"], installation["Integrity"], ["ssh-gate"]));
        }
        return new(readers);
    }

    internal static RuntimeReaderIdentity FromBuild(string role, string instance, BuildIdentity identity,
        PublishedArtifactSha published)
        => new(role, instance, identity.Tag, identity.Dirty && !identity.Legacy ? null : published.Value ?? identity.Commit,
            identity.Legacy ? null : identity.Integrity, [role]);
}
