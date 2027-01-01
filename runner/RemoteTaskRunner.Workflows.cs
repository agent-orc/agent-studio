using AgentStudio.TaskServer.Contracts;

namespace AgentRunner;

public sealed partial class RemoteTaskRunner
{
    private async Task<(PersistedRunnerSlot? Resume, RemoteExecutionResult Result)> CheckWorkflowDeliveryAsync(
        PersistedRunnerSlot slot, GitWorkspace workspace, LogShipper shipper, RemoteExecutionResult result,
        CancellationToken ct, bool feedbackAvailable = true)
    {
        var paths = slot.WorkflowDeliveryBlocker is null
            ? await workspace.ReadWorkflowDeliveryPathsAsync(ct)
            : [];
        var decision = WorkflowDeliveryPolicy.Decide(paths, slot.WorkflowFeedbackIssued, slot.WorkflowDeliveryBlocker,
            feedbackAvailable);
        if (decision.Action == WorkflowDeliveryAction.Continue) return (null, result);
        var reason = decision.Reason!;
        if (decision.Action == WorkflowDeliveryAction.Block)
        {
            _state.Save(slot with { WorkflowDeliveryBlocker = reason });
            shipper.Add("system", $"[runner] {reason}");
            await RecordWorkflowFeedbackAsync(slot, reason, ct);
            return (null, BlockWorkflowDelivery(result, reason));
        }

        var feedback = $"The Studio GitHub App cannot deliver workflow changes. {reason} Preserve the other task changes, verify the result and end with the required terminal sentinel.";
        shipper.Add("system", $"[runner] workflow delivery feedback: {feedback}");
        await RecordWorkflowFeedbackAsync(slot, feedback, ct);
        var session = result.Decision.RawFacts.SessionId
            ?? SessionContinuationEvidence.ReadWorkerEvidence(slot.WorkerDirectory).SessionId
            ?? slot.InputSessionId;
        var previousSpec = DurableAgentProcess.TryReadSpec(slot.WorkerDirectory);
        var extension = _state.Save(slot with
        {
            WorkerDirectory = Path.Combine(slot.WorkerDirectory, "workflow-feedback"),
            ProcessId = null,
            ProcessStartedAtUtc = null,
            LastOutputSequence = 0,
            FinalizationStage = null,
            Phase = "launching",
            WorkflowFeedbackIssued = true,
            InputSessionId = session,
        });
        DurableAgentProcess process;
        try
        {
            ct.ThrowIfCancellationRequested();
            process = DurableAgentProcess.Start(_options, extension.WorkerDirectory, workspace.RepoPath,
                feedback, ResultsDir(slot.TaskKey), runSpec: extension.RunSpec,
                runId: extension.AttemptId, resumeSessionId: session, cleanContextKey: extension.TaskKey,
                timeoutSeconds: EffectiveRunTimeoutSeconds(extension.RunSpec, mechanicalResume: false),
                environment: previousSpec?.Environment, statusGuardDirectory: previousSpec?.StatusGuardDirectory,
                log: _log, modelCallCapture: ModelCallCapture(extension, technicalRetry: true),
                physicalGrant: extension.PhysicalGrant, providerFederation: previousSpec?.ProviderFederation);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _state.Save(slot with { WorkflowFeedbackIssued = true, WorkflowDeliveryBlocker = reason });
            shipper.Add("system", $"[runner] Workflow feedback launch failed. {reason} {ex.Message}");
            await RecordWorkflowFeedbackAsync(slot, reason, ct);
            return (null, BlockWorkflowDelivery(result, reason));
        }
        extension = _state.Save(extension with
        {
            ProcessId = process.ProcessId,
            ProcessStartedAtUtc = process.ProcessStartedAtUtc,
            Phase = "running",
        });
        _inventory.AttachProcess(extension.RunId ?? extension.AttemptId, process.ProcessId);
        return (extension, result);
    }

    private static RemoteExecutionResult BlockWorkflowDelivery(RemoteExecutionResult result, string reason)
        => result with
        {
            Outcome = new(RunOutcomeKind.Blocked, reason),
            Decision = ExecutionOutcomeAdapter.Classify(result.Decision.RawFacts with
            {
                WorkflowDeliveryFailure = reason,
            }),
        };

    private async Task RecordWorkflowFeedbackAsync(PersistedRunnerSlot slot, string message, CancellationToken ct)
    {
        var results = ResultsDir(slot.TaskKey);
        Directory.CreateDirectory(results);
        var path = Path.Combine(results, "workflow-delivery-feedback.md");
        var existing = File.Exists(path) ? await File.ReadAllTextAsync(path, ct) : "";
        var entry = message + "\n\n";
        if (existing.Contains(entry, StringComparison.Ordinal)) return;
        var temporary = path + ".tmp";
        await File.WriteAllTextAsync(temporary, existing + entry, ct);
        File.Move(temporary, path, overwrite: true);
    }
}
