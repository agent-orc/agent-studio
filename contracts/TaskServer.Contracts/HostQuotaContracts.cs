using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace AgentStudio.TaskServer.Contracts;

/// <summary>Only a digest of a non-secret account identity crosses the host channel.</summary>
public sealed record HostQuotaClaimRequest(string InstanceId, string Provider, string SubscriptionKey,
    ProviderAccountObservation? Account = null);

public sealed record HostQuotaClaimResponse(bool Granted, string? ProbeId, DateTime? NextAt, string? Reason,
    HostQuotaReadingDto? Reading = null, string? SubscriptionKey = null);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ProviderAccountObservation(string? Digest, string? Generation, bool IsAlias = false);

public sealed record ProviderAccountBindingDto(string HostId, string RunnerId, string Provider,
    string? ObservedAccountDigest, string? Generation, string Confidence, string SubscriptionKey,
    bool RegistryMatched, string Revision, DateTime ObservedAt, bool RequiresReconfirmation = false);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ConfirmProviderAccountRequest(string Revision, string AccountDigest);

public static class ProviderAccountDigest
{
    public static string Create(string provider, string? identity)
    {
        var normalized = string.IsNullOrWhiteSpace(identity)
            ? "provider:" + provider
            : "account:" + provider + ":" + identity.Trim().ToLowerInvariant();
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)));
    }
}

public sealed record HostQuotaWindowDto(string Label, double? UsedPct, DateTime? ResetAt, string? ResetLabel);

/// <summary>Parsed quota only. Terminal output and credentials have no wire field.</summary>
public sealed record HostQuotaReportRequest(
    string InstanceId, string Provider, string SubscriptionKey, string ProbeId,
    DateTime ObservedAt, string? CliVersion, string? Plan,
    IReadOnlyList<HostQuotaWindowDto> Windows, string? Error, string? HostTimeZone = null);

/// <summary>
/// The last good reading of one subscription. A later failed try only fills the
/// <c>Probe…</c> fields; <paramref name="Error"/> is set when no good reading exists.
/// </summary>
public sealed record HostQuotaReadingDto(
    string Provider, string SubscriptionKey, string HostId, DateTime ObservedAt,
    string? CliVersion, string? Plan, IReadOnlyList<HostQuotaWindowDto> Windows,
    string? Error, DateTime? ProbeFailedAt = null, string? HostTimeZone = null,
    string? ProbeError = null, string? ProbeFailedHostId = null);
