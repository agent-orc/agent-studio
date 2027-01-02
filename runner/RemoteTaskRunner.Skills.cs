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
                return (null, BlockSkillDelivery(result,
                    RunSkillPolicy.DeliveryFailure("skill-extension-session-changed", completed)));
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

        var failure = RunSkillPolicy.Admit(selection, entries);
        if (failure is not null)
        {
            selection.WriteReceipt(results, selection.Revise(
                entries.Where(entry => entry.Reason != RunSkillSelection.Extension).ToArray()));
            selection.WriteDeliveryEvidence(results, "failed", failure.Code, failure.Skills);
            return (null, BlockSkillDelivery(result, RunSkillPolicy.DeliveryFailure(failure.Code, entries, failure)));
        }
        var extensions = entries.Where(entry => entry.Reason == RunSkillSelection.Extension).ToArray();
        if (extensions.Length == 0)
        {
            selection.WriteReceipt(results, selection.Revise(entries));
            return (null, result);
        }
        if (RunSkillPolicy.NextExtension(selection) is not { } number)
        {
            const string reason = "skill-extension-changed-scope";
            selection.WriteDeliveryEvidence(results, "failed", reason, extensions);
            return (null, BlockSkillDelivery(result, RunSkillPolicy.DeliveryFailure(reason, entries)));
        }

        var session = string.IsNullOrWhiteSpace(result.Decision.RawFacts.SessionId)
            ? slot.InputSessionId : result.Decision.RawFacts.SessionId;
        if (string.IsNullOrWhiteSpace(session))
        {
            const string reason = "skill-extension-session-missing: no session id in raw facts, slot input session, or captured session (worker log).";
            selection.WriteDeliveryEvidence(results, "failed", reason, extensions);
            return (null, BlockSkillDelivery(result, RunSkillPolicy.DeliveryFailure(reason, entries)));
        }
        var remainingSeconds = RemainingRunSeconds(slot);
        if (remainingSeconds <= 0)
        {
            const string reason = "skill-extension-time-exhausted";
            selection.WriteDeliveryEvidence(results, "failed", reason, extensions);
            return (null, BlockSkillDelivery(result, RunSkillPolicy.DeliveryFailure(reason, entries)));
        }

        // Persist the new worker location before spawn. The daemon can recover
        // the worker identity from that directory if it exits during handoff. The
        // revised selection carries the skills and the number of earlier extensions.
        var previousSpec = DurableAgentProcess.TryReadSpec(slot.WorkerDirectory);
        var extension = _state.Save(slot with
        {
            WorkerDirectory = Path.Combine(slot.WorkerDirectory,
                number == 1 ? "skill-extension" : $"skill-extension-{number}"),
            ProcessId = null,
            ProcessStartedAtUtc = null,
            LastOutputSequence = 0,
            FinalizationStage = null,
            Phase = "launching",
            InputSessionId = session,
            RunSpec = slot.RunSpec with { SkillSelection = selection },
            SkillExtension = entries,
        });
        DurableAgentProcess process;
        try
        {
            ct.ThrowIfCancellationRequested();
            process = DurableAgentProcess.Start(_options, extension.WorkerDirectory, workspace.RepoPath,
                selection.ExtensionPrompt(entries), results, runSpec: extension.RunSpec,
                runId: extension.AttemptId, resumeSessionId: session, cleanContextKey: extension.TaskKey,
                timeoutSeconds: remainingSeconds,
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
            return (null, BlockSkillDelivery(result,
                RunSkillPolicy.DeliveryFailure("skill-extension-launch-failed", entries)));
        }
        extension = _state.Save(extension with
        {
            ProcessId = process.ProcessId,
            ProcessStartedAtUtc = process.ProcessStartedAtUtc,
            Phase = "running",
        });
        _inventory.AttachProcess(extension.RunId ?? extension.AttemptId, process.ProcessId);
        shipper.Add("system", $"[runner] same-session Developer skill extension {number}/{RunSkillPolicy.MaxExtensions} for {string.Join(", ", entries.Where(entry => entry.Reason == RunSkillSelection.Extension).Select(entry => entry.SkillId))}");
        return (extension, result);
    }

    /// <summary>
    /// The run limit minus the agent time of every finished turn. Each later turn's
    /// worker directory lies inside the directory of the turn it continues, so the sum
    /// is the same after a daemon restart.
    /// </summary>
    private int RemainingRunSeconds(PersistedRunnerSlot slot)
    {
        var used = TimeSpan.Zero;
        for (var directory = slot.WorkerDirectory; directory is not null; directory = Path.GetDirectoryName(directory))
        {
            if (DurableAgentProcess.Attach(slot with { WorkerDirectory = directory }).ReadResult() is not { } turn) break;
            if (ProviderAdmissionState.AdmittedAtUtc(directory) is { } admitted && turn.CompletedAtUtc > admitted)
                used += turn.CompletedAtUtc - admitted;
        }
        var limit = EffectiveRunTimeoutSeconds(slot.RunSpec, mechanicalResume: false) ?? _options.RunTimeoutSeconds;
        return limit - (int)Math.Ceiling(used.TotalSeconds);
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
