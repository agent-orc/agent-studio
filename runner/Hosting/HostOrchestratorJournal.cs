using System.Text.Json;
using AgentStudio.TaskServer.Contracts;

namespace AgentRunner;

/// <summary>
/// Durable host-local journal for accepted permits and sequenced fact reports.
/// It is deliberately not a task store: it contains only authority already
/// granted by Task Server, local queue order, and the one report awaiting an
/// acknowledgement.
/// </summary>
public sealed class HostOrchestratorJournal
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    };
    private readonly object _gate = new();
    private readonly string _path;
    private HostJournalState _state;

    public HostOrchestratorJournal(string path)
    {
        _path = Path.GetFullPath(path);
        _state = Load(_path);
    }

    public int QueuedCount
    {
        get { lock (_gate) return _state.Work.Count(item => item.Phase == "queued"); }
    }

    public int ActiveCount
    {
        get { lock (_gate) return _state.Work.Count(item => item.Phase == "running"); }
    }

    public void Enqueue(WorkPermitAcceptanceDto acceptance)
    {
        lock (_gate)
        {
            if (_state.Work.Any(item => item.Matches(acceptance)))
                return;
            if (_state.Work.Any(item => item.Acceptance.Task.TaskId == acceptance.Task.TaskId
                                        || item.IsForTask(acceptance.Task.TaskKey)))
                throw new InvalidOperationException(
                    $"Task '{acceptance.Task.TaskKey}' already has reserved host work.");

            var now = DateTime.UtcNow;
            Persist(_state with { Work = [.. _state.Work, new(acceptance, "queued", now, now, null)] });
        }
    }

    public WorkPermitAcceptanceDto? TryStartNext()
    {
        lock (_gate)
        {
            var index = _state.Work.FindIndex(item => item.Phase == "queued");
            if (index < 0) return null;
            var current = _state.Work[index];
            SaveWork(index, current with
            {
                Phase = "running",
                LastActivityAt = DateTime.UtcNow,
                SlotPending = true,
            });
            return current.Acceptance;
        }
    }

    internal void ConfirmSlot(WorkPermitAcceptanceDto acceptance, PersistedRunnerSlot slot)
    {
        lock (_gate)
        {
            var index = _state.Work.FindIndex(item => item.Matches(acceptance));
            if (index < 0 || !_state.Work[index].SlotPending || !_state.Work[index].Matches(slot))
                throw new InvalidOperationException(
                    $"Slot '{slot.AttemptId}' cannot take over permit '{acceptance.PermitId}'.");

            SaveWork(index, _state.Work[index] with { SlotPending = false, LastActivityAt = DateTime.UtcNow });
        }
    }

    internal void RefreshLease(WorkPermitAcceptanceDto acceptance, DateTime expiresAt)
        => UpdateWork(acceptance, item => item with
        {
            Acceptance = item.Acceptance with
            {
                Lease = item.Acceptance.Lease with { ExpiresAt = expiresAt },
                OfflineAuthorityDeadline = expiresAt,
            },
        });

    internal void Hold(WorkPermitAcceptanceDto acceptance, string reason)
        => UpdateWork(acceptance, item => item with { Phase = "running", HoldReason = reason });

    internal void RecordSettlement(WorkPermitAcceptanceDto acceptance)
        => UpdateWork(acceptance, item => item with { Settled = true, SlotPending = false });

    internal void RecordSettlement(PersistedRunnerSlot slot)
    {
        lock (_gate)
        {
            var item = _state.Work.FirstOrDefault(item => item.Matches(slot));
            if (item is not null)
                RecordSettlement(item.Acceptance);
        }
    }

    internal void Complete(WorkPermitAcceptanceDto acceptance)
    {
        lock (_gate)
        {
            var work = _state.Work.Where(item => !item.Matches(acceptance)).ToList();
            if (work.Count != _state.Work.Count)
                Persist(_state with { Work = work });
        }
    }

    public IReadOnlyList<WorkPermitAcceptanceDto> RecoverAcceptedWork()
        => Snapshot().Select(item => item.Acceptance).ToArray();

    internal IReadOnlyList<HostJournalWork> Snapshot()
    {
        lock (_gate)
            return _state.Work.ToArray();
    }

    private void UpdateWork(WorkPermitAcceptanceDto acceptance, Func<HostJournalWork, HostJournalWork> update)
    {
        lock (_gate)
        {
            var index = _state.Work.FindIndex(item => item.Matches(acceptance));
            if (index < 0) return;
            var current = _state.Work[index];
            var next = update(current);
            if (next != current)
                SaveWork(index, next with { LastActivityAt = DateTime.UtcNow });
        }
    }

    private void SaveWork(int index, HostJournalWork item)
    {
        var work = new List<HostJournalWork>(_state.Work) { [index] = item };
        Persist(_state with { Work = work });
    }

    public HostReportRequest PrepareReport(
        string runnerId,
        string hostId,
        string instanceId,
        int configuredCapacity,
        IReadOnlyList<HostCapabilityDto> capabilities,
        int? effectiveCapacity = null,
        int? occupiedCapacity = null,
        IReadOnlyList<HostPostProcessingStatusDto>? postProcessing = null,
        IReadOnlyList<HostFaultDto>? faults = null,
        CodingPlacementReport? codingPlacement = null)
    {
        lock (_gate)
        {
            if (_state.PendingReport is not null
                && string.Equals(
                    _state.PendingReport.InstanceId,
                    instanceId,
                    StringComparison.Ordinal))
            {
                return _state.PendingReport;
            }
            var nextSequence = Math.Max(
                _state.LastAcceptedSequence + 1,
                (_state.PendingReport?.Sequence ?? 0) + 1);

            var active = Math.Min(configuredCapacity, Math.Max(
                _state.Work.Count(item => item.Phase == "running"),
                occupiedCapacity ?? 0));
            var queued = _state.Work.Count(item => item.Phase == "queued");
            var effective = Math.Clamp(
                effectiveCapacity ?? configuredCapacity,
                active,
                configuredCapacity);
            var queuedPosition = 0;
            var work = _state.Work
                .OrderBy(item => item.AcceptedAt)
                .Select(item => new HostWorkStatusDto(
                    item.Acceptance.PermitId,
                    item.Acceptance.Task.TaskId,
                    item.Acceptance.Task.TaskKey,
                    item.Acceptance.Run.RunId,
                    item.Acceptance.Lease.LeaseId,
                    item.Acceptance.Lease.Fence,
                    item.Phase,
                    item.Phase == "queued" ? queuedPosition++ : null,
                    item.ProcessId,
                    item.AcceptedAt,
                    item.LastActivityAt))
                .ToList();
            Persist(_state with
            {
                PendingReport = new HostReportRequest(
                    HostOrchestratorContract.Current,
                    hostId,
                    instanceId,
                    nextSequence,
                    DateTime.UtcNow,
                    new HostCapacityDto(
                        configuredCapacity,
                        effective,
                        active,
                        queued,
                        Math.Max(0, effective - active)),
                    capabilities,
                    work,
                    postProcessing ?? _state.Work
                        .SelectMany(item => item.Acceptance.PostProcessingPlan.Select(step =>
                            new HostPostProcessingStatusDto(
                                step.StepExecutionId,
                                step.RunId,
                                step.StepId,
                                item.Acceptance.Lease.Fence,
                                step.Status,
                                null,
                                null,
                                item.LastActivityAt)))
                        .ToList(),
                    (faults ?? []).Concat(_state.Work
                        .Where(item => item.HoldReason is not null)
                        .Select(item => new HostFaultDto(
                            "host-permit-recovery-held",
                            item.Acceptance.PermitId,
                            $"{item.Acceptance.Task.TaskKey} run={item.Acceptance.Run.RunId} " +
                            $"fence={item.Acceptance.Lease.Fence}: {item.HoldReason}",
                            "Verify the exact attempt and resolve its process custody in Task Server.")))
                        .ToArray(),
                    CodingPlacement: codingPlacement),
            });
            return _state.PendingReport!;
        }
    }

    public void AcknowledgeReport(long acceptedSequence)
    {
        lock (_gate)
        {
            if (_state.PendingReport is null) return;
            if (acceptedSequence < _state.PendingReport.Sequence) return;
            Persist(_state with
            {
                LastAcceptedSequence = Math.Max(_state.LastAcceptedSequence, acceptedSequence),
                PendingReport = null,
            });
        }
    }

    // A writer holds the gate through fsync and atomic replacement.
    internal void WaitForPendingWrites()
    {
        lock (_gate) { }
    }

    private void Persist(HostJournalState next)
    {
        var directory = Path.GetDirectoryName(_path)
                        ?? throw new InvalidOperationException("Journal path has no parent directory.");
        Directory.CreateDirectory(directory);
        var temporary = _path + ".tmp";
        using (var stream = new FileStream(
                   temporary, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
        {
            JsonSerializer.Serialize(stream, next, Json);
            stream.Flush(flushToDisk: true);
        }
        File.Move(temporary, _path, overwrite: true);
        _state = next;
    }

    private static HostJournalState Load(string path)
    {
        if (!File.Exists(path)) return new HostJournalState(0, null, []);
        try
        {
            return JsonSerializer.Deserialize<HostJournalState>(File.ReadAllText(path), Json)
                   ?? new HostJournalState(0, null, []);
        }
        catch (JsonException exception)
        {
            throw new InvalidOperationException(
                $"Host orchestrator journal '{path}' is unreadable; refusing to lose accepted authority.",
                exception);
        }
    }
}

public sealed record HostJournalState(
    long LastAcceptedSequence,
    HostReportRequest? PendingReport,
    List<HostJournalWork> Work);

public sealed record HostJournalWork(
    WorkPermitAcceptanceDto Acceptance,
    string Phase,
    DateTime AcceptedAt,
    DateTime LastActivityAt,
    int? ProcessId,
    bool SlotPending = false,
    bool Settled = false,
    string? HoldReason = null)
{
    internal bool IsForTask(string taskKey)
        => string.Equals(Acceptance.Task.TaskKey, taskKey, StringComparison.OrdinalIgnoreCase);

    internal bool Matches(WorkPermitAcceptanceDto acceptance)
        => Acceptance.PermitId == acceptance.PermitId
           && Acceptance.Task.TaskId == acceptance.Task.TaskId
           && IsForTask(acceptance.Task.TaskKey)
           && Acceptance.Run.RunId == acceptance.Run.RunId
           && Acceptance.Lease.LeaseId == acceptance.Lease.LeaseId
           && Acceptance.Lease.InstanceId == acceptance.Lease.InstanceId
           && Acceptance.Lease.RunnerId == acceptance.Lease.RunnerId
           && Acceptance.Lease.Fence == acceptance.Lease.Fence;

    internal bool Matches(PersistedRunnerSlot slot)
        => IsForTask(slot.TaskKey)
           && slot.RunId == Acceptance.Run.RunId
           && slot.AttemptId == Acceptance.Run.RunId
           && slot.LeaseInstanceId == Acceptance.Lease.InstanceId
           && slot.Lease.RunnerId == Acceptance.Lease.RunnerId
           && slot.Lease.LeaseId == Acceptance.Lease.LeaseId
           && slot.Lease.FencingToken == Acceptance.Lease.Fence;

    internal RunOutboxAuthority OutboxAuthority() => new(
        Acceptance.Run.RunId, Acceptance.Task.TaskKey, Acceptance.Lease.RunnerId,
        Acceptance.Lease.InstanceId, Acceptance.Lease.LeaseId, Acceptance.Lease.Fence);
}
