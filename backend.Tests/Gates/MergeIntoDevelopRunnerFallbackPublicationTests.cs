using AgentStudio.Git;
using AgentStudio.Pipeline;
using AgentStudio.Tasks;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

public sealed partial class MergeIntoDevelopRunnerTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Per_task_fallback_net_change_publication_records_its_passed_gate(bool fenced)
    {
        var fixture = SeedNetChangeFixture($"fallback-net-change-{fenced}", "fallback-net");
        var gate = new CapturingBuildTestGateRunner(new BuildTestGateResult(
            BuildTestGateVerdict.Ok, 0, 10, "", "green", true, false));
        var runner = PublicationRunner(fixture, gate);

        var result = await runner.RunAsync("Fixture", "fallback-net", fixture.Folder,
            fixture.WatchPath, "develop", CancellationToken.None,
            publicationFence: fenced ? publish => { publish(); return true; } : null);

        Assert.Equal(MergeIntoIntegrationOutcome.MergedAfterRebase, result.Outcome);
        Assert.Equal(2, RunGit(fixture.Repo, $"rev-list --parents -n 1 {result.MergedSha}").Out.Trim().Split(' ').Length);
        var publication = Assert.Single(PublishedGateEvidenceStore.Read(fixture.WatchPath));
        Assert.Equal(result.MergedSha, publication.TreeSha);
        Assert.Equal(result.MergedSha, publication.PublishedSha);
    }

    [Fact]
    public async Task Single_parent_net_change_publication_records_the_published_commit_not_its_parent()
    {
        // AGT-3747: dd73bd98f got an inline entry on its parent tree and
        // de9f7a8bf and 140f9c202 got none. A single-parent net change records
        // the published commit itself.
        var fixture = SeedSingleParentNetChangeFixture("single-parent-net-change", "single-net");
        var developBefore = RunGit(fixture.Repo, "rev-parse develop").Out.Trim();
        var gate = new CapturingBuildTestGateRunner(new BuildTestGateResult(
            BuildTestGateVerdict.Ok, 0, 10, "", "green", true, false));
        var runner = PublicationRunner(fixture, gate);

        var result = await runner.RunAsync("Fixture", "single-net", fixture.Folder,
            fixture.WatchPath, "develop", CancellationToken.None,
            publicationFence: publish => { publish(); return true; });

        Assert.True(result.Outcome.IsSuccessfulIntegration(), result.Error);
        var parents = RunGit(fixture.Repo, $"rev-list --parents -n 1 {result.MergedSha}").Out.Trim().Split(' ');
        Assert.Equal([result.MergedSha!, developBefore], parents);
        Assert.Contains("Agent-Studio-Net-Change-Of:",
            RunGit(fixture.Repo, $"show -s --format=%B {result.MergedSha}").Out);
        Assert.Equal(result.MergedSha, RunGit(fixture.Repo, "rev-parse origin/develop").Out.Trim());
        var publication = Assert.Single(PublishedGateEvidenceStore.Read(fixture.WatchPath));
        Assert.Equal(result.MergedSha, publication.TreeSha);
        Assert.Equal(result.MergedSha, publication.PublishedSha);
        Assert.NotEqual(developBefore, publication.TreeSha);
        Assert.False(publication.Backfilled);
        var source = ReviewSubjectStore.Read(fixture.Folder)!.ResultSha;
        var verification = IntegrationVerificationStore.Read(fixture.Folder);
        Assert.Contains(source, verification!.DeliveryShas);
        Assert.Contains(result.MergedSha!, verification.DeliveryShas);
    }

    [Theory]
    [InlineData(BuildTestGateVerdict.Fail, false)]
    [InlineData(BuildTestGateVerdict.Ok, true)]
    public async Task Per_task_fallback_red_or_cancelled_gate_records_nothing(
        BuildTestGateVerdict verdict, bool cancelled)
    {
        var fixture = SeedNetChangeFixture($"fallback-red-{verdict}-{cancelled}", "fallback-red");
        var gate = new CapturingBuildTestGateRunner(new BuildTestGateResult(
            cancelled ? BuildTestGateVerdict.Fail : verdict, 1, 10, "", "red", true, false)
        {
            FailureKind = cancelled ? BuildTestGateFailureKind.Cancellation : BuildTestGateFailureKind.None,
        });
        var runner = PublicationRunner(fixture, gate);

        var result = await runner.RunAsync("Fixture", "fallback-red", fixture.Folder,
            fixture.WatchPath, "develop", CancellationToken.None,
            publicationFence: publish => { publish(); return true; });

        Assert.False(result.Outcome.IsFreshMerge());
        Assert.Empty(PublishedGateEvidenceStore.Read(fixture.WatchPath));
    }

    [Fact]
    public void Backfill_adds_an_exact_passed_full_suite_gate_on_a_first_parent_commit_once()
    {
        var fixture = SeedLateGateFixture("backfill-exact", "backfill", publishDelivery: true);
        var published = RunGit(fixture.Repo, "rev-parse develop").Out.Trim();
        WriteReceipt(fixture.Folder, 1, published, "Ok", "Executed", "test-level=full; selected=3; full-suite=map-fallback-and-run");
        var backfill = Backfill(fixture);

        Assert.Equal(1, backfill.Repair("Fixture", "backfill", fixture.Folder, fixture.WatchPath));
        Assert.Equal(0, backfill.Repair("Fixture", "backfill", fixture.Folder, fixture.WatchPath));

        var entry = Assert.Single(PublishedGateEvidenceStore.Read(fixture.WatchPath));
        Assert.Equal(published, entry.TreeSha);
        Assert.Equal(published, entry.PublishedSha);
        Assert.True(entry.Backfilled);
        Assert.Equal("backfill", entry.SourceJobId);
        Assert.Equal("backfill/post-steps/pre-develop-build-gate-1.log", entry.GateLog);
        Assert.Equal("full", entry.TestLevel);
        Assert.Contains("backfilled", entry.Describe());
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public void Backfill_stamps_the_receipt_time_and_keeps_a_full_branch_of_pushed_gates_across_restarts()
    {
        // AGT-4744: stamped with the repair time, every start re-added old
        // receipts as the newest entries and the per-branch bound dropped the
        // gates recorded by real pushes (691 entries in four minutes, bound 200).
        var fixture = SeedLateGateFixture("backfill-bounded", "bounded", publishDelivery: true);
        var published = RunGit(fixture.Repo, "rev-parse develop").Out.Trim();
        WriteReceipt(fixture.Folder, 1, published, "Ok", "Executed", "test-level=full; selected=3; full-suite=map-fallback-and-run");
        var receipt = Path.Combine(fixture.Folder, "post-steps", "pre-develop-build-gate-1.log");
        // clock-independent: the receipt time and the pushed entries are fixture data compared only with each other.
        var receiptWritten = new DateTime(2026, 11, 1, 8, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(receipt, receiptWritten);
        var backfill = Backfill(fixture);

        Assert.Equal(1, backfill.Repair("Fixture", "bounded", fixture.Folder, fixture.WatchPath));
        var entry = Assert.Single(PublishedGateEvidenceStore.Read(fixture.WatchPath));
        Assert.Equal(new DateTimeOffset(receiptWritten), entry.RecordedAtUtc);

        // A full branch of newer pushed gates: the old receipt stays out on
        // every start, and no pushed entry is dropped for it.
        var evidence = Path.Combine(fixture.WatchPath, PublishedGateEvidenceStore.FileName);
        File.Delete(evidence);
        var pushed = Enumerable.Range(0, PublishedGateEvidenceStore.MaxEntriesPerBranch)
            .Select(index => new PublishedGateEvidence("Fixture", "develop", index.ToString("x40"),
                "pre-develop-build-gate", "pushed-" + index, "Ok", "inline gate", index.ToString("x40"),
                new DateTimeOffset(2026, 11, 10, 12, 0, 0, TimeSpan.Zero).AddMinutes(index)))
            .ToList();
        foreach (var gate in pushed) Assert.True(PublishedGateEvidenceStore.Append(fixture.WatchPath, gate));
        var full = File.ReadAllBytes(evidence);

        Assert.Equal(0, backfill.Repair("Fixture", "bounded", fixture.Folder, fixture.WatchPath));
        Assert.Equal(0, backfill.Repair("Fixture", "bounded", fixture.Folder, fixture.WatchPath));

        Assert.Equal(full, File.ReadAllBytes(evidence));
        Assert.Equal(pushed.Select(gate => gate.TreeSha),
            PublishedGateEvidenceStore.Read(fixture.WatchPath).Select(gate => gate.TreeSha));
    }

    [Theory]
    [InlineData("test-level=build-only; selected=0; full-suite=not-run", "build-only")]
    [InlineData("test-level=work-package; selected=1; full-suite=not-run; omitted=2", "work-package")]
    public void Backfill_accepts_the_level_the_gate_selection_chose(string coverage, string level)
    {
        // AGT-3747: 140f9c202 changed only workflows, docs and scripts; its
        // passed gate selected no test and ran build-only.
        var fixture = SeedLateGateFixture($"backfill-level-{level}", "level", publishDelivery: true);
        var published = RunGit(fixture.Repo, "rev-parse develop").Out.Trim();
        WriteReceipt(fixture.Folder, 1, published, "Ok", "Executed", coverage);
        var backfill = Backfill(fixture);

        Assert.Equal(1, backfill.Repair("Fixture", "level", fixture.Folder, fixture.WatchPath));
        Assert.Equal(0, backfill.Repair("Fixture", "level", fixture.Folder, fixture.WatchPath));

        var entry = Assert.Single(PublishedGateEvidenceStore.Read(fixture.WatchPath));
        Assert.Equal(published, entry.TreeSha);
        Assert.True(entry.Backfilled);
        Assert.Equal(level, entry.TestLevel);
        Assert.Contains($"test level {level}", entry.Describe());
    }

    [Fact]
    public void Backfill_never_overwrites_a_recorded_entry_for_the_tree()
    {
        var fixture = SeedLateGateFixture("backfill-keeps-inline", "keeps", publishDelivery: true);
        var published = RunGit(fixture.Repo, "rev-parse develop").Out.Trim();
        // clock-independent: the recording time of a kept entry never meets "now".
        Assert.True(PublishedGateEvidenceStore.Append(fixture.WatchPath, new PublishedGateEvidence(
            "Fixture", "develop", published, "pre-develop-build-gate", "inline", "Ok",
            "inline gate", published, new DateTimeOffset(2026, 11, 10, 12, 0, 0, TimeSpan.Zero))));
        WriteReceipt(fixture.Folder, 1, published, "Ok", "Executed", "test-level=build-only; selected=0; full-suite=not-run");

        Assert.Equal(0, Backfill(fixture).Repair("Fixture", "keeps", fixture.Folder, fixture.WatchPath));
        var entry = Assert.Single(PublishedGateEvidenceStore.Read(fixture.WatchPath));
        Assert.False(entry.Backfilled);
        Assert.Equal("inline", entry.SourceJobId);
    }

    [Fact]
    public void Backfill_reads_every_gate_log_of_a_card_with_several_publications()
    {
        // AGT-3756, the AGT-3243 shape: three publications, the first gate red,
        // and the third push recorded the second tree under its own published SHA.
        var fixture = SeedLateGateFixture("backfill-several", "several", publishDelivery: true);
        var first = RunGit(fixture.Repo, "rev-parse develop").Out.Trim();
        File.WriteAllText(Path.Combine(fixture.Repo, "second.txt"), "second publication");
        Commit(fixture.Repo, "feat: second publication");
        var second = RunGit(fixture.Repo, "rev-parse HEAD").Out.Trim();
        File.WriteAllText(Path.Combine(fixture.Repo, "third.txt"), "third publication");
        Commit(fixture.Repo, "feat: third publication");
        var third = RunGit(fixture.Repo, "rev-parse HEAD").Out.Trim();
        RunGit(fixture.Repo, "push -q origin develop");
        // clock-independent: the recording time of a kept entry never meets "now".
        Assert.True(PublishedGateEvidenceStore.Append(fixture.WatchPath, new PublishedGateEvidence(
            "Fixture", "develop", second, "pre-develop-build-gate", "several", "Ok",
            "inline gate", third, new DateTimeOffset(2026, 11, 10, 12, 0, 0, TimeSpan.Zero))));
        WriteReceipt(fixture.Folder, 1, first, "Fail", "Executed", "test-level=full; selected=3; full-suite=required-and-run");
        WriteReceipt(fixture.Folder, 2, second, "Ok", "Executed", "test-level=full; selected=3; full-suite=map-fallback-and-run");
        WriteReceipt(fixture.Folder, 3, third, "Ok", "Executed", "test-level=work-package; selected=1; full-suite=not-run");
        var backfill = Backfill(fixture);

        Assert.Equal(2, backfill.Repair("Fixture", "several", fixture.Folder, fixture.WatchPath));
        Assert.Equal(0, backfill.Repair("Fixture", "several", fixture.Folder, fixture.WatchPath));

        var exact = PublishedGateEvidenceStore.Read(fixture.WatchPath)
            .Where(entry => entry.Backfilled).ToList();
        Assert.Equal([second, third], exact.Select(entry => entry.PublishedSha));
        Assert.All(exact, entry => Assert.Equal(entry.PublishedSha, entry.TreeSha));
        Assert.Equal("several/post-steps/pre-develop-build-gate-2.log", exact[0].GateLog);
        Assert.Equal("several/post-steps/pre-develop-build-gate-3.log", exact[1].GateLog);
        Assert.DoesNotContain(PublishedGateEvidenceStore.Read(fixture.WatchPath), entry => entry.TreeSha == first);
    }

    [Theory]
    [InlineData("Fail", "Executed", "test-level=full; selected=3; full-suite=required-and-run", false)]
    [InlineData("Ok", "CacheHit", "test-level=full; selected=3; full-suite=required-and-run", false)]
    [InlineData("Ok", "Executed", "selected=0", false)]
    [InlineData("Ok", "Executed", "test-level=full; selected=3; full-suite=required-and-run", true)]
    public void Backfill_refuses_red_reused_levelless_and_off_line_gates(
        string verdict, string source, string coverage, bool offLine)
    {
        var fixture = SeedLateGateFixture($"backfill-refused-{verdict}-{source}-{offLine}", "refused",
            publishDelivery: !offLine);
        // Off the line: the delivery commit was never published to develop.
        var sha = offLine
            ? RunGit(fixture.Repo, "rev-parse agent-studio/results/run-refused/result").Out.Trim()
            : RunGit(fixture.Repo, "rev-parse develop").Out.Trim();
        WriteReceipt(fixture.Folder, 1, sha, verdict, source, coverage);

        Assert.Equal(0, Backfill(fixture).Repair("Fixture", "refused", fixture.Folder, fixture.WatchPath));
        Assert.Empty(PublishedGateEvidenceStore.Read(fixture.WatchPath));
    }

    [Fact]
    public async Task Backfill_started_after_stop_never_runs_its_repair()
    {
        var fixture = SeedLateGateFixture("backfill-stop-first", "stop-first", publishDelivery: true);
        var lifetime = new ApplicationLifetime(NullLogger<ApplicationLifetime>.Instance);
        var backfill = new PublishedGateEvidenceBackfill(fixture.Scanner, fixture.Git, lifetime,
            NullLogger<PublishedGateEvidenceBackfill>.Instance);

        await backfill.StartAsync(CancellationToken.None);
        await backfill.StopAsync(CancellationToken.None);
        lifetime.NotifyStarted();

        Assert.Null(backfill.RepairTask);
        await backfill.StartAsync(CancellationToken.None);
        lifetime.NotifyStarted();
        Assert.Null(backfill.RepairTask);
    }

    [Fact]
    public async Task Backfill_stop_waits_for_the_repair_the_started_host_began()
    {
        var fixture = SeedLateGateFixture("backfill-stop-waits", "stop-waits", publishDelivery: true);
        var lifetime = new ApplicationLifetime(NullLogger<ApplicationLifetime>.Instance);
        var backfill = new PublishedGateEvidenceBackfill(fixture.Scanner, fixture.Git, lifetime,
            NullLogger<PublishedGateEvidenceBackfill>.Instance);

        await backfill.StartAsync(CancellationToken.None);
        lifetime.NotifyStarted();
        var repair = backfill.RepairTask;
        Assert.NotNull(repair);
        await backfill.StopAsync(CancellationToken.None);

        Assert.True(repair!.IsCompleted);
        await backfill.StopAsync(CancellationToken.None);
    }

    private static PublishedGateEvidenceBackfill Backfill(LateGateFixture fixture)
        => new(fixture.Scanner, fixture.Git,
            new ApplicationLifetime(NullLogger<ApplicationLifetime>.Instance),
            NullLogger<PublishedGateEvidenceBackfill>.Instance);

    private static void WriteReceipt(string folder, int index, string sha, string verdict,
        string source, string coverage)
    {
        var dir = Path.Combine(folder, "post-steps");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, $"pre-develop-build-gate-{index}.log"),
            $"verdict={verdict} exit=0 durationMs=10 failureKind=None\n"
            + $"expectedSha={sha} testedSha={sha}\n"
            + $"reason=Build and tests passed; {coverage}\n"
            + $"verdictSource={source} originalRunId=n/a\n");
    }

    private LateGateFixture SeedSingleParentNetChangeFixture(string name, string jobId)
    {
        // The delivery carries a merge commit and develop moved on, so the
        // integration replays its final tree as one single-parent commit.
        var fixture = SeedNetChangeFixture(name, jobId);
        return fixture;
    }

    private LateGateFixture SeedNetChangeFixture(string name, string jobId)
    {
        var fixture = SeedLateGateFixture(name, jobId, publishDelivery: false);
        var repo = fixture.Repo;
        var deliveryRef = $"agent-studio/results/run-{jobId}/result";
        RunGit(repo, $"checkout -q {deliveryRef}");
        RunGit(repo, "checkout -q -b side");
        File.WriteAllText(Path.Combine(repo, "side.txt"), "side work");
        Commit(repo, "feat: side work");
        RunGit(repo, $"checkout -q {deliveryRef}");
        RunGit(repo, "merge -q --no-ff --no-edit side");
        var deliverySha = RunGit(repo, "rev-parse HEAD").Out.Trim();
        RunGit(repo, $"push -q -f origin {deliveryRef}:{deliveryRef}");
        RunGit(repo, "checkout -q develop");
        File.WriteAllText(Path.Combine(repo, "integration.txt"), "integration work");
        Commit(repo, "chore: develop moved on");
        RunGit(repo, "push -q origin develop");
        var subject = ReviewSubjectStore.Read(fixture.Folder)!;
        ReviewSubjectStore.Write(fixture.Folder, subject with { ResultSha = deliverySha });
        return fixture;
    }
}
