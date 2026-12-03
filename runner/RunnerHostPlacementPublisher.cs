using System.Runtime.InteropServices;
using AgentStudio.TaskServer.Contracts;

namespace AgentRunner;

internal sealed class RunnerHostPlacementPublisher(RunnerOptions options, TaskServerClient client)
{
    public async Task PublishAsync(
        IReadOnlyList<string> repositories, IReadOnlyList<(string ProjectId, DateTime ObservedAt)> warm,
        TimeProvider clock, CancellationToken ct)
    {
        var architecture = RuntimeInformation.OSArchitecture switch
        {
            Architecture.X64 => "x64",
            Architecture.Arm64 => "arm64",
            _ => null,
        };
        var os = OperatingSystem.IsLinux() ? "linux" : OperatingSystem.IsWindows() ? "windows" : null;
        if (architecture is null || os is null) return;

        var capabilities = client.PlacementCapabilities;
        var containment = capabilities.FirstOrDefault(item => item.Key == CapabilityProtocol.AttemptContainment);
        if (containment is not { Status: "ready", Identity: "process" or "container" }) return;
        var image = containment.Version;
        string[] digests = image is not null && WorkContainers.RoleImageManifest.IsPinned(image)
            ? [image[(image.LastIndexOf('@') + 1)..]]
            : [];
        var providers = capabilities
            .Where(item => item is { Category: "provider-auth", Status: "ready", CredentialHealth: "valid",
                ServiceAvailability: "available", Identity: { Length: > 0 and <= 160 } }
                && (item.ExpiresAt is null || item.ExpiresAt > DateTime.UtcNow))
            .Select(item => item.Identity!)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .Take(32)
            .ToArray();
        var version = await client.GetHostPlacementVersionAsync(options.Hostname, ct);
        var cutoff = clock.GetUtcNow().UtcDateTime - HostPlacementProtocol.RepositoryProofLifetime;
        var warmRepositories = warm.Where(proof => proof.ObservedAt > cutoff)
            .Select(proof => proof.ProjectId).ToArray();
        var request = new UpsertHostPlacementRequest(options.RunnerId, client.RunnerInstanceId,
            ["coding"], os, architecture, [containment.Identity], digests, providers, repositories,
            warmRepositories, version, RunnerObserved: true);
        try
        {
            await client.AdvertiseHostPlacementAsync(options.Hostname, request, ct);
        }
        catch (Exception exception) when (!ct.IsCancellationRequested
            && RemoteRunnerDaemon.IsTransientServerFault(exception))
        {
            // The server may have committed before the response was lost. Retry
            // the same compare-and-swap so a replay cannot refresh older evidence.
            await client.AdvertiseHostPlacementAsync(options.Hostname, request, ct);
        }
    }
}
