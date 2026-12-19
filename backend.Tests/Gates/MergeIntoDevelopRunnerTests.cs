using System.Diagnostics;
using System.Text.Json;
using AgentStudio.TestSupport;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// ASS-1721: the deferred, operator-triggered "Merge into Develop" post-step.
/// Drives <see cref="MergeIntoDevelopRunner"/> against a throwaway temp repo and
/// asserts it performs the real <c>task/&lt;id&gt; -&gt; develop</c> merge and
/// flips the deferred step in <c>pipeline-execution.json</c> from pending to its
/// outcome (passed / failed / skipped). A conflict is recorded as a visible
/// failure, not swallowed.
/// </summary>
public sealed partial class MergeIntoDevelopRunnerTests : IDisposable
{
    private readonly string _tempDir;

    public MergeIntoDevelopRunnerTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "merge-into-develop-" + Guid.NewGuid().ToString("N"));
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

    private (string Repo, string Remote) SeedDevelopWithOriginAndTask(string name, string taskBranch)
    {
        var (repo, remote) = SeedRepoWithOrigin(name);
        RunGit(repo, "checkout -q -b develop");
        RunGit(repo, "push -q -u origin develop");
        RunGit(repo, $"checkout -q -b {taskBranch}");
        File.WriteAllText(Path.Combine(repo, "task.txt"), "task work");
        Commit(repo, "feat: task work");
        RunGit(repo, "checkout -q develop");
        return (repo, remote);
    }

    private sealed class CollectingLogger<T>(List<(LogLevel Level, string Message)> entries) : ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (entries) entries.Add((logLevel, formatter(state, exception)));
        }
    }

    private (GitService Git, PipelineExecutionLog Log, ProjectSettingsService Settings) BuildWithSettings(
        string repo,
        ILogger<GitService>? gitLogger = null)
    {
        var (git, log) = Build(repo, gitLogger);
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["WatchPaths:0:Name"] = "Fixture",
                ["WatchPaths:0:RootPath"] = repo,
                ["WatchPaths:0:RepositoryPath"] = repo,
                // Keep project-settings.json inside the throwaway temp dir.
                ["TaskRepository"] = Path.Combine(_tempDir, "settings-store"),
            })
            .Build();
        var settings = new ProjectSettingsService(NullLogger<ProjectSettingsService>.Instance, config);
        return (git, log, settings);
    }

    private (string Repo, string Remote) SeedRepoWithOrigin(string name)
    {
        var repo = Path.Combine(_tempDir, name);
        var remote = Path.Combine(_tempDir, name + "-origin.git");
        GitRepositoryTemplate.CopyTo("merge-into-develop:seed-with-origin:v2", root =>
        {
            var seed = Path.Combine(root, "repo");
            var origin = Path.Combine(root, "origin.git");
            SeedInto(seed);
            RunGit(root, $"init --bare -q --initial-branch=main \"{origin}\"");
            // A push ends without the receiving side's gc --auto child (AGT-3567).
            RunGit(root, $"--git-dir=\"{origin}\" config receive.autoGc false");
            RunGit(seed, $"remote add origin \"{origin}\"");
            RunGit(seed, "push -q -u origin main");
        }, ("repo", repo), ("origin.git", remote));
        return (repo, remote);
    }

    private static string RemoteSha(string remote, string branch)
    {
        // The remote is a bare repo; relax safe.bareRepository per-invocation so
        // the ref read works on hosts where it is set to "explicit".
        var (o, _, code) = RunGit(remote, $"-c safe.bareRepository=all rev-parse refs/heads/{branch}");
        return code == 0 ? o.Trim() : string.Empty;
    }

    private string BeginRun(PipelineExecutionLog log, string repo, string jobId)
    {
        // The job folder lives OUTSIDE the repo working tree (as in production,
        // where the tasks workspace is separate from the code checkout); writing
        // pipeline-execution.json inside the repo would otherwise make the tree
        // look dirty and the merge precondition would refuse.
        var jobFolder = Path.Combine(_tempDir, "jobs", jobId);
        Directory.CreateDirectory(jobFolder);
        // Pre-populate the run so the deferred merge step sits in it as pending,
        // exactly as it would after a real run recorded the pipeline.
        log.Begin(jobFolder, PipelineCatalogue.Standard, "Fixture", jobId);
        return jobFolder;
    }

    private static PipelineStepExecution? ReadMergeStep(PipelineExecutionLog log, string jobFolder)
    {
        var record = log.Read(jobFolder);
        return record?.Steps.FirstOrDefault(s => s.StepId == PipelineCatalogue.MergeIntoDevelopStepId);
    }

    private (GitService Git, PipelineExecutionLog Log) Build(string repo, ILogger<GitService>? gitLogger = null)
    {
        var dict = new Dictionary<string, string?>
        {
            ["WatchPaths:0:Name"] = "Fixture",
            ["WatchPaths:0:RootPath"] = repo,
            ["WatchPaths:0:RepositoryPath"] = repo,
            ["WatchPaths:0:Path"] = Path.Combine(repo, ".orchestrator", "jobs"),
        };
        var config = new ConfigurationBuilder().AddInMemoryCollection(dict).Build();
        var summary = new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config);
        var scanner = new TaskScannerService(config, NullLogger<TaskScannerService>.Instance, summary);
        var git = new GitService(gitLogger ?? NullLogger<GitService>.Instance, scanner, config);
        var log = new PipelineExecutionLog(TokenTestServices.Pricing(), NullLogger<PipelineExecutionLog>.Instance);
        return (git, log);
    }

    private sealed class TimedOutGateTransport(string message) : IRemoteGateTransport
    {
        public Task<BuildTestGateResult> RunAsync(BuildTestGateRequest request,
            IReadOnlyList<string>? changedFiles, BuildProfile? profile,
            PostStepMode mode, TimeSpan timeout, CancellationToken ct)
            => Task.FromException<BuildTestGateResult>(new TimeoutException(message));
    }

    private sealed class CapturingBuildTestGateRunner : IBuildTestGateRunner
    {
        private readonly BuildTestGateResult _result;
        private readonly Action? _duringRun;

        public CapturingBuildTestGateRunner(
            BuildTestGateResult result,
            Action? duringRun = null)
        {
            _result = result;
            _duringRun = duringRun;
        }

        public int Invocations { get; private set; }
        public BuildTestGateRequest? Request { get; private set; }
        public IReadOnlyList<string>? ChangedFiles { get; private set; }
        public TimeSpan? Timeout { get; private set; }

        public Task<BuildTestGateResult> RunAsync(
            BuildTestGateRequest request,
            IReadOnlyList<string>? changedFiles,
            BuildProfile? profile,
            PostStepMode mode,
            TimeSpan timeout,
            CancellationToken ct)
        {
            Invocations++;
            Request = request;
            ChangedFiles = changedFiles;
            Timeout = timeout;
            _duringRun?.Invoke();
            return Task.FromResult(_result with
            {
                ExpectedSha = request.ExpectedSha,
                TestedSha = request.ExpectedSha,
            });
        }
    }

    // Built once per test process; each test starts from a copy (AGT-3419).
    private string SeedRepo(string name)
    {
        var repo = Path.Combine(_tempDir, name);
        GitRepositoryTemplate.CopyTo("merge-into-develop:seed:v2", repo, SeedInto);
        return repo;
    }

    private static void SeedInto(string repo)
    {
        Directory.CreateDirectory(repo);
        RunGit(repo, "init -q -b main");
        RunGit(repo, "config user.email test@example.com");
        RunGit(repo, "config user.name test");
        // Commit, merge and fetch in these repositories, the product's included,
        // start no automatic maintenance child (AGT-3567: one per call).
        RunGit(repo, "config maintenance.auto false");
        File.WriteAllText(Path.Combine(repo, "README.md"), "seed");
        RunGit(repo, "add -A");
        RunGit(repo, "commit -q -m seed");
    }

    private static void Commit(string cwd, string message)
    {
        RunGit(cwd, "add -A");
        RunGit(cwd, $"commit -q -m \"{message}\"");
    }

    /// <summary>
    /// AGT-3103: rewinds the published <paramref name="branch"/> (a repository
    /// without origin publishes its local branch) to <paramref name="published"/>
    /// and leaves the merged history on the Studio lane only, as a gated merge
    /// still awaiting its push. Such a delivery is not a no-op integration.
    /// </summary>
    private static void KeepOnUnpublishedLane(string repo, string branch, string published)
    {
        var tip = RunGit(repo, $"rev-parse refs/heads/{branch}").Out.Trim();
        RunGit(repo, $"update-ref {LaneRef(branch)} {tip}");
        RunGit(repo, "checkout -q --detach");
        RunGit(repo, $"update-ref refs/heads/{branch} {published}");
        RunGit(repo, $"checkout -q {branch}");
    }

    /// <summary>AGT-2996: the Studio-owned integration lane ref name for a branch.</summary>
    private static string LaneRef(string branch) => GitService.IntegrationLaneRef(branch);

    private static string Lane(string repo, string branch) =>
        RunGit(repo, $"rev-parse {LaneRef(branch)}").Out.Trim();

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
            CreateNoWindow = true
        };
        using var p = Process.Start(psi)!;
        var so = p.StandardOutput.ReadToEnd();
        var se = p.StandardError.ReadToEnd();
        p.WaitForExit(15_000);
        return (so, se, p.ExitCode);
    }
}
