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

/// <summary>
/// AGT-2202: the honest, git-derived integration verdict for an accepted card must
/// resolve the "Accept != Merge" blind spot from target-branch commit membership,
/// not remembered merge attempts. The current immutable review result selects
/// the authoritative delivery generation; without one, the verdict's anchor is
/// the attributed <c>commits[]</c> the card widget shows. Every test drives real
/// git against a throwaway repo so
/// every <see cref="IntegrationStatuses"/> class is exercised end to end:
///   - remembered curated/provenance attempts cannot override missing commits,
///   - integrated via attributed-commit ancestry after an out-of-band merge,
///   - integrated when all attributed commits are in develop even though the branch
///     tip carries further un-integrated WIP commits,
///   - partial (some attributed commits in develop, some not) with the missing SHAs,
///   - pending (accepted work still only on the task branch),
///   - conflict-skipped (a recorded merge-into-develop conflict),
///   - no-branch (nothing to integrate).
/// </summary>
public sealed class TaskIntegrationStatusServiceTests : IDisposable
{
    private readonly string _tempDir;
    private readonly ITestOutputHelper _output;
    private static FakeTimeProvider NewClock() => new(
        new DateTimeOffset(2026, 9, 26, 12, 0, 0, TimeSpan.Zero));

    public TaskIntegrationStatusServiceTests(ITestOutputHelper output)
    {
        _output = output;
        _tempDir = Path.Combine(Path.GetTempPath(), "task-integration-status-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            foreach (var f in Directory.EnumerateFiles(_tempDir, "*", SearchOption.AllDirectories))
            {
                try { File.SetAttributes(f, FileAttributes.Normal); } catch { }
            }
            Directory.Delete(_tempDir, recursive: true);
        }
        catch { /* best-effort */ }
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Production_size_integration_cpu()
    {
        const int projectCount = 17;
        const int completed = 1400;
        const int open = 200;
        var workspace = Path.Combine(_tempDir, "workspace");
        Directory.CreateDirectory(Path.Combine(workspace, ".metadata"));
        var configuration = new Dictionary<string, string?> { ["TaskRepository"] = workspace };
        var registry = new ProjectsFile();
        var tips = new string[projectCount];
        for (var index = 0; index < projectCount; index++)
        {
            var name = $"Project {index:D2}";
            var repo = SeedDevelopMainRepo($"project-{index:D2}");
            tips[index] = RunGit(repo, "rev-parse develop").Out.Trim();
            registry.Projects.Add(new ProjectRecord
            {
                Id = $"PROJ-{index + 1:D3}", DisplayName = name, ShortCode = $"P{index}",
                WorkspaceId = DefaultWorkspace.Id, StorageLocation = Path.Combine(workspace, $"project-{index:D2}"),
                RepositoryPath = repo,
                Urls = [new ProjectUrlRecord { Id = "repo", Label = "Repository", Url = $"https://github.com/example/project-{index:D2}.git" }],
            });
            configuration[$"WatchPaths:{index}:Name"] = name;
            configuration[$"WatchPaths:{index}:Path"] = repo;
            configuration[$"WatchPaths:{index}:RootPath"] = repo;
            configuration[$"WatchPaths:{index}:RepositoryPath"] = repo;
        }
        File.WriteAllText(Path.Combine(workspace, ".metadata", "projects.json"), JsonSerializer.Serialize(registry));
        var config = new ConfigurationBuilder().AddInMemoryCollection(configuration).Build();
        var summary = new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config);
        var scanner = new TaskScannerService(config, NullLogger<TaskScannerService>.Instance, summary);
        var git = new GitService(NullLogger<GitService>.Instance, scanner, config);
        var settings = new ProjectSettingsService(NullLogger<ProjectSettingsService>.Instance, config);
        foreach (var project in registry.Projects) settings.SetIntegrationBranch(project.DisplayName, "develop");
        var log = new PipelineExecutionLog(TokenTestServices.Pricing(), NullLogger<PipelineExecutionLog>.Instance);
        var service = new TaskIntegrationStatusService(git, settings, log,
            NullLogger<TaskIntegrationStatusService>.Instance, new ProjectRegistry(config, NullLogger<ProjectRegistry>.Instance));
        var jobs = Enumerable.Range(0, completed + open).Select(index =>
        {
            var projectIndex = index % projectCount;
            var project = registry.Projects[projectIndex];
            var sha = tips[projectIndex];
            var job = Job($"cpu-{index}", $"AGT-{index}", project.DisplayName, project.RepositoryPath!, log,
                commits: [Commit(sha) with { Repository = project.Urls[0].Url }]);
            if (index >= completed) return job with { State = TaskStates.Backlog };
            ReviewSubjectStore.Write(job.FolderPath, new ReviewSubjectRecord
            {
                TaskKey = job.Key!, RunAttemptId = "cpu-run", AttemptChainId = "cpu-chain", ResultSha = sha,
            });
            return job;
        }).ToArray();

        void PollBoard()
        {
            var lookup = service.BuildLookup(jobs);
            Assert.Equal(completed, lookup.Count);
            Assert.All(lookup.Values, status => Assert.Equal(IntegrationStatuses.Integrated, status.Status));
        }

        PollBoard();
        using var process = Process.GetCurrentProcess();
        using var stop = new CancellationTokenSource();
        var calls = 0;
        var startCpu = process.TotalProcessorTime;
        var wall = Stopwatch.StartNew();
        var workers = Enumerable.Range(0, 3).Select(_ => Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(600));
            while (await timer.WaitForNextTickAsync())
            {
                if (stop.IsCancellationRequested) return;
                PollBoard();
                Interlocked.Increment(ref calls);
            }
        })).ToArray();
        await Task.Delay(TimeSpan.FromSeconds(10));
        stop.Cancel();
        await Task.WhenAll(workers);
        var cpu = process.TotalProcessorTime - startCpu;
        _output.WriteLine($"calls={calls} wallSeconds={wall.Elapsed.TotalSeconds:F2} cpuSeconds={cpu.TotalSeconds:F2} "
            + $"cores={cpu / wall.Elapsed:F3} cpuMsPerCall={cpu.TotalMilliseconds / calls:F1}");
        Assert.True(calls > 0);

        startCpu = process.TotalProcessorTime;
        const int completionCalls = 300;
        for (var index = 0; index < completionCalls; index++)
            Assert.Equal(IntegrationStatuses.Integrated, service.BuildForCompletion(jobs[index]).Status);
        _output.WriteLine($"completionCpuMsPerCall={(process.TotalProcessorTime - startCpu).TotalMilliseconds / completionCalls:F2}");
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Unchanged_integration_lookup_poll()
    {
        var repo = SeedDevelopMainRepo();
        var sha = RunGit(repo, "rev-parse develop").Out.Trim();
        var service = BuildService(repo, out var project, out var log);
        var jobs = Enumerable.Range(0, 180).Select(index =>
        {
            var job = Job($"poll-{index}", $"AGT-{index}", project, repo, log,
                commits: [Commit(sha)]);
            ReviewSubjectStore.Write(job.FolderPath, new ReviewSubjectRecord
            {
                TaskKey = job.Key!, RunAttemptId = "poll-run",
                AttemptChainId = "poll-chain", ResultSha = sha,
            });
            return job;
        }).ToArray();

        Task Poll()
        {
            var lookup = service.BuildLookup(jobs);
            Assert.Equal(jobs.Length, lookup.Count);
            Assert.All(lookup.Values, status => Assert.Equal(IntegrationStatuses.Integrated, status.Status));
            return Task.CompletedTask;
        }

        await PollCost.MeasureAsync(_output, "integration-lookup-first", Poll);
        var second = await PollCost.MeasureAsync(_output, "integration-lookup-second", Poll);
        Assert.Equal((0, 0), second);

        ReviewSubjectStore.Write(jobs[0].FolderPath, new ReviewSubjectRecord
        {
            TaskKey = jobs[0].Key!, RunAttemptId = "replacement",
            AttemptChainId = "poll-chain", ResultSha = sha,
        });
        var changed = await PollCost.MeasureAsync(_output, "integration-lookup-after-card-change", Poll);
        Assert.Equal((0, 1), changed);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Unchanged_integration_acceptance_projection_poll()
    {
        var repo = SeedDevelopMainRepo();
        var sha = RunGit(repo, "rev-parse develop").Out.Trim();
        var service = BuildService(repo, out var project, out var log);
        var jobs = Enumerable.Range(0, 18).Select(index =>
            Job($"acceptance-poll-{index}", $"AGT-{index}", project, repo, log, commits: [Commit(sha)])
                with { State = TaskStates.HumanReview }).ToArray();

        Task Poll()
        {
            var lookup = service.BuildProjectionLookup(jobs);
            Assert.Equal(jobs.Length, lookup.Count);
            Assert.All(lookup.Values, status =>
            {
                Assert.Equal(IntegrationStatuses.Integrated, status.Status);
                Assert.Equal(sha, status.Verification?.UncoveredPublication);
            });
            return Task.CompletedTask;
        }

        await PollCost.MeasureAsync(_output, "integration-acceptance-projection-first", Poll);
        var second = await PollCost.MeasureAsync(_output, "integration-acceptance-projection-second", Poll);
        Assert.Equal((0, 0), second);
    }

    [Fact]
    public void VerificationRecordMemo_ReusesUnchangedCardAndRefreshesOneWrite()
    {
        var repo = SeedDevelopMainRepo();
        var service = BuildService(repo, out _, out _);
        var first = Path.Combine(_tempDir, "verification-a");
        var second = Path.Combine(_tempDir, "verification-b");
        Directory.CreateDirectory(first);
        Directory.CreateDirectory(second);
        Assert.Null(service.ReadVerificationRecord(first));
        Assert.Null(service.ReadVerificationRecord(second));

        IntegrationVerificationStore.Write(first, new IntegrationVerificationRecord
        {
            State = IntegrationVerificationStates.Verified,
            Sha = new string('a', 40),
        });
        var changed = Assert.IsType<IntegrationVerificationRecord>(service.ReadVerificationRecord(first));
        Assert.Equal(IntegrationVerificationStates.Verified, changed.State);
        Assert.Same(changed, service.ReadVerificationRecord(first));
        Assert.Null(service.ReadVerificationRecord(second));

        // Bypass the store and watcher to exercise the bounded repair path.
        File.WriteAllText(IntegrationVerificationStore.PathFor(second),
            JsonSerializer.Serialize(new IntegrationVerificationRecord
            {
                State = IntegrationVerificationStates.Unverified,
                Reason = "missed write",
            }));
        var old = SidecarFileGeneration.Observe(IntegrationVerificationStore.PathFor(second)).Version;
        for (var i = 0; i < 1024
             && SidecarFileGeneration.Observe(IntegrationVerificationStore.PathFor(second)).Version == old; i++)
            SidecarFileGeneration.Repair();
        Assert.NotEqual(old, SidecarFileGeneration.Observe(IntegrationVerificationStore.PathFor(second)).Version);
        Assert.Equal("missed write", service.ReadVerificationRecord(second)?.Reason);
    }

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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "MachineBound")]
    public void BuildLookup_ManyCards_ReadsOriginOncePerRepository(bool hasOrigin)
    {
        var repo = SeedDevelopMainRepo();
        if (hasOrigin)
            Assert.Equal(0, RunGit(repo, "remote add origin https://example.invalid/shared.git").Code);
        var anchor = RunGit(repo, "rev-parse develop").Out.Trim();
        var service = BuildService(repo, out var project, out var log);
        var jobs = Enumerable.Range(0, 180)
            .Select(index => Job("origin-batch-" + index, "AGT-" + index, project, repo, log,
                commits: [Commit(anchor)]))
            .ToArray();

        // Prime ancestry/root caches and the origin store. Another unchanged
        // projection then needs no spawn at all (AGT-3083): the stored origin
        // stays valid while Git's contributing config files are unchanged.
        service.BuildLookup([jobs[0]]);
        using var telemetry = GitProcessTelemetry.BeginRequest(
            "origin-batch-regression", NullLogger.Instance, includeNested: true);
        var lookup = service.BuildLookup(jobs);

        Assert.Equal(jobs.Length, lookup.Count);
        Assert.All(lookup.Values, status => Assert.Equal(IntegrationStatuses.Integrated, status.Status));
        Assert.Equal(0, GitProcessTelemetry.CurrentTally()!.Value.Spawns);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public void BuildLookup_NextProjectionObservesOriginAddChangeAndRemoval()
    {
        var repo = SeedDevelopMainRepo();
        var anchor = RunGit(repo, "rev-parse develop").Out.Trim();
        var service = BuildService(repo, out var project, out var log);
        var job = Job("origin-change", "AGT-ORIGIN", project, repo, log, commits: [Commit(anchor)]);
        string ProjectedRepository() => Assert.Single(service.BuildLookup([job])[job.TaskKey].Repositories).Repository;

        Assert.Equal("repository", ProjectedRepository());
        Assert.Equal(0, RunGit(repo, "remote add origin https://example.invalid/first.git").Code);
        Assert.Equal("first", ProjectedRepository());
        Assert.Equal(0, RunGit(repo, "remote set-url origin https://example.invalid/other.git").Code);
        Assert.Equal("other", ProjectedRepository());
        Assert.Equal(0, RunGit(repo, "remote remove origin").Code);
        Assert.Equal("repository", ProjectedRepository());
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public void BuildLookup_NextProjectionObservesIncludedOriginConfiguration()
    {
        var repo = SeedDevelopMainRepo();
        var included = Path.Combine(_tempDir, "included-origin.config");
        File.WriteAllText(included, "[remote \"origin\"]\n\turl = https://example.invalid/first.git\n");
        Assert.Equal(0, RunGit(repo, $"config include.path \"{included}\"").Code);
        var anchor = RunGit(repo, "rev-parse develop").Out.Trim();
        var service = BuildService(repo, out var project, out var log);
        var job = Job("included-origin", "AGT-INCLUDE", project, repo, log, commits: [Commit(anchor)]);
        string ProjectedRepository() => Assert.Single(service.BuildLookup([job])[job.TaskKey].Repositories).Repository;

        Assert.Equal("first", ProjectedRepository());
        // The repository config and refs do not change. A cache based only on
        // their timestamps would miss this external Git configuration update.
        File.WriteAllText(included, "[remote \"origin\"]\n\turl = https://example.invalid/other.git\n");
        Assert.Equal("other", ProjectedRepository());
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public void OriginStore_TwoLookups_CaptureTheConfigOnce()
    {
        var repo = SeedDevelopMainRepo();
        Assert.Equal(0, RunGit(repo, "remote add origin https://example.invalid/first.git").Code);
        var anchor = RunGit(repo, "rev-parse develop").Out.Trim();
        var (store, captures) = CountingOriginStore();
        var service = BuildService(repo, out var project, out var log, originStore: store);
        var job = Job("origin-store", "AGT-STORE", project, repo, log, commits: [Commit(anchor)]);

        Assert.Equal("first", Assert.Single(service.BuildLookup([job])[job.TaskKey].Repositories).Repository);
        Assert.Equal("first", Assert.Single(service.BuildLookup([job])[job.TaskKey].Repositories).Repository);

        Assert.Equal(1, captures());
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public void OriginStore_ChangedOrigin_CapturesExactlyOnceMoreAndReadsTheNewOrigin()
    {
        var repo = SeedDevelopMainRepo();
        Assert.Equal(0, RunGit(repo, "remote add origin https://example.invalid/first.git").Code);
        var anchor = RunGit(repo, "rev-parse develop").Out.Trim();
        var (store, captures) = CountingOriginStore();
        var service = BuildService(repo, out var project, out var log, originStore: store);
        var job = Job("origin-store-change", "AGT-STORE-CHANGE", project, repo, log, commits: [Commit(anchor)]);
        string ProjectedRepository() => Assert.Single(service.BuildLookup([job])[job.TaskKey].Repositories).Repository;

        Assert.Equal("first", ProjectedRepository());
        Assert.Equal(0, RunGit(repo, "remote set-url origin https://example.invalid/other.git").Code);
        Assert.Equal("other", ProjectedRepository());
        Assert.Equal("other", ProjectedRepository());

        Assert.Equal(2, captures());
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public void OriginStore_SeededFromAnIndexCapture_NeedsNoCaptureInsideTheLookup()
    {
        var repo = SeedDevelopMainRepo();
        Assert.Equal(0, RunGit(repo, "remote add origin https://example.invalid/indexed.git").Code);
        var anchor = RunGit(repo, "rev-parse develop").Out.Trim();
        var (store, captures) = CountingOriginStore();
        var service = BuildService(repo, out var project, out var log, originStore: store);
        // What GitStateIndexService publishes from its own index run or sweep.
        store.Publish(repo, GitConfigSignature.Capture(repo));
        var job = Job("origin-store-indexed", "AGT-STORE-INDEXED", project, repo, log, commits: [Commit(anchor)]);

        Assert.Equal("indexed", Assert.Single(service.BuildLookup([job])[job.TaskKey].Repositories).Repository);
        Assert.Equal(0, captures());
    }

    [Fact]
    public void OriginStore_FailedCapture_ReadsNullAndIsNotStored()
    {
        var calls = 0;
        var store = new GitOriginStore(_ =>
        {
            Interlocked.Increment(ref calls);
            throw new IOException("repository-config-unavailable");
        });
        var root = Path.Combine(_tempDir, "missing-repository");

        Assert.Null(store.ReadOrigin(root));
        Assert.Null(store.ReadOrigin(root));
        Assert.Equal(2, Volatile.Read(ref calls));
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public void OriginStore_MissingOrigin_IsStoredLikeAnyOtherCapture()
    {
        var repo = SeedDevelopMainRepo();
        var (store, captures) = CountingOriginStore();

        Assert.Null(store.ReadOrigin(repo));
        Assert.Null(store.ReadOrigin(repo));
        Assert.Equal(1, captures());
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

    // --- helpers -----------------------------------------------------------

    private static (GitOriginStore Store, Func<int> Captures) CountingOriginStore()
    {
        var captures = 0;
        var store = new GitOriginStore(root =>
        {
            Interlocked.Increment(ref captures);
            return GitConfigSignature.Capture(root);
        });
        return (store, () => Volatile.Read(ref captures));
    }

    private TaskIntegrationStatusService BuildService(string repo, out string projectName,
        out PipelineExecutionLog log, Func<string, string?>? readOriginUrl = null,
        GitOriginStore? originStore = null)
    {
        projectName = "Fixture";
        var config = ConfigFor(repo, projectName);
        var summary = new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config);
        var scanner = new TaskScannerService(config, NullLogger<TaskScannerService>.Instance, summary);
        var git = new GitService(NullLogger<GitService>.Instance, scanner, config);
        var settings = new ProjectSettingsService(NullLogger<ProjectSettingsService>.Instance, config);
        settings.SetIntegrationBranch(projectName, "develop");
        log = new PipelineExecutionLog(TokenTestServices.Pricing(), NullLogger<PipelineExecutionLog>.Instance);
        return new TaskIntegrationStatusService(
            git, settings, log, NullLogger<TaskIntegrationStatusService>.Instance,
            NewClock(), readOriginUrl: readOriginUrl, originStore: originStore);
    }

    private (TaskIntegrationStatusService Service, string Project, PipelineExecutionLog Log)
        BuildMultiRepositoryService(string studio, string runner)
    {
        const string projectName = "Agent Studio";
        var taskRepository = Path.Combine(_tempDir, "task-store-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(Path.Combine(taskRepository, ".metadata"));
        var projects = new ProjectsFile
        {
            NextProjectIdSeq = 3,
            Projects =
            [
                new ProjectRecord
                {
                    Id = "PROJ-001", DisplayName = projectName, ShortCode = "AGT",
                    WorkspaceId = DefaultWorkspace.Id, StorageLocation = Path.Combine(taskRepository, "studio"),
                    RepositoryPath = studio,
                    Urls = [new ProjectUrlRecord { Id = "repo", Label = "Repository", Url = "https://github.com/example/agent-studio.git" }],
                },
                new ProjectRecord
                {
                    Id = "PROJ-002", DisplayName = "Runner", ShortCode = "RUN",
                    WorkspaceId = DefaultWorkspace.Id, StorageLocation = Path.Combine(taskRepository, "runner"),
                    RepositoryPath = runner,
                    Urls = [new ProjectUrlRecord { Id = "repo", Label = "Repository", Url = "https://github.com/example/runner.git" }],
                },
            ],
        };
        File.WriteAllText(
            Path.Combine(taskRepository, ".metadata", "projects.json"),
            JsonSerializer.Serialize(projects));
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskRepository"] = taskRepository,
            ["WatchPaths:0:Name"] = projectName,
            ["WatchPaths:0:RootPath"] = studio,
            ["WatchPaths:0:RepositoryPath"] = studio,
            ["WatchPaths:0:Path"] = Path.Combine(studio, ".orchestrator", "jobs"),
        }).Build();
        var summary = new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config);
        var scanner = new TaskScannerService(config, NullLogger<TaskScannerService>.Instance, summary);
        var git = new GitService(NullLogger<GitService>.Instance, scanner, config);
        var settings = new ProjectSettingsService(NullLogger<ProjectSettingsService>.Instance, config);
        settings.SetIntegrationBranch(projectName, "develop");
        settings.SetIntegrationBranch("Runner", "main");
        var log = new PipelineExecutionLog(TokenTestServices.Pricing(), NullLogger<PipelineExecutionLog>.Instance);
        var registry = new ProjectRegistry(config, NullLogger<ProjectRegistry>.Instance);
        return (new TaskIntegrationStatusService(
            git, settings, log, NullLogger<TaskIntegrationStatusService>.Instance, registry), projectName, log);
    }

    private static IConfiguration ConfigFor(string repo, string projectName)
        => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["WatchPaths:0:Name"] = projectName,
            ["WatchPaths:0:RootPath"] = repo,
            ["WatchPaths:0:RepositoryPath"] = repo,
            ["WatchPaths:0:Path"] = Path.Combine(repo, ".orchestrator", "jobs"),
        }).Build();

    private static IConfiguration EmptyConfig()
        => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>()).Build();

    // Built once per test process; each test starts from a copy (AGT-3419).
    private string SeedDevelopMainRepo(string? directoryName = null)
    {
        var repo = Path.Combine(_tempDir, directoryName ?? "repo-" + Guid.NewGuid().ToString("N")[..8]);
        GitRepositoryTemplate.CopyTo("task-integration-status:develop-main:v1", repo, SeedDevelopMainInto);
        return repo;
    }

    private static void SeedDevelopMainInto(string repo)
    {
        RunGit(repo, "init -q -b main");
        RunGit(repo, "config user.email test@example.com");
        RunGit(repo, "config user.name test");
        File.WriteAllText(Path.Combine(repo, "README.md"), "seed");
        RunGit(repo, "add -A");
        RunGit(repo, "commit -q -m seed");
        RunGit(repo, "checkout -q -b develop");
        RunGit(repo, "checkout -q main");
    }

    /// <summary>
    /// AGT-2849: the publication boundary. A merge that only the local develop
    /// can see is not an integration - a restart or a gate rollback can still
    /// take it away, and no other machine can see it at all. The verdict is
    /// <c>merged-locally</c> until origin/develop can reach it.
    /// </summary>
    [Fact]
    public void BuildLookup_MergedIntoLocalDevelopButNotPushed_IsMergedLocally()
    {
        var repo = SeedPublishedDevelopRepo(out _);
        RunGit(repo, "checkout -q develop");
        RunGit(repo, "checkout -q -b task/local");
        File.WriteAllText(Path.Combine(repo, "local.txt"), "delivery");
        Commit(repo, "feat: local delivery");
        var anchor = RunGit(repo, "rev-parse task/local").Out.Trim();
        RunGit(repo, "checkout -q develop");
        RunGit(repo, "merge --no-ff --no-edit task/local");

        var svc = BuildService(repo, out var project, out var log);
        var job = Job("local", "AGT-2849", project, repo, log, commits: new[] { Commit(anchor) });

        var status = svc.BuildLookup(new[] { job })[job.TaskKey];

        Assert.Equal(IntegrationStatuses.MergedLocally, status.Status);
        Assert.Null(status.Sha);
        Assert.Contains("locally only", status.Detail);
        Assert.Contains("origin/develop", status.Detail);
        Assert.Contains(anchor[..7], status.Detail);
        // The card must count as work that still has to land.
        Assert.True(IntegrationStatuses.IsNotIntegrated(status.Status));
    }

    [Fact]
    public void BuildLookup_AfterThePushToOrigin_TheSameDeliveryIsIntegrated()
    {
        var repo = SeedPublishedDevelopRepo(out _);
        RunGit(repo, "checkout -q develop");
        RunGit(repo, "checkout -q -b task/pushed");
        File.WriteAllText(Path.Combine(repo, "pushed.txt"), "delivery");
        Commit(repo, "feat: pushed delivery");
        var anchor = RunGit(repo, "rev-parse task/pushed").Out.Trim();
        RunGit(repo, "checkout -q develop");
        RunGit(repo, "merge --no-ff --no-edit task/pushed");
        RunGit(repo, "push -q origin develop");
        RunGit(repo, "fetch -q origin");

        var svc = BuildService(repo, out var project, out var log);
        var job = Job("pushed", "AGT-2849", project, repo, log, commits: new[] { Commit(anchor) });

        var status = svc.BuildLookup(new[] { job })[job.TaskKey];

        Assert.Equal(IntegrationStatuses.Integrated, status.Status);
        Assert.Equal(anchor[..7], status.Sha);
        Assert.Equal("anchor-ancestor", status.Detail);
    }

    /// <summary>
    /// A repository without an origin mirror of the branch IS its own
    /// publication: there is no remote that could be ahead, so the local graph
    /// stays authoritative and the verdict must not degrade to local-only.
    /// </summary>
    [Fact]
    public void BuildLookup_RepositoryWithoutAnOriginMirror_StaysIntegrated()
    {
        var repo = SeedDevelopMainRepo();
        RunGit(repo, "checkout -q develop");
        RunGit(repo, "checkout -q -b task/no-origin");
        File.WriteAllText(Path.Combine(repo, "no-origin.txt"), "delivery");
        Commit(repo, "feat: delivery without a remote");
        var anchor = RunGit(repo, "rev-parse task/no-origin").Out.Trim();
        RunGit(repo, "checkout -q develop");
        RunGit(repo, "merge --no-ff --no-edit task/no-origin");

        var svc = BuildService(repo, out var project, out var log);
        var job = Job("no-origin", "AGT-2849", project, repo, log, commits: new[] { Commit(anchor) });

        var status = svc.BuildLookup(new[] { job })[job.TaskKey];

        Assert.Equal(IntegrationStatuses.Integrated, status.Status);
    }

    /// <summary>A develop that exists on a real origin, exactly as a managed project has it.</summary>
    private string SeedPublishedDevelopRepo(out string origin)
    {
        var repo = Path.Combine(_tempDir, "repo-" + Guid.NewGuid().ToString("N")[..8]);
        origin = repo + "-origin.git";
        GitRepositoryTemplate.CopyTo("task-integration-status:published-develop:v1", root =>
        {
            var seed = Path.Combine(root, "repo");
            var bare = Path.Combine(root, "origin.git");
            Directory.CreateDirectory(seed);
            SeedDevelopMainInto(seed);
            RunGit(root, $"init -q --bare -b develop \"{bare}\"");
            RunGit(seed, $"remote add origin \"{bare}\"");
            RunGit(seed, "push -q origin develop");
            RunGit(seed, "fetch -q origin");
        }, ("repo", repo), ("origin.git", origin));
        return repo;
    }

    private static TaskProvenance Prov(string branch, string? merge = null, string? tip = null)
        => new()
        {
            Branch = branch,
            Merge = merge is null ? null : new TaskProvenanceMerge { MergeCommit = merge },
            Transitions = tip is null
                ? []
                : [new TaskProvenanceTransition { Lane = TaskStates.Completed, BranchTip = tip }],
        };

    private static TaskCommitInfo Commit(string sha)
        => new() { Sha = sha, ShortSha = sha.Length > 7 ? sha[..7] : sha, Message = "commit " + sha };

    private TaskInfo Job(
        string id,
        string key,
        string project,
        string repo,
        PipelineExecutionLog log,
        TaskProvenance? prov = null,
        TaskCommitInfo[]? commits = null)
    {
        // Give the card a real on-disk folder so the pipeline-execution.json read
        // path works for the conflict-skipped classification.
        var folder = Path.Combine(_tempDir, "jobs", id);
        Directory.CreateDirectory(folder);
        return new TaskInfo
        {
            Id = id,
            Key = key,
            TaskKey = repo + "::" + id,
            State = TaskStates.Completed,
            ProjectName = project,
            WatchPath = repo,
            FolderPath = folder,
            Provenance = prov,
            Commits = (commits ?? Array.Empty<TaskCommitInfo>()).ToList(),
        };
    }

    private static (string Out, string Err, int Code) RunGit(string cwd, string args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "git",
            Arguments = args,
            WorkingDirectory = cwd,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using var p = Process.Start(psi)!;
        var so = p.StandardOutput.ReadToEnd();
        var se = p.StandardError.ReadToEnd();
        p.WaitForExit(15_000);
        return (so, se, p.ExitCode);
    }

    private static void Commit(string cwd, string message)
    {
        RunGit(cwd, "add -A");
        RunGit(cwd, $"commit -q -m \"{message}\"");
    }
}
