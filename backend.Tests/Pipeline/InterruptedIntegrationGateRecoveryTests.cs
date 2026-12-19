using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using AgentStudio.CliHosting.RuntimeAssets;
using System.Text.Json;
using AgentStudio.Git;
using AgentStudio.Pipeline;
using AgentStudio.Registry;
using AgentStudio.Shared;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-2849: the restart harness for a pre-develop build gate that never reached
/// a verdict.
///
/// <para>
/// The incident these tests reproduce: three Task Server restarts each hit a
/// running gate, the gate process died with the backend, no rollback ran, and the
/// un-gated merge stayed on the integration branch. The next integrations were
/// merged on top of it, so one later gate would have tested - and on success
/// published - a stack of merges nobody ever gated.
/// </para>
/// <para>
/// Every test drives the real merge runner and real git against a throwaway repo
/// with a real origin, kills the gate mid-run, and then builds a FRESH recovery
/// service, which is what a restarted process has: durable files and a branch,
/// and no memory of the run that died.
/// </para>
/// </summary>
[Trait("Category", "MachineBound")]
public sealed class InterruptedIntegrationGateRecoveryTests : IDisposable
{
    private const string Project = "Fixture";
    private readonly string _root;
    private readonly string _watchPath;
    private readonly string _repo;
    private readonly string _origin;

    public InterruptedIntegrationGateRecoveryTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "interrupted-gate-" + Guid.NewGuid().ToString("N"));
        _watchPath = Path.Combine(_root, "project-store");
        _repo = Path.Combine(_root, "repo");
        _origin = Path.Combine(_root, "origin.git");
        Directory.CreateDirectory(_root);
        foreach (var state in TaskStates.All)
            Directory.CreateDirectory(Path.Combine(_watchPath, state));

        Git(_root, "init", "-q", "--bare", "-b", "develop", _origin);
        Git(_root, "init", "-q", "-b", "develop", _repo);
        Git(_repo, "config", "user.email", "test@example.com");
        Git(_repo, "config", "user.name", "Interrupted Gate Test");
        File.WriteAllText(Path.Combine(_repo, "base.txt"), "base\n");
        Git(_repo, "add", "-A");
        Git(_repo, "commit", "-q", "-m", "seed");
        Git(_repo, "remote", "add", "origin", _origin);
        Git(_repo, "push", "-q", "origin", "develop");
        Git(_repo, "fetch", "-q", "origin");
    }

    /// <summary>
    /// The exact incident shape for one card: the gate dies without a verdict,
    /// the merge is left on develop, and the next process must return develop to
    /// its pre-merge tip and hand the card back for another integration.
    /// </summary>
    [Fact]
    public async Task InterruptedGate_LeavesAnUnGatedMerge_AndRestartRecoveryRollsItBack()
    {
        var stack = Build(gateDies: true);
        var folder = SeedDelivery(stack, "one");
        var preMergeTip = Head("develop");

        var merge = await stack.Runner.RunAsync(
            Project, "one", folder, _repo, "develop", CancellationToken.None);

        // The gate never answered, so the merge sits on the integration lane
        // unverified and the durable journal is the only thing that knows about
        // it. The developer checkout's develop never received it (AGT-2996).
        Assert.Equal(MergeIntoIntegrationOutcome.Error, merge.Outcome);
        Assert.NotEqual(preMergeTip, Line());
        Assert.Equal(preMergeTip, Head("develop"));
        var journal = IntegrationGateJournal.Read(folder);
        Assert.NotNull(journal);
        Assert.Equal(preMergeTip, journal!.PreMergeTip);
        Assert.Equal(Line(), journal.GatedSha);

        var report = BuildRecovery(stack).RunOnce();

        Assert.Equal(1, report.Branches);
        Assert.Equal(1, report.RolledBack);
        Assert.Equal(1, report.Requeued);
        Assert.Equal(0, report.Escalated);
        Assert.Equal(preMergeTip, Line());
        Assert.Equal(preMergeTip, Head("develop"));
        Assert.Null(IntegrationGateJournal.Read(folder));

        var step = MergeStep(stack, folder);
        Assert.Equal(PipelineStepStatus.Failed, step.Status);
        Assert.Equal("gate-interrupted", step.Verdict);
        Assert.Equal(AcceptedIntegrationFailureCodes.GateInterrupted, step.FailureCode);

        var timeline = stack.Timeline.ReadAll(folder)
            .Where(entry => entry.Kind == TimelineEventKinds.IntegrationGateInterrupted)
            .ToList();
        var recorded = Assert.Single(timeline);
        Assert.Equal(nameof(InterruptedGateRecoveryAction.RollBack), recorded.Details!["action"]);
        Assert.Equal(preMergeTip, recorded.Details["rollbackSha"]);
    }

    [Fact]
    public async Task ACompileOnlyReceiptCannotReleaseAnInterruptedBackendPilot()
    {
        var stack = Build(gateDies: true);
        var folder = SeedDelivery(stack, "interrupted-pilot");
        var anchor = Head("develop");
        await stack.Runner.RunAsync(Project, "interrupted-pilot", folder, _repo, "develop", CancellationToken.None);
        var candidate = Line();
        IntegrationGateJournal.RecordMergeResult(folder, candidate, anchor, Head(candidate + "^{tree}"));
        IntegrationGateReceipts.Record(folder, IntegrationGateJournal.PreDevelopBuildGateStep,
            new BuildTestGateResult(BuildTestGateVerdict.Ok, 0, 0, "", "Earlier train compile", true, false)
            {
                ExpectedSha = candidate,
                TestedSha = candidate,
            });

        Assert.Equal(1, BuildRecovery(stack).RunOnce().RolledBack);
        Assert.Equal(anchor, Line());
        Assert.Null(IntegrationGateJournal.Read(folder));
    }

    /// <summary>
    /// The card's own symptom: the un-gated merge is in the local graph, so plain
    /// ancestry reads it as integrated. The verdict must be pending, because
    /// nothing was published - and after the rollback it must name the interrupted
    /// gate rather than a conflict.
    /// </summary>
    [Fact]
    public async Task InterruptedGate_NeverProjectsTheCardAsIntegrated()
    {
        var stack = Build(gateDies: true);
        var folder = SeedDelivery(stack, "projection");

        await stack.Runner.RunAsync(
            Project, "projection", folder, _repo, "develop", CancellationToken.None);

        // Merged locally, never pushed: presence in the graph is not integration.
        var duringInterruption = Status(stack, "projection");
        Assert.Equal(IntegrationStatuses.MergedLocally, duringInterruption.Status);

        BuildRecovery(stack).RunOnce();

        var afterRecovery = Status(stack, "projection");
        Assert.Equal(IntegrationStatuses.Pending, afterRecovery.Status);
        Assert.Contains("gate interrupted", afterRecovery.Detail);
        Assert.Equal(
            AcceptedIntegrationFailureCodes.GateInterrupted,
            afterRecovery.Failure?.Code);
        // The retry ladder owns the replay and never starts a new review round.
        Assert.True(GateEnvironmentRetryFactsReader.IsGateEnvironmentFailure(afterRecovery));
    }

    /// <summary>
    /// Three restarts in one afternoon stacked three un-gated merges on develop.
    /// Recovery must not roll back only the newest one: the branch goes back to
    /// the OLDEST unverified pre-merge tip, and every affected card is integrated
    /// again on top of the repaired branch.
    /// </summary>
    [Fact]
    public async Task StackedUnGatedMerges_RollBackToTheOldestPreMergeTip()
    {
        var stack = Build(gateDies: true, recoverOnAdmission: false);
        var first = SeedDelivery(stack, "first");
        var second = SeedDelivery(stack, "second");
        var preMergeTip = Head("develop");

        await stack.Runner.RunAsync(Project, "first", first, _repo, "develop", CancellationToken.None);
        var afterFirst = Line();
        await stack.Runner.RunAsync(Project, "second", second, _repo, "develop", CancellationToken.None);

        Assert.NotEqual(preMergeTip, afterFirst);
        Assert.NotEqual(afterFirst, Line());
        Assert.Equal(preMergeTip, Head("develop"));

        var report = BuildRecovery(stack).RunOnce();

        Assert.Equal(1, report.Branches);
        Assert.Equal(1, report.RolledBack);
        Assert.Equal(2, report.Requeued);
        Assert.Equal(preMergeTip, Line());
        Assert.Null(IntegrationGateJournal.Read(first));
        Assert.Null(IntegrationGateJournal.Read(second));
        Assert.Equal("gate-interrupted", MergeStep(stack, first).Verdict);
        Assert.Equal("gate-interrupted", MergeStep(stack, second).Verdict);
    }

    /// <summary>
    /// The resume half of the contract. A durable green receipt for exactly this
    /// merge result is a verdict: the process died after the gate answered but
    /// before the record was closed. That merge is verified, so it stays, and only
    /// the integration that never finished publishing is replayed.
    /// </summary>
    [Fact]
    public async Task InterruptedAfterAGreenVerdict_KeepsTheMergeAndOnlyRequeues()
    {
        var stack = Build(gateDies: false);
        var folder = SeedDelivery(stack, "green");

        var merge = await stack.Runner.RunAsync(
            Project, "green", folder, _repo, "develop", CancellationToken.None);
        Assert.True(merge.Outcome.IsSuccessfulIntegration());
        var gatedSha = Line();

        // A crash between "receipt written" and "record closed" leaves exactly
        // this state: the verdict is durable, the record is still open.
        IntegrationGateJournal.Open(folder, new IntegrationGateJournalEntry
        {
            Project = Project,
            JobId = "green",
            RepoRoot = _repo,
            IntegrationBranch = "develop",
            PreMergeTip = Git(_repo, "rev-parse", gatedSha + "^1"),
            GatedSha = gatedSha,
            StartedAt = DateTimeOffset.UtcNow.AddMinutes(-5),
        });

        var report = BuildRecovery(stack).RunOnce();

        Assert.Equal(0, report.RolledBack);
        Assert.Equal(1, report.Requeued);
        Assert.Equal(gatedSha, Line());
        Assert.Null(IntegrationGateJournal.Read(folder));
    }

    /// <summary>
    /// The refusal. Rolling back below the published tip would un-publish commits
    /// that are already on origin, so recovery escalates instead of rewriting a
    /// branch other machines have seen.
    /// </summary>
    [Fact]
    public async Task AnchorBehindThePublishedTip_EscalatesInsteadOfRewritingOrigin()
    {
        var stack = Build(gateDies: true);
        var folder = SeedDelivery(stack, "published");

        await stack.Runner.RunAsync(
            Project, "published", folder, _repo, "develop", CancellationToken.None);
        var unGated = Line();
        // The developer checkout's develop never carries the un-gated merge
        // (AGT-2996); something published the integration lane itself.
        Git(_repo, "push", "-q", "origin", unGated + ":refs/heads/develop");
        Git(_repo, "fetch", "-q", "origin");

        var report = BuildRecovery(stack).RunOnce();

        Assert.Equal(1, report.Escalated);
        Assert.Equal(0, report.RolledBack);
        Assert.Equal(unGated, Line());
        var step = MergeStep(stack, folder);
        Assert.Equal(PipelineStepStatus.Failed, step.Status);
        Assert.Equal("error", step.Verdict);
        Assert.Contains("Manual repair is required", step.Reason);
        Assert.Contains("un-publish commits that are already on origin", step.Reason);
        var escalation = Assert.Single(
            stack.Timeline.ReadAll(folder),
            entry => entry.Kind == TimelineEventKinds.IntegrationGateInterrupted);
        Assert.Equal(
            InterruptedIntegrationGatePolicy.Reasons.AnchorBehindPublished,
            escalation.Details!["policyReason"]);
    }

    /// <summary>
    /// The runner refuses to roll back history it did not create, so an already
    /// merged delivery must leave nothing behind that would invite restart
    /// recovery to rewrite that branch either. AGT-3103: a delivery the
    /// published branch carries is a no-op integration, so not even the
    /// (dying) verification gate runs.
    /// </summary>
    [Fact]
    public async Task InterruptedGateOverHistoryThisRunDidNotCreate_LeavesNoRecordToRollBack()
    {
        var stack = Build(gateDies: true);
        var folder = SeedDelivery(stack, "already");
        Git(_repo, "merge", "-q", "--no-ff", "--no-edit", "task/already");
        // Published, so the integration lane follows it (AGT-2996).
        Git(_repo, "push", "-q", "origin", "develop");
        var alreadyMerged = Head("develop");

        var merge = await stack.Runner.RunAsync(
            Project, "already", folder, _repo, "develop", CancellationToken.None);

        Assert.Equal(MergeIntoIntegrationOutcome.AlreadyMerged, merge.Outcome);
        Assert.Equal(alreadyMerged, merge.ContainmentSha);
        Assert.Null(IntegrationGateJournal.Read(folder));

        var report = BuildRecovery(stack).RunOnce();

        Assert.Equal(0, report.Branches);
        Assert.Equal(alreadyMerged, Line());
    }

    [Fact]
    public async Task RedReceiptBeforeReset_ReconstructedRecoveryRestoresExactAnchor()
    {
        var stack = Build(gateDies: false, gateRed: true);
        var folder = SeedDelivery(stack, "red-receipt");
        var anchor = Head("develop");
        stack.Runner.AfterGateReceiptForTesting = () => throw new IOException("termination after receipt");

        await stack.Runner.RunAsync(Project, "red-receipt", folder, _repo, "develop", CancellationToken.None);

        Assert.NotEqual(anchor, Line());
        var rejected = Line();
        Assert.Equal(BuildTestGateVerdict.Fail, IntegrationGateReceipts.ReadExact(folder,
            IntegrationGateJournal.PreDevelopBuildGateStep, rejected)?.Verdict);
        Assert.Equal(IntegrationGatePhase.RollbackRequired, IntegrationGateJournal.Read(folder)?.Phase);
        Assert.Equal(anchor, IntegrationGateJournal.Read(folder)?.PreMergeTip);
        var restarted = Build(gateDies: false);
        var originalFetch = restarted.Git.IntegrationFetchForTesting;
        var observedPublicationLock = false;
        restarted.Git.IntegrationFetchForTesting = (start, timeout, ct) =>
        {
            var lockPath = Assert.Single(Directory.GetFiles(Path.Combine(_root, "leases"),
                "lock", SearchOption.AllDirectories));
            Assert.Throws<IOException>(() =>
            {
                using var competingWriter = new FileStream(lockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            });
            observedPublicationLock = true;
            return originalFetch(start, timeout, ct);
        };
        var report = BuildRecovery(restarted).RunOnce();
        Assert.True(observedPublicationLock);
        Assert.Equal(1, report.RolledBack);
        Assert.Equal(anchor, Line());
        Assert.Equal(anchor, Head("origin/develop"));
        Assert.Null(IntegrationGateJournal.Read(folder));
        Assert.Equal(0, BuildRecovery(Build(gateDies: false)).RunOnce().Branches);
    }

    [Fact]
    public async Task ResetBeforeCompletionReceipt_ReconstructedRecoveryDoesNotResetLaterPublication()
    {
        var stack = Build(gateDies: false, gateRed: true);
        var folder = SeedDelivery(stack, "red-reset");
        var anchor = Head("develop");
        stack.Runner.AfterGateRollbackForTesting = () => throw new IOException("termination after reset");

        await stack.Runner.RunAsync(Project, "red-reset", folder, _repo, "develop", CancellationToken.None);

        Assert.Equal(anchor, Line());
        Assert.Equal(IntegrationGatePhase.RollbackRequired, IntegrationGateJournal.Read(folder)?.Phase);
        // A later published commit is legitimate. Replaying the old obligation
        // must observe that the rejected merge is absent and leave it intact.
        File.WriteAllText(Path.Combine(_repo, "published.txt"), "published\n");
        Git(_repo, "add", "-A");
        Git(_repo, "commit", "-q", "-m", "later publication");
        var published = Head("develop");
        Git(_repo, "push", "-q", "origin", "develop");
        Git(_repo, "update-ref", GitService.IntegrationLaneRef("develop"), published);
        var restarted = Build(gateDies: false);
        var report = BuildRecovery(restarted).RunOnce();
        Assert.Equal(0, report.RolledBack);
        Assert.Equal(1, report.Requeued);
        Assert.Equal(published, Line());
        Assert.Equal(published, Head("origin/develop"));
        Assert.Null(IntegrationGateJournal.Read(folder));
        Assert.Equal(0, BuildRecovery(Build(gateDies: false)).RunOnce().Branches);
    }

    [Fact]
    public async Task NewMergeAdmission_ReconcilesRejectedMergeBeforeChoosingItsBase()
    {
        var stack = Build(gateDies: false, gateRed: true);
        var folder = SeedDelivery(stack, "admission-old");
        var anchor = Head("develop");
        stack.Runner.AfterGateReceiptForTesting = () => throw new IOException("termination after receipt");
        await stack.Runner.RunAsync(Project, "admission-old", folder, _repo, "develop", CancellationToken.None);
        Assert.NotEqual(anchor, Line());

        // Reconstruct the whole graph, deliberately without running the startup sweep.
        var restarted = Build(gateDies: false);
        var next = SeedDelivery(restarted, "admission-next");
        string? admittedBase = null;
        restarted.Runner.AfterGateReceiptForTesting = () =>
            admittedBase = IntegrationGateJournal.Read(next)?.PreMergeTip;
        var result = await restarted.Runner.RunAsync(Project, "admission-next", next, _repo,
            "develop", CancellationToken.None);

        Assert.True(result.Outcome.IsSuccessfulIntegration(), result.Error);
        Assert.Equal(anchor, admittedBase);
        Assert.Equal(anchor, Head(Line() + "^1"));
        Assert.Null(IntegrationGateJournal.Read(folder));
    }

    [Fact]
    public async Task StaleOrigin_ReconcilesPublicationAndRetainsCustodyBeforeRefusingAdmission()
    {
        var stack = Build(gateDies: false, gateRed: true);
        var folder = SeedDelivery(stack, "stale-origin");
        var anchor = Head("develop");
        stack.Runner.AfterGateReceiptForTesting = () => throw new IOException("termination after receipt");
        await stack.Runner.RunAsync(Project, "stale-origin", folder, _repo, "develop", CancellationToken.None);
        var rejected = Line();
        Git(_repo, "push", "-q", "origin", rejected + ":refs/heads/develop");
        // Make the tracking ref stale even though the actual remote has moved.
        Git(_repo, "update-ref", "refs/remotes/origin/develop", anchor);
        var restarted = Build(gateDies: false);
        var report = BuildRecovery(restarted).RunOnce();
        Assert.Equal(1, report.Escalated);
        Assert.Equal(0, report.RolledBack);
        Assert.Equal(rejected, Head("origin/develop"));
        Assert.Equal(rejected, Line());
        Assert.Equal(anchor, IntegrationGateJournal.Read(folder)?.PreMergeTip);
        var next = SeedDelivery(restarted, "refused-next");
        var refused = await restarted.Runner.RunAsync(Project, "refused-next", next, _repo,
            "develop", CancellationToken.None);
        Assert.Contains("Unsettled integration gate custody", refused.Error);
        Assert.Null(IntegrationGateJournal.Read(next));
        Assert.Equal(rejected, Line());
        Assert.NotNull(IntegrationGateJournal.Read(folder));
    }

    [Fact]
    public async Task RecoveryResetBeforeCompletion_ReconstructedPassDoesNotResetAgain()
    {
        var stack = Build(gateDies: false, gateRed: true);
        var folder = SeedDelivery(stack, "recovery-reset");
        var anchor = Head("develop");
        stack.Runner.AfterGateReceiptForTesting = () => throw new IOException("termination after receipt");
        await stack.Runner.RunAsync(Project, "recovery-reset", folder, _repo, "develop", CancellationToken.None);
        var recovery = BuildRecovery(Build(gateDies: false));
        recovery.AfterRollbackForTesting = () => throw new IOException("termination after recovery reset");
        recovery.RunOnce();
        Assert.Equal(anchor, Line());
        Assert.Equal(IntegrationGatePhase.RollbackRequired, IntegrationGateJournal.Read(folder)?.Phase);

        var repeated = BuildRecovery(Build(gateDies: false)).RunOnce();
        Assert.Equal(0, repeated.RolledBack);
        Assert.Equal(1, repeated.Requeued);
        Assert.Equal(anchor, Line());
        Assert.Null(IntegrationGateJournal.Read(folder));
        Assert.Equal(0, BuildRecovery(Build(gateDies: false)).RunOnce().Branches);
    }

    [Fact]
    public async Task FailedRemoteRefresh_RetainsJournalAndRefusesNewMerge()
    {
        var stack = Build(gateDies: false, gateRed: true);
        var folder = SeedDelivery(stack, "fetch-failed");
        stack.Runner.AfterGateReceiptForTesting = () => throw new IOException("termination after receipt");
        await stack.Runner.RunAsync(Project, "fetch-failed", folder, _repo, "develop", CancellationToken.None);
        var rejected = Line();
        Git(_repo, "remote", "set-url", "origin", Path.Combine(_root, "absent.git"));
        var restarted = Build(gateDies: false);
        var recovery = BuildRecovery(restarted).RunOnce();
        Assert.Equal(1, recovery.Escalated);
        Assert.NotNull(IntegrationGateJournal.Read(folder));
        var next = SeedDelivery(restarted, "fetch-refused");
        var refused = await restarted.Runner.RunAsync(Project, "fetch-refused", next, _repo,
            "develop", CancellationToken.None);
        Assert.False(refused.Outcome.IsSuccessfulIntegration());
        Assert.Null(IntegrationGateJournal.Read(next));
        Assert.Equal(rejected, Line());
        Assert.NotNull(IntegrationGateJournal.Read(folder));
    }

    [Fact]
    public async Task LostRecoveryFence_RetainsJournalWithoutMovingTheBranch()
    {
        var stack = Build(gateDies: true);
        var folder = SeedDelivery(stack, "lost-fence");
        await stack.Runner.RunAsync(Project, "lost-fence", folder, _repo, "develop", CancellationToken.None);
        var rejected = Line();
        var restarted = Build(gateDies: false);
        using var lease = await new RefMutationLeaseService(Path.Combine(_root, "leases"))
            .AcquireAsync(Project, _repo, "develop", CancellationToken.None);
        lease.Dispose();
        Assert.Throws<IOException>(() => BuildRecovery(restarted)
            .ReconcileBeforeMerge(_repo, "develop", lease, CancellationToken.None));
        Assert.Equal(rejected, Line());
        Assert.NotNull(IntegrationGateJournal.Read(folder));
    }

    [Fact]
    public async Task ResetLocallyButRejectedMergeOnOrigin_RetainsCustodyForRepair()
    {
        var stack = Build(gateDies: false, gateRed: true);
        var folder = SeedDelivery(stack, "published-after-reset");
        var anchor = Head("develop");
        string? rejected = null;
        stack.Runner.AfterGateReceiptForTesting = () => rejected = Line();
        stack.Runner.AfterGateRollbackForTesting = () => throw new IOException("termination after reset");
        await stack.Runner.RunAsync(Project, "published-after-reset", folder, _repo, "develop", CancellationToken.None);
        Assert.Equal(anchor, Line());
        Assert.NotNull(rejected);
        Git(_repo, "push", "-q", "origin", rejected + ":refs/heads/develop");
        var recovery = BuildRecovery(Build(gateDies: false)).RunOnce();
        Assert.Equal(1, recovery.Escalated);
        Assert.Equal(0, recovery.RolledBack);
        Assert.Equal(anchor, Line());
        Assert.Equal(rejected, Head("origin/develop"));
        Assert.Equal(IntegrationGatePhase.RollbackRequired, IntegrationGateJournal.Read(folder)?.Phase);
    }

    [Theory]
    [InlineData("merge")]
    [InlineData("push")]
    public async Task StartupPublicationMustPrecedeMergeAndPushAdmission(string operation)
    {
        var crashed = Build(gateDies: true);
        var oldFolder = SeedDelivery(crashed, "startup-old");
        await crashed.Runner.RunAsync(Project, "startup-old", oldFolder, _repo, "develop", CancellationToken.None);
        var mutations = 0;
        var mutationStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var restarted = Build(gateDies: false, mutationBoundary: _ => { Interlocked.Increment(ref mutations); mutationStarted.TrySetResult(); });
        var next = SeedDelivery(restarted, "startup-next");
        var scanEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseScan = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var config = new ConfigurationBuilder().Build();
        var cache = new TaskIndexCache(restarted.Scanner, NullLogger<TaskIndexCache>.Instance, config, () =>
        {
            scanEntered.TrySetResult();
            releaseScan.Task.GetAwaiter().GetResult();
            return restarted.Scanner.ScanAllJobsRaw();
        });
        restarted.Scanner.SetIndexCache(cache);
        using var hosted = new InterruptedIntegrationGateRecoveryHostedService(restarted.Scanner,
            restarted.Recovery, NullLogger<InterruptedIntegrationGateRecoveryHostedService>.Instance);
        await hosted.StartAsync(CancellationToken.None);
        Task? request = null;
        try
        {
            await scanEntered.Task.WaitAsync(TimeSpan.FromSeconds(30));
            request = Task.Run(async () =>
            {
                if (operation == "merge")
                    await restarted.Runner.RunAsync(Project, "startup-next", next, _repo, "develop", CancellationToken.None);
                else
                    await restarted.Runner.PushIntegrationBranchAsync(Project, "startup-old", oldFolder, _repo,
                        "develop", approvedSha: Line());
            });
            await Task.WhenAny(mutationStarted.Task, request, Task.Delay(TimeSpan.FromSeconds(2)));
            Assert.Equal(0, Volatile.Read(ref mutations));
            Assert.False(request.IsCompleted);
        }
        finally
        {
            releaseScan.TrySetResult();
            if (request is not null) await request.WaitAsync(TimeSpan.FromSeconds(30));
            await hosted.StopAsync(CancellationToken.None);
        }
    }

    /// <summary>
    /// AGT-4239: Git-backed start-up repairs run after the host is healthy and
    /// keep integration and push admission closed. A merge or push requested
    /// while one runs enters no publication boundary, and proceeds once the
    /// repair ends.
    /// </summary>
    [Theory]
    [InlineData("merge")]
    [InlineData("push")]
    public async Task MergeOrPushRequestedDuringStartupRepair_WaitsForTheRepairAndThenProceeds(string operation)
    {
        var repairs = new StartupRepairAdmission(NullLogger<StartupRepairAdmission>.Instance);
        var mutations = 0;
        var stack = Build(gateDies: false, mutationBoundary: _ => Interlocked.Increment(ref mutations),
            startupRepairs: repairs);
        var folder = SeedDelivery(stack, "repair-wait");
        if (operation == "push")
        {
            var merged = await stack.Runner.RunAsync(Project, "repair-wait", folder, _repo, "develop", CancellationToken.None);
            Assert.True(merged.Outcome.IsSuccessfulIntegration(), merged.Error);
        }
        var before = Volatile.Read(ref mutations);
        using var release = new ManualResetEventSlim(false);
        var repairEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        repairs.Enqueue("CommitMetadataBackfill", StartupAdmission.Integration | StartupAdmission.Push, () =>
        {
            repairEntered.TrySetResult();
            release.Wait(TimeSpan.FromSeconds(60));
        });
        var drain = Task.Factory.StartNew(() => repairs.Drain(null, null, CancellationToken.None),
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        await repairEntered.Task.WaitAsync(TimeSpan.FromSeconds(30));

        var request = Task.Run(async () => operation == "merge"
            ? (await stack.Runner.RunAsync(Project, "repair-wait", folder, _repo, "develop", CancellationToken.None))
                .Outcome.IsSuccessfulIntegration()
            : (await stack.Runner.PushIntegrationBranchAsync(Project, "repair-wait", folder, _repo, "develop",
                approvedSha: Line())).Success);
        try
        {
            await Task.WhenAny(request, Task.Delay(TimeSpan.FromSeconds(2)));
            Assert.False(request.IsCompleted);
            Assert.Equal(before, Volatile.Read(ref mutations));
            Assert.Equal("startup-repair:CommitMetadataBackfill (running)",
                repairs.WaitingReason(operation == "merge" ? StartupAdmission.Integration : StartupAdmission.Push));
        }
        finally
        {
            release.Set();
        }

        Assert.True(await request.WaitAsync(TimeSpan.FromSeconds(60)));
        await drain.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(Volatile.Read(ref mutations) > before);
        if (operation == "push")
            Assert.Equal(Line(), Git(_origin, "rev-parse", "develop"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReviewDeliveryPreservesItsWorkerAndPublicationAcrossTwoReplacements(bool changeBase)
    {
        var worker = new HandoffWorker(_root);
        var initial = Build(false, worker: worker);
        var (folder, request) = SeedHandoff(initial, worker);
        Task<MergeIntoIntegrationResult> Merge(Stack stack) => MergeHandoff(stack, folder, request);

        var originalBase = Git(_origin, "rev-parse", "develop");
        Assert.False((await Merge(initial)).Outcome.IsSuccessfulIntegration());
        var original = Assert.IsType<IntegrationGateJournalEntry>(IntegrationGateJournal.Read(folder));
        Assert.NotNull(original.Handoff);
        Assert.Equal(1, worker.Starts);
        Assert.Equal(originalBase, Git(_origin, "rev-parse", "develop"));

        var replacement = Build(false, worker: worker);
        replacement.Recovery.RequireStartupRecovery();
        replacement.Recovery.RunOnce();
        Assert.StartsWith("held:", replacement.Recovery.GetStartupRecoveryStatus(_repo, "develop"));
        Assert.Equal("ready", replacement.Recovery.GetStartupRecoveryStatus(_repo, "another-line"));
        var competitor = new RefMutationLeaseService(Path.Combine(_root, "leases"));
        await Assert.ThrowsAsync<RefMutationLeaseService.RepositoryHoldException>(() =>
            competitor.AcquireAsync(Project, _repo, "develop", CancellationToken.None));
        using (var other = await competitor.AcquireAsync(Project, _repo, "another-line", CancellationToken.None))
            Assert.True(RefMutationLeaseService.IsCurrent(other));

        worker.Complete = true;
        replacement.Recovery.RunOnce();
        Assert.Equal(original.GatedSha, Line());
        Assert.Equal("ready", replacement.Recovery.GetStartupRecoveryStatus(_repo, "develop"));
        if (changeBase)
        {
            File.WriteAllText(Path.Combine(_repo, "new-base.txt"), "New base");
            Git(_repo, "add", "new-base.txt");
            Git(_repo, "commit", "-q", "-m", "New origin base");
            Git(_repo, "push", "-q", "origin", "develop");
        }

        replacement.Runner.AfterHandoffPushForTesting = () => throw new IOException("Coordinator stopped after push");
        var interrupted = await Merge(replacement);
        Assert.Equal("Coordinator stopped after push", interrupted.Error);
        var published = Git(_origin, "rev-parse", "develop");
        Assert.NotEqual(originalBase, published);
        Assert.Equal(changeBase ? 2 : 1, worker.Starts);
        Assert.Equal(!changeBase, published == original.GatedSha);
        Assert.NotNull(IntegrationGateJournal.Read(folder)?.Handoff);

        var last = Build(false, worker: worker);
        last.Recovery.RunOnce();
        Assert.True((await Merge(last)).Outcome.IsSuccessfulIntegration());
        Assert.Equal(published, Git(_origin, "rev-parse", "develop"));
        Assert.Equal(changeBase ? 2 : 1, worker.Starts);
        Assert.Equal(published, MergeStep(last, folder).ApprovedIntegrationSha);
        Assert.Null(IntegrationGateJournal.Read(folder));
    }

    [Theory]
    [InlineData("malformed-json")]
    [InlineData("missing-result")]
    [InlineData("transfer-io")]
    [InlineData("transfer-timeout")]
    public async Task UnusableDetachedVerdictReconcilesTheRefGrant(string failure)
    {
        var worker = new HandoffWorker(_root);
        var initial = Build(false, worker: worker);
        var (folder, request) = SeedHandoff(initial, worker);
        var originalBase = Git(_origin, "rev-parse", "develop");
        Assert.False((await MergeHandoff(initial, folder, request)).Outcome.IsSuccessfulIntegration());
        var journal = Assert.IsType<IntegrationGateJournalEntry>(IntegrationGateJournal.Read(folder));
        var handoff = Assert.IsType<IntegrationGateHandoff>(journal.Handoff);
        worker.Complete = true;
        worker.DownloadFailure = failure;

        var replacement = Build(false, worker: worker);
        replacement.Recovery.RequireStartupRecovery();
        if (failure.StartsWith("transfer-", StringComparison.Ordinal))
        {
            replacement.Recovery.RunOnce();
            Assert.StartsWith("held:", replacement.Recovery.GetStartupRecoveryStatus(_repo, "develop"));
            var pending = Assert.IsType<IntegrationGateHandoff>(IntegrationGateJournal.Read(folder)?.Handoff);
            Assert.Equal(handoff.RunId, pending.RunId);
            Assert.Equal(handoff.RefFence, pending.RefFence);
            Assert.Null(pending.RecoveredGate);
            Assert.Equal(journal.GatedSha, Line());
            worker.Clock.SetUtcNow(handoff.Deadline);
        }

        replacement.Recovery.RunOnce();
        Assert.Equal("ready", replacement.Recovery.GetStartupRecoveryStatus(_repo, "develop"));
        Assert.Null(IntegrationGateJournal.Read(folder));
        Assert.Equal(AcceptedIntegrationFailureCodes.GateInterrupted, MergeStep(replacement, folder).FailureCode);
        Assert.Equal(originalBase, Line());
        Assert.Equal(originalBase, Git(_origin, "rev-parse", "develop"));
        Assert.Equal(1, worker.Starts);
        var competitor = new RefMutationLeaseService(Path.Combine(_root, "leases"));
        using var lease = await competitor.AcquireAsync(Project, _repo, "develop", CancellationToken.None);
        Assert.True(RefMutationLeaseService.IsCurrent(lease));
    }

    /// <summary>
    /// AGT-4749, the 6 December 2026 incident: the develop handoff is reserved,
    /// Studio loses the coordinator, the gate host restarts under the detached
    /// worker, and Studio restarts. Recovery must release the handoff through
    /// the interrupted-gate path, and the next merge into develop must enter.
    /// </summary>
    [Fact]
    public async Task GateHostRestartLosesTheHandoffRun_StudioRestartReleasesItAndTheNextMergeEnters()
    {
        using var worker = new HandoffWorker(_root, localHost: true);
        var initial = Build(false, worker: worker);
        var (folder, request) = SeedHandoff(initial, worker);
        var originalBase = Git(_origin, "rev-parse", "develop");

        // The coordinator stops while the detached gate runs on the gate host.
        Assert.False((await MergeHandoff(initial, folder, request)).Outcome.IsSuccessfulIntegration());
        var journal = Assert.IsType<IntegrationGateJournalEntry>(IntegrationGateJournal.Read(folder));
        var handoff = Assert.IsType<IntegrationGateHandoff>(journal.Handoff);
        Assert.Equal(journal.GatedSha, Line());

        // Another delivery meets the held ref: a replayable host fault naming
        // the handoff, never a manual integration error.
        var blocked = Build(false);
        var next = SeedDelivery(blocked, "after-handoff");
        var refused = await blocked.Runner.RunAsync(Project, "after-handoff", next, _repo, "develop", CancellationToken.None);
        Assert.Equal(MergeIntoIntegrationOutcome.Error, refused.Outcome);
        Assert.Equal(AcceptedIntegrationFailureCodes.GateInterrupted, refused.FailureCode);
        Assert.StartsWith(MergeIntoDevelopRunner.HandoffHoldReasonPrefix, refused.Error);
        Assert.Contains(journal.Owner!, refused.Error);
        Assert.Contains($"fence {handoff.RefFence}", refused.Error);
        Assert.Equal(AcceptedIntegrationFailureCodes.GateInterrupted, MergeStep(blocked, next).FailureCode);
        Assert.True(GateEnvironmentRetryFactsReader.IsGateEnvironmentFailure(Status(blocked, "after-handoff")));
        Assert.True(GateEnvironmentRetryFactsReader.IsOperatorReplayable(Status(blocked, "after-handoff")));

        // Studio restarts while the worker still runs: the handoff is kept.
        var whileRunning = Build(false, worker: worker);
        whileRunning.Recovery.RequireStartupRecovery();
        whileRunning.Recovery.RunOnce();
        Assert.StartsWith("held:", whileRunning.Recovery.GetStartupRecoveryStatus(_repo, "develop"));
        Assert.NotNull(IntegrationGateJournal.Read(folder)?.Handoff);

        // The gate host restarts: the worker dies, its run folder stays.
        worker.RestartHost();
        Assert.True(Directory.Exists(worker.RunFolder));

        var restarted = Build(false, worker: worker);
        restarted.Recovery.RequireStartupRecovery();
        var report = restarted.Recovery.RunOnce();

        Assert.Equal(1, report.Branches);
        Assert.Equal(1, report.RolledBack);
        Assert.Equal(1, report.Requeued);
        Assert.Equal(0, report.Escalated);
        Assert.Equal("ready", restarted.Recovery.GetStartupRecoveryStatus(_repo, "develop"));
        Assert.Null(IntegrationGateJournal.Read(folder));
        Assert.Equal(AcceptedIntegrationFailureCodes.GateInterrupted, MergeStep(restarted, folder).FailureCode);
        Assert.Equal(originalBase, Line());
        Assert.Equal(originalBase, Git(_origin, "rev-parse", "develop"));
        // A launch that reaches the host late can never run a worker nobody waits for.
        Assert.True(File.Exists(Path.Combine(worker.RunFolder!, "cancel")));
        Assert.Equal(1, worker.Starts);

        // The refused delivery integrates on its replay: the merge acquires the ref.
        var replay = Build(false);
        var merged = await replay.Runner.RunAsync(Project, "after-handoff", next, _repo, "develop", CancellationToken.None);
        Assert.True(merged.Outcome.IsSuccessfulIntegration(), merged.Error);
        Assert.NotEqual(originalBase, Line());
    }

    /// <summary>
    /// AGT-4805, the 7 December 2026 incident: a delivery that changes runtime
    /// assets holds the develop handoff while its gate and publication have not
    /// settled. A queued delivery meets the hold. It is refused as a replayable
    /// hold, its card stays queued (not conflict-skipped), and the bounded
    /// ladder never spends a rung on it or parks it, however long the hold lasts.
    /// </summary>
    [Fact]
    public async Task HeldRuntimeAssetHandoff_QueuedDeliveryWaitsWithoutSpendingOrParkingItsLadder()
    {
        using var worker = new HandoffWorker(_root, localHost: true);
        var holder = Build(false, worker: worker);
        var (folder, request) = SeedHandoff(holder, worker, runtimeAsset: true);
        Assert.False((await MergeHandoff(holder, folder, request)).Outcome.IsSuccessfulIntegration());
        Assert.NotNull(IntegrationGateJournal.Read(folder)?.Handoff);

        var queued = Build(false);
        var next = SeedDelivery(queued, "queued-behind-handoff");
        var refused = await queued.Runner.RunAsync(
            Project, "queued-behind-handoff", next, _repo, "develop", CancellationToken.None);

        Assert.Equal(AcceptedIntegrationFailureCodes.GateInterrupted, refused.FailureCode);
        var status = Status(queued, "queued-behind-handoff");
        Assert.NotEqual(IntegrationStatuses.ConflictSkipped, status.Status);
        Assert.True(GateEnvironmentRetryFactsReader.IsHandoffHold(status));
        Assert.False(GateEnvironmentRetryFactsReader.IsPersistentHostFailure(status));
        var card = queued.Scanner.FindJob("queued-behind-handoff", _watchPath)!;
        var failedAt = worker.Clock.GetUtcNow();
        foreach (var spent in new[] { 0, 3 })
        {
            var decision = GateEnvironmentRetryPolicy.Decide(GateEnvironmentRetryFactsReader.Facts(
                card, status, reviewPassed: true, spent, lastAttemptAt: null, failedAt,
                GateEnvironmentRetryOptions.Default, failedAt.AddDays(1)));
            Assert.Equal(GateEnvironmentRetryAction.Retry, decision.Action);
            Assert.Equal(0, decision.AttemptsSpent);
        }
    }

    /// <summary>
    /// AGT-4749 live path: Studio keeps running, the gate host restarts under the
    /// detached worker, and the gate ends at the next probe instead of the run
    /// deadline, with the merge rolled back and the handoff released.
    /// </summary>
    [Fact]
    public async Task GateHostRestartDuringALiveGate_EndsTheRunAndReleasesTheHandoffWithinTheBound()
    {
        using var worker = new HandoffWorker(_root, localHost: true) { CoordinatorStopsAtFirstProbe = false };
        // The first probe finds the worker running; then the gate host restarts.
        worker.AfterRunningProbe = worker.RestartHost;
        var stack = Build(false, worker: worker, remoteRunner: true);
        var (folder, request) = SeedHandoff(stack, worker);
        var originalBase = Git(_origin, "rev-parse", "develop");

        // The fixture clock drives the five-second probe interval: one second
        // per 50 ms, far short of the run deadline the gate would otherwise wait for.
        using var pump = new CancellationTokenSource();
        var probes = Task.Run(async () =>
        {
            while (!pump.IsCancellationRequested)
            {
                worker.Clock.Advance(TimeSpan.FromSeconds(1));
                await Task.Delay(50);
            }
        });
        var started = worker.Clock.GetUtcNow();
        MergeIntoIntegrationResult result;
        try
        {
            // Without loss detection the gate polls until its run deadline, hours away.
            var bound = TimeSpan.FromSeconds(RemoteGateOptions.DefaultDetachedWorkerStartGraceSeconds);
            result = await MergeHandoff(stack, folder, request).WaitAsync(bound);
        }
        finally
        {
            pump.Cancel();
            await probes;
        }
        Assert.True(worker.Clock.GetUtcNow() - started
                < TimeSpan.FromSeconds(RemoteGateOptions.DefaultDetachedWorkerStartGraceSeconds),
            "the lost run outlived the configured bound");

        Assert.Equal(MergeIntoIntegrationOutcome.GateEnvironmentFailure, result.Outcome);
        Assert.Contains("is gone without a verdict", result.Error);
        Assert.Null(IntegrationGateJournal.Read(folder));
        Assert.Equal(originalBase, Line());
        Assert.Equal(originalBase, Git(_origin, "rev-parse", "develop"));
        Assert.True(File.Exists(Path.Combine(worker.RunFolder!, "cancel")));
        var competitor = new RefMutationLeaseService(Path.Combine(_root, "leases"));
        using var lease = await competitor.AcquireAsync(Project, _repo, "develop", CancellationToken.None);
        Assert.True(RefMutationLeaseService.IsCurrent(lease));
    }

    /// <summary>
    /// AGT-4749, the 6 December 2026 incident as the operator corrected it: the
    /// detached gate is green, and the publication after it fails with
    /// <c>runtime-compatibility-unavailable</c> because the installation has no
    /// runtime compatibility artifact root. The handoff must not hold develop:
    /// the unpublished merge is rolled back, the handoff is released through the
    /// lease service, and the next merge into develop acquires the ref.
    /// </summary>
    [Fact]
    public async Task GreenGateThenRuntimeCompatibilityUnavailable_ReleasesTheHandoffAndTheNextMergeEnters()
    {
        var worker = new HandoffWorker(_root) { CoordinatorStopsAtFirstProbe = false, Complete = true };
        var stack = Build(false, worker: worker);
        var (folder, request) = SeedHandoff(stack, worker, runtimeAsset: true);
        var originalBase = Git(_origin, "rev-parse", "develop");

        var result = await MergeHandoff(stack, folder, request);

        Assert.Equal(1, worker.Starts);
        Assert.Equal(MergeIntoIntegrationOutcome.RuntimeCatalogWaiting, result.Outcome);
        Assert.Null(result.FailureCode);
        Assert.Contains("runtime-compatibility-unavailable", result.Error);
        Assert.Equal("runtime-compatibility-unavailable: Set an absolute runtime compatibility artifact directory.",
            stack.Scanner.FindJob(request.JobId, _watchPath)?.ParkedBlocker?.Reason);
        Assert.Contains("was released", result.Error);
        Assert.Equal(PipelineStepStatus.Pending, MergeStep(stack, folder).Status);
        Assert.Null(IntegrationGateJournal.Read(folder));
        Assert.Equal(originalBase, Line());
        Assert.Equal(originalBase, Git(_origin, "rev-parse", "develop"));
        await AssertNextMergeEntersAsync(originalBase);
    }

    /// <summary>
    /// AGT-5045: files the deployed readers read by content above the 2 MiB fixture limit can
    /// never pass. Integration fails at once with its own failure code and names the measured
    /// total and the largest files; no runtime catalog wait starts, so the card escalates now
    /// instead of after six hours as <c>RuntimeCatalogTimedOut</c>.
    /// </summary>
    [Fact]
    public async Task GreenGateThenFixtureLimit_FailsAtOnceWithoutACatalogWait()
    {
        var worker = new HandoffWorker(_root) { CoordinatorStopsAtFirstProbe = false, Complete = true };
        var stack = Build(false, worker: worker);
        var files = new Dictionary<string, string>
        {
            [ProjectPreparationPaths.Definition] = "schemaVersion: 1\nstack: [node]\ncommands:\n"
                + "  prepare: .agent-studio/prepare\n  test:\n    - node scripts/check-a.mjs\n    - node scripts/check-b.mjs\n",
            [ProjectPreparationPaths.Script] = "#!/bin/sh\ntrue\n",
            ["scripts/check-a.mjs"] = "//" + new string('a', 1200 * 1024) + "\n",
            ["scripts/check-b.mjs"] = "//" + new string('b', 1000 * 1024) + "\n",
        };
        var (folder, request) = SeedHandoff(stack, worker, files: files);
        var originalBase = Git(_origin, "rev-parse", "develop");

        var result = await MergeHandoff(stack, folder, request);

        Assert.Equal(MergeIntoIntegrationOutcome.Error, result.Outcome);
        Assert.Equal(AcceptedIntegrationFailureCodes.RuntimeAssetFixtureLimit, result.FailureCode);
        Assert.Contains("runtime-asset-fixture-limit", result.Error);
        Assert.Contains($"above the limit of {2 * 1024 * 1024} bytes", result.Error);
        Assert.Contains($"scripts/check-a.mjs ({1200 * 1024 + 3} bytes), scripts/check-b.mjs ({1000 * 1024 + 3} bytes)",
            result.Error);
        Assert.Contains("was released", result.Error);
        Assert.Equal(TaskStates.Escalated,
            MonolithTransitionAdapter.IntegrationResult(result.Outcome.ToString(), 0).TaskState);
        Assert.StartsWith("[runtime-asset-fixture-limit] ", RemoteDeliveryParkReason.For(result));
        Assert.Null(MergeIntoDevelopRunner.ReadRuntimeCatalogWait(stack.Pipeline.Read(folder), request.ReviewedResultSha));
        Assert.Null(await stack.Runner.CheckRuntimeCatalogWaitAsync(request, operatorRetry: false));
        Assert.Equal(AcceptedIntegrationFailureCodes.RuntimeAssetFixtureLimit, MergeStep(stack, folder).FailureCode);
        Assert.Null(IntegrationGateJournal.Read(folder));
        Assert.Equal(originalBase, Line());
        Assert.Equal(originalBase, Git(_origin, "rev-parse", "develop"));
        await AssertNextMergeEntersAsync(originalBase);
    }

    [Fact]
    public async Task DeferredPushWithoutCatalog_ProjectsBlockerAndBacksOff()
    {
        var stack = Build(false);
        const string jobId = "deferred-catalog";
        var folder = SeedDelivery(stack, jobId, TaskStates.Completed, runtimeAsset: true);
        var merge = await stack.Runner.RunAsync(Project, jobId, folder, _repo, "develop", CancellationToken.None);
        Assert.True(merge.Outcome.IsSuccessfulIntegration(), merge.Error);
        var push = await stack.Runner.PushIntegrationBranchAsync(Project, jobId, folder, _repo, "develop",
            approvedSha: Line());
        Assert.Equal("runtime-compatibility-unavailable", push.Status);
        var blocker = Assert.IsType<ParkedBlockerStatus>(stack.Scanner.FindJob(jobId, _watchPath)?.ParkedBlocker);
        Assert.Equal("runtime-compatibility", blocker.BlockerType);
        Assert.Equal("runtime-compatibility-unavailable: Set an absolute runtime compatibility artifact directory.", blocker.Reason);

        var step = Assert.Single(stack.Pipeline.Read(folder)!.Steps,
            item => item.StepId == PipelineCatalogue.MergeIntoDevelopPushStepId);
        var failedAt = step.CompletedAt!.Value;
        Assert.Equal(1, step.MissingRuntimeCatalogAttempts);
        var clock = new FakeTimeProvider(new DateTimeOffset(failedAt));
        var backstop = new IntegrationPushBackstopHostedService(stack.Scanner, stack.Settings, stack.Pipeline, stack.Runner,
            new ConfigurationBuilder().Build(), NullLogger<IntegrationPushBackstopHostedService>.Instance,
            timeProvider: clock);
        Assert.Equal(0, await backstop.RunOnceAsync());
        Assert.Equal(step, stack.Pipeline.Read(folder)!.Steps.Single(item => item.StepId == step.StepId));
        Assert.False(stack.Runner.ShouldDeferMissingCatalogPush(step, MergeStep(stack, folder), failedAt.AddSeconds(30)));
        Assert.True(stack.Runner.ShouldDeferMissingCatalogPush(step with { MissingRuntimeCatalogAttempts = 6 },
            MergeStep(stack, folder), failedAt.AddMinutes(9)));
        Assert.False(stack.Runner.ShouldDeferMissingCatalogPush(step with { MissingRuntimeCatalogAttempts = 6 },
            MergeStep(stack, folder), failedAt.AddMinutes(10)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UnresolvedRuntimeReaderAppearsInPushLogLaneEventAndCardStatus(bool inline)
    {
        const string instance = "runner/retired-review-worker";
        const string revision = "f2b1d3e8757e62c190c15a1eedbd812782ff2de8";
        const string status = "runtime-compatibility-unavailable";
        const string detail = $"Recorded runner release identity for {instance} is unavailable.";
        var artifacts = Directory.CreateDirectory(Path.Combine(_root, "catalog")).FullName;
        File.WriteAllText(Path.Combine(artifacts, "catalog.json"), JsonSerializer.Serialize(new[]
        {
            new { role = "studio", release = "release", revision, archive = "studio.zip", entryPoint = "probe",
                sha256 = new string('a', 64) },
        }));
        var publication = new RuntimeAssetPublication(artifacts, Path.Combine(_root, "receipts"),
            _ => Task.FromResult(new RuntimeReaderCohort([
                new("studio", "live", "release", revision, null, []),
                new("runner", instance, null, null, null, []),
            ])), typeof(GitService).Assembly);
        using var worker = inline
            ? new HandoffWorker(_root) { CoordinatorStopsAtFirstProbe = false, Complete = true }
            : null;
        var logger = new PushLogger();
        var stack = Build(false, worker: worker, publication: publication, logger: logger);
        var baseline = Git(_origin, "rev-parse", "develop");
        const string jobId = "handoff";
        string folder;
        if (worker is not null)
        {
            (folder, var request) = SeedHandoff(stack, worker, runtimeAsset: true);
            using var delivery = IntegrationLaneEvents.BeginDelivery(1);
            var result = await MergeHandoff(stack, folder, request);
            Assert.Equal(MergeIntoIntegrationOutcome.RuntimeCatalogWaiting, result.Outcome);
            Assert.Equal(baseline, Line());
        }
        else
        {
            folder = SeedDelivery(stack, jobId, runtimeAsset: true);
            var merge = await stack.Runner.RunAsync(Project, jobId, folder, _repo, "develop", CancellationToken.None);
            Assert.True(merge.Outcome.IsSuccessfulIntegration(), merge.Error);
            var push = await stack.Runner.PushIntegrationBranchAsync(Project, jobId, folder, _repo, "develop",
                approvedSha: Line(), deliverySequence: 1);
            Assert.Equal(status, push.Status);
            Assert.Equal(detail, push.Error);
        }

        var log = Assert.Single(logger.PushLines);
        Assert.Contains($"status={status}", log);
        Assert.EndsWith($"detail={detail}", log);
        var laneEvent = Assert.Single(IntegrationLaneEvents.Read(folder), entry => entry.Kind == "push-finished");
        Assert.Equal(status, laneEvent.Outcome);
        Assert.Equal(detail, laneEvent.Reason);
        var integration = Status(stack, jobId);
        Assert.Equal(IntegrationStatuses.Pending, integration.Status);
        Assert.Contains(detail, integration.Detail);
        Assert.Contains(detail, integration.Failure?.Reason);
        Assert.Equal(baseline, Git(_origin, "rev-parse", "develop"));
    }

    private sealed class PushLogger : ILogger<MergeIntoDevelopRunner>
    {
        internal List<string> PushLines { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var line = formatter(state, exception);
            if (line.StartsWith("merge-into-develop-push ", StringComparison.Ordinal))
                PushLines.Add(line);
        }
    }

    /// <summary>
    /// The same incident across an API restart: the gate run on the host is
    /// READY, the restarted process recovers its verdict and replays the
    /// publication, the publication fails, and the handoff is released instead
    /// of being replayed again and again.
    /// </summary>
    [Fact]
    public async Task ReadyGateReplayedAfterRestart_PublicationFails_ReleasesTheHandoffAndTheNextMergeEnters()
    {
        var worker = new HandoffWorker(_root);
        var initial = Build(false, worker: worker);
        var (folder, request) = SeedHandoff(initial, worker, runtimeAsset: true);
        var originalBase = Git(_origin, "rev-parse", "develop");
        Assert.False((await MergeHandoff(initial, folder, request)).Outcome.IsSuccessfulIntegration());
        Assert.NotNull(IntegrationGateJournal.Read(folder)?.Handoff);

        // The run finished on the gate host; the API restarts.
        worker.Complete = true;
        var restarted = Build(false, worker: worker);
        restarted.Recovery.RequireStartupRecovery();
        restarted.Recovery.RunOnce();
        Assert.Equal("ready", restarted.Recovery.GetStartupRecoveryStatus(_repo, "develop"));
        var recovered = Assert.IsType<IntegrationGateHandoff>(IntegrationGateJournal.Read(folder)?.Handoff);
        Assert.NotNull(recovered.RecoveredGate);

        // The handoff replay the push backstop enqueues publishes and fails.
        var replayed = await MergeHandoff(restarted, folder, request);

        Assert.Equal(MergeIntoIntegrationOutcome.RuntimeCatalogWaiting, replayed.Outcome);
        Assert.Contains("runtime-compatibility-unavailable", replayed.Error);
        Assert.Null(IntegrationGateJournal.Read(folder));
        Assert.Equal(originalBase, Line());
        Assert.Equal(originalBase, Git(_origin, "rev-parse", "develop"));
        Assert.Equal(1, worker.Starts);
        await AssertNextMergeEntersAsync(originalBase);
    }

    /// <summary>
    /// The process stops after the failed publication was recorded but before
    /// the rollback and the release. Startup recovery must settle the handoff,
    /// not keep it for a replay that would fail the same way.
    /// </summary>
    [Fact]
    public async Task PublicationFailureRecordedThenApiRestart_StartupRecoveryReleasesTheHandoff()
    {
        var worker = new HandoffWorker(_root) { CoordinatorStopsAtFirstProbe = false, Complete = true };
        var stack = Build(false, worker: worker);
        var (folder, request) = SeedHandoff(stack, worker, runtimeAsset: true);
        var originalBase = Git(_origin, "rev-parse", "develop");
        stack.Runner.AfterHandoffPublicationFailureForTesting = () => throw new IOException("API stopped");

        Assert.Equal("API stopped", (await MergeHandoff(stack, folder, request)).Error);
        var journal = Assert.IsType<IntegrationGateJournalEntry>(IntegrationGateJournal.Read(folder));
        Assert.Equal("runtime-compatibility-unavailable", journal.Handoff?.PublicationFailure);
        Assert.Equal(journal.GatedSha, Line());
        await Assert.ThrowsAsync<RefMutationLeaseService.RepositoryHoldException>(() =>
            new RefMutationLeaseService(Path.Combine(_root, "leases"))
                .AcquireAsync(Project, _repo, "develop", CancellationToken.None));

        var restarted = Build(false, worker: worker);
        restarted.Recovery.RequireStartupRecovery();
        var report = restarted.Recovery.RunOnce();

        Assert.Equal(1, report.RolledBack);
        Assert.Equal(1, report.Requeued);
        Assert.Equal(0, report.Escalated);
        Assert.Equal("ready", restarted.Recovery.GetStartupRecoveryStatus(_repo, "develop"));
        Assert.Null(IntegrationGateJournal.Read(folder));
        Assert.Equal(AcceptedIntegrationFailureCodes.GateInterrupted, MergeStep(restarted, folder).FailureCode);
        Assert.Equal(originalBase, Line());
        await AssertNextMergeEntersAsync(originalBase);
    }

    /// <summary>
    /// A handoff whose replays keep ending without a conclusion is bounded:
    /// after <see cref="IntegrationHandoffDecisions.MaxReplays"/> replays recovery
    /// rolls the unpublished merge back and releases the handoff.
    /// </summary>
    [Fact]
    public async Task HandoffWithSpentReplays_IsSettledInsteadOfReplayedAgain()
    {
        var worker = new HandoffWorker(_root);
        var initial = Build(false, worker: worker);
        var (folder, request) = SeedHandoff(initial, worker);
        var originalBase = Git(_origin, "rev-parse", "develop");
        Assert.False((await MergeHandoff(initial, folder, request)).Outcome.IsSuccessfulIntegration());
        worker.Complete = true;
        var restarted = Build(false, worker: worker);
        restarted.Recovery.RunOnce();
        var journal = Assert.IsType<IntegrationGateJournalEntry>(IntegrationGateJournal.Read(folder));
        Assert.NotNull(journal.Handoff?.RecoveredGate);

        // Each replay the runner started stopped before it concluded.
        IntegrationGateJournal.RecordHandoff(folder, journal.Owner!,
            journal.Handoff! with { Replays = IntegrationHandoffDecisions.MaxReplays });
        Assert.False(restarted.Recovery.PrepareHandoffReplay(folder, IntegrationGateJournal.Read(folder)!,
            CancellationToken.None));

        Assert.Null(IntegrationGateJournal.Read(folder));
        Assert.Equal(AcceptedIntegrationFailureCodes.GateInterrupted, MergeStep(restarted, folder).FailureCode);
        Assert.Equal(originalBase, Line());
        await AssertNextMergeEntersAsync(originalBase);
    }

    private async Task AssertNextMergeEntersAsync(string originalBase)
    {
        var competitor = new RefMutationLeaseService(Path.Combine(_root, "leases"));
        using (var lease = await competitor.AcquireAsync(Project, _repo, "develop", CancellationToken.None))
            Assert.True(RefMutationLeaseService.IsCurrent(lease));
        var next = Build(false);
        var folder = SeedDelivery(next, "after-publication");
        var merged = await next.Runner.RunAsync(Project, "after-publication", folder, _repo, "develop", CancellationToken.None);
        Assert.True(merged.Outcome.IsSuccessfulIntegration(), merged.Error);
        Assert.NotEqual(originalBase, Line());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CatalogGap_HoldsReviewedDeliveryUntilPublicationOrDeadline(bool expires)
    {
        if (OperatingSystem.IsWindows()) return;
        using var worker = new HandoffWorker(_root) { CoordinatorStopsAtFirstProbe = false, Complete = true };
        var clock = new FakeTimeProvider();
        var artifacts = Directory.CreateDirectory(Path.Combine(_root, "catalog")).FullName;
        const string revision = "f2b1d3e8757e62c190c15a1eedbd812782ff2de8";
        var publication = new RuntimeAssetPublication(artifacts, Path.Combine(_root, "receipts"),
            _ => Task.FromResult(new RuntimeReaderCohort([new("studio", "live", "release", revision, null, [])])),
            typeof(GitService).Assembly);
        var stack = Build(false, worker: worker, publication: publication, catalogTime: clock);
        var (folder, request) = SeedHandoff(stack, worker, runtimeAsset: true);
        var baseline = Git(_origin, "rev-parse", "develop");
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var queue = new RemoteDeliveryIntegrationCoordinator(
            delivery => MergeHandoff(stack, folder, delivery),
            NullLogger<RemoteDeliveryIntegrationCoordinator>.Instance,
            checkCatalogWait: async (delivery, byOperator) =>
            {
                var result = await stack.Runner.CheckRuntimeCatalogWaitAsync(delivery, byOperator);
                if (result?.Outcome == MergeIntoIntegrationOutcome.RuntimeCatalogWaiting)
                    waiting.TrySetResult();
                return result;
            }) { HoldRetryDelay = TimeSpan.FromMilliseconds(20) };

        var completed = queue.EnqueueAsync(request);
        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.False(completed.IsCompleted);
        Assert.Equal(baseline, Git(_origin, "rev-parse", "develop"));
        Assert.Null(IntegrationGateJournal.Read(folder));
        Assert.Equal(1, worker.Starts);

        if (expires)
        {
            clock.Advance(TimeSpan.FromHours(6));
            var timedOut = await completed.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Equal(MergeIntoIntegrationOutcome.RuntimeCatalogTimedOut, timedOut.Outcome);
            Assert.Contains("within six hours", timedOut.Error);
            Assert.Equal(TaskStates.Escalated, RemoteDeliveryParkReason.ReviewLane(timedOut.Outcome.ToString(), TaskStates.HumanReview));
            var saved = stack.Pipeline.Read(folder)!.Steps.Single(step => step.StepId == PipelineCatalogue.MergeIntoDevelopPushStepId);
            Assert.Equal("runtime-catalog-timeout", saved.Verdict);
            Assert.Equal(timedOut, await queue.EnqueueAsync(request, discardCompletedReplay: true));
            Assert.Equal(saved.CompletedAt, stack.Pipeline.Read(folder)!.Steps
                .Single(step => step.StepId == PipelineCatalogue.MergeIntoDevelopPushStepId).CompletedAt);
            Assert.Equal(1, worker.Starts);
            Assert.Equal(baseline, Git(_origin, "rev-parse", "develop"));
            return;
        }

        var archivePath = Path.Combine(artifacts, "studio.zip");
        using (var zip = ZipFile.Open(archivePath, ZipArchiveMode.Create))
        using (var entry = new StreamWriter(zip.CreateEntry("probe").Open()))
        {
            entry.WriteLine("#!/bin/sh");
            entry.WriteLine("""echo '{"Compatible":true}'""");
        }
        var catalogPath = Path.Combine(artifacts, "catalog.json");
        File.WriteAllText(catalogPath + ".tmp", JsonSerializer.Serialize(new[]
        {
            new { role = "studio", release = "release", revision, archive = "studio.zip", entryPoint = "probe",
                sha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(archivePath))) },
        }));
        File.Move(catalogPath + ".tmp", catalogPath);
        var published = await completed.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.True(published.Outcome.IsSuccessfulIntegration(), published.Error);
        Assert.Equal(published.MergedSha, Git(_origin, "rev-parse", "develop"));
        Assert.Null(stack.Scanner.FindJob(request.JobId, _watchPath)?.ParkedBlocker);
        Assert.Null(IntegrationGateJournal.Read(folder));
    }

    private (string Folder, RemoteDeliveryIntegrationRequest Request) SeedHandoff(Stack stack, HandoffWorker worker,
        bool runtimeAsset = false, IReadOnlyDictionary<string, string>? files = null)
    {
        var folder = SeedDelivery(stack, "handoff", TaskStates.AutoReview, runtimeAsset, files);
        var sha = Head("task/handoff");
        Git(_repo, "push", "-q", "origin", "task/handoff");
        ReviewSubjectStore.Write(folder, new ReviewSubjectRecord
        {
            TaskKey = "AGT-2849-handoff", RunAttemptId = "run", AttemptChainId = "chain",
            ResultSha = sha, ImmutableResultRef = "refs/heads/task/handoff",
        });
        var request = new RemoteDeliveryIntegrationRequest(Project, "handoff", folder, _watchPath,
            "develop", IntegrationStrategies.DirectMerge, PipelineTypes.Task, worker.Clock.GetUtcNow(), "review", sha);
        return (folder, request);
    }

    private Task<MergeIntoIntegrationResult> MergeHandoff(Stack stack, string folder, RemoteDeliveryIntegrationRequest request)
        => stack.Runner.RunAsync(Project, "handoff", folder, _watchPath, "develop", CancellationToken.None,
            publicationFence: apply => { apply(); return true; },
            reviewedResultSha: request.ReviewedResultSha, handoffDelivery: request);

    /// <summary>
    /// The SSH gate host of a handoff. By default every probe is answered by the
    /// fixture. <see cref="LocalHost"/> runs the real probe script and a real
    /// detached worker that holds the start lock under a local run root, so a
    /// gate host restart is the death of that worker's processes.
    /// </summary>
    private sealed class HandoffWorker(string root, bool localHost = false) : IDisposable
    {
        private byte[]? _invocationBytes;
        private int _probes;
        private Process? _process;
        public int Starts { get; private set; }
        public bool Complete { get; set; }
        public FakeTimeProvider Clock { get; } = new(DateTimeOffset.UnixEpoch);
        public string? DownloadFailure { get; set; }
        public bool LocalHost => localHost;
        public bool CoordinatorStopsAtFirstProbe { get; set; } = true;
        public Action? AfterRunningProbe { get; set; }
        public string? RunFolder { get; private set; }
        public string GateRoot => Path.Combine(root, "gate-host");

        public RemoteGateTransport Transport()
        {
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["RemoteGate:SshHost"] = "fixture-gate",
                ["RemoteGate:WorkerPath"] = "/opt/gates/worker.dll",
                ["RemoteGate:Root"] = GateRoot,
            }).Build();
            return new RemoteGateTransport(config, NullLogger<RemoteGateTransport>.Instance,
                Clock, Path.Combine(root, "transport"),
                path => Directory.Delete(path, recursive: true), runProcess: RunProcess,
                runRegistry: new RemoteGateRunRegistry(Path.Combine(root, "run-records"), Clock));
        }

        /// <summary>The gate host restarts: every process of the detached worker dies, the run folder stays.</summary>
        public void RestartHost()
        {
            if (_process is null) return;
            try
            {
                if (!_process.HasExited) _process.Kill(entireProcessTree: true);
                _process.WaitForExit(10_000);
            }
            finally
            {
                _process.Dispose();
                _process = null;
            }
        }

        public void Dispose() => RestartHost();

        private async Task RunProcess(string program, IReadOnlyList<string> args, string cwd,
            TimeSpan timeout, CancellationToken ct, Action<string>? output)
        {
            if (program == "ssh")
            {
                var command = args[^1];
                if (command.Contains("CACHE_WARM", StringComparison.Ordinal))
                    output!("CACHE_WARM");
                if (command.Contains("nohup flock worker-start.lock", StringComparison.Ordinal))
                {
                    Starts++;
                    if (localHost) await LaunchAsync(command);
                }
                if (command.Contains("echo READY", StringComparison.Ordinal))
                {
                    if (CoordinatorStopsAtFirstProbe && _probes++ == 0)
                        throw new IOException("Coordinator stopped during the gate");
                    if (localHost)
                    {
                        var lines = await ProbeLocallyAsync(command);
                        foreach (var line in lines) output!(line);
                        if (lines.Count == 0) AfterRunningProbe?.Invoke();
                    }
                    else if (Complete) output!("READY");
                }
            }
            else if (args[^1].EndsWith("/request.json", StringComparison.Ordinal))
                _invocationBytes = File.ReadAllBytes(Path.Combine(cwd, "request.json"));
            else if (args[^1] == "response.json")
            {
                if (DownloadFailure == "transfer-io") throw new IOException("Detached download failed");
                if (DownloadFailure == "transfer-timeout") throw new TimeoutException("Detached download timed out");
                var invocation = JsonSerializer.Deserialize<RemoteGateInvocation>(_invocationBytes!, RemoteBuildTestGateRunner.Json)!;
                var result = new BuildTestGateResult(BuildTestGateVerdict.Ok, 0, 1, "", "passed", true, false)
                {
                    ExpectedSha = invocation.Request.ExpectedSha, TestedSha = invocation.Request.ExpectedSha,
                    GateId = invocation.Request.GateId,
                };
                var response = new RemoteGateResponse(1, invocation.RunId, invocation.BundleSha256, result)
                {
                    InvocationSha256 = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(_invocationBytes!)),
                };
                File.WriteAllText(Path.Combine(cwd, "response.json"),
                    DownloadFailure == "malformed-json" ? "{" :
                    JsonSerializer.Serialize(DownloadFailure == "missing-result" ? response with { Result = null! } : response,
                        RemoteBuildTestGateRunner.Json));
            }
        }

        /// <summary>The detached launch on the gate host: a worker that holds the start lock until it dies.</summary>
        private async Task LaunchAsync(string command)
        {
            var start = command.IndexOf("cd '", StringComparison.Ordinal) + 4;
            RunFolder = command[start..command.IndexOf('\'', start)];
            Directory.CreateDirectory(RunFolder);
            File.WriteAllText(Path.Combine(RunFolder, "heartbeat"), "");
            _process = Process.Start(new ProcessStartInfo("flock")
            {
                ArgumentList = { "worker-start.lock", "sh", "-c", "test ! -e cancel || exit 0; touch started; exec sleep 600" },
                WorkingDirectory = RunFolder,
                UseShellExecute = false,
            })!;
            var waited = Stopwatch.StartNew();
            while (!File.Exists(Path.Combine(RunFolder, "started")))
            {
                Assert.True(waited.Elapsed < TimeSpan.FromSeconds(10), "the fixture worker did not start");
                await Task.Delay(20);
            }
        }

        private static async Task<List<string>> ProbeLocallyAsync(string command)
        {
            using var process = Process.Start(new ProcessStartInfo("sh")
            {
                ArgumentList = { "-c", command },
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            })!;
            var stdout = await process.StandardOutput.ReadToEndAsync();
            await process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            if (process.ExitCode != 0) throw new IOException("ssh exited " + process.ExitCode);
            return [.. stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];
        }
    }

    private sealed class HandoffGateRunner(RemoteGateTransport transport) : IBuildTestGateRunner
    {
        public Task<BuildTestGateResult> RunAsync(BuildTestGateRequest request,
            IReadOnlyList<string>? changedFiles, BuildProfile? profile, PostStepMode mode,
            TimeSpan timeout, CancellationToken ct)
            => transport.RunAsync(request, changedFiles, profile, mode, timeout, ct);
    }

    // ---- helpers ------------------------------------------------------------

    private TaskIntegrationStatus Status(Stack stack, string id)
    {
        stack.Integration.InvalidateCache();
        var job = stack.Scanner.FindJob(id, _watchPath)!;
        return stack.Integration.BuildLookup([job])[job.TaskKey];
    }

    private static PipelineStepExecution MergeStep(Stack stack, string folder)
        => stack.Pipeline.Read(folder)!.Steps
            .Last(step => step.StepId == PipelineCatalogue.MergeIntoDevelopStepId);

    /// <summary>
    /// A delivered card in Human Review whose work sits on its own task branch,
    /// exactly as an integrate-on-delivery run leaves it.
    /// </summary>
    private string SeedDelivery(Stack stack, string id, string state = TaskStates.HumanReview, bool runtimeAsset = false,
        IReadOnlyDictionary<string, string>? files = null)
    {
        Git(_repo, "checkout", "-q", "-b", "task/" + id, "develop");
        File.WriteAllText(Path.Combine(_repo, id + ".txt"), id + "\n");
        foreach (var (path, content) in files ?? new Dictionary<string, string>())
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(_repo, path))!);
            File.WriteAllText(Path.Combine(_repo, path), content);
        }
        if (runtimeAsset)
        {
            // A runtime asset change needs compatibility evidence before it may
            // be published; the fixture installation has none (AGT-4749).
            Directory.CreateDirectory(Path.Combine(_repo, ".quality"));
            File.WriteAllText(Path.Combine(_repo, ".quality", "agent-studio.json"), "{}\n");
        }
        Git(_repo, "add", "-A");
        Git(_repo, "commit", "-q", "-m", "feat: " + id);
        var deliverySha = Git(_repo, "rev-parse", "HEAD");
        Git(_repo, "checkout", "-q", "develop");

        var folder = Path.Combine(_watchPath, state, id);
        Directory.CreateDirectory(folder);
        File.WriteAllText(
            Path.Combine(folder, "task.json"),
            JsonSerializer.Serialize(
                new
                {
                    id,
                    key = "AGT-2849-" + id,
                    title = id,
                    state,
                    order = 1,
                    agent = "codex",
                    cliType = "codex",
                    mode = TaskModes.Coding,
                    projectName = Project,
                    ownerClientId = DefaultClientIdentity.Id,
                    commit = CommitRecord(deliverySha),
                    commits = new[] { CommitRecord(deliverySha) },
                },
                new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }));
        File.WriteAllText(Path.Combine(folder, "prompt.md"), $"Implement {id}.\n");
        File.WriteAllText(Path.Combine(folder, "status.md"), "- Result: Awaiting acceptance.\n");
        stack.Pipeline.Begin(folder, PipelineCatalogue.Standard, Project, id);
        return folder;
    }

    private string Head(string rev) => Git(_repo, "rev-parse", rev);

    /// <summary>The integration line: the Studio lane the merges and rollbacks move (AGT-2996).</summary>
    private string Line() => Head(GitService.IntegrationLaneRef("develop"));

    private Stack Build(bool gateDies, bool gateRed = false, bool recoverOnAdmission = true, Action<string>? mutationBoundary = null,
        StartupRepairAdmission? startupRepairs = null, HandoffWorker? worker = null, bool remoteRunner = false,
        RuntimeAssetPublication? publication = null, TimeProvider? catalogTime = null,
        ILogger<MergeIntoDevelopRunner>? logger = null)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["WatchPaths:0:Name"] = Project,
            ["WatchPaths:0:Path"] = _watchPath,
            ["WatchPaths:0:RootPath"] = _repo,
            ["WatchPaths:0:RepositoryPath"] = _repo,
            ["TaskRepository"] = _root,
        }).Build();

        var pipeline = new PipelineExecutionLog(TokenTestServices.Pricing(), NullLogger<PipelineExecutionLog>.Instance);
        var scanner = new TaskScannerService(
            configuration,
            NullLogger<TaskScannerService>.Instance,
            new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, configuration),
            pipelineLog: pipeline);
        var settings = new ProjectSettingsService(NullLogger<ProjectSettingsService>.Instance, configuration);
        settings.SetIntegrationBranch(Project, "develop");
        settings.SetAutoPushStrategy(Project, AutoPushStrategies.Never);
        settings.SetBuildProfile(Project, new BuildProfile { BuildCmds = ["cd ."] });
        var git = new GitService(NullLogger<GitService>.Instance, scanner, configuration, runtimeAssetPublication: publication);
        var timeline = new TimelineLog(NullLogger<TimelineLog>.Instance);
        var integration = new TaskIntegrationStatusService(
            git, settings, pipeline, NullLogger<TaskIntegrationStatusService>.Instance);
        var worktrees = new IntegrationWorktreeProvider(git);
        var leases = new RefMutationLeaseService(Path.Combine(_root, "leases"), mutationBoundary);
        var transport = worker?.Transport();
        var recovery = new InterruptedIntegrationGateRecoveryService(scanner, git, worktrees,
            pipeline, timeline, NullLogger<InterruptedIntegrationGateRecoveryService>.Instance, leases, transport);
        var runner = new MergeIntoDevelopRunner(
            git,
            pipeline,
            logger ?? NullLogger<MergeIntoDevelopRunner>.Instance,
            projectSettings: settings,
            preDevelopBuildGate: new PreDevelopBuildGate(transport is null
                ? new DyingBuildTestGateRunner(gateDies, gateRed)
                : remoteRunner
                    ? new RemoteBuildTestGateRunner(transport, NullLogger<RemoteBuildTestGateRunner>.Instance)
                    : new HandoffGateRunner(transport)),
            pushQueue: worker is null ? null : new IntegrationPushQueue(),
            batchReservations: worker is null ? null : new BatchIntegrationReservationService(),
            integrationWorktrees: worktrees, refMutationLeases: leases,
            interruptedGateRecovery: recoverOnAdmission ? recovery : null,
            startupRepairs: startupRepairs, timeProvider: catalogTime);
        return new Stack(scanner, git, settings, pipeline, timeline, integration, worktrees, runner, recovery);
    }

    /// <summary>
    /// What a restarted process has: the same durable files and the same branch,
    /// and none of the in-memory state of the run that died.
    /// </summary>
    private InterruptedIntegrationGateRecoveryService BuildRecovery(Stack stack)
        => new(
            stack.Scanner,
            stack.Git,
            stack.Worktrees,
            stack.Pipeline,
            stack.Timeline,
            NullLogger<InterruptedIntegrationGateRecoveryService>.Instance,
            new RefMutationLeaseService(Path.Combine(_root, "leases")));

    private static object CommitRecord(string sha) => new
    {
        sha,
        shortSha = sha[..8],
        message = "delivery",
        filesChanged = 1,
        files = Array.Empty<object>(),
        at = DateTimeOffset.UtcNow,
        attribution = "automatic",
        confidence = 1,
    };

    /// <summary>
    /// The gate that dies mid-run. Throwing is the in-process equivalent of the
    /// process disappearing: the merge exists, no verdict is produced, and no
    /// rollback runs.
    /// </summary>
    private sealed class DyingBuildTestGateRunner : IBuildTestGateRunner
    {
        private readonly bool _dies;

        private readonly bool _red;
        public DyingBuildTestGateRunner(bool dies, bool red) { _dies = dies; _red = red; }

        public Task<BuildTestGateResult> RunAsync(
            BuildTestGateRequest request,
            IReadOnlyList<string>? changedFiles,
            BuildProfile? profile,
            PostStepMode mode,
            TimeSpan timeout,
            CancellationToken ct)
        {
            if (_dies) throw new IOException("the gate host disappeared mid-run");
            return Task.FromResult(new BuildTestGateResult(
                _red ? BuildTestGateVerdict.Fail : BuildTestGateVerdict.Ok, _red ? 1 : 0, 10, string.Empty, "build result", true, false)
            {
                ExpectedSha = request.ExpectedSha,
                TestedSha = request.ExpectedSha,
            });
        }
    }

    private sealed record Stack(
        TaskScannerService Scanner,
        GitService Git,
        ProjectSettingsService Settings,
        PipelineExecutionLog Pipeline,
        TimelineLog Timeline,
        TaskIntegrationStatusService Integration,
        IntegrationWorktreeProvider Worktrees,
        MergeIntoDevelopRunner Runner,
        InterruptedIntegrationGateRecoveryService Recovery);

    private static string Git(string cwd, params string[] args)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo("git")
            {
                WorkingDirectory = cwd,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            },
        };
        foreach (var arg in args) process.StartInfo.ArgumentList.Add(arg);
        process.Start();
        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"git {string.Join(' ', args)} failed: {stderr}");
        return stdout.Trim();
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (Exception ex) { SilentCatch.Note(ex, "Interrupted gate test cleanup is best-effort."); }
    }
}

/// <summary>Deterministic journal persistence checks without Git or process boundaries.</summary>
public sealed class IntegrationGateRollbackJournalTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "rollback-journal-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void RollbackRequiredCannotBeClearedUntilCompletionIsRecorded()
    {
        var entry = Entry("owner");
        IntegrationGateJournal.Open(_folder, entry);
        IntegrationGateJournal.RequireRollbackOwned(_folder, entry.Owner);
        IntegrationGateJournal.ClearOwned(_folder, entry.Owner);
        IntegrationGateJournal.Clear(_folder);
        Assert.Equal(IntegrationGatePhase.RollbackRequired, IntegrationGateJournal.Read(_folder)?.Phase);
        Assert.Equal(entry.PreMergeTip, IntegrationGateJournal.Read(_folder)?.PreMergeTip);
        IntegrationGateJournal.CompleteRollbackOwned(_folder, entry.Owner);
        Assert.Equal(IntegrationGatePhase.RollbackCompleted, IntegrationGateJournal.Read(_folder)?.Phase);
        IntegrationGateJournal.ClearOwned(_folder, entry.Owner);
        Assert.Null(IntegrationGateJournal.Read(_folder));
    }

    [Fact]
    public void OldInvocationCannotChangeOrClearNewerCustody()
    {
        IntegrationGateJournal.Open(_folder, Entry("newer"));
        IntegrationGateJournal.RequireRollbackOwned(_folder, "old");
        IntegrationGateJournal.CompleteRollbackOwned(_folder, "old");
        IntegrationGateJournal.ClearOwned(_folder, "old");
        var surviving = IntegrationGateJournal.Read(_folder);
        Assert.Equal("newer", surviving?.Owner);
        Assert.Equal(IntegrationGatePhase.GateRunning, surviving?.Phase);
        Assert.Equal(Entry("newer").PreMergeTip, surviving?.PreMergeTip);
    }

    [Fact]
    public void LegacyJournalWithoutPhaseRemainsRecoverable()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(IntegrationGateJournal.PathFor(_folder))!);
        File.WriteAllText(IntegrationGateJournal.PathFor(_folder),
            JsonSerializer.Serialize(new { repoRoot = _folder, preMergeTip = new string('a', 40) }));
        Assert.Equal(IntegrationGatePhase.GateRunning, IntegrationGateJournal.Read(_folder)?.Phase);
        IntegrationGateJournal.RequireRollbackOwned(_folder, null);
        IntegrationGateJournal.CompleteRollbackOwned(_folder, null);
        Assert.Equal(IntegrationGatePhase.RollbackCompleted, IntegrationGateJournal.Read(_folder)?.Phase);
    }

    [Fact]
    public void FailedCustodyWriteIsReportedBeforeIntegrationCanProceed()
    {
        Directory.CreateDirectory(_folder);
        File.WriteAllText(Path.Combine(_folder, "post-steps"), "occupied");
        Assert.Throws<IOException>(() => IntegrationGateJournal.Open(_folder, Entry("owner")));
    }

    private IntegrationGateJournalEntry Entry(string owner) => new()
    {
        RepoRoot = _folder, Owner = owner, PreMergeTip = new string('a', 40),
        GatedSha = new string('b', 40), StartedAt = DateTimeOffset.UnixEpoch,
    };

    public void Dispose()
    {
        if (Directory.Exists(_folder)) Directory.Delete(_folder, recursive: true);
    }
}

/// <summary>Controlled startup and fault boundaries; no Git processes or live hosts.</summary>
public sealed class InterruptedIntegrationStartupAdmissionTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "integration-startup-" + Guid.NewGuid().ToString("N"));
    private readonly List<TaskInfo> _jobs = [];

    [Theory]
    [InlineData("merge")]
    [InlineData("push")]
    public async Task FirstPublicationAndOldJournalRepairBothPrecedeAdmission(string operation)
    {
        var repo = Path.Combine(_root, "missing-checkout");
        var folder = Journal("old", repo);
        var scanEntered = Signal();
        var releaseScan = Signal();
        var repairEntered = Signal();
        var releaseRepair = Signal();
        var mutations = 0;
        var graph = Build(() =>
        {
            scanEntered.TrySetResult();
            releaseScan.Task.GetAwaiter().GetResult();
            return _jobs.ToList();
        }, stage => { if (stage == "fence-published") Interlocked.Increment(ref mutations); });
        graph.Recovery.AfterJournalsReadForTesting = (root, lease) =>
        {
            Assert.Equal(repo, root);
            Assert.True(RefMutationLeaseService.IsCurrent(lease));
            Assert.NotNull(IntegrationGateJournal.Read(folder));
            repairEntered.TrySetResult();
            releaseRepair.Task.GetAwaiter().GetResult();
            Clear(folder);
        };
        using var hosted = new InterruptedIntegrationGateRecoveryHostedService(graph.Scanner, graph.Recovery,
            NullLogger<InterruptedIntegrationGateRecoveryHostedService>.Instance);
        using var requestCancellation = new CancellationTokenSource();
        Task? request = null;
        await hosted.StartAsync(CancellationToken.None);
        try
        {
            await scanEntered.Task.WaitAsync(TimeSpan.FromSeconds(30));
            request = Request(graph.Runner, operation, repo, folder, requestCancellation.Token);
            Assert.False(request.IsCompleted);
            Assert.Equal(0, Volatile.Read(ref mutations));
            Assert.Equal("waiting-for-startup-inventory", graph.Recovery.GetStartupRecoveryStatus(repo));
            releaseScan.TrySetResult();
            await repairEntered.Task.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.False(request.IsCompleted);
            Assert.Equal("repairing", graph.Recovery.GetStartupRecoveryStatus(repo));
            var waiting = graph.Recovery.WaitForStartupRecoveryAsync(repo, CancellationToken.None);
            requestCancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request!);
            Assert.False(waiting.IsCompleted);
            releaseRepair.TrySetResult();
            await waiting.WaitAsync(TimeSpan.FromSeconds(30));
            await hosted.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Equal("ready", graph.Recovery.GetStartupRecoveryStatus(repo));
            Assert.Null(IntegrationGateJournal.Read(folder));
            // Only the repair acquired a mutation lease; cancelling one caller
            // never opens the shared admission signal for another caller.
            Assert.Equal(1, Volatile.Read(ref mutations));
        }
        finally
        {
            requestCancellation.Cancel();
            releaseScan.TrySetResult();
            releaseRepair.TrySetResult();
            if (request is not null)
                try { await request; } catch (OperationCanceledException) { }
            await hosted.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task FailedRepositoryStaysHeldWhileHealthyRepositoryProceedsAndRetryRepairsOnlyHeldRepository()
    {
        var failedRepo = Path.Combine(_root, "failed-checkout");
        var healthyRepo = Path.Combine(_root, "healthy-checkout");
        var failedFolder = Journal("failed", failedRepo);
        var healthyFolder = Journal("healthy", healthyRepo);
        var probeHealthyAdmission = false;
        var graph = Build(() => _jobs.ToList(), stage =>
        {
            if (stage == "history-created" && probeHealthyAdmission)
                throw new InvalidOperationException("healthy caller reached the mutation lease");
        });
        var retryWaiting = Signal();
        var releaseRetry = Signal();
        var retryRepairEntered = Signal();
        var releaseRetryRepair = Signal();
        var failedAttempts = 0;
        var healthyAttempts = 0;
        graph.Recovery.AfterJournalsReadForTesting = (repo, lease) =>
        {
            Assert.True(RefMutationLeaseService.IsCurrent(lease));
            if (repo == failedRepo)
            {
                if (Interlocked.Increment(ref failedAttempts) == 1) throw new IOException("injected repair failure");
                retryRepairEntered.TrySetResult();
                releaseRetryRepair.Task.GetAwaiter().GetResult();
                Clear(failedFolder);
            }
            else
            {
                Interlocked.Increment(ref healthyAttempts);
                Clear(healthyFolder);
            }
        };
        using var hosted = new InterruptedIntegrationGateRecoveryHostedService(graph.Scanner, graph.Recovery,
            NullLogger<InterruptedIntegrationGateRecoveryHostedService>.Instance)
        {
            RetryDelayAsync = ct =>
            {
                retryWaiting.TrySetResult();
                return releaseRetry.Task.WaitAsync(ct);
            },
        };
        await hosted.StartAsync(CancellationToken.None);
        try
        {
            await retryWaiting.Task.WaitAsync(TimeSpan.FromSeconds(30));
            await graph.Recovery.WaitForStartupRecoveryAsync(healthyRepo, CancellationToken.None);
            Assert.Equal("ready", graph.Recovery.GetStartupRecoveryStatus(healthyRepo));
            Assert.Contains("held: injected repair failure", graph.Recovery.GetStartupRecoveryStatus(failedRepo));
            Assert.NotNull(IntegrationGateJournal.Read(failedFolder));
            var failedAdmission = graph.Recovery.WaitForStartupRecoveryAsync(failedRepo, CancellationToken.None);
            Assert.False(failedAdmission.IsCompleted);
            using var cancelled = new CancellationTokenSource();
            var merge = Request(graph.Runner, "merge", failedRepo, failedFolder, cancelled.Token);
            var push = Request(graph.Runner, "push", failedRepo, failedFolder, cancelled.Token);
            Assert.False(merge.IsCompleted);
            Assert.False(push.IsCompleted);
            probeHealthyAdmission = true;
            var admitted = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                Request(graph.Runner, "push", healthyRepo, healthyFolder, CancellationToken.None));
            Assert.Equal("healthy caller reached the mutation lease", admitted.Message);
            probeHealthyAdmission = false;
            cancelled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => merge);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => push);
            // A live journal opened after healthy admission belongs to its live
            // owner. Retrying another repository must leave it alone.
            var liveFolder = Journal("healthy", healthyRepo);
            releaseRetry.TrySetResult();
            await retryRepairEntered.Task.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.False(failedAdmission.IsCompleted);
            Assert.NotNull(IntegrationGateJournal.Read(failedFolder));
            releaseRetryRepair.TrySetResult();
            await failedAdmission.WaitAsync(TimeSpan.FromSeconds(30));
            await hosted.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Equal("ready", graph.Recovery.GetStartupRecoveryStatus(failedRepo));
            Assert.Equal(2, failedAttempts);
            Assert.Equal(1, healthyAttempts);
            Assert.NotNull(IntegrationGateJournal.Read(liveFolder));
            Assert.Null(IntegrationGateJournal.Read(failedFolder));
        }
        finally
        {
            releaseRetry.TrySetResult();
            releaseRetryRepair.TrySetResult();
            await hosted.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task EarlierHostedMergeCallerStillWaitsForLaterRegisteredRepairWorker()
    {
        var repo = Path.Combine(_root, "host-checkout");
        var folder = Journal("host-old", repo);
        var scanEntered = Signal();
        var releaseScan = Signal();
        var mutations = 0;
        var graph = Build(() =>
        {
            scanEntered.TrySetResult();
            releaseScan.Task.GetAwaiter().GetResult();
            return _jobs.ToList();
        }, _ => Interlocked.Increment(ref mutations));
        graph.Recovery.AfterJournalsReadForTesting = (_, lease) =>
        {
            Assert.True(RefMutationLeaseService.IsCurrent(lease));
            Clear(folder);
        };
        var caller = new StartupMergeCaller(graph.Runner, repo, folder);
        using var host = new HostBuilder().ConfigureServices(services =>
        {
            services.AddSingleton<IHostedService>(caller);
            services.AddSingleton<IHostedService>(_ => new InterruptedIntegrationGateRecoveryHostedService(
                graph.Scanner, graph.Recovery, NullLogger<InterruptedIntegrationGateRecoveryHostedService>.Instance));
        }).Build();
        try
        {
            await host.StartAsync();
            await scanEntered.Task.WaitAsync(TimeSpan.FromSeconds(30));
            var request = caller.Request!;
            Assert.NotNull(request);
            Assert.False(request.IsCompleted);
            Assert.Equal(0, Volatile.Read(ref mutations));
            caller.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
            releaseScan.TrySetResult();
            var repair = host.Services.GetServices<IHostedService>()
                .OfType<InterruptedIntegrationGateRecoveryHostedService>().Single();
            await repair.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Equal("ready", graph.Recovery.GetStartupRecoveryStatus(repo));
        }
        finally
        {
            caller.Cancel();
            releaseScan.TrySetResult();
            await host.StopAsync();
        }
    }

    [Fact]
    public async Task EmptyInventoryReleasesRepositoriesWithoutJournals()
    {
        var graph = Build(() => []);
        using var hosted = new InterruptedIntegrationGateRecoveryHostedService(graph.Scanner, graph.Recovery,
            NullLogger<InterruptedIntegrationGateRecoveryHostedService>.Instance);
        var admission = graph.Recovery.WaitForStartupRecoveryAsync("new-repository", CancellationToken.None);
        Assert.False(admission.IsCompleted);
        await hosted.StartAsync(CancellationToken.None);
        try
        {
            await admission.WaitAsync(TimeSpan.FromSeconds(30));
            await hosted.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Equal("ready", graph.Recovery.GetStartupRecoveryStatus("new-repository"));
        }
        finally { await hosted.StopAsync(CancellationToken.None); }
    }

    private sealed class StartupMergeCaller(MergeIntoDevelopRunner runner, string repo, string folder) : IHostedService
    {
        private readonly CancellationTokenSource _stop = new();
        public Task? Request { get; private set; }
        public void Cancel() => _stop.Cancel();
        public Task StartAsync(CancellationToken ct)
        {
            Request = runner.RunAsync("Fixture", "new", folder, repo, "develop", _stop.Token);
            return Task.CompletedTask;
        }
        public async Task StopAsync(CancellationToken ct)
        {
            _stop.Cancel();
            if (Request is not null)
                try { await Request; } catch (OperationCanceledException) { }
            _stop.Dispose();
        }
    }

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static Task Request(MergeIntoDevelopRunner runner, string operation, string repo, string folder, CancellationToken ct)
        => operation == "merge"
            ? runner.RunAsync("Fixture", "new", folder, repo, "develop", ct)
            : runner.PushIntegrationBranchAsync("Fixture", "new", folder, repo, "develop", ct);

    private string Journal(string id, string repo)
    {
        var folder = Path.Combine(_root, "jobs", id);
        IntegrationGateJournal.Open(folder, new IntegrationGateJournalEntry
        {
            Project = "Fixture", JobId = id, RepoRoot = repo, IntegrationBranch = "develop",
            PreMergeTip = "anchor", GatedSha = "unverified", StartedAt = DateTimeOffset.UnixEpoch, Owner = Guid.NewGuid().ToString("N"),
        });
        if (_jobs.All(job => job.Id != id))
            _jobs.Add(new TaskInfo { Id = id, TaskKey = "Fixture:" + id, FolderPath = folder, State = TaskStates.HumanReview, ProjectName = "Fixture" });
        return folder;
    }

    private static void Clear(string folder)
    {
        var journal = IntegrationGateJournal.Read(folder)!;
        IntegrationGateJournal.ClearOwned(folder, journal.Owner);
    }

    private (TaskScannerService Scanner, InterruptedIntegrationGateRecoveryService Recovery, MergeIntoDevelopRunner Runner)
        Build(Func<List<TaskInfo>> scan, Action<string>? mutationBoundary = null)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskRepository"] = _root,
        }).Build();
        var scanner = new TaskScannerService(config, NullLogger<TaskScannerService>.Instance,
            new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config));
        var cache = new TaskIndexCache(scanner, NullLogger<TaskIndexCache>.Instance, config, scan);
        scanner.SetIndexCache(cache);
        var git = new GitService(NullLogger<GitService>.Instance, scanner, config);
        var pipeline = new PipelineExecutionLog(TokenTestServices.Pricing(), NullLogger<PipelineExecutionLog>.Instance);
        var timeline = new TimelineLog(NullLogger<TimelineLog>.Instance);
        var leases = new RefMutationLeaseService(Path.Combine(_root, "leases"), mutationBoundary);
        var recovery = new InterruptedIntegrationGateRecoveryService(scanner, git, new IntegrationWorktreeProvider(git),
            pipeline, timeline, NullLogger<InterruptedIntegrationGateRecoveryService>.Instance, leases);
        var runner = new MergeIntoDevelopRunner(git, pipeline, NullLogger<MergeIntoDevelopRunner>.Instance,
            refMutationLeases: leases, interruptedGateRecovery: recovery);
        return (scanner, recovery, runner);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
