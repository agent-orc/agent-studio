using System.Runtime.ExceptionServices;
using AgentStudio.TaskServer.Contracts.BatchGate;

namespace AgentStudio.Gates;

/// <summary>
/// Parsed store facts used by the state and triage projections. The renderer
/// can also read through to the store for callers outside the endpoint cache.
/// </summary>
internal sealed class BatchGateReadData
{
    private readonly Dictionary<(string Method, object? Arguments), object?>? _facts;
    private BatchGateStore? _store;

    internal BatchGateReadData(BatchGateStore store, bool capture = false)
    {
        _store = store;
        if (capture) _facts = new();
    }

    private T Read<T>(string method, object? arguments, Func<BatchGateStore, T> read)
    {
        if (_facts is null)
        {
            _store!.RecordEndpointRead();
            return read(_store);
        }
        var key = (method, arguments);
        if (!_facts.TryGetValue(key, out var fact))
        {
            var store = _store ?? throw new InvalidOperationException($"Missing batch gate read fact {method}.");
            store.RecordEndpointRead();
            try { fact = read(store); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                or System.Text.Json.JsonException or InvalidDataException)
            {
                fact = ExceptionDispatchInfo.Capture(ex);
            }
            _facts.Add(key, fact);
        }
        if (fact is ExceptionDispatchInfo failure) failure.Throw();
        return (T)fact!;
    }

    internal void CaptureProject(string project, bool triage)
    {
        var pending = ListPending();
        foreach (var item in ListAllPending()) ReadPendingOutcome(item.ReviewAttemptId);
        foreach (var name in pending.Select(item => item.Subject.Project)
                     .Where(name => string.Equals(name, project, StringComparison.OrdinalIgnoreCase))
                     .Append(project).Distinct(StringComparer.Ordinal))
            ListFallbackCauses(name);
        ListPreChecks(project);
        ListSuiteRefusals(project);
        var findings = ListIsolationFindings(project);
        foreach (var finding in findings.Where(finding => finding.Status == "proven-red"))
        {
            StoredEvidenceFile(finding.EvidencePath);
            if (finding.ProvingBatchId is { } batch && finding.ProvingRunId is { } run)
            {
                ReadVerdict(batch, run);
                RunFailures(finding.Project, batch, run);
            }
        }
        foreach (var manifest in ListManifests().Where(manifest =>
                     string.Equals(manifest.Scope.Project, project, StringComparison.OrdinalIgnoreCase)))
        {
            var id = manifest.BatchId;
            var state = LatestState(id);
            var publication = ReadPublication(id);
            var hasState = HasState(id);
            var runs = ListRuns(id);
            foreach (var run in runs) ReadVerdict(id, run.BatchRunId);
            if (state.Reason == BatchGateStore.StateUnreadableReason) continue;
            if (state.Phase == BatchPhase.Formed || !hasState) QueuedSince(manifest);
            ListFallbackCauses(manifest.Scope.Project);
            PhaseRecord(id);
            StateHistory(id);
            ReadPublicationRecovery(id);
            ReadBaseVerdict(project, manifest.BaseSha, manifest.Scope.GateProfileDigest);
            ReadFlakySuspect(project, id);
            foreach (var run in runs) StoredEvidenceFile(run.EvidencePath);
            if (manifest.ParentBatchId is not null && runs.LastOrDefault() is { } lastRun)
                foreach (var finding in findings.Where(finding => finding.Status == "proven-red"
                             && finding.ParentBatchId == manifest.ParentBatchId
                             && (finding.ProvingBatchId is null || finding.ProvingRunId is null)
                             && manifest.Members.Any(member => member.TaskKey == finding.TaskKey)
                             && string.Equals(ReadVerdict(id, lastRun.BatchRunId)?.EvidencePath,
                                 finding.EvidencePath, StringComparison.Ordinal)))
                {
                    var batch = finding.ProvingBatchId ?? id;
                    var run = finding.ProvingRunId ?? lastRun.BatchRunId;
                    ReadVerdict(batch, run);
                    RunFailures(finding.Project, batch, run);
                }
            foreach (var member in manifest.Members)
            {
                TryReadReplay(id, member.TaskKey);
                if (publication is not null) TryReadMember(id, member.TaskKey, publication.BatchRunId);
            }
        }
        ListRecoverableManifests();
        ListExecutions(project);
        ListFallbackSuites(project);
        LatestPlanDecision(project);
        ListEjects(project);
        ListInfrastructureRetries(project);
        ListFallbackStalls(project, 20);
        ReadFlightClaim(project);
        ListFlightClaims();
        LaneIdleIntervals(project);
        ReadOpenLaneIdle(project);
        if (triage)
        {
            ReadQueueStallEpisode(project);
            ListQueueStalls(project, BatchGatePilotService.RecentQueueStalls);
            ListFallbackStalls(project, BatchGatePilotService.RecentQueueStalls);
        }
        ListQuarantined();
    }

    internal void Seal() => _store = null;

    internal BatchPhaseRecord? PhaseRecord(string batchId)
        => Read(nameof(PhaseRecord), batchId, store =>
        {
            store.TryReadPhaseRecord(batchId, out var record);
            return record;
        });

    internal DateTimeOffset QueuedSince(BatchGateManifest manifest)
        => Read(nameof(QueuedSince), manifest.BatchId, store => BatchGateFlightQueue.QueuedSince(store, manifest));

    internal IReadOnlyList<BatchLaneIdleInterval> LaneIdleIntervals(string project)
        => Read(nameof(LaneIdleIntervals), project, store => store.ListLaneIdle(project, DateTimeOffset.MinValue));

    internal BatchFlightClaim? LiveFlightClaim(string project, DateTimeOffset at)
        => ReadFlightClaim(project) is { } claim
            && MonolithTransitionAdapter.BatchFlightClaimLive(claim.Facts(at)) ? claim : null;

    internal BatchFlightClaim? ReadFlightClaim(string project)
        => Read(nameof(ReadFlightClaim), project, store => store.ReadFlightClaim(project));

    internal IReadOnlyList<BatchGatePendingRecord> ListPending()
        => Read(nameof(ListPending), null, store => store.ListPending());

    internal IReadOnlyList<BatchGatePendingRecord> ListAllPending()
        => Read(nameof(ListAllPending), null, store => store.ListAllPending());

    internal IReadOnlyList<BatchGatePreCheckVerdict> ListPreChecks(string project)
        => Read(nameof(ListPreChecks), project, store => store.ListPreChecks(project));

    internal IReadOnlyList<BatchGateFallbackCause> ListFallbackCauses(string project)
        => Read(nameof(ListFallbackCauses), project, store => store.ListFallbackCauses(project));

    internal IReadOnlyList<BatchGateSuiteRefusal> ListSuiteRefusals(string project)
        => Read(nameof(ListSuiteRefusals), project, store => store.ListSuiteRefusals(project));

    internal IReadOnlyList<BatchGateManifest> ListManifests()
        => Read(nameof(ListManifests), null, store => store.ListManifests());

    internal IReadOnlyList<BatchGateManifest> ListRecoverableManifests()
        => Read(nameof(ListRecoverableManifests), null, store => store.ListRecoverableManifests());

    internal BatchGateState LatestState(string batchId)
        => Read(nameof(LatestState), batchId, store => store.LatestState(batchId));

    internal bool HasState(string batchId)
        => Read(nameof(HasState), batchId, store => store.HasState(batchId));

    internal BatchGatePublication? ReadPublication(string batchId)
        => Read(nameof(ReadPublication), batchId, store => store.ReadPublication(batchId));

    internal BatchPlanDecision? LatestPlanDecision(string project)
        => Read(nameof(LatestPlanDecision), project, store => store.LatestPlanDecision(project));

    internal IReadOnlyList<BatchGateExecutionFact> ListExecutions(string project)
        => Read(nameof(ListExecutions), project, store => store.ListExecutions(project));

    internal IReadOnlyList<BatchGateFallbackSuiteFact> ListFallbackSuites(string project)
        => Read(nameof(ListFallbackSuites), project, store => store.ListFallbackSuites(project));

    internal IReadOnlyList<BatchGateRunRecord> ListRuns(string batchId)
        => Read(nameof(ListRuns), batchId, store => store.ListRuns(batchId));

    internal IReadOnlyList<BatchGateIsolationFinding> ListIsolationFindings(string project)
        => Read(nameof(ListIsolationFindings), project, store => store.ListIsolationFindings(project));

    internal BatchPublicationRecovery? ReadPublicationRecovery(string batchId)
        => Read(nameof(ReadPublicationRecovery), batchId, store => store.ReadPublicationRecovery(batchId));

    internal IReadOnlyList<BatchGateState> StateHistory(string batchId)
        => Read(nameof(StateHistory), batchId, store => store.StateHistory(batchId));

    internal BatchFlakySuspectView? ReadFlakySuspect(string project, string batchId)
        => Read(nameof(ReadFlakySuspect), (project, batchId), store => store.ReadFlakySuspect(project, batchId));

    internal BatchGateBaseVerdict? ReadBaseVerdict(string project, string sha, string digest)
        => Read(nameof(ReadBaseVerdict), (project, sha, digest), store => store.ReadBaseVerdict(project, sha, digest));

    internal BatchGateReplayRecord? TryReadReplay(string batchId, string taskKey)
        => Read(nameof(TryReadReplay), (batchId, taskKey), store => store.TryReadReplay(batchId, taskKey));

    internal BatchGateMemberRecord? TryReadMember(string batchId, string taskKey, string runId)
        => Read(nameof(TryReadMember), (batchId, taskKey, runId), store => store.TryReadMember(batchId, taskKey, runId));

    internal BatchGateRunVerdict? ReadVerdict(string batchId, string runId)
        => Read(nameof(ReadVerdict), (batchId, runId), store => store.ReadVerdict(batchId, runId));

    internal string? StoredEvidenceFile(string evidencePath)
        => Read(nameof(StoredEvidenceFile), evidencePath, store => store.StoredEvidenceFile(evidencePath));

    internal IReadOnlyList<BatchGateEjectRequest> ListEjects(string project)
        => Read(nameof(ListEjects), project, store => store.ListEjects(project));

    internal IReadOnlyList<BatchGateInfrastructureRetry> ListInfrastructureRetries(string project)
        => Read(nameof(ListInfrastructureRetries), project, store => store.ListInfrastructureRetries(project));

    internal IReadOnlyList<BatchGateFallbackStall> ListFallbackStalls(string project, int take)
        => Read(nameof(ListFallbackStalls), (project, take), store => store.ListFallbackStalls(project, take));

    internal GateQueueStallEpisode? ReadQueueStallEpisode(string project)
        => Read(nameof(ReadQueueStallEpisode), project, store => store.ReadQueueStallEpisode(project));

    internal IReadOnlyList<GateQueueStallEvent> ListQueueStalls(string project, int take)
        => Read(nameof(ListQueueStalls), (project, take), store => store.ListQueueStalls(project, take));

    internal IReadOnlyList<BatchGateQuarantinedRecord> ListQuarantined()
        => Read(nameof(ListQuarantined), null, store => store.ListQuarantined());

    internal IReadOnlyList<BatchTestFailure> RunFailures(string project, string batchId, string runId)
        => Read(nameof(RunFailures), (project, batchId, runId), store => store.RunFailures(project, batchId, runId));

    internal string? ReadPendingOutcome(string reviewAttemptId)
        => Read(nameof(ReadPendingOutcome), reviewAttemptId, store => store.ReadPendingOutcome(reviewAttemptId));

    internal BatchLaneIdleInterval? ReadOpenLaneIdle(string project)
        => Read(nameof(ReadOpenLaneIdle), project, store => store.ReadOpenLaneIdle(project));

    internal IReadOnlyList<BatchFlightClaim> ListFlightClaims()
        => Read(nameof(ListFlightClaims), null, store => store.ListFlightClaims());
}
