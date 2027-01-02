using System.Text.RegularExpressions;
using AgentStudio.DecisionRecords;
using AgentStudio.Security;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Review;

public sealed partial class AspectRunnerService
{
    internal DesignReviewDecisions? DesignDecisions { get; }

    internal void CaptureVisualReviewVersions(string project, string job, string attempt, string? repository,
        string revision, string? cli, string? model, string? thinking)
    {
        if (_versions?.Capture is not { } capture) return;
        try
        {
            var at = DateTime.UtcNow;
            var rule = capture.VisualReviewRule(repository, revision);
            if (rule is null) return;
            _versions.StartRun(StudioRunIds.Review(project, job, attempt + ":visual-review"),
                StudioVersionIdentity.Union(capture.Run(project, "review-aspect-visual-review.md", cli, model, thinking, at), [rule.Entry]), at, [rule]);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
        {
            _logger.LogWarning(ex, "Visual review versions could not be stored for {Project}/{JobId}", project, job);
        }
    }

    internal static bool CitesDesignConcern(string aspect, string status, string summary) =>
        string.Equals(aspect, "visual-review", StringComparison.OrdinalIgnoreCase)
        && ReviewGradingPolicy.IsConcernToken(status) && RuleIdPattern().IsMatch(summary);

    [GeneratedRegex(@"\bDR-[0-9]+\b")]
    private static partial Regex RuleIdPattern();

    internal async Task<AspectVerdict> DecideVisualConcernsAsync(TaskInfo card, string resultSha, string? repository,
        AspectVerdict verdict, Func<string?> currentRevision, CancellationToken ct)
    {
        if (DesignDecisions is not { } decisions || !CitesDesignConcern(verdict.Aspect,
                AspectVerdictParsing.StatusToken(verdict.Status), verdict.Summary) || verdict.IsInfraFailure)
            return verdict;

        var ids = RuleIdPattern().Matches(verdict.Summary).Select(match => match.Value)
            .ToHashSet(StringComparer.Ordinal);
        var rules = DesignReviewReferences.LoadSoftRules(repository).Rules.Where(rule => ids.Contains(rule.Id)).ToArray();
        if (rules.Length == 0) return verdict;

        // A soft-rule waiver cannot resolve independent card-design findings.
        if (LocalVisualScreenshotEvidence.ReadDesign(card.FolderPath) is not null) return verdict;
        var selected = LocalVisualScreenshotEvidence.Select(card.FolderPath, repository,
            _pipelineLog?.Read(card.FolderPath)?.StartedAt);
        var results = Path.Combine(card.FolderPath, "results");
        var grounds = new DesignDecisionGrounds(DesignReviewDecisions.ReviewUi, resultSha, decisions.IsShadow(),
            CredentialRedactor.Redact(string.Join("\n", verdict.Summary, verdict.Body, verdict.EvidenceChecked)),
            rules, selected.Delivered.Select(path => Path.GetRelativePath(results, path).Replace('\\', '/')).ToArray(),
            selected.References, Diff: null);
        var record = await decisions.DecideAsync(card, grounds, currentRevision,
            saved => LocalVisualScreenshotEvidence.Images(new LocalVisualScreenshotEvidence.Selection(
                saved.Screenshots.Select(name => Path.Combine(results, name)).ToArray(), saved.References), repository),
            ct).ConfigureAwait(false);
        if (record.Timeline[0].DesignGrounds!.Shadow) return verdict;

        return record.Choice switch
        {
            DesignReviewDecisions.Accept or DesignReviewDecisions.Waive => verdict with
            {
                Status = AspectStatus.Pass,
                ConcernTagId = null,
                Missing = null,
            },
            DesignReviewDecisions.ChangesRequired => verdict with { Status = AspectStatus.Block },
            _ => verdict,
        };
    }

    internal async Task<StudioDecisionRecord?> DecideRuleChangesAsync(TaskInfo card, string resultSha,
        string? repository, string? baseRef, IReadOnlyList<string>? changedPaths, GitService git,
        Func<string?> currentRevision, CancellationToken ct)
    {
        if (DesignDecisions is not { } decisions) return null;
        if (changedPaths is not null && !changedPaths.Any(DesignReviewDecisions.IsRulePath))
            return null;

        var existing = decisions.Read(card, DesignReviewDecisions.RuleChange, resultSha);
        if (existing?.Timeline.Any(step => step.TeamDecision?.Role == TeamMembers.TeamDecisionCoordinator.Outcome) == true)
            return existing;

        var diff = existing?.Timeline[0].DesignGrounds?.Diff;
        if (diff is null && repository is not null && baseRef is not null)
            diff = git.DiffDirectoryAgainstMergeBase(repository, baseRef, resultSha, DesignReviewDecisions.DirectoryPath);
        var shadow = decisions.IsShadow();
        if (diff is { Length: 0 })
        {
            // Git answered: the delivery holds no net design rule change.
            if (changedPaths is not null)
                _logger.LogWarning("No net design rule change for {JobId} at {ResultSha} since {BaseSha}; no decision is created",
                    card.Id, resultSha, baseRef);
            return null;
        }
        if (diff is null)
        {
            // Git could not answer, so a rule change may exist that nobody has seen.
            if (changedPaths is null) return null;
            if (!shadow) throw new InvalidOperationException("The delivered design rule diff is unavailable.");
            _logger.LogWarning("Design rule change decision grounds unavailable for {JobId} at {ResultSha}", card.Id, resultSha);
            return null;
        }

        var grounds = new DesignDecisionGrounds(DesignReviewDecisions.RuleChange, resultSha, shadow,
            Verdict: null, [], [], [], CredentialRedactor.Redact(diff));
        return await decisions.DecideAsync(card, grounds, currentRevision, _ => [], ct).ConfigureAwait(false);
    }
}
