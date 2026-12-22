namespace AgentStudio.Tasks;

/// <summary>Kinds of work a lane move leaves for after its answer (AGT-5318).</summary>
public static class TaskMoveFollowUpKinds
{
    /// <summary>Write the provenance anchor the move request captured.</summary>
    public const string Provenance = "provenance";

    /// <summary>Reclaim the task's branches after an archive move.</summary>
    public const string BranchReclaim = "branch-reclaim";
}

/// <summary>
/// One piece of lane-move work that does not decide about the move. The move
/// request writes it durably before it answers; <see cref="Sequence"/> orders
/// the work, so the follow-ups of one card run in the order of its moves.
/// </summary>
public sealed record TaskMoveFollowUp(
    string Id,
    long Sequence,
    string Kind,
    string ProjectName,
    string WatchPath,
    string JobId,
    string TaskKey,
    string FolderPath,
    string Lane,
    DateTime AtUtc,
    TaskProvenanceAnchor? Anchor = null,
    string? RepositoryRoot = null);
