namespace AgentStudio.Git;

public partial class GitService
{
    internal ServerCheckoutWarning? FollowObservedServerCheckout(
        string project, string root, string branch, string? fetchError, bool mayMove, DateTimeOffset now)
    {
        var checkoutError = ReadCurrentBranchAt(root) == branch
            ? null : "The server checkout has a different branch checked out.";
        var local = GetRefShaFresh(root, $"refs/heads/{branch}");
        var published = GetRefShaFresh(root, $"refs/remotes/origin/{branch}");
        if (fetchError is null && checkoutError is null && local is not null && local == published)
            return null;

        var status = GetDeveloperCheckoutStatus(root, branch);
        local = status.LocalSha;
        published = status.PublishedSha;
        if (local is null || published is null)
            return Warning(checkoutError ?? fetchError ?? status.Reason ?? "The integration branch tip is unavailable.", null, null);

        var equivalent = status.Status == "diverged" && IsDeliveryInPublished(root, local, published);
        var mayFollow = status.Status == "behind" || equivalent;
        if (mayFollow && mayMove && fetchError is null && checkoutError is null)
        {
            // Keep the ref-lease/managed-write lock order nonblocking.
            var gate = ManagedRepositoryMutationService.RepositoryGate(root);
            if (Monitor.TryEnter(gate))
            {
                try
                {
                    if (ReadCurrentBranchAt(root) == branch && ReadHeadShaAt(root) == local
                        && GetRefShaFresh(root, $"refs/remotes/origin/{branch}") == published)
                    {
                        var current = GetDeveloperCheckoutStatus(root, branch);
                        if (current.LocalSha == local && current.PublishedSha == published && current.Status == status.Status)
                        {
                            status = AdvanceObservedCheckout(root, branch, current, equivalent, allowDirtyFastForward: true);
                            if (status.Synced) return null;
                        }
                    }
                }
                finally { Monitor.Exit(gate); }
            }
        }

        var (timestamps, _, code) = RunGitArgs(root, "log", "--format=%ct",
            "--right-only", "--cherry-pick", $"{published}...{local}");
        var dates = timestamps.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(value => long.TryParse(value, out var seconds) ? seconds : (long?)null).ToArray();
        if (code != 0 || dates.Any(date => date is null or < -62135596800L or > 253402300799L))
            return Warning(fetchError ?? "Local commits could not be compared with origin.", null, null);

        var oldest = dates.Length == 0 ? (DateTimeOffset?)null : DateTimeOffset.FromUnixTimeSeconds(dates.Min()!.Value);
        var failure = checkoutError ?? fetchError ?? status.Reason ?? $"Checkout status is {status.Status}.";
        var aheadOnly = !equivalent && status.Status == "diverged" && status.Behind == 0;
        return fetchError is null && checkoutError is null && aheadOnly
            && (oldest is null || now - oldest <= TimeSpan.FromHours(1))
            ? null
            : Warning(failure, dates.Length, oldest);

        ServerCheckoutWarning Warning(string reason, int? count, DateTimeOffset? oldestLocalCommit) =>
            new(project, root, branch, reason, count, oldestLocalCommit);
    }
}
