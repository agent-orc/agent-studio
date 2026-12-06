using AgentStudio.Runner;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Tasks;

public sealed record TaskIntegrationRecoveryResult(
    bool Queued,
    string? Error = null,
    bool InternalError = false,
    int Position = 0,
    string? DeliveryRef = null,
    string? ResultSha = null,
    string? IntegrationBranch = null,
    int? RetryNumber = null);

internal sealed record RecoveryRouteSelection(
    string Previous,
    string Selected,
    string Reason,
    string PolicyVersion,
    bool Pinned);

/// <summary>
/// Shared application boundary for operator-triggered and acceptance-rail
/// rebase recovery. The service persists the steer, supersedes the failed
/// delivery generation, and promotes the card through the existing state
/// machine. It never edits Git history.
/// </summary>
public sealed class TaskIntegrationRecoveryService
{
    public const string AcceptanceRailSource = "acceptance-rail";
    public const string OperatorSource = "operator";

    private readonly GitService? _git;
    private readonly TaskScannerService _scanner;
    private readonly TaskMutationService _mutations;
    private readonly TaskStateMachine _states;
    private readonly TimelineLog _timeline;
    private readonly ModelRoutingPolicyRegistry _routing = new();
    private readonly ILogger<TaskIntegrationRecoveryService> _logger;

    public TaskIntegrationRecoveryService(
        TaskScannerService scanner,
        TaskMutationService mutations,
        TaskStateMachine states,
        TimelineLog timeline,
        ILogger<TaskIntegrationRecoveryService> logger,
        GitService? git = null)
    {
        _git = git;
        _scanner = scanner;
        _mutations = mutations;
        _states = states;
        _timeline = timeline;
        _logger = logger;
    }

    public TaskIntegrationRecoveryResult Queue(
        TaskInfo job,
        TaskIntegrationStatus status,
        string failureCode,
        string source,
        int? retryNumber = null,
        IntegrationBounceObligation? automaticObligation = null)
    {
        var subject = ReviewSubjectStore.Read(job.FolderPath);
        if (subject is null || string.IsNullOrWhiteSpace(subject.ImmutableResultRef ?? subject.ResultRef))
        {
            return Failed("The accepted task has no fenced remote delivery ref to recover.");
        }

        var integrationBranch = status.IntegrationBranch;
        // Manual recovery may project a generic failure after the original
        // conflict. Retain the durable receipt instead of silently losing files.
        var conflict = status.Failure?.ConflictReport;
        var receiptPath = Path.Combine(job.FolderPath, "integration-conflict-recovery.json");
        if (conflict is null && File.Exists(receiptPath))
        {
            try
            {
                var receipt = System.Text.Json.JsonSerializer.Deserialize<IntegrationConflictReceipt>(
                    File.ReadAllText(receiptPath), new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
                if (receipt?.Result?.ConflictedFiles is null
                    || receipt.DeliverySha != subject.ResultSha || receipt.Target != integrationBranch)
                    return Failed("The recorded conflict does not match this delivery and target; recovery retained its facts.");
                conflict = receipt.Result.ConflictReport ?? new IntegrationConflictReport
                {
                    IntegrationBranch = integrationBranch,
                    DeliverySha = receipt.DeliverySha,
                    IntegrationTipSha = receipt.Result.PreviousIntegrationSha ?? "",
                    ConflictedFiles = receipt.Result.ConflictedFiles.ToList(),
                };
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
            {
                _logger.LogWarning(ex, "Integration conflict receipt could not be read for {JobId}", job.Id);
                return Failed("The recorded integration conflict is unreadable; recovery retained its facts.");
            }
        }
        if (new IntegrationConflictOwnership(_scanner).QueueHold(job, subject, integrationBranch, conflict, _git)
            is { } ownershipHold)
            return Failed(ownershipHold);

        IntegrationBounceObligation? operatorObligation = null;
        if (source == OperatorSource)
        {
            var rounds = IntegrationRecoveryBudget.Count(_timeline.ReadAll(job.FolderPath), subject).Used;
            operatorObligation = IntegrationBounceObligationStore.Ensure(job.FolderPath,
                IntegrationBounceObligationStore.Project(job, subject, status,
                    OperatorReviewRequeueService.ReadEpoch(job.FolderPath), rounds,
                    "none", "operator", status.Failure?.Reason));
        }

        var prompt = BuildPrompt(job, subject, integrationBranch, conflict);
        var savedReason = source == AcceptanceRailSource && retryNumber is not null
            ? $"{AcceptanceRailSource}:{failureCode}:retry-{retryNumber.Value}"
            : failureCode;
        var alreadyPrepared = string.Equals(
                job.PendingIntent?.SavedReason,
                savedReason,
                StringComparison.Ordinal)
            && string.Equals(job.PendingIntent?.Prompt, prompt, StringComparison.Ordinal);

        if (!alreadyPrepared)
        {
            var intent = _mutations.SavePendingIntent(
                job.Id,
                ContinueModes.Steer,
                prompt,
                reason: savedReason,
                activeJobId: null,
                watchPath: job.WatchPath);
            if (intent is null)
                return Failed("The integration recovery steer intent could not be persisted.");
        }

        var promptPath = Path.Combine(job.FolderPath, "prompt.md");
        if ((!File.Exists(promptPath)
             || !File.ReadAllText(promptPath).Contains(prompt, StringComparison.Ordinal))
            && !_mutations.AppendContinuationNote(job.Id, prompt, job.WatchPath))
            return Failed("The integration recovery steer could not be appended to the task prompt.");

        var current = _scanner.FindJob(job.Id, job.WatchPath);
        if (current is null)
            return Failed("The task disappeared before integration recovery could be queued.");

        if (!ContinuationBaseStore.Save(current.FolderPath, new ContinuationBaseRecord(
                subject.ImmutableResultRef ?? subject.ResultRef!, subject.ResultSha,
                ContinuationBaseReasons.ContinueRoundResult, subject.RunAttemptId, DateTime.UtcNow, RetainUntilIntegrated: true)))
            return Failed("The integration recovery delivery base could not be persisted.");

        var supersession = _mutations.SupersedeCurrentDeliveryOnFolder(
            current.FolderPath,
            TaskCommitSupersession.PendingAttempt);
        if (!supersession.Succeeded)
        {
            return Failed(
                "The recovery intent was persisted, but the superseded delivery history could not be marked.",
                internalError: true);
        }

        // The runner can claim a card as soon as it enters Ready. Persist the
        // selected route and its receipt while this card is still in review.
        RecoveryRouteSelection? route = null;
        if (source == AcceptanceRailSource)
        {
            route = SelectRecoveryRoute(current, _routing);
            // The obligation is the write-ahead receipt for the task route.
            // Replay can encounter either the old route or the selected route.
            if (automaticObligation is { PreviousRoute: not null, SelectedRoute: not null,
                    RouteReason: not null, PolicyVersion: not null }
                && (route.Previous == automaticObligation.PreviousRoute
                    || route.Previous == automaticObligation.SelectedRoute)
                && route.PolicyVersion == automaticObligation.PolicyVersion
                && !route.Pinned
                && RouteStillMeetsFloor(current, automaticObligation.SelectedRoute))
                route = new RecoveryRouteSelection(
                    automaticObligation.PreviousRoute,
                    automaticObligation.SelectedRoute,
                    automaticObligation.RouteReason,
                    automaticObligation.PolicyVersion,
                    automaticObligation.OperatorPinPresent);
            if (automaticObligation is not null)
                IntegrationBounceObligationStore.Update(current.FolderPath,
                    automaticObligation with
                    {
                        PreviousRoute = route.Previous,
                        SelectedRoute = route.Selected,
                        RouteReason = route.Reason,
                        PolicyVersion = route.PolicyVersion,
                        OperatorPinPresent = route.Pinned,
                    });
            if (route.Selected != route.Previous
                && !string.Equals(
                    $"{current.Model ?? "default"}/{current.ThinkingLevel ?? "default"}",
                    route.Selected, StringComparison.Ordinal))
            {
                var selectedLevel = route.Selected[(route.Selected.LastIndexOf('/') + 1)..];
                if (!_mutations.SetRecoveryThinkingLevel(current.Id, selectedLevel, current.WatchPath))
                    return Failed("The recovery route was recorded but could not be applied.", internalError: true);
            }
        }

        SessionContinuationLedgerStore.SaveDelta(current.FolderPath, new MechanicalRoundDelta(
            conflict?.IntegrationTipSha ?? string.Empty,
            subject.ImmutableResultRef ?? subject.ResultRef!,
            subject.ResultSha,
            conflict?.ConflictedFiles ?? [],
            prompt,
            MechanicalRoundDelta.ConflictVerification, subject.RunAttemptId,
            (automaticObligation ?? operatorObligation)?.IdempotencyKey));

        // The operator receipt is written while the card is still in review:
        // once it enters Ready a runner may claim it and move the folder.
        if (operatorObligation is not null)
        {
            IntegrationBounceObligationStore.Update(current.FolderPath, operatorObligation with
            {
                State = "manual-queued",
                ClaimedAtUtc = DateTimeOffset.UtcNow,
                PreviousRoute = $"{job.Model ?? "default"}/{job.ThinkingLevel ?? "default"}",
                SelectedRoute = $"{job.Model ?? "default"}/{job.ThinkingLevel ?? "default"}",
                RouteReason = "operator recovery action",
                PolicyVersion = _routing.Policy.Version,
                OperatorPinPresent = job.ModelExplicit || job.ThinkingLevelExplicit,
            });
        }

        var attemptEpoch = source == AcceptanceRailSource
            ? OperatorReviewRequeueService.ReadEpoch(current.FolderPath)
            : (int?)null;
        var position = _states.PromoteToReadyTop(
            current.Id,
            current.WatchPath,
            cause: TimelineActors.System,
            transitionCause: LaneChangeCauses.IntegrationRecovery,
            transitionDetail: retryNumber is null
                ? failureCode
                : $"{failureCode}:retry-{retryNumber.Value}",
            expectedSourceState: job.State);
        if (position <= 0)
        {
            if (operatorObligation is not null
                && _scanner.FindJob(current.Id, current.WatchPath) is { } unmoved)
                IntegrationBounceObligationStore.Update(unmoved.FolderPath, operatorObligation);
            return Failed(
                "The recovery prompt was persisted, but the task could not be queued in Ready.");
        }

        // A positive position is the state machine's confirmation that the
        // card entered Ready. A runner may already have claimed it, so the
        // card is located in whichever lane it is now, never required to
        // still be in Ready.
        var queued = _scanner.FindJob(current.Id, current.WatchPath);
        var details = new Dictionary<string, string>
        {
            ["automatic"] = (source == AcceptanceRailSource).ToString().ToLowerInvariant(),
            [IntegrationRecoveryBudget.HandoffPromptKey] = FollowUpPromptDigest.Compute(prompt),
            [IntegrationRecoveryBudget.HandoffSavedAtKey] = current.PendingIntent?.SavedAt.ToString("O") ?? "",
            ["source"] = source,
            [IntegrationRecoveryBudget.DeliveryChainIdKey] =
                IntegrationRecoveryBudget.DeliveryChainId(subject),
            ["deliveryRef"] = subject.ImmutableResultRef ?? subject.ResultRef!,
            ["resultSha"] = subject.ResultSha,
            ["integrationBranch"] = integrationBranch,
            ["mode"] = ContinueModes.Steer,
            ["reason"] = failureCode,
            ["supersededCommits"] = Invariant(supersession.MarkedCommits),
        };
        if (conflict?.ConflictedFiles is { Count: > 0 } paths)
            details["conflictedFiles"] = string.Join(", ", paths);
        if (retryNumber is not null)
            details["retryNumber"] = Invariant(retryNumber.Value);
        if (attemptEpoch is not null)
        {
            details["attemptEpoch"] = Invariant(attemptEpoch.Value);
            if (route is not null)
            {
                details["previousRoute"] = route.Previous;
                details["selectedRoute"] = route.Selected;
                details["routeReason"] = route.Reason;
                details["policyVersion"] = route.PolicyVersion;
                details["operatorPinPresent"] = route.Pinned.ToString().ToLowerInvariant();
            }
        }

        if (queued is not null)
        {
            _timeline.Append(
                queued.FolderPath,
                TimelineEventKinds.IntegrationRecoveryQueued,
                TimelineActors.System,
                $"Integration recovery queued: reconcile {subject.ResultRef} with {integrationBranch}.",
                payloadRef: "prompt.md",
                details: details);
        }
        else
        {
            _logger.LogWarning(
                "integration-recovery-queued-unlocated project={Project} job={JobId}: the card left Ready before the queued event could be recorded",
                current.ProjectName,
                current.Id);
        }
        _logger.LogInformation(
            "integration-recovery-queued source={Source} project={Project} job={JobId} retry={RetryNumber} position={Position} lane={Lane}",
            source,
            current.ProjectName,
            current.Id,
            retryNumber,
            position,
            queued?.State);

        _git?.TryRecordDispatchRecovery(job, subject, conflict, "develop-sync",
            subject.ResultSha + ":" + subject.RunAttemptId + ":" + failureCode + ":" + retryNumber);
        AgentStudio.Git.IntegrationConflictLedger.Default.Resolve(job.ProjectName, subject.TaskKey,
            subject.ResultSha, integrationBranch, "agent-round", integrationTip: conflict?.IntegrationTipSha);
        return new TaskIntegrationRecoveryResult(
            true,
            Position: position,
            DeliveryRef: subject.ResultRef ?? subject.ImmutableResultRef,
            ResultSha: subject.ResultSha,
            IntegrationBranch: integrationBranch,
            RetryNumber: retryNumber);
    }

    internal static RecoveryRouteSelection SelectRecoveryRoute(TaskInfo job, ModelRoutingPolicyRegistry routing)
    {
        var previous = $"{job.Model ?? "default"}/{job.ThinkingLevel ?? "default"}";
        var pinned = job.ModelExplicit || job.ThinkingLevelExplicit;
        var policyVersion = routing.Policy.Version;
        var prompt = File.Exists(Path.Combine(job.FolderPath, "prompt.md"))
            ? File.ReadAllText(Path.Combine(job.FolderPath, "prompt.md"))
            : string.Empty;
        var floor = routing.CorrectnessFloor(job.TaskType, job.Title, prompt);
        if (pinned || string.IsNullOrWhiteSpace(job.Model))
            return new(previous, previous, pinned ? "operator pin retained" : "no concrete model route", policyVersion, pinned);

        var lowTier = routing.Policy.Tiers.Single(tier => tier.Id == "sonnet-low");
        if (!routing.RouteMeetsFloor(job.Model, "low", lowTier))
            return new(previous, previous, "model has no policy low route", policyVersion, false);
        // Select within the original task's correctness floor, keeping the same
        // model. A bug may need medium even when low is a supported route.
        var candidate = new[] { "low", "medium" }
            .FirstOrDefault(level => routing.RouteMeetsFloor(job.Model, level, floor));
        if (candidate is null)
            return new(previous, previous, $"policy floor {floor?.Id ?? "none"} retained", policyVersion, false);
        if (string.Equals(job.ThinkingLevel, "low", StringComparison.OrdinalIgnoreCase)
            || string.Equals(job.ThinkingLevel, candidate, StringComparison.OrdinalIgnoreCase))
            return new(previous, previous, "already at safe thinking level", policyVersion, false);
        return new(previous, $"{job.Model}/{candidate}", "mechanical recovery within policy floor", policyVersion, false);
    }

    private bool RouteStillMeetsFloor(TaskInfo job, string selectedRoute)
    {
        var separator = selectedRoute.LastIndexOf('/');
        if (separator < 0 || string.IsNullOrWhiteSpace(job.Model) || !string.Equals(
                selectedRoute[..separator], job.Model, StringComparison.OrdinalIgnoreCase))
            return false;
        var promptPath = Path.Combine(job.FolderPath, "prompt.md");
        var prompt = File.Exists(promptPath) ? File.ReadAllText(promptPath) : string.Empty;
        return _routing.RouteMeetsFloor(job.Model, selectedRoute[(separator + 1)..],
            _routing.CorrectnessFloor(job.TaskType, job.Title, prompt));
    }

    internal static string BuildPrompt(
        TaskInfo job,
        ReviewSubjectRecord subject,
        string integrationBranch,
        IntegrationConflictReport? conflictReport = null)
    {
        return IntegrationContinuationPrompt.Build(
            job.Key ?? job.Id, subject.ImmutableResultRef ?? subject.ResultRef, subject.ResultSha,
            integrationBranch, "merge-into-develop", "The reviewed delivery did not integrate.",
            conflictReport,
            evidence: $"Platform preparation owns merging 'origin/{integrationBranch}' at its exact fetched SHA into the pinned delivery.",
            focusConflictResolution: true);
    }

    private static TaskIntegrationRecoveryResult Failed(
        string error,
        bool internalError = false)
        => new(false, error, internalError);

    private static string Invariant(int value)
        => value.ToString(System.Globalization.CultureInfo.InvariantCulture);
}
