using AgentStudio.Review;

namespace AgentStudio.Tasks;

/// <summary>
/// Whether a tested commit contains a card's delivery. The verification verdict
/// and the later full check (AGT-5490) share this rule. Pure: the caller reads
/// the commit graph and passes the ancestor question in.
/// </summary>
internal static class DeliveryContainmentPolicy
{
    /// <summary>The 40-character form of an abbreviated delivery SHA, when one attributed commit matches it.</summary>
    internal static string? FullDeliverySha(TaskIntegrationStatus classified, string? sha)
    {
        if (sha is not { Length: >= 7 and < 40 } abbreviated) return sha;
        var matches = classified.Repositories.SelectMany(repo => repo.Commits)
            .Select(commit => commit.Sha).Where(candidate => ReviewSubjectStore.IsValidResultSha(candidate)
                && candidate.StartsWith(abbreviated, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToArray();
        return matches is [var full] ? full : sha;
    }

    /// <param name="isAncestor">Whether the first commit is contained in the second.</param>
    internal static bool TreeContainsDelivery(TaskIntegrationStatus classified, string deliverySha,
        Func<string, string, bool> isAncestor, string tree)
    {
        if (isAncestor(deliverySha, tree)
            || classified.PublishedResultShas.Any(sha => isAncestor(sha, tree))) return true;
        // Use the commit memberships that produced the card's integrated
        // and superseded detail. The review result can be a later fence
        // snapshot while its effective delivery commits are in a merge.
        var current = classified.Repositories.SelectMany(repository => repository.Commits)
            .Where(commit => commit.IntegrationRule is not
                (CommitIntegrationRules.Superseded or CommitIntegrationRules.LifecycleMarker))
            .ToArray();
        return current.Length > 0 && current.All(commit =>
            ReviewSubjectStore.IsValidResultSha(commit.Sha)
            && (commit.OnIntegrationBranch && isAncestor(commit.Sha, tree)
                || ReviewSubjectStore.IsValidResultSha(commit.SupersededBySha)
                    && isAncestor(commit.SupersededBySha!, tree)));
    }
}
