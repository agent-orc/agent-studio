namespace AgentStudio.Tasks;

/// <summary>Why a mechanical rebase attribution was not written (AGT-4802).</summary>
public static class MechanicalRebaseAttributionRefusals
{
    public const string TaskFolderMissing = "task-folder-missing";
    public const string NoReplacements = "no-replacements";
    public const string CommitChainUnreadable = "commit-chain-unreadable";
    public const string EmptyChainUnseeded = "empty-chain-without-reviewed-delivery";
    public const string NoChainCommitReplaced = "no-chain-commit-replaced";
    public const string CommitStateWriteFailed = "commit-state-write-failed";
}

/// <summary>The store or record that refused a mechanical rebase attribution.</summary>
public static class MechanicalRebaseAttributionStores
{
    public const string TaskFolder = "task folder";
    public const string TaskCommits = "task.json commits[]";
    public const string ReviewSubject = "review-subject.json";
    public const string Replacements = "rebase replacement map";
}

/// <summary>
/// Outcome of one mechanical rebase attribution write. A refused write names
/// the typed refusal, the store that refused it, and the exception the store
/// threw, so the merge runner can log the cause and retry only a store error.
/// </summary>
public sealed record MechanicalRebaseAttributionWrite(
    bool Persisted,
    string? Refusal = null,
    string? Store = null,
    Exception? Error = null)
{
    public static MechanicalRebaseAttributionWrite Written { get; } = new(true);

    public static MechanicalRebaseAttributionWrite Refused(string refusal, string store, Exception? error = null)
        => new(false, refusal, store, error);

    /// <summary>
    /// The store threw an I/O or access error. Another read and write may
    /// succeed. A refusal the chain itself decided (nothing to attribute) will
    /// not change on a retry.
    /// </summary>
    public bool Transient => Error is IOException or UnauthorizedAccessException;

    /// <summary>One line naming the refusal, the store and the exception.</summary>
    public string Describe()
    {
        if (Persisted) return "persisted";
        var cause = $"{Refusal ?? "unknown"} in {Store ?? "unknown store"}";
        if (Error is null) return cause;
        var message = string.Join(' ', Error.Message.Split(
            ['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        return $"{cause}: {Error.GetType().Name}: {message}";
    }
}
