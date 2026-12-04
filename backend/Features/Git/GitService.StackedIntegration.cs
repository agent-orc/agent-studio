using AgentStudio.Pipeline;
using AgentStudio.Registry;
using AgentStudio.Shared;

namespace AgentStudio.Git;

public sealed partial class GitService
{
    internal MergeIntoIntegrationResult BuildStackedIntegrationCandidate(string repoRoot, string branch,
        string parent, string delivery, string message, ProjectRecord? project, ProjectRegistry? registry)
    {
        var container = Path.Combine(Path.GetTempPath(), "agent-studio-stacked-merge-" + Guid.NewGuid().ToString("N"));
        var worktree = Path.Combine(container, "worktree");
        Directory.CreateDirectory(container);
        var added = false;
        try
        {
            var add = AddMechanicalWorktree(repoRoot, worktree, parent);
            if (!add.Success) return MergeIntoIntegrationResult.Of(MergeIntoIntegrationOutcome.Error, error: add.Error);
            added = true;
            var merge = MergeRefIntoIntegrationCore(worktree, delivery, branch, message, CancellationToken.None, detachedBase: parent);
            if (!merge.Outcome.IsFreshMerge() || merge.MergedSha is not { } sha) return merge;

            if (project is not null && registry is not null)
            {
                var keyed = IncludeDocumentKeys(worktree, parent, sha, project, registry, amend: true);
                if (!keyed.Success || keyed.Sha is not { } keyedSha)
                    return MergeIntoIntegrationResult.Of(MergeIntoIntegrationOutcome.Error, error: keyed.Error);
                merge = merge with
                {
                    MergedSha = keyedSha,
                    RebasedCommits = merge.RebasedCommits.Select(item => item.RebasedSha == sha
                        ? item with { RebasedSha = keyedSha } : item).ToArray(),
                    EvidenceShas = merge.EvidenceShas.Select(item => item == sha ? keyedSha : item).ToArray(),
                };
            }

            // One ref per target retains the whole stack while isolated gate workers read it.
            var (_, error, code) = RunGitArgs(repoRoot, "update-ref",
                $"refs/agent-studio/stacked-integration/{branch}", merge.MergedSha!);
            return code == 0 ? merge : MergeIntoIntegrationResult.Of(MergeIntoIntegrationOutcome.Error, error: error.Trim());
        }
        catch (IntegrationGitTimeoutException ex)
        {
            return MergeIntoIntegrationResult.Failed(AcceptedIntegrationFailureCodes.GitCommandTimeout, ex.Message);
        }
        finally
        {
            var cleanup = CleanupMechanicalRebaseWorktree(repoRoot, container, worktree, added);
            if (cleanup is not null)
                _logger.LogWarning("Stacked integration worktree cleanup deferred at {Path}: {Error}", worktree, cleanup);
        }
    }
}
