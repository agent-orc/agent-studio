using AgentStudio.TaskServer.Contracts.BatchGate;

namespace AgentStudio.Gates;

/// <summary>Durable inputs to the gate state, ledger summary and member timeline projections.</summary>
public interface IBatchGateStateRecords
{
    IReadOnlyList<BatchGatePendingRecord> ListPending();
    IReadOnlyList<BatchGatePendingRecord> ListAllPending();
    string? ReadPendingOutcome(string reviewAttemptId);
    IReadOnlyList<BatchGateManifest> ListManifests();
    IReadOnlyList<BatchGateManifest> ListRecoverableManifests();
    BatchGateManifest ReadManifest(string batchId);
    BatchGateState LatestState(string batchId);
    bool HasState(string batchId);
    bool TryReadPhaseRecord(string batchId, out BatchPhaseRecord? record);
    IReadOnlyList<BatchGateState> StateHistory(string batchId);
    IReadOnlyList<BatchGateRunRecord> ListRuns(string batchId);
    BatchGateRunVerdict? ReadVerdict(string batchId, string runId);
    BatchGatePublication? ReadPublication(string batchId);
    BatchPublicationRecovery? ReadPublicationRecovery(string batchId);
    BatchGateReplayRecord? TryReadReplay(string batchId, string taskKey);
    BatchGateMemberRecord? TryReadMember(string batchId, string taskKey, string runId);
    BatchGateBaseVerdict? ReadBaseVerdict(string project, string sha, string digest);
    BatchFlightClaim? ReadFlightClaim(string project);
    BatchPlanDecision? LatestPlanDecision(string project);
    BatchFlakySuspectView? ReadFlakySuspect(string project, string batchId);
    IReadOnlyList<BatchGatePreCheckVerdict> ListPreChecks(string project);
    IReadOnlyList<BatchGateFallbackCause> ListFallbackCauses(string project);
    IReadOnlyList<BatchGateSuiteRefusal> ListSuiteRefusals(string project);
    IReadOnlyList<BatchGateExecutionFact> ListExecutions(string project);
    IReadOnlyList<BatchGateFallbackSuiteFact> ListFallbackSuites(string project);
    IReadOnlyList<BatchGateIsolationFinding> ListIsolationFindings(string project);
    IReadOnlyList<BatchGateEjectRequest> ListEjects(string project);
    IReadOnlyList<BatchGateInfrastructureRetry> ListInfrastructureRetries(string project);
    IReadOnlyList<BatchGateFallbackStall> ListFallbackStalls(string project, int take);
    IReadOnlyList<BatchGateQuarantinedRecord> ListQuarantined();
    IReadOnlyList<BatchTestFailure> RunFailures(string project, string batchId, string batchRunId);
    string? StoredEvidenceFile(string evidencePath);
}
