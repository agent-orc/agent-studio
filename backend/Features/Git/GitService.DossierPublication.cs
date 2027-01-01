namespace AgentStudio.Git;

public partial class GitService
{
    private const string DossierDeliveryBranchPrefix = "agent-studio/dossier/";

    internal string ResolveDossierIntegrationBranch(string root, string? configuredBranch) =>
        string.IsNullOrWhiteSpace(configuredBranch) || configuredBranch is "main" or "master"
            ? ResolveIntegrationBranch(root, "develop")
            : ResolveIntegrationBranch(root, configuredBranch);

    /// <summary>
    /// Pins and pushes the single Dossier commit as a delivery branch based on
    /// the published integration tip.
    /// </summary>
    /// <param name="failedOnTip">
    /// AGT-5338: the published tip of the last failed lane attempt. While
    /// origin still points there nothing is prepared. Once it moves, the
    /// stale pin is dropped and the commit is delivered on the new tip.
    /// </param>
    internal DossierDelivery PrepareDossierDelivery(
        string root, string branch, string original, CancellationToken ct, string? failedOnTip = null)
    {
        if (!ReviewSubjectStore.IsValidResultSha(original))
            return new(null, false, "The Dossier outbox has no valid commit SHA.");
        var publishedTip = FetchPublishedIntegrationTip(root, branch, ct);
        if (publishedTip is null)
            return new(null, false, $"Origin/{branch} could not be read.");

        var pin = DossierDeliveryPin(original);
        var delivery = GetRefShaFresh(root, pin);
        if (IsDeliveryPublished(root, original, publishedTip)
            || delivery is not null && IsDeliveryPublished(root, delivery, publishedTip))
            return new(delivery, true, null, publishedTip);

        if (failedOnTip is not null)
        {
            if (string.Equals(failedOnTip, publishedTip, StringComparison.OrdinalIgnoreCase))
                return new(null, false, $"The last attempt failed on origin/{branch} at {publishedTip}; "
                    + "the Dossier waits for the branch to advance.", publishedTip, AwaitingBranchChange: true);
            if (delivery is not null)
            {
                if (!DropDossierDeliveryPin(root, original, delivery, ct))
                    return new(null, false, "The stale Dossier delivery pin could not be dropped.", publishedTip);
                delivery = null;
            }
        }

        if (delivery is null)
        {
            var parent = GetFirstParent(root, original);
            if (parent is null)
                return new(null, false, "The Dossier commit parent could not be read.", publishedTip);
            // Only the Dossier commit may be delivered. When its parent has
            // unpublished work, replay its single patch on the published tip.
            if (IsAncestor(root, parent, publishedTip))
                delivery = original;
            else
            {
                var replay = ReplayPlatformCommit(root, original, publishedTip);
                if (replay.Outcome == PlatformCommitReplayOutcome.AlreadyApplied)
                    return new(null, true, null, publishedTip);
                if (replay.Outcome != PlatformCommitReplayOutcome.Replayed || replay.ReplayedSha is null)
                    return new(null, false, replay.Error ?? "The Dossier commit could not be replayed.", publishedTip,
                        Conflict: replay.Outcome == PlatformCommitReplayOutcome.Conflict);
                delivery = replay.ReplayedSha;
            }

            var (_, error, code) = RunGitArgs(root, ct, "update-ref", pin, delivery, "");
            if (code != 0)
                return new(null, false, $"The Dossier delivery could not be pinned: {error.Trim()}", publishedTip);
        }
        else if (GetFirstParent(root, delivery) is not { } baseSha || !IsAncestor(root, baseSha, publishedTip))
            return new(null, false, "The pinned Dossier delivery's base is no longer on the published branch.", publishedTip);

        // The same Git command boundary injects the GitHub App configuration
        // for this push, normal lane fetches and git-batch-remote-delete.
        var sourceRef = $"refs/heads/{DossierDeliveryBranch(original)}";
        var (_, pushError, pushCode) = RunGitArgs(root, ct, "push", $"--force-with-lease={sourceRef}:", "origin",
            $"{delivery}:{sourceRef}");
        return pushCode == 0
            ? new(delivery, false, null, publishedTip)
            : new(null, false, pushError.Trim(), publishedTip);
    }

    internal static string DossierDeliveryBranch(string original) => DossierDeliveryBranchPrefix + original;

    internal void CleanPublishedDossierDelivery(string root, string original, CancellationToken ct)
    {
        var pin = DossierDeliveryPin(original);
        if (GetRefShaFresh(root, pin) is not { } delivery) return;
        var deleted = DeleteRemoteBranchesAtTip(root, [(DossierDeliveryBranch(original), delivery)], cancellationToken: ct);
        if (deleted.All(result => result.Deleted))
            RunGitArgs(root, ct, "update-ref", "-d", pin, delivery);
    }

    /// <summary>
    /// Drops a stale pin and its remote delivery branch so the next delivery
    /// is rebuilt on the current tip. A branch already gone from origin
    /// counts as dropped; the push lease of a new delivery expects it absent.
    /// </summary>
    internal bool DropDossierDeliveryPin(string root, string original, string delivery, CancellationToken ct)
    {
        var branch = DossierDeliveryBranch(original);
        var deleted = DeleteRemoteBranchesAtTip(root, [(branch, delivery)], cancellationToken: ct).All(result => result.Deleted);
        if (!deleted)
        {
            var (remote, _, code) = RunGitArgs(root, ct, "ls-remote", "--heads", "origin", $"refs/heads/{branch}");
            if (code != 0 || !string.IsNullOrWhiteSpace(remote)) return false;
        }
        var (_, _, pinCode) = RunGitArgs(root, ct, "update-ref", "-d", DossierDeliveryPin(original), delivery);
        return pinCode == 0;
    }

    private static string DossierDeliveryPin(string original) => $"refs/agent-studio/dossier-publication/{original}";
}

/// <param name="PublishedTip">The origin tip this preparation observed.</param>
/// <param name="Conflict">The commit conflicts with <paramref name="PublishedTip"/>.</param>
/// <param name="AwaitingBranchChange">AGT-5338: the last lane attempt failed on this same tip.</param>
internal sealed record DossierDelivery(
    string? Sha,
    bool Published,
    string? Error,
    string? PublishedTip = null,
    bool Conflict = false,
    bool AwaitingBranchChange = false);
