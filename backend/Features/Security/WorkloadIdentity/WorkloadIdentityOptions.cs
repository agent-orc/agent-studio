using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace AgentStudio.Security;

internal sealed record WorkloadIdentityOptions(string? Issuer, string PathPrefix, string? TrustDomain,
    string? KeyFile, string Workspace, TimeSpan RotationInterval,
    IReadOnlyDictionary<string, IReadOnlySet<string>> Targets, string? PublicationDirectory = null)
{
    internal const string DiscoverySuffix = "/.well-known/openid-configuration";
    internal const string JwksSuffix = "/jwks.json";

    internal static WorkloadIdentityOptions Read(IConfiguration configuration)
    {
        var section = configuration.GetSection("WorkloadIdentity");
        var workspace = SecretStorePaths.WorkspaceRoot(configuration);
        if (string.IsNullOrWhiteSpace(section["IssuerUrl"]) || SecurityProfiles.IsPublicDemo(configuration))
            return new(null, "", null, null, workspace, TimeSpan.FromDays(90),
                new Dictionary<string, IReadOnlySet<string>>());

        var configuredIssuer = section["IssuerUrl"]!.TrimEnd('/');
        if (!Uri.TryCreate(configuredIssuer, UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps || uri.Host.Length == 0
            || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0
            || !string.Equals(configuredIssuer, uri.GetLeftPart(UriPartial.Path).TrimEnd('/'), StringComparison.Ordinal)
            || !Regex.IsMatch(uri.AbsolutePath, @"^/(?:[A-Za-z0-9_-]+(?:/[A-Za-z0-9_-]+)*)?$"))
            throw new InvalidOperationException("WorkloadIdentity:IssuerUrl must be a canonical HTTPS URL with an optional path.");

        var publicHost = section["PublicHostName"]?.Trim().TrimEnd('.').ToLowerInvariant();
        if (!string.IsNullOrEmpty(publicHost) && (Uri.CheckHostName(publicHost) != UriHostNameType.Dns
            || !Regex.IsMatch(publicHost, @"^[a-z0-9.-]{1,253}$")))
            throw new InvalidOperationException("WorkloadIdentity:PublicHostName must be a DNS name.");

        var trustDomain = string.IsNullOrEmpty(publicHost) ? InstallationDomain(configuration) : publicHost;
        var days = section.GetValue("RotationDays", 90);
        if (days < 2)
            throw new InvalidOperationException("WorkloadIdentity:RotationDays must be at least two days.");

        var targets = section.GetSection("Targets").GetChildren().ToDictionary(target => target.Key,
            IReadOnlySet<string> (target) => target.GetSection("Audiences").GetChildren()
                .Select(value => value.Value).OfType<string>()
                .Where(value => !string.IsNullOrWhiteSpace(value)).ToHashSet(StringComparer.Ordinal),
            StringComparer.Ordinal);
        var directory = section["PublicationDirectory"];
        if (!string.IsNullOrEmpty(directory) && !Path.IsPathFullyQualified(directory))
            throw new InvalidOperationException("WorkloadIdentity:PublicationDirectory must be an absolute path.");

        return new(configuredIssuer, uri.AbsolutePath.TrimEnd('/'), trustDomain,
            section["KeyFile"], workspace, TimeSpan.FromDays(days), targets, directory is { Length: > 0 } ? Path.GetFullPath(directory) : null);
    }

    private static string? InstallationDomain(IConfiguration configuration)
    {
        var id = configuration[ConnectivityManifestLoader.ManifestPathKey] is { Length: > 0 } manifest
            ? InstallationConnectivityManifest.Parse(File.ReadAllText(manifest)).InstallationId
            : configuration["WorkloadIdentity:InstallationId"]?.Trim();
        if (string.IsNullOrEmpty(id)) return null;

        // Preserve the installation's identity even when its ID cannot be a DNS label.
        var label = Regex.IsMatch(id, @"^[a-z0-9](?:[a-z0-9-]{0,56}[a-z0-9])?$")
            ? id : Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(id)))[..32];
        return DomainForId(label);
    }

    internal static bool ContainsPath(string root, string path)
    {
        var relative = Path.GetRelativePath(root, path);
        return relative != ".." && !relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
            && !Path.IsPathRooted(relative);
    }

    internal static string ResolveLinks(string path)
    {
        var parent = Path.GetDirectoryName(path);
        if (parent is null) return path;
        var candidate = Path.Combine(ResolveLinks(parent), Path.GetFileName(path));
        var entry = Directory.Exists(candidate) ? (FileSystemInfo)new DirectoryInfo(candidate) : new FileInfo(candidate);
        return entry.LinkTarget is null ? candidate : entry.ResolveLinkTarget(returnFinalTarget: true)!.FullName;
    }

    internal static string DomainForId(string id) => $"inst-{id}.agent-studio.internal";
}
