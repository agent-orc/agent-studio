using System.Globalization;
using System.Text;
using System.Text.Json;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.Pipeline;
using AgentStudio.Runner;
using AgentStudio.Security;
using AgentStudio.Shared;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.TeamMembers;

/// <summary>
/// GP-D9 B outcome window and revert path. An integrated Steering card gets an
/// experiment receipt that pins the trial revision, revert target, cohorts,
/// denominators, tolerances and stop rules. The window opens on the first gate
/// receipt that proves the declaration is in use. A stop or a measured
/// regression opens one revert card through the same scoped card path; it
/// closes only when the restored revision is integrated and verified green.
/// </summary>
public sealed partial class SteeringCaseCards
{
    internal const string RevertPrefix = "revert-";
    internal const string ResolutionRevert = "revert";
    internal const string ResolutionKeep = "keep";
    private static readonly JsonSerializerOptions DigestJson = new(JsonSerializerDefaults.Web);

    private void MeasureOutcomes(Target target, CancellationToken ct)
    {
        // Outcomes read gate-stage receipts; a revoked or paused grant stops measurement and every revert effect.
        if (!Admit(target, SteeringPolicy.Read, [], evidenceSource: SteeringEvidence.StageSource)) return;
        var verifications = Admit(target, SteeringPolicy.Read, [], evidenceSource: SteeringEvidence.VerificationSource);
        foreach (var tested in ledger.Read(target.WorkspaceId).Cases.Where(row => row.ProjectId == target.Project.Id
                     && row.RevertOf is null && row.State == SteeringCaseStates.Created).ToArray())
        {
            ct.ThrowIfCancellationRequested();
            var experiment = tested.Experiment ?? Pin(target, tested, verifications);
            if (experiment is null || !SteeringExperimentStates.IsOpen(experiment.State)) continue;
            // The measured outcome is durable before the revert path reads it for the revert card's brief.
            if (experiment.State != SteeringExperimentStates.Reverting)
                experiment = Save(target, tested, experiment, Measure(target, experiment));
            if (experiment.State == SteeringExperimentStates.Reverting)
                Save(target, tested, experiment, Revert(target, tested, experiment, verifications));
        }
    }

    private SteeringExperimentRecord Save(Target target, SteeringCaseRecord tested, SteeringExperimentRecord prior,
        SteeringExperimentRecord next)
    {
        if (!ReferenceEquals(prior, next) && ledger.Find(target.WorkspaceId, tested.ConditionKey) is { } current)
            ledger.Put(current with { Experiment = next });
        return next;
    }

    /// <summary>Pins the experiment receipt once the card's delivery is contained in the integration branch.</summary>
    private SteeringExperimentRecord? Pin(Target target, SteeringCaseRecord tested, bool verifications)
    {
        if (FindCard(tested, target.Project) is not
            {
                State: TaskStates.Completed,
                CompletionClaim: { Basis: CompletionClaimBases.IntegratedDelivery, CommitSha: { } trial } claim,
            } || !ReviewSubjectStore.IsValidResultSha(trial))
            return null;

        var project = target.Project;
        var changed = history.ChangedPaths(project, trial)?.Where(tested.AllowedPaths.Contains).ToArray();
        var (paths, pathsSource) = changed is { Length: > 0 }
            ? ((IReadOnlyList<string>)changed, "integration-commit")
            : (tested.AllowedPaths, "allowed-paths");
        var green = verifications
            ? PublishedGateEvidenceStore.Read(project.StorageLocation)
                .Where(row => row.Passed && SteeringEvidence.SameProject(project, row.Project)
                    && ReviewSubjectStore.IsValidResultSha(row.TreeSha)
                    && !string.Equals(row.TreeSha, trial, StringComparison.OrdinalIgnoreCase)
                    && history.Contains(project, trial, row.TreeSha) == true)
                .MaxBy(row => row.RecordedAtUtc)
            : null;
        var (revertTarget, revertEvidence) = green is not null
            ? (green.TreeSha, green.Describe())
            : history.Contains(project, trial, tested.RevertTarget) == true
                ? (tested.RevertTarget, "Last green verification receipt at card creation.")
                : ((string?)null, (string?)null);

        var rule = SteeringOutcomeRule.Current;
        var now = time.GetUtcNow().UtcDateTime;
        // A claim written before completion claims carried a time is measured from the pin.
        var integrated = claim.RecordedAtUtc == default ? now : DateTime.SpecifyKind(claim.RecordedAtUtc, DateTimeKind.Utc);
        var experiment = new SteeringExperimentRecord(
            "exp-" + SteeringEvidence.Hash(tested.ConditionKey + "\n" + trial)[..20], SteeringExperimentStates.AwaitingDeployment,
            now, tested.CardId, trial, integrated,
            revertTarget, revertEvidence, tested.Identity.StageId is { } stage ? [stage] : [], paths, pathsSource, rule,
            MonolithTransitionAdapter.SteeringOutcomeDenominators(rule), MonolithTransitionAdapter.SteeringOutcomeStopRules(rule));
        if (ledger.Find(target.WorkspaceId, tested.ConditionKey) is { } current)
            ledger.Put(current with { Experiment = experiment });
        logger.LogInformation("steering_experiment_pinned workspace={Workspace} project={Project} experiment={Experiment} trial={Trial}",
            target.WorkspaceId, project.Id, experiment.ExperimentId, trial);
        return experiment;
    }

    private SteeringExperimentRecord Measure(Target target, SteeringExperimentRecord experiment)
    {
        var original = experiment;
        var project = target.Project;
        var rule = experiment.Rule;
        var now = time.GetUtcNow();
        var window = TimeSpan.FromDays(rule.WindowDays);
        var integrated = new DateTimeOffset(DateTime.SpecifyKind(experiment.IntegratedAtUtc, DateTimeKind.Utc));
        var receipts = evidence.Stages(project, experiment.BaselineFromUtc ?? integrated - window, now);

        if (experiment.Deployment is null && receipts is not null)
        {
            // The window starts only on a gate receipt that ran the declared stage at a revision containing the change.
            var deployed = Cohort(experiment, receipts)
                .Where(row => row.DeclarationSource == VerifyPlan.SourceProjectDefinition
                    && row.Revision is { } revision && history.Contains(project, revision, experiment.TrialRevision) == true)
                .MinBy(row => row.AtUtc);
            if (deployed is not null)
            {
                var start = deployed.AtUtc;
                experiment = experiment with
                {
                    State = SteeringExperimentStates.Trial,
                    Deployment = new(deployed.Attempt, deployed.Revision!, deployed.StageId, deployed.Host,
                        deployed.DeclarationSource!, start),
                    BaselineFromUtc = start - window, TrialFromUtc = start, TrialToUtc = start + window,
                };
                receipts = evidence.Stages(project, start - window, now);
                experiment = experiment with { HostCohort = receipts is null ? [] : BaselineHosts(project, experiment, receipts) };
                logger.LogInformation("steering_trial_started experiment={Experiment} attempt={Attempt} revision={Revision}",
                    experiment.ExperimentId, deployed.Attempt, deployed.Revision);
            }
        }

        SteeringArmReceipt? baseline = null, trial = null;
        if (experiment.TrialFromUtc is not null && receipts is not null)
            (baseline, trial) = Arms(project, experiment, receipts, now);
        var end = experiment.TrialToUtc;
        var through = receipts is { Count: > 0 } ? receipts.Max(row => row.AtUtc) : (DateTimeOffset?)null;
        var decision = MonolithTransitionAdapter.SteeringOutcome(new SteeringOutcomeFacts(rule,
            EvidenceReadable: receipts is not null,
            DeploymentEvidenced: experiment.Deployment is not null,
            DeploymentOverdue: now >= integrated + TimeSpan.FromDays(rule.DeploymentDeadlineDays),
            WindowElapsed: end is { } closed && now >= closed,
            CoveredThroughWindowEnd: end is { } covered && through >= covered,
            GraceElapsed: end is { } graced && now >= graced + TimeSpan.FromHours(rule.EvidenceGraceHours),
            baseline?.Facts ?? SteeringArm.Empty(rule.WindowDays), trial?.Facts ?? SteeringArm.Empty(0)));

        // The digest names the evidence, not the clock: an open trial arm only changes it when a receipt arrives.
        var digest = "sha256:" + SteeringEvidence.Hash(JsonSerializer.Serialize(new
        {
            decision,
            baseline = baseline is null ? null : baseline with { Facts = baseline.Facts with { Days = 0 } },
            trial = trial is null ? null : trial with { Facts = trial.Facts with { Days = 0 } },
        }, DigestJson));
        if (decision.Verdict == SteeringOutcomeVerdict.Wait && ReferenceEquals(experiment, original)
            && original.Outcome is { } prior && prior.Reason == decision.Reason && prior.EvidenceDigest == digest)
            return original;

        var at = now.UtcDateTime;
        var outcome = new SteeringOutcomeReceipt(decision.Verdict.ToString().ToLowerInvariant(), decision.Reason,
            decision.Regressions, decision.Improved, baseline, trial, through, digest, at);
        experiment = experiment with { Outcome = outcome };
        switch (decision.Verdict)
        {
            case SteeringOutcomeVerdict.Stop:
                logger.LogWarning("steering_experiment_stopped experiment={Experiment} reason={Reason}", experiment.ExperimentId, decision.Reason);
                return experiment with { State = SteeringExperimentStates.Reverting, StoppedAtUtc = at };
            case SteeringOutcomeVerdict.Revert:
                logger.LogWarning("steering_experiment_regressed experiment={Experiment} metrics={Metrics}", experiment.ExperimentId,
                    string.Join(",", decision.Regressions));
                return experiment with { State = SteeringExperimentStates.Reverting };
            case SteeringOutcomeVerdict.Retain:
                return experiment with { State = SteeringExperimentStates.Retained, ClosedAtUtc = at };
            case SteeringOutcomeVerdict.Inconclusive:
                return experiment with { State = SteeringExperimentStates.Inconclusive, ClosedAtUtc = at };
            default:
                return experiment;
        }
    }

    private static IEnumerable<SteeringStageReceipt> Cohort(SteeringExperimentRecord experiment,
        IReadOnlyList<SteeringStageReceipt> receipts)
        => receipts.Where(row => experiment.StageCohort.Contains(row.StageId, StringComparer.Ordinal)
            && row.Outcome != GateStageOutcome.Cancelled);

    private IReadOnlyList<string> BaselineHosts(ProjectRecord project, SteeringExperimentRecord experiment,
        IReadOnlyList<SteeringStageReceipt> receipts)
        => Cohort(experiment, receipts)
            .Where(row => row.AtUtc >= experiment.BaselineFromUtc && row.AtUtc < experiment.TrialFromUtc
                && row.Revision is { } revision && history.Contains(project, revision, experiment.TrialRevision) == false)
            .Select(row => row.Host).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();

    /// <summary>
    /// Places each cohort receipt in an arm by its window and revision. A
    /// revision whose relation to the trial revision is unknown counts against
    /// the arm's coverage; a receipt on a host outside the pinned cohort is
    /// excluded and counted; an older revision gated during the trial belongs
    /// to neither arm.
    /// </summary>
    private (SteeringArmReceipt Baseline, SteeringArmReceipt Trial) Arms(ProjectRecord project,
        SteeringExperimentRecord experiment, IReadOnlyList<SteeringStageReceipt> receipts, DateTimeOffset now)
    {
        var (from, start, end) = (experiment.BaselineFromUtc!.Value, experiment.TrialFromUtc!.Value, experiment.TrialToUtc!.Value);
        var hosts = (experiment.HostCohort ?? []).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var rows = (Baseline: new List<SteeringStageReceipt>(), Trial: new List<SteeringStageReceipt>());
        int unknownBaseline = 0, unknownTrial = 0, excludedBaseline = 0, excludedTrial = 0;
        foreach (var row in Cohort(experiment, receipts))
        {
            var inBaseline = row.AtUtc >= from && row.AtUtc < start;
            if (!inBaseline && !(row.AtUtc >= start && row.AtUtc < end)) continue;
            var contains = row.Revision is { } revision ? history.Contains(project, revision, experiment.TrialRevision) : null;
            if (contains is null)
            {
                if (inBaseline) unknownBaseline++; else unknownTrial++;
                continue;
            }
            if (contains == inBaseline) continue;
            if (!hosts.Contains(row.Host))
            {
                if (inBaseline) excludedBaseline++; else excludedTrial++;
                continue;
            }
            (inBaseline ? rows.Baseline : rows.Trial).Add(row);
        }
        var trialDays = Math.Max(0, ((now < end ? now : end) - start).TotalDays);
        return (Arm(from, start, rows.Baseline, unknownBaseline, excludedBaseline, (start - from).TotalDays),
            Arm(start, end, rows.Trial, unknownTrial, excludedTrial, trialDays));
    }

    private static SteeringArmReceipt Arm(DateTimeOffset from, DateTimeOffset to, IReadOnlyList<SteeringStageReceipt> rows,
        int unattributed, int excluded, double days)
    {
        int Count(params GateStageOutcome[] outcomes) => rows.Count(row => outcomes.Contains(row.Outcome));
        var rss = rows.Select(row => row.PeakRssBytes).OfType<long>().ToArray();
        var facts = new SteeringArm(rows.Count, unattributed, excluded,
            Failures: rows.Count(row => row.Outcome != GateStageOutcome.Passed),
            Timeouts: Count(GateStageOutcome.ExecutionTimedOut, GateStageOutcome.AdmissionTimedOut),
            AdmissionRefusals: Count(GateStageOutcome.CapacityRefused, GateStageOutcome.AdmissionTimedOut),
            OomKills: Count(GateStageOutcome.OomKilled), Hangs: Count(GateStageOutcome.ExecutionTimedOut),
            StageReds: Count(GateStageOutcome.Failed),
            RedVerifications: rows.Count(row => row.RunOutcome != nameof(BuildTestGateVerdict.Ok)),
            Passed: Count(GateStageOutcome.Passed), RssMeasured: rss.Length,
            SteeringEvidence.P95(rss), SteeringEvidence.P95(rows.Select(row => row.DurationMs).ToArray()),
            SteeringEvidence.P95(rows.Select(row => row.AdmissionMs).ToArray()), days);
        return new(from, to, facts, rows.Select(row => row.Attempt).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray());
    }

    private SteeringExperimentRecord Revert(Target target, SteeringCaseRecord tested, SteeringExperimentRecord experiment,
        bool verifications)
    {
        var project = target.Project;
        var now = time.GetUtcNow().UtcDateTime;
        var key = RevertPrefix + tested.ConditionKey;
        var record = ledger.Find(target.WorkspaceId, key);
        // Restart recovery owns an intent that the task API has not confirmed yet; never open a second card.
        if (record is { State: SteeringCaseStates.Creating }) return experiment;

        var card = record is { State: SteeringCaseStates.Created } ? FindCard(record, project) : null;
        var lane = record is { State: SteeringCaseStates.Created } ? card?.State ?? TaskStates.Archive : null;
        var delivered = card is
        {
            State: TaskStates.Completed,
            CompletionClaim: { Basis: CompletionClaimBases.IntegratedDelivery, CommitSha: { } sha },
        } && ReviewSubjectStore.IsValidResultSha(sha);
        var head = revisions.Current(project);
        var restoredRevision = delivered ? card!.CompletionClaim!.CommitSha : lane is null ? head : null;
        var restored = restoredRevision is not null && experiment.RevertTarget is { } revertTarget
            && history.SameContent(project, restoredRevision, revertTarget, experiment.TestedPaths) == true;
        var verification = restored && verifications ? RestoredVerification(project, restoredRevision!, experiment) : null;

        var since = experiment.Revert?.AcknowledgedHead ?? experiment.RevertTarget;
        var edits = since is not null && head is not null
            ? history.Edits(project, since, head, experiment.TestedPaths, experiment.TrialRevision)
            : null;
        var postMergeState = postMerge.Read(project.Id);
        var redTip = postMergeState.DevelopState == "red";
        var recovery = redTip
            ? (postMergeState.Incidents ?? []).Where(item => item.ResolvedAtUtc is null).MaxBy(item => item.FirstRedAtUtc)?.RepairCardId
            : null;
        var admitted = head is not null && Admit(target, SteeringPolicy.Create, experiment.TestedPaths, head,
            revisions.Current(project), revertsRequested: RevertsRequested(target.WorkspaceId, tested.ConditionKey, key));

        var decision = MonolithTransitionAdapter.SteeringRevert(new SteeringRevertFacts(admitted,
            RevertTargetKnown: experiment.RevertTarget is not null, HistoryReadable: edits is not null,
            InterveningEdit: edits is { Count: > 0 }, redTip, lane, delivered, restored, verification is not null));

        var prior = experiment.Revert;
        var acknowledged = prior?.AcknowledgedHead is null ? null : prior.InterveningEdits;
        SteeringRevertRecord next;
        switch (decision.Action)
        {
            case SteeringRevertAction.Close:
                logger.LogInformation("steering_experiment_reverted experiment={Experiment} restored={Revision}",
                    experiment.ExperimentId, restoredRevision);
                return experiment with
                {
                    State = SteeringExperimentStates.Reverted, ClosedAtUtc = now,
                    Revert = new(SteeringRevertStates.Restored, decision.Reason, now, key, card?.Id, prior?.InterveningEdits,
                        prior?.AcknowledgedHead, prior?.RecoveryCard, restoredRevision, verification),
                };
            case SteeringRevertAction.Request:
                var refused = CreateRevert(target, tested, experiment, key, head!, now);
                next = new(refused is null ? SteeringRevertStates.Requested : SteeringRevertStates.Held,
                    refused ?? decision.Reason, now, key, refused is null ? CardId(target, key) : null, acknowledged,
                    prior?.AcknowledgedHead);
                break;
            case SteeringRevertAction.Coalesce:
                next = new(SteeringRevertStates.Requested, decision.Reason, now, key, card?.Id, prior?.InterveningEdits,
                    prior?.AcknowledgedHead, prior?.RecoveryCard);
                break;
            default:
                next = new(SteeringRevertStates.Held, decision.Reason, now, key, card?.Id,
                    decision.Reason == SteeringRevertReasons.InterveningEdit ? edits : prior?.InterveningEdits,
                    prior?.AcknowledgedHead, recovery ?? prior?.RecoveryCard, delivered ? restoredRevision : null);
                break;
        }
        if (prior is not null && prior.State == next.State && prior.Reason == next.Reason && prior.CardId == next.CardId
            && prior.RecoveryCard == next.RecoveryCard && prior.RestoredRevision == next.RestoredRevision
            && Commits(prior.InterveningEdits) == Commits(next.InterveningEdits))
            return experiment;
        if (next.State == SteeringRevertStates.Held)
            logger.LogWarning("steering_revert_held experiment={Experiment} reason={Reason}", experiment.ExperimentId, next.Reason);
        return experiment with { Revert = next };
    }

    /// <returns>Null when the revert card exists; otherwise the reason the effect did not happen.</returns>
    private string? CreateRevert(Target target, SteeringCaseRecord tested, SteeringExperimentRecord experiment, string key,
        string head, DateTime now)
    {
        var record = new SteeringCaseRecord(key, target.WorkspaceId, target.Project.Id, target.Scope.Area, CardId(target, key),
            target.Activation.ActivationRevision, "revert-" + SteeringEvidence.Hash(key + "\n" + experiment.ExperimentId)[..24],
            SteeringCaseStates.Creating, now, tested.EvidenceDigest, tested.Sources, tested.Identity, tested.FailureClass,
            experiment.TestedPaths, experiment.RevertTarget!, head, [], Baseline: tested.Baseline, RevertOf: tested.ConditionKey);
        ledger.Put(record);
        if (!Admit(target, SteeringPolicy.Create, record.AllowedPaths, head, revisions.Current(target.Project),
                recordUse: true, revertsRequested: RevertsRequested(target.WorkspaceId, tested.ConditionKey, key)))
        {
            ledger.Put(record with { State = SteeringCaseStates.Refused, Reason = SteeringCardReasons.NotAdmitted });
            return SteeringCardReasons.NotAdmitted;
        }
        return Publish(target, record, null);
    }

    private int RevertsRequested(string workspaceId, string testedKey, string exclude)
        => ledger.Read(workspaceId).Cases.Count(row => row.RevertOf == testedKey && row.ConditionKey != exclude
            && row.State != SteeringCaseStates.Refused);

    /// <summary>
    /// The green verification receipt of the restored revision: the gate passed on that exact revision, or on a
    /// later integration tree that contains it and declares the same tested paths.
    /// </summary>
    private string? RestoredVerification(ProjectRecord project, string restored, SteeringExperimentRecord experiment)
        => PublishedGateEvidenceStore.Read(project.StorageLocation)
            .Where(row => row.Passed && SteeringEvidence.SameProject(project, row.Project)
                && ReviewSubjectStore.IsValidResultSha(row.TreeSha)
                && (string.Equals(row.TreeSha, restored, StringComparison.OrdinalIgnoreCase)
                    || history.Contains(project, row.TreeSha, restored) == true
                    && history.SameContent(project, row.TreeSha, restored, experiment.TestedPaths) == true))
            .MaxBy(row => row.RecordedAtUtc)?.Describe();

    private static string Commits(IReadOnlyList<SteeringInterveningEdit>? edits)
        => edits is null ? "" : string.Join(",", edits.Select(edit => edit.Commit));

    /// <summary>
    /// The Owner's reconciliation of a newer human edit that holds a revert.
    /// <c>keep</c> closes the experiment with the human revision in place;
    /// <c>revert</c> lets the next pass request the revert at the confirmed
    /// head. A later edit holds the revert again.
    /// </summary>
    public async Task<SteeringExperimentRecord> ReconcileInterveningEditAsync(string workspaceId, string experimentId,
        string? resolution, string? head, CancellationToken ct)
    {
        if (resolution is not (ResolutionRevert or ResolutionKeep))
            throw new SecurityOperationException(400, "steering-resolution-invalid", "Use resolution revert or keep.");
        await _reconcile.WaitAsync(ct);
        try
        {
            var record = ledger.Read(workspaceId).Cases.FirstOrDefault(row => row.Experiment?.ExperimentId == experimentId)
                ?? throw new SecurityOperationException(404, "steering-experiment-not-found", "No Steering experiment has this ID.");
            var experiment = record.Experiment!;
            var revert = experiment.Revert;
            var keepApplied = resolution == ResolutionKeep && experiment.State == SteeringExperimentStates.Superseded;
            var revertApplied = resolution == ResolutionRevert && revert?.AcknowledgedHead is not null
                && revert.AcknowledgedHead == head;
            if ((keepApplied || revertApplied) && revert?.AcknowledgedHead == head) return experiment;
            if (experiment.State != SteeringExperimentStates.Reverting
                || revert is not { State: SteeringRevertStates.Held, Reason: SteeringRevertReasons.InterveningEdit })
                throw new SecurityOperationException(409, "steering-no-intervening-edit",
                    "This experiment has no revert held by an intervening edit.");
            if (projects.FindById(record.ProjectId) is not { } project || head is null || revisions.Current(project) != head)
                throw new SecurityOperationException(409, "steering-head-moved",
                    "Read the current integration revision and confirm the reconciliation again.");

            var now = time.GetUtcNow().UtcDateTime;
            var next = resolution == ResolutionKeep
                ? experiment with
                {
                    State = SteeringExperimentStates.Superseded, ClosedAtUtc = now,
                    Revert = revert with { State = SteeringRevertStates.KeptHumanRevision, AtUtc = now, AcknowledgedHead = head },
                }
                : experiment with { Revert = revert with { AtUtc = now, AcknowledgedHead = head } };
            ledger.Put(record with { Experiment = next });
            logger.LogInformation("steering_edit_reconciled experiment={Experiment} resolution={Resolution} head={Head}",
                experimentId, resolution, head);
            return next;
        }
        finally { _reconcile.Release(); }
    }

    private (string Title, IReadOnlyList<string> Criteria, string Brief)? RevertCard(Target target, SteeringCaseRecord record)
    {
        if (ledger.Find(target.WorkspaceId, record.RevertOf!) is not { Experiment: { } experiment }) return null;
        var stage = record.Identity.StageId;
        var outcome = experiment.Outcome;
        var text = new StringBuilder();
        text.AppendLine($"# Steering revert: {stage} experiment {experiment.ExperimentId}");
        text.AppendLine();
        text.AppendLine($"The Steering team member of workspace {target.WorkspaceId} requests the revert of a tested build-data change under " +
            $"GP-D9 B (activation revision {record.ActivationRevision}, occurrence {record.OccurrenceId}). Normal delivery, " +
            "verification and human approval apply.");
        text.AppendLine();
        text.AppendLine("## Why");
        if (outcome is not null)
        {
            text.AppendLine($"- Outcome `{outcome.Verdict}` ({outcome.Reason}) at {outcome.AtUtc:O}" +
                (outcome.Regressions.Count == 0 ? "." : $"; regressions: {string.Join(", ", outcome.Regressions)}."));
            if (experiment.StoppedAtUtc is { } stopped) text.AppendLine($"- The trial stopped immediately at {stopped:O}.");
            foreach (var (name, arm) in new[] { ("Baseline", outcome.Baseline), ("Trial", outcome.Trial) })
                if (arm is not null)
                    text.AppendLine(string.Create(CultureInfo.InvariantCulture,
                        $"- {name} arm {arm.FromUtc:O} to {arm.ToUtc:O}: {arm.Facts.Eligible} eligible attempts, {arm.Facts.Failures} not passed, " +
                        $"{arm.Facts.OomKills} OOM kills, {arm.Facts.Hangs} execution timeouts, {arm.Facts.StageReds} stage reds; " +
                        $"attempts {string.Join(", ", arm.Attempts.Select(id => "`" + id + "`"))}."));
            text.AppendLine($"- Evidence digest `{outcome.EvidenceDigest}`.");
        }
        text.AppendLine();
        text.AppendLine("## Tested change");
        text.AppendLine($"- Card `{experiment.CardId}`, trial revision `{experiment.TrialRevision}`, condition `{record.RevertOf}`.");
        if (experiment.Deployment is { } deployment)
            text.AppendLine($"- Deployment receipt: gate attempt `{deployment.Attempt}` ran `{deployment.StageId}` at `{deployment.Revision}` " +
                $"on {deployment.Host}, {deployment.AtUtc:O}.");
        text.AppendLine();
        text.AppendLine("## Revert target");
        text.AppendLine($"Restore exactly these paths to their content at `{experiment.RevertTarget}`, the last known green declaration " +
            $"({experiment.RevertTargetEvidence}):");
        foreach (var path in record.AllowedPaths) text.AppendLine($"- `{path}`");
        text.AppendLine("Change nothing else. The platform refuses a delivery before review and before integration when any changed, " +
            "deleted or renamed path (both sides) lies outside this list. Do not weaken mandatory verification.");
        text.AppendLine();
        text.AppendLine("## Intervening edits");
        text.AppendLine(experiment.Revert is { AcknowledgedHead: { } head, InterveningEdits: { Count: > 0 } edits }
            ? $"The Owner reconciled these commits at `{head}` and chose the revert: " +
              string.Join(", ", edits.Select(edit => "`" + edit.Commit + "`")) + "."
            : "None since the revert target, apart from the tested change.");
        text.AppendLine();
        text.AppendLine("## Closing condition");
        text.AppendLine("The experiment closes only when this card's integrated revision declares the paths above exactly as the revert " +
            "target does and a green verification receipt covers that revision. If the integration tip is red, the existing red-tip " +
            "recovery owns the line and this card integrates after it.");
        text.AppendLine();
        text.AppendLine($"Admission revision: `{record.BaseRevision}`.");
        return ($"Steering revert: {stage} experiment {experiment.ExperimentId} in {target.Project.DisplayName}",
            [
                "The delivery restores only the listed paths to their content at the revert target revision.",
                "The delivery changes only the allowed paths, including both sides of every rename and every deletion.",
                "Mandatory verification of the restored revision passes.",
            ],
            text.ToString());
    }
}
