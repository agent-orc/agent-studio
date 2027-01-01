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
    public void ParseIntegrationMergeKey_MatchesCuratedMergeSubjects()
    {
        Assert.Equal("AGT-2202", GitService.ParseIntegrationMergeKey("merge(AGT-2202): integrations-sicht"));
        Assert.Equal("AGT-2202", GitService.ParseIntegrationMergeKey("merge-recut(AGT-2202): re-cut after conflict"));
        Assert.Equal("RB-42", GitService.ParseIntegrationMergeKey("merge(rb-42): lower-case key upper-cased"));
        Assert.Null(GitService.ParseIntegrationMergeKey("Merge branch 'task/foo' into develop"));
        Assert.Null(GitService.ParseIntegrationMergeKey("feat: not a merge"));
    }

    [Fact]
    public void BuildLookup_ResolvesOriginOnceForManyAttributedTasksInOneRepository()
    {
        var repo = SeedDevelopMainRepo();
        var sha = RunGit(repo, "rev-parse develop").Out.Trim();
        var reads = 0;
        var service = BuildService(repo, out var project, out var log,
            _ => { Interlocked.Increment(ref reads); return null; });
        var jobs = Enumerable.Range(0, 68)
            .Select(i => Job($"origin-{i}", $"OR-{i}", project, repo, log,
                commits: [Commit(sha)]))
            .ToArray();

        var statuses = service.BuildLookup(jobs);

        Assert.Equal(68, statuses.Count);
        Assert.Equal(1, Volatile.Read(ref reads));
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public void BuildLookup_CaseDistinctRepositoryRoots_KeepSeparateOrigins()
    {
        var first = SeedDevelopMainRepo("case-repo");
        if (Directory.Exists(Path.Combine(_tempDir, "CASE-REPO"))) return;
        var second = SeedDevelopMainRepo("CASE-REPO");
        var repos = new[] { first, second };
        var origins = new[] { "https://example.invalid/first.git", "https://example.invalid/second.git" };
        // Distinct configured subdirectories exercise resolved repository-root
        // memoization independently of the configured-path lookup cache.
        var paths = repos.Select((repo, i) => Path.Combine(repo, $"project-{i}")).ToArray();
        foreach (var path in paths) Directory.CreateDirectory(path);
        var config = new ConfigurationBuilder().AddInMemoryCollection(
            paths.SelectMany((path, i) => new Dictionary<string, string?>
            {
                [$"WatchPaths:{i}:Name"] = $"Project-{i}",
                [$"WatchPaths:{i}:Path"] = path,
                [$"WatchPaths:{i}:RepositoryPath"] = path,
            })).Build();
        var scanner = new TaskScannerService(config, NullLogger<TaskScannerService>.Instance,
            new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config));
        var git = new GitService(NullLogger<GitService>.Instance, scanner, config);
        var settings = new ProjectSettingsService(NullLogger<ProjectSettingsService>.Instance, config);
        var log = new PipelineExecutionLog(TokenTestServices.Pricing(), NullLogger<PipelineExecutionLog>.Instance);
        var reads = new List<string>();
        var service = new TaskIntegrationStatusService(git, settings, log,
            NullLogger<TaskIntegrationStatusService>.Instance, NewClock(),
            readOriginUrl: root =>
            {
                reads.Add(root);
                return origins[Array.IndexOf(repos, root)];
            });
        var jobs = repos.SelectMany((repo, i) =>
        {
            settings.SetIntegrationBranch($"Project-{i}", "develop");
            var sha = RunGit(repo, "rev-parse develop").Out.Trim();
            return Enumerable.Range(0, 2).Select(j =>
                Job($"case-{i}-{j}", $"CASE-{i}-{j}", $"Project-{i}", repo, log,
                    commits: [Commit(sha) with { Repository = origins[i] }]) with { WatchPath = paths[i] });
        }).ToArray();

        var statuses = service.BuildLookup(jobs);

        Assert.Equal(repos, reads);
        foreach (var job in jobs)
        {
            var status = statuses[job.TaskKey];
            Assert.Equal(IntegrationStatuses.Integrated, status.Status);
            Assert.False(status.ReachUnavailable);
        }
    }

    [Fact]
    public void BuildLookup_AttemptArtifactsDoNotOverrideMissingCommitPresence()
    {
        // The curated integrator lands the work under a merge(KEY) commit on
        // develop WITHOUT the task's own commit being an ancestor (it rewrites).
        // Simulate: the task commit lives only on the task branch; develop gets a
        // separate commit whose SUBJECT is the curated merge marker.
        var repo = SeedDevelopMainRepo();
        RunGit(repo, "checkout -q develop");
        RunGit(repo, "checkout -q -b task/curated");
        File.WriteAllText(Path.Combine(repo, "curated.txt"), "task work");
        Commit(repo, "feat: curated work");
        var anchor = RunGit(repo, "rev-parse task/curated").Out.Trim();
        // Develop advances with a curated marker commit that does NOT contain the
        // task branch (empty-ish commit via --allow-empty, different content).
        RunGit(repo, "checkout -q develop");
        RunGit(repo, "commit -q --allow-empty -m \"merge(AGT-2202): curated integration of curated work\"");
        var curatedSha = RunGit(repo, "rev-parse develop").Out.Trim();

        var svc = BuildService(repo, out var project, out var log);
        var job = Job("curated", "AGT-2202", project, repo, log, commits: new[] { Commit(anchor) },
            prov: Prov(branch: "task/curated", merge: curatedSha));

        var status = svc.BuildLookup(new[] { job })[job.TaskKey];

        Assert.Equal(IntegrationStatuses.Pending, status.Status);
        Assert.Null(status.Sha);
        // Ground-truth cross-check: neither the curated subject nor the recorded
        // merge attempt can replace the missing attributed commit.
        var svcGit = new GitService(NullLogger<GitService>.Instance,
            new TaskScannerService(EmptyConfig(), NullLogger<TaskScannerService>.Instance,
                new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, EmptyConfig())), EmptyConfig());
        Assert.False(svcGit.IsAncestor(repo, anchor, "develop"));
    }

    [Fact]
    public void BuildLookup_CuratedMapping_RequiresCurrentEpochAndReachableIntegrationSha()
    {
        var repo = SeedDevelopMainRepo();
        RunGit(repo, "checkout -q -b task/rewritten");
        File.WriteAllText(Path.Combine(repo, "rewritten.txt"), "delivered content");
        Commit(repo, "feat: original delivery");
        var source = RunGit(repo, "rev-parse HEAD").Out.Trim();
        RunGit(repo, "checkout -q develop");
        File.WriteAllText(Path.Combine(repo, "rewritten.txt"), "delivered content");
        Commit(repo, "feat: curated integration");
        var integrated = RunGit(repo, "rev-parse HEAD").Out.Trim();
        var svc = BuildService(repo, out var project, out var log);
        var job = Job("rewritten", "AGT-2202", project, repo, log,
            commits: [Commit(source) with { RunAttemptId = "epoch-1" }]);
        ReviewSubjectStore.Write(job.FolderPath, new ReviewSubjectRecord
        {
            TaskKey = "AGT-2202", RunAttemptId = "epoch-1", Project = project,
            Repository = repo, ResultSha = source, AttemptChainId = "chain-1",
            ResultRef = "refs/heads/task/rewritten",
        });
        Assert.Equal(IntegrationStatuses.Pending, svc.BuildLookup([job])[job.TaskKey].Status);

        var mapping = new TaskIntegrationRecord
        {
            Id = "curated-epoch-1", Classification = IntegrationRecordClasses.CuratedMapping,
            SourceSha = source, IntegrationSha = integrated, DeliveryEpoch = "epoch-1",
            IntegrationBranch = "develop", Evidence = "Curated merge of reviewed result",
        };
        Assert.Equal(IntegrationStatuses.Integrated,
            svc.BuildLookup([job with { IntegrationRecords = [mapping] }])[job.TaskKey].Status);
        Assert.Equal(IntegrationStatuses.Pending,
            svc.BuildLookup([job with { IntegrationRecords = [mapping with { DeliveryEpoch = "old-epoch" }] }])[job.TaskKey].Status);
        Assert.Equal(IntegrationStatuses.Pending,
            svc.BuildLookup([job with { IntegrationRecords = [mapping with { IntegrationSha = source }] }])[job.TaskKey].Status);

        var attributedOnly = Job("rewritten-attributed", "AGT-2203", project, repo, log,
            commits: [Commit(source) with { RunAttemptId = "epoch-1", DeliveryGeneration = 1 }])
            with { IntegrationRecords = [mapping] };
        Assert.Equal(IntegrationStatuses.Integrated,
            svc.BuildLookup([attributedOnly])[attributedOnly.TaskKey].Status);
    }

    [Fact]
    public void BuildLookup_OutOfBandMergeWithoutOwnAttempt_IsIntegrated()
    {
        var repo = SeedDevelopMainRepo();
        RunGit(repo, "checkout -q develop");
        RunGit(repo, "checkout -q -b task/merged");
        File.WriteAllText(Path.Combine(repo, "merged.txt"), "dev work");
        Commit(repo, "feat: dev work");
        var anchor = RunGit(repo, "rev-parse task/merged").Out.Trim();
        RunGit(repo, "checkout -q develop");
        RunGit(repo, "merge --no-ff --no-edit task/merged");

        var svc = BuildService(repo, out var project, out var log);
        var job = Job("merged", "AGT-3000", project, repo, log, commits: new[] { Commit(anchor) },
            prov: Prov(branch: "task/merged"));
        Assert.Null(log.Read(job.FolderPath));
        Assert.Null(job.Provenance?.Merge);

        var status = svc.BuildLookup(new[] { job })[job.TaskKey];

        Assert.Equal(IntegrationStatuses.Integrated, status.Status);
        Assert.Equal(anchor[..7], status.Sha);
        Assert.Equal("anchor-ancestor", status.Detail);
    }

    [Fact]
    public void BuildLookup_RebasedReviewedResultWithMarkedHistoricalAttempt_IsIntegrated()
    {
        var repo = SeedDevelopMainRepo();
        RunGit(repo, "checkout -q develop");
        RunGit(repo, "checkout -q -b task/original-delivery");
        File.WriteAllText(Path.Combine(repo, "rebased.txt"), "reviewed work");
        Commit(repo, "feat: reviewed work");
        var historicalSha = RunGit(repo, "rev-parse task/original-delivery").Out.Trim();

        RunGit(repo, "checkout -q develop");
        File.WriteAllText(Path.Combine(repo, "main-advance.txt"), "main advanced");
        Commit(repo, "chore: advance integration branch");
        RunGit(repo, $"cherry-pick {historicalSha}");
        var rebasedSha = RunGit(repo, "rev-parse develop").Out.Trim();
        Assert.NotEqual(historicalSha, rebasedSha);

        var svc = BuildService(repo, out var project, out var log);
        var job = Job(
            "rebased-delivery",
            "TE-38",
            project,
            repo,
            log,
            commits:
            [
                Commit(historicalSha) with
                {
                    RunAttemptId = "run-original",
                    SupersededByAttempt = "run-recovery",
                },
                Commit(rebasedSha) with { RunAttemptId = "run-recovery" },
            ]);
        ReviewSubjectStore.Write(job.FolderPath, new ReviewSubjectRecord
        {
            TaskKey = "TE-38",
            RunAttemptId = "run-recovery",
            Project = project,
            Repository = repo,
            ResultSha = rebasedSha,
            AttemptChainId = "chain-recovery",
            ResultRef = "refs/heads/agent-studio/results/recovery",
        });

        var status = svc.BuildLookup([job])[job.TaskKey];

        Assert.Equal(IntegrationStatuses.Integrated, status.Status);
        Assert.Equal(rebasedSha[..7], status.Sha);
        Assert.Equal("current-result-ancestor", status.Detail);
    }

    [Fact]
    public void BuildLookup_AbbreviatedAttributedShaOnDevelop_IsIntegrated()
    {
        var repo = SeedDevelopMainRepo();
        RunGit(repo, "checkout -q develop");
        File.WriteAllText(Path.Combine(repo, "short-sha.txt"), "delivered");
        Commit(repo, "feat: delivered under a full git object id");
        var fullSha = RunGit(repo, "rev-parse develop").Out.Trim();

        var svc = BuildService(repo, out var project, out var log);
        var job = Job("short-sha", "TE-1", project, repo, log,
            commits: [Commit(fullSha[..7])]);

        var status = svc.BuildLookup([job])[job.TaskKey];

        Assert.Equal(IntegrationStatuses.Integrated, status.Status);
        Assert.Equal(fullSha[..7], status.Sha);
        Assert.Equal("anchor-ancestor", status.Detail);
    }

    [Fact]
    public void BuildLookup_ConfiguredProjectBranchWinsOverRecordedRunSnapshot()
    {
        var repo = SeedDevelopMainRepo();
        RunGit(repo, "checkout -q main");
        File.WriteAllText(Path.Combine(repo, "main-only.txt"), "main work");
        Commit(repo, "feat: main-line work");
        var anchor = RunGit(repo, "rev-parse main").Out.Trim();

        var svc = BuildService(repo, out var project, out var log);
        var job = Job("main-line", "AGT-2400", project, repo, log, commits: new[] { Commit(anchor) })
            with { IntegrationBranch = "refs/heads/main" };

        var status = svc.BuildLookup([job])[job.TaskKey];

        Assert.Equal(IntegrationStatuses.Pending, status.Status);
        Assert.Equal("develop", status.IntegrationBranch);
    }

    [Fact]
    public void BuildLookup_AllAttributedCommitsInDevelop_ButBranchTipHasWip_IsIntegrated()
    {
        // The attributed commits[] the card widget shows are all folded into
        // develop, but the task branch tip carries further un-integrated WIP
        // commits. Only the attributed set participates in the verdict.
        var repo = SeedDevelopMainRepo();
        RunGit(repo, "checkout -q develop");
        RunGit(repo, "checkout -q -b task/wiptip");
        File.WriteAllText(Path.Combine(repo, "attributed.txt"), "attributed work");
        Commit(repo, "feat: attributed work");
        var attributed = RunGit(repo, "rev-parse task/wiptip").Out.Trim();
        // The attributed commit lands in develop via a plain merge.
        RunGit(repo, "checkout -q develop");
        RunGit(repo, "merge --no-ff --no-edit task/wiptip");
        // The branch then accrues two WIP commits that are NOT in develop.
        RunGit(repo, "checkout -q task/wiptip");
        File.WriteAllText(Path.Combine(repo, "wip1.txt"), "wip one");
        Commit(repo, "wip: snapshot one");
        File.WriteAllText(Path.Combine(repo, "wip2.txt"), "wip two");
        Commit(repo, "wip: snapshot two");
        var tip = RunGit(repo, "rev-parse task/wiptip").Out.Trim();

        var svc = BuildService(repo, out var project, out var log);
        var job = Job("wiptip", "AGT-2171", project, repo, log, commits: new[] { Commit(attributed) },
            prov: Prov(branch: "task/wiptip", tip: tip));

        var status = svc.BuildLookup(new[] { job })[job.TaskKey];

        Assert.Equal(IntegrationStatuses.Integrated, status.Status);
        Assert.Equal(attributed[..7], status.Sha);
        Assert.Equal("anchor-ancestor", status.Detail);
        // Ground-truth cross-check: the branch tip really is NOT an ancestor of develop.
        var svcGit = new GitService(NullLogger<GitService>.Instance,
            new TaskScannerService(EmptyConfig(), NullLogger<TaskScannerService>.Instance,
                new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, EmptyConfig())), EmptyConfig());
        Assert.False(svcGit.IsAncestor(repo, tip, "develop"));
    }

    [Fact]
    public void BuildLookup_SomeAttributedCommitsInDevelop_IsPartialWithMissingShas()
    {
        // Mixed case: one attributed commit is folded into develop, another is not.
        // The verdict is partial and the detail names the missing short-SHA.
        var repo = SeedDevelopMainRepo();
        RunGit(repo, "checkout -q develop");
        RunGit(repo, "checkout -q -b task/partial");
        File.WriteAllText(Path.Combine(repo, "landed.txt"), "landed work");
        Commit(repo, "feat: landed work");
        var landed = RunGit(repo, "rev-parse task/partial").Out.Trim();
        // Land only the first commit into develop.
        RunGit(repo, "checkout -q develop");
        RunGit(repo, "merge --no-ff --no-edit task/partial");
        // A second attributed commit stays on the branch, never merged.
        RunGit(repo, "checkout -q task/partial");
        File.WriteAllText(Path.Combine(repo, "not-landed.txt"), "not landed");
        Commit(repo, "feat: not landed work");
        var notLanded = RunGit(repo, "rev-parse task/partial").Out.Trim();

        var svc = BuildService(repo, out var project, out var log);
        var job = Job("partial", "AGT-3006", project, repo, log,
            commits: new[]
            {
                Commit(landed) with { RunAttemptId = "run-current" },
                Commit(notLanded) with { RunAttemptId = "run-current" },
            },
            prov: Prov(branch: "task/partial"));
        ReviewSubjectStore.Write(job.FolderPath, new ReviewSubjectRecord
        {
            TaskKey = "AGT-3006",
            RunAttemptId = "run-current",
            Project = project,
            Repository = repo,
            ResultSha = notLanded,
            AttemptChainId = "chain-current",
            ResultRef = "refs/heads/agent-studio/results/current",
        });

        var status = svc.BuildLookup(new[] { job })[job.TaskKey];

        Assert.Equal(IntegrationStatuses.Partial, status.Status);
        Assert.Contains(notLanded[..7], status.Detail);
        Assert.Contains("1/2", status.Detail!);
        Assert.DoesNotContain(landed[..7], status.Detail!);
        Assert.Equal(CommitIntegrationRules.Missing, status.Repositories[0].Commits[1].IntegrationRule);
    }

    [Theory]
    [Trait("Category", "MachineBound")]
    [InlineData(true, IntegrationStatuses.Partial)]
    [InlineData(false, IntegrationStatuses.Pending)]
    public void BuildLookup_ReviewedPrimaryDoesNotHideUnpublishedSecondRepository(bool primaryAttributed, string expected)
    {
        var studio = SeedDevelopMainRepo();
        var primary = RunGit(studio, "rev-parse develop").Out.Trim();
        var runner = SeedDevelopMainRepo();
        RunGit(runner, "checkout -q -b task/pending main");
        File.WriteAllText(Path.Combine(runner, "runner.txt"), "pending");
        Commit(runner, "feat: runner delivery");
        var pending = RunGit(runner, "rev-parse HEAD").Out.Trim();
        var (service, project, log) = BuildMultiRepositoryService(studio, runner);
        var reviewed = Commit(primary) with { Repository = "agent-studio", RunAttemptId = "reviewed", DeliveryGeneration = 2 };
        var secondary = Commit(pending) with { Repository = "runner", DeliveryGeneration = 2 };
        var job = Job("reviewed-multi", "AGT-5760", project, studio, log, commits: primaryAttributed
            ? [reviewed, secondary]
            : [secondary with { RunAttemptId = "reviewed" }]);
        ReviewSubjectStore.Write(job.FolderPath, new ReviewSubjectRecord
        {
            TaskKey = job.Key!, Project = project, Repository = studio,
            RunAttemptId = "reviewed", ResultSha = primary, AttemptChainId = "chain",
        });

        var status = service.BuildLookup([job])[job.TaskKey];

        Assert.Equal(expected, status.Status);
        var repository = Assert.Single(status.Repositories, repo => repo.Repository == "runner");
        Assert.False(repository.OnIntegrationBranch);
        Assert.Equal(pending, Assert.Single(repository.Commits).Sha);

        RunGit(runner, $"branch -f main {pending}");
        Assert.Equal(IntegrationStatuses.Integrated, service.BuildLookup([job])[job.TaskKey].Status);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public void BuildLookup_PublishedSecondaryAloneCannotProvePendingReviewedPrimary()
    {
        var studio = SeedDevelopMainRepo();
        RunGit(studio, "checkout -q -b task/reviewed develop");
        File.WriteAllText(Path.Combine(studio, "studio.txt"), "reviewed");
        Commit(studio, "feat: studio delivery");
        var primary = RunGit(studio, "rev-parse HEAD").Out.Trim();
        var runner = SeedDevelopMainRepo();
        File.WriteAllText(Path.Combine(runner, "runner.txt"), "published");
        Commit(runner, "feat: runner delivery");
        var secondary = RunGit(runner, "rev-parse main").Out.Trim();
        var (service, project, log) = BuildMultiRepositoryService(studio, runner);
        var job = Job("secondary-only", "AGT-5760", project, studio, log, commits:
        [
            Commit(secondary) with { Repository = "runner", RunAttemptId = "reviewed", DeliveryGeneration = 2 },
        ]);
        ReviewSubjectStore.Write(job.FolderPath, new ReviewSubjectRecord
        {
            TaskKey = job.Key!, Project = project, Repository = studio,
            RunAttemptId = "reviewed", ResultSha = primary, AttemptChainId = "chain",
        });

        var status = service.BuildLookup([job])[job.TaskKey];

        Assert.Equal(IntegrationStatuses.Partial, status.Status);
        Assert.Contains(primary[..7], status.Detail);
        Assert.True(Assert.Single(status.Repositories, repo => repo.Repository == "runner").OnIntegrationBranch);

        RunGit(studio, $"branch -f develop {primary}");
        Assert.Equal(IntegrationStatuses.Integrated, service.BuildLookup([job])[job.TaskKey].Status);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public void BuildLookup_ReplacedLegacyReviewCannotProveItsPendingSuccessor()
    {
        var repo = SeedDevelopMainRepo();
        var previous = RunGit(repo, "rev-parse develop").Out.Trim();
        RunGit(repo, "checkout -q -b task/replacement develop");
        File.WriteAllText(Path.Combine(repo, "replacement.txt"), "new delivery");
        Commit(repo, "feat: replacement");
        var replacement = RunGit(repo, "rev-parse HEAD").Out.Trim();
        var service = BuildService(repo, out var project, out var log);
        var job = Job("replaced-subject", "AGT-5760", project, repo, log, commits:
        [
            Commit(previous) with { RunAttemptId = "old", SupersededByAttempt = "new", SupersededBySha = replacement },
            Commit(replacement) with { RunAttemptId = "new" },
        ]);
        ReviewSubjectStore.Write(job.FolderPath, new ReviewSubjectRecord
        {
            TaskKey = job.Key!, Project = project, Repository = repo,
            RunAttemptId = "old", ResultSha = previous, AttemptChainId = "chain",
        });

        var status = service.BuildLookup([job])[job.TaskKey];

        Assert.Equal(IntegrationStatuses.Pending, status.Status);
        Assert.Equal(CommitIntegrationRules.Missing, Assert.Single(status.Repositories).Commits.Last().IntegrationRule);

        RunGit(repo, $"branch -f develop {replacement}");
        Assert.Equal(IntegrationStatuses.Integrated, service.BuildLookup([job])[job.TaskKey].Status);
    }

    [Fact]
    public void BuildLookup_Agt2307StyleRepositories_AreEvaluatedInTheirOwnGraphs()
    {
        var studio = SeedDevelopMainRepo();
        RunGit(studio, "checkout -q develop");
        File.WriteAllText(Path.Combine(studio, "studio.txt"), "studio");
        Commit(studio, "feat: studio delivery");
        var studioSha = RunGit(studio, "rev-parse develop").Out.Trim();
        File.WriteAllText(Path.Combine(studio, "studio-follow-up.txt"), "studio follow-up");
        Commit(studio, "feat: studio follow-up");
        var studioFollowUpSha = RunGit(studio, "rev-parse develop").Out.Trim();

        var runner = SeedDevelopMainRepo();
        RunGit(runner, "checkout -q main");
        File.WriteAllText(Path.Combine(runner, "runner.txt"), "runner");
        Commit(runner, "feat: runner delivery");
        var runnerSha = RunGit(runner, "rev-parse main").Out.Trim();

        var (service, project, log) = BuildMultiRepositoryService(studio, runner);
        var job = Job("externalization", "AGT-2307", project, studio, log, commits:
        [
            Commit(studioSha) with { Repository = "agent-studio", Branch = "develop", FilesChanged = 1 },
            Commit(studioFollowUpSha) with
            {
                Repository = "https://github.com/example/agent-studio.git",
                Branch = "develop",
                FilesChanged = 1,
            },
            Commit(runnerSha) with { Repository = "runner", Branch = "main", FilesChanged = 1 },
        ]);

        var integrated = service.BuildLookup([job])[job.TaskKey];

        Assert.Equal(IntegrationStatuses.Integrated, integrated.Status);
        Assert.Equal(2, integrated.Repositories.Count);
        Assert.Equal(
            ["agent-studio", "runner"],
            integrated.Repositories.Select(repository => repository.Repository));
        Assert.Equal(2, integrated.Repositories[0].Commits.Count);
        Assert.All(integrated.Repositories, repository => Assert.True(repository.OnIntegrationBranch));

        RunGit(runner, "checkout -q -b direct/pending");
        File.WriteAllText(Path.Combine(runner, "pending.txt"), "pending");
        Commit(runner, "feat: runner follow-up");
        var pendingSha = RunGit(runner, "rev-parse HEAD").Out.Trim();
        var partialJob = job with
        {
            Commits = [.. job.Commits, Commit(pendingSha) with
            {
                Repository = "runner",
                Branch = "main",
                FilesChanged = 1,
            }],
        };

        var partial = service.BuildLookup([partialJob])[partialJob.TaskKey];

        Assert.Equal(IntegrationStatuses.Partial, partial.Status);
        Assert.Contains("runner:", partial.Detail);
        Assert.Contains(pendingSha[..7], partial.Detail);
        Assert.DoesNotContain(studioSha[..7], partial.Detail);
    }

    [Fact]
    public void BuildLookup_SupersededConflictRoundMissingButReplacementLanded_IsIntegrated()
    {
        var repo = SeedDevelopMainRepo();
        RunGit(repo, "checkout -q develop");
        RunGit(repo, "checkout -q -b task/conflicted-round");
        File.WriteAllText(Path.Combine(repo, "replacement.txt"), "complete delivery");
        Commit(repo, "wip(runner): salvage before teardown - outcome Done");
        var superseded = RunGit(repo, "rev-parse task/conflicted-round").Out.Trim();

        RunGit(repo, "checkout -q develop");
        File.WriteAllText(Path.Combine(repo, "integration-advance.txt"), "advance");
        Commit(repo, "chore: advance integration branch");
        RunGit(repo, $"cherry-pick {superseded}");
        var replacement = RunGit(repo, "rev-parse develop").Out.Trim();
        Assert.NotEqual(superseded, replacement);

        var svc = BuildService(repo, out var project, out var log);
        var job = Job(
            "replacement-round",
            "AGT-2533",
            project,
            repo,
            log,
            commits:
            [
                Commit(superseded) with
                {
                    RunAttemptId = "round-1",
                    SupersededByAttempt = "round-2",
                },
                Commit(replacement) with { RunAttemptId = "round-2" },
            ]);

        var status = svc.BuildLookup([job])[job.TaskKey];

        Assert.Equal(IntegrationStatuses.Integrated, status.Status);
        Assert.Equal(replacement[..7], status.Sha);
        Assert.Contains("superseded", status.Detail);
        Assert.Equal(CommitIntegrationRules.Superseded, status.Repositories[0].Commits[0].IntegrationRule);
    }

    [Fact]
    public void BuildLookup_EarlierCommitContentContainedInLaterIntegratedCommit_IsSupersededNotPartial()
    {
        // AGT-2838 / AGT-2278 style: no explicit SupersededByAttempt marker was
        // ever stamped, but the later delivery attempt carries the same file
        // plus an added ADR note and IS integrated. The earlier commit's content
        // is fully covered - the projection must say "superseded by <sha>", not
        // count it as a missing hole in the delivery (which would misreport
        // "partial").
        var repo = SeedDevelopMainRepo();
        RunGit(repo, "checkout -q develop");
        RunGit(repo, "checkout -q -b task/agt-2278");
        File.WriteAllText(Path.Combine(repo, "feature.txt"), "feature content");
        Commit(repo, "feat: agt-2278 feature");
        var original = RunGit(repo, "rev-parse task/agt-2278").Out.Trim();

        RunGit(repo, "checkout -q develop");
        File.WriteAllText(Path.Combine(repo, "feature.txt"), "feature content");
        File.WriteAllText(Path.Combine(repo, "adr.md"), "adr notes");
        Commit(repo, "feat: agt-2278 feature with adr");
        var replacement = RunGit(repo, "rev-parse develop").Out.Trim();

        var svc = BuildService(repo, out var project, out var log);
        var job = Job(
            "agt-2278",
            "AGT-2278",
            project,
            repo,
            log,
            commits:
            [
                Commit(original) with
                {
                    RunAttemptId = "round-1",
                    FilesChanged = 1,
                    Files = ["feature.txt"],
                },
                Commit(replacement) with
                {
                    RunAttemptId = "round-2",
                    FilesChanged = 2,
                    Files = ["feature.txt", "adr.md"],
                },
            ]);

        var status = svc.BuildLookup([job])[job.TaskKey];

        Assert.Equal(IntegrationStatuses.Integrated, status.Status);
        Assert.DoesNotContain("partial", status.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("superseded", status.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(original[..7], status.Detail);
        Assert.Contains(replacement[..7], status.Detail);
    }

    [Fact]
    public void BuildLookup_MissingCommitNotCoveredByAnyLaterCommit_StillReportsPartial()
    {
        // Guard rail: a genuinely missing commit whose content is NOT contained
        // in any later integrated commit must still read as "partial", not be
        // swallowed into a false "superseded" claim.
        var repo = SeedDevelopMainRepo();
        RunGit(repo, "checkout -q develop");
        RunGit(repo, "checkout -q -b task/agt-partial-2");
        File.WriteAllText(Path.Combine(repo, "unrelated.txt"), "unrelated content");
        Commit(repo, "feat: unrelated work");
        var notLanded = RunGit(repo, "rev-parse task/agt-partial-2").Out.Trim();

        RunGit(repo, "checkout -q develop");
        File.WriteAllText(Path.Combine(repo, "other.txt"), "other content");
        Commit(repo, "feat: other landed work");
        var landed = RunGit(repo, "rev-parse develop").Out.Trim();

        var svc = BuildService(repo, out var project, out var log);
        var job = Job(
            "agt-partial-2",
            "AGT-3100",
            project,
            repo,
            log,
            commits:
            [
                Commit(notLanded) with
                {
                    RunAttemptId = "round-1",
                    FilesChanged = 1,
                    Files = ["unrelated.txt"],
                },
                Commit(landed) with
                {
                    RunAttemptId = "round-2",
                    FilesChanged = 1,
                    Files = ["other.txt"],
                },
            ]);

        var status = svc.BuildLookup([job])[job.TaskKey];

        Assert.Equal(IntegrationStatuses.Partial, status.Status);
        Assert.Contains(notLanded[..7], status.Detail);
        Assert.DoesNotContain("superseded", status.Detail, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void AttributedCommits_SupersededSha_IsReplacedWithoutPartialNoise()
    {
        const string original = "4444444444444444444444444444444444444444";
        const string replacement = "5555555555555555555555555555555555555555";
        var job = new TaskInfo
        {
            Commits =
            [
                Commit(original) with { SupersededBySha = replacement },
                Commit(replacement),
            ],
        };

        Assert.Equal([replacement], TaskIntegrationStatusService.AttributedCommits(job));
    }

    [Fact]
    public void ZeroFileLifecycleMarker_RecognizesTrailerAndLegacySubjectOnly()
    {
        var commit = Commit("1111111111111111111111111111111111111111") with
        {
            FilesChanged = 0,
            Files = [],
        };
        Assert.True(TaskIntegrationStatusService.IsZeroFileLifecycleMarker(commit with
        {
            Message = "AGT-2302: Deliver work\n\nAgent-Studio-Salvage: teardown",
        }));
        Assert.True(TaskIntegrationStatusService.IsZeroFileLifecycleMarker(commit with
        {
            Message = "wip(runner): salvage before teardown - outcome Unknown",
        }));
        Assert.False(TaskIntegrationStatusService.IsZeroFileLifecycleMarker(commit with
        {
            Message = "AGT-2302: discuss salvage recovery",
        }));
    }

    [Fact]
    public void BuildLookup_MissingZeroFileLifecycleMarkers_DoNotMakeDeliveredWorkPartial()
    {
        var repo = SeedDevelopMainRepo();
        RunGit(repo, "checkout -q develop");
        File.WriteAllText(Path.Combine(repo, "delivered.txt"), "delivered");
        Commit(repo, "feat: real deliverable");
        var delivered = RunGit(repo, "rev-parse develop").Out.Trim();

        var svc = BuildService(repo, out var project, out var log);
        var job = Job("marker-noise", "AGT-2302", project, repo, log,
            commits:
            [
                Commit(delivered),
                Commit("1111111111111111111111111111111111111111") with
                {
                    Message = "wip(runner): salvage before teardown - outcome Unknown",
                    FilesChanged = 0,
                    Files = [],
                },
                Commit("2222222222222222222222222222222222222222") with
                {
                    Message = "chore: snapshot for review",
                    FilesChanged = 0,
                    Files = [],
                },
            ]);

        var status = svc.BuildLookup([job])[job.TaskKey];

        Assert.Equal(IntegrationStatuses.Integrated, status.Status);
        Assert.Equal(delivered[..7], status.Sha);
        Assert.Equal("anchor-ancestor", status.Detail);
    }

    [Fact]
    public void AttributedCommits_SalvageMarkerWithChangedFiles_RemainsWork()
    {
        const string sha = "3333333333333333333333333333333333333333";
        var job = new TaskInfo
        {
            Commits =
            [
                Commit(sha) with
                {
                    Message = "wip(runner): salvage before teardown - outcome Done",
                    FilesChanged = 2,
                    Files = ["backend/a.cs", "backend/b.cs"],
                },
            ],
        };

        Assert.Equal([sha], TaskIntegrationStatusService.AttributedCommits(job));
    }

    [Fact]
    public void BuildLookup_AncestorProofDominatesStaleZeroFileMarkerMetadata()
    {
        var repo = SeedDevelopMainRepo();
        RunGit(repo, "checkout -q develop");
        File.WriteAllText(Path.Combine(repo, "salvaged.txt"), "delivered");
        Commit(repo, "wip(runner): salvage before teardown - outcome Done");
        var salvage = RunGit(repo, "rev-parse develop").Out.Trim();

        var svc = BuildService(repo, out var project, out var log);
        var job = Job("salvage-ancestor", "AGT-2489", project, repo, log,
            commits:
            [
                Commit(salvage) with
                {
                    Message = "wip(runner): salvage before teardown - outcome Done",
                    FilesChanged = 0,
                    Files = [],
                },
            ]);

        var status = svc.BuildLookup([job])[job.TaskKey];

        Assert.Equal(IntegrationStatuses.Integrated, status.Status);
        Assert.Equal(salvage[..7], status.Sha);
        Assert.Equal("anchor-ancestor", status.Detail);
    }

    [Fact]
    public void BuildLookup_MissingSnapshotCommitWithChangedFiles_RemainsPartial()
    {
        var repo = SeedDevelopMainRepo();
        RunGit(repo, "checkout -q develop");
        File.WriteAllText(Path.Combine(repo, "delivered.txt"), "delivered");
        Commit(repo, "feat: real deliverable");
        var delivered = RunGit(repo, "rev-parse develop").Out.Trim();
        const string missing = "3333333333333333333333333333333333333333";

        var svc = BuildService(repo, out var project, out var log);
        var job = Job("real-snapshot", "AGT-2303", project, repo, log,
            commits:
            [
                Commit(delivered),
                Commit(missing) with
                {
                    Message = "chore: snapshot for review (1 file changed)",
                    FilesChanged = 1,
                    Files = ["backend/real-deliverable.cs"],
                },
            ]);

        var status = svc.BuildLookup([job])[job.TaskKey];

        Assert.Equal(IntegrationStatuses.Partial, status.Status);
        Assert.Contains("1/2", status.Detail);
        Assert.Contains(missing[..7], status.Detail);
    }

    /// <summary>
    /// AGT-2856 - the verdict for one card must not depend on which other cards
    /// share the batch. A card whose delivery is proven by its reviewed result
    /// (no attributed commit) used to reach the repository ancestor set only
    /// when some other card in the same batch had seeded it, so the board read
    /// "integrated" while the single-card acceptance read "pending".
    /// </summary>
    [Fact]
    public void BuildLookup_ReviewedResultAncestorWithoutAttributedCommit_IsIntegratedInEveryBatch()
    {
        var repo = SeedDevelopMainRepo();
        RunGit(repo, "checkout -q develop");
        File.WriteAllText(Path.Combine(repo, "delivered.txt"), "delivered");
        Commit(repo, "feat: delivered through a fenced result ref");
        var delivered = RunGit(repo, "rev-parse develop").Out.Trim();

        var svc = BuildService(repo, out var project, out var log);
        var job = Job("fenced-delivery", "AGT-2856", project, repo, log);
        ReviewSubjectStore.Write(job.FolderPath, new ReviewSubjectRecord
        {
            TaskKey = job.Key!,
            RunAttemptId = "run-agt-2856",
            Project = project,
            Repository = repo,
            ResultSha = delivered,
            AttemptChainId = "attempt-agt-2856",
            ImmutableResultRef = "origin/agent-studio/results/run-agt-2856",
            CompletedAtUtc = DateTimeOffset.UtcNow,
        });
        var neighbour = Job("neighbour", "AGT-2857", project, repo, log,
            commits: [Commit(delivered)]);

        var alone = svc.BuildLookup([job])[job.TaskKey];
        var batched = svc.BuildLookup([job, neighbour])[job.TaskKey];

        Assert.Equal(IntegrationStatuses.Integrated, alone.Status);
        Assert.Equal("current-result-ancestor", alone.Detail);
        Assert.Equal(delivered[..7], alone.Sha);
        Assert.Empty(alone.Repositories);
        Assert.Equal(batched.Status, alone.Status);
        Assert.Equal(batched.Detail, alone.Detail);
        Assert.Equal(batched.Sha, alone.Sha);
    }

    [Fact]
    public void BuildLookup_PublishedGateOnLaterTree_VerifiesContainedDelivery()
    {
        var repo = SeedDevelopMainRepo();
        RunGit(repo, "checkout -q develop");
        File.WriteAllText(Path.Combine(repo, "delivery.txt"), "delivery");
        Commit(repo, "delivery");
        var delivery = RunGit(repo, "rev-parse HEAD").Out.Trim();
        File.WriteAllText(Path.Combine(repo, "later.txt"), "later");
        Commit(repo, "later tree");
        var laterTree = RunGit(repo, "rev-parse HEAD").Out.Trim();
        var now = NewClock().GetUtcNow();
        var svc = BuildService(repo, out var project, out var log);
        var job = Job("gate-tree", "AGT-3788", project, repo, log, commits: [Commit(delivery)]);
        ReviewSubjectStore.Write(job.FolderPath, new ReviewSubjectRecord
        {
            TaskKey = job.Key!, RunAttemptId = "run-gate-tree", Project = project,
            Repository = repo, ResultSha = delivery, AttemptChainId = "attempt-gate-tree",
            ImmutableResultRef = "origin/agent-studio/results/run-gate-tree",
            CompletedAtUtc = now,
        });
        Assert.True(PublishedGateEvidenceStore.Append(repo, new PublishedGateEvidence(
            project, "develop", laterTree, "pre-develop-build", job.Id,
            nameof(BuildTestGateVerdict.Ok), "passed", laterTree, now)));

        var status = svc.BuildLookup([job])[job.TaskKey];

        Assert.Equal(IntegrationStatuses.Integrated, status.Status);
        Assert.Equal(IntegrationVerificationStates.Verified, status.Verification?.State);
        Assert.Equal(laterTree, status.Verification?.Sha);
    }

    [Fact]
    public void BuildLookup_OnlyDeliveredLanes_GetAVerdict()
    {
        var repo = SeedDevelopMainRepo();
        RunGit(repo, "checkout -q develop");
        File.WriteAllText(Path.Combine(repo, "x.txt"), "x");
        Commit(repo, "feat: x");
        var sha = RunGit(repo, "rev-parse develop").Out.Trim();

        var svc = BuildService(repo, out var project, out var log);
        var backlog = Job("backlog", "AGT-3007", project, repo, log, commits: [Commit(sha)]) with { State = TaskStates.Backlog };
        var ready = Job("ready", "AGT-3008", project, repo, log, commits: [Commit(sha)]) with { State = TaskStates.Ready };
        var inProgress = Job("wip", "AGT-3004", project, repo, log, commits: new[] { Commit(sha) }) with { State = TaskStates.Progress };
        var autoReview = Job("reviewing", "AGT-3006", project, repo, log, commits: new[] { Commit(sha) }) with { State = TaskStates.AutoReview };
        var completed = Job("done", "AGT-3005", project, repo, log, commits: new[] { Commit(sha) }) with { State = TaskStates.Completed };

        var lookup = svc.BuildLookup(new[] { backlog, ready, inProgress, autoReview, completed });

        Assert.False(lookup.ContainsKey(backlog.TaskKey));
        Assert.False(lookup.ContainsKey(ready.TaskKey));
        Assert.False(lookup.ContainsKey(inProgress.TaskKey));
        Assert.Equal(IntegrationStatuses.Integrated, lookup[autoReview.TaskKey].Status);
        Assert.True(lookup.ContainsKey(completed.TaskKey));
        Assert.Equal(IntegrationStatuses.Integrated, lookup[completed.TaskKey].Status);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public void BuildLookup_LegacyContentEqualCommit_RequiresDurableMapping()
    {
        var repo = SeedDevelopMainRepo();
        RunGit(repo, "checkout -q -b task/legacy develop");
        File.WriteAllText(Path.Combine(repo, "feature.txt"), "delivered");
        Commit(repo, "feat: old delivery");
        var oldSha = RunGit(repo, "rev-parse HEAD").Out.Trim();
        RunGit(repo, "checkout -q develop");
        File.WriteAllText(Path.Combine(repo, "feature.txt"), "delivered");
        Commit(repo, "feat: rewritten delivery");
        var service = BuildService(repo, out var project, out var log);
        var job = Job("legacy-content", "AGT-2871", project, repo, log,
            commits: [Commit(oldSha) with { Files = ["feature.txt"], FilesChanged = 1 }]);

        var status = service.BuildLookup([job])[job.TaskKey];

        Assert.Equal(IntegrationStatuses.Pending, status.Status);
        Assert.Equal(CommitIntegrationRules.Missing, status.Repositories[0].Commits[0].IntegrationRule);

        RunGit(repo, "reset -q --hard HEAD^");
        var afterReset = service.BuildLookup([job])[job.TaskKey];
        Assert.Equal(IntegrationStatuses.Pending, afterReset.Status);
        Assert.Equal(CommitIntegrationRules.Missing, afterReset.Repositories[0].Commits[0].IntegrationRule);
    }

    [Theory]
    [Trait("Category", "MachineBound")]
    [InlineData(false)]
    [InlineData(true)]
    public void BuildLookup_TwoRepositoriesWithLegacySupersession_IntegratesOnlyAfterBothLand(bool numbered)
    {
        var studio = SeedDevelopMainRepo();
        RunGit(studio, "checkout -q -b task/old develop");
        File.WriteAllText(Path.Combine(studio, "feature.txt"), "old delivery");
        Commit(studio, "wip(runner): salvage before teardown - outcome Done");
        var oldSha = RunGit(studio, "rev-parse HEAD").Out.Trim();
        RunGit(studio, "checkout -q develop");
        File.WriteAllText(Path.Combine(studio, "feature.txt"), "replacement delivery");
        Commit(studio, "feat: final delivery");
        var newSha = RunGit(studio, "rev-parse HEAD").Out.Trim();
        var runner = SeedDevelopMainRepo();
        RunGit(runner, "checkout -q -b task/pending main");
        File.WriteAllText(Path.Combine(runner, "runner.txt"), "runner delivery");
        Commit(runner, "feat: runner delivery");
        var runnerSha = RunGit(runner, "rev-parse HEAD").Out.Trim();
        var (service, project, log) = BuildMultiRepositoryService(studio, runner);
        var job = Job("multi-generation", "AGT-2871", project, studio, log, commits:
        [
            Commit(oldSha) with { Repository = "agent-studio", Files = [], FilesChanged = 1, DeliveryGeneration = numbered ? 1 : null },
            Commit(newSha) with { Repository = "agent-studio", Files = [], FilesChanged = 1, DeliveryGeneration = numbered ? 3 : null },
            Commit(runnerSha) with { Repository = "runner", Files = ["runner.txt"], FilesChanged = 1, DeliveryGeneration = numbered ? 1 : null },
        ]);

        var partial = service.BuildLookup([job])[job.TaskKey];
        Assert.Equal(IntegrationStatuses.Partial, partial.Status);
        Assert.Contains("runner:", partial.Detail);
        Assert.DoesNotContain("agent-studio:", partial.Detail);
        Assert.True(partial.Repositories[0].OnIntegrationBranch);
        Assert.False(partial.Repositories[1].OnIntegrationBranch);
        // The repository lines are projected from the same partition as the verdict.
        Assert.Equal("1/1 current commits on develop.", partial.Repositories[0].Detail);
        Assert.Equal($"0/1 current commits on main; missing: {runnerSha[..7]}.", partial.Repositories[1].Detail);
        Assert.Contains($"runner: {runnerSha[..7]}", partial.Detail);
        Assert.Equal(CommitIntegrationRules.Superseded, partial.Repositories[0].Commits[0].IntegrationRule);
        Assert.Equal(CommitIntegrationRules.Ancestor, partial.Repositories[0].Commits[1].IntegrationRule);
        Assert.Equal(CommitIntegrationRules.Missing, partial.Repositories[1].Commits[0].IntegrationRule);

        RunGit(runner, $"branch -f main {runnerSha}");
        var integrated = service.BuildLookup([job])[job.TaskKey];
        Assert.Equal(IntegrationStatuses.Integrated, integrated.Status);
        Assert.All(integrated.Repositories, repository => Assert.True(repository.OnIntegrationBranch));
        Assert.Contains("superseded", integrated.Detail);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public void BuildLookup_CurrentGenerationMissingCommit_BlocksUntilItLandsAndThenUpdatesDeliveryRef()
    {
        var repo = SeedDevelopMainRepo();
        RunGit(repo, "checkout -q -b task/old develop");
        File.WriteAllText(Path.Combine(repo, "old.txt"), "old salvage");
        Commit(repo, "wip(runner): salvage before teardown - outcome Done");
        var oldSha = RunGit(repo, "rev-parse HEAD").Out.Trim();
        RunGit(repo, "checkout -q develop");
        File.WriteAllText(Path.Combine(repo, "final.txt"), "final");
        Commit(repo, "feat: final delivery");
        var finalSha = RunGit(repo, "rev-parse HEAD").Out.Trim();
        RunGit(repo, "checkout -q -b task/current");
        File.WriteAllText(Path.Combine(repo, "missing.txt"), "still missing");
        Commit(repo, "feat: current unmerged work");
        var missingSha = RunGit(repo, "rev-parse HEAD").Out.Trim();
        var service = BuildService(repo, out var project, out var log);
        var job = Job("current-missing", "AGT-2871", project, repo, log, commits:
        [
            Commit(oldSha) with { DeliveryGeneration = 1, Branch = "agent-studio/results/old", FilesChanged = 1 },
            Commit(finalSha) with { DeliveryGeneration = 3, Branch = "agent-studio/results/final", FilesChanged = 1 },
            Commit(missingSha) with { DeliveryGeneration = 3, Branch = "agent-studio/results/final", FilesChanged = 1 },
        ]);
        ReviewSubjectStore.Write(job.FolderPath, new ReviewSubjectRecord
        {
            TaskKey = "AGT-2871", RunAttemptId = "old-run", Project = project,
            Repository = repo, ResultSha = oldSha, AttemptChainId = "chain",
            ResultRef = "refs/heads/agent-studio/results/old",
            ImmutableResultRef = "refs/heads/agent-studio/results/old",
        });
        var partial = service.BuildLookup([job])[job.TaskKey];
        Assert.Equal(IntegrationStatuses.Partial, partial.Status);
        Assert.Contains("1/2", partial.Detail);
        Assert.Contains(missingSha[..7], partial.Detail);
        Assert.Equal(CommitIntegrationRules.Missing, partial.Repositories[0].Commits[2].IntegrationRule);
        var archived = job with { State = TaskStates.Archive };
        var archivedStatus = service.BuildLookup([archived])[archived.TaskKey];
        Assert.Equal(CommitIntegrationRules.Missing, archivedStatus.Repositories[0].Commits[2].IntegrationRule);

        RunGit(repo, $"branch -f develop {missingSha}");
        var integrated = service.BuildLookup([job])[job.TaskKey];
        Assert.Equal(IntegrationStatuses.Integrated, integrated.Status);
        Assert.Contains("generation 3", integrated.Detail);
        Assert.Contains("1 earlier generation commits superseded", integrated.Detail);
        Assert.Equal("agent-studio/results/final", integrated.DeliveryRef);
        Assert.Equal(3, integrated.Repositories[0].Commits.Count);
    }

    /// <summary>
    /// AGT-2817 rework - a verdict proven by the current result must still
    /// carry per-commit membership. The delivery-claim answer and the release
    /// rollup read containment from <see cref="TaskIntegrationStatus.Repositories"/>;
    /// an empty list made an integrated card read as "not on develop" and
    /// "release unknown" (AGT-2822 on Stable).
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void BuildLookup_CurrentResultAncestor_CarriesPerCommitMembershipAndRelease(bool released)
    {
        var repo = SeedDevelopMainRepo();
        RunGit(repo, "checkout -q develop");
        File.WriteAllText(Path.Combine(repo, "shortcut.txt"), "delivered");
        Commit(repo, "feat: delivered through the current result");
        var delivered = RunGit(repo, "rev-parse develop").Out.Trim();
        if (released)
        {
            RunGit(repo, "checkout -q main");
            RunGit(repo, "merge -q --ff-only develop");
        }

        var svc = BuildService(repo, out var project, out var log);
        var job = Job("shortcut", "AGT-2822", project, repo, log,
            commits: [Commit(delivered) with { RunAttemptId = "run-agt-2822" }]);
        ReviewSubjectStore.Write(job.FolderPath, new ReviewSubjectRecord
        {
            TaskKey = job.Key!,
            RunAttemptId = "run-agt-2822",
            Project = project,
            Repository = repo,
            ResultSha = delivered,
            AttemptChainId = "attempt-agt-2822",
            CompletedAtUtc = NewClock().GetUtcNow(),
        });

        var status = svc.BuildLookup([job])[job.TaskKey];

        Assert.Equal(IntegrationStatuses.Integrated, status.Status);
        Assert.Equal("current-result-ancestor", status.Detail);
        var repository = Assert.Single(status.Repositories);
        Assert.True(repository.OnIntegrationBranch);
        var commit = Assert.Single(repository.Commits);
        Assert.Equal(delivered, commit.Sha);
        Assert.True(commit.OnIntegrationBranch);
        Assert.Equal(released, commit.OnReleaseBranch);
        Assert.Equal(released, status.Released);
    }

    [Fact]
    public void BuildLookup_CurrentResultCuratedMapping_CarriesTheMappedCommitAsContained()
    {
        var repo = SeedDevelopMainRepo();
        RunGit(repo, "checkout -q develop");
        RunGit(repo, "checkout -q -b task/curated");
        File.WriteAllText(Path.Combine(repo, "curated.txt"), "reviewed work");
        Commit(repo, "feat: reviewed work");
        var source = RunGit(repo, "rev-parse task/curated").Out.Trim();
        RunGit(repo, "checkout -q develop");
        File.WriteAllText(Path.Combine(repo, "curated.txt"), "reviewed work, curated");
        Commit(repo, "merge(AGT-2920): curated integration");
        var integrated = RunGit(repo, "rev-parse develop").Out.Trim();

        var svc = BuildService(repo, out var project, out var log);
        var job = Job("curated", "AGT-2920", project, repo, log,
            commits: [Commit(source) with { RunAttemptId = "run-curated" }]) with
        {
            IntegrationRecords =
            [
                new TaskIntegrationRecord
                {
                    Id = "curated-mapping",
                    Classification = IntegrationRecordClasses.CuratedMapping,
                    IntegrationBranch = "develop",
                    SourceSha = source,
                    IntegrationSha = integrated,
                    DeliveryEpoch = "run-curated",
                },
            ],
        };
        ReviewSubjectStore.Write(job.FolderPath, new ReviewSubjectRecord
        {
            TaskKey = job.Key!,
            RunAttemptId = "run-curated",
            Project = project,
            Repository = repo,
            ResultSha = source,
            AttemptChainId = "attempt-curated",
            CompletedAtUtc = NewClock().GetUtcNow(),
        });

        var status = svc.BuildLookup([job])[job.TaskKey];

        Assert.Equal(IntegrationStatuses.Integrated, status.Status);
        Assert.Equal("current-result-curated-mapping", status.Detail);
        var commit = Assert.Single(Assert.Single(status.Repositories).Commits);
        Assert.Equal(source, commit.Sha);
        Assert.Equal(CommitIntegrationRules.IntegratedByContent, commit.IntegrationRule);
        Assert.True(commit.OnIntegrationBranch);
    }

    /// <summary>
    /// AGT-3097 - a curated source commit is never itself on main; the mapped
    /// integration commit is. Released is answered for that mapped commit, so
    /// it turns true once the curated integration reaches main.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void BuildLookup_CurrentResultCuratedMapping_AnswersReleasedForTheMappedIntegrationSha(bool released)
    {
        var repo = SeedDevelopMainRepo();
        RunGit(repo, "checkout -q develop");
        RunGit(repo, "checkout -q -b task/curated");
        File.WriteAllText(Path.Combine(repo, "curated.txt"), "reviewed work");
        Commit(repo, "feat: reviewed work");
        var source = RunGit(repo, "rev-parse task/curated").Out.Trim();
        RunGit(repo, "checkout -q develop");
        File.WriteAllText(Path.Combine(repo, "curated.txt"), "reviewed work, curated");
        Commit(repo, "merge(AGT-3097): curated integration");
        var integrated = RunGit(repo, "rev-parse develop").Out.Trim();
        if (released)
        {
            RunGit(repo, "checkout -q main");
            RunGit(repo, "merge -q --ff-only develop");
        }

        var svc = BuildService(repo, out var project, out var log);
        var job = Job("curated-release", "AGT-3097", project, repo, log,
            commits: [Commit(source) with { RunAttemptId = "run-curated" }]) with
        {
            IntegrationRecords =
            [
                new TaskIntegrationRecord
                {
                    Id = "curated-mapping",
                    Classification = IntegrationRecordClasses.CuratedMapping,
                    IntegrationBranch = "develop",
                    SourceSha = source,
                    IntegrationSha = integrated,
                    DeliveryEpoch = "run-curated",
                },
            ],
        };
        ReviewSubjectStore.Write(job.FolderPath, new ReviewSubjectRecord
        {
            TaskKey = job.Key!,
            RunAttemptId = "run-curated",
            Project = project,
            Repository = repo,
            ResultSha = source,
            AttemptChainId = "attempt-curated",
            CompletedAtUtc = NewClock().GetUtcNow(),
        });

        var status = svc.BuildLookup([job])[job.TaskKey];

        Assert.Equal(IntegrationStatuses.Integrated, status.Status);
        Assert.Equal("current-result-curated-mapping", status.Detail);
        Assert.Equal(released, status.CurrentResultReleased);
        Assert.Equal(released, status.Released);
        var repository = Assert.Single(status.Repositories);
        Assert.Equal(released, repository.OnReleaseBranch);
        var commit = Assert.Single(repository.Commits);
        Assert.Equal(source, commit.Sha);
        Assert.Equal(released, commit.OnReleaseBranch);
    }
}
