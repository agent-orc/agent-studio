using AgentStudio.TaskServer.Contracts.BatchGate;
using AgentStudio.Runner;

namespace AgentStudio.Gates;

public sealed record BatchGateReviewFixWait(string TaskKey, string ReviewAttemptId,
    int Round, int Maximum, IReadOnlyList<string> Aspects);

/// <summary>AGT-3562: a flight cancelled at its lease deadline that has not exited yet.</summary>
public sealed record BatchGateDetachedFlight(string BatchId, string Project,
    DateTimeOffset StartedAtUtc, DateTimeOffset DetachedAtUtc, int DeadlineMinutes, string Reason);

/// <summary>
/// The next observable action for a batch that has not reached a terminal phase.
/// <paramref name="Actor"/> is "planner", "owner" or "none"; an owner action
/// names the cards it acts on in <paramref name="TaskKeys"/>. The due time comes
/// from a stored record, such as a flight claim's stage deadline, or is null.
/// </summary>
public sealed record BatchGateNextAction(string Actor, string Action, DateTimeOffset? DueAtUtc,
    IReadOnlyList<string>? TaskKeys = null);

public static class BatchGateStateSnapshotReader
{
    public static object Read(BatchGateStore store, string project,
        BatchGateFormationOptions settings, int history = 10,
        IReadOnlyDictionary<string, BatchGateCachedRisk>? risks = null,
        PendingIntegrationPushWait? pushWait = null,
        GateSlotUsage? gateSlots = null,
        IReadOnlyList<PendingIntegrationPushWait>? pushWaits = null,
        DateTimeOffset? now = null,
        GateRunLedger? ledger = null,
        IReadOnlyList<BatchGateReviewFixWait>? reviewFixWaits = null,
        GateCapacity? gateCapacity = null,
        IReadOnlyList<BatchGateDetachedFlight>? detachedFlights = null,
        Func<string, bool>? liveFlight = null,
        Func<string, BatchGatePilotService.RecoveryDelay>? recoveryStatus = null,
        BatchLaneIdleSummary? laneIdle = null,
        IReadOnlySet<string>? activeIsolationFlights = null,
        string? leaseDeadlineDeferredBatchId = null,
        IReadOnlyList<BatchGateFallbackWait>? fallbackWaits = null,
        IReadOnlySet<string>? activePerTaskFlights = null,
        BatchGateInvariantReport? invariants = null,
        string? diskPauseReason = null,
        int? configuredGateSlots = null,
        BatchReservationWait? reservationWait = null,
        BatchLaneAdmissionSnapshot? laneAdmission = null,
        bool postMerge = false, Func<BatchGateSubject, bool>? settledMember = null) =>
        Read(new BatchGateReadData(store), project, settings, history, risks, pushWait, gateSlots,
            pushWaits, now, ledger is null ? null : day => ledger.ReadAll(project, day),
            reviewFixWaits, gateCapacity, detachedFlights, liveFlight, recoveryStatus, laneIdle,
            activeIsolationFlights, leaseDeadlineDeferredBatchId, fallbackWaits, activePerTaskFlights,
            invariants, diskPauseReason, configuredGateSlots, reservationWait, laneAdmission,
            postMerge, settledMember);

    internal static object Read(BatchGateReadData store, string project,
        BatchGateFormationOptions settings, int history = 10,
        IReadOnlyDictionary<string, BatchGateCachedRisk>? risks = null,
        PendingIntegrationPushWait? pushWait = null,
        GateSlotUsage? gateSlots = null,
        IReadOnlyList<PendingIntegrationPushWait>? pushWaits = null,
        DateTimeOffset? now = null,
        Func<DateOnly, IReadOnlyList<GateRunLedgerRow>>? readLedgerDay = null,
        IReadOnlyList<BatchGateReviewFixWait>? reviewFixWaits = null,
        GateCapacity? gateCapacity = null,
        IReadOnlyList<BatchGateDetachedFlight>? detachedFlights = null,
        Func<string, bool>? liveFlight = null,
        Func<string, BatchGatePilotService.RecoveryDelay>? recoveryStatus = null,
        BatchLaneIdleSummary? laneIdle = null,
        IReadOnlySet<string>? activeIsolationFlights = null,
        string? leaseDeadlineDeferredBatchId = null,
        IReadOnlyList<BatchGateFallbackWait>? fallbackWaits = null,
        IReadOnlySet<string>? activePerTaskFlights = null,
        BatchGateInvariantReport? invariants = null,
        string? diskPauseReason = null,
        int? configuredGateSlots = null,
        BatchReservationWait? reservationWait = null,
        BatchLaneAdmissionSnapshot? laneAdmission = null,
        bool postMerge = false, Func<BatchGateSubject, bool>? settledMember = null, bool triage = false)
    {
        // AGT-3569: the durable claim on the project's flight slot, live or last ended.
        var flightClaim = store.ReadFlightClaim(project);
        // AGT-3882: what a reserving flight waits for, beside the gate slots in use.
        var flightReservationWait = flightClaim is { End: null, Stage: AgentStudio.OrchestrationDecisions.BatchFlightStage.Reserving }
            && reservationWait is not null
            ? new
            {
                batchId = flightClaim.BatchId,
                reservationWait.ReservingSinceUtc,
                reservationWait.WaitMinutes,
                holder = reservationWait.Holder,
                queuedAhead = reservationWait.QueuedAhead,
                heldBack = reservationWait.HeldBack,
                pendingPushes = reservationWait.PendingPushes,
                gateSlots,
                reservationWait.Reason,
            }
            : null;
        // AGT-3694: what each per-task fallback waits for, so an overdue member
        // never shows only its rule.
        var waits = (fallbackWaits ?? []).GroupBy(wait => wait.ReviewAttemptId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Last(), StringComparer.Ordinal);
        var at = now ?? DateTimeOffset.UtcNow;
        var today = DateOnly.FromDateTime(at.UtcDateTime);
        bool Settled(BatchGateSubject member) => settledMember?.Invoke(member) == true;
        var pending = store.ListPending().Where(item => !Settled(item.Subject) &&
                string.Equals(item.Subject.Project, project, StringComparison.OrdinalIgnoreCase))
            .OrderBy(item => item.Subject.EnqueueSequence).ToArray();
        var preChecks = store.ListPreChecks(project).OrderByDescending(item => item.CompletedAtUtc).ToArray();
        var fallbackCauses = store.ListFallbackCauses(project);
        // AGT-3856: per-card suites refused because a batch gates the card anyway.
        var suiteRefusals = store.ListSuiteRefusals(project);
        var refusalByAttempt = suiteRefusals.GroupBy(item => item.ReviewAttemptId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Last(), StringComparer.Ordinal);
        var allPending = store.ListAllPending();
        var pendingByAttempt = allPending.GroupBy(item => item.ReviewAttemptId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
        var latestCauseByAttempt = fallbackCauses.GroupBy(cause => cause.ReviewAttemptId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Last(), StringComparer.Ordinal);
        // An unreadable newest state is reported under quarantined, not as a
        // readable batch with a phase inferred from an older state row.
        var ledgerManifests = store.ListManifests()
            .Where(item => string.Equals(item.Scope.Project, project, StringComparison.OrdinalIgnoreCase)
                && store.LatestState(item.BatchId).Reason != BatchGateStore.StateUnreadableReason)
            .ToArray();
        var projectManifests = ledgerManifests
            .Where(item => !(store.LatestState(item.BatchId).Phase is
                    (BatchPhase.Abandoned or BatchPhase.Published or BatchPhase.Red)
                    && item.Members.All(Settled)))
            .ToArray();
        var nonterminalManifests = projectManifests.Where(item => StateOf(store, item).Phase
            is not (BatchPhase.Published or BatchPhase.Paused or BatchPhase.Abandoned)).ToArray();
        var relevantManifests = projectManifests.OrderByDescending(item => item.ClosedAtUtc)
            .Take(Math.Clamp(history, 0, 500))
            .Concat(nonterminalManifests)
            .Concat(projectManifests.Where(item => store.ReadPublication(item.BatchId) is { } publication
                && DateOnly.FromDateTime(publication.VerifiedAtUtc.UtcDateTime) == today))
            .DistinctBy(item => item.BatchId).ToArray();
        var relevantKeys = relevantManifests.SelectMany(item => item.Members)
            .Concat(pending.Select(item => item.Subject)).ToArray();
        var relevantChecks = preChecks.Where(check => DateOnly.FromDateTime(check.CompletedAtUtc.UtcDateTime) == today
            || relevantKeys.Any(member => member.TaskKey == check.TaskKey && member.ResultSha == check.ResultSha));
        var gateDays =
            new[] { today, today.AddDays(-1) }
                .Concat(relevantChecks.SelectMany(check => new[] {
                    DateOnly.FromDateTime(check.StartedAtUtc.UtcDateTime),
                    DateOnly.FromDateTime(check.StartedAtUtc.UtcDateTime).AddDays(-1) }))
                .Concat(relevantManifests.SelectMany(manifest => BatchMemberTimelineProjection.Days(
                    manifest.Members.Min(member => member.ReviewCompletedAtUtc),
                    store.ReadPublication(manifest.BatchId)?.VerifiedAtUtc ?? at)));
        var gateRows = readLedgerDay is null ? [] : gateDays.Distinct().SelectMany(readLedgerDay).ToArray();
        var timelineRows = new BatchMemberTimelineProjection.RunRows(gateRows);
        var dailySummary = triage || readLedgerDay is null ? null : GateRunLedger.Summary(store, project, today, readLedgerDay, gateRows);
        var plan = !settings.Enabled
            ? new BatchPlanDecision("disabled", "batch gate disabled", null, [], 0, [])
            : store.LatestPlanDecision(project)
                ?? new BatchPlanDecision(pending.Length == 0 ? "idle" : "wait",
                    pending.Length == 0 ? "no eligible cards" : "awaiting planner tick",
                    null, [], 0, []);
        var pendingKeys = pending.Select(item => item.Subject.TaskKey).ToHashSet(StringComparer.Ordinal);
        plan = plan with
        {
            ProposedMembers = plan.ProposedMembers.Where(pendingKeys.Contains).ToArray(),
            ExcludedMembers = (plan.ExcludedMembers ?? []).Where(item => pendingKeys.Contains(item.TaskKey)).ToArray(),
        };
        if (pending.Length == 0 && plan.Decision == "wait")
            plan = new BatchPlanDecision("idle", "no eligible cards", null, [], 0, [], ExcludedMembers: []);
        if (pushWait is not null)
            plan = plan with { Reason = pushWait.Reason };
        var recoverable = store.ListRecoverableManifests()
            .Where(item => string.Equals(item.Scope.Project, project, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        // AGT-3710: formed batches wait for the project's one flight first in, first out.
        // AGT-3712: the positions come from the flight queue the pilot starts from.
        var formedBatches = recoverable.Where(manifest =>
                store.LatestState(manifest.BatchId).Phase == BatchPhase.Formed)
            .DistinctBy(manifest => manifest.BatchId, StringComparer.Ordinal).ToArray();
        var queuePositions = BatchGateFlightQueue.Positions(store.QueuedSince, formedBatches,
            _ => leaseDeadlineDeferredBatchId, at, _ => settings.MaximumWaitMinutes);
        var flightQueue = formedBatches.OrderBy(manifest => queuePositions[manifest.BatchId]).ToArray();
        var oldestFormed = nonterminalManifests.Where(item => StateOf(store, item).Phase == BatchPhase.Formed)
            .MinBy(manifest => store.QueuedSince(manifest));
        var planDeadlinePassed = plan.CloseAtUtc is { } closeAt && closeAt <= at;
        bool OwnDeadlinePassed(BatchGatePendingRecord item) =>
            item.Subject.ReviewCompletedAtUtc.AddMinutes(settings.DeadlineMinutes) <= at;
        var overduePending = pending.Where(item => (OwnDeadlinePassed(item) || planDeadlinePassed)
            && !plan.ProposedMembers.Contains(item.Subject.TaskKey, StringComparer.Ordinal))
            .ToArray();
        var overdue = overduePending
            .Select(item =>
            {
                var formed = recoverable.FirstOrDefault(manifest => manifest.Members.Any(member =>
                    member.TaskKey == item.Subject.TaskKey
                    && member.RunAttempt == item.Subject.RunAttempt));
                var cause = latestCauseByAttempt.GetValueOrDefault(item.ReviewAttemptId);
                var excludedRule = plan.ExcludedMembers?.FirstOrDefault(excluded =>
                    excluded.TaskKey == item.Subject.TaskKey)?.Rule;
                var reason = formed is not null
                    ? $"batch {formed.BatchId} is {StateOf(store, formed).Phase.ToString().ToLowerInvariant()}"
                        + (queuePositions.TryGetValue(formed.BatchId, out var queued)
                            ? $", flight queue position {queued} of {flightQueue.Length}" : "")
                    : item.Subject.ActivePerTaskGate ? "per-task gate is in progress"
                    : cause is not null ? $"per-task fallback: {cause.Rule}"
                    : excludedRule is not null ? $"excluded by {excludedRule}"
                    : "pending member awaits the next planner tick";
                if (formed is null && waits.TryGetValue(item.ReviewAttemptId, out var wait))
                    reason += $", waits for {wait.Detail}";
                return $"{item.Subject.TaskKey}: {reason}";
            }).ToArray();
        if (overdue.Length > 0)
            plan = plan with
            {
                Decision = plan.Decision == "idle" ? "wait" : plan.Decision,
                Reason = plan.Reason + "; overdue pending: " + string.Join("; ", overdue),
                ProposedMembers = !settings.Enabled ? plan.ProposedMembers : plan.ProposedMembers.Concat(overduePending
                    .Where(item => OwnDeadlinePassed(item)
                        && !(plan.ExcludedMembers?.Any(excluded =>
                            excluded.TaskKey == item.Subject.TaskKey) ?? false)
                        && !item.Subject.ActivePerTaskGate
                        && !recoverable.Any(manifest => manifest.Members.Any(member =>
                            member.TaskKey == item.Subject.TaskKey
                            && member.RunAttempt == item.Subject.RunAttempt))
                        && !latestCauseByAttempt.ContainsKey(item.ReviewAttemptId))
                    .Select(item => item.Subject.TaskKey))
                    .Distinct(StringComparer.Ordinal).ToArray(),
                CloseAtUtc = plan.CloseAtUtc is { } deadline && deadline <= at
                    ? null : plan.CloseAtUtc,
            };
        if (diskPauseReason is not null)
            plan = plan with { Decision = "wait", Reason = diskPauseReason };
        if (postMerge)
            plan = new BatchPlanDecision("disabled",
                "This project integrates post-merge and does not use a batch gate.", null, [], 0, [], ExcludedMembers: []);
        var manifests = projectManifests
            .OrderByDescending(item => item.ClosedAtUtc)
            .Take(Math.Clamp(history, 0, 500))
            .Concat(nonterminalManifests)
            .DistinctBy(item => item.BatchId)
            .OrderByDescending(item => item.ClosedAtUtc).ToArray();
        var moved = ledgerManifests
            .Select(item => StateOf(store, item))
            .Where(state => state.BaseMoveToSha is not null).ToArray();
        var stacked = store.ListManifests()
            .Where(item => string.Equals(item.Scope.Project, project, StringComparison.OrdinalIgnoreCase)
                && item.StackedOnBatchId is not null).ToArray();
        var executions = store.ListExecutions(project);
        var stackedCancelled = stacked.Where(item =>
            StateOf(store, item).Phase == BatchPhase.Abandoned
            && store.ReadPublication(item.BatchId) is null).ToArray();
        var wastedMinutes = stackedCancelled.Sum(item =>
        {
            var facts = executions.Where(fact => fact.BatchId == item.BatchId).ToArray();
            if (facts.Length > 0)
                return facts.Sum(fact => Math.Max(0, (fact.DurationMs is { } ms
                    ? ms : (long)(fact.CompletedAtUtc - fact.StartedAtUtc).TotalMilliseconds) / 60000d));
            var started = store.ListRuns(item.BatchId).FirstOrDefault()?.StartedAtUtc;
            return started is null ? 0 : Math.Max(0,
                (StateOf(store, item).RecordedAtUtc - started.Value).TotalMinutes);
        });
        var baseMoves = moved.GroupBy(state => state.BaseMoveToSha!, StringComparer.OrdinalIgnoreCase)
            .Select(group => new { baseSha = group.Key,
                kept = group.Count(state => state.BaseMoveOutcome == "kept"),
                abandoned = group.Count(state => state.BaseMoveOutcome == "abandoned") })
            .OrderByDescending(group => group.baseSha).ToArray();
        var batches = manifests.Select(manifest =>
        {
            var phase = StateOf(store, manifest);
            var hasLiveFlight = liveFlight?.Invoke(manifest.BatchId) ?? false;
            if (triage && phase.Phase is BatchPhase.Published or BatchPhase.Abandoned)
                return (object)new
                {
                    manifest.BatchId, manifest.ParentBatchId,
                    phase = phase.Phase.ToString().ToLowerInvariant(), liveFlight = hasLiveFlight,
                };
            var claim = flightClaim?.BatchId == manifest.BatchId && flightClaim.End is null
                ? flightClaim : null;
            var phaseRecord = store.PhaseRecord(manifest.BatchId);
            var progressAt = claim is null || claim.StageStartedAtUtc <= phase.RecordedAtUtc
                ? phase.RecordedAtUtc : claim.StageStartedAtUtc;
            var isolationActive = phase.Phase == BatchPhase.Red
                && activeIsolationFlights?.Contains(manifest.BatchId) == true;
            // F13: the members a red batch still holds; they wait on its isolation.
            var held = phase.Phase == BatchPhase.Red
                ? manifest.Members.Where(member => pending.Any(item =>
                    item.Subject.TaskKey == member.TaskKey
                    && item.Subject.RunAttempt == member.RunAttempt))
                    .Select(member => member.TaskKey).ToArray()
                : [];
            var findings = phase.Phase == BatchPhase.Red && manifest.ParentBatchId is null
                ? store.ListIsolationFindings(manifest.Scope.Project)
                    .Where(finding => finding.ParentBatchId == manifest.BatchId).ToArray()
                : [];
            // The pilot tick's own rule: a red parent without a live flight is
            // paused unless every member has a finding and none is held.
            var recovers = phase.Phase == BatchPhase.Red && manifest.ParentBatchId is null
                && MonolithTransitionAdapter.BatchEndInterruptedIsolation(true, isolationActive,
                    held.Length > 0, manifest.Members.All(member => findings.Any(finding =>
                        finding.TaskKey == member.TaskKey && finding.RunAttempt == member.RunAttempt)));
            return new
            {
                manifest.BatchId,
                manifest.ParentBatchId,
                manifest.ReformedFromBatchId,
                manifest.StackedOnBatchId,
                phase = phase.Phase.ToString().ToLowerInvariant(),
                phaseAtUtc = phase.RecordedAtUtc,
                lastProgressAtUtc = progressAt,
                claimAgeMinutes = claim is null ? (double?)null
                    : Math.Max(0, (at - claim.ClaimedAtUtc).TotalMinutes),
                reservationWaitMinutes = claim?.Stage.ToString() == "Reserving"
                    ? Math.Max(0, (at - claim.StageStartedAtUtc).TotalMinutes) : (double?)null,
                reservationWaitsFor = claim is not null && flightReservationWait is not null
                    ? flightReservationWait.Reason : null,
                publicationRecovery = store.ReadPublicationRecovery(manifest.BatchId),
                nextAction = phase.Phase == BatchPhase.Red && claim is null
                    ? RedNextAction(manifest, isolationActive, recovers, findings)
                    : NextAction(phase, claim, recoveryStatus?.Invoke(manifest.BatchId), at),
                liveFlight = hasLiveFlight,
                recoveryStatus = phase.Phase == BatchPhase.Running && !hasLiveFlight
                    ? recoveryStatus?.Invoke(manifest.BatchId) : null,
                phaseReason = phase.Reason,
                isolationActive,
                isolationPending = recovers,
                heldTaskKeys = held.Where(key => !manifest.Members.Any(member => member.TaskKey == key && Settled(member))).ToArray(),
                phaseHistory = store.StateHistory(manifest.BatchId).Select(item => new {
                    phase = item.Phase.ToString().ToLowerInvariant(), reason = item.Reason, atUtc = item.RecordedAtUtc,
                }).ToArray(),
                queuePosition = queuePositions.TryGetValue(manifest.BatchId, out var position)
                    ? position : (int?)null,
                causedByTaskKey = phase.CausedByTaskKey,
                baseMoveToSha = phase.BaseMoveToSha,
                baseMoveOutcome = phase.BaseMoveOutcome,
                successorBatchId = phase.SuccessorBatchId,
                baseMoveMemberReasons = phase.BaseMoveMemberReasons,
                manifest.FormationReason,
                // AGT-3858: a red no isolation child reproduced, and its one same-code re-gate.
                flakySuspect = store.ReadFlakySuspect(project, manifest.BatchId) is { } suspect
                    ? new
                    {
                        suspect.Mark.RedRunId,
                        suspect.Mark.FailedTests,
                        suspect.Mark.MarkedAtUtc,
                        suspect.Active,
                        regate = suspect.Regate,
                    }
                    : null,
                manifest.SameCodeRerunOfRunId,
                exclusions = manifest.Exclusions,
                manifest.BaseSha,
                baseVerdict = store.ReadBaseVerdict(project, manifest.BaseSha,
                    manifest.Scope.GateProfileDigest),
                candidateSha = phase.CandidateSha,
                members = manifest.Members.Select(member => new
                {
                    member.TaskKey,
                    disposition = phaseRecord?.Members.FirstOrDefault(item =>
                        item.TaskKey == member.TaskKey && item.RunAttempt == member.RunAttempt)
                        ?.Disposition.ToString().ToLowerInvariant() ?? "unknown",
                    replay = store.TryReadReplay(manifest.BatchId, member.TaskKey),
                    released = store.ReadPublication(manifest.BatchId) is { } publication
                        && store.TryReadMember(manifest.BatchId, member.TaskKey,
                            publication.BatchRunId) is not null,
                }).ToArray(),
                runs = store.ListRuns(manifest.BatchId).Select(run =>
                {
                    var verdict = store.ReadVerdict(manifest.BatchId, run.BatchRunId);
                    return new
                    {
                        run.BatchRunId, run.Host,
                        outcome = verdict?.Outcome,
                        classification = verdict?.Classification,
                        hang = verdict?.Hang,
                        evidenceAvailable = store.StoredEvidenceFile(run.EvidencePath) is not null,
                        startedAtUtc = (DateTimeOffset?)run.StartedAtUtc,
                        finishedAtUtc = verdict?.CompletedAtUtc,
                    };
                }).ToArray(),
                publication = store.ReadPublication(manifest.BatchId),
            };
        }).ToArray();
        // AGT-3466: why a member left the batch route, by review generation.
        var causes = pending.Select(item => item.Subject.Project)
            .Concat(manifests.Select(manifest => manifest.Scope.Project)).Append(project)
            .Distinct(StringComparer.Ordinal)
            .SelectMany(name => name == project ? fallbackCauses : store.ListFallbackCauses(name)).ToArray();
        var fallbackItems = pending.Select(item => new
            {
                item.Subject.TaskKey,
                item.ReviewAttemptId,
                Cause = latestCauseByAttempt.GetValueOrDefault(item.ReviewAttemptId),
                Ownership = BatchGateOwnershipStore.Read(item.JobFolderPath),
            })
            .Where(item => item.Cause is not null).ToArray();
        // Admission reserves one host slot for a batch. A full suite has no
        // reliable duration bound, so queue position cannot become a clock ETA.
        var perTaskSlotCapacity = Math.Max(0, (configuredGateSlots ?? gateSlots?.Total
            ?? gateCapacity?.Slots ?? 0) - 1);
        DateTimeOffset LastFallbackProgress(string? batchId)
        {
            var group = fallbackItems.Where(item => item.Cause!.BatchId == batchId).ToArray();
            // Resolved members leave pending immediately, but their completed
            // gate still marks progress for the remaining handoff members.
            var causesForBatch = fallbackCauses.Where(cause => cause.BatchId == batchId).ToArray();
            var keys = causesForBatch.Select(cause => cause.TaskKey).ToHashSet(StringComparer.Ordinal);
            var firstCause = causesForBatch.Min(cause => cause.RecordedAtUtc);
            return causesForBatch.Select(cause => cause.RecordedAtUtc)
                .Concat(group.Where(item => activePerTaskFlights?.Contains(item.ReviewAttemptId) == true
                    && item.Ownership?.ReviewAttemptId == item.ReviewAttemptId
                    && item.Ownership.FallbackGateActive)
                    .Select(item => item.Ownership!.FallbackGateStartedAtUtc)
                    .OfType<DateTimeOffset>())
                .Concat(gateRows.Where(row => row.Type == "per-task-fallback"
                    && row.FinishedAtUtc >= firstCause && row.Cards.Any(keys.Contains))
                    .Select(row => row.FinishedAtUtc))
                .Max();
        }
        var perTaskGates = fallbackItems
            .Select((item, index) => new
            {
                item.TaskKey,
                item.ReviewAttemptId,
                position = fallbackItems.Take(index + 1).Count(other =>
                    other.Cause!.BatchId == item.Cause!.BatchId),
                total = fallbackItems.Count(other => other.Cause!.BatchId == item.Cause!.BatchId),
                batchId = item.Cause!.BatchId,
                reason = item.Cause.Event,
                slotCapacity = perTaskSlotCapacity,
                startEstimateUnavailableReason = perTaskSlotCapacity == 0
                    ? "No per-task gate slot is available."
                    : "Full-suite duration is unknown.",
                lastProgressAtUtc = LastFallbackProgress(item.Cause.BatchId),
                running = activePerTaskFlights?.Contains(item.ReviewAttemptId) == true
                    && item.Ownership?.ReviewAttemptId == item.ReviewAttemptId
                    && item.Ownership.FallbackGateActive && item.Ownership.FallbackGateStartedAtUtc is not null,
                host = item.Ownership?.FallbackGateHost,
                startedAtUtc = item.Ownership?.FallbackGateStartedAtUtc,
            }).ToArray();
        var members = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var wait in reviewFixWaits ?? [])
            members[wait.TaskKey] = new { status = "review-fix", batchId = (string?)null,
                phase = (string?)null, position = (int?)null, size = (int?)null,
                reason = $"actionable concern in {string.Join(", ", wait.Aspects)}", reasonDetail =
                    $"Review {wait.ReviewAttemptId} found a behavior gap in {string.Join(", ", wait.Aspects)}. "
                    + $"Fix round {wait.Round} of {wait.Maximum} must finish before batch admission." };
        foreach (var check in preChecks.Where(check => check.Outcome == "red"))
            members.TryAdd(check.TaskKey, new { status = "pre-check-red", batchId = (string?)null,
                phase = (string?)null, position = (int?)null, size = (int?)null,
                preCheck = check,
                timeline = pendingByAttempt.TryGetValue(check.ReviewAttemptId, out var checkedPending)
                    ? BatchMemberTimelineProjection.Build(store, checkedPending.Subject, null,
                        timelineRows, preChecks, fallbackCauses, allPending) : null });
        foreach (var cause in fallbackCauses)
        {
            if (!pendingByAttempt.TryGetValue(cause.ReviewAttemptId, out var origin)) continue;
            members[origin.Subject.TaskKey] = new { status = "fallback", batchId = cause.BatchId,
                phase = (string?)null, position = (int?)null, size = (int?)null,
                reason = cause.Rule, reasonDetail = cause.Event,
                fallbackRule = cause.Rule, fallbackEvent = cause.Event,
                timeline = BatchMemberTimelineProjection.Build(store, origin.Subject, null,
                    timelineRows, preChecks, fallbackCauses, allPending) };
        }
        foreach (var item in pending)
        {
            var cause = causes.LastOrDefault(entry => entry.ReviewAttemptId == item.ReviewAttemptId);
            var wait = waits.GetValueOrDefault(item.ReviewAttemptId);
            var refusal = cause is null ? refusalByAttempt.GetValueOrDefault(item.ReviewAttemptId) : null;
            members[item.Subject.TaskKey] = new { status = cause is null && wait is null ? "pending" : "fallback",
                batchId = cause?.BatchId,
                phase = (string?)null, position = (int?)null, size = (int?)null,
                reason = cause?.Rule ?? (refusal is null ? null : BatchGatePilotService.SuiteRefusedReason),
                reasonDetail = cause?.Event ?? refusal?.Reason,
                fallbackRule = cause?.Rule, fallbackEvent = cause?.Event,
                waitKind = wait?.Kind, waitingFor = wait?.Detail, waitSinceUtc = wait?.SinceUtc,
                engineRunId = wait?.EngineRunId, engineStatus = wait?.EngineStatus,
                preCheck = preChecks.FirstOrDefault(check => check.ResultSha == item.Subject.ResultSha
                    && check.GateProfileDigest == item.Subject.GateProfileDigest),
                timeline = BatchMemberTimelineProjection.Build(store, item.Subject, null,
                    timelineRows, preChecks, fallbackCauses, allPending) };
        }
        foreach (var manifest in manifests.Reverse())
        {
            var phase = StateOf(store, manifest).Phase;
            var publication = store.ReadPublication(manifest.BatchId);
            for (var index = 0; index < manifest.Members.Count; index++)
            {
                var member = manifest.Members[index];
                if (Settled(member)) continue;
                var released = publication is not null && store.TryReadMember(
                    manifest.BatchId, member.TaskKey, publication.BatchRunId) is not null;
                // An ejected member left its batch for the per-task gate; the
                // card names why (AGT-3104).
                var replay = store.TryReadReplay(manifest.BatchId, member.TaskKey);
                if (replay is { Outcome: "conflict" })
                {
                    members.Remove(member.TaskKey);
                    continue;
                }
                var ejected = replay is { Outcome: "unattributable" };
                var fallbackCause = causes.LastOrDefault(entry => entry.TaskKey == member.TaskKey
                    && entry.RunAttempt == member.RunAttempt && entry.RecordedAtUtc >= manifest.ClosedAtUtc);
                var left = phase == BatchPhase.Abandoned
                    || phase == BatchPhase.Paused
                       && StateOf(store, manifest).Reason == "isolation interrupted"
                    || ejected || fallbackCause is not null;
                var baseMoveReason = StateOf(store, manifest)
                    .BaseMoveMemberReasons?.GetValueOrDefault(member.TaskKey);
                var cause = left ? fallbackCause : null;
                // A member of a batch abandoned before its gate that is queued
                // again waits for the next batch; it is no per-task fallback.
                var requeued = left && cause is null && !ejected && pending.Any(item =>
                    item.Subject.TaskKey == member.TaskKey && item.Subject.RunAttempt == member.RunAttempt);
                var wait = left ? (fallbackWaits ?? []).LastOrDefault(item =>
                    item.TaskKey == member.TaskKey && cause?.ReviewAttemptId == item.ReviewAttemptId) : null;
                members[member.TaskKey] = new
                {
                    status = BatchReplayOutcomes.IsDeferred(replay?.Outcome) || requeued ? "pending"
                        : released ? "published"
                        : left ? "fallback"
                        : phase == BatchPhase.Unknown ? "unknown" : "in-batch",
                    batchId = manifest.BatchId,
                    phase = phase.ToString().ToLowerInvariant(),
                    position = (int?)(index + 1),
                    size = (int?)manifest.Members.Count,
                    reason = baseMoveReason ?? (ejected ? replay!.Outcome
                        : replay?.Outcome == BatchReplayOutcomes.SiblingDeferred ? replay.Outcome
                        : requeued ? "requeued" : cause?.Rule),
                    reasonDetail = ejected ? EjectionDetail(replay!)
                        : baseMoveReason is not null ? StateOf(store, manifest).Reason
                        : requeued ? StateOf(store, manifest).Reason : cause?.Event,
                    fallbackRule = cause?.Rule,
                    fallbackEvent = cause?.Event,
                    waitKind = wait?.Kind, waitingFor = wait?.Detail, waitSinceUtc = wait?.SinceUtc,
                    engineRunId = wait?.EngineRunId, engineStatus = wait?.EngineStatus,
                    preCheck = preChecks.FirstOrDefault(check => check.ResultSha == member.ResultSha
                        && check.BaseSha == manifest.BaseSha
                        && check.GateProfileDigest == member.GateProfileDigest),
                    timeline = BatchMemberTimelineProjection.Build(store, member, manifest,
                        timelineRows, preChecks, fallbackCauses, allPending),
                };
            }
        }
        // AGT-3740: a passed review that ran its own build and tests never
        // enters the queue. The state still names the route it took instead.
        foreach (var route in causes.Where(entry => entry.Rule == PerTaskFallbackRules.ReviewRanBuildTests)
                     .GroupBy(entry => entry.TaskKey, StringComparer.Ordinal)
                     .Select(group => group.MaxBy(entry => entry.RecordedAtUtc)!))
            members.TryAdd(route.TaskKey, new { status = "fallback", batchId = (string?)null,
                phase = (string?)null, position = (int?)null, size = (int?)null,
                reason = route.Rule, reasonDetail = route.Event,
                fallbackRule = route.Rule, fallbackEvent = route.Event,
                preCheck = (BatchGatePreCheckVerdict?)null });
        foreach (var member in allPending.Select(item => item.Subject)
                     .Where(member => Settled(member) && !pendingKeys.Contains(member.TaskKey)))
            members.Remove(member.TaskKey);
        var pendingResponse = pending.Select(item =>
        {
            // A card the planner tick has not read yet keeps the lane estimate.
            var cached = risks?.GetValueOrDefault(item.Subject.TaskKey);
            return new
            {
                item.Subject.TaskKey,
                item.ReviewAttemptId,
                item.Subject.ResultSha,
                preCheck = preChecks.FirstOrDefault(check => check.ResultSha == item.Subject.ResultSha
                    && check.GateProfileDigest == item.Subject.GateProfileDigest),
                waitMinutes = Math.Max(0, (at - item.EnqueuedAtUtc).TotalMinutes),
                risk = cached?.Risk ?? (item.Subject.DocumentationOnly ? .08 : .2),
                paths = cached?.Paths ?? [],
                riskAgeMinutes = cached is null
                    ? (double?)null : Math.Max(0, (at - cached.ReadAtUtc).TotalMinutes),
                exclusion = (string?)null,
            };
        }).ToArray();
        var isolationFindings = store.ListIsolationFindings(project)
            .Where(finding => finding.Status != "proven-red"
                || DeterministicIsolationFinding(store, projectManifests, finding))
            .Select(finding => IsolationFinding(store, projectManifests, finding)).ToArray();
        if (triage)
            return new { plan, pending = pendingResponse, batches, members, isolationFindings,
                pushWaits = pushWaits ?? (pushWait is null ? [] : [pushWait]) };
        return new
        {
            diskPauseReason,
            plan,
            pending = pendingResponse,
            batches,
            oldestFormed = oldestFormed is null ? null : new
            {
                oldestFormed.BatchId,
                formedAtUtc = store.QueuedSince(oldestFormed),
                ageMinutes = Math.Max(0, (at - store.QueuedSince(oldestFormed)).TotalMinutes),
            },
            // AGT-3857: time a formed batch waited with no batch gate running, by cause.
            laneIdle,
            perTaskGates,
            flightQueue = flightQueue.Select(manifest => new
            {
                manifest.BatchId,
                position = queuePositions[manifest.BatchId],
                queuedSinceUtc = store.QueuedSince(manifest),
                size = manifest.Members.Count,
                taskKeys = manifest.Members.Select(member => member.TaskKey).ToArray(),
            }).ToArray(),
            stacking = new
            {
                started = stacked.Count(item => store.ListRuns(item.BatchId).Count > 0),
                published = stacked.Count(item => store.ReadPublication(item.BatchId) is not null),
                cancelled = stackedCancelled.Length,
                gateMinutesWasted = wastedMinutes,
            },
            baseMoves,
            baseMoveTotals = new { kept = moved.Count(state => state.BaseMoveOutcome == "kept"),
                abandoned = moved.Count(state => state.BaseMoveOutcome == "abandoned") },
            members,
            ejectRequests = store.ListEjects(project),
            infrastructureRetries = store.ListInfrastructureRetries(project),
            reviewFixWaits = reviewFixWaits ?? [],
            detachedFlights = detachedFlights ?? [],
            flightClaim,
            flightReservationWait,
            fallbackWaits = fallbackWaits ?? [],
            fallbackStalls = store.ListFallbackStalls(project, 20),
            suiteRefusals = suiteRefusals.Reverse().Take(20).ToArray(),
            laneAdmission = laneAdmission is null ? null : new
            {
                laneAdmission.BatchGates,
                laneAdmission.CompanionSuites,
                laneAdmission.Limit,
                // Host-wide: a suite of any project waits for this batch lane.
                laneAdmission.Waiting,
            },
            isolationFindings,
            // AGT-3563: the last invariant check of the pilot tick; null before the first tick.
            invariants = invariants is null ? null : new
            {
                invariants.CheckedAtUtc,
                invariants.Findings,
            },
            pushWait,
            pushWaits = pushWaits ?? (pushWait is null
                ? Array.Empty<PendingIntegrationPushWait>() : [pushWait]),
            gateSlots,
            gateCapacity,
            integrationGateLeaseCapMinutes = BatchIntegrationReservationService.IntegrationGateLeaseCap.TotalMinutes,
            preChecksRun = preChecks.Length,
            preChecksRed = preChecks.Count(check => check.Outcome == "red"),
            preCheckMinutesSaved = preChecks.Sum(check => check.MinutesSaved),
            dailySummary,
            quarantined = Quarantined(store, project),
        };
    }

    private static BatchGateNextAction? NextAction(BatchGateState phase, BatchFlightClaim? claim,
        BatchGatePilotService.RecoveryDelay? recovery, DateTimeOffset at)
    {
        if (phase.Phase is BatchPhase.Published or BatchPhase.Paused or BatchPhase.Abandoned)
            return null;
        // F13: a due time is a stored deadline or absent; "now + 30 s" moved on every read.
        if (claim is not null)
            return new("planner", claim.StageDeadlineUtc <= at ? "Expire overdue flight claim on the next pilot tick"
                : $"Advance or expire {claim.Stage.ToString().ToLowerInvariant()} flight claim",
                claim.StageDeadlineUtc <= at ? null : claim.StageDeadlineUtc);
        if (phase.Phase == BatchPhase.Running && recovery is not null)
            return new("planner", "Recover the running batch or record a terminal reason", recovery.NextRetryAtUtc);
        return new("planner", phase.Phase switch
        {
            BatchPhase.Formed => "Start the formed batch when its flight slot opens, or record a terminal reason",
            BatchPhase.Green or BatchPhase.Publishing => "Publish the verified batch or pause with a reason",
            _ => "Advance the batch or record a terminal reason",
        }, null);
    }

    /// <summary>
    /// F13: the single next step of a red batch, from the facts the pilot tick
    /// acts on. The planner acts while isolation runs or must be ended; the
    /// owner acts on the escalated proven-red cards; otherwise nothing waits.
    /// A red isolation child is a step of its parent, which carries the line.
    /// </summary>
    private static BatchGateNextAction? RedNextAction(BatchGateManifest manifest, bool isolationActive,
        bool recovers, IReadOnlyList<BatchGateIsolationFinding> findings)
    {
        if (manifest.ParentBatchId is not null) return null;
        if (isolationActive)
            return new("planner", "Isolation is testing the members; the planner records each verdict", null);
        if (recovers)
            return new("planner", "No isolation flight is active; on its next tick the planner pauses this"
                + " batch and returns the unresolved members to planning", null);
        var provenRed = manifest.Members.Where(member => findings
                .Where(finding => finding.TaskKey == member.TaskKey && finding.RunAttempt == member.RunAttempt)
                .MaxBy(finding => finding.RecordedAtUtc)?.Status == "proven-red")
            .Select(member => member.TaskKey).ToArray();
        return provenRed.Length > 0
            ? new("owner", "Triage the proven-red members on their cards", null, provenRed)
            : new("none", "Isolation is complete; this batch holds no cards", null);
    }

    /// <summary>
    /// The project's quarantined batch records, read after the route's own
    /// reads so it lists what they met. A record whose project cannot be read
    /// may belong to any project, so every project lists it.
    /// </summary>
    private static object[] Quarantined(BatchGateReadData store, string project)
        => store.ListQuarantined()
            .Where(record => record.Project is null
                || string.Equals(record.Project, project, StringComparison.OrdinalIgnoreCase))
            .Select(record => (object)new
            {
                record.BatchId, record.Project, record.Kind, record.File, record.Error,
                record.DetectedAtUtc, record.NextStep,
            }).ToArray();

    /// <summary>
    /// A manifest the snapshot reads between the manifest write and its first
    /// phase record is formed; the next tick writes that record (AGT-3563).
    /// </summary>
    private static BatchGateState StateOf(BatchGateReadData store, BatchGateManifest manifest)
        => store.HasState(manifest.BatchId) ? store.LatestState(manifest.BatchId)
            : new BatchGateState(manifest.BatchId, manifest.MembershipDigest, BatchPhase.Formed,
                null, 0, manifest.ClosedAtUtc);

    /// <summary>
    /// AGT-3577: a finding with the run that proved it. A proven-red finding
    /// also carries that run's failed tests with their error excerpts and
    /// whether its evidence file can be opened.
    /// </summary>
    private static object IsolationFinding(BatchGateReadData store,
        IReadOnlyList<BatchGateManifest> manifests, BatchGateIsolationFinding finding)
    {
        var proving = finding.Status == "proven-red" ? ProvingRun(store, manifests, finding) : null;
        var batchId = finding.ProvingBatchId ?? proving?.BatchId;
        var runId = finding.ProvingRunId ?? proving?.RunId;
        var failures = finding.Status == "proven-red" && batchId is not null && runId is not null
            ? store.RunFailures(finding.Project, batchId, runId)
                .DistinctBy(failure => failure.TestName, StringComparer.Ordinal)
                .Select(failure => new { failure.TestName, failure.ErrorExcerpt }).ToArray()
            : [];
        return new
        {
            finding.Project, finding.ParentBatchId, finding.TaskKey, finding.RunAttempt,
            finding.ResultSha, finding.BaseSha, finding.Status, finding.EvidencePath,
            finding.RecordedAtUtc,
            provingBatchId = batchId,
            provingRunId = runId,
            failures,
            evidenceAvailable = finding.Status == "proven-red"
                && store.StoredEvidenceFile(finding.EvidencePath) is not null,
        };
    }

    private static bool DeterministicIsolationFinding(BatchGateReadData store,
        IReadOnlyList<BatchGateManifest> manifests, BatchGateIsolationFinding finding)
    {
        var proving = ProvingRun(store, manifests, finding);
        var batchId = finding.ProvingBatchId ?? proving?.BatchId;
        var runId = finding.ProvingRunId ?? proving?.RunId;
        return batchId is not null && runId is not null
            && store.ReadVerdict(batchId, runId)?.Classification == "DeterministicSuiteRed";
    }

    // Findings written before AGT-3577 name only the evidence path: the proving
    // run is the last run of a red child holding the member with that evidence.
    private static (string BatchId, string RunId)? ProvingRun(BatchGateReadData store,
        IReadOnlyList<BatchGateManifest> manifests, BatchGateIsolationFinding finding)
    {
        if (finding.ProvingBatchId is not null && finding.ProvingRunId is not null) return null;
        foreach (var child in manifests.Where(manifest => manifest.ParentBatchId == finding.ParentBatchId
                     && manifest.Members.Any(member => member.TaskKey == finding.TaskKey)))
        {
            var run = store.ListRuns(child.BatchId).LastOrDefault();
            if (run is not null && string.Equals(store.ReadVerdict(child.BatchId, run.BatchRunId)?.EvidencePath,
                    finding.EvidencePath, StringComparison.Ordinal))
                return (child.BatchId, run.BatchRunId);
        }
        return null;
    }

    private static string? EjectionDetail(BatchGateReplayRecord replay)
        => replay.Reason
           ?? (replay.ConflictedFiles.Count > 0
               ? "Conflicts with the candidate in " + string.Join(", ", replay.ConflictedFiles.Take(5))
               : null);
}
