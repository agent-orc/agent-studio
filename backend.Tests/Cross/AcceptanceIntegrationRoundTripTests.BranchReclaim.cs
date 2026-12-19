extern alias EngineAssembly;

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using AgentStudio.TestSupport;
using AgentStudio.Watcher;
using Contract = AgentStudio.TaskServer.Contracts;
using EngineOperatorLoop = EngineAssembly::AgentStudio.OrchestratorEngine.AiOperatorDecisionLoop;

using Xunit;

namespace AgentStudio.Tests;

public sealed partial class AcceptanceIntegrationRoundTripTests
{
    /// <summary>
    /// AGT-2793 round 4: proves <c>FinalizeAcceptedTaskAsync</c> actually calls
    /// <see cref="BranchReclaimTriggerService.ReclaimAfterIntegration"/> after a
    /// landed merge. The worker is given a <see cref="GitService"/> pointed at a
    /// path that is never created on disk, so
    /// <see cref="GitBranchRetentionService.ReclaimForTask"/> fails
    /// deterministically on its very first check (no git process, no dependency
    /// on merge/retention-policy state) and logs a warning - an observable,
    /// unambiguous signal that the call site fired. The sibling test below
    /// proves the same setup stays silent on a failed merge.
    /// </summary>
    [Fact]
    public async Task SuccessfulIntegration_TriggersBranchReclaimAfterIntegration()
    {
        var deliverySha = PublishDelivery("wiring-success.txt", "remote work\n");
        var deps = Build(deliverySha, backgroundIntegration: true);
        var reviewed = deps.Scanner.FindJob(Slug, _watchPath)!;
        var (brokenGit, branchReclaim, recorder) = BuildBrokenBranchReclaim(deps);

        var worker = new AcceptedIntegrationWorker(
            deps.AcceptedQueue!,
            deps.Merge,
            deps.Scanner,
            deps.Mutations,
            deps.Provenance,
            NullLogger<AcceptedIntegrationWorker>.Instance,
            deps.Transitions,
            deps.Timeline,
            brokenGit,
            branchReclaim);

        var result = await worker.ProcessAsync(new AcceptedIntegrationRequest(
            Project,
            Slug,
            reviewed.FolderPath,
            _watchPath,
            "develop",
            IntegrationStrategies.DirectMerge));

        Assert.True(result.Outcome.IsSuccessfulIntegration(), result.Outcome.ToString());
        Assert.Contains(recorder.Entries, e =>
            e.Level == LogLevel.Warning
            && e.Message.Contains("Branch reclaim after integration had errors")
            && e.Message.Contains(Project));
    }

    [Fact]
    public async Task FailedIntegration_NeverTriggersBranchReclaim()
    {
        var deliverySha = PublishDelivery("wiring-failure.txt", "fenced work\n");
        var deps = Build(deliverySha, backgroundIntegration: true, writeReviewSubject: false);
        var reviewed = deps.Scanner.FindJob(Slug, _watchPath)!;
        File.WriteAllText(
            Path.Combine(reviewed.FolderPath, "status.md"),
            "# Status\n\n- Result: Success\n");
        var legacyAccept = deps.States.MoveJob(Slug, TaskStates.Completed, _watchPath);
        Assert.Equal(MoveJobStatus.Success, legacyAccept.Status);
        var completed = deps.Scanner.FindJob(Slug, _watchPath)!;
        var (brokenGit, branchReclaim, recorder) = BuildBrokenBranchReclaim(deps);

        var worker = new AcceptedIntegrationWorker(
            deps.AcceptedQueue!,
            deps.Merge,
            deps.Scanner,
            deps.Mutations,
            deps.Provenance,
            NullLogger<AcceptedIntegrationWorker>.Instance,
            deps.Transitions,
            deps.Timeline,
            brokenGit,
            branchReclaim);

        var result = await worker.ProcessAsync(new AcceptedIntegrationRequest(
            Project,
            Slug,
            completed.FolderPath,
            _watchPath,
            "develop",
            IntegrationStrategies.DirectMerge));

        Assert.Equal(MergeIntoIntegrationOutcome.NoTaskBranch, result.Outcome);
        Assert.False(result.Outcome.IsSuccessfulIntegration());
        Assert.Empty(recorder.Entries);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task DivergedLane_CompletedCardFallsBackOnlyWhenDeliveryIsMissing(bool publishDelivery, bool patchEqual)
    {
        var deliverySha = PublishDelivery("guarded-delivery.txt", "reviewed work\n");
        var deps = Build(deliverySha, backgroundIntegration: true);
        var reviewed = deps.Scanner.FindJob(Slug, _watchPath)!;
        File.WriteAllText(Path.Combine(reviewed.FolderPath, "status.md"), "# Status\n\n- Result: Success\n");
        var moved = deps.States.MoveJob(Slug, TaskStates.Completed, _watchPath);
        Assert.Equal(MoveJobStatus.Success, moved.Status);

        RunGit(_repo, "checkout", "-q", "-b", "unpublished", "origin/develop");
        File.WriteAllText(Path.Combine(_repo, "unpublished.txt"), "still pending\n");
        RunGit(_repo, "add", "-A");
        RunGit(_repo, "commit", "-q", "-m", "pending delivery");
        RunGit(_repo, "checkout", "-q", "-b", "lane-build", "origin/develop");
        RunGit(_repo, "merge", "-q", "--no-ff", "-m", "pending merge", "unpublished");
        var laneSha = Git(_repo, "rev-parse", "HEAD").Out.Trim();
        RunGit(_repo, "update-ref", GitService.IntegrationLaneRef("develop"), laneSha);
        RunGit(_repo, "checkout", "-q", "main");
        RunGit(_repo, "branch", "-D", "lane-build");

        RunGit(_repo, "checkout", "-q", "-b", "operator-candidate", "origin/develop");
        if (patchEqual)
            RunGit(_repo, "cherry-pick", deliverySha);
        else if (publishDelivery)
            RunGit(_repo, "merge", "-q", "--no-ff", "-m", "published delivery", deliverySha);
        File.WriteAllText(Path.Combine(_repo, "operator.txt"), "operator change\n");
        RunGit(_repo, "add", "-A");
        RunGit(_repo, "commit", "-q", "-m", "operator candidate");
        RunGit(_repo, "push", "-q", "origin", "operator-candidate:develop");
        RunGit(_repo, "checkout", "-q", "main");

        var git = new GitService(NullLogger<GitService>.Instance, deps.Scanner, deps.Configuration);
        Assert.Equal(_repo, git.ResolveRepoRootForWatchPath(_watchPath));
        Assert.Equal(publishDelivery ? PublishedDeliveryContainment.Contained : PublishedDeliveryContainment.Missing,
            git.CheckPublishedDelivery(_repo, "develop", deliverySha));
        var workerLog = new RecordingLogger<AcceptedIntegrationWorker>();
        var worker = new AcceptedIntegrationWorker(
            deps.AcceptedQueue!, deps.Merge, deps.Scanner, deps.Mutations, deps.Provenance,
            workerLog, deps.Transitions, deps.Timeline, git);
        var completed = deps.Scanner.FindJob(Slug, _watchPath)!;
        Assert.Equal(_watchPath, completed.WatchPath);
        Assert.True(AcceptanceIntegrationPolicy.IsIntegrationRequired(completed));
        var result = await worker.ProcessAsync(new AcceptedIntegrationRequest(
            Project, Slug, completed.FolderPath, _watchPath, "develop", IntegrationStrategies.DirectMerge));

        Assert.Equal(MergeIntoIntegrationOutcome.Error, result.Outcome);
        Assert.Contains("unpublished", result.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(publishDelivery ? PublishedDeliveryContainment.Contained : PublishedDeliveryContainment.Missing,
            git.CheckPublishedDelivery(_repo, "develop", deliverySha));
        Assert.True(deps.Scanner.FindJob(Slug, _watchPath)!.State
                    == (publishDelivery ? TaskStates.Completed : TaskStates.HumanReview),
            string.Join("\n", workerLog.Snapshot().Select(entry => entry.Message)));
    }

    [Fact]
    public async Task DivergedLane_MergeResolutionMissingFromOrigin_KeepsLaneAndReturnsCompletedCardToReview()
    {
        var ordinarySha = PublishDelivery("ordinary.txt", "published patch\n");
        var baseSha = Git(_repo, "rev-parse", "origin/develop").Out.Trim();
        RunGit(_repo, "checkout", "-q", "-b", "delivery-merge", ordinarySha);
        File.WriteAllText(Path.Combine(_repo, "shared.txt"), "delivery side\n");
        RunGit(_repo, "add", "shared.txt");
        RunGit(_repo, "commit", "-q", "-m", "delivery side change");
        var deliverySideSha = Git(_repo, "rev-parse", "HEAD").Out.Trim();

        RunGit(_repo, "checkout", "-q", "-b", "other-side", baseSha);
        File.WriteAllText(Path.Combine(_repo, "shared.txt"), "other side\n");
        RunGit(_repo, "add", "shared.txt");
        RunGit(_repo, "commit", "-q", "-m", "other side change");
        var otherSideSha = Git(_repo, "rev-parse", "HEAD").Out.Trim();

        RunGit(_repo, "checkout", "-q", "delivery-merge");
        Assert.NotEqual(0, Git(_repo, "merge", "--no-ff", "other-side").Code);
        File.WriteAllText(Path.Combine(_repo, "shared.txt"), "delivery resolution\n");
        RunGit(_repo, "add", "shared.txt");
        RunGit(_repo, "commit", "-q", "-m", "delivery conflict resolution");
        var deliverySha = Git(_repo, "rev-parse", "HEAD").Out.Trim();
        RunGit(_repo, "push", "-q", "--force", "origin", $"{deliverySha}:refs/heads/{DeliveryRef}");

        var deps = Build(deliverySha, backgroundIntegration: true);
        var reviewed = deps.Scanner.FindJob(Slug, _watchPath)!;
        File.WriteAllText(Path.Combine(reviewed.FolderPath, "status.md"), "# Status\n\n- Result: Success\n");
        Assert.Equal(MoveJobStatus.Success, deps.States.MoveJob(Slug, TaskStates.Completed, _watchPath).Status);

        RunGit(_repo, "checkout", "-q", "-b", "lane-build", baseSha);
        RunGit(_repo, "merge", "-q", "--no-ff", "-m", "lane delivery", deliverySha);
        var laneSha = Git(_repo, "rev-parse", "HEAD").Out.Trim();
        RunGit(_repo, "update-ref", GitService.IntegrationLaneRef("develop"), laneSha);

        RunGit(_repo, "checkout", "-q", "-b", "published-main", baseSha);
        RunGit(_repo, "cherry-pick", ordinarySha);
        RunGit(_repo, "cherry-pick", deliverySideSha);
        RunGit(_repo, "checkout", "-q", "-b", "published-side", baseSha);
        RunGit(_repo, "cherry-pick", otherSideSha);
        RunGit(_repo, "checkout", "-q", "published-main");
        Assert.NotEqual(0, Git(_repo, "merge", "--no-ff", "published-side").Code);
        File.WriteAllText(Path.Combine(_repo, "shared.txt"), "published resolution\n");
        RunGit(_repo, "add", "shared.txt");
        RunGit(_repo, "commit", "-q", "-m", "published conflict resolution");
        RunGit(_repo, "push", "-q", "origin", "HEAD:refs/heads/develop");
        RunGit(_repo, "checkout", "-q", "main");

        var integrationWorktree = Path.Combine(_tempDir, "integration-worktree");
        RunGit(_repo, "worktree", "add", "-q", "--detach", integrationWorktree, "main");
        var git = new GitService(NullLogger<GitService>.Instance, deps.Scanner, deps.Configuration);
        Assert.Equal(PublishedDeliveryContainment.Missing,
            git.CheckPublishedDelivery(_repo, "develop", deliverySha));
        var sync = git.SynchronizeIntegrationBranch(integrationWorktree, "develop");
        Assert.Equal(IntegrationBranchSyncOutcome.Diverged, sync.Outcome);
        Assert.Contains(deliverySha, sync.Error);
        Assert.Equal(laneSha, Git(_repo, "rev-parse", GitService.IntegrationLaneRef("develop")).Out.Trim());

        var completed = deps.Scanner.FindJob(Slug, _watchPath)!;
        var worker = new AcceptedIntegrationWorker(
            deps.AcceptedQueue!, deps.Merge, deps.Scanner, deps.Mutations, deps.Provenance,
            NullLogger<AcceptedIntegrationWorker>.Instance, deps.Transitions, deps.Timeline, git);
        var result = await worker.ProcessAsync(new AcceptedIntegrationRequest(
            Project, Slug, completed.FolderPath, _watchPath, "develop", IntegrationStrategies.DirectMerge));

        Assert.Equal(MergeIntoIntegrationOutcome.Error, result.Outcome);
        Assert.Equal(TaskStates.HumanReview, deps.Scanner.FindJob(Slug, _watchPath)!.State);
    }

    /// <summary>
    /// AGT-2793 requirement 2(a): the live pre-Human-Review merge, not the
    /// legacy <see cref="AcceptedIntegrationWorker"/>, is the path every Remote
    /// delivery takes. Same broken-repository signal as above, through the
    /// coordinator's DI constructor. The reclaim runs on the drain after the
    /// result is handed back, so the test waits for the warning.
    /// </summary>
    [Fact]
    public async Task RemoteDeliveryIntegration_LandedMerge_TriggersBranchReclaimAfterIntegration()
    {
        var deliverySha = PublishDelivery("remote-reclaim.txt", "remote work\n");
        var deps = Build(deliverySha, initialState: TaskStates.AutoReview);
        var autoReview = deps.Scanner.FindJob(Slug, _watchPath)!;
        var (brokenGit, branchReclaim, recorder) = BuildBrokenBranchReclaim(deps);
        var coordinator = new RemoteDeliveryIntegrationCoordinator(
            deps.Merge,
            deps.Scanner,
            deps.Provenance,
            deps.Pipeline,
            deps.Timeline,
            AgentRounds(deps),
            NullLogger<RemoteDeliveryIntegrationCoordinator>.Instance,
            deps.Authority,
            brokenGit,
            branchReclaim);

        var result = await coordinator.EnqueueAsync(new RemoteDeliveryIntegrationRequest(
            Project,
            autoReview.Id,
            autoReview.FolderPath,
            autoReview.WatchPath,
            "develop",
            IntegrationStrategies.DirectMerge,
            PipelineTypes.Task,
            ReviewSubjectStore.Read(autoReview.FolderPath)!.CompletedAtUtc)).WaitAsync(AsyncTestDeadline);

        Assert.Equal(MergeIntoIntegrationOutcome.Merged, result.Outcome);
        await recorder.Logged.WaitAsync(AsyncTestDeadline);
        Assert.Contains(recorder.Snapshot(), e =>
            e.Level == LogLevel.Warning
            && e.Message.Contains("Branch reclaim after integration had errors")
            && e.Message.Contains(Project));
    }

    private (GitService BrokenGit, BranchReclaimTriggerService BranchReclaim, RecordingLogger<BranchReclaimTriggerService> Recorder)
        BuildBrokenBranchReclaim(Deps deps)
    {
        var brokenConfig = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["WatchPaths:0:Name"] = Project,
            ["WatchPaths:0:Path"] = _watchPath,
            ["WatchPaths:0:RootPath"] = Path.Combine(_tempDir, "not-a-repo"),
            ["WatchPaths:0:RepositoryPath"] = Path.Combine(_tempDir, "not-a-repo"),
        }).Build();
        // GitService.ResolveRepoRootForWatchPath reads the watch-path list off
        // its TaskScannerService's own config, not off the IConfiguration passed
        // here - deps.Scanner still points at the real fixture repo, so this
        // needs its own scanner bound to brokenConfig for the broken RepositoryPath
        // to actually be the one resolved.
        var brokenSummary = new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, brokenConfig);
        var brokenScanner = new TaskScannerService(brokenConfig, NullLogger<TaskScannerService>.Instance, brokenSummary);
        var brokenGit = new GitService(NullLogger<GitService>.Instance, brokenScanner, brokenConfig);
        var registry = new AgentStudio.Registry.ProjectRegistry(
            brokenConfig, NullLogger<AgentStudio.Registry.ProjectRegistry>.Instance);
        var retention = new GitBranchRetentionService(
            brokenGit, registry, brokenConfig, NullLogger<GitBranchRetentionService>.Instance);
        var recorder = new RecordingLogger<BranchReclaimTriggerService>();
        var branchReclaim = new BranchReclaimTriggerService(retention, brokenConfig, recorder);
        return (brokenGit, branchReclaim, recorder);
    }
}
