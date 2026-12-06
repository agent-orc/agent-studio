using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AgentRunner;

/// <summary>
/// One deadline-critical card asking for more CPU priority on its current
/// worker (AGT-4302). The request names card, lease, fence and host exactly;
/// nothing here touches queue order or dependency edges.
/// </summary>
internal sealed record WorkerPriorityBoostRequest(
    string CardId,
    string LeaseId,
    long Fence,
    string Host,
    string Reason,
    DateTimeOffset Deadline,
    int RequestedWeight,
    int RequestedCpuPercent,
    TimeSpan Duration);

/// <summary>
/// What the host lets a boost reach. <see cref="ScopedCapabilityGranted"/> stays
/// false until the operator installs a scoped host capability; until then every
/// boost is proposal-only and <see cref="WorkerPriorityBoostService.Apply"/> refuses.
/// </summary>
internal sealed record WorkerBoostHostAuthority(
    string Host,
    bool ScopedCapabilityGranted,
    int MaxWeight,
    int MaxCpuPercent,
    double MaxCpuPressureAvg10,
    bool AdmissionOpen,
    string RestoreAuthority);

/// <summary>The worker that currently holds the card's lease, as the runner's lease table sees it.</summary>
internal sealed record WorkerBoostTarget(
    string CardId,
    string LeaseId,
    long Fence,
    string Generation,
    string CgroupDirectory);

/// <summary>Read-only view of the runner's current leases on this host.</summary>
internal interface IWorkerBoostLeaseView
{
    /// <summary>The leased worker of <paramref name="cardId"/>, or <c>null</c> when the card holds no lease (Ready only).</summary>
    WorkerBoostTarget? Find(string cardId, string host);
}

internal enum WorkerBoostOutcome
{
    Previewed,
    Applied,
    Refused,
    HandedOffToDispatcher,
    Restored,
    RestoreSkipped,
    RestoreFailed,
}

internal enum WorkerBoostRestoreTrigger
{
    Expiry,
    Cancel,
    TerminalAttempt,
    Restart,
}

internal sealed record WorkerBoostPreview(
    WorkerPriorityBoostRequest Request,
    WorkerBoostTarget Target,
    int BaselineWeight,
    int BaselineCpuPercent,
    int DefaultWeight,
    int DefaultCpuPercent,
    int HostMaxWeight,
    int HostMaxCpuPercent,
    int RemainingAggregateCpuPercent,
    double? HostCpuPressureAvg10,
    DateTimeOffset PreviewedAt,
    DateTimeOffset ValidUntil,
    string ConfirmationToken);

/// <summary>
/// Evidence of one boost decision. Old and new limits are the values the
/// kernel reported, not the requested ones. <see cref="ProgressCpuSeconds"/> is
/// <c>null</c> when progress could not be measured (unknown).
/// </summary>
internal sealed record WorkerBoostReceipt(
    WorkerBoostOutcome Outcome,
    string CardId,
    string Host,
    string Detail,
    string? LeaseId = null,
    long? Fence = null,
    string? Generation = null,
    int? OldWeight = null,
    int? OldCpuPercent = null,
    int? NewWeight = null,
    int? NewCpuPercent = null,
    DateTimeOffset? AppliedAt = null,
    DateTimeOffset? EndedAt = null,
    TimeSpan? Duration = null,
    WorkerBoostRestoreTrigger? RestoreTrigger = null,
    string? RestoreAuthority = null,
    double? ProgressCpuSeconds = null,
    WorkerBoostPreview? Preview = null)
{
    /// <summary>What the kernel reported after a restore attempt, or the foreign values a skip left in place.</summary>
    public int? ObservedWeight { get; init; }
    public int? ObservedCpuPercent { get; init; }

    public string Describe() => string.Create(CultureInfo.InvariantCulture,
        $"[runner] priority boost {Outcome} card={CardId} host={Host} lease={LeaseId} fence={Fence} " +
        $"old={OldWeight}/{OldCpuPercent}% new={NewWeight}/{NewCpuPercent}% duration={Duration} " +
        $"progress={(ProgressCpuSeconds is { } p ? p.ToString("0.0", CultureInfo.InvariantCulture) + "s" : "unknown")}: {Detail}");
}

/// <summary>
/// Previews, applies and restores a CPU priority boost on one leased worker's
/// delegated cgroup (AGT-4302). Boosts are serialized per host by one journal
/// file created exclusively; the same file carries the restore record across a
/// runner restart. A restore writes only into the generation that was boosted
/// and only over values this service wrote, so a successor is never touched.
/// </summary>
internal sealed class WorkerPriorityBoostService
{
    public static readonly TimeSpan PreviewValidity = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan MaximumDuration = TimeSpan.FromHours(8);

    private readonly string _journalDirectory;
    private readonly WorkerResourceEnvelope _envelope;
    private readonly IWorkerBoostLeaseView _leases;
    private readonly Func<DateTimeOffset> _clock;
    private readonly bool _platformSupported;
    private readonly object _gate = new();

    public WorkerPriorityBoostService(
        string journalDirectory,
        WorkerResourceEnvelope envelope,
        IWorkerBoostLeaseView leases,
        Func<DateTimeOffset>? clock = null,
        bool? platformSupported = null)
    {
        _journalDirectory = journalDirectory;
        _envelope = envelope;
        _leases = leases;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _platformSupported = platformSupported ?? OperatingSystem.IsLinux();
    }

    public WorkerBoostReceipt Preview(WorkerPriorityBoostRequest request, WorkerBoostHostAuthority authority)
    {
        var (preview, refusal) = Evaluate(request, authority);
        return refusal ?? new WorkerBoostReceipt(WorkerBoostOutcome.Previewed, request.CardId, request.Host,
            authority.ScopedCapabilityGranted ? "ready to apply" : "proposal-only: no scoped host capability",
            preview!.Target.LeaseId, preview.Target.Fence, preview.Target.Generation,
            preview.BaselineWeight, preview.BaselineCpuPercent, request.RequestedWeight, request.RequestedCpuPercent,
            Preview: preview);
    }

    /// <summary>
    /// Applies a preview only when a fresh evaluation yields the identical
    /// confirmation token: same lease, fence, generation, baseline and capacity.
    /// </summary>
    public WorkerBoostReceipt Apply(WorkerBoostPreview confirmed, WorkerBoostHostAuthority authority)
    {
        var request = confirmed.Request;
        if (!authority.ScopedCapabilityGranted)
            return Refuse(request, "proposal-only: the host has no scoped priority capability");
        if (_clock() > confirmed.ValidUntil)
            return Refuse(request, "the preview expired; preview again");
        lock (_gate)
        {
            var (fresh, refusal) = Evaluate(request, authority);
            if (refusal is not null) return refusal;
            if (fresh!.ConfirmationToken != confirmed.ConfirmationToken)
                return Refuse(request, "the worker, lease or limits changed since the preview; preview again");

            var now = _clock();
            var expiresAt = Min(now + request.Duration, request.Deadline);
            var journal = new BoostJournal(request.CardId, request.Host, fresh.Target.LeaseId, fresh.Target.Fence,
                fresh.Target.Generation, fresh.Target.CgroupDirectory, fresh.BaselineWeight, fresh.BaselineCpuPercent,
                request.RequestedWeight, request.RequestedCpuPercent, now, expiresAt,
                WorkerCgroup.ReadUsage(fresh.Target.CgroupDirectory)?.CpuSeconds, authority.RestoreAuthority,
                request.Reason, request.Deadline);
            if (!TryCreateJournal(journal))
                return Refuse(request, "another priority boost is active on this host");

            var effective = WorkerCgroup.WriteCpuPriority(fresh.Target.CgroupDirectory,
                new WorkerCpuPriority(request.RequestedWeight, request.RequestedCpuPercent));
            if (effective is null
                || effective.Weight != request.RequestedWeight
                || effective.CpuPercent != request.RequestedCpuPercent)
            {
                var rollback = WorkerCgroup.WriteCpuPriority(fresh.Target.CgroupDirectory,
                    new WorkerCpuPriority(fresh.BaselineWeight, fresh.BaselineCpuPercent));
                if (rollback is not null && rollback.Weight == fresh.BaselineWeight
                    && rollback.CpuPercent == fresh.BaselineCpuPercent)
                    DeleteJournal(request.Host);
                // Otherwise the journal stays so the next restore attempt retries.
                return Refuse(request, effective is null
                    ? "the cgroup refused the write"
                    : $"the kernel applied {effective.Weight}/{effective.CpuPercent}% instead of the request");
            }

            return new WorkerBoostReceipt(WorkerBoostOutcome.Applied, request.CardId, request.Host,
                string.Create(CultureInfo.InvariantCulture, $"boost active until {expiresAt:O}: {request.Reason}"),
                fresh.Target.LeaseId, fresh.Target.Fence, fresh.Target.Generation,
                fresh.BaselineWeight, fresh.BaselineCpuPercent, effective.Weight, effective.CpuPercent,
                AppliedAt: now, RestoreAuthority: authority.RestoreAuthority, Preview: fresh);
        }
    }

    /// <summary>Restores the active boost on <paramref name="host"/> when it has expired; otherwise <c>null</c>.</summary>
    public WorkerBoostReceipt? RestoreIfExpired(string host)
    {
        lock (_gate)
        {
            var journal = ReadJournal(host);
            return journal is not null && _clock() >= journal.ExpiresAt
                ? RestoreLocked(journal, WorkerBoostRestoreTrigger.Expiry)
                : null;
        }
    }

    /// <summary>
    /// Restores the active boost of <paramref name="cardId"/> for cancel,
    /// terminal attempt or runner restart. <c>null</c> when no boost of that
    /// card is active on the host.
    /// </summary>
    public WorkerBoostReceipt? Restore(string host, string cardId, WorkerBoostRestoreTrigger trigger)
    {
        lock (_gate)
        {
            var journal = ReadJournal(host);
            return journal is not null && journal.CardId == cardId ? RestoreLocked(journal, trigger) : null;
        }
    }

    /// <summary>Restart recovery: restores whatever boost the previous runner process left behind.</summary>
    public WorkerBoostReceipt? RecoverAfterRestart(string host)
    {
        lock (_gate)
        {
            var journal = ReadJournal(host);
            return journal is null ? null : RestoreLocked(journal, WorkerBoostRestoreTrigger.Restart);
        }
    }

    private WorkerBoostReceipt RestoreLocked(BoostJournal journal, WorkerBoostRestoreTrigger trigger)
    {
        var now = _clock();
        var target = _leases.Find(journal.CardId, journal.Host);
        var sameGeneration = target is not null
            && target.LeaseId == journal.LeaseId
            && target.Fence == journal.Fence
            && target.Generation == journal.Generation
            && target.CgroupDirectory == journal.CgroupDirectory;
        var current = sameGeneration ? WorkerCgroup.ReadCpuPriority(journal.CgroupDirectory) : null;
        var progress = sameGeneration && journal.UsageBeforeCpuSeconds is { } before
                       && WorkerCgroup.ReadUsage(journal.CgroupDirectory)?.CpuSeconds is { } after
            ? after - before
            : (double?)null;

        WorkerBoostReceipt Receipt(WorkerBoostOutcome outcome, string detail, WorkerCpuPriority? actual) =>
            new(outcome, journal.CardId, journal.Host, detail, journal.LeaseId, journal.Fence, journal.Generation,
                journal.OldWeight, journal.OldCpuPercent, journal.NewWeight, journal.NewCpuPercent,
                journal.AppliedAt, now, now - journal.AppliedAt, trigger, journal.RestoreAuthority, progress)
            { ObservedWeight = actual?.Weight, ObservedCpuPercent = actual?.CpuPercent };

        if (!sameGeneration)
        {
            DeleteJournal(journal.Host);
            return Receipt(WorkerBoostOutcome.RestoreSkipped,
                "the boosted worker generation is gone; nothing written to its successor", null);
        }
        if (current is null
            || (current.Weight != journal.NewWeight && current.Weight != journal.OldWeight)
            || (current.CpuPercent != journal.NewCpuPercent && current.CpuPercent != journal.OldCpuPercent))
        {
            DeleteJournal(journal.Host);
            return Receipt(WorkerBoostOutcome.RestoreSkipped,
                "the cgroup no longer carries values this boost wrote; left unchanged", current);
        }

        var restored = WorkerCgroup.WriteCpuPriority(journal.CgroupDirectory,
            new WorkerCpuPriority(journal.OldWeight, journal.OldCpuPercent));
        if (restored is null || restored.Weight != journal.OldWeight || restored.CpuPercent != journal.OldCpuPercent)
            return Receipt(WorkerBoostOutcome.RestoreFailed,
                "the prior values could not be written back; the restore record is kept for retry", restored);
        DeleteJournal(journal.Host);
        return Receipt(WorkerBoostOutcome.Restored, "prior values restored", restored);
    }

    private (WorkerBoostPreview? Preview, WorkerBoostReceipt? Refusal) Evaluate(
        WorkerPriorityBoostRequest request, WorkerBoostHostAuthority authority)
    {
        if (!string.Equals(request.Host, authority.Host, StringComparison.Ordinal))
            return (null, Refuse(request, "the request names another host than this authority"));
        if (string.IsNullOrWhiteSpace(request.Reason))
            return (null, Refuse(request, "a reason is required"));
        var now = _clock();
        if (request.Deadline <= now)
            return (null, Refuse(request, "the deadline has passed"));
        if (request.Duration <= TimeSpan.Zero || request.Duration > MaximumDuration)
            return (null, Refuse(request, "the duration must be positive and at most 8 hours"));
        if (!_platformSupported)
            return (null, Refuse(request, "unsupported system: CPU priority needs Linux cgroup v2"));

        var target = _leases.Find(request.CardId, request.Host);
        if (target is null)
            return (null, new WorkerBoostReceipt(WorkerBoostOutcome.HandedOffToDispatcher, request.CardId,
                request.Host, "the card holds no worker lease; handed to the current dispatcher as a scoped " +
                "pickup hint, queue order and dependencies unchanged"));
        if (target.LeaseId != request.LeaseId || target.Fence != request.Fence)
            return (null, Refuse(request, "the card's current lease or fence differs from the request"));

        var baseline = WorkerCgroup.ReadCpuPriority(target.CgroupDirectory);
        if (baseline is null)
            return (null, Refuse(request, "unsupported system: the worker has no delegated cgroup v2 cpu controller"));

        if (request.RequestedWeight is < WorkerResourceEnvelope.MinimumCpuWeight or > WorkerResourceEnvelope.MaximumCpuWeight)
            return (null, Refuse(request, "the requested weight is outside the cgroup v2 range 1..10000"));
        if (request.RequestedWeight < baseline.Weight || request.RequestedCpuPercent < baseline.CpuPercent
            || (request.RequestedWeight == baseline.Weight && request.RequestedCpuPercent == baseline.CpuPercent))
            return (null, Refuse(request, "a boost must raise the current limits and never lower one"));
        if (request.RequestedWeight > authority.MaxWeight)
            return (null, Refuse(request, $"the requested weight exceeds the host maximum {authority.MaxWeight}"));
        if (request.RequestedCpuPercent > authority.MaxCpuPercent)
            return (null, Refuse(request, $"the requested CPU ceiling exceeds the host maximum {authority.MaxCpuPercent}%"));

        var parent = Path.GetDirectoryName(target.CgroupDirectory)!;
        var parentCpu = WorkerCgroup.ReadCpuPriority(parent)?.CpuPercent ?? _envelope.HostCores * 100;
        var siblings = Directory.Exists(parent)
            ? Directory.GetDirectories(parent, WorkerCgroup.WorkerPrefix + "*")
                .Count(d => !string.Equals(Path.GetFullPath(d), Path.GetFullPath(target.CgroupDirectory), StringComparison.Ordinal))
            : 0;
        var siblingFloor = (int)Math.Ceiling(_envelope.CoresPerSlot * 100);
        var remaining = Math.Max(0, parentCpu - siblings * siblingFloor);
        if (request.RequestedCpuPercent > remaining)
            return (null, Refuse(request, $"the requested CPU ceiling exceeds the {remaining}% left after sibling floors"));

        var pressure = WorkerCgroup.ReadCpuPressureAvg10(parent);
        if (pressure > authority.MaxCpuPressureAvg10)
            return (null, Refuse(request, "host CPU pressure is above the authorized boost limit"));
        if (!authority.AdmissionOpen)
            return (null, Refuse(request, "host admission is closed"));

        var token = Token(request, target, baseline, authority, remaining);
        return (new WorkerBoostPreview(request, target, baseline.Weight, baseline.CpuPercent,
            _envelope.CpuWeight, _envelope.CpuQuotaPercent, authority.MaxWeight, authority.MaxCpuPercent,
            remaining, pressure, now, now + PreviewValidity, token), null);
    }

    private static string Token(WorkerPriorityBoostRequest request, WorkerBoostTarget target,
        WorkerCpuPriority baseline, WorkerBoostHostAuthority authority, int remaining)
    {
        var canonical = string.Join('\n',
            request.CardId, request.Host, request.LeaseId, request.Fence.ToString(CultureInfo.InvariantCulture),
            request.RequestedWeight.ToString(CultureInfo.InvariantCulture),
            request.RequestedCpuPercent.ToString(CultureInfo.InvariantCulture),
            request.Deadline.ToString("O", CultureInfo.InvariantCulture),
            request.Duration.Ticks.ToString(CultureInfo.InvariantCulture), request.Reason,
            target.Generation, target.CgroupDirectory,
            baseline.Weight.ToString(CultureInfo.InvariantCulture),
            baseline.CpuPercent.ToString(CultureInfo.InvariantCulture),
            authority.MaxWeight.ToString(CultureInfo.InvariantCulture),
            authority.MaxCpuPercent.ToString(CultureInfo.InvariantCulture),
            remaining.ToString(CultureInfo.InvariantCulture));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }

    private static WorkerBoostReceipt Refuse(WorkerPriorityBoostRequest request, string detail)
        => new(WorkerBoostOutcome.Refused, request.CardId, request.Host, detail, request.LeaseId, request.Fence);

    private static DateTimeOffset Min(DateTimeOffset a, DateTimeOffset b) => a <= b ? a : b;

    private string JournalPath(string host)
        => Path.Combine(_journalDirectory, "priority-boost-" + WorkerCgroup.Sanitize(host) + ".json");

    private bool TryCreateJournal(BoostJournal journal)
    {
        Directory.CreateDirectory(_journalDirectory);
        try
        {
            using var stream = new FileStream(JournalPath(journal.Host), FileMode.CreateNew, FileAccess.Write);
            JsonSerializer.Serialize(stream, journal);
            stream.Flush(flushToDisk: true);
            return true;
        }
        catch (IOException) when (File.Exists(JournalPath(journal.Host)))
        {
            return false;
        }
    }

    private BoostJournal? ReadJournal(string host)
    {
        var path = JournalPath(host);
        if (!File.Exists(path)) return null;
        return JsonSerializer.Deserialize<BoostJournal>(File.ReadAllText(path));
    }

    private void DeleteJournal(string host) => File.Delete(JournalPath(host));

    internal sealed record BoostJournal(
        string CardId,
        string Host,
        string LeaseId,
        long Fence,
        string Generation,
        string CgroupDirectory,
        int OldWeight,
        int OldCpuPercent,
        int NewWeight,
        int NewCpuPercent,
        DateTimeOffset AppliedAt,
        DateTimeOffset ExpiresAt,
        double? UsageBeforeCpuSeconds,
        string RestoreAuthority,
        string Reason,
        DateTimeOffset Deadline);
}
