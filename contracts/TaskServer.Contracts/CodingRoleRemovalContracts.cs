namespace AgentStudio.TaskServer.Contracts;

/// <summary>
/// H9 (AGT-4405, decision D4 A): one resumable removal operation for the coding
/// role of a physical host. Sibling review and gate roles keep their
/// identities, enrolment rows and credentials.
/// </summary>
public static class CodingRoleRemovalStates
{
    /// <summary>New coding claims are refused; renewals, reports and salvage continue.</summary>
    public const string Draining = "draining";

    /// <summary>Task Server authority is revoked; at least one cleanup receipt is still open.</summary>
    public const string CleanupPending = "cleanup-pending";

    /// <summary>Every cleanup receipt is terminal. The row stays as a tombstone.</summary>
    public const string Completed = "completed";
}

public static class CodingRoleRemovalModes
{
    public const string Graceful = "graceful";
    public const string Emergency = "emergency";

    public static bool IsValid(string? mode) => mode is Graceful or Emergency;
}

public static class CodingRoleRemovalReceiptKinds
{
    /// <summary>Written by the Task Server when it revokes the coding principal.</summary>
    public const string TaskServerRevocation = "task-server-revocation";
    public const string UpstreamCredential = "upstream-credential";
    public const string ProviderSignOut = "provider-sign-out";
    public const string HostFileDeletion = "host-file-deletion";

    /// <summary>Receipts an owner records from the existing host and issuer adapters.</summary>
    public static readonly IReadOnlyList<string> Cleanup = [UpstreamCredential, ProviderSignOut, HostFileDeletion];
}

public static class CodingRoleRemovalReceiptOutcomes
{
    public const string Pending = "pending";
    public const string Recorded = "recorded";
    public const string NotApplicable = "not-applicable";

    /// <summary>The host could not be reached; the receipt stays open.</summary>
    public const string Unreachable = "unreachable";

    public static bool IsTerminal(string? outcome) => outcome is Recorded or NotApplicable;
}

public sealed record StartCodingRoleDrainRequest(string Reason, int? DeadlineMinutes = null);

public sealed record RevokeCodingRoleRequest(string Mode, string Reason);

public sealed record RecordCodingRoleRemovalReceiptRequest(string Kind, string Outcome, string? Detail = null);

public sealed record CodingRoleRemovalReceiptDto(
    string Kind,
    string Outcome,
    string? Detail,
    string? RecordedBy,
    DateTime? RecordedAt);

public sealed record CodingRoleRemovalDto(
    string OperationId,
    string HostId,
    string RunnerId,
    string Mode,
    string State,
    string Reason,
    string DrainRequestedBy,
    DateTime DrainRequestedAt,
    DateTime DrainDeadlineAt,
    bool DrainDeadlinePassed,
    string? RevokedBy,
    DateTime? RevokedAt,
    DateTime? CompletedAt,
    int LiveAttempts,
    int ProcessUnknownAttempts,
    int UnsettledResults,
    int OutstandingAttemptCredentials,
    IReadOnlyList<string> FencedRuns,
    IReadOnlyList<CodingRoleRemovalReceiptDto> Receipts);
