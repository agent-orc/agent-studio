namespace AgentStudio.Projects.RunTargets;

// Wire contract between Studio and a run-target host (IP-1). The host polls
// GET desired-state and POSTs observed-state and deploy-job reports; Studio
// never opens a connection to the host. Secret values never appear here:
// SecretRefs carries names that the host resolves just in time. The host
// removes an app only when Studio names it in Removals; an app Studio does
// not mention, or whose project Studio lists in Skipped, keeps running.

/// <summary>Hosting part of a container environment declared with <c>destination: "edge"</c>.</summary>
public sealed record RunTargetHosting(
    IReadOnlyList<string> Domains,
    string Edge,
    string HealthPath,
    IReadOnlyDictionary<string, string> Variables,
    RunTargetResources Resources,
    bool RuntimeIdentity = false);

/// <summary>Operator confirmation of a pending removal; without a host it applies to every host it is pending on.</summary>
public sealed record RunTargetRemovalConfirmRequest(string? HostId);

/// <summary>Replaces a project's operator-owned run-target domain suffixes.</summary>
public sealed record RunTargetDomainSuffixesRequest(IReadOnlyList<string>? Suffixes);

/// <summary>A container template that the deploy host must supervise between deploy jobs.</summary>
public sealed record DeployHostContainerTarget(string Project, string EnvironmentId, string Container,
    string Artifact);

public static class RunTargetVocabulary
{
    public const string EdgeDestination = "edge";
    public static readonly IReadOnlySet<string> EdgeModes = new HashSet<string>(StringComparer.Ordinal)
        { "acme", "cloudflare" };
    public static readonly IReadOnlySet<string> States = new HashSet<string>(StringComparer.Ordinal)
        { "running", "starting", "unhealthy", "crash-loop", "stopped", "failed", "removed" };
    public static readonly IReadOnlySet<string> EventKinds = new HashSet<string>(StringComparer.Ordinal)
    {
        "pulled", "started", "health-ok", "health-failed", "swapped", "rolled-back",
        "crash-restart", "crash-loop", "crash-rollback", "stopped", "deploy-step-failed", "domain-conflict",
    };

    /// <summary>
    /// <c>retained</c>: no longer declared, container stopped, volume kept until
    /// an owner deletes it. <c>upgrade-refused</c>: the deploy asked for another
    /// major version, which the host does not apply to existing data.
    /// </summary>
    public static readonly IReadOnlySet<string> DatabaseStates = new HashSet<string>(StringComparer.Ordinal)
        { "provisioning", "running", "unhealthy", "failed", "retained", "upgrade-refused", "deleted" };

    public static readonly IReadOnlySet<string> DatabaseOperationKinds = new HashSet<string>(StringComparer.Ordinal)
        { "backup", "verify", "restore" };

    /// <summary><c>pre-restore</c>: the dump the host takes of a database right before a restore replaces its data.</summary>
    public static readonly IReadOnlySet<string> BackupKinds = new HashSet<string>(StringComparer.Ordinal)
        { "scheduled", "manual", "pre-restore" };
}
