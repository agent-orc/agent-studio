using System.Diagnostics;
using System.Text.Json;
using AgentStudio.TestSupport;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

using Xunit;

namespace AgentStudio.Tests;

public sealed partial class MergeIntoDevelopRunnerTests
{
    [Fact]
    public async Task Reserved_project_does_not_hold_the_global_merge_gate_for_another_project()
    {
        var repo = SeedRepo("runner-reserved-project");
        RunGit(repo, "checkout -q -b develop");
        var (git, log) = Build(repo);
        var jobFolder = BeginRun(log, repo, jobId: "reserved");
        var reservations = new BatchIntegrationReservationService();
        var runner = new MergeIntoDevelopRunner(git, log,
            NullLogger<MergeIntoDevelopRunner>.Instance,
            batchReservations: reservations);
        using var held = await reservations.AcquireAsync("batch-project", CancellationToken.None);
        var blocked = runner.RunAsync("batch-project", "reserved", jobFolder,
            repo, "develop", CancellationToken.None);
        Task? blockedPush = null;
        try
        {
            Assert.False(blocked.IsCompleted);
            var other = await runner.RunAsync("other-project", "reserved", jobFolder,
                repo, "develop", CancellationToken.None);
            Assert.NotNull(other);
            Assert.False(blocked.IsCompleted);
            blockedPush = runner.PushIntegrationBranchAsync("batch-project", "reserved",
                jobFolder, repo, "develop");
            Assert.False(blockedPush.IsCompleted);
            var otherPush = await runner.PushIntegrationBranchAsync("other-project", "reserved",
                jobFolder, repo, "develop");
            Assert.NotNull(otherPush);
            Assert.False(blockedPush.IsCompleted);
        }
        finally
        {
            held.Dispose();
            await blocked;
            if (blockedPush is not null) await blockedPush;
        }
    }

    [Fact]
    public async Task Pending_code_push_survives_restart_until_verified()
    {
        var root = Path.Combine(_tempDir, "pending-code-pushes");
        var first = new BatchIntegrationReservationService(root);
        first.MarkPushPending("Fixture", "card-1", "sha-1");
        first.MarkPushPending("Fixture", "card-1", "sha-2");

        var restarted = new BatchIntegrationReservationService(root);
        var batch = restarted.AcquireBatchAsync("fixture", CancellationToken.None);
        Assert.False(batch.IsCompleted);

        // A re-integration supersedes the old approval, including its durable
        // marker. Verifying the old SHA cannot release the new one.
        restarted.MarkPushVerified("Fixture", "card-1", "sha-1");
        Assert.False(batch.IsCompleted);
        Assert.Equal("sha-2", restarted.GetWait("Fixture")!.ApprovedSha);
        restarted.MarkPushVerified("Fixture", "card-1", "sha-2");
        using var grant = await batch.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Reconciliation_releases_marker_after_origin_contains_approved_merge()
    {
        var (repo, _) = SeedRepoWithOrigin("pending-origin-ancestor");
        RunGit(repo, "checkout -q -b develop");
        RunGit(repo, "push -q -u origin develop");
        var approved = RunGit(repo, "rev-parse HEAD").Out.Trim();
        var root = Path.Combine(_tempDir, "pending-origin-marker");
        new BatchIntegrationReservationService(root).MarkPushPending(
            "Fixture", "card-remote", approved, repositoryPath: repo,
            integrationBranch: "develop");
        var (git, _) = Build(repo);
        var restarted = new BatchIntegrationReservationService(root);

        using var grant = await restarted.AcquireBatchAsync("Fixture", marker =>
        {
            var remote = git.FetchBatchIntegrationTip(repo, "develop", CancellationToken.None);
            return remote is not null && git.IsAncestor(repo, marker.ApprovedSha!, remote);
        }, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Null(restarted.GetWait("Fixture"));
    }

    // ---- AGT-1999: integration-branch push to origin -----------------------

    [Fact]
    public async Task PushIntegrationBranch_PushesDevelopToOrigin_AndRecordsStepPassed()
    {
        var (repo, remote) = SeedRepoWithOrigin("push-develop");
        // develop is ahead of origin (origin has only main).
        RunGit(repo, "checkout -q -b develop");
        File.WriteAllText(Path.Combine(repo, "dev.txt"), "dev work");
        Commit(repo, "feat: dev work");
        var localHead = RunGit(repo, "rev-parse refs/heads/develop").Out.Trim();
        Assert.NotEqual(localHead, RemoteSha(remote, "develop")); // not on origin yet

        var (git, log) = Build(repo);
        var jobFolder = BeginRun(log, repo, jobId: "30");
        var runner = new MergeIntoDevelopRunner(git, log, NullLogger<MergeIntoDevelopRunner>.Instance);

        var result = await runner.PushIntegrationBranchAsync("Fixture", "30", jobFolder, repo, "develop");

        Assert.True(result.Success);
        Assert.Equal("pushed", result.Status);
        Assert.Equal(localHead, RemoteSha(remote, "develop"));

        var step = ReadPushStep(log, jobFolder);
        Assert.NotNull(step);
        Assert.Equal(PipelineStepStatus.Passed, step!.Status);
        Assert.Equal("pushed", step.Verdict);
    }

    [Fact]
    public async Task PushIntegrationBranch_AlreadyOnOrigin_RecordsAlreadyRemote()
    {
        var (repo, remote) = SeedRepoWithOrigin("push-noop");
        RunGit(repo, "checkout -q -b develop");
        File.WriteAllText(Path.Combine(repo, "dev.txt"), "dev work");
        Commit(repo, "feat: dev work");
        // Already push develop so a second push is a no-op ancestor short-circuit.
        RunGit(repo, "push -q origin develop");

        var (git, log) = Build(repo);
        var jobFolder = BeginRun(log, repo, jobId: "31");
        var runner = new MergeIntoDevelopRunner(git, log, NullLogger<MergeIntoDevelopRunner>.Instance);

        var result = await runner.PushIntegrationBranchAsync("Fixture", "31", jobFolder, repo, "develop");

        Assert.True(result.Success);
        Assert.Equal("already-remote", result.Status);
        var step = ReadPushStep(log, jobFolder);
        Assert.NotNull(step);
        Assert.Equal(PipelineStepStatus.Passed, step!.Status);
        Assert.Equal("already-remote", step.Verdict);
    }

    [Fact]
    public async Task PushIntegrationBranch_NoOriginRemote_RecordsSkipped()
    {
        // A local-only checkout (no origin) is a benign skip, not a failure.
        var repo = SeedRepo("push-no-remote");
        RunGit(repo, "checkout -q -b develop");
        File.WriteAllText(Path.Combine(repo, "dev.txt"), "dev work");
        Commit(repo, "feat: dev work");

        var (git, log) = Build(repo);
        var jobFolder = BeginRun(log, repo, jobId: "32");
        var reservations = new BatchIntegrationReservationService();
        var approvedSha = RunGit(repo, "rev-parse HEAD").Out.Trim();
        reservations.MarkPushPending("Fixture", "32", approvedSha);
        var runner = new MergeIntoDevelopRunner(git, log,
            NullLogger<MergeIntoDevelopRunner>.Instance,
            batchReservations: reservations);

        var result = await runner.PushIntegrationBranchAsync("Fixture", "32", jobFolder, repo,
            "develop", approvedSha: approvedSha, deliverySequence: 32);

        Assert.True(result.Success);
        Assert.Equal("no-remote", result.Status);
        var step = ReadPushStep(log, jobFolder);
        Assert.NotNull(step);
        Assert.Equal(PipelineStepStatus.Skipped, step!.Status);
        Assert.Equal("no-remote", step.Verdict);
        Assert.Null(reservations.GetWait("Fixture"));
        Assert.DoesNotContain(IntegrationLaneEvents.Read(jobFolder), e => e.Kind == "published");
    }

    [Fact]
    public async Task PushIntegrationBranch_TransientFailure_RetriesThenRecordsEnvironmental()
    {
        // Point origin at a path that is not a repository so every push fails with
        // a generic (non-fast-forward-free) error -> classified environmental ->
        // retried per the AGT-1944 taxonomy (zero backoff here) -> recorded as a
        // visible Failed step flagged environmental, never silently dropped.
        var repo = SeedRepo("push-transient");
        RunGit(repo, $"remote add origin \"{Path.Combine(_tempDir, "does-not-exist.git")}\"");
        RunGit(repo, "checkout -q -b develop");
        File.WriteAllText(Path.Combine(repo, "dev.txt"), "dev work");
        Commit(repo, "feat: dev work");

        var (git, log) = Build(repo);
        var jobFolder = BeginRun(log, repo, jobId: "33");
        var runner = new MergeIntoDevelopRunner(
            git, log, NullLogger<MergeIntoDevelopRunner>.Instance, environmentalBackoff: _ => TimeSpan.Zero);

        var result = await runner.PushIntegrationBranchAsync("Fixture", "33", jobFolder, repo, "develop");

        Assert.False(result.Success);
        Assert.Equal("failed", result.Status);
        var step = ReadPushStep(log, jobFolder);
        Assert.NotNull(step);
        Assert.Equal(PipelineStepStatus.Failed, step!.Status);
        Assert.Equal("environmental", step.Verdict);
    }

    [Fact]
    public async Task PushIntegrationBranch_PublishesTheApprovedMergeResult_NotALaterTip()
    {
        // The deferred push runs minutes after the gate released a merge result.
        // If it published the branch TIP, a second merge that landed in that
        // window - one no gate has approved yet - would ride to origin under this
        // card's acceptance. The approved SHA is what gets published.
        var (repo, remote) = SeedRepoWithOrigin("push-approved-sha");
        RunGit(repo, "checkout -q -b develop");
        File.WriteAllText(Path.Combine(repo, "gated.txt"), "gated work");
        Commit(repo, "feat: gated work");
        var approved = RunGit(repo, "rev-parse refs/heads/develop").Out.Trim();
        File.WriteAllText(Path.Combine(repo, "ungated.txt"), "not gated yet");
        Commit(repo, "feat: work that no gate has approved");
        var tip = RunGit(repo, "rev-parse refs/heads/develop").Out.Trim();
        Assert.NotEqual(approved, tip);

        var (git, log) = Build(repo);
        var jobFolder = BeginRun(log, repo, jobId: "34");
        var runner = new MergeIntoDevelopRunner(git, log, NullLogger<MergeIntoDevelopRunner>.Instance);

        var result = await runner.PushIntegrationBranchAsync(
            "Fixture", "34", jobFolder, repo, "develop", CancellationToken.None, approved);

        Assert.True(result.Success, result.Error);
        Assert.Equal("pushed", result.Status);
        Assert.Equal(approved, result.Sha);
        Assert.Equal(approved, RemoteSha(remote, "develop"));
        Assert.NotEqual(tip, RemoteSha(remote, "develop"));
    }

    // ---- AGT-2838: immediate follow-up on a successful push ----------------

    [Fact]
    public async Task PushIntegrationBranch_Success_PrimesTheGitStateIndexImmediately()
    {
        // Before this fix nothing ever called GitStateIndexService.RequestRefresh,
        // so a card's board projection stayed on its last snapshot until the
        // debounced watcher or the periodic sweep happened to notice.
        var (repo, remote) = SeedRepoWithOrigin("push-primes-index");
        RunGit(repo, "checkout -q -b develop");
        File.WriteAllText(Path.Combine(repo, "dev.txt"), "dev work");
        Commit(repo, "feat: dev work");

        var (git, log) = Build(repo);
        var jobFolder = BeginRun(log, repo, jobId: "40");

        var jobsPath = Path.Combine(_tempDir, "push-primes-index-jobs");
        Directory.CreateDirectory(jobsPath);
        var indexConfig = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["WatchPaths:0:Name"] = "Fixture",
            ["WatchPaths:0:Path"] = jobsPath,
            ["WatchPaths:0:RootPath"] = repo,
            ["WatchPaths:0:RepositoryPath"] = repo,
        }).Build();
        var indexScanner = new TaskScannerService(
            indexConfig,
            NullLogger<TaskScannerService>.Instance,
            new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, indexConfig));
        var watcher = new TaskWatcherService(indexScanner, NullLogger<TaskWatcherService>.Instance, indexConfig);
        var cache = new TaskListGitProjectionCache();
        var indexCalls = 0;
        var options = new GitStateIndexOptions(
            MaxConcurrentRepos: 2,
            Debounce: TimeSpan.FromMilliseconds(20),
            SweepInterval: TimeSpan.FromSeconds(30),
            SlowRunWarnMs: TimeSpan.FromSeconds(5));
        using var gitStateIndex = new GitStateIndexService(
            indexScanner,
            watcher,
            cache,
            _ => { Interlocked.Increment(ref indexCalls); return Task.FromResult(TaskListGitProjection.Empty); },
            _ => { },
            NullLogger.Instance,
            options,
            TimeProvider.System);

        await gitStateIndex.StartAsync(CancellationToken.None);
        try
        {
            // Drain the unconditional startup pass before measuring the push's effect.
            await WaitUntilIndexed(() => Volatile.Read(ref indexCalls) >= 1);
            var before = Volatile.Read(ref indexCalls);

            var runner = new MergeIntoDevelopRunner(
                git, log, NullLogger<MergeIntoDevelopRunner>.Instance, gitStateIndex: gitStateIndex);

            var result = await runner.PushIntegrationBranchAsync("Fixture", "40", jobFolder, repo, "develop");

            Assert.True(result.Success, result.Error);
            await WaitUntilIndexed(() => Volatile.Read(ref indexCalls) > before);
        }
        finally
        {
            await gitStateIndex.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task PushIntegrationBranch_Success_HoldsCardForHumanAcceptance_ThenClearsItsParkedBlocker()
    {
        // AGT-2838: the acceptance rail otherwise only notices a green
        // integration on its next periodic tick (AcceptanceRail:IntervalSeconds,
        // default 180s), so a card can sit in Human Review, integrated but still
        // carrying a stale parked-blocker marker, "looking unfinished". A
        // successful push must trigger an immediate rail pass so the card is
        // accepted (leaving 5-human-review, which clears the marker) right away.
        var (repo, _) = SeedRepoWithOrigin("push-accepts-card");
        RunGit(repo, "checkout -q -b develop");
        File.WriteAllText(Path.Combine(repo, "dev.txt"), "dev work");
        Commit(repo, "feat: dev work");
        var deliveredSha = RunGit(repo, "rev-parse develop").Out.Trim();

        var watchPath = Path.Combine(_tempDir, "push-accepts-card-jobs");
        foreach (var state in TaskStates.All) Directory.CreateDirectory(Path.Combine(watchPath, state));
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["WatchPaths:0:Name"] = "Fixture",
            ["WatchPaths:0:Path"] = watchPath,
            ["WatchPaths:0:RootPath"] = repo,
            ["WatchPaths:0:RepositoryPath"] = repo,
            ["AcceptanceRail:Enabled"] = "true",
        }).Build();
        var scanner = new TaskScannerService(
            config, NullLogger<TaskScannerService>.Instance,
            new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config));
        var timeline = new TimelineLog(NullLogger<TimelineLog>.Instance);
        var states = new TaskStateMachine(scanner, NullLogger<TaskStateMachine>.Instance, timeline: timeline);
        var mutations = new TaskMutationService(
            scanner,
            new ClientIdentityStore(config, NullLogger<ClientIdentityStore>.Instance),
            new ProjectRegistry(config, NullLogger<ProjectRegistry>.Instance),
            new TaskChangeNotifier(NullLogger<TaskChangeNotifier>.Instance),
            NullLogger<TaskMutationService>.Instance);
        var settings = new ProjectSettingsService(NullLogger<ProjectSettingsService>.Instance, config);
        settings.SetIntegrationBranch("Fixture", "develop");
        var git = new GitService(NullLogger<GitService>.Instance, scanner, config);
        var pipeline = new PipelineExecutionLog(TokenTestServices.Pricing(), NullLogger<PipelineExecutionLog>.Instance);
        var integration = new TaskIntegrationStatusService(
            git, settings, pipeline, NullLogger<TaskIntegrationStatusService>.Instance);
        var transitions = new TaskTransitionService(
            scanner, states, mutations, git, settings, NullLogger<TaskTransitionService>.Instance,
            integrationStatus: integration, timeline: timeline, pipelineLog: pipeline);
        var escalation = new HumanReviewEscalation(
            states, transitions, config, NullLogger<HumanReviewEscalation>.Instance, scanner);
        var recovery = new TaskIntegrationRecoveryService(
            scanner, mutations, states, timeline, NullLogger<TaskIntegrationRecoveryService>.Instance);
        var rail = new AcceptanceRailHostedService(
            scanner, integration, transitions, recovery, escalation, timeline, config,
            NullLogger<AcceptanceRailHostedService>.Instance);

        // A Human Review card whose one attributed commit is already on develop
        // (as it would be right after the local merge, before the deferred push
        // this test drives), still carrying a stale, empty-reason parked-blocker
        // marker left by the earlier review verdict.
        var folder = Path.Combine(watchPath, TaskStates.HumanReview, "41");
        Directory.CreateDirectory(folder);
        File.WriteAllText(
            Path.Combine(folder, "task.json"),
            JsonSerializer.Serialize(
                new
                {
                    id = "41",
                    key = "AGT-2838",
                    title = "41",
                    state = TaskStates.HumanReview,
                    order = 1,
                    agent = "codex",
                    cliType = "codex",
                    mode = TaskModes.Coding,
                    projectName = "Fixture",
                    ownerClientId = DefaultClientIdentity.Id,
                    commit = new { sha = deliveredSha, shortSha = deliveredSha[..7], message = "feat: dev work", filesChanged = 1 },
                    commits = new[] { new { sha = deliveredSha, shortSha = deliveredSha[..7], message = "feat: dev work", filesChanged = 1 } },
                },
                new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }));
        File.WriteAllText(Path.Combine(folder, "prompt.md"), "Implement 41.\n");
        File.WriteAllText(Path.Combine(folder, "status.md"), "- Result: Awaiting acceptance.\n");
        CompletionContentFixture.RecordPassedReview(folder);
        ReviewSubjectStore.Write(folder, new ReviewSubjectRecord
        {
            TaskKey = "AGT-2838",
            RunAttemptId = "run-41",
            Project = "Fixture",
            Repository = repo,
            ResultSha = deliveredSha,
            ResultRef = "task/41",
            AttemptChainId = "chain-41",
            IntegrationBranch = "develop",
            CompletedAtUtc = DateTimeOffset.UtcNow,
        });
        IntegrationVerificationStore.Write(folder, new IntegrationVerificationRecord
        {
            State = IntegrationVerificationStates.Verified,
            Sha = deliveredSha,
            IntegrationBranch = "develop",
            Evidence = IntegrationVerificationEvidence.GateRun,
            GateVerdict = nameof(BuildTestGateVerdict.Ok),
            Reason = "The gate passed on the current develop tree.",
        });
        pipeline.Begin(folder, PipelineCatalogue.Standard, "Fixture", "41");
        ParkedBlockerMarker.Write(folder, new ParkedBlockerRecord
        {
            BlockerType = ParkedBlockerCatalog.OperatorDecision,
            Condition = ParkedBlockerCatalog.ConditionFor(ParkedBlockerCatalog.OperatorDecision),
            Lane = TaskStates.HumanReview,
            ParkedAt = DateTime.UtcNow,
            Reason = "",
        });

        Assert.NotNull(scanner.FindJob("41", watchPath)?.ParkedBlocker);

        var runner = new MergeIntoDevelopRunner(
            git, pipeline, NullLogger<MergeIntoDevelopRunner>.Instance,
            taskScanner: scanner, taskMutations: mutations, acceptanceRail: rail);

        var result = await runner.PushIntegrationBranchAsync("Fixture", "41", folder, repo, "develop");
        Assert.True(result.Success, result.Error);

        Assert.Equal(TaskStates.HumanReview, scanner.FindJob("41", watchPath)?.State);
        var accepted = await transitions.MoveAsync("41", TaskStates.Completed, watchPath,
            cause: TimelineActors.Human("owner"), reason: "Reviewed integrated delivery.");
        Assert.Equal(MoveJobStatus.Success, accepted.Status);

        var moved = scanner.FindJob("41", watchPath)!;
        Assert.Equal(TaskStates.Completed, moved.State);
        Assert.Null(moved.ParkedBlocker);
    }

    /// <summary>
    /// Waits for work the acceptance rail does off the calling thread. The
    /// budget is a liveness bound, not a performance one: the condition is met
    /// in milliseconds on an idle machine, and the wait returns the instant it
    /// holds. A five-second deadline measured how contended the machine was -
    /// it is what timed this out under the full suite - so it is sized for the
    /// worst scheduling delay a loaded run can impose instead.
    /// </summary>
    private static async Task WaitUntilIndexed(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(60);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("Condition was not met in time.");
            await Task.Delay(10);
        }
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task PushIntegrationBranch_MainTarget_DoesNotPublishMainWhenDevelopPushFails()
    {
        var (repo, remote) = SeedRepoWithOrigin("push-main-lineage");
        var originalMain = RunGit(repo, "rev-parse main").Out.Trim();
        RunGit(repo, "branch develop main");
        RunGit(repo, "push -q origin main:develop");

        RunGit(repo, "checkout -q develop");
        File.WriteAllText(Path.Combine(repo, "candidate.txt"), "local candidate");
        Commit(repo, "feat: local candidate");
        var candidate = RunGit(repo, "rev-parse develop").Out.Trim();
        RunGit(repo, "checkout -q main");
        RunGit(repo, "merge -q --ff-only develop");

        var competing = Path.Combine(_tempDir, "push-main-lineage-competing");
        RunGit(_tempDir, $"clone -q \"{remote}\" \"{competing}\"");
        RunGit(competing, "config user.email test@example.com");
        RunGit(competing, "config user.name test");
        RunGit(competing, "checkout -q -b develop origin/develop");
        File.WriteAllText(Path.Combine(competing, "competing.txt"), "remote develop moved");
        Commit(competing, "feat: competing develop change");
        RunGit(competing, "push -q origin develop");

        var (git, log) = Build(repo);
        var jobFolder = BeginRun(log, repo, jobId: "push-main-lineage");
        var reservations = new BatchIntegrationReservationService();
        reservations.MarkPushPending("Fixture", "push-main-lineage", candidate,
            jobFolder, repo, "main", repo);
        var runner = new MergeIntoDevelopRunner(
            git,
            log,
            NullLogger<MergeIntoDevelopRunner>.Instance,
            batchReservations: reservations,
            environmentalBackoff: _ => TimeSpan.Zero);

        var result = await runner.PushIntegrationBranchAsync(
            "Fixture",
            "push-main-lineage",
            jobFolder,
            repo,
            "main",
            approvedSha: candidate);

        Assert.False(result.Success);
        Assert.Equal("remote-rejected", result.Status);
        Assert.Equal(originalMain, RemoteSha(remote, "main"));
        Assert.NotEqual(candidate, RemoteSha(remote, "develop"));

        // AGT-2688: a genuinely diverged remote must report a distinct,
        // actionable "integration-push-blocked" terminal state - not the
        // generic "environmental" bucket a plain infra blip gets, and never
        // silent-pending that would let the accepted-integration backstop spin.
        var step = ReadPushStep(log, jobFolder);
        Assert.NotNull(step);
        Assert.Equal(PipelineStepStatus.Failed, step!.Status);
        Assert.Equal("push-blocked", step.Verdict);
        Assert.Equal(AcceptedIntegrationFailureCodes.IntegrationPushBlocked, step.FailureCode);
        Assert.Null(reservations.GetWait("Fixture"));
        using var batch = await reservations.AcquireBatchAsync("Fixture", CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task PushIntegrationBranch_MainLineageBlocked_StillPublishesDevelopToOrigin()
    {
        // AGT-2688 root cause: main not being an ancestor of develop (a purely
        // local divergence with no bearing on develop's own remote reachability)
        // must never starve origin/develop of a delivery that is perfectly safe
        // to fast-forward. Before the fix, PushIntegrationBranchAsync checked
        // the main/develop lineage BEFORE attempting the develop push and
        // returned "lineage-blocked" without ever touching origin - exactly the
        // overnight 705-claims/0-accepts failure mode.
        var (repo, remote) = SeedRepoWithOrigin("push-lineage-blocked-develop-ok");

        RunGit(repo, "checkout -q -b develop");
        File.WriteAllText(Path.Combine(repo, "dev.txt"), "dev work");
        Commit(repo, "feat: dev work");
        var developSha = RunGit(repo, "rev-parse develop").Out.Trim();

        // Advance local main with a commit develop never carries, so main is
        // NOT an ancestor of develop - the lineage guard blocks the main leg.
        RunGit(repo, "checkout -q main");
        File.WriteAllText(Path.Combine(repo, "main-only.txt"), "main-only change");
        Commit(repo, "feat: main-only change");
        RunGit(repo, "checkout -q develop");

        var (git, log) = Build(repo);
        var jobFolder = BeginRun(log, repo, jobId: "push-lineage-blocked-develop-ok");
        var runner = new MergeIntoDevelopRunner(
            git,
            log,
            NullLogger<MergeIntoDevelopRunner>.Instance,
            environmentalBackoff: _ => TimeSpan.Zero);

        var result = await runner.PushIntegrationBranchAsync(
            "Fixture",
            "push-lineage-blocked-develop-ok",
            jobFolder,
            repo,
            "main",
            approvedSha: developSha);

        Assert.False(result.Success);
        Assert.Equal("lineage-blocked", result.Status);

        // The load-bearing assertion: develop reached origin despite main
        // being blocked. Acceptance reads origin/develop, so the delivery is
        // no longer starved.
        Assert.Equal(developSha, RemoteSha(remote, "develop"));
        Assert.NotEqual(developSha, RemoteSha(remote, "main"));

        var step = ReadPushStep(log, jobFolder);
        Assert.NotNull(step);
        Assert.Equal(PipelineStepStatus.Failed, step!.Status);
        Assert.Equal("lineage-blocked", step.Verdict);
        Assert.Equal(AcceptedIntegrationFailureCodes.IntegrationPushBlocked, step.FailureCode);
    }

    [Fact]
    public async Task PushIntegrationBranch_ApprovedShaOutsideTheBranch_FailsClosed()
    {
        // Publishing an object the integration branch does not contain would
        // advance origin to something local develop never carried (for example
        // after a gate rollback). Refuse instead, visibly.
        var (repo, remote) = SeedRepoWithOrigin("push-approved-foreign");
        RunGit(repo, "checkout -q -b develop");
        File.WriteAllText(Path.Combine(repo, "dev.txt"), "dev work");
        Commit(repo, "feat: dev work");
        RunGit(repo, "checkout -q -b side");
        File.WriteAllText(Path.Combine(repo, "side.txt"), "side work");
        Commit(repo, "feat: side work");
        var foreign = RunGit(repo, "rev-parse refs/heads/side").Out.Trim();
        RunGit(repo, "checkout -q develop");

        var (git, log) = Build(repo);
        var jobFolder = BeginRun(log, repo, jobId: "35");
        var runner = new MergeIntoDevelopRunner(git, log, NullLogger<MergeIntoDevelopRunner>.Instance);

        var result = await runner.PushIntegrationBranchAsync(
            "Fixture", "35", jobFolder, repo, "develop", CancellationToken.None, foreign);

        Assert.False(result.Success);
        Assert.Equal("sha-not-on-branch", result.Status);
        Assert.Equal(string.Empty, RemoteSha(remote, "develop"));
        var step = ReadPushStep(log, jobFolder);
        Assert.NotNull(step);
        Assert.Equal(PipelineStepStatus.Failed, step!.Status);
    }

    [Fact]
    public void Run_MergedAndPushEnabled_EnqueuesDevelopPush_OffTheRequestPath()
    {
        // The merge runs synchronously on the accept trigger; the origin push is
        // handed off to the queue (the same offload shape as the completed-job
        // workspace push) so the transition never awaits the network. This is the
        // request-path guard: Run returns after an instant channel write.
        var repo = SeedRepo("run-enqueue");
        RunGit(repo, "checkout -q -b develop");
        RunGit(repo, "checkout -q -b task/40");
        File.WriteAllText(Path.Combine(repo, "task.txt"), "task work");
        Commit(repo, "feat: task work");
        RunGit(repo, "checkout -q develop");

        var (git, log, settings) = BuildWithSettings(repo);
        var queue = new IntegrationPushQueue();
        var jobFolder = BeginRun(log, repo, jobId: "40");
        var runner = new MergeIntoDevelopRunner(
            git, log, NullLogger<MergeIntoDevelopRunner>.Instance, pushQueue: queue, projectSettings: settings);

        var outcome = runner.Run("Fixture", "40", jobFolder, repo, "develop");

        Assert.Equal(MergeIntoIntegrationOutcome.Merged, outcome.Outcome);
        Assert.True(queue.Reader.TryRead(out var queued), "a develop push must be enqueued after a successful merge");
        Assert.Equal("40", queued!.JobId);
        Assert.Equal("develop", queued.IntegrationBranch);
        // The object the push may publish is pinned at release time, not read
        // from the branch when the queued item finally runs.
        Assert.Equal(outcome.MergedSha, queued.ApprovedSha);
    }

    [Fact]
    public async Task Code_merge_keeps_batch_reserved_until_queued_push_is_verified()
    {
        var (repo, remote) = SeedRepoWithOrigin("batch-merge-push-window");
        RunGit(repo, "checkout -q -b develop");
        RunGit(repo, "push -q -u origin develop");
        RunGit(repo, "checkout -q -b task/merge-push-window");
        File.WriteAllText(Path.Combine(repo, "code.cs"), "code change");
        Commit(repo, "feat: code change");
        RunGit(repo, "checkout -q develop");
        var (git, log, settings) = BuildWithSettings(repo);
        settings.SetBuildProfile("Fixture", new BuildProfile { BuildCmds = ["cd ."] });
        var gateRunner = new CapturingBuildTestGateRunner(new BuildTestGateResult(
            BuildTestGateVerdict.Ok, 0, 10, "", "green", true, false));
        var queue = new IntegrationPushQueue();
        var reservations = new BatchIntegrationReservationService();
        var jobFolder = BeginRun(log, repo, jobId: "merge-push-window");
        var runner = new MergeIntoDevelopRunner(git, log,
            NullLogger<MergeIntoDevelopRunner>.Instance,
            pushQueue: queue, projectSettings: settings,
            batchReservations: reservations,
            preDevelopBuildGate: new PreDevelopBuildGate(gateRunner));

        var merged = await runner.RunAsync("Fixture", "merge-push-window", jobFolder,
            repo, "develop", CancellationToken.None);
        Assert.Equal(MergeIntoIntegrationOutcome.Merged, merged.Outcome);
        Assert.True(queue.Reader.TryRead(out var queued));
        var batch = reservations.AcquireBatchAsync("Fixture", CancellationToken.None);
        Assert.False(batch.IsCompleted);

        await new IntegrationPushWorker(queue, runner,
            NullLogger<IntegrationPushWorker>.Instance)
            .ProcessAsync(queued!, CancellationToken.None);

        Assert.Equal(merged.MergedSha, RemoteSha(remote, "develop"));
        using var batchGrant = await batch.WaitAsync(TimeSpan.FromSeconds(10));
    }

    /// <summary>
    /// AGT-2936 (D8): a successor review generation created while the merge
    /// and gate ran refuses the publication fence. The stale merge is rolled
    /// back locally and never reaches the push queue.
    /// </summary>
    [Fact]
    public async Task RunAsync_RefusedPublicationFence_RollsBackTheMergeAndPublishesNothing()
    {
        var repo = SeedRepo("run-fence-refused");
        RunGit(repo, "checkout -q -b develop");
        RunGit(repo, "checkout -q -b task/46");
        File.WriteAllText(Path.Combine(repo, "task.txt"), "task work");
        Commit(repo, "feat: task work");
        RunGit(repo, "checkout -q develop");
        var before = RunGit(repo, "rev-parse refs/heads/develop").Out.Trim();

        var (git, log, settings) = BuildWithSettings(repo);
        var queue = new IntegrationPushQueue();
        var jobFolder = BeginRun(log, repo, jobId: "46");
        var runner = new MergeIntoDevelopRunner(
            git, log, NullLogger<MergeIntoDevelopRunner>.Instance, pushQueue: queue, projectSettings: settings);
        var fenceCalls = 0;

        var outcome = await runner.RunAsync(
            "Fixture", "46", jobFolder, repo, "develop", CancellationToken.None,
            publicationFence: _ =>
            {
                fenceCalls++;
                return false;
            });

        Assert.Equal(1, fenceCalls);
        Assert.Equal(MergeIntoIntegrationOutcome.Error, outcome.Outcome);
        Assert.StartsWith(MergeIntoDevelopRunner.SupersededReviewGenerationError, outcome.Error);
        Assert.Equal(before, RunGit(repo, "rev-parse refs/heads/develop").Out.Trim());
        Assert.False(queue.Reader.TryRead(out _), "a refused continuation must not publish");
    }

    /// <summary>
    /// AGT-2936 code-quality: a refused publication fence is routine
    /// supersession, not an integration failure. With failure intervention
    /// enabled, the cleanly rolled-back refusal raises no operator intervention.
    /// </summary>
    [Fact]
    public async Task RunAsync_RefusedPublicationFence_RaisesNoFailureIntervention()
    {
        var repo = SeedRepo("run-fence-no-intervention");
        RunGit(repo, "checkout -q -b develop");
        RunGit(repo, "checkout -q -b task/48");
        File.WriteAllText(Path.Combine(repo, "task.txt"), "task work");
        Commit(repo, "feat: task work");
        RunGit(repo, "checkout -q develop");
        var before = RunGit(repo, "rev-parse refs/heads/develop").Out.Trim();

        var watchPath = Path.Combine(_tempDir, "run-fence-no-intervention-jobs");
        foreach (var state in TaskStates.All) Directory.CreateDirectory(Path.Combine(watchPath, state));
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["WatchPaths:0:Name"] = "Fixture",
            ["WatchPaths:0:Path"] = watchPath,
            ["WatchPaths:0:RootPath"] = repo,
            ["WatchPaths:0:RepositoryPath"] = repo,
            ["TaskRepository"] = Path.Combine(_tempDir, "run-fence-no-intervention-store"),
        }).Build();
        var scanner = new TaskScannerService(
            config, NullLogger<TaskScannerService>.Instance,
            new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config));
        var timeline = new TimelineLog(NullLogger<TimelineLog>.Instance);
        var mutations = new TaskMutationService(
            scanner,
            new ClientIdentityStore(config, NullLogger<ClientIdentityStore>.Instance),
            new ProjectRegistry(config, NullLogger<ProjectRegistry>.Instance),
            new TaskChangeNotifier(NullLogger<TaskChangeNotifier>.Instance),
            NullLogger<TaskMutationService>.Instance,
            timeline);
        var settings = new ProjectSettingsService(NullLogger<ProjectSettingsService>.Instance, config);
        settings.SetPipelineStep("Fixture", PipelineCatalogue.FailureInterventionStepId,
            new PipelineStepSetting { Enabled = true });
        var git = new GitService(NullLogger<GitService>.Instance, scanner, config);
        var pipeline = new PipelineExecutionLog(TokenTestServices.Pricing(), NullLogger<PipelineExecutionLog>.Instance);
        var classified = 0;
        var interventions = new FailureInterventionService(
            mutations, scanner, timeline, new OrchestratorLog(NullLogger<OrchestratorLog>.Instance),
            NullLogger<FailureInterventionService>.Instance,
            new RuntimePromptService(config, NullLogger<RuntimePromptService>.Instance),
            projectSettings: settings, pipelineLog: pipeline)
        {
            AmbiguousClassifier = _ =>
            {
                classified++;
                return Task.FromResult(new FailureClassificationResult(
                    "integration", "integration-error", "fingerprint-48", "signature", false, "test"));
            },
        };
        var folder = Path.Combine(watchPath, TaskStates.AutoReview, "48");
        Directory.CreateDirectory(folder);
        File.WriteAllText(
            Path.Combine(folder, "task.json"),
            JsonSerializer.Serialize(
                new
                {
                    id = "48",
                    key = "AGT-48",
                    title = "48",
                    state = TaskStates.AutoReview,
                    order = 1,
                    agent = "codex",
                    cliType = "codex",
                    mode = TaskModes.Coding,
                    projectName = "Fixture",
                    ownerClientId = DefaultClientIdentity.Id,
                },
                new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }));
        File.WriteAllText(Path.Combine(folder, "prompt.md"), "Implement 48.\n");
        pipeline.Begin(folder, PipelineCatalogue.Standard, "Fixture", "48");
        Assert.NotNull(scanner.FindJob("48", watchPath));
        var runner = new MergeIntoDevelopRunner(
            git, pipeline, NullLogger<MergeIntoDevelopRunner>.Instance,
            projectSettings: settings, taskScanner: scanner, failureInterventions: interventions);

        var outcome = await runner.RunAsync(
            "Fixture", "48", folder, watchPath, "develop", CancellationToken.None,
            publicationFence: _ => false);

        Assert.StartsWith(MergeIntoDevelopRunner.SupersededReviewGenerationError, outcome.Error);
        Assert.Equal(before, RunGit(repo, "rev-parse refs/heads/develop").Out.Trim());
        Assert.Equal(0, classified);
        Assert.DoesNotContain(scanner.ScanAllJobs(), task => task.Title.StartsWith("Intervention:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RunAsync_AdmittedPublicationFence_PublishesInsideTheFence()
    {
        var repo = SeedRepo("run-fence-admitted");
        RunGit(repo, "checkout -q -b develop");
        RunGit(repo, "checkout -q -b task/47");
        File.WriteAllText(Path.Combine(repo, "task.txt"), "task work");
        Commit(repo, "feat: task work");
        RunGit(repo, "checkout -q develop");

        var (git, log, settings) = BuildWithSettings(repo);
        var queue = new IntegrationPushQueue();
        var jobFolder = BeginRun(log, repo, jobId: "47");
        var runner = new MergeIntoDevelopRunner(
            git, log, NullLogger<MergeIntoDevelopRunner>.Instance, pushQueue: queue, projectSettings: settings);
        IntegrationPushRequest? queuedInsideFence = null;

        var outcome = await runner.RunAsync(
            "Fixture", "47", jobFolder, repo, "develop", CancellationToken.None,
            publicationFence: apply =>
            {
                apply();
                queuedInsideFence = queue.Reader.TryRead(out var inside) ? inside : null;
                return true;
            });

        Assert.Equal(MergeIntoIntegrationOutcome.Merged, outcome.Outcome);
        Assert.NotNull(queuedInsideFence);
        Assert.Equal(outcome.MergedSha, queuedInsideFence!.ApprovedSha);
        Assert.False(queue.Reader.TryRead(out _), "the push is enqueued exactly once");
    }

    [Fact]
    public void Run_AlreadyMerged_EnqueuesTheTipAtReleaseTime()
    {
        // AlreadyMerged produces no commit of its own, so the released object is
        // the integration tip as it stands at acceptance - still pinned here, not
        // re-read later by the worker.
        var repo = SeedRepo("run-already-merged");
        RunGit(repo, "checkout -q -b develop");
        var published = RunGit(repo, "rev-parse develop").Out.Trim();
        RunGit(repo, "checkout -q -b task/44");
        File.WriteAllText(Path.Combine(repo, "task.txt"), "task work");
        Commit(repo, "feat: task work");
        RunGit(repo, "checkout -q develop");
        RunGit(repo, "merge -q --no-ff -m \"chore: pre-merged\" task/44");
        var tip = RunGit(repo, "rev-parse refs/heads/develop").Out.Trim();
        // AGT-3103: only the unpublished lane carries the delivery, so a push
        // follows and the AGT-3002 rule of exact evidence or one gate applies.
        KeepOnUnpublishedLane(repo, "develop", published);

        var (git, log, settings) = BuildWithSettings(repo);
        var queue = new IntegrationPushQueue();
        var jobFolder = BeginRun(log, repo, jobId: "44");
        var runner = new MergeIntoDevelopRunner(
            git, log, NullLogger<MergeIntoDevelopRunner>.Instance, pushQueue: queue, projectSettings: settings);

        var outcome = runner.Run("Fixture", "44", jobFolder, repo, "develop");

        Assert.Equal(MergeIntoIntegrationOutcome.AlreadyMerged, outcome.Outcome);
        Assert.True(queue.Reader.TryRead(out var queued));
        Assert.Equal(tip, queued!.ApprovedSha);
    }

    [Fact]
    public async Task Run_MergedButPushDisabled_DoesNotCreateAnUnrecoverableBatchWait()
    {
        var repo = SeedRepo("run-disabled");
        RunGit(repo, "checkout -q -b develop");
        RunGit(repo, "checkout -q -b task/41");
        File.WriteAllText(Path.Combine(repo, "task.txt"), "task work");
        Commit(repo, "feat: task work");
        RunGit(repo, "checkout -q develop");

        var (git, log, settings) = BuildWithSettings(repo);
        settings.SetPipelineStep("Fixture", PipelineCatalogue.MergeIntoDevelopPushStepId, new PipelineStepSetting { Enabled = false });
        var queue = new IntegrationPushQueue();
        var reservations = new BatchIntegrationReservationService();
        var jobFolder = BeginRun(log, repo, jobId: "41");
        var runner = new MergeIntoDevelopRunner(
            git, log, NullLogger<MergeIntoDevelopRunner>.Instance, pushQueue: queue,
            projectSettings: settings, batchReservations: reservations);

        var outcome = await runner.RunAsync("Fixture", "41", jobFolder,
            repo, "develop", CancellationToken.None);

        Assert.Equal(MergeIntoIntegrationOutcome.Merged, outcome.Outcome);
        Assert.False(queue.Reader.TryRead(out _), "no push must be enqueued when the push step is disabled");
        using var batch = await reservations.AcquireBatchAsync("Fixture", CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Null(reservations.GetWait("Fixture"));
    }

    /// <summary>
    /// AGT-2996: with the push step disabled, nothing publishes the merge, so
    /// the developer checkout's local develop must stay at its pre-merge tip.
    /// The green merge lives only on the Studio integration lane.
    /// </summary>
    [Fact]
    public void Run_MergedButPushDisabled_LeavesCheckoutDevelopAtPreMergeTip()
    {
        var repo = SeedRepo("run-disabled-checkout");
        RunGit(repo, "checkout -q -b develop");
        RunGit(repo, "checkout -q -b task/41-checkout");
        File.WriteAllText(Path.Combine(repo, "task.txt"), "task work");
        Commit(repo, "feat: task work");
        RunGit(repo, "checkout -q develop");
        var developBefore = RunGit(repo, "rev-parse refs/heads/develop").Out.Trim();

        var (git, log, settings) = BuildWithSettings(repo);
        settings.SetPipelineStep("Fixture", PipelineCatalogue.MergeIntoDevelopPushStepId, new PipelineStepSetting { Enabled = false });
        var jobFolder = BeginRun(log, repo, jobId: "41-checkout");
        var runner = new MergeIntoDevelopRunner(
            git, log, NullLogger<MergeIntoDevelopRunner>.Instance, projectSettings: settings);

        var outcome = runner.Run("Fixture", "41-checkout", jobFolder, repo, "develop");

        Assert.Equal(MergeIntoIntegrationOutcome.Merged, outcome.Outcome);
        Assert.NotEqual(developBefore, outcome.MergedSha);
        Assert.Equal(outcome.MergedSha, Lane(repo, "develop"));
        Assert.Equal(developBefore, RunGit(repo, "rev-parse refs/heads/develop").Out.Trim());
    }

    [Fact]
    public async Task IntegrationPushWorker_DrainsQueue_AndPushesDevelop()
    {
        var (repo, remote) = SeedRepoWithOrigin("worker-push");
        RunGit(repo, "checkout -q -b develop");
        File.WriteAllText(Path.Combine(repo, "dev.txt"), "dev work");
        Commit(repo, "feat: dev work");
        var localHead = RunGit(repo, "rev-parse refs/heads/develop").Out.Trim();

        var (git, log) = Build(repo);
        var jobFolder = BeginRun(log, repo, jobId: "42");
        var runner = new MergeIntoDevelopRunner(git, log, NullLogger<MergeIntoDevelopRunner>.Instance);
        var queue = new IntegrationPushQueue();
        var worker = new IntegrationPushWorker(queue, runner, NullLogger<IntegrationPushWorker>.Instance);

        queue.Enqueue(new IntegrationPushRequest("Fixture", "42", jobFolder, repo, "develop"));
        Assert.True(queue.Reader.TryRead(out var request));
        await worker.ProcessAsync(request!, CancellationToken.None);

        Assert.Equal(localHead, RemoteSha(remote, "develop"));
        var step = ReadPushStep(log, jobFolder);
        Assert.NotNull(step);
        Assert.Equal(PipelineStepStatus.Passed, step!.Status);
    }
}
