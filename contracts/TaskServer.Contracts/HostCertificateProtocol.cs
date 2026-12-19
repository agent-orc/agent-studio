using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace AgentStudio.TaskServer.Contracts;

public static class HostCertificateProtocol
{
    public const string Path = "/api/v1/runner/host-certificate";
    public const string Bearer = "bearer";
    public const string Certificate = "certificate";
    public static TimeSpan Lifetime { get; } = TimeSpan.FromHours(24);

    public static string HostPath(string hostId) => $"/host/{PathSegment(hostId)}";

    public static string Subject(string trustDomain, string hostId)
        => $"spiffe://{trustDomain}{HostPath(hostId)}";

    public static string? PublicTrustDomain(string? configured)
    {
        var domain = configured?.Trim().TrimEnd('.').ToLowerInvariant();
        if (string.IsNullOrEmpty(domain)) return null;
        if (Uri.CheckHostName(domain) != UriHostNameType.Dns || !Regex.IsMatch(domain, @"^[a-z0-9.-]{1,253}$"))
            throw new InvalidOperationException("WorkloadIdentity:PublicHostName must be a DNS name.");
        return domain;
    }

    public static string InstallationDomain(string id)
    {
        // Preserve the installation's identity even when its ID cannot be a DNS label.
        var label = Regex.IsMatch(id, @"^[a-z0-9](?:[a-z0-9-]{0,56}[a-z0-9])?$")
            ? id : Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(id)))[..32];
        return $"inst-{label}.agent-studio.internal";
    }

    public static string PathSegment(string value)
    {
        // Reserve '~' for encoded names to keep legacy names distinct from legal names.
        if (value is not ("." or "..") && Regex.IsMatch(value, @"\A[A-Za-z0-9._-]+\z")) return value;
        return "~" + Convert.ToHexStringLower(Encoding.UTF8.GetBytes(value));
    }
}

public sealed record HostSvidRequest(string SigningRequest);
public sealed record HostSvidResponse(string Certificate);
