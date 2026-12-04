using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.OrchestrationDecisions;

public sealed record HostPlacementDecision(
    bool Eligible,
    IReadOnlyList<string> Matched,
    IReadOnlyList<string> Rejected,
    bool WarmPreferenceActive)
{
    public string Status => Eligible && !WarmPreferenceActive ? "eligible" :
        WarmPreferenceActive ? "warm-preference" : "rejected";
}

/// <summary>Pure claim eligibility. A mirror never becomes a hard capability.</summary>
public static class HostPlacementPolicy
{
    public static readonly TimeSpan AdvertisementLifetime = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan CodingPollLifetime = TimeSpan.FromSeconds(15);

    public static bool IsFresh(DateTime at, DateTime now, TimeSpan lifetime)
        => at <= now && now - at < lifetime;

    private static bool InWarmWindow(DateTime? enteredReadyAt, DateTime now, TimeSpan window)
        => enteredReadyAt is { } at && IsFresh(at, now, window);

    public static bool CanPreferWarmPeer(HostPlacementDecision eligibility, bool warmLocally,
        DateTime? enteredReadyAt, DateTime now, TimeSpan window)
        => eligibility.Eligible && !warmLocally && InWarmWindow(enteredReadyAt, now, window);

    public static (HostPlacementDecision Decision, CodingPlacementEvidence Evidence) CompleteCodingPlacement(
        HostPlacementDecision eligibility, string? baselineRefusal, bool warmLocally, DateTime? enteredReadyAt,
        bool enforced, string? peerId, string? peerRefusal)
    {
        if (baselineRefusal is not null)
            eligibility = eligibility with { Eligible = false, Rejected = [.. eligibility.Rejected, baselineRefusal] };
        var wait = eligibility.Eligible && peerId is not null && peerRefusal is null;
        var reason = !eligibility.Eligible ? string.Join(",", eligibility.Rejected)
            : wait ? "warm-repository-preference"
            : peerId is not null ? "warm-peer-unavailable"
            : warmLocally ? "warm-repository"
            : enteredReadyAt is null ? "ready-entry-unknown" : "warm-window-inactive";
        return (eligibility with { WarmPreferenceActive = wait },
            new CodingPlacementEvidence(enteredReadyAt, reason, enforced, peerId,
                peerId is null ? null : peerRefusal ?? "eligible"));
    }

    public static bool IsSupportedRequirement(string key)
    {
        var parts = key.Split(':', 2);
        if (key == CapabilityProtocol.AttemptContainment) return true;
        if (parts.Length != 2 || parts[1].Length == 0) return false;
        return parts[0] switch
        {
            "os" or "platform" => parts[1] is "linux" or "windows",
            "arch" => parts[1] is "x64" or "arm64",
            "executor" => parts[1] is "process" or "container" or "coding",
            "role" => parts[1] == "coding",
            "toolchain" or "repository" => true,
            "provider-auth" or "cli-execution" => parts[1] is "claude" or "codex" or "copilot" or "gemini",
            "model-acceptance" => parts[1].Split(':') is [("claude" or "codex" or "copilot" or "gemini"), { Length: > 0 }],
            _ => key is CapabilityProtocol.GitFetch or CapabilityProtocol.GitPush or CapabilityProtocol.GitWorkflowPush
                or CapabilityProtocol.Disk or CapabilityProtocol.HostNetwork or CapabilityProtocol.TaskServerConnectivity
                or CapabilityProtocol.TaskServerAuthority or CapabilityProtocol.LeaseAuthority,
        };
    }

    private static bool IsAdvertisementRequirement(string key)
        => key.Split(':', 2) is [var kind, var value] && kind switch
        {
            "os" or "arch" or "role" or "provider-auth" => true,
            "executor" => value is "process" or "container",
            "toolchain" => value.StartsWith("sha256:", StringComparison.Ordinal),
            "repository" => key is not (CapabilityProtocol.RepositoryAccess or CapabilityProtocol.RepositoryCredentialAccess
                or CapabilityProtocol.RepositoryFileSystem),
            _ => false,
        };

    public static HostPlacementDecision Decide(
        HostPlacementAdvertisement? host,
        string role,
        string repositoryId,
        IReadOnlyList<string> requirements,
        DateTime now,
        bool allocationAcknowledged,
        bool grantAvailable,
        bool validateCodingAdvertisement = false)
    {
        var matched = new List<string>();
        var rejected = new List<string>();
        if (host is null)
            rejected.Add("host-advertisement-missing");
        else if (validateCodingAdvertisement && !IsFresh(host.UpdatedAt, now, AdvertisementLifetime))
            rejected.Add("host-advertisement-stale");
        else
        {
            Match("role:" + role, host.Roles.Contains(role, StringComparer.Ordinal));
            Match("repository:" + repositoryId,
                host.RepositoryIds.Contains(repositoryId, StringComparer.Ordinal));
            foreach (var requirement in requirements.Distinct(StringComparer.Ordinal))
            {
                if (validateCodingAdvertisement && !IsSupportedRequirement(requirement))
                {
                    rejected.Add("unsupported-placement-requirement:" + requirement);
                    continue;
                }
                if (validateCodingAdvertisement && !IsAdvertisementRequirement(requirement)) continue;
                var parts = requirement.Split(':', 2);
                if (parts.Length != 2) continue;
                var ok = parts[0] switch
                {
                    "os" => host.OperatingSystem == parts[1],
                    "arch" => host.Architecture == parts[1],
                    "executor" => host.Executors.Contains(parts[1], StringComparer.Ordinal),
                    "toolchain" => host.ToolchainDigests.Contains(parts[1], StringComparer.Ordinal),
                    "provider-auth" => host.ProviderBindings.Contains(parts[1], StringComparer.Ordinal),
                    "repository" => host.RepositoryIds.Contains(parts[1], StringComparer.Ordinal),
                    "role" => host.Roles.Contains(parts[1], StringComparer.Ordinal),
                    _ => true,
                };
                if (parts[0] is "os" or "arch" or "executor" or "toolchain" or "provider-auth" or "repository" or "role")
                    Match(requirement, ok);
            }
        }
        Match("allocation-version", allocationAcknowledged);
        Match("host-grant", grantAvailable);
        return new HostPlacementDecision(rejected.Count == 0, matched, rejected, WarmPreferenceActive: false);

        void Match(string key, bool ok)
        {
            if (ok) matched.Add(key);
            else rejected.Add(key + "-mismatch");
        }
    }
}
