using AgentStudio.TaskServer.Contracts.GitHubApp;

namespace AgentStudio.Git;

public partial class GitService
{
    public sealed record GatedDeliveryRange(string Head, string TaskKey, string? WatchPath, string? RunAttempt);

    private GitHubRepositoryName? PlatformPublicationRepository(string repoRoot)
        => GitHubRepositoryName.TryParse(_config["RepositorySecurity:PlatformRepository"]) is { } repository
            && repository.Canonical == GitHubRepositoryName.TryParse(ReadOriginUrlAt(repoRoot))?.Canonical
            ? repository
            : null;

    private (string Out, string Err, int Code) PushGatedIntegration(
        string repoRoot, string branch, string? target, string candidate, CancellationToken ct,
        bool hasGateSubject, Func<IReadOnlyList<GatedDeliveryRange>> deliveries, Func<bool>? mutationFenceCurrent = null)
    {
        using var integrationCredential = GitHubAppGitRouting.ForIntegration();
        var refName = $"refs/heads/{branch}";
        var configuredRepository = PlatformPublicationRepository(repoRoot);
        if (configuredRepository is null || branch is not ("develop" or "main"))
        {
            return RunGitArgs(repoRoot, ct, "push", $"--force-with-lease={refName}:{target}", "origin",
                $"{candidate}:{refName}");
        }

        var command = _config["RepositorySecurity:PlatformGitCommand"];
        if (branch != "develop" || target is null || !hasGateSubject
            || command is null || !Path.IsPathFullyQualified(command))
            return ("", "Protected integration requires a gated candidate for develop and the central Git command. Main uses the promotion train.", 43);
        var start = CreateGitStartInfo(repoRoot, ["push-integration", repoRoot, configuredRepository.AppCloneUrl, target, candidate],
            stdin: null, environment: null);
        start.FileName = command;
        foreach (var delivery in deliveries())
        {
            var marked = _scanner.FindJobInPublication(delivery.TaskKey, delivery.WatchPath)
                ?.Tags.Contains("changing-ci", StringComparer.OrdinalIgnoreCase) == true;
            start.ArgumentList.Add(marked
                ? $"{delivery.Head}:{delivery.TaskKey}:{delivery.RunAttempt}"
                : $"{delivery.Head}::");
        }
        if (mutationFenceCurrent is not null && !mutationFenceCurrent())
            return ("", "Publication lease expired before the remote mutation.", 44);
        return RunGitProcess(start, stdin: null, ct);
    }

    private bool RecordPushedIntegrationTip(string repoRoot, string branch, string pushedSha)
    {
        var trackingRef = $"refs/remotes/origin/{branch}";
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var current = GetRefShaFresh(repoRoot, trackingRef);
            if (string.Equals(current, pushedSha, StringComparison.OrdinalIgnoreCase)
                || current is not null && IsAncestor(repoRoot, pushedSha, current))
                return true;
            var (_, _, code) = RunGitArgs(repoRoot, "update-ref", trackingRef, pushedSha, current ?? string.Empty);
            if (code == 0)
            {
                GetRefShaFresh(repoRoot, trackingRef);
                return true;
            }
        }
        return false;
    }
}
