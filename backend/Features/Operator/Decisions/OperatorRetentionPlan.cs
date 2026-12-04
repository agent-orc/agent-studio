namespace AgentStudio.Operator;

/// <summary>Kinds of storage a host inventory reports (AGT-4301).</summary>
public enum RetentionEntryKind
{
    PreparationCopy, RunnerCache, InstanceDirectory, ShadowInstance,
    SharedLayer, Evidence, Release, Build, Other,
}

/// <summary>
/// One entry of a host's reported inventory. The plan never reads the host's
/// file system; the inventory owners (AGT-4236, AGT-4273, AGT-4276) report it.
/// </summary>
public sealed record RetentionInventoryEntry(
    string Id, RetentionEntryKind Kind, string? Owner, long Bytes, DateTime LastUsedUtc,
    int Leases = 0, int ProcessReferences = 0, IReadOnlyList<string>? References = null,
    bool Empty = false, bool CurrentRelease = false, bool ActiveBuild = false,
    DateTime? ClaimedAtUtc = null);

/// <summary>A host's inventory at one generation with measured free space.</summary>
public sealed record RetentionInventory(
    string HostId, long Generation, DateTime MeasuredAtUtc, long FreeBytes, long TotalBytes,
    IReadOnlyList<RetentionInventoryEntry> Entries,
    IReadOnlyList<string> KnownRollbackReleases);

public sealed record RetentionPlanLimits(
    int MaxCount = 40, long MaxBytes = 80L * 1024 * 1024 * 1024,
    TimeSpan? MinimumAge = null, TimeSpan? PlanLifetime = null, TimeSpan? QuarantineRetention = null)
{
    public TimeSpan Age => MinimumAge ?? TimeSpan.FromDays(2);
    public TimeSpan Lifetime => PlanLifetime ?? TimeSpan.FromMinutes(30);
    public TimeSpan Retention => QuarantineRetention ?? TimeSpan.FromDays(7);
}

public sealed record RetentionCandidate(string Id, RetentionEntryKind Kind, string Owner, long Bytes,
    DateTime LastUsedUtc, IReadOnlyList<string> References);

public sealed record RetentionExclusion(string Id, string Reason);

/// <summary>A reviewed, expiring manifest. It carries no path, shell or delete capability.</summary>
public sealed record RetentionPlan(
    string PlanId, string HostId, long Generation, DateTime CreatedAtUtc, DateTime ExpiresAtUtc,
    int MaxCount, long MaxBytes, TimeSpan MinimumAge,
    IReadOnlyList<RetentionCandidate> Candidates, IReadOnlyList<RetentionExclusion> Exclusions,
    long PredictedBytes, long MeasuredFreeBytes, long MeasuredTotalBytes);

public enum RetentionAction { Quarantine, UndoQuarantine, Delete }

public enum RetentionOutcomeStatus { Applied, Replayed, Refused }

/// <summary>
/// The attributed receipt of one human decision. Actual bytes come from the
/// measured free space after the operator's tool acted, never from the plan.
/// Restored space and observed claim resumption are separate facts.
/// </summary>
public sealed record RetentionReceipt(
    string ReceiptId, string PlanId, string HostId, RetentionAction Action, RetentionOutcomeStatus Status,
    string Actor, string Authorization, DateTime AtUtc, IReadOnlyList<string> EntryIds,
    IReadOnlyList<RetentionExclusion> Refused, bool Irreversible,
    long? FreeBytesBefore = null, long? FreeBytesAfter = null, DateTime? ClaimsResumedAtUtc = null)
{
    public long? RestoredBytes => FreeBytesBefore is { } before && FreeBytesAfter is { } after ? after - before : null;
}

/// <summary>Pure planning rules: every unknown or protected fact excludes a candidate.</summary>
public static class OperatorRetentionPlanner
{
    private static readonly RetentionEntryKind[] Reclaimable =
        [RetentionEntryKind.PreparationCopy, RetentionEntryKind.RunnerCache,
         RetentionEntryKind.InstanceDirectory, RetentionEntryKind.ShadowInstance];

    public const string ProductOwner = "agentstudio";

    public static RetentionPlan Build(RetentionInventory inventory, RetentionPlanLimits limits,
        DateTime nowUtc, bool hostAuthorized)
    {
        var planId = $"retention:{inventory.HostId}:{inventory.Generation}";
        var exclusions = new List<RetentionExclusion>();
        var candidates = new List<RetentionCandidate>();
        if (!hostAuthorized)
            exclusions.AddRange(inventory.Entries.Select(entry => new RetentionExclusion(entry.Id, "host-not-authorized")));
        else if (nowUtc - inventory.MeasuredAtUtc > limits.Lifetime || inventory.MeasuredAtUtc > nowUtc)
            exclusions.AddRange(inventory.Entries.Select(entry => new RetentionExclusion(entry.Id, "stale-inventory")));
        else
        {
            var rollbackCovered = RollbackCovered(inventory);
            long bytes = 0;
            foreach (var entry in inventory.Entries.OrderBy(e => e.LastUsedUtc).ThenBy(e => e.Id, StringComparer.Ordinal))
            {
                var reason = Exclude(entry, inventory, limits, nowUtc, rollbackCovered);
                if (reason is null && candidates.Count >= limits.MaxCount) reason = "count-ceiling";
                if (reason is null && bytes + entry.Bytes > limits.MaxBytes) reason = "byte-ceiling";
                if (reason is not null) { exclusions.Add(new(entry.Id, reason)); continue; }
                bytes += entry.Bytes;
                candidates.Add(new(entry.Id, entry.Kind, entry.Owner!, entry.Bytes, entry.LastUsedUtc,
                    entry.References ?? []));
            }
        }
        var created = nowUtc;
        var expires = Min(created + limits.Lifetime, inventory.MeasuredAtUtc + limits.Lifetime);
        return new(planId, inventory.HostId, inventory.Generation, created, expires,
            limits.MaxCount, limits.MaxBytes, limits.Age, candidates, exclusions,
            candidates.Sum(c => c.Bytes), inventory.FreeBytes, inventory.TotalBytes);
    }

    /// <summary>The current release and two known rollback releases must be reported.</summary>
    internal static bool RollbackCovered(RetentionInventory inventory)
    {
        var releases = inventory.Entries.Where(e => e.Kind == RetentionEntryKind.Release)
            .Select(e => e.Id).ToHashSet(StringComparer.Ordinal);
        return inventory.Entries.Any(e => e.Kind == RetentionEntryKind.Release && e.CurrentRelease)
            && inventory.KnownRollbackReleases.Distinct(StringComparer.Ordinal).Count(releases.Contains) >= 2;
    }

    private static string? Exclude(RetentionInventoryEntry entry, RetentionInventory inventory,
        RetentionPlanLimits limits, DateTime nowUtc, bool rollbackCovered)
    {
        if (entry.Kind == RetentionEntryKind.SharedLayer) return "shared-layer";
        if (entry.Kind == RetentionEntryKind.Evidence) return "evidence";
        if (entry.Kind == RetentionEntryKind.Release)
            return entry.CurrentRelease ? "current-release"
                : inventory.KnownRollbackReleases.Contains(entry.Id, StringComparer.Ordinal) ? "rollback-release"
                : "release-not-in-scope";
        if (entry.ActiveBuild || entry.Kind == RetentionEntryKind.Build) return "active-build";
        if (!Reclaimable.Contains(entry.Kind)) return "unknown-kind";
        if (!string.Equals(entry.Owner, ProductOwner, StringComparison.Ordinal)) return "unknown-ownership";
        if (!rollbackCovered) return "incomplete-rollback-coverage";
        if (entry.Leases > 0) return "leased";
        if (entry.ProcessReferences > 0) return "process-reference";
        if (entry.References is { Count: > 0 }) return "referenced";
        if (entry.ClaimedAtUtc is { } claimed && nowUtc - claimed < limits.Age) return "newly-claimed";
        if (nowUtc - entry.LastUsedUtc < limits.Age) return "recently-used";
        // Only empty instance directories qualify; directories with content stay.
        if (entry.Kind == RetentionEntryKind.InstanceDirectory && !entry.Empty) return "instance-has-content";
        return null;
    }

    /// <summary>
    /// Recheck immediately before action: only plan candidates that the fresh
    /// inventory still reports unchanged and eligible remain actionable.
    /// </summary>
    public static (IReadOnlyList<RetentionCandidate> Actionable, IReadOnlyList<RetentionExclusion> Refused) Recheck(
        RetentionPlan plan, RetentionInventory fresh, RetentionPlanLimits limits, DateTime nowUtc)
    {
        if (nowUtc > plan.ExpiresAtUtc)
            return ([], plan.Candidates.Select(c => new RetentionExclusion(c.Id, "plan-expired")).ToArray());
        if (!string.Equals(fresh.HostId, plan.HostId, StringComparison.Ordinal) || fresh.Generation < plan.Generation)
            return ([], plan.Candidates.Select(c => new RetentionExclusion(c.Id, "inventory-mismatch")).ToArray());
        var current = Build(fresh, limits with { MaxCount = int.MaxValue, MaxBytes = long.MaxValue }, nowUtc, hostAuthorized: true);
        var eligible = current.Candidates.ToDictionary(c => c.Id, StringComparer.Ordinal);
        var reasons = current.Exclusions.ToDictionary(e => e.Id, e => e.Reason, StringComparer.Ordinal);
        var actionable = new List<RetentionCandidate>();
        var refused = new List<RetentionExclusion>();
        foreach (var candidate in plan.Candidates)
        {
            if (!eligible.TryGetValue(candidate.Id, out var now))
                refused.Add(new(candidate.Id, reasons.GetValueOrDefault(candidate.Id) ?? "no-longer-reported"));
            else if (now.Bytes != candidate.Bytes || now.LastUsedUtc != candidate.LastUsedUtc)
                refused.Add(new(candidate.Id, "changed-since-plan"));
            else actionable.Add(candidate);
        }
        return (actionable, refused);
    }

    private static DateTime Min(DateTime a, DateTime b) => a < b ? a : b;
}

/// <summary>
/// Captures human receipts for one plan. Quarantine is reversible within
/// retention; deletion needs a separate authorization and is recorded as
/// irreversible. Replays return the earlier receipt and never purge twice.
/// </summary>
public sealed class OperatorRetentionLedger(RetentionPlanLimits limits)
{
    private readonly object _gate = new();
    private readonly List<RetentionReceipt> _receipts = [];
    private readonly Dictionary<string, (string PlanId, DateTime QuarantinedAtUtc)> _quarantined = new(StringComparer.Ordinal);
    private readonly HashSet<string> _purged = new(StringComparer.Ordinal);

    public IReadOnlyList<RetentionReceipt> Receipts { get { lock (_gate) return _receipts.ToArray(); } }

    public RetentionReceipt ConfirmQuarantine(RetentionPlan plan, RetentionInventory fresh, string actor,
        string authorization, DateTime nowUtc, long? freeBytesAfter = null, DateTime? claimsResumedAtUtc = null)
    {
        lock (_gate)
        {
            if (Find(plan.PlanId, RetentionAction.Quarantine) is { } earlier) return Replay(earlier, nowUtc);
            var (actionable, refused) = OperatorRetentionPlanner.Recheck(plan, fresh, limits, nowUtc);
            var ids = actionable.Select(c => c.Id).Where(id => !_purged.Contains(id) && !_quarantined.ContainsKey(id)).ToArray();
            foreach (var id in ids) _quarantined[id] = (plan.PlanId, nowUtc);
            return Record(plan, RetentionAction.Quarantine, ids.Length > 0 ? RetentionOutcomeStatus.Applied : RetentionOutcomeStatus.Refused,
                actor, authorization, nowUtc, ids, refused, irreversible: false, fresh.FreeBytes, freeBytesAfter, claimsResumedAtUtc);
        }
    }

    /// <summary>Restores only entries still quarantined by this plan, still owned and within retention.</summary>
    public RetentionReceipt Undo(RetentionPlan plan, RetentionInventory fresh, string actor, string authorization, DateTime nowUtc)
    {
        lock (_gate)
        {
            if (Find(plan.PlanId, RetentionAction.UndoQuarantine) is { } earlier) return Replay(earlier, nowUtc);
            var owned = fresh.Entries.Where(e => string.Equals(e.Owner, OperatorRetentionPlanner.ProductOwner, StringComparison.Ordinal))
                .Select(e => e.Id).ToHashSet(StringComparer.Ordinal);
            var restored = new List<string>();
            var refused = new List<RetentionExclusion>();
            foreach (var (id, entry) in _quarantined.Where(q => q.Value.PlanId == plan.PlanId).ToArray())
            {
                if (nowUtc - entry.QuarantinedAtUtc > limits.Retention) refused.Add(new(id, "retention-elapsed"));
                else if (!owned.Contains(id)) refused.Add(new(id, "no-longer-owned"));
                else { _quarantined.Remove(id); restored.Add(id); }
            }
            return Record(plan, RetentionAction.UndoQuarantine, restored.Count > 0 ? RetentionOutcomeStatus.Applied : RetentionOutcomeStatus.Refused,
                actor, authorization, nowUtc, restored, refused, irreversible: false, fresh.FreeBytes, null, null);
        }
    }

    /// <summary>
    /// Permanent deletion of quarantined entries; requires its own authorization distinct from quarantine.
    /// Every quarantined entry is rechecked against a fresh inventory immediately before purging:
    /// an entry whose ownership became unknown, that gained a lease or reference, or that is now
    /// protected stays quarantined and is refused with its reason.
    /// </summary>
    public RetentionReceipt AuthorizeDeletion(RetentionPlan plan, RetentionInventory fresh, string actor, string deletionAuthorization,
        DateTime nowUtc, long? freeBytesBefore = null, long? freeBytesAfter = null, DateTime? claimsResumedAtUtc = null)
    {
        lock (_gate)
        {
            if (Find(plan.PlanId, RetentionAction.Delete) is { } earlier) return Replay(earlier, nowUtc);
            var quarantine = Find(plan.PlanId, RetentionAction.Quarantine);
            var refusal = string.IsNullOrWhiteSpace(actor) || string.IsNullOrWhiteSpace(deletionAuthorization) ? "missing-attribution"
                : quarantine is null ? "not-quarantined"
                : string.Equals(quarantine.Authorization, deletionAuthorization, StringComparison.Ordinal) ? "deletion-needs-separate-authorization"
                : !string.Equals(fresh.HostId, plan.HostId, StringComparison.Ordinal) || fresh.Generation < plan.Generation ? "inventory-mismatch"
                : null;
            if (refusal is not null)
                return Record(plan, RetentionAction.Delete, RetentionOutcomeStatus.Refused, actor, deletionAuthorization, nowUtc,
                    [], [new(plan.PlanId, refusal)], irreversible: true, freeBytesBefore, freeBytesAfter, claimsResumedAtUtc, keep: false);
            var current = OperatorRetentionPlanner.Build(fresh,
                limits with { MaxCount = int.MaxValue, MaxBytes = long.MaxValue }, nowUtc, hostAuthorized: true);
            var eligible = current.Candidates.Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
            var reasons = current.Exclusions.ToDictionary(e => e.Id, e => e.Reason, StringComparer.Ordinal);
            var ids = new List<string>();
            var refused = new List<RetentionExclusion>();
            foreach (var id in _quarantined.Where(q => q.Value.PlanId == plan.PlanId).Select(q => q.Key)
                .Where(id => !_purged.Contains(id)).OrderBy(id => id, StringComparer.Ordinal).ToArray())
            {
                if (eligible.Contains(id)) ids.Add(id);
                else refused.Add(new(id, reasons.GetValueOrDefault(id) ?? "no-longer-reported"));
            }
            if (ids.Count == 0)
                return Record(plan, RetentionAction.Delete, RetentionOutcomeStatus.Refused, actor, deletionAuthorization, nowUtc,
                    [], refused, irreversible: true, freeBytesBefore, freeBytesAfter, claimsResumedAtUtc, keep: false);
            foreach (var id in ids) { _purged.Add(id); _quarantined.Remove(id); }
            return Record(plan, RetentionAction.Delete, RetentionOutcomeStatus.Applied,
                actor, deletionAuthorization, nowUtc, ids, refused, irreversible: true, freeBytesBefore, freeBytesAfter, claimsResumedAtUtc);
        }
    }

    private RetentionReceipt? Find(string planId, RetentionAction action)
        => _receipts.LastOrDefault(r => r.PlanId == planId && r.Action == action && r.Status == RetentionOutcomeStatus.Applied);

    private static RetentionReceipt Replay(RetentionReceipt earlier, DateTime nowUtc)
        => earlier with { Status = RetentionOutcomeStatus.Replayed, AtUtc = nowUtc };

    private RetentionReceipt Record(RetentionPlan plan, RetentionAction action, RetentionOutcomeStatus status, string actor,
        string authorization, DateTime nowUtc, IReadOnlyList<string> ids, IReadOnlyList<RetentionExclusion> refused,
        bool irreversible, long? before, long? after, DateTime? claims, bool keep = true)
    {
        var receipt = new RetentionReceipt($"{plan.PlanId}:{action}:{_receipts.Count + 1}", plan.PlanId, plan.HostId,
            action, status, actor, authorization, nowUtc, ids, refused, irreversible, before, after, claims);
        if (keep) _receipts.Add(receipt);
        return receipt;
    }
}
