namespace AgentStudio.TaskServer.Contracts.RunnerWire;

// Wire contract between Studio and a run-target host (IP-1). The host polls
// GET desired-state and POSTs observed-state and deploy-job reports; Studio
// never opens a connection to the host. Secret values never appear here:
// SecretRefs carries names that the host resolves just in time. The host
// removes an app only when Studio names it in Removals; an app Studio does
// not mention, or whose project Studio lists in Skipped, keeps running.

public sealed record RunTargetResources(double Cpus, int MemoryMb, int PidsLimit);

public sealed record RunTargetDesiredState(
    string HostId,
    DateTime GeneratedAt,
    IReadOnlyList<RunTargetEnvironmentSpec> Environments,
    IReadOnlyList<RunTargetSkip>? Skipped = null,
    IReadOnlyList<RunTargetRemoval>? Removals = null,
    IReadOnlyList<RunTargetDatabaseDeletion>? DatabaseDeletions = null,
    IReadOnlyList<RunTargetDatabaseOperation>? DatabaseOperations = null);

/// <summary>
/// A project whose declarations or state Studio could not read in this poll:
/// <c>checkout-missing</c>, <c>declarations-missing</c>, <c>declaration-invalid</c>,
/// <c>declaration-unreadable</c> or <c>state-unreadable</c>.
/// </summary>
public sealed record RunTargetSkip(string Project, string Reason);

/// <summary>
/// Explicit signal to take an environment off the host. The host acknowledges
/// with an observation in state <c>removed</c>, which ends the signal.
/// </summary>
public sealed record RunTargetRemoval(string Project, string EnvironmentId);

/// <summary>
/// Desired state of one environment. <see cref="Artifact"/> is null when no
/// healthy release exists yet. <see cref="JobId"/> and <see cref="LeaseToken"/>
/// name the AGT-3176 deploy job this convergence answers, if any.
/// <see cref="Domains"/> holds only the domains this environment owns on the
/// host; <see cref="RefusedDomains"/> lists declared domains that another
/// environment on the same host claimed first.
/// </summary>
public sealed record RunTargetEnvironmentSpec(
    string Project,
    string EnvironmentId,
    string Kind,
    string? Artifact,
    int ContainerPort,
    string HealthPath,
    IReadOnlyList<string> Domains,
    string Edge,
    IReadOnlyDictionary<string, string> Variables,
    IReadOnlyList<string> SecretRefs,
    RunTargetResources Resources,
    string? JobId,
    string? LeaseToken,
    bool IsRollback,
    IReadOnlyList<string>? RefusedDomains = null,
    IReadOnlyList<RunTargetDatabaseSpec>? Databases = null,
    bool RuntimeIdentity = false);

/// <summary>
/// A managed database of one environment (AGT-3877). <see cref="PasswordRef"/>
/// is the <c>secret://</c> reference Studio generated and bound to the
/// environment; the host resolves it just in time and never receives the value
/// in the desired state. The host provisions PostgreSQL on a network that only
/// this environment's app containers join, with its own named volume.
/// </summary>
public sealed record RunTargetDatabaseSpec(
    string Name,
    string Engine,
    string Version,
    string Size,
    RunTargetResources Resources,
    string Variable,
    string PasswordRef,
    RunTargetBackupPolicy? Backup = null);

/// <summary>
/// How often the host dumps a managed database and how long it keeps the dumps
/// (AGT-3878). A dump is kept while it is younger than <see cref="RetentionDays"/>
/// or one of the <see cref="MinimumKept"/> newest.
/// </summary>
public sealed record RunTargetBackupPolicy(int IntervalHours, int RetentionDays, int MinimumKept)
{
    public static readonly RunTargetBackupPolicy Default = new(24, 7, 3);
}

/// <summary>
/// An operation Studio asks the host to run on a managed database (AGT-3878):
/// <c>backup</c> dumps <see cref="Name"/> now; <c>verify</c> restores backup
/// <see cref="BackupId"/> of <see cref="Name"/> into a scratch database; <c>restore</c>
/// replaces the data of <see cref="TargetName"/>, which is <see cref="Name"/> or another
/// database of the same environment, with that backup. A restore that reaches the host
/// is approved; the host answers once with a <see cref="RunTargetDatabaseOperationResult"/>.
/// </summary>
public sealed record RunTargetDatabaseOperation(string Id, string Project, string EnvironmentId, string Name,
    string Kind, string? BackupId, string? TargetName, string? BenchmarkSql = null);

/// <summary>One dump the host keeps for a database, outside its volume.</summary>
public sealed record RunTargetBackupRecord(string Id, DateTime TakenAt, long Bytes, string Kind,
    DateTime? VerifiedAt = null, int? VerifiedTables = null);

/// <summary>What one operation did. <see cref="State"/> is <c>succeeded</c> or <c>failed</c>.</summary>
public sealed record RunTargetDatabaseOperationResult(string Id, string Project, string EnvironmentId, string Name,
    string State, string? Message, DateTime FinishedAt, string? BackupId = null);

/// <summary>An owner's confirmed deletion of a database the environment no longer declares; the host drops its volume.</summary>
public sealed record RunTargetDatabaseDeletion(string Project, string EnvironmentId, string Name);

/// <summary>
/// What the host runs for one managed database. <see cref="State"/> is in
/// the database state vocabulary; <c>deleted</c> confirms a deletion.
/// </summary>
public sealed record RunTargetDatabaseObservation(
    string Project,
    string EnvironmentId,
    string Name,
    string State,
    string? Version,
    long? VolumeBytes,
    DateTime ObservedAt,
    bool? Ready = null,
    int? Connections = null,
    int? MaxConnections = null,
    IReadOnlyList<RunTargetBackupRecord>? Backups = null,
    DateTime? LastBackupAttemptAt = null,
    string? LastBackupError = null);

public sealed record RunTargetObservedReport(IReadOnlyList<RunTargetObservation> Environments,
    IReadOnlyList<RunTargetDatabaseObservation>? Databases = null,
    IReadOnlyList<RunTargetDatabaseOperationResult>? DatabaseOperations = null);

public sealed record RunTargetObservation(
    string Project,
    string EnvironmentId,
    string State,
    string? RunningArtifact,
    string? PreviousArtifact,
    int Restarts,
    DateTime ObservedAt,
    IReadOnlyList<RunTargetEvent> Events,
    IReadOnlyList<string>? CrashOutput = null);

public sealed record RunTargetEvent(DateTime At, string Kind, string? Artifact);
