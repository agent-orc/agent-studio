namespace AgentStudio.TaskServer.Contracts;

/// <summary>
/// AGT-5038: the shared execution contract around the existing Task Server
/// attempt, lease and result envelopes. Every executor backend (process,
/// container, Kubernetes Job) offers the same five
/// operations: submit, lookup, cancel, collect result and acknowledge.
/// Reference: <c>docs/areas/execution-and-runner/execution-contract.md</c>.
/// </summary>
public static class AttemptExecutionRoles
{
    public const string Coding = "coding";
    public const string Review = "review";
    public const string Verification = "verification";

    public static bool IsKnown(string? role) => role is Coding or Review or Verification;
}

/// <summary>The executor backends that implement the contract today.</summary>
public static class AttemptExecutorKinds
{
    public const string Process = "process";
    public const string Container = "container";
    public const string KubernetesJob = "kubernetes-job";

    public static bool IsKnown(string? executor) => executor is Process or Container or KubernetesJob;
}

/// <summary>
/// The executor and capability choice for one fenced attempt, persisted before
/// launch. <see cref="Capability"/> names the advertised capability that
/// admitted the choice (today <c>attempt-containment</c>),
/// <see cref="CapabilityIdentity"/> its advertised identity and
/// <see cref="Enforced"/> whether the capability was a claim requirement.
/// </summary>
public sealed record AttemptExecutionChoice(
    string Executor,
    string Capability,
    string CapabilityIdentity,
    bool Enforced,
    string Reason,
    DateTime ChosenAt,
    string? Image = null)
{
    /// <summary>The binding fields; the reason text and the time are evidence only.</summary>
    public bool SameBinding(AttemptExecutionChoice other)
        => Executor == other.Executor && Capability == other.Capability
           && CapabilityIdentity == other.CapabilityIdentity && Enforced == other.Enforced
           && Image == other.Image;
}

/// <summary>
/// The optional executor-and-capability field of a Task Server attempt record
/// (<see cref="RunDto"/>, <see cref="ReviewAttemptDto"/>, <see cref="GateAttempt"/>).
/// Records written before AGT-5038 carry no value.
/// </summary>
public sealed record AttemptExecutionRecord(
    string LeaseId,
    long Fence,
    AttemptExecutionChoice Choice,
    DateTime RecordedAt);

/// <summary>Fenced write of the choice by the executor that holds the attempt lease.</summary>
public sealed record AttemptExecutionChoiceRequest(
    string ExecutorId,
    string InstanceId,
    string LeaseId,
    long Fence,
    AttemptExecutionChoice Choice);

/// <summary><see cref="Replay"/> is true when the same choice was already recorded for this fence.</summary>
public sealed record AttemptExecutionChoiceReceipt(
    string AttemptId,
    string Role,
    AttemptExecutionRecord Execution,
    bool Replay);

/// <summary>States an executor reports for one attempt and fence.</summary>
public enum AttemptExecutionState
{
    Submitted,
    Running,
    Exited,
    Collected,
    Acknowledged,
    Cancelled,
    Lost,
}

/// <summary>Typed failures of a contract operation.</summary>
public enum AttemptExecutionErrorClass
{
    StaleFence,
    ChoiceConflict,
    UnknownAttempt,
    ResultMissing,
    ResultConflict,
    ExecutorUnavailable,
}

public enum AttemptExecutionChoiceVerdict
{
    Record,
    Replay,
    StaleFence,
    Conflict,
}

/// <summary>Pure rules shared by the Task Server record and the host executors.</summary>
public static class AttemptExecutionContract
{
    public const string ChoiceConflictCode = "execution-choice-conflict";

    public static bool IsTerminal(AttemptExecutionState state)
        => state is AttemptExecutionState.Acknowledged or AttemptExecutionState.Cancelled or AttemptExecutionState.Lost;

    public static bool IsActive(AttemptExecutionState state)
        => state is AttemptExecutionState.Submitted or AttemptExecutionState.Running;

    public static bool CanMove(AttemptExecutionState from, AttemptExecutionState to) => (from, to) switch
    {
        (AttemptExecutionState.Submitted, AttemptExecutionState.Running) => true,
        (AttemptExecutionState.Submitted or AttemptExecutionState.Running, AttemptExecutionState.Exited) => true,
        (AttemptExecutionState.Submitted or AttemptExecutionState.Running, AttemptExecutionState.Lost) => true,
        (AttemptExecutionState.Submitted or AttemptExecutionState.Running or AttemptExecutionState.Exited,
            AttemptExecutionState.Cancelled) => true,
        (AttemptExecutionState.Exited, AttemptExecutionState.Collected) => true,
        (AttemptExecutionState.Collected, AttemptExecutionState.Acknowledged) => true,
        _ => false,
    };

    /// <summary>
    /// A choice is written once per fence. The same binding again is a replay
    /// (a lost reply), another binding for the same fence is a conflict, a lower
    /// fence is stale and a higher fence (a takeover) records anew.
    /// </summary>
    public static AttemptExecutionChoiceVerdict Compare(
        AttemptExecutionRecord? existing, string leaseId, long fence, AttemptExecutionChoice incoming)
    {
        if (existing is null || fence > existing.Fence) return AttemptExecutionChoiceVerdict.Record;
        if (fence < existing.Fence || !string.Equals(leaseId, existing.LeaseId, StringComparison.Ordinal))
            return AttemptExecutionChoiceVerdict.StaleFence;
        return existing.Choice.SameBinding(incoming)
            ? AttemptExecutionChoiceVerdict.Replay
            : AttemptExecutionChoiceVerdict.Conflict;
    }

    public static string Code(AttemptExecutionErrorClass error) => error switch
    {
        AttemptExecutionErrorClass.StaleFence => "stale-fence",
        AttemptExecutionErrorClass.ChoiceConflict => ChoiceConflictCode,
        AttemptExecutionErrorClass.UnknownAttempt => "unknown-attempt",
        AttemptExecutionErrorClass.ResultMissing => "result-missing",
        AttemptExecutionErrorClass.ResultConflict => "result-conflict",
        AttemptExecutionErrorClass.ExecutorUnavailable => "executor-unavailable",
        _ => throw new ArgumentOutOfRangeException(nameof(error), error, null),
    };

    /// <summary>Validates a choice before it is persisted anywhere.</summary>
    public static void Validate(AttemptExecutionChoice choice)
    {
        if (!AttemptExecutorKinds.IsKnown(choice.Executor))
            throw new ArgumentException($"Unknown executor '{choice.Executor}'.");
        if (string.IsNullOrWhiteSpace(choice.Capability) || choice.Capability.Length > 80
            || string.IsNullOrWhiteSpace(choice.CapabilityIdentity) || choice.CapabilityIdentity.Length > 80)
            throw new ArgumentException("An executor choice names its capability and identity.");
        if (choice.Reason.Length > 400 || choice.Image is { Length: > 300 })
            throw new ArgumentException("Executor choice evidence is too long.");
    }
}
