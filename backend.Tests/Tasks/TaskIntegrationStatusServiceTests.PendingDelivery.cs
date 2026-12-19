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
    public void BuildLookup_AcceptedWorkOnlyOnTaskBranch_IsPending()
    {
        var repo = SeedDevelopMainRepo();
        RunGit(repo, "checkout -q develop");
        RunGit(repo, "checkout -q -b task/pending");
        File.WriteAllText(Path.Combine(repo, "pending.txt"), "wip");
        Commit(repo, "feat: pending wip");
        var anchor = RunGit(repo, "rev-parse task/pending").Out.Trim();
        // Never merged into develop.

        var svc = BuildService(repo, out var project, out var log);
        var job = Job("pending", "AGT-3001", project, repo, log, commits: new[] { Commit(anchor) },
            prov: Prov(branch: "task/pending"));

        var status = svc.BuildLookup(new[] { job })[job.TaskKey];

        Assert.Equal(IntegrationStatuses.Pending, status.Status);
        Assert.Null(status.Sha);
    }

    [Fact]
    public void BuildLookup_RemoteDeliveryRefWithoutAttributedCommit_IsPendingAndProjectsRef()
    {
        var repo = SeedDevelopMainRepo();
        var svc = BuildService(repo, out var project, out var log);
        var job = Job("remote-delivery", "AGT-2220", project, repo, log);
        ReviewSubjectStore.Write(job.FolderPath, new ReviewSubjectRecord
        {
            TaskKey = job.Key!,
            RunAttemptId = "run-agt-2220",
            Project = project,
            Repository = repo,
            ResultSha = new string('7', 40),
            AttemptChainId = "attempt-agt-2220",
            Executor = "agent-runner-01",
            LeaseId = "lease-agt-2220",
            FencingToken = 1,
            ImmutableResultRef = "origin/runner/agent-runner-01/AGT-2220",
            CompletedAtUtc = DateTimeOffset.UtcNow,
        });

        var status = svc.BuildLookup([job])[job.TaskKey];

        Assert.Equal(IntegrationStatuses.Pending, status.Status);
        Assert.Equal("runner/agent-runner-01/AGT-2220", status.DeliveryRef);
        Assert.Contains("runner/agent-runner-01/AGT-2220", status.Detail);
        Assert.Null(status.Sha);
    }

    [Fact]
    public void BuildLookup_EvidencedLocalTaskBranchWithoutAttributedCommit_ProjectsTaskRef()
    {
        var repo = SeedDevelopMainRepo();
        var svc = BuildService(repo, out var project, out var log);
        var job = Job(
            "local-delivery",
            "AGT-2434",
            project,
            repo,
            log,
            prov: Prov(branch: "task/local-delivery", tip: new string('8', 40)));

        var status = svc.BuildLookup([job])[job.TaskKey];

        Assert.Equal(IntegrationStatuses.Pending, status.Status);
        Assert.Equal("task/local-delivery", status.DeliveryRef);
    }

    [Fact]
    public void BuildLookup_TargetHeadMoveInvalidatesCachedStatusImmediately()
    {
        var repo = SeedDevelopMainRepo();
        RunGit(repo, "checkout -q develop");
        RunGit(repo, "checkout -q -b task/out-of-band");
        File.WriteAllText(Path.Combine(repo, "out-of-band.txt"), "work");
        Commit(repo, "feat: out-of-band work");
        var anchor = RunGit(repo, "rev-parse task/out-of-band").Out.Trim();

        var svc = BuildService(repo, out var project, out var log);
        var job = Job(
            "out-of-band",
            "AGT-2426",
            project,
            repo,
            log,
            commits: [Commit(anchor)]);

        Assert.Equal(IntegrationStatuses.Pending, svc.BuildLookup([job])[job.TaskKey].Status);
        Assert.Equal(1, svc.ComputationCount);

        RunGit(repo, "checkout -q develop");
        RunGit(repo, "merge --no-ff --no-edit task/out-of-band");

        Assert.Equal(IntegrationStatuses.Integrated, svc.BuildLookup([job])[job.TaskKey].Status);
        Assert.Equal(2, svc.ComputationCount);
    }

    [Fact]
    public void BuildLookup_NoCommitAndNoBranch_IsNoBranch()
    {
        var repo = SeedDevelopMainRepo();
        var svc = BuildService(repo, out var project, out var log);
        // A read-only / no-code accepted card: no anchor commit, no branch tip.
        var job = Job("nobranch", "AGT-3003", project, repo, log);

        var status = svc.BuildLookup(new[] { job })[job.TaskKey];

        Assert.Equal(IntegrationStatuses.NoBranch, status.Status);
        Assert.Null(status.DeliveryRef);
        Assert.Null(status.Sha);
    }

    [Fact]
    public void BuildLookup_UnreachableIntegrationBranch_MarksPendingAsUnanswered()
    {
        var repo = SeedDevelopMainRepo();
        RunGit(repo, "checkout -q -b task/unreachable");
        File.WriteAllText(Path.Combine(repo, "work.txt"), "delivery");
        Commit(repo, "feat: delivery");
        var sha = RunGit(repo, "rev-parse HEAD").Out.Trim();
        RunGit(repo, "checkout -q --detach main");
        RunGit(repo, "branch -D develop");
        RunGit(repo, "branch -D main");

        var svc = BuildService(repo, out var project, out var log);
        var job = Job("unreachable", "AGT-2909", project, repo, log,
            commits: [Commit(sha)]);

        var status = svc.BuildLookup([job])[job.TaskKey];

        Assert.Equal(IntegrationStatuses.Pending, status.Status);
        Assert.True(status.ReachUnavailable);
        Assert.Contains("Re-check", status.Detail);
    }

    [Theory]
    [Trait("Category", "MachineBound")]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("   ", true)]
    [InlineData("matching", true)]
    [InlineData("old-ref", true)]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData("matching", false)]
    [InlineData("old-ref", false)]
    public void ArchiveGuard_AndReconciliation_IgnoreTargetHeadFingerprint(
        string? fingerprint, bool withReviewSubject)
    {
        var repo = SeedDevelopMainRepo();
        var sha = RunGit(repo, "rev-parse develop").Out.Trim();
        var service = BuildService(repo, out var project, out _);
        var config = ConfigFor(repo, project);
        var watchPath = Path.Combine(repo, ".orchestrator", "jobs");
        var folder = Path.Combine(watchPath, TaskStates.Completed, "accepted");
        foreach (var lane in TaskStates.All)
            Directory.CreateDirectory(Path.Combine(watchPath, lane));
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "task.json"), JsonSerializer.Serialize(new
        {
            id = "accepted", key = "AGT-2920", title = "Accepted delivery",
            state = TaskStates.Completed, requiresIntegration = true,
            commits = new[] { Commit(sha) with { RunAttemptId = "epoch-1", ResultSha = sha } },
        }, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
        if (withReviewSubject)
            ReviewSubjectStore.Write(folder, new ReviewSubjectRecord
            {
                TaskKey = "AGT-2920", RunAttemptId = "epoch-1",
                AttemptChainId = "chain-1", ResultSha = sha,
            });
        var scanner = new TaskScannerService(config, NullLogger<TaskScannerService>.Instance,
            new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config));
        var card = Assert.IsType<TaskInfo>(scanner.FindJob("accepted", watchPath));
        var status = service.BuildLookup([card])[card.TaskKey];
        Assert.Equal(IntegrationStatuses.Integrated, status.Status);
        Assert.False(string.IsNullOrWhiteSpace(status.TargetRefFingerprint));
        TaskJsonFile.UpdateField(folder, "completionClaim", new TaskCompletionClaim
        {
            Basis = CompletionClaimBases.IntegratedDelivery,
            DeliveryEpoch = "epoch-1", ResultSha = sha, IntegrationBranch = "develop",
            TargetRefFingerprint = fingerprint == "matching" ? status.TargetRefFingerprint : fingerprint,
        }, NullLogger.Instance);
        scanner.InvalidateCache();
        card = Assert.IsType<TaskInfo>(scanner.FindJob("accepted", watchPath));
        var reconciliationTarget = OperatorDecisionHarness.ReconciliationTarget(card, status);
        var states = new TaskStateMachine(scanner, NullLogger<TaskStateMachine>.Instance,
            integrationStatus: service, configuration: config);

        var outcome = states.MoveJob(card.Id, TaskStates.Archive, watchPath);

        Assert.Equal(MoveJobStatus.Success, outcome.Status);
        Assert.Null(reconciliationTarget);
        Assert.Equal(TaskStates.Archive,
            scanner.FindJob(card.Id, watchPath)?.State);
    }
}
