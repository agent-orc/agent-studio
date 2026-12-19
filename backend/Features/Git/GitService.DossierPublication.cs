namespace AgentStudio.Git;

public partial class GitService
{
    private const string DossierDeliveryBranchPrefix = "agent-studio/dossier/";

    internal string ResolveDossierIntegrationBranch(string root, string? configuredBranch) =>
        string.IsNullOrWhiteSpace(configuredBranch) || configuredBranch is "main" or "master"
            ? ResolveIntegrationBranch(root, "develop")
            : ResolveIntegrationBranch(root, configuredBranch);

    internal (string? Sha, bool Published, string? Error) PrepareDossierDelivery(
        string root, string branch, string original, CancellationToken ct)
    {
        if (!ReviewSubjectStore.IsValidResultSha(original))
            return (null, false, "The Dossier outbox has no valid commit SHA.");
        var publishedTip = FetchPublishedIntegrationTip(root, branch, ct);
        if (publishedTip is null)
            return (null, false, $"Origin/{branch} could not be read.");

        var pin = DossierDeliveryPin(original);
        var delivery = GetRefShaFresh(root, pin);
        if (IsDeliveryPublished(root, original, publishedTip)
            || delivery is not null && IsDeliveryPublished(root, delivery, publishedTip))
            return (delivery, true, null);

        if (delivery is null)
        {
            var parent = GetFirstParent(root, original);
            if (parent is null)
                return (null, false, "The Dossier commit parent could not be read.");
            // Only the Dossier commit may be delivered. When its parent has
            // unpublished work, replay its single patch on the published tip.
            if (IsAncestor(root, parent, publishedTip))
                delivery = original;
            else
            {
                var replay = ReplayPlatformCommit(root, original, publishedTip);
                if (replay.Outcome == PlatformCommitReplayOutcome.AlreadyApplied)
                    return (null, true, null);
                if (replay.Outcome != PlatformCommitReplayOutcome.Replayed || replay.ReplayedSha is null)
                    return (null, false, replay.Error ?? "The Dossier commit could not be replayed.");
                delivery = replay.ReplayedSha;
            }

            var (_, error, code) = RunGitArgs(root, ct, "update-ref", pin, delivery, "");
            if (code != 0)
                return (null, false, $"The Dossier delivery could not be pinned: {error.Trim()}");
        }
        else if (GetFirstParent(root, delivery) is not { } baseSha || !IsAncestor(root, baseSha, publishedTip))
            return (null, false, "The pinned Dossier delivery's base is no longer on the published branch.");

        // The same Git command boundary injects the GitHub App configuration
        // for this push, normal lane fetches and git-batch-remote-delete.
        var sourceRef = $"refs/heads/{DossierDeliveryBranch(original)}";
        var (_, pushError, pushCode) = RunGitArgs(root, ct, "push", $"--force-with-lease={sourceRef}:", "origin",
            $"{delivery}:{sourceRef}");
        return pushCode == 0 ? (delivery, false, null) : (null, false, pushError.Trim());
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

    private static string DossierDeliveryPin(string original) => $"refs/agent-studio/dossier-publication/{original}";
}
