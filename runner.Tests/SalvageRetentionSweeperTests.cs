using System.Text.Json;
using AgentRunner;
using AgentStudio.TaskServer.Contracts;
using Xunit;

namespace AgentRunner.Tests;

/// <summary>The retention sweep over a real salvage directory and a real Git origin (AGT-2999).</summary>
public sealed class SalvageRetentionSweeperTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 9, 29, 12, 0, 0, DateTimeKind.Utc);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "salvage-sweep-" + Guid.NewGuid().ToString("N"));
    private readonly string _salvage;
    private readonly string _state;
    private readonly string _workDir;
    private readonly List<string> _logs = [];
    private readonly TarballFixtureIdentities _identities = new();

    public SalvageRetentionSweeperTests()
    {
        _salvage = Path.Combine(_root, "salvage");
        _state = Path.Combine(_root, "state");
        _workDir = Path.Combine(_root, "work");
        Directory.CreateDirectory(_salvage);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task Off_mode_refreshes_inventory_at_intervals_without_sweeping()
    {
        var now = Now;
        var clockReads = 0;
        var waits = new List<TimeSpan>();
        var observedAt = new List<DateTime>();
        using var shutdown = new CancellationTokenSource();
        SalvageRetentionSweeper? sweeper = null;
        sweeper = new SalvageRetentionSweeper(
            Options(SalvageRetentionSweeper.ModeOff),
            new FixedCards(Cards()),
            null,
            () => [],
            _logs.Add,
            () => ++clockReads <= 100 ? now : throw new InvalidOperationException("timer spun without waiting"),
            (wait, ct) =>
            {
                waits.Add(wait);
                observedAt.Add(sweeper!.Current!.ObservedAt);
                if (waits.Count == 3)
                {
                    shutdown.Cancel();
                    return Task.FromCanceled(ct);
                }
                now += wait;
                return Task.CompletedTask;
            });

        await sweeper.RunAsync(shutdown.Token);

        Assert.Equal([SalvageRetentionSweeper.InitialDelay,
            SalvageRetentionSweeper.InventoryInterval,
            SalvageRetentionSweeper.InventoryInterval], waits);
        Assert.Equal([Now, Now.AddMinutes(5), Now.AddMinutes(20)], observedAt);
        Assert.Null(sweeper.Current!.LastSweep);
        Assert.DoesNotContain(_logs, line => line.StartsWith("salvage-retention sweep mode=", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(SalvageRetentionSweeper.ModeApply)]
    [InlineData(SalvageRetentionSweeper.ModeReport)]
    public async Task Enabled_modes_advance_the_sweep_deadline_after_each_sweep(string mode)
    {
        var now = Now;
        var clockReads = 0;
        var waits = new List<TimeSpan>();
        using var shutdown = new CancellationTokenSource();
        var sweeper = new SalvageRetentionSweeper(
            Options(mode, sweepHours: 1),
            new FixedCards(Cards()),
            null,
            () => [],
            _logs.Add,
            () => ++clockReads <= 100 ? now : throw new InvalidOperationException("timer spun without waiting"),
            (wait, ct) =>
            {
                waits.Add(wait);
                if (waits.Count == 6)
                {
                    shutdown.Cancel();
                    return Task.FromCanceled(ct);
                }
                now += wait;
                return Task.CompletedTask;
            });

        await sweeper.RunAsync(shutdown.Token);

        Assert.Equal([SalvageRetentionSweeper.InitialDelay,
            SalvageRetentionSweeper.InventoryInterval,
            SalvageRetentionSweeper.InventoryInterval,
            SalvageRetentionSweeper.InventoryInterval,
            SalvageRetentionSweeper.InventoryInterval,
            SalvageRetentionSweeper.InventoryInterval], waits);
        Assert.Equal(2, _logs.Count(line => line.StartsWith($"salvage-retention sweep mode={mode} ", StringComparison.Ordinal)));
        Assert.Equal(Now.AddMinutes(65), sweeper.Current!.LastSweep!.StartedAt);
    }

    [Theory]
    [InlineData(SalvageRetentionSweeper.ModeApply, 1)]
    [InlineData(SalvageRetentionSweeper.ModeReport, 0)]
    [InlineData(SalvageRetentionSweeper.ModeOff, 0)]
    public async Task Repository_maintenance_runs_in_apply_mode_even_when_the_worktree_sweep_fails(string mode, int expected)
    {
        var now = Now;
        var waits = 0;
        var maintained = 0;
        using var shutdown = new CancellationTokenSource();
        var sweeper = new SalvageRetentionSweeper(
            Options(mode), new FixedCards(Cards()), null, () => [], _logs.Add, () => now,
            (wait, ct) =>
            {
                if (++waits == 2)
                {
                    shutdown.Cancel();
                    return Task.FromCanceled(ct);
                }
                now += wait;
                return Task.CompletedTask;
            },
            worktreeSweep: _ => throw new HttpRequestException("Task Server unreachable"),
            repositoryMaintenance: _ => { maintained++; return Task.CompletedTask; });

        await sweeper.RunAsync(shutdown.Token);

        Assert.Equal(expected, maintained);
    }

    [Fact]
    public async Task Apply_deletes_expired_and_over_cap_tarballs_and_logs_each_with_its_size()
    {
        Write("PROJ-002-AGT-1-0100.tgz", 100, Now.AddDays(-40));
        Write("PROJ-002-AGT-1-0200.tgz", 200, Now.AddDays(-39));
        Write("AGT-2-0100.tgz", 10, Now.AddDays(-10));
        Write("AGT-2-0200.tgz", 20, Now.AddDays(-9));
        Write("AGT-2-0300.tgz", 30, Now.AddDays(-8));
        Write("AGT-2-0400.tgz", 40, Now.AddDays(-7));
        Write("AGT-3-0100.tgz", 5, Now.AddDays(-50));
        Write("snap.sh", 1, Now.AddDays(-80));
        var sweeper = Sweeper(
            Cards(
                new SalvageCardFacts("AGT-1", SalvageCardLifecycle.Terminal, Now.AddDays(-20)),
                new SalvageCardFacts("AGT-2", SalvageCardLifecycle.Open, null),
                new SalvageCardFacts("AGT-3", SalvageCardLifecycle.Terminal, Now.AddDays(-2))));

        var sweep = await sweeper.SweepOnceAsync(CancellationToken.None);

        Assert.Equal(
            ["AGT-2-0200.tgz", "AGT-2-0300.tgz", "AGT-2-0400.tgz", "AGT-3-0100.tgz", "snap.sh"],
            Directory.EnumerateFiles(_salvage).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.Equal(3, sweep.TarballsDeleted);
        Assert.Equal(310, sweep.TarballBytesDeleted);
        Assert.Equal("completed", sweep.Status);
        Assert.Contains(_logs, line => line ==
            "salvage-retention deleted kind=tarball entry=PROJ-002-AGT-1-0200.tgz card=AGT-1 bytes=200 reason=retention-elapsed");
        Assert.Contains(_logs, line => line ==
            "salvage-retention deleted kind=tarball entry=AGT-2-0100.tgz card=AGT-2 bytes=10 reason=over-per-card-limit");
        Assert.Contains(_logs, line => line.StartsWith(
            "salvage-retention sweep mode=apply status=completed tarballs=7 tarballsEligible=3 tarballsDeleted=3 bytesDeleted=310",
            StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(SalvageRetentionSweeper.ModeApply, false)]
    [InlineData(SalvageRetentionSweeper.ModeReport, false)]
    [InlineData(SalvageRetentionSweeper.ModeApply, true)]
    public async Task Sweep_counts_and_keeps_tarballs_without_creation_time(string mode, bool afterClaim)
    {
        Write("AGT-1-0100.tgz", 100, Now.AddDays(-40));
        Write("AGT-1-0200.tgz", 200, Now.AddDays(-39));
        var claims = 0;
        SalvageTarballIdentity? ReadIdentity(string path, out bool missingBirthTime)
        {
            var claimed = Path.GetDirectoryName(path) != _salvage;
            if (claimed) claims++;
            var file = new SalvageTarballIdentity.LinuxStatus
            {
                // STATX_TYPE and STATX_INO, with STATX_BTIME only before the simulated loss.
                Mask = afterClaim && !claimed ? 0x901u : 0x101u,
                Mode = 0x8000,
                Inode = 42,
                BirthSeconds = 123,
            };
            return SalvageTarballIdentity.FromLinuxStatus(file, out missingBirthTime);
        }

        var sweeper = new SalvageRetentionSweeper(
            Options(mode),
            new FixedCards(Cards(new SalvageCardFacts("AGT-1", SalvageCardLifecycle.Terminal, Now.AddDays(-20)))),
            null, () => [], _logs.Add, () => Now, readIdentity: ReadIdentity);

        var sweep = await sweeper.SweepOnceAsync(CancellationToken.None);

        Assert.Equal(2, sweep.TarballsInspected);
        Assert.Equal(afterClaim ? 2 : 0, claims);
        Assert.Equal(afterClaim ? 2 : 0, sweep.TarballsEligible);
        Assert.Equal(0, sweep.TarballsDeleted);
        Assert.Equal(0, sweep.TarballBytesDeleted);
        Assert.Equal(0, sweep.Failures);
        Assert.Equal(["AGT-1-0100.tgz", "AGT-1-0200.tgz"],
            Directory.EnumerateFileSystemEntries(_salvage).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        const string reason = "kept 2 tarballs because the file system reports no creation time";
        Assert.Equal(reason, sweep.Error);
        Assert.Contains(reason, Assert.Single(_logs), StringComparison.Ordinal);
        Assert.Equal(sweep, Sweeper(Cards()).RefreshInventory().LastSweep);
    }

    [Fact]
    public async Task Report_mode_logs_candidates_and_deletes_nothing()
    {
        Write("AGT-1-0100.tgz", 100, Now.AddDays(-40));
        var sweeper = Sweeper(
            Cards(new SalvageCardFacts("AGT-1", SalvageCardLifecycle.Terminal, Now.AddDays(-20))),
            mode: SalvageRetentionSweeper.ModeReport);

        var sweep = await sweeper.SweepOnceAsync(CancellationToken.None);

        Assert.True(File.Exists(Path.Combine(_salvage, "AGT-1-0100.tgz")));
        Assert.Equal(1, sweep.TarballsEligible);
        Assert.Equal(100, sweep.TarballBytesEligible);
        Assert.Equal(0, sweep.TarballsDeleted);
        Assert.Contains(_logs, line => line ==
            "salvage-retention would-delete kind=tarball entry=AGT-1-0100.tgz card=AGT-1 bytes=100 reason=retention-elapsed");
    }

    [Theory]
    [InlineData(SalvageRetentionSweeper.ModeApply)]
    [InlineData(SalvageRetentionSweeper.ModeReport)]
    public async Task Tarballs_must_be_a_day_old_at_inventory_for_both_deletion_rules(string mode)
    {
        var cutoff = Now.AddDays(-1);
        Write("AGT-1-0100.tgz", 10, cutoff.AddSeconds(1));
        Write("AGT-1-0200.tgz", 20, cutoff);
        // The oldest of four open-card snapshots exceeds the per-card limit.
        for (var index = 0; index < 4; index++)
            Write($"AGT-2-000{index}.tgz", 10, cutoff.AddSeconds(index + 1));
        var now = Now;
        var sweeper = new SalvageRetentionSweeper(
            Options(mode),
            new FixedCards(Cards(
                new SalvageCardFacts("AGT-1", SalvageCardLifecycle.Terminal, Now.AddDays(-20)),
                new SalvageCardFacts("AGT-2", SalvageCardLifecycle.Open, null))),
            null,
            () =>
            {
                now = Now.AddMinutes(1);
                return [];
            },
            _logs.Add,
            () => now,
            readIdentity: _identities.Read);

        var sweep = await sweeper.SweepOnceAsync(CancellationToken.None);

        Assert.Equal(1, sweep.TarballsEligible);
        Assert.Equal(20, sweep.TarballBytesEligible);
        Assert.Equal(mode == SalvageRetentionSweeper.ModeApply ? 1 : 0, sweep.TarballsDeleted);
        Assert.True(File.Exists(Path.Combine(_salvage, "AGT-1-0100.tgz")));
        Assert.True(File.Exists(Path.Combine(_salvage, "AGT-2-0000.tgz")));
    }

    [Theory]
    [InlineData(100, 0, false)]
    [InlineData(200, -40, false)]
    [InlineData(100, -40, true)]
    public async Task Sweep_keeps_a_replacement_snapshot_written_after_inventory(int bytes, int days, bool publishByRename)
    {
        const string name = "AGT-1-0100.tgz";
        Write(name, 100, Now.AddDays(-40));
        var replaced = false;
        var sweeper = Sweeper(
            Cards(new SalvageCardFacts("AGT-1", SalvageCardLifecycle.Terminal, Now.AddDays(-20))),
            activeCardKeys: () =>
            {
                if (!replaced)
                {
                    Write(publishByRename ? "incoming" : name, bytes, Now.AddDays(days));
                    if (publishByRename)
                    {
                        File.Move(Path.Combine(_salvage, "incoming"), Path.Combine(_salvage, name), overwrite: true);
                        _identities.Replaced(name);
                    }
                    replaced = true;
                }
                return [];
            });

        var sweep = await sweeper.SweepOnceAsync(CancellationToken.None);

        Assert.Equal(0, sweep.TarballsDeleted);
        Assert.Equal(1, sweep.Failures);
        Assert.Equal(0, sweep.TarballBytesDeleted);
        Assert.Equal(new byte[bytes], File.ReadAllBytes(Path.Combine(_salvage, name)));
    }

    [Fact]
    public async Task Apply_restores_an_interrupted_claim_without_overwriting_a_later_publication()
    {
        const string name = "AGT-1-0100.tgz";
        var path = Path.Combine(_salvage, name);
        var claim = Directory.CreateDirectory(Path.Combine(_salvage, $".salvage-claim-{Guid.NewGuid():N}"));
        var marker = Path.Combine(claim.FullName, ".lock");
        File.WriteAllText(marker, "");
        var claimed = Path.Combine(claim.FullName, name);
        File.WriteAllText(claimed, "replacement");
        var cards = Cards(new SalvageCardFacts("AGT-1", SalvageCardLifecycle.Terminal, Now.AddDays(-20)));

        using (File.Open(marker, FileMode.Open, FileAccess.Write, FileShare.None))
            await Sweeper(cards).SweepOnceAsync(CancellationToken.None);
        Assert.False(File.Exists(path));
        await Sweeper(cards, SalvageRetentionSweeper.ModeReport).SweepOnceAsync(CancellationToken.None);
        Assert.False(File.Exists(path));

        File.WriteAllText(path, "newer");
        var collision = await Sweeper(Cards()).SweepOnceAsync(CancellationToken.None);
        Assert.Equal(1, collision.Failures);
        Assert.Equal("newer", File.ReadAllText(path));
        Assert.Equal("replacement", File.ReadAllText(claimed));

        File.Delete(path);
        var retry = await Sweeper(cards).SweepOnceAsync(CancellationToken.None);
        Assert.Equal(0, retry.Failures);
        Assert.Equal(0, retry.TarballsDeleted);
        Assert.Equal("replacement", File.ReadAllText(path));
        Assert.Single(Directory.EnumerateFileSystemEntries(_salvage));
    }

    [Fact]
    public async Task A_run_that_starts_while_facts_are_collected_still_protects_its_card()
    {
        Write("AGT-1-0100.tgz", 100, Now.AddDays(-40));
        Write("AGT-2-0100.tgz", 100, Now.AddDays(-40));
        var reads = 0;
        var sweeper = Sweeper(
            Cards(
                new SalvageCardFacts("AGT-1", SalvageCardLifecycle.Terminal, Now.AddDays(-20)),
                new SalvageCardFacts("AGT-2", SalvageCardLifecycle.Terminal, Now.AddDays(-20))),
            activeCardKeys: () => ++reads == 1 ? ["agt-2"] : ["AGT-1", "AGT-2"]);

        var sweep = await sweeper.SweepOnceAsync(CancellationToken.None);

        Assert.True(File.Exists(Path.Combine(_salvage, "AGT-1-0100.tgz")));
        Assert.True(File.Exists(Path.Combine(_salvage, "AGT-2-0100.tgz")));
        Assert.Equal(2, sweep.ProtectedByActiveRun);
        Assert.Equal(0, sweep.TarballsDeleted);
    }

    [Fact]
    public async Task A_run_admitted_between_tarball_deletions_protects_the_remaining_card()
    {
        Write("AGT-1-0100.tgz", 100, Now.AddDays(-40));
        Write("AGT-2-0100.tgz", 200, Now.AddDays(-40));
        var active = new HashSet<string>(StringComparer.Ordinal);
        var sweeper = new SalvageRetentionSweeper(
            Options(),
            new FixedCards(Cards(
                new SalvageCardFacts("AGT-1", SalvageCardLifecycle.Terminal, Now.AddDays(-20)),
                new SalvageCardFacts("AGT-2", SalvageCardLifecycle.Terminal, Now.AddDays(-20)))),
            null,
            () => active.ToArray(),
            line =>
            {
                _logs.Add(line);
                if (line.StartsWith("salvage-retention deleted kind=tarball entry=AGT-1-", StringComparison.Ordinal))
                    active.Add("AGT-2");
                else if (line.StartsWith("salvage-retention deleted kind=tarball entry=AGT-2-", StringComparison.Ordinal))
                    active.Add("AGT-1");
            },
            () => Now,
            readIdentity: _identities.Read);

        var sweep = await sweeper.SweepOnceAsync(CancellationToken.None);

        Assert.Single(Directory.EnumerateFiles(_salvage, "*.tgz"));
        Assert.Equal(active.Single() + "-0100.tgz", Path.GetFileName(Directory.EnumerateFiles(_salvage, "*.tgz").Single()));
        Assert.Equal(1, sweep.TarballsDeleted);
        Assert.Equal(1, sweep.ProtectedByActiveRun);
    }

    [Fact]
    public async Task A_run_cannot_be_admitted_during_a_ref_deletion()
    {
        var entry = new SalvageEntry(
            SalvageEntryKind.GitRef,
            "agent-studio/salvage/runner-test/AGT-1/attempt-1/fence-1/abc",
            "PROJ-002", "AGT-1", Now.AddDays(-40), 0, true, "abc");
        var refs = new BlockingRefStore(entry);
        using var admissionGate = new SemaphoreSlim(1, 1);
        var active = false;
        var sweeper = new SalvageRetentionSweeper(
            Options(),
            new FixedCards(Cards(new SalvageCardFacts(
                "AGT-1", SalvageCardLifecycle.Terminal, Now.AddDays(-20)))),
            refs,
            () => active ? ["AGT-1"] : [],
            _logs.Add,
            () => Now,
            runAdmissionGate: admissionGate);

        var sweepTask = sweeper.SweepOnceAsync(CancellationToken.None);
        await refs.DeleteStarted.Task;
        var admissionAttempted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var admission = Task.Run(async () =>
        {
            admissionAttempted.SetResult();
            await admissionGate.WaitAsync();
            try { active = true; }
            finally { admissionGate.Release(); }
        });
        try
        {
            await admissionAttempted.Task;
            Assert.False(admission.IsCompleted);
        }
        finally
        {
            refs.CompleteDeletion();
        }

        var sweep = await sweepTask;
        await admission;
        Assert.True(active);
        Assert.Equal(1, sweep.RefsDeleted);
    }

    [Fact]
    public async Task Store_snapshot_reports_size_count_oldest_and_persists_the_last_sweep()
    {
        Write("AGT-1-0100.tgz", 100, Now.AddDays(-40));
        Write("AGT-2-0100.tgz", 30, Now.AddDays(-5));
        Write("snap.log", 3, Now.AddDays(-3));
        var sweeper = Sweeper(Cards(new SalvageCardFacts("AGT-1", SalvageCardLifecycle.Terminal, Now.AddDays(-20))));

        await sweeper.SweepOnceAsync(CancellationToken.None);
        var store = sweeper.RefreshInventory();

        Assert.True(store.Exists);
        Assert.Equal(33, store.SizeBytes);
        Assert.Equal(2, store.EntryCount);
        Assert.Equal(1, store.TarballCount);
        Assert.Equal(1, store.UnrecognizedCount);
        Assert.Equal("AGT-2-0100.tgz", store.OldestEntry);
        Assert.Equal(SalvageRetentionSweeper.ModeApply, store.Mode);
        Assert.Equal(14, store.RetentionDays);
        Assert.Equal(3, store.MaxPerCard);
        Assert.Equal(100, store.LastSweep!.TarballBytesDeleted);

        var persisted = JsonSerializer.Deserialize<SalvageSweepDto>(
            File.ReadAllText(Path.Combine(_state, SalvageRetentionSweeper.StateFileName)));
        Assert.Equal(store.LastSweep, persisted);
        var restarted = Sweeper(Cards());
        Assert.Equal(store.LastSweep, restarted.RefreshInventory().LastSweep);
    }

    [Fact]
    public void Store_snapshot_travels_in_host_telemetry()
    {
        Write("AGT-1-0100.tgz", 100, Now.AddDays(-40));
        var store = Sweeper(Cards()).RefreshInventory();
        var sample = new HostTelemetrySample(Now, null, null, null, null, null, null, null, null, null, null, 4, 0);

        var telemetry = RunnerCapabilityProbe.Telemetry(sample, salvageStore: store);
        var roundTrip = JsonSerializer.Deserialize<HostTelemetrySnapshotDto>(JsonSerializer.Serialize(telemetry));

        Assert.Equal(100, roundTrip!.SalvageStore!.SizeBytes);
        Assert.Equal(_salvage, roundTrip.SalvageStore.Path);
    }

    [Fact]
    public async Task Integrated_refs_of_a_completed_card_are_deleted_on_origin_and_everything_else_is_kept()
    {
        var origin = Path.Combine(_root, "origin.git");
        var seed = Path.Combine(_root, "seed");
        await Git(_root, "init", "--bare", "--initial-branch=main", origin);
        await Git(_root, "init", "--initial-branch=main", seed);
        await Commit(seed, "base");
        var merged = await Commit(seed, "merged work");
        await Git(seed, "remote", "add", "origin", origin);
        await Git(seed, "push", "origin", "main");
        await Git(seed, "checkout", "-b", "side");
        var unmerged = await Commit(seed, "unmerged work");
        var mergedRef = $"agent-studio/salvage/runner-test/AGT-1/attempt-1/fence-1/{merged}";
        var unmergedRef = $"agent-studio/salvage/runner-test/AGT-1/attempt-2/fence-2/{unmerged}";
        var openRef = $"agent-studio/salvage/runner-test/AGT-2/attempt-1/fence-1/{merged}";
        var foreignRef = $"agent-studio/salvage/other-runner/AGT-1/attempt-1/fence-1/{merged}";
        await Git(seed, "push", "origin",
            $"{merged}:refs/heads/{mergedRef}",
            $"{unmerged}:refs/heads/{unmergedRef}",
            $"{merged}:refs/heads/{openRef}",
            $"{merged}:refs/heads/{foreignRef}");
        var clone = Path.Combine(_workDir, "PROJ-002", "repo");
        Directory.CreateDirectory(Path.GetDirectoryName(clone)!);
        await Git(_root, "clone", origin, clone);
        var sweeper = Sweeper(
            Cards(
                new SalvageCardFacts("AGT-1", SalvageCardLifecycle.Terminal, Now.AddDays(-20)),
                new SalvageCardFacts("AGT-2", SalvageCardLifecycle.Open, null)),
            refs: new GitSalvageRefStore(Options()));

        var sweep = await sweeper.SweepOnceAsync(CancellationToken.None);

        var remaining = (await Git(_root, "--git-dir", origin, "for-each-ref", "--format=%(refname:short)", "refs/heads/agent-studio"))
            .Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.DoesNotContain(mergedRef, remaining);
        Assert.Contains(unmergedRef, remaining);
        Assert.Contains(openRef, remaining);
        Assert.Contains(foreignRef, remaining);
        Assert.Equal(3, sweep.RefsInspected);
        Assert.Equal(1, sweep.RefsDeleted);
        Assert.Equal(0, sweep.Failures);
        Assert.Contains(_logs, line => line ==
            $"salvage-retention deleted kind=ref ref={mergedRef} card=AGT-1 sha={merged} integration=main reason=retention-elapsed");
    }

    [Fact]
    public async Task Unreadable_project_clone_contributes_no_deletions_and_counts_as_a_failure()
    {
        var clone = Path.Combine(_workDir, "PROJ-002", "repo");
        Directory.CreateDirectory(clone);
        await Git(clone, "init", "--initial-branch=main");
        await Git(clone, "remote", "add", "origin", Path.Combine(_root, "missing.git"));
        var sweeper = Sweeper(Cards(), refs: new GitSalvageRefStore(Options()));

        var sweep = await sweeper.SweepOnceAsync(CancellationToken.None);

        Assert.Equal("completed-with-failures", sweep.Status);
        Assert.Equal(1, sweep.Failures);
        Assert.Equal(0, sweep.RefsInspected);
        Assert.Contains(_logs, line => line.StartsWith("salvage-retention refs-skipped repo=", StringComparison.Ordinal));
    }

    private SalvageRetentionSweeper Sweeper(
        IReadOnlyDictionary<string, SalvageCardFacts> cards,
        string mode = SalvageRetentionSweeper.ModeApply,
        Func<IReadOnlyCollection<string>>? activeCardKeys = null,
        ISalvageRefStore? refs = null)
        => new(
            Options(mode),
            new FixedCards(cards),
            refs,
            activeCardKeys ?? (() => []),
            _logs.Add,
            () => Now,
            readIdentity: _identities.Read);

    private RunnerOptions Options(string mode = SalvageRetentionSweeper.ModeApply, int sweepHours = 6) => new()
    {
        ServerUrl = "http://localhost",
        RunnerId = "runner-test",
        RunnerName = "runner-test",
        Hostname = "test-host",
        BackendName = "test",
        WorkDir = _workDir,
        StateDir = _state,
        BaseBranch = "main",
        SalvageDir = _salvage,
        SalvageRetentionMode = mode,
        SalvageSweepHours = sweepHours,
    };

    private static Dictionary<string, SalvageCardFacts> Cards(params SalvageCardFacts[] facts)
        => facts.ToDictionary(item => item.CardKey, StringComparer.Ordinal);

    private void Write(string name, int bytes, DateTime modified)
    {
        var path = Path.Combine(_salvage, name);
        File.WriteAllBytes(path, new byte[bytes]);
        File.SetLastWriteTimeUtc(path, modified);
    }

    private static async Task<string> Commit(string repo, string message)
    {
        await File.AppendAllTextAsync(Path.Combine(repo, "file.txt"), message + "\n");
        await Git(repo, "add", "--all");
        await Git(repo, "-c", "user.name=Test", "-c", "user.email=test@example.invalid", "commit", "-q", "-m", message);
        return await Git(repo, "rev-parse", "HEAD");
    }

    private static async Task<string> Git(string workingDirectory, params string[] args)
    {
        var result = await ProcessRunner.RunAsync("git", args, workingDirectory: workingDirectory);
        Assert.True(result.Success, $"git {string.Join(' ', args)} failed ({result.ExitCode}): {result.StdErr}");
        return result.StdOut.Trim();
    }

    private sealed class FixedCards(IReadOnlyDictionary<string, SalvageCardFacts> cards) : ISalvageCardDirectory
    {
        public Task<IReadOnlyDictionary<string, SalvageCardFacts>> ResolveAsync(
            IReadOnlyCollection<SalvageCardReference> references,
            CancellationToken ct)
            => Task.FromResult(cards);
    }

    private sealed class BlockingRefStore(SalvageEntry entry) : ISalvageRefStore
    {
        private readonly TaskCompletionSource _finish = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource DeleteStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<IReadOnlyList<SalvageRefRepository>> CollectAsync(CancellationToken ct)
            => Task.FromResult<IReadOnlyList<SalvageRefRepository>>(
                [new SalvageRefRepository("test-repo", "PROJ-002", "main", [entry])]);

        public async Task<IReadOnlyDictionary<string, string?>> DeleteAsync(
            SalvageRefRepository repository,
            IReadOnlyList<SalvageEntry> refs,
            CancellationToken ct)
        {
            DeleteStarted.SetResult();
            await _finish.Task.WaitAsync(ct);
            return refs.ToDictionary(item => item.Id, _ => (string?)null, StringComparer.Ordinal);
        }

        public void CompleteDeletion() => _finish.SetResult();
    }
}
