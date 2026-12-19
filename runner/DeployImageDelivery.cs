using System.Text.RegularExpressions;

namespace AgentRunner;

internal static partial class DeployImageDelivery
{
    internal const string RegistryConfig = """{"auths":{"https://index.docker.io/v1/":{}}}""";
    internal const string LocalDocker = "unix:///var/run/docker.sock";

    internal static string Resolve(string artifact, string? registry)
    {
        if (!ImagePattern().IsMatch(artifact))
            throw new InvalidDataException("Image reference is invalid.");

        var slash = artifact.IndexOf('/');
        if (slash < 0 || !artifact[..slash].Split(':')[0].TrimEnd('.')
                .Equals("ghcr.io", StringComparison.OrdinalIgnoreCase)) return artifact;
        if (registry is null || !RegistryPattern().IsMatch(registry)
            || registry.Split(':')[0].TrimEnd('.') is "ghcr.io" or "docker.io" or "registry-1.docker.io")
            throw new InvalidOperationException("Set STUDIO_ARTIFACT_REGISTRY to the internal registry and mirror the release digest.");
        return registry + artifact[slash..];
    }

    [GeneratedRegex(@"\A[a-zA-Z0-9][a-zA-Z0-9./:_-]*@sha256:[0-9a-f]{64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex ImagePattern();
    [GeneratedRegex(@"\A(?=[a-z0-9.-]*[.:])[a-z0-9][a-z0-9.-]*(?::[0-9]+)?\z", RegexOptions.CultureInvariant)]
    private static partial Regex RegistryPattern();
}
