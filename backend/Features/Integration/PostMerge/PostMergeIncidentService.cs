using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.Registry;
using AgentStudio.Runner;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.Tasks;

namespace AgentStudio.Integration;

/// <summary>
/// Applies pure per-test triage decisions to the quarantine store and repair cards.
/// Every incident keeps its own clock and owner questions. Legacy receipts retain
/// the compatibility repair path; no timer moves a reviewed or settled card.
/// </summary>
public sealed partial class PostMergeIncidentService
{
    private readonly object _gate = new();
    private readonly PostMergeRunStore _store;
    private readonly TaskMutationService _mutations;
    private readonly TaskScannerService _scanner;
    private readonly TaskStateMachine _states;
    private readonly TimeProvider _clock;
    private readonly AttemptAuthorityService? _attempts;
    private readonly IIntegrationBranchHistory? _history;
    private readonly ILogger<PostMergeIncidentService> _logger;

    public PostMergeIncidentService(PostMergeRunStore store, TaskMutationService mutations,
        TaskScannerService scanner, TaskStateMachine states, TimeProvider clock,
        ILogger<PostMergeIncidentService> logger, TestQuarantineStore? quarantines = null,
        AgentStudio.Git.GitService? git = null, ModelRoutingPolicyRegistry? routing = null,
        IModelRoutingModeProvider? routingMode = null,
        Func<ProjectRecord, string, string, bool>? containsRepair = null,
        AgentStudio.TeamMembers.LineGuardianStore? guardian = null, AgentStudio.Bus.AgentMessageBusBridge? bus = null,
        AttemptAuthorityService? attempts = null, IIntegrationBranchHistory? history = null)
    {
        _store = store;
        _history = history;
        _attempts = attempts;
        _mutations = mutations;
        _scanner = scanner;
        _states = states;
        _clock = clock;
        _logger = logger;
        _quarantines = quarantines ?? new TestQuarantineStore(Path.Combine(store.Root, "..", "test-quarantines"));
        _git = git;
        _routing = routing ?? new ModelRoutingPolicyRegistry();
        _routingMode = routingMode;
        _containsRepair = containsRepair;
        _guardian = guardian ?? new AgentStudio.TeamMembers.LineGuardianStore(Path.Combine(store.Root, "..", "line-guardian"));
        _guardianBus = bus;
    }

    private void ApplyLegacy(ProjectRecord project, PostMergeRunRecord run)
    {
        if (run.Status is not ("red" or "green")) return;
        lock (_gate)
        {
            var state = _store.Read(project.Id);
            if (run.Status == "green")
            {
                CloseOnGreen(project, state, run);
                return;
            }
            var failure = run.Failure;
            if (failure?.AllFailuresQuarantined == true) return;
            var fingerprint = failure?.Fingerprint ?? FallbackFingerprint(run);
            var existing = (state.Incidents ?? []).FirstOrDefault(item => item.TestId is null
                && item.ResolvedAtUtc is null && (item.Fingerprint == fingerprint
                    || MonolithTransitionAdapter.SameRedRepair(item.FailingTests, failure?.FailingTests ?? [])));
            // The clock belongs to this incident, not to the project's red develop.
            var firstRed = existing?.FirstRedAtUtc ?? run.FinishedAtUtc ?? _clock.GetUtcNow();
            var facts = new RedDevelopRepairFacts(
                failure?.AttributedMerge is null ? 0 : 1,
                failure?.RevertAppliesCleanly == true,
                failure?.LaterMergeDependsOnSuspect == true,
                _clock.GetUtcNow() - firstRed,
                existing is null ? null : _scanner.FindJob(existing.RepairCardId, project.StorageLocation)?.State);
            var decision = MonolithTransitionAdapter.RedDevelopRepair(facts);
            if (existing is not null)
            {
                if (existing.LatestEvidenceRunId != run.Id)
                {
                    ReadyQueuedRepair(project, existing.RepairCardId);
                    if (!_mutations.AppendContinuationNote(existing.RepairCardId,
                            Prompt(project, run, state.LastGreenSha, failure, decision.Repair, fingerprint), project.StorageLocation))
                        throw new InvalidOperationException("The open repair card could not receive updated evidence.");
                    _store.UpdateIncidents(project.Id, items => items.Select(item => item.TestId is null && item.ResolvedAtUtc is null
                        && item.Fingerprint == existing.Fingerprint && item.RepairCardId == existing.RepairCardId
                        ? item with { FailingTests = failure?.FailingTests ?? [], FailingPaths = failure?.FailingPaths ?? [],
                            AttributedMerge = failure?.AttributedMerge, LatestEvidenceRunId = run.Id } : item).ToArray());
                }
                if (decision.Action == RedDevelopRepairAction.AskOwner)
                    AskOwner(project, existing, decision, run);
                return;
            }

            var action = decision.Repair;
            var title = $"Repair red develop: {fingerprint}";
            var prompt = Prompt(project, run, state.LastGreenSha, failure, action, fingerprint);
            var brief = Brief(project, run, state.LastGreenSha, failure, action, fingerprint);
            var priorCards = _scanner.ScanAllJobsWithArchive().Where(card => card.ProjectName == project.DisplayName
                && card.Title == title && card.CreationSource is TimelineActors.Orchestrator
                    or HumanReviewEscalationCategories.PostMergeRepairCreationSource).ToArray();
            var priorCard = priorCards.FirstOrDefault(card => MonolithTransitionAdapter.RecurringRepairCard(card.State)
                != RecurringRepairCardAction.CreateNew) ?? priorCards.FirstOrDefault();
            var recurring = MonolithTransitionAdapter.RecurringRepairCard(priorCard?.State);
            string cardId;
            if (priorCard is null || recurring == RecurringRepairCardAction.CreateNew)
            {
                var route = RepairRoute(project, RedTestModelRung.Medium);
                cardId = _mutations.CreateJob(brief.Apply(new AgentStudio.Shared.CreateTaskRequest
                {
                    Project = project.Id,
                    Title = title,
                    TargetState = MonolithTransitionAdapter.RedRepairCreationLane,
                    CliType = route.Cli, Agent = route.Cli, Model = route.Model, ThinkingLevel = route.Thinking,
                    ModelExplicit = true, ThinkingLevelExplicit = true,
                    TaskType = TaskTypes.Bug,
                    Order = 0,
                    CreationSource = HumanReviewEscalationCategories.PostMergeRepairCreationSource,
                    CreatedBy = "Orchestrator",
                })) ?? throw new InvalidOperationException("The red-develop repair card could not be created.");
            }
            else
            {
                cardId = priorCard.Id;
                if (recurring == RecurringRepairCardAction.Reopen)
                {
                    if (!_mutations.AppendContinuationNote(priorCard.Id, prompt, project.StorageLocation))
                        throw new InvalidOperationException("The recurring repair card could not receive new evidence.");
                    var moved = _states.MoveJob(priorCard.Id, MonolithTransitionAdapter.RedRepairCreationLane, project.StorageLocation,
                        expectedSourceState: priorCard.State, reason: "Recurring red-develop fingerprint.");
                    if (moved.Status != MoveJobStatus.Success)
                        throw new InvalidOperationException("The recurring repair card could not reopen: " + moved.Message);
                }
                else
                    _logger.LogInformation(
                        "Post-merge incident {Fingerprint} for {Project} attaches to repair card {Card} in {Lane}; its lane and attempt stay",
                        fingerprint, project.Id, priorCard.Id, priorCard.State);
            }
            if (priorCard is null || recurring != RecurringRepairCardAction.Attach)
                _states.SetOrderInLane(cardId, project.StorageLocation, 0);
            var incident = new PostMergeIncident(fingerprint, cardId, action.ToString(), firstRed,
                null, failure?.AttributedMerge, failure?.FailingTests ?? [], failure?.FailingPaths ?? [],
                false, OriginalTaskId: failure?.AttributedTaskId) { LatestEvidenceRunId = run.Id };
            _store.UpdateIncidents(project.Id, items => [.. items, incident]);
            if (decision.Action == RedDevelopRepairAction.AskOwner) AskOwner(project, incident, decision, run);
        }
    }

    /// <summary>
    /// The scheduled runner polls state even while no new merge arrives, so an
    /// incident reaches its owner question without a new receipt. AGT-4760: open
    /// typed incidents no longer suppress the question of the stopped line's
    /// current incident.
    /// </summary>
    public void AskOwnerWhenOverdue(ProjectRecord project)
    {
        lock (_gate)
        {
            var state = _store.Read(project.Id);
            ApplyPendingReceipts(project, state);
            state = _store.Read(project.Id);
            var typedIncidents = (state.Incidents ?? []).Where(item => item.TestId is not null && item.ResolvedAtUtc is null).ToArray();
            foreach (var incident in typedIncidents)
                if (ClockEvidence(project, state, incident) is { } evidence)
                    ApplyTests(project, evidence, clockTest: incident.TestId);
            state = _store.Read(project.Id);
            if (!(state.LineStop is not null || state.DevelopState == "red") || CurrentIncident(state) is not { } current) return;
            var latest = state.Runs.LastOrDefault(run => run.Id == current.LatestEvidenceRunId)
                ?? LatestRed(state, current.Fingerprint);
            var failure = latest?.Failure;
            var facts = failure is not null
                ? new RedDevelopRepairFacts(failure.AttributedMerge is null ? 0 : 1,
                    failure.RevertAppliesCleanly, failure.LaterMergeDependsOnSuspect, TimeSpan.Zero)
                : current.Action == nameof(RedDevelopRepairAction.Revert)
                    ? new RedDevelopRepairFacts(1, true, false, TimeSpan.Zero)
                    : new RedDevelopRepairFacts(0, false, false, TimeSpan.Zero);
            var decision = MonolithTransitionAdapter.RedDevelopRepair(facts with
            {
                IncidentAge = _clock.GetUtcNow() - current.FirstRedAtUtc,
                RepairState = _scanner.FindJob(current.RepairCardId, project.StorageLocation)?.State,
                LineStopped = true,
                EnvironmentEvidence = latest is not null && PostMergeEnvironmentFault.Evident(latest),
            });
            if (decision.Action == RedDevelopRepairAction.AskOwner)
                AskOwner(project, current, decision, latest);
        }
    }

    /// <summary>
    /// The incident the current stop belongs to: one recorded on the latest red receipt (a
    /// line-stop incident first), else the newest line-stop incident, else the newest open one.
    /// Older incidents never take the stopped line's question.
    /// </summary>
    private static PostMergeIncident? CurrentIncident(PostMergeProjectState state)
    {
        // A review never stops develop, so its incident never takes the stop's question.
        var open = (state.Incidents ?? []).Where(item => item.ResolvedAtUtc is null && !OnlyReviewed(item)).ToArray();
        var latestRed = state.Runs.LastOrDefault(run => run.Status == "red");
        return open.Where(item => latestRed is not null && item.LatestEvidenceRunId == latestRed.Id)
                .OrderByDescending(item => item.LineStopReason is not null).ThenBy(item => item.TestId is not null)
                .FirstOrDefault()
            ?? open.Where(item => item.LineStopReason is not null).MaxBy(item => item.FirstRedAtUtc)
            ?? open.MaxBy(item => item.FirstRedAtUtc);
    }

    /// <summary>
    /// Records the one owner question of the incident. The Needs you item is
    /// projected from it (<c>OperatorPostMergeRedIncidentFactSource</c>); the
    /// fingerprint dedupes it. No lane, attempt or setting changes here. The
    /// question carries its reason, so a legacy question of the same incident
    /// cannot hide its options.
    /// </summary>
    private void AskOwner(ProjectRecord project, PostMergeIncident incident, RedDevelopRepairDecision decision,
        PostMergeRunRecord? latestRed)
    {
        if (decision.Question is not { } question) return;
        var now = _clock.GetUtcNow();
        var asked = new PostMergeOwnerQuestion(
            question.Options.Select(option => option.ToString()).ToArray(),
            question.Recommended.ToString(), question.RecommendationReason,
            latestRed?.Id, latestRed?.TipSha)
        { Reason = RedDevelopRepairPolicy.StoppedLineQuestionReason, AskedAtUtc = now };
        if (incident.OwnerQuestions.Any(existing => existing.Reason == asked.Reason)) return;
        _store.UpdateIncidents(project.Id, items => items.Select(item => item.Fingerprint == incident.Fingerprint
            && item.TestId == incident.TestId && item.ResolvedAtUtc is null
            && item.OwnerQuestions.All(existing => existing.Reason != asked.Reason)
                ? item with { OwnerAskedAtUtc = item.OwnerAskedAtUtc ?? now, OwnerQuestions = [.. item.OwnerQuestions, asked] }
                : item).ToArray());
        _logger.LogInformation(
            "Post-merge incident {Fingerprint} for {Project} has stopped develop for two hours; owner asked, recommended {Recommended}",
            incident.Fingerprint, project.Id, asked.Recommended);
    }

    /// <summary>
    /// AGT-4760: "Lift develop stop: environment fault". Marks the red run as an environment
    /// fault, resolves the incidents that sustained the stop or came from that run, clears the
    /// stop and requests a fresh measurement of the current tip. The receipt and the incident
    /// records stay as evidence; repair cards that never ran close as on a green run.
    /// </summary>
    public (PostMergeStopLift? Lift, string? Refusal) LiftEnvironmentStop(ProjectRecord project, string? runId,
        string actor, string reason, string? approvedBy = null, string? approvalId = null)
    {
        lock (_gate)
        {
            var now = _clock.GetUtcNow();
            var (state, refusal) = _store.LiftEnvironmentStop(project.Id, runId, actor, reason, approvedBy, approvalId, now,
                (_, run, incident) => incident.LineStopReason is not null || incident.LatestEvidenceRunId == run.Id);
            if (state is null) return (null, refusal);
            var lift = state.StopLifts[^1];
            _quarantines.Log(project.Id, new(lift.RunId + ":environment-lift:" + now.ToUnixTimeMilliseconds(),
                nameof(PostMergeEnvironmentFaultPolicy), "agt-4760.v1",
                Digest(JsonSerializer.Serialize(lift)), "Environment", null, ["LiftEnvironmentStop", "RequestFreshRun"], [],
                LiftCondition, reason.Length <= 280 ? reason : reason[..280], lift.RunId, lift.TipSha, "", "",
                actor, now));
            // The lift is recorded; closing unused repair cards is cleanup and a refused move keeps the card.
            foreach (var incident in (state.Incidents ?? []).Where(item => item.ResolvedAtUtc == now
                && lift.ResolvedIncidents.Contains(item.Fingerprint)))
            {
                GuardianClosed(project, GuardianIncidentKey(incident.TestId ?? "legacy", incident.Fingerprint, incident.FirstRedAtUtc));
                try { CloseUnusedRepair(project, incident.RepairCardId); }
                catch (InvalidOperationException exception)
                {
                    _logger.LogWarning(exception,
                        "Repair card {Card} of lifted incident {Fingerprint} in {Project} stays open", incident.RepairCardId,
                        incident.Fingerprint, project.Id);
                }
            }
            _logger.LogWarning(
                "Develop stop of {Project} lifted as an environment fault by {Actor} (approved by {ApprovedBy}) on run {Run}: {Reason}; fresh run requested on {Tip}",
                project.Id, actor, approvedBy ?? actor, lift.RunId, reason, state.FreshRun?.TipSha);
            return (lift, null);
        }
    }

    private static PostMergeRunRecord? LatestRed(PostMergeProjectState state, string fingerprint)
        => state.Runs.LastOrDefault(run => run.Status == "red"
            && (run.Failure?.Fingerprint ?? FallbackFingerprint(run)) == fingerprint)
            ?? state.Runs.LastOrDefault(run => run.Status == "red");

    private void CloseOnGreen(ProjectRecord project, PostMergeProjectState state, PostMergeRunRecord run)
    {
        // A green run closes a review incident only when it passed the tests after the compared commit.
        var open = (state.Incidents ?? []).Where(item => item.TestId is null && item.ResolvedAtUtc is null
            && (!OnlyReviewed(item) || PassedSinceReviews(project, item, run))).ToArray();
        if (open.Length == 0) return;
        var at = run.FinishedAtUtc ?? _clock.GetUtcNow();
        foreach (var incident in open) CloseUnusedRepair(project, incident.RepairCardId);
        // Attribution and a recommended repair action do not prove that any
        // published commit reverted the original card. Resolving an incident
        // must not mutate completed suspects, including historical incidents.
        _store.UpdateIncidents(project.Id, items => items.Select(item => open.Any(closed => SameIncident(closed, item))
            ? item with { ResolvedAtUtc = at }
            : item).ToArray());
        _logger.LogInformation("Post-merge green resolved {Count} incidents for {Project}; original cards retain their lanes",
            open.Length, project.Id);
    }

    private void ReadyQueuedRepair(ProjectRecord project, string cardId)
    {
        var card = _scanner.FindJob(cardId, project.StorageLocation);
        if (card is null || !MonolithTransitionAdapter.QueuedRedRepair(card.State)) return;
        if (card.State != MonolithTransitionAdapter.RedRepairCreationLane)
        {
            var moved = _states.MoveJob(cardId, MonolithTransitionAdapter.RedRepairCreationLane, project.StorageLocation,
                cause: TimelineActors.Orchestrator, expectedSourceState: card.State,
                reason: "Post-merge repair is ready to run with refreshed red-branch evidence.");
            if (moved.Status != MoveJobStatus.Success)
                throw new InvalidOperationException("The queued repair could not become ready: " + moved.Message);
        }
        _states.SetOrderInLane(cardId, project.StorageLocation, 0);
    }

    private void CloseUnusedRepair(ProjectRecord project, string cardId)
    {
        var card = _scanner.FindJob(cardId, project.StorageLocation);
        if (card is null) return;
        if ((_store.Read(project.Id).Incidents ?? []).Any(item => item.RepairCardId == cardId
                && item.TestId is not null && item.ResolvedAtUtc is null)) return;
        using var timeline = new TimelineLog(Microsoft.Extensions.Logging.Abstractions.NullLogger<TimelineLog>.Instance);
        var hasRun = card.SessionName is not null || card.LastUsage is not null || card.Commits.Count > 0
            || new[] { card.Key, card.TaskKey, card.Id }.Where(key => !string.IsNullOrWhiteSpace(key))
                .Any(key => _attempts?.GetTaskProjection(key!).CurrentRunAttempt is not null)
            || timeline.ReadAll(card.FolderPath).Any(item => item.Kind == TimelineEventKinds.AgentRunStarted
                || item.Kind == TimelineEventKinds.LaneChanged && item.Details?.GetValueOrDefault("to") == TaskStates.Progress);
        if (!MonolithTransitionAdapter.CloseUnusedRedRepair(card.State, hasRun)) return;
        var outcome = _states.MoveJob(card.Id, TaskStates.Archive, project.StorageLocation,
            cause: TimelineActors.Orchestrator, expectedSourceState: card.State,
            reason: "Target branch is green again; this repair never ran.");
        if (outcome.Status != MoveJobStatus.Success)
            throw new InvalidOperationException("The unused repair could not close: " + outcome.Message);
    }

    private static string FailureDetails(PostMergeRunRecord run, PostMergeFailureEvidence? failure)
    {
        // With separately attributed suites, each repair names the tests of its own suite.
        bool Own(string? suite) => run.FurtherFailures is not { Count: > 0 } || suite == failure?.SuiteId;
        var tests = (failure?.FailingTests ?? []).Concat(run.Verdicts.Where(verdict => Own(verdict.SuiteId))
                .SelectMany(verdict => verdict.FailedTests ?? []))
            .Concat(run.TestVerdicts?.Where(test => Own(test.SuiteId)).Select(test => test.Test) ?? []).Distinct(StringComparer.Ordinal);
        return string.Join("\n", tests.Select(test =>
        {
            var message = run.Verdicts.Select(verdict => verdict.FailureMessages?.GetValueOrDefault(test))
                .FirstOrDefault(value => value is not null);
            var log = run.Verdicts.Select(verdict => verdict.OutputTail)
                .FirstOrDefault(output => output?.Contains(test, StringComparison.Ordinal) == true) ?? failure?.LogExcerpt ?? "";
            return "- " + test + ": " + (message ?? TestFailureMessages.FirstError(log, test));
        }));
    }

    private static string Instruction(RedDevelopRepairAction action) => action == RedDevelopRepairAction.Revert
        ? "Create a revert commit for the attributed merge. Deliver it through the normal review and integration pipeline; its publication lease protects develop."
        : "Fix the failing tests in a coding attempt and deliver through the normal review and integration pipeline.";

    private static string Facts(ProjectRecord project, PostMergeRunRecord run, string? lastGreen,
        PostMergeFailureEvidence? failure, string fingerprint) =>
        $"Project: {project.DisplayName}\nFingerprint: {fingerprint}\n"
            + $"Red tip: {run.TipSha}\nLast green: {lastGreen ?? "unknown"}\n"
            + $"Attributed merge: {failure?.AttributedMerge ?? "unresolved"}\n"
            + $"Original card: {failure?.AttributedTaskId ?? "unresolved"}\n"
            + (failure?.NoRelevantMerges == true
                ? "Attribution: environmental or flaky suspect. No merge in the window has changed paths that can explain this failure. No merge is blamed.\n"
                : "")
            + $"Start conditions: {run.StartOccupiedSlots?.ToString() ?? "unknown"} occupied slots, "
            + $"load per core {run.StartLoadPerCore?.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) ?? "unknown"}\n"
            + $"Suspects: {string.Join(", ", failure?.SuspectMerges ?? [])}\n"
            + $"Failing tests:\n{FailureDetails(run, failure)}\n"
            + $"Failing paths: {string.Join(", ", failure?.FailingPaths ?? [])}\n";

    private static string LogExcerpt(PostMergeRunRecord run, PostMergeFailureEvidence? failure) =>
        "```text\n" + (failure?.LogExcerpt ?? string.Join("\n", run.Verdicts.Where(item => item.ExitCode != 0)
            .Select(item => item.OutputTail))) + "\n```\n";

    /// <summary>New evidence appended to an open repair card as a continuation note.</summary>
    private static string Prompt(ProjectRecord project, PostMergeRunRecord run, string? lastGreen,
        PostMergeFailureEvidence? failure, RedDevelopRepairAction action, string fingerprint) =>
        "# Repair red develop\n\n" + Facts(project, run, lastGreen, failure, fingerprint) + "\n"
            + Instruction(action) + "\n\n## Log excerpt\n" + LogExcerpt(run, failure);

    /// <summary>A new repair card in the shared <see cref="CardBrief"/> form.</summary>
    private static CardBrief Brief(ProjectRecord project, PostMergeRunRecord run, string? lastGreen,
        PostMergeFailureEvidence? failure, RedDevelopRepairAction action, string fingerprint, string? test = null)
    {
        var revert = action == RedDevelopRepairAction.Revert;
        var subject = test is null ? "develop" : $"test {test} on develop";
        var why = Facts(project, run, lastGreen, failure, fingerprint)
            + (test is null ? "" : $"Test: {test}\nInitial reasoning: medium\n")
            + "\n### Log excerpt\n\n" + LogExcerpt(run, failure);
        return new CardBrief(
            Summary: $"The post-merge run of project {project.DisplayName} found {subject} red at {run.TipSha} (fingerprint {fingerprint}). "
                + (failure?.AttributedMerge is { } merge ? $"The failure is attributed to merge {merge}. " : "No merge is attributed yet. ")
                + (revert ? "This card reverts the attributed merge" : "This card fixes the failing tests")
                + " and delivers through the normal review and integration pipeline. "
                + "New evidence for the same failure is appended to this card.",
            Goal: revert
                ? $"Bring {subject} back to green by reverting the attributed merge."
                : $"Bring {subject} back to green by fixing the failing tests.",
            Why: why,
            Do: Instruction(action),
            NotInThisCard: "Other failures with a different fingerprint; each receives its own repair card. "
                + "Quarantine and incident clocks are handled by the platform.",
            Acceptance: "- The failing tests listed under Why pass on develop.\n"
                + "- The change is delivered through the normal review and integration pipeline.");
    }

    private static string FallbackFingerprint(PostMergeRunRecord run)
    {
        var failed = run.Verdicts.FirstOrDefault(item => item.ExitCode != 0);
        var text = failed?.Command + "\n" + failed?.OutputTail;
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text ?? run.TipSha)))[..16];
    }
}
