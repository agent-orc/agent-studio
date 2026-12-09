using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

public sealed partial class AcceptanceIntegrationRoundTripTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReviewedAttribution_RestartAfterCommitSaveReusesTheChain(bool unrelatedPublication)
    {
        var sha = PublishDelivery("reviewed-attribution.txt", "reviewed change\n");
        var gate = new CountingBuildTestGateRunner();
        var deps = Build(sha, gateRunner: gate, canonicalRepository: true);
        var card = EmptyReviewedChain(deps);

        var first = await AttributionRunner(deps, gate).RunAsync(
            Project, card.Id, card.FolderPath, _watchPath, "develop", CancellationToken.None,
            publicationFence: apply =>
            {
                apply();
                throw new IOException("Simulated interruption after the fenced write.");
            }, reviewedResultSha: sha);

        Assert.Equal(MergeIntoIntegrationOutcome.Error, first.Outcome);
        Assert.Null(IntegrationGateJournal.Read(card.FolderPath));
        Assert.Equal(0, gate.Invocations);
        var subject = ReviewSubjectStore.Read(card.FolderPath)!;
        var saved = Assert.Single(TaskMutationService.ReadPersistedCommitChain(card.FolderPath)!);
        Assert.Equal(sha, saved.Sha);
        Assert.Equal(subject.RunAttemptId, saved.DeliveryAttemptId);
        Assert.True(saved.RecoveredAttribution);
        if (unrelatedPublication)
        {
            RunGit(_repo, "checkout", "-qb", "unrelated-after-save", "main");
            File.WriteAllText(Path.Combine(_repo, "reviewed-attribution.txt"), "reviewed change\n");
            RunGit(_repo, "add", "reviewed-attribution.txt");
            RunGit(_repo, "commit", "-qm", "Unlinked publication");
            RunGit(_repo, "push", "-q", "origin", "HEAD:refs/heads/develop");
        }

        var resumed = await RunAttributionAsync(deps, card, gate, sha);
        if (unrelatedPublication)
        {
            Assert.Equal(AcceptedIntegrationFailureCodes.ReviewedAttributionPending, resumed.FailureCode);
            Assert.Equal(0, gate.Invocations);
        }
        else
        {
            Assert.Equal(MergeIntoIntegrationOutcome.Merged, resumed.Outcome);
            Assert.Equal(1, gate.Invocations);
        }
        var replayed = Assert.Single(TaskMutationService.ReadPersistedCommitChain(card.FolderPath)!);
        Assert.Equal(saved.Sha, replayed.Sha);
        Assert.Equal(saved.DeliveryGeneration, replayed.DeliveryGeneration);
    }

    [Fact]
    public async Task ReviewedAttribution_MovedImmutableRefHoldsBeforeGate()
    {
        var sha = PublishDelivery("moved-source.txt", "reviewed change\n");
        var gate = new CountingBuildTestGateRunner();
        var deps = Build(sha, gateRunner: gate, canonicalRepository: true);
        var card = EmptyReviewedChain(deps);
        RunGit(_repo, "push", "-q", "--force", "origin", $"main:refs/heads/{DeliveryRef}");

        var result = await RunAttributionAsync(deps, card, gate, sha);

        Assert.Equal(AcceptedIntegrationFailureCodes.ReviewedAttributionPending, result.FailureCode);
        Assert.Contains("Fenced delivery mismatch", result.Error);
        Assert.Empty(TaskMutationService.ReadPersistedCommitChain(card.FolderPath)!);
        Assert.Equal(0, gate.Invocations);
        Assert.Contains(deps.Pipeline.Read(card.FolderPath)!.Steps, step =>
            step.StepId == PipelineCatalogue.MergeIntoDevelopStepId && step.FailureCode == result.FailureCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReviewedAttribution_RequiresLinkAndExactReceiptBeforeCreditingPublishedRepair(bool linked)
    {
        const string repairKey = "AGT-4227";
        const string repairId = "repair-delivery";
        var sha = PublishDelivery("repair-proof.txt", "reviewed change\n");
        var gate = new CountingBuildTestGateRunner();
        var deps = Build(sha, gateRunner: gate, canonicalRepository: true);
        var card = EmptyReviewedChain(deps);

        RunGit(_repo, "checkout", "-qb", "repair-source", "main");
        File.WriteAllText(Path.Combine(_repo, "repair-proof.txt"), "reviewed change\n");
        RunGit(_repo, "add", "repair-proof.txt");
        RunGit(_repo, "commit", "-qm", $"feat({repairKey}): carry the reviewed repair");
        var repairSha = Git(_repo, "rev-parse", "HEAD").Out.Trim();
        Assert.NotEqual(sha, repairSha);
        RunGit(_repo, "push", "-q", "origin", $"HEAD:refs/heads/runner/agent-runner-01/{repairKey}");
        var repairDeps = Build(repairSha, taskKey: repairKey, slug: repairId, canonicalRepository: true);
        var repair = repairDeps.Scanner.FindJob(repairId, _watchPath)!;
        if (linked)
            Assert.True(TaskJsonFile.UpdateField(repair.FolderPath, "references",
                new TaskReferences { Supersedes = [TaskKey] }, NullLogger.Instance));

        RunGit(_repo, "checkout", "-qb", "published-repair", "main");
        RunGit(_repo, "merge", "--no-ff", "-qm", "Integrate the repair", repairSha);
        var published = Git(_repo, "rev-parse", "HEAD").Out.Trim();
        RunGit(_repo, "push", "-q", "origin", "HEAD:refs/heads/develop");
        RunGit(_repo, "checkout", "-q", "main");
        // A green receipt on a different tree must leave the original pending.
        var wrongTree = Git(_repo, "rev-parse", "main").Out.Trim();
        Assert.True(PublishedGateEvidenceStore.Append(_watchPath, PassedPublishedGate(wrongTree, repairId)));
        var partial = await RunAttributionAsync(deps, card, gate, sha);
        Assert.Equal(AcceptedIntegrationFailureCodes.ReviewedAttributionPending, partial.FailureCode);
        Assert.Empty(deps.Scanner.FindJob(card.Id, _watchPath)!.IntegrationRecords);
        Assert.Equal(IntegrationStatuses.Pending, deps.Integration.BuildForAcceptance(
            deps.Scanner.FindJob(card.Id, _watchPath)!).Status);

        Assert.True(PublishedGateEvidenceStore.Append(_watchPath, PassedPublishedGate(published, repairId)));
        var pushes = new IntegrationPushQueue();
        var result = await RunAttributionAsync(deps, card, gate, sha, pushes);
        Assert.Equal(0, gate.Invocations);
        Assert.False(pushes.Reader.TryRead(out _));
        Assert.Equal(published, Git(_repo, "rev-parse", "origin/develop").Out.Trim());
        if (!linked)
        {
            Assert.Equal(AcceptedIntegrationFailureCodes.ReviewedAttributionPending, result.FailureCode);
            Assert.Contains("explicit superseding repair", result.Error);
            Assert.Empty(deps.Scanner.FindJob(card.Id, _watchPath)!.IntegrationRecords);
            return;
        }

        Assert.Equal(MergeIntoIntegrationOutcome.AlreadyMerged, result.Outcome);
        Assert.Equal(published, result.MergedSha);
        var restored = deps.Scanner.FindJob(card.Id, _watchPath)!;
        var evidence = Assert.Single(restored.IntegrationRecords);
        Assert.Equal(sha, evidence.SourceSha);
        Assert.Equal(published, evidence.IntegrationSha);
        Assert.True(evidence.IsSupersedingRepair);
        Assert.Equal(IntegrationVerificationStates.Verified,
            deps.Integration.BuildForAcceptance(restored).Verification?.State);

        // The credited publication survives a process restart and a later tip.
        RunGit(_repo, "checkout", "-q", "published-repair");
        RunGit(_repo, "commit", "--allow-empty", "-qm", "Advance independently");
        RunGit(_repo, "push", "-q", "origin", "HEAD:refs/heads/develop");
        var replay = await RunAttributionAsync(deps, card, gate, sha, pushes);
        Assert.Equal(published, replay.MergedSha);
        Assert.Single(deps.Scanner.FindJob(card.Id, _watchPath)!.IntegrationRecords);
        Assert.Equal(0, gate.Invocations);
        Assert.False(pushes.Reader.TryRead(out _));
        var completed = await deps.Transitions.MoveAsync(card.Id, TaskStates.Completed, _watchPath);
        Assert.Equal(MoveJobStatus.Success, completed.Status);
        Assert.Equal(CompletionClaimBases.IntegratedDelivery,
            deps.Scanner.FindJob(card.Id, _watchPath)!.CompletionClaim?.Basis);
    }

    [Fact]
    public async Task ReviewedAttribution_LinkedRepairWithDifferentNonUtf8PathStaysPending()
    {
        const string repairKey = "AGT-4227";
        const string repairId = "repair-delivery";
        RunGit(_repo, "config", "core.quotePath", "false");
        var parent = Git(_repo, "rev-parse", "main").Out.Trim();
        var baseEntries = Git(_repo, "ls-tree", parent).Out;
        var blob = Git(_repo, "rev-parse", $"{parent}:shared.txt").Out.Trim();

        // Build commits directly so the fixture never checks out the raw names.
        string CommitWithPath(string path)
        {
            var tree = GitWithInput(_repo, $"{baseEntries}100644 blob {blob}\t{path}\n", "mktree");
            Assert.True(tree.Code == 0, tree.Err);
            var commit = Git(_repo, "commit-tree", tree.Out.Trim(), "-p", parent, "-m", "Add fixture path");
            Assert.True(commit.Code == 0, commit.Err);
            return commit.Out.Trim();
        }

        var sha = CommitWithPath("\"path-\\200.txt\"");
        var repairSha = CommitWithPath("\"path-\\201.txt\"");
        RunGit(_repo, "push", "-q", "origin", $"{sha}:refs/heads/{DeliveryRef}",
            $"{repairSha}:refs/heads/runner/agent-runner-01/{repairKey}", $"{repairSha}:refs/heads/develop");
        var gate = new CountingBuildTestGateRunner();
        var deps = Build(sha, gateRunner: gate, canonicalRepository: true);
        var card = EmptyReviewedChain(deps);
        var repairDeps = Build(repairSha, taskKey: repairKey, slug: repairId, canonicalRepository: true);
        var repair = repairDeps.Scanner.FindJob(repairId, _watchPath)!;
        Assert.True(TaskJsonFile.UpdateField(repair.FolderPath, "references",
            new TaskReferences { Supersedes = [TaskKey] }, NullLogger.Instance));
        Assert.True(PublishedGateEvidenceStore.Append(_watchPath, PassedPublishedGate(repairSha, repairId)));

        var result = await RunAttributionAsync(deps, card, gate, sha);

        Assert.Equal(AcceptedIntegrationFailureCodes.ReviewedAttributionPending, result.FailureCode);
        Assert.Empty(deps.Scanner.FindJob(card.Id, _watchPath)!.IntegrationRecords);
        Assert.Equal(0, gate.Invocations);
    }

    [Fact]
    public async Task ReviewedAttribution_NewerReviewedGenerationRejectsOldReplay()
    {
        var sha = PublishDelivery("old-attribution.txt", "old generation\n");
        var gate = new CountingBuildTestGateRunner();
        var deps = Build(sha, gateRunner: gate, canonicalRepository: true);
        var card = EmptyReviewedChain(deps);
        var oldRun = deps.Authority.GetTaskProjection(TaskKey).CurrentRunAttempt!;
        RunGit(_repo, "checkout", "-qb", "next-generation", "main");
        File.WriteAllText(Path.Combine(_repo, "new-attribution.txt"), "new generation\n");
        RunGit(_repo, "add", "new-attribution.txt");
        RunGit(_repo, "commit", "-qm", "New reviewed generation");
        var newerSha = Git(_repo, "rev-parse", "HEAD").Out.Trim();
        var claim = deps.Authority.AcquireRun(TaskKey, oldRun.RepositoryId, oldRun.AttemptId,
            "agent-runner-01", "fixture-host", 60, "new-attribution-claim", briefVersion: oldRun.BriefVersion);
        Assert.True(claim.Accepted, claim.Message);
        var run = claim.RunAttempt!;
        var settled = deps.Authority.SettleRun(new SettleRunAttemptRequest
        {
            Write = new AttemptWriteReference(run.AttemptId, run.LastFence, run.AuthorityEpoch, "new-attribution-settle"),
            Outcome = "done",
            ResultSha = newerSha,
            ResultEnvelope = oldRun.ResultEnvelope! with { ResultSha = newerSha, SourceRunAttemptId = run.AttemptId },
        });
        Assert.True(settled.Accepted, settled.Message);
        SeedPassedContentReview(deps.Authority, run, card.FolderPath, newerSha, oldRun.BriefVersion!);
        ReviewSubjectStore.Write(card.FolderPath, ReviewSubjectStore.Read(card.FolderPath)! with
        {
            RunAttemptId = run.AttemptId,
            ResultSha = newerSha,
            LeaseId = run.Lease!.LeaseId,
            FencingToken = run.LastFence,
        });

        var stale = await RunAttributionAsync(deps, card, gate, sha);

        Assert.Equal(AcceptedIntegrationFailureCodes.StaleAttempt, stale.FailureCode);
        Assert.Empty(TaskMutationService.ReadPersistedCommitChain(card.FolderPath)!);
        Assert.Equal(0, gate.Invocations);
    }

    /// <summary>
    /// AGT-4812 (AGT-4810 and AGT-4811 on 8 December): a repair round starts
    /// from the repaired card's result and may add nothing but the runner's
    /// develop merge. Its delivery carries the repaired card's commits, is
    /// attributable through the repair link, and integrates; the repaired
    /// card's chain lists its commits again and that card ends integrated.
    /// </summary>
    [Theory, Trait("Category", "MachineBound")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReviewedAttribution_LinkedRepairCarryingTheSourceCommitsIntegratesBothCards(bool ownCommit)
    {
        const string repairKey = "AGT-4810";
        const string repairId = "repair-delivery";
        var sourceSha = PublishDelivery("repaired-source.txt", "source change\n");
        var gate = new CountingBuildTestGateRunner();
        var deps = Build(sourceSha, gateRunner: gate, canonicalRepository: true);
        var source = EmptyReviewedChain(deps);
        var sourceSubject = ReviewSubjectStore.Read(source.FolderPath)!;

        RunGit(_repo, "checkout", "-qb", "develop-advance", "origin/develop");
        File.WriteAllText(Path.Combine(_repo, "develop-only.txt"), "develop change\n");
        RunGit(_repo, "add", "develop-only.txt");
        RunGit(_repo, "commit", "-qm", "Unrelated develop change");
        RunGit(_repo, "push", "-q", "origin", "HEAD:refs/heads/develop");
        RunGit(_repo, "checkout", "-qb", "repair-round", sourceSha);
        if (ownCommit)
        {
            File.WriteAllText(Path.Combine(_repo, "repair-only.txt"), "repair change\n");
            RunGit(_repo, "add", "repair-only.txt");
            RunGit(_repo, "commit", "-qm", $"{repairKey}: resolve the conflict");
        }
        RunGit(_repo, "merge", "--no-ff", "-qm", "Merge origin/develop into delivery", "origin/develop");
        var repairSha = Git(_repo, "rev-parse", "HEAD").Out.Trim();
        RunGit(_repo, "push", "-q", "origin", $"HEAD:refs/heads/runner/agent-runner-01/{repairKey}");
        RunGit(_repo, "checkout", "-q", "main");

        // Build pins the pickup base to the merge's first parent, so the
        // pickup range holds only the develop merge, as on 8 December.
        var repairDeps = Build(repairSha, taskKey: repairKey, slug: repairId, canonicalRepository: true);
        var repair = repairDeps.Scanner.FindJob(repairId, _watchPath)!;
        Assert.True(TaskJsonFile.UpdateField(repair.FolderPath, "commits", Array.Empty<TaskCommitInfo>(), NullLogger.Instance));
        Assert.True(TaskJsonFile.UpdateField(repair.FolderPath, "commit", null!, NullLogger.Instance));
        Assert.True(TaskJsonFile.UpdateField(repair.FolderPath, "creationSource",
            IntegrationConflictOwnership.SourceFor(source, "develop"), NullLogger.Instance));
        IntegrationConflictOwnership.LinkRepair(repair, source);
        repair = repairDeps.Scanner.FindJob(repairId, _watchPath)!;

        var result = await RunAttributionAsync(deps, repair, gate, repairSha);

        Assert.True(result.Outcome.IsSuccessfulIntegration(), $"{result.Outcome} {result.FailureCode}: {result.Error}");
        Assert.Equal(1, gate.Invocations);
        var repairChain = TaskMutationService.ReadPersistedCommitChain(repair.FolderPath)!.Select(commit => commit.Sha).ToList();
        Assert.Contains(sourceSha, repairChain);
        Assert.Contains(repairSha, repairChain);
        Assert.Equal(ownCommit ? 3 : 2, repairChain.Count);
        var recorded = Assert.Single(TaskMutationService.ReadPersistedCommitChain(source.FolderPath)!);
        Assert.Equal(sourceSha, recorded.Sha);
        Assert.Equal(sourceSubject.RunAttemptId, recorded.RunAttemptId);
        Assert.Equal(sourceSubject.ResultSha, recorded.ResultSha);

        // Auto-push is off in this fixture; publish the repair's integration as the push step would.
        RunGit(_repo, "push", "-q", "origin", $"{GitService.IntegrationLaneRef("develop")}:refs/heads/develop");
        source = deps.Scanner.FindJob(source.Id, _watchPath)!;
        var sourceResult = await RunAttributionAsync(deps, source, gate, sourceSha);
        Assert.True(sourceResult.Outcome.IsSuccessfulIntegration(),
            $"{sourceResult.Outcome} {sourceResult.FailureCode}: {sourceResult.Error}");
        Assert.Equal(IntegrationStatuses.Integrated,
            deps.Integration.BuildForAcceptance(deps.Scanner.FindJob(source.Id, _watchPath)!).Status);
    }

    private TaskInfo EmptyReviewedChain(Deps deps)
    {
        var card = deps.Scanner.FindJob(Slug, _watchPath)!;
        Assert.True(TaskJsonFile.UpdateField(card.FolderPath, "commits", Array.Empty<TaskCommitInfo>(), NullLogger.Instance));
        Assert.True(TaskJsonFile.UpdateField(card.FolderPath, "commit", null!, NullLogger.Instance));
        return deps.Scanner.FindJob(Slug, _watchPath)!;
    }

    private Task<MergeIntoIntegrationResult> RunAttributionAsync(Deps deps, TaskInfo card,
        CountingBuildTestGateRunner gate, string reviewedSha, IntegrationPushQueue? pushes = null) =>
        AttributionRunner(deps, gate, pushes).RunAsync(
            Project, card.Id, card.FolderPath, _watchPath, "develop", CancellationToken.None,
            reviewedResultSha: reviewedSha);

    private static MergeIntoDevelopRunner AttributionRunner(Deps deps,
        CountingBuildTestGateRunner gate, IntegrationPushQueue? pushes = null)
    {
        var authority = new AttemptAuthorityService(deps.Configuration, NullLogger<AttemptAuthorityService>.Instance);
        var git = new GitService(NullLogger<GitService>.Instance, deps.Scanner, deps.Configuration);
        return new MergeIntoDevelopRunner(git, deps.Pipeline, NullLogger<MergeIntoDevelopRunner>.Instance,
            pushQueue: pushes, attemptAuthority: authority, taskMutations: deps.Mutations, taskScanner: deps.Scanner,
            projectSettings: deps.Settings, preDevelopBuildGate: new PreDevelopBuildGate(gate));
    }
}
