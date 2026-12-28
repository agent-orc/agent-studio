using AgentStudio.Git;
using AgentStudio.Integration;
using AgentStudio.Registry;
using AgentStudio.Review;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TestRuns;

namespace AgentStudio.Deploy;

/// <summary>AGT-5567: reads what review, integration and tests recorded for the card of a quick change.</summary>
public sealed class QuickChangeEvidence(ProjectRegistry projects, PostMergeRunStore postMerge,
    TaskIntegrationStatusService integration, TimelineLog timeline, GitService git, IConfiguration configuration)
{
    private static readonly string[] LocalGates = ["build-test-gate", "pre-develop-build-gate"];

    /// <param name="card">The card, also from the archive; null when it was deleted.</param>
    internal QuickChangeFacts Read(QuickChangeRecord change, TaskInfo? card)
    {
        // A local delivery is recorded a little before Studio prepares the change.
        var since = change.States[0].AtUtc - QuickChangeService.RecordGrace;
        var project = projects.FindByIdOrDisplayName(change.Project);
        var tests = project is null ? null : postMerge.Read(project.Id);
        var blamed = tests?.Incidents?.Any(incident => Names(incident, change, card)
            && incident.FirstRedAtUtc.UtcDateTime >= since
            && !tests.StopLifts.Any(lift => lift.ResolvedIncidents.Contains(incident.Fingerprint, StringComparer.Ordinal))) == true;
        if (card is null) return new(false, null, blamed, false);

        var status = integration.ReadForAcceptance(card);
        var refused = QuickChangeWatchPolicy.FinalRefusal(status, card.State,
            status.Failure is { RebaseRecoveryAvailable: true } ? RebaseRounds(card) : 0,
            AcceptanceRailOptions.FromConfiguration(configuration).MaxRequeues);
        return new(GateRed(card, since), refused, blamed,
            status.Status == IntegrationStatuses.Integrated && tests is not null && FullRunContains(change, card, status, tests));
    }

    /// <summary>
    /// The newest result counts, of the gate on this server and of the remote
    /// review. A host fault, and a test that is red without the change as well,
    /// say nothing about the change.
    /// </summary>
    internal static bool GateRed(TaskInfo card, DateTime since)
    {
        var sources = TaskScopedTestEvidenceReader.Read(card).Sources;
        var local = LocalGates.Any(kind => sources.Where(source => source.Kind == kind && source.ObservedAt >= since)
                .MaxBy(source => source.ObservedAt) is { Commit: { } commit }
            && IntegrationGateReceipts.ReadExact(card.FolderPath, kind, commit) is
                { Verdict: BuildTestGateVerdict.Fail, FailureKind: BuildTestGateFailureKind.Code });
        return local || TaskScopedTestEvidenceReader.ReadRemoteReviewAttempts(card)
                .Where(attempt => attempt.ObservedAt >= since).MaxBy(attempt => attempt.ObservedAt) is
                { Outcome: ReviewOutcomeKinds.ProductFailure } review
            && review.VerdictRows.Any(row => row.Aspect.Equals("build-tests", StringComparison.OrdinalIgnoreCase)
                && TaskScopedTestEvidenceReader.IsBlocking(row.Status)
                && !IntegrationBranchRedFinding.IsIntegrationBranchDefect(row.Classification));
    }

    private int RebaseRounds(TaskInfo card)
    {
        var subject = ReviewSubjectStore.Read(card.FolderPath);
        return IntegrationRecoveryBudget.Count(timeline.ReadAll(card.FolderPath), subject,
            subject?.IntegrationBranch ?? card.IntegrationBranch).Used;
    }

    /// <summary>An incident keeps the ID from the commit message, which can be the older storage ID.</summary>
    private static bool Names(PostMergeIncident incident, QuickChangeRecord change, TaskInfo? card)
        => !string.IsNullOrWhiteSpace(incident.AttributedMerge) && incident.OriginalTaskId is { Length: > 0 } id
            && new[] { change.CardKey, card?.Id, card?.TaskKey }.Contains(id, StringComparer.OrdinalIgnoreCase);

    private bool FullRunContains(QuickChangeRecord change, TaskInfo card, TaskIntegrationStatus status, PostMergeProjectState tests)
    {
        var runs = PostMergeGreenRunPolicy.FullChecks(tests.Runs);
        if (runs.Count == 0 || git.ResolveRepoRootForProject(change.Project) is not { } repo) return false;
        var delivery = DeliveryContainmentPolicy.FullDeliverySha(status,
            ReviewSubjectStore.Read(card.FolderPath)?.ResultSha ?? status.Sha);
        return ReviewSubjectStore.IsValidResultSha(delivery) && runs.Any(run =>
            DeliveryContainmentPolicy.TreeContainsDelivery(status, delivery!,
                (ancestor, tip) => git.IsAncestor(repo, ancestor, tip), run.TipSha));
    }
}
