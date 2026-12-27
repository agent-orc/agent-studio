using AgentStudio.Tasks;

namespace AgentStudio.Operator;

/// <summary>
/// AGT-5401: bounds the lists of one decision answer that grow with the
/// delivery. The bound belongs to the read; the shared delivery types and the
/// other pages that use them keep their full content.
/// </summary>
internal static class DecisionDeskLimits
{
    internal const int Entries = 50;

    /// <summary>The entry limit of a read. File names keep their limit in every read.</summary>
    internal static int For(bool allEntries) => allEntries ? int.MaxValue : Entries;

    internal static IReadOnlyList<T> First<T>(IReadOnlyList<T> rows, int limit)
        => rows.Count <= limit ? rows : rows.Take(limit).ToArray();

    /// <summary>The newest rows of a list in chronological order.</summary>
    internal static IReadOnlyList<T> Last<T>(IReadOnlyList<T> rows, int limit)
        => rows.Count <= limit ? rows : rows.Skip(rows.Count - limit).ToArray();

    internal static TaskIntegrationVerification? Limit(TaskIntegrationVerification? proof, int limit)
        => proof is null || proof.GateNeutralCommits.Count <= limit ? proof
            : proof with { GateNeutralCommits = First(proof.GateNeutralCommits, limit) };

    /// <summary>All repositories of the delivery share one limit for their commits.</summary>
    internal static TaskIntegrationStatus? Limit(TaskIntegrationStatus? status, int limit)
    {
        if (status is null) return null;
        var left = limit;
        var repositories = new List<TaskRepositoryIntegrationStatus>(status.Repositories.Count);
        foreach (var repository in status.Repositories)
        {
            repositories.Add(repository.Commits.Count <= left ? repository
                : repository with { Commits = repository.Commits.Take(left).ToList() });
            left -= Math.Min(left, repository.Commits.Count);
        }
        return status with { Repositories = repositories, Verification = Limit(status.Verification, limit) };
    }
}
