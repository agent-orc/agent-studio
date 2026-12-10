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
}
