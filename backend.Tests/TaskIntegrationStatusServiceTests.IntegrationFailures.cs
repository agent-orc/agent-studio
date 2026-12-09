using System.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using System.Text.Json;

using AgentStudio.Pipeline;
using AgentStudio.Registry;
using AgentStudio.Shared;
using AgentStudio.Tasks;
using AgentStudio.TestSupport;

using Xunit;
using Xunit.Abstractions;

namespace AgentStudio.Tests;

public sealed partial class TaskIntegrationStatusServiceTests
{
    [Fact]
    public void BuildLookup_RecordedMergeConflict_IsConflictSkipped()
    {
        var repo = SeedDevelopMainRepo();
        RunGit(repo, "checkout -q develop");
        RunGit(repo, "checkout -q -b task/conflict");
        File.WriteAllText(Path.Combine(repo, "conflict.txt"), "wip");
        Commit(repo, "feat: conflict wip");
        var anchor = RunGit(repo, "rev-parse task/conflict").Out.Trim();

        var svc = BuildService(repo, out var project, out var log);
        var job = Job("conflict", "AGT-3002", project, repo, log, commits: new[] { Commit(anchor) },
            prov: Prov(branch: "task/conflict"));

        // Seed a recorded merge-into-develop conflict in the job's pipeline record.
        log.EnsureRun(job.FolderPath, PipelineCatalogue.Standard, project, job.Id);
        log.RecordStep(job.FolderPath, new PipelineStepExecution
        {
            StepId = PipelineCatalogue.MergeIntoDevelopStepId,
            Kind = StepKind.Tool,
            Status = PipelineStepStatus.Failed,
            Verdict = "conflict",
            VerdictSummary = "Conflicted: conflict.txt",
            Reason = "Merge conflict in 1 file(s); merge aborted.",
        });

        var status = svc.BuildLookup(new[] { job })[job.TaskKey];

        Assert.Equal(IntegrationStatuses.ConflictSkipped, status.Status);
        Assert.Contains("conflict.txt", status.Detail);
        Assert.Equal(AcceptedIntegrationFailureCodes.MergeConflict, status.Failure?.Code);
        Assert.True(status.Failure?.RebaseRecoveryAvailable);
        Assert.Equal(PipelineCatalogue.MergeIntoDevelopStepId, status.Failure?.Stage);
        Assert.Contains("conflict.txt", status.Failure?.EvidenceExcerpt);
    }

    [Fact]
    public void BuildLookup_Agt2301FailedMergeRecordHealsWhenCommitAppearsOnTarget()
    {
        var repo = SeedDevelopMainRepo();
        RunGit(repo, "checkout -q -b task/agt2301 develop");
        File.WriteAllText(Path.Combine(repo, "agt2301.txt"), "delivered\n");
        Commit(repo, "feat: recorded delivery");
        var delivered = RunGit(repo, "rev-parse HEAD").Out.Trim();
        var service = BuildService(repo, out var project, out var log);
        var job = Job("agt2301", "AGT-2301", project, repo, log,
            commits: [Commit(delivered)]) with { State = TaskStates.Completed };
        log.EnsureRun(job.FolderPath, PipelineCatalogue.Standard, project, job.Id);
        log.RecordStep(job.FolderPath, new PipelineStepExecution
        {
            StepId = PipelineCatalogue.MergeIntoDevelopStepId,
            Kind = StepKind.Tool,
            Status = PipelineStepStatus.Failed,
            Verdict = "conflict",
            Reason = "The earlier merge attempt failed.",
        });
        Assert.Equal(IntegrationStatuses.ConflictSkipped,
            service.BuildLookup([job])[job.TaskKey].Status);

        RunGit(repo, "checkout -q develop");
        RunGit(repo, "merge --no-ff --no-edit task/agt2301");
        var healed = service.BuildLookup([job])[job.TaskKey];

        Assert.Equal(IntegrationStatuses.Integrated, healed.Status);
        Assert.Equal(delivered[..7], healed.Sha);
        Assert.Equal(PipelineStepStatus.Failed, log.Read(job.FolderPath)?.Steps.Last(
            step => step.StepId == PipelineCatalogue.MergeIntoDevelopStepId).Status);
    }

    [Fact]
    public void BuildLookup_PreparationFailure_ShowsTheStderrTailInTheIntegrationDetail()
    {
        // AGT-2822: a repository preparation failure reached the card as a bare
        // "Prepare command failed with exit code -65536". The preparation gate now
        // appends the bounded stderr tail to its reason, the merge step carries that
        // reason, and the card's integration detail must show it verbatim.
        const string tail = "NuGet.targets(203,5): error MSB4018: Value cannot be null. (Parameter path1)";
        var repo = SeedDevelopMainRepo();
        RunGit(repo, "checkout -q develop");
        RunGit(repo, "checkout -q -b task/preparation-tail");
        File.WriteAllText(Path.Combine(repo, "preparation-tail.txt"), "wip");
        Commit(repo, "feat: preparation tail wip");
        var anchor = RunGit(repo, "rev-parse task/preparation-tail").Out.Trim();
        RunGit(repo, "checkout -q develop");

        var svc = BuildService(repo, out var project, out var log);
        var job = Job("preparation-tail", "AGT-3021", project, repo, log, commits: new[] { Commit(anchor) },
            prov: Prov(branch: "task/preparation-tail"));

        log.EnsureRun(job.FolderPath, PipelineCatalogue.Standard, project, job.Id);
        log.RecordStep(job.FolderPath, new PipelineStepExecution
        {
            StepId = PipelineCatalogue.MergeIntoDevelopStepId,
            Kind = StepKind.Tool,
            Status = PipelineStepStatus.Failed,
            Verdict = "gate-failed",
            Reason = "The build gate blocked the merge into develop: Prepare command failed with exit code 9. "
                + $"Output tail: {tail}. develop was rolled back and nothing was pushed; "
                + "start a steer round so the delivery builds on top of the current integration branch.",
            FailureCode = AcceptedIntegrationFailureCodes.BuildGateFailed,
        });

        var status = svc.BuildLookup(new[] { job })[job.TaskKey];

        Assert.Equal(IntegrationStatuses.ConflictSkipped, status.Status);
        Assert.Contains(tail, status.Detail);
        Assert.Contains(tail, status.Failure?.Reason);
        Assert.Equal(AcceptedIntegrationFailureCodes.BuildGateFailed, status.Failure?.Code);
    }

    [Fact]
    public void BuildLookup_GateEnvironmentFailure_StaysPendingNotConflictSkipped()
    {
        // CAC-18: a toolchain/bundler crash before test discovery (e.g. vite's
        // case-insensitive-FS probe) is never a product failure. It must not
        // read as a conflict or a partial delivery - the card stays Pending
        // with the gate-environment reason visible, and is eligible to be
        // accepted again instead of needing an operator or a steer round.
        var repo = SeedDevelopMainRepo();
        RunGit(repo, "checkout -q develop");
        RunGit(repo, "checkout -q -b task/gate-environment");
        File.WriteAllText(Path.Combine(repo, "gate-environment.txt"), "wip");
        Commit(repo, "feat: gate environment wip");
        var anchor = RunGit(repo, "rev-parse task/gate-environment").Out.Trim();
        RunGit(repo, "checkout -q develop");

        var svc = BuildService(repo, out var project, out var log);
        var job = Job("gate-environment", "AGT-3020", project, repo, log, commits: new[] { Commit(anchor) },
            prov: Prov(branch: "task/gate-environment"));

        log.EnsureRun(job.FolderPath, PipelineCatalogue.Standard, project, job.Id);
        File.WriteAllText(Path.Combine(job.FolderPath, "gate-output.txt"),
            "Foo.Bar failed: expected 2, got 1");
        log.RecordStep(job.FolderPath, new PipelineStepExecution
        {
            StepId = PipelineCatalogue.MergeIntoDevelopStepId,
            Kind = StepKind.Tool,
            Status = PipelineStepStatus.Failed,
            Verdict = "gate-environment-failure",
            Reason = "The build gate blocked the merge into develop: npm test exit 1 "
                + "(testCaseInsensitiveFS). develop was rolled back and nothing was pushed; "
                + "gate environment: the build/test gate failed before verification could run and will be retried.",
            FailureCode = AcceptedIntegrationFailureCodes.GateEnvironmentFailure,
            EvidenceRef = "gate-output.txt",
        });

        var status = svc.BuildLookup(new[] { job })[job.TaskKey];

        Assert.Equal(IntegrationStatuses.Pending, status.Status);
        Assert.StartsWith("gate environment:", status.Detail);
        Assert.Equal(AcceptedIntegrationFailureCodes.GateEnvironmentFailure, status.Failure?.Code);
        Assert.False(status.Failure?.RebaseRecoveryAvailable);
        Assert.Equal(PipelineCatalogue.MergeIntoDevelopStepId, status.Failure?.Stage);
        Assert.Contains("Foo.Bar failed", status.Failure?.EvidenceExcerpt);
    }

    [Fact]
    public void BuildLookup_WindowsPowerShellPreparationFailure_NamesTheReasonInTheIntegrationDetail()
    {
        // AGT-2833: a Windows PowerShell/NuGet host-environment signature gets
        // a named reason from ProjectPreparationExecutor.Classify instead of an
        // opaque "Prepare command failed with exit code" text, and that named
        // reason (not just the raw exit code) must reach the card's
        // integration detail. It is a host misconfiguration, not a product
        // defect, so it stays Pending (CAC-18) like any other gate-environment
        // failure.
        const string namedReason = "Loading managed Windows PowerShell failed; the preparation host "
            + "environment is missing a Windows base variable PowerShell needs.";
        var repo = SeedDevelopMainRepo();
        RunGit(repo, "checkout -q develop");
        RunGit(repo, "checkout -q -b task/powershell-environment");
        File.WriteAllText(Path.Combine(repo, "powershell-environment.txt"), "wip");
        Commit(repo, "feat: powershell environment wip");
        var anchor = RunGit(repo, "rev-parse task/powershell-environment").Out.Trim();
        RunGit(repo, "checkout -q develop");

        var svc = BuildService(repo, out var project, out var log);
        var job = Job("powershell-environment", "AGT-3022", project, repo, log, commits: new[] { Commit(anchor) },
            prov: Prov(branch: "task/powershell-environment"));

        log.EnsureRun(job.FolderPath, PipelineCatalogue.Standard, project, job.Id);
        log.RecordStep(job.FolderPath, new PipelineStepExecution
        {
            StepId = PipelineCatalogue.MergeIntoDevelopStepId,
            Kind = StepKind.Tool,
            Status = PipelineStepStatus.Failed,
            Verdict = "gate-environment-failure",
            Reason = $"The build gate for develop failed before verification reached test discovery: {namedReason} "
                + "develop was rolled back and nothing was pushed; gate environment: the build/test gate failed "
                + "before verification could run and will be retried.",
            FailureCode = AcceptedIntegrationFailureCodes.GateEnvironmentFailure,
        });

        var status = svc.BuildLookup(new[] { job })[job.TaskKey];

        Assert.Equal(IntegrationStatuses.Pending, status.Status);
        Assert.Contains(namedReason, status.Detail);
        Assert.Contains(namedReason, status.Failure?.Reason);
        Assert.Equal(AcceptedIntegrationFailureCodes.GateEnvironmentFailure, status.Failure?.Code);
    }

    [Theory]
    [InlineData(
        "Release source 'origin/result' must be rebased onto 'main' before the full-suite gate.",
        AcceptedIntegrationFailureCodes.SourceNeedsRebase,
        "Rebase required",
        true)]
    [InlineData(
        "The accepted task has no stable key for review-subject validation.",
        AcceptedIntegrationFailureCodes.ReviewSubjectTaskKeyUnavailable,
        "Task key unavailable",
        false)]
    public void BuildLookup_RecordedIntegrationError_ProjectsTypedCardFailure(
        string pipelineReason,
        string expectedCode,
        string expectedLabel,
        bool recoveryAvailable)
    {
        var repo = SeedDevelopMainRepo();
        RunGit(repo, "checkout -q develop");
        RunGit(repo, "checkout -q -b task/typed-failure");
        File.WriteAllText(Path.Combine(repo, "typed-failure.txt"), "wip");
        Commit(repo, "feat: typed integration failure");
        var anchor = RunGit(repo, "rev-parse task/typed-failure").Out.Trim();

        var svc = BuildService(repo, out var project, out var log);
        var job = Job(
            "typed-failure-" + expectedCode,
            "AGT-2532",
            project,
            repo,
            log,
            commits: [Commit(anchor)],
            prov: Prov(branch: "task/typed-failure"));
        log.EnsureRun(job.FolderPath, PipelineCatalogue.Standard, project, job.Id);
        log.RecordStep(job.FolderPath, new PipelineStepExecution
        {
            StepId = PipelineCatalogue.MergeIntoDevelopStepId,
            Kind = StepKind.Tool,
            Status = PipelineStepStatus.Failed,
            Verdict = "error",
            Reason = pipelineReason,
        });

        var status = svc.BuildLookup([job])[job.TaskKey];

        Assert.Equal(IntegrationStatuses.ConflictSkipped, status.Status);
        Assert.Equal(expectedCode, status.Failure?.Code);
        Assert.Equal(expectedLabel, status.Failure?.Label);
        Assert.Equal(recoveryAvailable, status.Failure?.RebaseRecoveryAvailable);
        Assert.DoesNotContain("review-subject", status.Detail ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// AGT-2995: an Error the merge runner recorded with a typed code reaches
    /// the card as that code plus the recorded reason, never as a bare
    /// "not yet integrated" pending card.
    /// </summary>
    [Theory]
    [InlineData(AcceptedIntegrationFailureCodes.WorktreeUnavailable, "No integration worktree could be prepared for this project.")]
    [InlineData(AcceptedIntegrationFailureCodes.BranchSyncFailed, "Integration branch 'develop' diverged from origin.")]
    [InlineData(AcceptedIntegrationFailureCodes.BranchSyncFailed, "Integration branch 'develop' could not be fetched from origin: error: cannot lock ref 'refs/remotes/origin/develop': is at 2222 but expected 1111")]
    [InlineData(AcceptedIntegrationFailureCodes.LineageBlocked, "main is not an ancestor of develop.")]
    [InlineData(AcceptedIntegrationFailureCodes.StaleAttempt, "Review subject RunAttempt 'old' is stale; current RunAttempt is 'new'.")]
    public void BuildLookup_RecordedTypedError_ExposesCodeAndDetail(string code, string reason)
    {
        var repo = SeedDevelopMainRepo();
        RunGit(repo, "checkout -q develop");
        RunGit(repo, "checkout -q -b task/typed-error");
        File.WriteAllText(Path.Combine(repo, "typed-error.txt"), "wip");
        Commit(repo, "feat: typed error");
        var anchor = RunGit(repo, "rev-parse task/typed-error").Out.Trim();
        RunGit(repo, "checkout -q develop");

        var svc = BuildService(repo, out var project, out var log);
        var job = Job("typed-error-" + code, "AGT-2995", project, repo, log,
            commits: [Commit(anchor)], prov: Prov(branch: "task/typed-error"));
        log.EnsureRun(job.FolderPath, PipelineCatalogue.Standard, project, job.Id);
        log.RecordStep(job.FolderPath, new PipelineStepExecution
        {
            StepId = PipelineCatalogue.MergeIntoDevelopStepId,
            Kind = StepKind.Tool,
            Status = PipelineStepStatus.Failed,
            Verdict = "error",
            Reason = reason,
            FailureCode = code,
        });

        var status = svc.BuildLookup([job])[job.TaskKey];

        Assert.NotEqual(IntegrationStatuses.Pending, status.Status);
        Assert.Equal(code, status.Failure?.Code);
        Assert.Equal(reason, status.Failure?.Reason);
        Assert.Equal(reason, status.Detail);
        if (reason.Contains("cannot lock ref", StringComparison.Ordinal))
        {
            Assert.Equal(AgentStudio.TaskServer.Contracts.RunFailureClass.Infrastructure, status.Failure?.FailureClass);
            Assert.Equal(AgentStudio.TaskServer.Contracts.RunFailureSignatures.GitRefLockRace, status.Failure?.FailureSignature);
        }
    }

    [Fact]
    public void BuildLookup_MergePassedButPushBlocked_IsConflictSkippedNotPending()
    {
        // AGT-2688: the merge into develop succeeded (Passed), but the deferred
        // push recorded a lineage block. The attributed commit is therefore not
        // yet reachable from this reader's develop ancestry either. That must
        // surface as a distinct, typed integration-push-blocked failure - never
        // as plain "pending", which is what let the accepted-integration
        // backstop loop forever reading a merged-but-unpublished card as still
        // in flight.
        var repo = SeedDevelopMainRepo();
        RunGit(repo, "checkout -q develop");
        RunGit(repo, "checkout -q -b task/push-blocked");
        File.WriteAllText(Path.Combine(repo, "push-blocked.txt"), "wip");
        Commit(repo, "feat: push blocked wip");
        var anchor = RunGit(repo, "rev-parse task/push-blocked").Out.Trim();
        RunGit(repo, "checkout -q develop");

        var svc = BuildService(repo, out var project, out var log);
        var job = Job("push-blocked", "AGT-3010", project, repo, log, commits: new[] { Commit(anchor) },
            prov: Prov(branch: "task/push-blocked"));

        log.EnsureRun(job.FolderPath, PipelineCatalogue.Standard, project, job.Id);
        log.RecordStep(job.FolderPath, new PipelineStepExecution
        {
            StepId = PipelineCatalogue.MergeIntoDevelopStepId,
            Kind = StepKind.Tool,
            Status = PipelineStepStatus.Passed,
            Verdict = "merged",
        });
        log.RecordStep(job.FolderPath, new PipelineStepExecution
        {
            StepId = PipelineCatalogue.MergeIntoDevelopPushStepId,
            Kind = StepKind.Tool,
            Status = PipelineStepStatus.Failed,
            Verdict = "lineage-blocked",
            Reason = "Integration push blocked: main is not an ancestor of develop yet.",
            FailureCode = AcceptedIntegrationFailureCodes.IntegrationPushBlocked,
        });

        var status = svc.BuildLookup(new[] { job })[job.TaskKey];

        Assert.Equal(IntegrationStatuses.ConflictSkipped, status.Status);
        Assert.Equal(AcceptedIntegrationFailureCodes.IntegrationPushBlocked, status.Failure?.Code);
        Assert.False(status.Failure?.RebaseRecoveryAvailable);

        // The accepted-integration backstop must not replay the merge for this
        // card: the merge already succeeded, only the push is blocked, and that
        // is the push backstop's job, not a full re-claim.
        var recovery = svc.ResolveAcceptedIntegrationRecovery(job, status);
        Assert.Equal(AcceptedIntegrationRecoveryAction.Ignore, recovery.Action);
    }

    /// <summary>
    /// AGT-3002 - merged cards with a historical verification row are now
    /// recovery candidates so their exact-tree evidence is checked. A card
    /// whose delivery is not merged keeps the old rule: the row is bookkeeping,
    /// never a merge replay that could move a terminal card.
    /// </summary>
    [Theory]
    [InlineData(TaskStates.Completed)]
    [InlineData(TaskStates.Archive)]
    public void AcceptedRecovery_HistoricalRowOnAnUnmergedCard_IsIgnored(string lane)
    {
        var repo = SeedDevelopMainRepo();
        var svc = BuildService(repo, out var project, out var log);
        var job = Job("historical-unmerged", "AGT-3004", project, repo, log, commits:
        [
            new TaskCommitInfo { Sha = new string('c', 40), ShortSha = "ccccccc", Message = "feat: never merged" },
        ]) with
        {
            State = lane,
            IntegrationRecords =
            [
                new TaskIntegrationRecord
                {
                    Id = HistoricalIntegrationVerificationSweep.RecordId,
                    Classification = IntegrationRecordClasses.GenuinelyMissing,
                },
            ],
        };

        var recovery = svc.ResolveAcceptedIntegrationRecovery(
            job,
            new TaskIntegrationStatus { Status = IntegrationStatuses.Pending, IntegrationBranch = "develop" });

        Assert.Equal(AcceptedIntegrationRecoveryAction.Ignore, recovery.Action);
    }
}
