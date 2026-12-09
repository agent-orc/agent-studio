using AgentStudio.TaskServer.Contracts;

namespace AgentRunner;

/// <summary>
/// AGT-2869: the running daemon's own reconciliation pass for a finalization
/// that could not reach the Task Server.
///
/// <para>
/// Startup reconciliation already proves that a persisted slot plus the
/// worker's durable result is everything needed to upload the artifacts, push
/// the delivery refs, record the completion, and hand the card back. What was
/// missing is that the live daemon used it: a Task Server that restarted during
/// a worker's finalization left the slot in <c>finalizing</c> with nobody
/// driving it until an operator restarted the service. This pass runs on the
/// ordinary poll loop and re-drives exactly those slots, with the same
/// idempotent <see cref="RemoteTaskRunner.ReattachAsync"/> step.
/// </para>
/// </summary>
public sealed class CodingFinalizationReconciler
{
    private readonly RunnerOptions _options;
    private readonly TaskServerClient _client;
    private readonly RunnerStateStore _state;
    private readonly Action<string> _log;
    private readonly HashSet<string> _unreachableAnnounced = new(StringComparer.Ordinal);
    private readonly HashSet<string> _lateAnnounced = new(StringComparer.Ordinal);

    public CodingFinalizationReconciler(
        RunnerOptions options,
        TaskServerClient client,
        RunnerStateStore state,
        Action<string> log)
    {
        _options = options;
        _client = client;
        _state = state;
        _log = log;
    }

    /// <summary>
    /// Re-drives every deferred finalization whose backoff has elapsed and whose
    /// Task Server answers again. Returns the attempts this pass started, so the
    /// caller can hold them in its own slot list and log their exit codes exactly
    /// like a claimed run.
    /// </summary>
    public async Task<IReadOnlyList<FinalizationRedrive>> DriveAsync(
        IReadOnlyCollection<string> activeTaskKeys,
        RunnerProcessInventoryTracker inventory,
        CancellationToken shutdown)
    {
        var started = new List<FinalizationRedrive>();
        var serverAnswer = ServerAnswer.Unknown;
        var slots = _state.LoadAll();
        if (slots.Count == 0) return started;
        var outboxes = OpenOutboxes(_options, _client);
        foreach (var slot in slots)
        {
            shutdown.ThrowIfCancellationRequested();
            if (activeTaskKeys.Contains(slot.TaskKey, StringComparer.OrdinalIgnoreCase)) continue;
            var runner = new RemoteTaskRunner(_options, _client, _log, _state, inventory);
            var outbox = OutboxFor(slot, outboxes);
            if (outbox is not null && DurableHandoffRecovery.OwnsFinalization(outbox))
            {
                var completed = outbox.Items.Any(item => item.Kind == "completion"
                    && item.Sequence <= outbox.LastAcknowledgedSequence);
                if (completed && outbox.Snapshot.FinalHandoffState == "completed")
                    WorkContainers.WorkContainerResultSpool.For(slot).Acknowledge();
                if (completed || outbox.Snapshot.FinalHandoffState == "superseded")
                    await runner.ReleaseSettledAsync(slot, $"outbox state: {outbox.Snapshot.FinalHandoffState}");
                continue;
            }
            if (slot.Finalization is null) continue;
            var resultReady = RemoteTaskRunner.HasTerminalDelivery(slot);
            var now = DateTime.UtcNow;

            // The availability probe is one HTTP call per pass, and only when a
            // slot is actually due. A slot that is still inside its backoff must
            // not cost a probe at all.
            if (FinalizationRetryPolicy.Decide(
                    slot.Phase, slot.Finalization, resultReady, slotIsActive: false, serverAnswered: true, now)
                == FinalizationRetryAction.Redrive
                && serverAnswer == ServerAnswer.Unknown)
            {
                var unreachable = await _client.ProbeServerAvailableAsync(shutdown);
                serverAnswer = unreachable is null ? ServerAnswer.Yes : ServerAnswer.No;
                if (unreachable is not null && _unreachableAnnounced.Add(slot.AttemptId))
                {
                    _log(
                        $"coding-finalization-waiting task={slot.TaskKey} attempt={slot.AttemptId} "
                        + $"retry={slot.Finalization.Attempts} reason={unreachable}");
                }
            }

            var action = FinalizationRetryPolicy.Decide(
                slot.Phase,
                slot.Finalization,
                resultReady,
                slotIsActive: false,
                serverAnswered: serverAnswer == ServerAnswer.Yes,
                now);
            if (action != FinalizationRetryAction.Redrive) continue;

            _unreachableAnnounced.Remove(slot.AttemptId);
            if (FinalizationRetryPolicy.BeyondRunTimeout(
                    slot.Finalization,
                    TimeSpan.FromSeconds(_options.RunTimeoutSeconds),
                    now)
                && _lateAnnounced.Add(slot.AttemptId))
            {
                _log(
                    $"coding-finalization-late task={slot.TaskKey} attempt={slot.AttemptId} "
                    + $"pendingSince={slot.Finalization.PendingSinceUtc:o} "
                    + "reason=result transfer has outlived the run timeout; retries continue");
            }

            _log(
                $"coding-slot-reconciliation scope=poll task={slot.TaskKey} "
                + $"attempt={slot.AttemptId} outcome=redriven "
                + $"retry={slot.Finalization.Attempts} "
                + $"pendingSince={slot.Finalization.PendingSinceUtc:o} "
                + $"reason={slot.Finalization.LastReason}");
            _client.RestoreRunAuthority(slot.TaskKey, slot.RunId, slot.LeaseInstanceId, slot.Lease);
            // Hold the next attempt before the re-drive starts: a re-drive that
            // dies on anything other than a transport fault must not be due
            // again on the very next poll tick.
            var held = _state.Save(slot with
            {
                Finalization = FinalizationRetryPolicy.HoldFor(slot.Finalization, now),
            });
            started.Add(new FinalizationRedrive(
                held.TaskKey,
                runner.ReattachAsync(held, CancellationToken.None, shutdown)));
        }
        return started;
    }

    internal static IReadOnlyList<DurableRunOutbox> OpenOutboxes(RunnerOptions options, TaskServerClient client)
        => client.UsesDurableTaskServer
            ? DurableRunOutbox.OpenAll(Path.Combine(options.WorkDir, "outbox"), skipActive: true)
            : [];

    internal static DurableRunOutbox? OutboxFor(PersistedRunnerSlot slot, IReadOnlyList<DurableRunOutbox> outboxes)
        => outboxes.FirstOrDefault(outbox =>
            outbox.Authority.RunId == (slot.RunId ?? slot.AttemptId)
            && outbox.Authority.RunnerId == slot.Lease.RunnerId
            && outbox.Authority.LeaseId == slot.Lease.LeaseId
            && outbox.Authority.Fence == slot.Lease.FencingToken);

    private enum ServerAnswer
    {
        Unknown,
        Yes,
        No,
    }
}

/// <summary>One re-driven finalization the daemon now owns again.</summary>
public sealed record FinalizationRedrive(string TaskKey, Task<int> Execution);
