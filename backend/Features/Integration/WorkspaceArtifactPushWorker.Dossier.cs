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
        var folder = _queue.IntegrationFolder(request);
        // AGT-5338: a failed attempt is retried once the published tip moves,
        // never again on the tip it failed on, including after a restart.
        var failed = DossierPublicationAttemptStore.Read(folder);
        var delivery = _git.PrepareDossierDelivery(root, branch, original, ct, failed?.PublishedTip);
        if (delivery.AwaitingBranchChange)
        {
            _logger.LogDebug("dossier-publication-awaiting-branch-change repo={Repo} sha={Sha} tip={Tip}",
                request.RepositoryRoot, original, delivery.PublishedTip);
            return false;
        }
        if (delivery.Conflict)
            return await FailAttemptAsync(request, folder, failed, delivery.PublishedTip, delivery.Error!, ct)
                .ConfigureAwait(false);
        if (delivery.Error is not null) return Deferred(delivery.Error);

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
                return await FailAttemptAsync(request, folder, failed, delivery.PublishedTip,
                    result.Error ?? "The integration result is not yet confirmed on origin.", ct).ConfigureAwait(false);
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

    /// <summary>
    /// AGT-5338: records the failed attempt before anything else, so a restart
    /// waits for a new tip too. The last allowed failure parks the receipt
    /// and raises one advisory, as a conflicting platform commit does.
    /// </summary>
    private async Task<bool> FailAttemptAsync(WorkspaceArtifactPushRequest request, string folder,
        DossierPublicationAttempt? previous, string? publishedTip, string error, CancellationToken ct)
    {
        var (attempt, park) = DossierPublicationPolicy.AfterFailure(previous, publishedTip, error, _time.GetUtcNow());
        DossierPublicationAttemptStore.Write(folder, attempt);
        _logger.LogWarning(
            "dossier-publication-failed repo={Repo} sha={Sha} tip={Tip} failures={Failures} parked={Parked} reason={Reason}",
            request.RepositoryRoot, request.Sha, publishedTip, attempt.Failures, park, error);
        if (!park || !_queue.Park(request)) return false;
        await RaiseAdvisoryAsync(request, "dossier-publication-parked",
            $"Dossier commit {request.Sha} ({request.JobId}) could not be published to {request.TargetBranch} after "
            + $"{attempt.Failures} attempts, the last on origin at {publishedTip}: {error} Repository: {request.RepositoryRoot}. "
            + "Studio stopped retrying it; save the Dossier change again on the current branch.",
            "dossier-parked", error, attempt.Failures, ct).ConfigureAwait(false);
        return false;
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
