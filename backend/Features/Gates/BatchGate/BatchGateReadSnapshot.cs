using AgentStudio.OrchestrationDecisions;
using AgentStudio.Runner;
using AgentStudio.TaskServer.Contracts.BatchGate;

namespace AgentStudio.Gates;

/// <summary>
/// Parsed records shared by a cached route's projections. Capture all project history because
/// settlement can change which batches fill a history window independently of gate writes.
/// </summary>
internal sealed class BatchGateReadSnapshot : IBatchGateStateRecords
{
    private sealed record BatchRecords(BatchGateState Latest, bool HasState, bool PhaseReadable, BatchPhaseRecord? Phase,
        BatchGateCapturedRecord<BatchGatePublication> Publication,
        BatchGateCapturedRecord<BatchPublicationRecovery> Recovery,
        BatchGateCapturedRecord<BatchFlakySuspectView> FlakySuspect,
        IReadOnlyList<BatchGateState> History, IReadOnlyList<BatchGateRunRecord> Runs);

    private readonly IReadOnlyList<BatchGateManifest> _manifests;
    private readonly IReadOnlyList<BatchGateManifest> _recoverable;
    private readonly Dictionary<string, BatchGateManifest> _byId;
    private readonly Dictionary<string, BatchRecords> _batches = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string?> _outcomes = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Batch, string Run), BatchGateCapturedRecord<BatchGateRunVerdict>> _verdicts = new();
    private readonly Dictionary<(string Batch, string Task), BatchGateCapturedRecord<BatchGateReplayRecord>> _replays = new();
    private readonly Dictionary<(string Batch, string Task, string Run), BatchGateCapturedRecord<BatchGateMemberRecord>> _releases = new();
    private readonly Dictionary<(string Sha, string Digest), BatchGateCapturedRecord<BatchGateBaseVerdict>> _baseVerdicts = new();
    private readonly Dictionary<string, IReadOnlyList<BatchGateFallbackCause>> _fallbackCauses = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IReadOnlyList<BatchGateIsolationFinding>> _findings = new(StringComparer.Ordinal);
    private readonly BatchGateStore _store;
    private readonly Dictionary<(string Project, string Batch, string Run), IReadOnlyList<BatchGateExecutionFact>> _provingRuns = new();
    private readonly IReadOnlyList<BatchGatePendingRecord> _pending;
    private readonly IReadOnlyList<BatchGatePendingRecord> _allPending;
    private readonly BatchGateCapturedRecord<BatchPlanDecision> _plan;
    private readonly IReadOnlyList<BatchGatePreCheckVerdict> _preChecks;
    private readonly IReadOnlyList<BatchGateSuiteRefusal> _suiteRefusals;
    private readonly IReadOnlyList<BatchGateExecutionFact> _executions;
    private readonly IReadOnlyList<BatchGateFallbackSuiteFact> _fallbackSuites;
    private readonly IReadOnlyList<BatchGateEjectRequest> _ejects;
    private readonly IReadOnlyList<BatchGateInfrastructureRetry> _retries;
    private readonly IReadOnlyList<BatchGateFallbackStall> _fallbackStalls;
    private readonly IReadOnlyList<BatchGateQuarantinedRecord> _quarantined;
    private readonly IReadOnlyDictionary<DateOnly, BatchGateCapturedRecord<IReadOnlyList<GateRunLedgerRow>>>? _ledgerDays;
    private readonly IReadOnlyList<BatchLaneIdleInterval> _laneIdle;
    private readonly BatchLaneIdleInterval? _openLaneIdle;
    private readonly BatchFlightClaim? _claim;
    public GateQueueStallEvent? OpenQueueStall { get; }
    public IReadOnlyList<GateQueueStallEvent> QueueStalls { get; } = [];

    public BatchGateReadSnapshot(BatchGateStore store, GateRunLedger? ledger, string project, bool triage)
    {
        bool InProject(string name) => string.Equals(name, project, StringComparison.OrdinalIgnoreCase);

        _store = store;
        _allPending = store.ListAllPending();
        foreach (var item in _allPending) _outcomes[item.ReviewAttemptId] = store.ReadPendingOutcome(item.ReviewAttemptId);
        _pending = store.ListPending().Where(item => InProject(item.Subject.Project)).ToArray();
        _manifests = store.ListManifests().Where(batch => InProject(batch.Scope.Project)).ToArray();
        _byId = _manifests.DistinctBy(batch => batch.BatchId).ToDictionary(batch => batch.BatchId, StringComparer.Ordinal);
        _claim = store.ReadFlightClaim(project);
        if (_claim is not null) CaptureManifest(store, _claim.BatchId);
        foreach (var batch in _manifests.DistinctBy(batch => batch.BatchId))
        {
            var latest = store.LatestState(batch.BatchId);
            var phaseReadable = store.TryReadPhaseRecord(batch.BatchId, out var phase);
            var hasState = store.HasState(batch.BatchId);
            var publication = BatchGateCapturedRecord<BatchGatePublication>.Read(() => store.ReadPublication(batch.BatchId));
            var runs = store.ListRuns(batch.BatchId);
            var history = latest.Reason == BatchGateStore.StateUnreadableReason ? [] : store.StateHistory(batch.BatchId);
            _batches.Add(batch.BatchId, new BatchRecords(latest, hasState, phaseReadable, phase, publication,
                BatchGateCapturedRecord<BatchPublicationRecovery>.Read(() => store.ReadPublicationRecovery(batch.BatchId)),
                BatchGateCapturedRecord<BatchFlakySuspectView>.Read(() => store.ReadFlakySuspect(project, batch.BatchId)),
                history, runs));
            foreach (var run in runs)
                _verdicts[(batch.BatchId, run.BatchRunId)] =
                    BatchGateCapturedRecord<BatchGateRunVerdict>.Read(() => store.ReadVerdict(batch.BatchId, run.BatchRunId));
            if (latest.Reason == BatchGateStore.StateUnreadableReason) continue;
            foreach (var member in batch.Members)
            {
                _replays[(batch.BatchId, member.TaskKey)] =
                    BatchGateCapturedRecord<BatchGateReplayRecord>.Read(() => store.TryReadReplay(batch.BatchId, member.TaskKey));
                if (publication.Value is { } published)
                    _releases[(batch.BatchId, member.TaskKey, published.BatchRunId)] =
                        BatchGateCapturedRecord<BatchGateMemberRecord>.Read(() =>
                            store.TryReadMember(batch.BatchId, member.TaskKey, published.BatchRunId));
            }
            var verdictKey = (batch.BaseSha, batch.Scope.GateProfileDigest);
            if (!_baseVerdicts.ContainsKey(verdictKey))
                _baseVerdicts.Add(verdictKey, BatchGateCapturedRecord<BatchGateBaseVerdict>.Read(() =>
                    store.ReadBaseVerdict(project, verdictKey.BaseSha, verdictKey.GateProfileDigest)));
            if ((hasState ? latest.Phase : BatchPhase.Formed) == BatchPhase.Formed)
            {
                var previous = batch.ReformedFromBatchId;
                for (var hops = 0; previous is not null && hops < 32; hops++)
                    previous = CaptureManifest(store, previous)?.ReformedFromBatchId;
            }
        }
        // Keep the store's recovery predicate and missing-state diagnostics.
        _recoverable = _manifests.Where(batch => store.IsRecoverable(batch, _batches[batch.BatchId].Latest)).ToArray();
        var projectSpellings = _manifests.Select(batch => batch.Scope.Project)
            .Concat(_pending.Select(item => item.Subject.Project)).Append(project).Distinct(StringComparer.Ordinal);
        foreach (var name in projectSpellings)
        {
            _fallbackCauses.Add(name, store.ListFallbackCauses(name));
            _findings.Add(name, store.ListIsolationFindings(name));
        }
        foreach (var finding in _findings[project].Where(finding => finding.Status == "proven-red"))
            CaptureFinding(store, finding);

        _plan = BatchGateCapturedRecord<BatchPlanDecision>.Read(() => store.LatestPlanDecision(project));
        _preChecks = store.ListPreChecks(project);
        _suiteRefusals = store.ListSuiteRefusals(project);
        _executions = store.ListExecutions(project);
        _fallbackSuites = store.ListFallbackSuites(project);
        _ejects = store.ListEjects(project);
        _retries = store.ListInfrastructureRetries(project);
        _fallbackStalls = store.ListFallbackStalls(project, 20);
        _quarantined = store.ListQuarantined();
        _ledgerDays = ledger?.CaptureDays(project);
        _laneIdle = store.ListLaneIdle(project, DateTimeOffset.MinValue);
        _openLaneIdle = store.ReadOpenLaneIdle(project);
        if (triage)
        {
            OpenQueueStall = store.ReadQueueStallEpisode(project)?.Latest;
            QueueStalls = store.ListQueueStalls(project, 10);
        }
    }

    private BatchGateManifest? CaptureManifest(BatchGateStore store, string id)
    {
        if (_byId.TryGetValue(id, out var manifest)) return manifest;
        try
        {
            manifest = store.ReadManifest(id);
            _byId.Add(id, manifest);
            return manifest;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException
            or System.Text.Json.JsonException or UnauthorizedAccessException)
        {
            AgentStudio.Shared.SilentCatch.Note(ex, "Batch state references an unreadable manifest");
            return null;
        }
    }

    private void CaptureFinding(BatchGateStore store, BatchGateIsolationFinding finding)
    {
        if (finding.ProvingBatchId is { } batch && finding.ProvingRunId is { } run)
        {
            CaptureProvingRun(store, finding.Project, batch, run);
            return;
        }

        // Old findings only had the evidence path. Capture each matching candidate since
        // a separately settled member can change which child is visible to the projection.
        foreach (var child in _manifests.Where(manifest => manifest.ParentBatchId == finding.ParentBatchId
                     && manifest.Members.Any(member => member.TaskKey == finding.TaskKey)))
        {
            var last = ListRuns(child.BatchId).LastOrDefault();
            if (last is not null && _verdicts.GetValueOrDefault((child.BatchId, last.BatchRunId)).Value?.EvidencePath
                == finding.EvidencePath)
                CaptureProvingRun(store, finding.Project, finding.ProvingBatchId ?? child.BatchId,
                    finding.ProvingRunId ?? last.BatchRunId);
        }
    }

    private void CaptureProvingRun(BatchGateStore store, string project, string batch, string run)
    {
        if (!_verdicts.TryGetValue((batch, run), out var verdict))
            _verdicts[(batch, run)] = verdict =
                BatchGateCapturedRecord<BatchGateRunVerdict>.Read(() => store.ReadVerdict(batch, run));
        var key = (project, batch, run);
        if (verdict.Value?.Classification == "DeterministicSuiteRed" && !_provingRuns.ContainsKey(key))
            _provingRuns.Add(key, store.CaptureFailureExecutions(project, batch, run));
    }

    public BatchFlightClaim? LiveFlight(DateTimeOffset now)
        => _claim is not null && MonolithTransitionAdapter.BatchFlightClaimLive(_claim.Facts(now)) ? _claim : null;

    public BatchGateManifest? ClaimManifest => _claim is null ? null : _byId.GetValueOrDefault(_claim.BatchId);

    public BatchLaneIdleSummary LaneIdle(string owner, DateTimeOffset now)
        => BatchLaneIdleSummary.From(_laneIdle.Where(interval =>
            (interval.EndedAtUtc ?? interval.LastObservedAtUtc) >= now - TimeSpan.FromDays(7)).ToArray(),
            _openLaneIdle, owner, now);

    public IReadOnlyList<GateRunLedgerRow> LedgerRows(DateOnly day)
        => _ledgerDays?.GetValueOrDefault(day).Get() ?? [];

    public IReadOnlyList<BatchGatePendingRecord> ListPending() => _pending;
    public IReadOnlyList<BatchGatePendingRecord> ListAllPending() => _allPending;
    public string? ReadPendingOutcome(string reviewAttemptId) => _outcomes.GetValueOrDefault(reviewAttemptId);
    public IReadOnlyList<BatchGateManifest> ListManifests() => _manifests;
    public IReadOnlyList<BatchGateManifest> ListRecoverableManifests() => _recoverable;
    public BatchGateManifest ReadManifest(string batchId) => _byId.TryGetValue(batchId, out var manifest)
        ? manifest : throw new FileNotFoundException("Batch manifest is unavailable.", batchId);
    public BatchGateState LatestState(string batchId) => _batches[batchId].Latest;
    public bool HasState(string batchId) => _batches[batchId].HasState;
    public bool TryReadPhaseRecord(string batchId, out BatchPhaseRecord? record)
    {
        var batch = _batches[batchId];
        record = batch.Phase;
        return batch.PhaseReadable;
    }
    public IReadOnlyList<BatchGateState> StateHistory(string batchId) => _batches[batchId].History;
    public IReadOnlyList<BatchGateRunRecord> ListRuns(string batchId) => _batches[batchId].Runs;
    public BatchGateRunVerdict? ReadVerdict(string batchId, string runId) => _verdicts.GetValueOrDefault((batchId, runId)).Get();
    public BatchGatePublication? ReadPublication(string batchId) => _batches[batchId].Publication.Get();
    public BatchPublicationRecovery? ReadPublicationRecovery(string batchId) => _batches[batchId].Recovery.Get();
    public BatchGateReplayRecord? TryReadReplay(string batchId, string taskKey)
        => _replays.GetValueOrDefault((batchId, taskKey)).Get();
    public BatchGateMemberRecord? TryReadMember(string batchId, string taskKey, string runId)
        => _releases.GetValueOrDefault((batchId, taskKey, runId)).Get();
    public BatchGateBaseVerdict? ReadBaseVerdict(string project, string sha, string digest)
        => _baseVerdicts.GetValueOrDefault((sha, digest)).Get();
    public BatchFlightClaim? ReadFlightClaim(string project) => _claim;
    public BatchPlanDecision? LatestPlanDecision(string project) => _plan.Get();
    public BatchFlakySuspectView? ReadFlakySuspect(string project, string batchId) => _batches[batchId].FlakySuspect.Get();
    public IReadOnlyList<BatchGatePreCheckVerdict> ListPreChecks(string project) => _preChecks;
    public IReadOnlyList<BatchGateFallbackCause> ListFallbackCauses(string project) => _fallbackCauses[project];
    public IReadOnlyList<BatchGateSuiteRefusal> ListSuiteRefusals(string project) => _suiteRefusals;
    public IReadOnlyList<BatchGateExecutionFact> ListExecutions(string project) => _executions;
    public IReadOnlyList<BatchGateFallbackSuiteFact> ListFallbackSuites(string project) => _fallbackSuites;
    public IReadOnlyList<BatchGateIsolationFinding> ListIsolationFindings(string project) => _findings[project];
    public IReadOnlyList<BatchGateEjectRequest> ListEjects(string project) => _ejects;
    public IReadOnlyList<BatchGateInfrastructureRetry> ListInfrastructureRetries(string project) => _retries;
    public IReadOnlyList<BatchGateFallbackStall> ListFallbackStalls(string project, int take)
        => _fallbackStalls.Count <= take ? _fallbackStalls : _fallbackStalls.TakeLast(take).ToArray();
    public IReadOnlyList<BatchGateQuarantinedRecord> ListQuarantined() => _quarantined;
    public IReadOnlyList<BatchTestFailure> RunFailures(string project, string batchId, string batchRunId)
        => _provingRuns.TryGetValue((project, batchId, batchRunId), out var executions)
            ? _store.ReadCapturedFailures(executions) : [];
    public string? StoredEvidenceFile(string evidencePath)
        => _store.StoredEvidenceFile(evidencePath);
}
