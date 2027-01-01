using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using System.Text.Json;

using AgentStudio.Clients;
using AgentStudio.Git;
using AgentStudio.Registry;
using AgentStudio.Shared;
using AgentStudio.Tasks;

using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-5873 - a delivery of two rounds whose second round merged develop is
/// integrated as one net-change commit (<c>MergedAfterRebase</c>). The real
/// merge writes that commit and the real attribution writer marks every
/// delivery commit as replaced by it.
/// </summary>
public sealed partial class TaskIntegrationStatusServiceTests
{
    private sealed record RebasedDelivery(List<TaskCommitInfo> Commits, string Folder, string ResultSha,
        string PublishedSha, string PreviousDevelop);

    [Fact]
    [Trait("Category", "MachineBound")]
    public void BuildLookup_HumanReviewCardIntegratedAfterRebase_IsIntegratedByThePublishedCommit()
    {
        var repo = SeedDevelopMainRepo();
        var service = BuildService(repo, out var project, out var log);
        var delivery = IntegrateSecondRoundAfterRebase(repo, "rebased-review");

        var status = Read(service, RebasedCard(delivery, TaskStates.HumanReview, project, repo, log));

        AssertIntegratedBy(delivery, status);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public void BuildLookup_CompletedCardIntegratedAfterRebase_KeepsItsAcceptance()
    {
        var repo = SeedDevelopMainRepo();
        var service = BuildService(repo, out var project, out var log);
        var delivery = IntegrateSecondRoundAfterRebase(repo, "rebased-completed");
        var card = RebasedCard(delivery, TaskStates.Completed, project, repo, log) with
        {
            CompletionClaim = new TaskCompletionClaim
            {
                Basis = CompletionClaimBases.IntegratedDelivery,
                IntegrationBranch = "develop",
                ResultSha = delivery.ResultSha,
                DeliveryEpoch = "run-2",
            },
        };

        var status = Read(service, card);

        AssertIntegratedBy(delivery, status);
        Assert.False(DeliveryLanePolicy.IsAcceptedDeliveryStale(card, status));
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public void BuildLookup_TwoRepositoriesIntegratedAfterRebase_AreIntegrated()
    {
        var (service, card, delivery, _) = TwoRepositoryCard("rebased-multi");

        var status = Read(service, card);

        Assert.Equal(IntegrationStatuses.Integrated, status.Status);
        Assert.Contains(delivery.PublishedSha[..7], status.Detail);
        Assert.Equal(2, status.Repositories.Count);
        Assert.True(Assert.Single(status.Repositories.SelectMany(entry => entry.Commits),
            commit => commit.Sha == delivery.PublishedSha).OnIntegrationBranch);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public void BuildLookup_TwoRepositoriesWithOneMissingPublication_AreNotIntegrated()
    {
        var (service, card, delivery, studio) = TwoRepositoryCard("rebased-multi-missing");
        RunGit(studio, $"update-ref refs/heads/develop {delivery.PreviousDevelop}");

        var status = Read(service, card);

        // The published runner commit cannot stand in for the studio publication.
        Assert.Equal(IntegrationStatuses.Partial, status.Status);
        Assert.Contains(delivery.PublishedSha[..7], status.Detail);
    }

    private (TaskIntegrationStatusService Service, TaskInfo Card, RebasedDelivery Delivery, string Studio)
        TwoRepositoryCard(string id)
    {
        var studio = SeedDevelopMainRepo();
        var runner = SeedDevelopMainRepo();
        File.WriteAllText(Path.Combine(runner, "runner.txt"), "published");
        Commit(runner, "feat: runner delivery");
        var secondary = RunGit(runner, "rev-parse main").Out.Trim();
        var (service, project, log) = BuildMultiRepositoryService(studio, runner);
        var delivery = IntegrateSecondRoundAfterRebase(studio, id, "agent-studio",
            Commit(secondary) with { Repository = "runner" });
        return (service, RebasedCard(delivery, TaskStates.HumanReview, project, studio, log), delivery, studio);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public void BuildLookup_RebasedCardWhosePublishedCommitIsMissing_IsNotIntegrated()
    {
        var repo = SeedDevelopMainRepo();
        var service = BuildService(repo, out var project, out var log);
        var delivery = IntegrateSecondRoundAfterRebase(repo, "rebased-missing");
        RunGit(repo, $"update-ref refs/heads/develop {delivery.PreviousDevelop}");

        var status = Read(service, RebasedCard(delivery, TaskStates.HumanReview, project, repo, log));

        Assert.Equal(IntegrationStatuses.Pending, status.Status);
        Assert.Empty(status.PublishedResultShas);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public void BuildLookup_IntegratedRebasedRoundReplacedByALaterDelivery_DoesNotProveIt()
    {
        var repo = SeedDevelopMainRepo();
        var service = BuildService(repo, out var project, out var log);
        var delivery = IntegrateSecondRoundAfterRebase(repo, "rebased-replaced");
        RunGit(repo, "checkout -q -b task/later develop");
        File.WriteAllText(Path.Combine(repo, "later-delivery.txt"), "later delivery");
        Commit(repo, "feat: later delivery");
        var later = RunGit(repo, "rev-parse HEAD").Out.Trim();
        var mutations = BuildRebaseMutations();
        Assert.True(mutations.SupersedeCurrentDeliveryOnFolder(
            delivery.Folder, TaskCommitSupersession.PendingAttempt).Succeeded);
        Assert.True(mutations.SetRemoteCommitAttributionOnFolder(
            delivery.Folder, "run-3", "agent-runner-01", later, [Commit(later)]));
        var replaced = delivery with { Commits = TaskMutationService.ReadPersistedCommitChain(delivery.Folder)! };

        // The review subject still names round 2, which develop carries.
        var status = Read(service, RebasedCard(replaced, TaskStates.HumanReview, project, repo, log));

        Assert.Equal(IntegrationStatuses.Pending, status.Status);
    }

    private static TaskIntegrationStatus Read(TaskIntegrationStatusService service, TaskInfo card)
    {
        service.InvalidateCache();
        return service.BuildLookup([card])[card.TaskKey];
    }

    private static void AssertIntegratedBy(RebasedDelivery delivery, TaskIntegrationStatus status)
    {
        Assert.Equal(IntegrationStatuses.Integrated, status.Status);
        Assert.Equal([delivery.PublishedSha], status.PublishedResultShas);
        Assert.Contains(delivery.PublishedSha[..7], status.Detail);
    }

    private TaskInfo RebasedCard(RebasedDelivery delivery, string state, string project, string repo,
        PipelineExecutionLog log)
    {
        var card = Job(Path.GetFileName(delivery.Folder), "AGT-5873", project, repo, log,
            commits: [.. delivery.Commits]) with { State = state };
        ReviewSubjectStore.Write(card.FolderPath, new ReviewSubjectRecord
        {
            TaskKey = card.Key!, Project = project, Repository = repo,
            RunAttemptId = "run-2", ResultSha = delivery.ResultSha, AttemptChainId = "chain",
        });
        return card;
    }

    private RebasedDelivery IntegrateSecondRoundAfterRebase(string repo, string id,
        string? repository = null, params TaskCommitInfo[] secondary)
    {
        string Write(string file, string message)
        {
            File.WriteAllText(Path.Combine(repo, file), file);
            Commit(repo, message);
            return RunGit(repo, "rev-parse HEAD").Out.Trim();
        }

        RunGit(repo, $"checkout -q -b task/{id} develop");
        var first = Write("round-1.txt", "feat: first round");
        RunGit(repo, "checkout -q develop");
        Write("earlier.txt", "feat: earlier integration");
        RunGit(repo, $"checkout -q task/{id}");
        Assert.Equal(0, RunGit(repo, "merge -q --no-ff develop -m \"Merge develop into delivery\"").Code);
        var sync = RunGit(repo, "rev-parse HEAD").Out.Trim();
        var result = Write("round-2.txt", "feat: second round");
        RunGit(repo, "checkout -q develop");
        var previous = Write("later.txt", "feat: later integration");

        var folder = Path.Combine(_tempDir, "jobs", id);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "task.json"), JsonSerializer.Serialize(new { id, key = "AGT-5873" }));
        var mutations = BuildRebaseMutations();
        Assert.True(mutations.SetRemoteCommitAttributionOnFolder(folder, "run-1", "agent-runner-01", first,
            [Commit(first) with { Repository = repository }]));
        Assert.True(mutations.SetRemoteCommitAttributionOnFolder(folder, "run-2", "agent-runner-01", result,
            [Commit(sync) with { Repository = repository }, Commit(result) with { Repository = repository }, .. secondary]));

        var config = ConfigFor(repo, "Fixture");
        var git = new GitService(NullLogger<GitService>.Instance, new TaskScannerService(config,
            NullLogger<TaskScannerService>.Instance,
            new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config)), config);
        var merged = git.MergeBranchIntoIntegration(repo, $"task/{id}", "develop");
        Assert.Equal(MergeIntoIntegrationOutcome.MergedAfterRebase, merged.Outcome);
        Assert.Equal(merged.MergedSha, RunGit(repo, "rev-parse develop").Out.Trim());
        Assert.True(mutations.RecordMechanicalRebaseOnFolder(folder, merged.RebasedCommits));
        var commits = TaskMutationService.ReadPersistedCommitChain(folder)!;
        Assert.All(commits.Where(commit => commit.Sha == first || commit.Sha == sync || commit.Sha == result),
            commit => Assert.Equal(merged.MergedSha, commit.SupersededBySha));
        return new RebasedDelivery(commits, folder, result, merged.MergedSha!, previous);
    }

    private TaskMutationService BuildRebaseMutations()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["WatchPaths:0:Name"] = "Fixture",
            ["WatchPaths:0:Path"] = Path.Combine(_tempDir, "jobs"),
            ["TaskRepository"] = Path.Combine(_tempDir, "rebase-store"),
        }).Build();
        var scanner = new TaskScannerService(config, NullLogger<TaskScannerService>.Instance,
            new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config));
        return new TaskMutationService(scanner,
            new ClientIdentityStore(config, NullLogger<ClientIdentityStore>.Instance),
            new ProjectRegistry(config, NullLogger<ProjectRegistry>.Instance),
            new TaskChangeNotifier(NullLogger<TaskChangeNotifier>.Instance),
            NullLogger<TaskMutationService>.Instance);
    }
}
