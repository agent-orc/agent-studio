namespace AgentStudio.Integration;

public sealed partial class WorkspaceArtifactPushWorker
{
    private async Task<bool> PublishDossierAsync(WorkspaceArtifactPushRequest request, CancellationToken ct)
    {
        if (_git is null || _integration is null || request.Project is not { Length: > 0 } project)
            return Deferred("The Dossier integration lane is unavailable.");

        var root = _git.RepositoryToplevel(request.RepositoryRoot);
        var branch = _git.ResolveDossierIntegrationBranch(root, _settings?.Get(project).IntegrationBranch);
        var original = request.Sha!;
        var delivery = _git.PrepareDossierDelivery(root, branch, original, ct);
        if (delivery.Error is not null) return Deferred(delivery.Error);

        var folder = _queue.IntegrationFolder(request);
        if (!delivery.Published)
        {
            Directory.CreateDirectory(folder);
            var source = new DeliveryRefResolution(GitService.DossierDeliveryBranch(original), delivery.Sha!,
                DeliveryRefSource.ManagedRepository, IsRemote: true);
            var result = await _integration.RunWithCandidateAsync(project, $"dossier-publication-{original}",
                folder, root, branch, ct, IntegrationStrategies.DirectMerge, PipelineTypes.Task,
                publicationFence: null, reviewedResultSha: null, candidate: null, managedDelivery: source)
                .ConfigureAwait(false);
            if (_git.CheckPublishedDelivery(root, branch, delivery.Sha!, ct) != PublishedDeliveryContainment.Contained)
                return Deferred(result.Error ?? "The integration result is not yet confirmed on origin.");
        }

        _logger.LogInformation("dossier-publication-confirmed project={Project} repo={Repo} branch={Branch} sha={Sha}",
            project, root, branch, original);
        if (_checkoutFollower is not null)
            await _checkoutFollower.FollowAsync(project, root, branch, ct).ConfigureAwait(false);

        return true;

        bool Deferred(string error)
        {
            _logger.LogWarning("dossier-publication-deferred repo={Repo} sha={Sha} reason={Reason}",
                request.RepositoryRoot, request.Sha, error);
            return false;
        }
    }

    private void CleanPublishedDossier(WorkspaceArtifactPushRequest request, CancellationToken ct)
    {
        // Keep the delivery pin until the receipt is durably retired. A replay
        // with a different SHA must still be identifiable after a lost ack.
        try
        {
            _git!.CleanPublishedDossierDelivery(request.RepositoryRoot, request.Sha!, ct);
            _queue.CleanIntegrationFolder(request);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "dossier-publication-cleanup-failed repo={Repo} sha={Sha}",
                request.RepositoryRoot, request.Sha);
        }
    }
}
