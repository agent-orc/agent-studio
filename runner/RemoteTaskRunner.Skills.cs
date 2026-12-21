using AgentStudio.OrchestrationDecisions;
using AgentStudio.TaskServer.Contracts;

namespace AgentRunner;

public sealed partial class RemoteTaskRunner
{
    private async Task<(PersistedRunnerSlot? Resume, RemoteExecutionResult Result)> CheckSkillDeliveryAsync(
        PersistedRunnerSlot slot, GitWorkspace workspace, LogShipper shipper, RemoteExecutionResult result,
        CancellationToken ct)
    {
        var selection = slot.RunSpec!.SkillSelection!;
        var results = ResultsDir(slot.TaskKey);
        // The classified stdout is a bounded tail. The durable worker log retains
        // the initial provider session event even when a long run evicts it.
        var facts = result.Decision.RawFacts;
        if (string.IsNullOrWhiteSpace(facts.SessionId)
            && (slot.SkillExtension is not null
                || selection.Receipt.Candidates.Any(candidate => candidate.Reason == "excluded-trigger")))
        {
            var captured = SessionContinuationEvidence.ReadWorkerEvidence(slot.WorkerDirectory).SessionId;
            if (!string.IsNullOrWhiteSpace(captured))
                result = result with { Decision = ExecutionOutcomeAdapter.WithUpdatedFacts(result.Decision, facts with
                {
                    SessionId = captured,
                    SessionState = ExecutionSessionState.Resumable,
                }) };
        }
        if (slot.SkillExtension is { } completed)
        {
            if (result.Decision.RawFacts.SessionId is { } sessionId && sessionId != slot.InputSessionId)
            {
                selection.WriteDeliveryEvidence(results, "failed", "skill-extension-session-changed",
                    completed.Where(entry => entry.Reason == RunSkillSelection.Extension).ToArray());
                return (null, BlockSkillDelivery(result, "skill-extension-session-changed"));
            }
            var receipt = selection.Revise(completed);
            selection.WriteReceipt(results, receipt);
            selection = selection with { Receipt = receipt };
        }

        if (!selection.Receipt.Candidates.Any(candidate => candidate.Reason == "excluded-trigger"))
            return (null, result);

        var baseSha = slot.BaseSha ?? throw new InvalidDataException("The skill delivery check requires the run base SHA.");
        IReadOnlyList<string> paths;
        try { paths = await workspace.ReadSkillDeliveryPathsAsync(baseSha, ct); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        {
            shipper.Add("system", $"[runner] Developer skill delivery diff could not be read. {ex.Message}");
            selection.WriteDeliveryEvidence(results, "failed", "skill-delivery-diff-unavailable");
            return (null, BlockSkillDelivery(result, "skill-delivery-diff-unavailable"));
        }
        var entries = RunSkillPolicy.Delivery(selection, paths);
        if (entries.Count == 0) return (null, result);

        var failure = RunSkillPolicy.AdmissionFailure(selection, entries);
        if (failure is not null)
        {
            selection.WriteReceipt(results, selection.Revise(
                entries.Where(entry => entry.Reason != RunSkillSelection.Extension).ToArray()));
            selection.WriteDeliveryEvidence(results, "failed", failure,
                entries.Where(entry => RunSkillPolicy.AdmissionFailure(selection, [entry]) is not null).ToArray());
            return (null, BlockSkillDelivery(result, failure));
        }
        var extensions = entries.Where(entry => entry.Reason == RunSkillSelection.Extension).ToArray();
        if (extensions.Length == 0)
        {
            selection.WriteReceipt(results, selection.Revise(entries));
            return (null, result);
        }
        if (slot.SkillExtension is not null)
        {
            const string reason = "skill-extension-changed-scope";
            selection.WriteDeliveryEvidence(results, "failed", reason, extensions);
            return (null, BlockSkillDelivery(result, reason));
        }

        var session = string.IsNullOrWhiteSpace(result.Decision.RawFacts.SessionId)
            ? slot.InputSessionId : result.Decision.RawFacts.SessionId;
        if (string.IsNullOrWhiteSpace(session))
        {
            const string reason = "skill-extension-session-missing: no session id in raw facts, slot input session, or captured session (worker log).";
            selection.WriteDeliveryEvidence(results, "failed", reason, extensions);
            return (null, BlockSkillDelivery(result, reason));
        }

        // Persist the new worker location before spawn. The daemon can recover
        // the worker identity from that directory if it exits during handoff.
        var previousSpec = DurableAgentProcess.TryReadSpec(slot.WorkerDirectory);
        var extension = _state.Save(slot with
        {
            WorkerDirectory = Path.Combine(slot.WorkerDirectory, "skill-extension"),
            ProcessId = null,
            ProcessStartedAtUtc = null,
            LastOutputSequence = 0,
            FinalizationStage = null,
            Phase = "launching",
            InputSessionId = session,
            SkillExtension = entries,
        });
        DurableAgentProcess process;
        try
        {
            ct.ThrowIfCancellationRequested();
            process = DurableAgentProcess.Start(_options, extension.WorkerDirectory, workspace.RepoPath,
                selection.ExtensionPrompt(entries), results, runSpec: extension.RunSpec,
                runId: extension.AttemptId, resumeSessionId: session, cleanContextKey: extension.TaskKey,
                timeoutSeconds: EffectiveRunTimeoutSeconds(extension.RunSpec, mechanicalResume: false),
                environment: previousSpec?.Environment, statusGuardDirectory: previousSpec?.StatusGuardDirectory,
                log: _log, modelCallCapture: ModelCallCapture(extension, technicalRetry: true),
                physicalGrant: extension.PhysicalGrant, providerFederation: previousSpec?.ProviderFederation,
                requireSessionResume: true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _state.Save(slot);
            shipper.Add("system", $"[runner] Developer skill extension failed to start. {ex.Message}");
            selection.WriteDeliveryEvidence(results, "failed", "skill-extension-launch-failed", extensions);
            return (null, BlockSkillDelivery(result, "skill-extension-launch-failed"));
        }
        extension = _state.Save(extension with
        {
            ProcessId = process.ProcessId,
            ProcessStartedAtUtc = process.ProcessStartedAtUtc,
            Phase = "running",
        });
        _inventory.AttachProcess(extension.RunId ?? extension.AttemptId, process.ProcessId);
        shipper.Add("system", $"[runner] same-session Developer skill extension for {string.Join(", ", entries.Where(entry => entry.Reason == RunSkillSelection.Extension).Select(entry => entry.SkillId))}");
        return (extension, result);
    }

    private static RemoteExecutionResult BlockSkillDelivery(RemoteExecutionResult result, string reason)
    {
        var decision = ExecutionOutcomeAdapter.WithUpdatedFacts(result.Decision, result.Decision.RawFacts with
        {
            SkillDeliveryFailure = reason,
        });
        return result with { Outcome = new(RunOutcomeKind.Blocked, reason), Decision = decision };
    }
}
