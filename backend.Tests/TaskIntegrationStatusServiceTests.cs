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
public sealed partial class TaskIntegrationStatusServiceTests : IDisposable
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
