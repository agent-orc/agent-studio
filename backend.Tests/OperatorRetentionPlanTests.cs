using AgentStudio.Operator;
using Xunit;

namespace AgentStudio.Tests;

public sealed class OperatorRetentionPlanTests
{
    private const long GB = 1_000_000_000;
    private static readonly DateTime Now = new(2026, 11, 27, 23, 5, 0, DateTimeKind.Utc);
    private static readonly RetentionPlanLimits Limits = new(MaxCount: 40, MaxBytes: 200 * GB);
    private const string Owner = OperatorRetentionPlanner.ProductOwner;

    private static RetentionInventory Fixture(long generation = 7, DateTime? measured = null,
        IEnumerable<RetentionInventoryEntry>? extra = null, string[]? rollbacks = null)
    {
        var old = Now.AddDays(-10);
        var entries = new List<RetentionInventoryEntry>
        {
            new("layer-base", RetentionEntryKind.SharedLayer, Owner, 5 * GB, old),
            new("release-current", RetentionEntryKind.Release, Owner, GB, Now, CurrentRelease: true),
            new("release-r1", RetentionEntryKind.Release, Owner, GB, old),
            new("release-r2", RetentionEntryKind.Release, Owner, GB, old),
            new("evidence-batch-1", RetentionEntryKind.Evidence, Owner, GB, old),
            new("build-live", RetentionEntryKind.Build, Owner, GB, old, ActiveBuild: true),
            new("cache-live", RetentionEntryKind.RunnerCache, Owner, 2 * GB, old, Leases: 1),
            new("cache-claimed", RetentionEntryKind.RunnerCache, Owner, 2 * GB, old, ClaimedAtUtc: Now.AddMinutes(-3)),
            new("instance-empty", RetentionEntryKind.InstanceDirectory, Owner, 0, old, Empty: true),
            new("instance-content", RetentionEntryKind.InstanceDirectory, Owner, GB, old),
            new("shadow-unknown", RetentionEntryKind.ShadowInstance, null, 7_800_000_000, old),
            new("copy-referenced", RetentionEntryKind.PreparationCopy, Owner, GB, old, References: ["AGT-1"]),
            new("copy-process", RetentionEntryKind.PreparationCopy, Owner, GB, old, ProcessReferences: 1),
            new("copy-recent", RetentionEntryKind.PreparationCopy, Owner, GB, Now.AddHours(-1)),
        };
        for (var i = 0; i < 3; i++)
            entries.Add(new($"copy-{i}", RetentionEntryKind.PreparationCopy, Owner, 2 * GB, old.AddMinutes(i)));
        entries.AddRange(extra ?? []);
        return new("runner-1", generation, measured ?? Now.AddMinutes(-1), 5 * GB, 100 * GB, entries,
            rollbacks ?? ["release-r1", "release-r2"]);
    }

    [Fact]
    public void Plan_names_only_owned_unreferenced_old_entries_and_protects_the_rest()
    {
        var plan = OperatorRetentionPlanner.Build(Fixture(), Limits, Now, hostAuthorized: true);
        Assert.Equal(["copy-0", "copy-1", "copy-2", "instance-empty"], plan.Candidates.Select(c => c.Id).Order());
        Assert.Equal(6 * GB, plan.PredictedBytes);
        Assert.Equal(5 * GB, plan.MeasuredFreeBytes);
        Assert.Equal(7, plan.Generation);
        Assert.True(plan.ExpiresAtUtc > Now);
        var reasons = plan.Exclusions.ToDictionary(e => e.Id, e => e.Reason);
        Assert.Equal("shared-layer", reasons["layer-base"]);
        Assert.Equal("current-release", reasons["release-current"]);
        Assert.Equal("rollback-release", reasons["release-r1"]);
        Assert.Equal("evidence", reasons["evidence-batch-1"]);
        Assert.Equal("active-build", reasons["build-live"]);
        Assert.Equal("leased", reasons["cache-live"]);
        Assert.Equal("newly-claimed", reasons["cache-claimed"]);
        Assert.Equal("instance-has-content", reasons["instance-content"]);
        Assert.Equal("unknown-ownership", reasons["shadow-unknown"]);
        Assert.Equal("referenced", reasons["copy-referenced"]);
        Assert.Equal("process-reference", reasons["copy-process"]);
        Assert.Equal("recently-used", reasons["copy-recent"]);
    }

    [Fact]
    public void Ceilings_stale_data_missing_rollback_and_unauthorized_host_exclude_candidates()
    {
        var capped = OperatorRetentionPlanner.Build(Fixture(), Limits with { MaxCount = 2 }, Now, true);
        Assert.Equal(2, capped.Candidates.Count);
        Assert.Contains(capped.Exclusions, e => e.Reason == "count-ceiling");
        var bytes = OperatorRetentionPlanner.Build(Fixture(), Limits with { MaxBytes = 3 * GB }, Now, true);
        Assert.Contains(bytes.Exclusions, e => e.Reason == "byte-ceiling");
        Assert.True(bytes.PredictedBytes <= 3 * GB);
        Assert.Empty(OperatorRetentionPlanner.Build(Fixture(measured: Now.AddHours(-2)), Limits, Now, true).Candidates);
        var oneRollback = OperatorRetentionPlanner.Build(Fixture(rollbacks: ["release-r1"]), Limits, Now, true);
        Assert.Empty(oneRollback.Candidates);
        Assert.Contains(oneRollback.Exclusions, e => e.Reason == "incomplete-rollback-coverage");
        Assert.Empty(OperatorRetentionPlanner.Build(Fixture(), Limits, Now, hostAuthorized: false).Candidates);
    }

    [Fact]
    public void Recheck_before_action_drops_entries_claimed_or_changed_since_the_plan()
    {
        var plan = OperatorRetentionPlanner.Build(Fixture(), Limits, Now, true);
        var later = Now.AddMinutes(5);
        var fresh = Fixture(generation: 8, extra: []) with
        {
            Entries = Fixture().Entries.Select(e => e.Id switch
            {
                "copy-0" => e with { Leases = 1 },
                "copy-1" => e with { Bytes = e.Bytes + 1 },
                _ => e,
            }).Where(e => e.Id != "copy-2").ToArray(),
        };
        var (actionable, refused) = OperatorRetentionPlanner.Recheck(plan, fresh, Limits, later);
        Assert.Equal(["instance-empty"], actionable.Select(c => c.Id));
        var reasons = refused.ToDictionary(r => r.Id, r => r.Reason);
        Assert.Equal("leased", reasons["copy-0"]);
        Assert.Equal("changed-since-plan", reasons["copy-1"]);
        Assert.Equal("no-longer-reported", reasons["copy-2"]);
        Assert.Empty(OperatorRetentionPlanner.Recheck(plan, fresh, Limits, plan.ExpiresAtUtc.AddSeconds(1)).Actionable);
    }

    [Fact]
    public void Quarantine_undo_and_separate_irreversible_deletion_are_attributed_and_replay_safe()
    {
        var inventory = Fixture();
        var plan = OperatorRetentionPlanner.Build(inventory, Limits, Now, true);
        var ledger = new OperatorRetentionLedger(Limits);
        var quarantine = ledger.ConfirmQuarantine(plan, inventory, "operator-a", "auth-q", Now,
            freeBytesAfter: 18 * GB, claimsResumedAtUtc: null);
        Assert.Equal(RetentionOutcomeStatus.Applied, quarantine.Status);
        Assert.False(quarantine.Irreversible);
        Assert.Equal(13 * GB, quarantine.RestoredBytes);
        Assert.Null(quarantine.ClaimsResumedAtUtc);
        Assert.Equal(RetentionOutcomeStatus.Replayed,
            ledger.ConfirmQuarantine(plan, inventory, "operator-a", "auth-q", Now).Status);

        Assert.Equal("deletion-needs-separate-authorization", Assert.Single(
            ledger.AuthorizeDeletion(plan, inventory, "operator-a", "auth-q", Now).Refused).Reason);

        // Undo restores only still-owned entries; copy-1 lost its owner.
        var undoInventory = inventory with
        {
            Entries = inventory.Entries.Select(e => e.Id == "copy-1" ? e with { Owner = null } : e).ToArray(),
        };
        var undo = ledger.Undo(plan, undoInventory, "operator-a", "auth-u", Now.AddHours(1));
        Assert.DoesNotContain("copy-1", undo.EntryIds);
        Assert.Equal("no-longer-owned", Assert.Single(undo.Refused).Reason);

        // Deletion rechecks a fresh inventory: copy-1 still has no known owner, so it is refused and stays quarantined.
        var later = Now.AddHours(2);
        var unowned = undoInventory with { MeasuredAtUtc = later, Generation = inventory.Generation + 1 };
        var blocked = ledger.AuthorizeDeletion(plan, unowned, "operator-b", "auth-delete", later);
        Assert.Equal(RetentionOutcomeStatus.Refused, blocked.Status);
        Assert.Empty(blocked.EntryIds);
        Assert.Equal("unknown-ownership", Assert.Single(blocked.Refused, r => r.Id == "copy-1").Reason);
        var leased = inventory with
        {
            MeasuredAtUtc = later, Generation = inventory.Generation + 1,
            Entries = inventory.Entries.Select(e => e.Id == "copy-1" ? e with { Leases = 1 } : e).ToArray(),
        };
        Assert.Equal("leased", Assert.Single(
            ledger.AuthorizeDeletion(plan, leased, "operator-b", "auth-delete", later).Refused, r => r.Id == "copy-1").Reason);

        var owned = inventory with { MeasuredAtUtc = later, Generation = inventory.Generation + 1 };
        var delete = ledger.AuthorizeDeletion(plan, owned, "operator-b", "auth-delete", later,
            freeBytesBefore: 5 * GB, freeBytesAfter: 7 * GB, claimsResumedAtUtc: later.AddMinutes(7));
        Assert.True(delete.Irreversible);
        Assert.Equal(["copy-1"], delete.EntryIds);
        Assert.Equal(2 * GB, delete.RestoredBytes);
        Assert.NotNull(delete.ClaimsResumedAtUtc);
        var replay = ledger.AuthorizeDeletion(plan, owned, "operator-b", "auth-delete", Now.AddHours(3));
        Assert.Equal(RetentionOutcomeStatus.Replayed, replay.Status);
        Assert.Single(ledger.Receipts, r => r.Action == RetentionAction.Delete && r.Status == RetentionOutcomeStatus.Applied);
    }

    [Fact]
    public void Undo_after_retention_restores_nothing()
    {
        var inventory = Fixture();
        var plan = OperatorRetentionPlanner.Build(inventory, Limits, Now, true);
        var ledger = new OperatorRetentionLedger(Limits);
        ledger.ConfirmQuarantine(plan, inventory, "operator-a", "auth-q", Now);
        var undo = ledger.Undo(plan, inventory, "operator-a", "auth-u", Now + Limits.Retention + TimeSpan.FromHours(1));
        Assert.Empty(undo.EntryIds);
        Assert.All(undo.Refused, r => Assert.Equal("retention-elapsed", r.Reason));
    }
}
