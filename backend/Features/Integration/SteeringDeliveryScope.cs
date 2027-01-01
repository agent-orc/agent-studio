using AgentStudio.Git;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.TeamMembers;
using AgentStudio.Runner;
using AgentStudio.Security;
using AgentStudio.Tasks;

namespace AgentStudio.Integration;

/// <summary>The rename-aware changes of a delivery against its merge base with the integration line.</summary>
public interface ISteeringDeliveryDiff
{
    /// <param name="fetchRef">A remote delivery ref to fetch first, or null when the commit is already local.</param>
    /// <returns>The changes, or null when they cannot be read.</returns>
    IReadOnlyList<SteeringPathChange>? Read(string repositoryRoot, string baseRef, string resultSha, string? fetchRef);
}

internal sealed class GitSteeringDeliveryDiff(GitService git, ILogger<GitSteeringDeliveryDiff> logger) : ISteeringDeliveryDiff
{
    public IReadOnlyList<SteeringPathChange>? Read(string repositoryRoot, string baseRef, string resultSha, string? fetchRef)
    {
        if (fetchRef is not null && git.FetchFencedDeliveryForInspection(repositoryRoot, fetchRef, resultSha) is { } fetchError)
            logger.LogWarning("Steering: delivery {Sha} could not be fetched for inspection: {Error}", resultSha, fetchError);
        try { return ReadRange(repositoryRoot, baseRef, resultSha); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Steering: the delivery diff at {Sha} could not be read", resultSha);
            return null;
        }
    }

    /// <summary><c>git diff -M --raw --numstat</c> of the result against its merge base; renames keep their source path.</summary>
    internal static IReadOnlyList<SteeringPathChange>? ReadRange(string repositoryRoot, string baseRef, string resultSha)
        => GitFactCommands.MergeBase(repositoryRoot, baseRef, resultSha) is { } mergeBase
            ? GitFactCommands.RangeFiles(repositoryRoot, mergeBase, resultSha)
                .Select(file => new SteeringPathChange(file.Status, file.Path, file.OldPath, file.Removed, file.Binary))
                .ToArray()
            : null;
}

/// <summary>
/// GP-D8 B authorized-diff boundary of a Steering card. Remote run completion
/// calls it before a review subject is minted, and the merge runner calls it
/// before every task-branch merge. The diff is rename-aware, so both sides of
/// a rename and every deleted path are checked against the live grant.
/// </summary>
public sealed class SteeringDeliveryScope(SteeringCaseLedger ledger, TeamMemberActivationStore activations,
    AccessSecurityStore security, TaskScannerService scanner, ISteeringDeliveryDiff diff, PipelineExecutionLog pipelineLog,
    TimelineLog timeline, ILogger<SteeringDeliveryScope> logger)
{
    public const string RefusedTag = "steering:scope-refused";
    public const string ParkPrefix = "Steering scope refused: ";

    /// <summary>The verdict for a Steering card's delivery, or null for every other card.</summary>
    internal SteeringDiffVerdict? Check(TaskInfo card, string repositoryRoot, string baseRef, string resultSha,
        string? fetchRef = null)
    {
        if (!MonolithTransitionAdapter.IsSteeringCard(card.CreationSource)) return null;
        var (allowed, current) = Authority(card);
        return MonolithTransitionAdapter.SteeringDiff(new SteeringDiffFacts(current, allowed,
            diff.Read(repositoryRoot, baseRef, resultSha, fetchRef)));
    }

    /// <summary>Remote completion: the refusal text that keeps the delivery out of review, or null.</summary>
    internal string? RefuseBeforeReview(TaskInfo card, string repositoryRoot, string baseRef, string resultSha)
    {
        if (Check(card, repositoryRoot, baseRef, resultSha) is not { } verdict) return null;
        RecordIndirectEffects(card, verdict, resultSha, "before review");
        return verdict.Outcome == SteeringDiffOutcome.Refuse ? Describe(verdict) : null;
    }

    /// <summary>Merge runner: a refused integration result, or null when the merge may proceed.</summary>
    internal MergeIntoIntegrationResult? RefuseIntegration(string jobId, string jobFolderPath, string? watchPath,
        string repositoryRoot, string integrationBranch, string? resultSha)
    {
        if (scanner.FindJob(jobId, watchPath) is not { } card || !MonolithTransitionAdapter.IsSteeringCard(card.CreationSource))
            return null;
        var delivery = DeliveryRefResolver.Resolve(card.Id, card.FolderPath);
        var verdict = ReviewSubjectStore.IsValidResultSha(resultSha)
            ? Check(card, repositoryRoot, "refs/remotes/origin/" + TaskIntegrationBranch.Name(integrationBranch), resultSha!,
                delivery.IsRemote ? delivery.Ref : null)!
            : MonolithTransitionAdapter.SteeringDiff(new SteeringDiffFacts(Authority(card).Current, [], null));
        RecordIndirectEffects(card, verdict, resultSha, "before integration");
        if (verdict.Outcome != SteeringDiffOutcome.Refuse) return null;

        var failure = Describe(verdict);
        var now = DateTime.UtcNow;
        pipelineLog.RecordStep(jobFolderPath, new PipelineStepExecution
        {
            StepId = PipelineCatalogue.MergeIntoDevelopStepId,
            Kind = StepKind.Tool,
            Status = PipelineStepStatus.Failed,
            StartedAt = now,
            CompletedAt = now,
            Verdict = AcceptedIntegrationFailureCodes.SteeringScopeRefused,
            VerdictSummary = "The Steering scope check refused the delivery; nothing was merged.",
            Reason = ParkPrefix + failure,
            FailureCode = AcceptedIntegrationFailureCodes.SteeringScopeRefused,
        });
        timeline.Append(jobFolderPath, TimelineEventKinds.IntegrationFailed, TimelineActors.System,
            $"The Steering scope check refused the delivery before the task-branch merge; nothing was merged. {failure}",
            details: new Dictionary<string, string>
            {
                ["outcome"] = AcceptedIntegrationFailureCodes.SteeringScopeRefused,
                ["integrationBranch"] = integrationBranch,
                ["detail"] = failure,
                ["stage"] = RemoteDeliveryIntegrationCoordinator.PreHumanReviewStage,
            });
        logger.LogWarning("steering_delivery_refused job={JobId} reason={Reason}", jobId, verdict.Reason);
        return MergeIntoIntegrationResult.Failed(AcceptedIntegrationFailureCodes.SteeringScopeRefused, failure)
            with { PostStepParkReason = ParkPrefix + failure };
    }

    /// <summary>
    /// The paths the card's record and the live grant both authorize. The
    /// authority is current only while the activation that created the card
    /// is live, its scope is unchanged and the standing grant still admits it.
    /// </summary>
    private (IReadOnlyList<string> Allowed, bool Current) Authority(TaskInfo card)
    {
        var source = card.CreationSource![SteeringCardPolicy.SourcePrefix.Length..];
        var slash = source.IndexOf('/');
        if (slash <= 0) return ([], false);
        var workspace = source[..slash];
        SteeringCaseRecord? record;
        try { record = ledger.Find(workspace, source[(slash + 1)..]); }
        catch (Exception ex) when (ex is ArgumentException or IOException or System.Text.Json.JsonException)
        {
            // An unreadable ledger cannot prove the card's grant, so the scope check fails closed.
            logger.LogWarning(ex, "Steering: the case ledger of workspace {Workspace} is unreadable", workspace);
            return ([], false);
        }
        var activation = activations.List(workspace).TeamMembers.FirstOrDefault(row => row.Id == SteeringPolicy.Id)?.Activation;
        if (record is not { State: SteeringCaseStates.Created } || record.CardId != card.Id
            || activation is not { Steering: { } scope } || activation.ActivationRevision != record.ActivationRevision
            || scope.ProjectId != record.ProjectId
            || security.FindTeamMemberPrincipal(workspace, activation.InstanceId ?? activation.TeamMemberId) is not { } principal)
            return ([], false);

        var allowed = record.AllowedPaths.Where(scope.AllowedPaths.Contains).ToArray();
        var current = activations.AdmitSteering(new SteeringRequest(principal.Id, workspace, scope.ProjectId, scope.Area,
            SteeringPolicy.Read, activation.ActivationRevision, SteeringPolicy.Confirmation(scope), [],
            SteeringEvidence.VerificationSource));
        return (allowed, current);
    }

    private void RecordIndirectEffects(TaskInfo card, SteeringDiffVerdict verdict, string? resultSha, string stage)
    {
        if (verdict.Outcome != SteeringDiffOutcome.AdmitWithHumanReview) return;
        timeline.Append(card.FolderPath, TimelineEventKinds.DeliveryReviewRequested, TimelineActors.System,
            $"Steering delivery {resultSha} has indirect effects that a person must review {stage}: "
            + string.Join("; ", verdict.IndirectEffects) + ".",
            details: new Dictionary<string, string>
            {
                ["steeringScope"] = verdict.Reason,
                ["indirectEffects"] = string.Join("\n", verdict.IndirectEffects),
            });
    }

    private static string Describe(SteeringDiffVerdict verdict) => verdict.Reason switch
    {
        SteeringDiffReasons.PathsOutsideScope =>
            "The delivery changes, deletes or renames paths outside the Steering grant: " + string.Join(", ", verdict.OutOfScope) + ".",
        SteeringDiffReasons.DiffUnavailable => "The delivery's rename-aware diff could not be read, so its scope is unproven.",
        _ => "The Steering activation, grant or scope that created this card is no longer current.",
    };
}
