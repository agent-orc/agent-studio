using System.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

using Xunit;

namespace AgentStudio.Tests;

public sealed class WorkspaceArtifactCommitServiceTests : IDisposable
{
    private readonly string _root;
    private readonly WorkspaceArtifactCommitService _service;

    public WorkspaceArtifactCommitServiceTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "atp-workspace-artifacts-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        RunGit(_root, "init", "-q", "-b", "main");
        RunGit(_root, "config", "user.name", "test");
        RunGit(_root, "config", "user.email", "test@example.com");
        File.WriteAllText(Path.Combine(_root, "README.md"), "seed\n");
        RunGit(_root, "add", "README.md");
        RunGit(_root, "commit", "-q", "-m", "seed");

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["TaskRepository"] = _root })
            .Build();
        _service = new WorkspaceArtifactCommitService(
            config,
            NullLogger<WorkspaceArtifactCommitService>.Instance);
    }

    public void Dispose()
    {
        try
        {
            foreach (var f in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
            {
                try { File.SetAttributes(f, FileAttributes.Normal); } catch { }
            }
            Directory.Delete(_root, recursive: true);
        }
        catch { /* best-effort */ }
    }

    [Fact]
    public void RunBoundaryCommit_StagesOnlyTheJobFolder()
    {
        var job = JobFolder("ASS-1");
        Directory.CreateDirectory(Path.Combine(job, "logs"));
        File.WriteAllText(Path.Combine(job, "code-review.md"), "review\n");
        File.WriteAllText(Path.Combine(job, "pipeline-execution.json"), PipelineJson("aspect-code-quality", "Warn"));
        File.WriteAllText(Path.Combine(job, "logs", "session-events.jsonl"), "{}\n");

        var foreign = JobFolder("ASS-2");
        Directory.CreateDirectory(foreign);
        File.WriteAllText(Path.Combine(foreign, "status.md"), "foreign\n");
        RunGit(_root, "add", Relative(Path.Combine(foreign, "status.md")));

        var result = _service.TryCommitRunBoundary(
            _root,
            "ASS-1",
            beforeMoveFolderPath: null,
            afterMoveFolderPath: job,
            ReviewDecisionKind.Reissue);

        Assert.True(result.Success, result.Error);
        Assert.True(result.DidCommit);
        Assert.Equal(1, result.RunIndex);
        Assert.Equal("aspect-code-quality=warn", result.Steps);

        var committed = RunGitCapture(_root, "show", "--name-only", "--pretty=format:", "HEAD")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();
        Assert.Contains(Relative(Path.Combine(job, "code-review.md")), committed);
        Assert.Contains(Relative(Path.Combine(job, "pipeline-execution.json")), committed);
        Assert.DoesNotContain(Relative(Path.Combine(foreign, "status.md")), committed);

        var status = RunGitCapture(_root, "status", "--porcelain=v1");
        Assert.Contains("ASS-2/status.md", status.Replace('\\', '/'));

        var message = RunGitCapture(_root, "log", "-1", "--format=%B");
        Assert.Contains("Run-Index: 1", message);
        Assert.Contains("Verdict: reissue", message);
        Assert.Contains("Steps: aspect-code-quality=warn", message);
    }

    [Fact]
    public void JobCommits_LeaveTheLogsFolderOnDisk()
    {
        var job = JobFolder("ASS-LOGS");
        Directory.CreateDirectory(Path.Combine(job, "logs", "nested"));
        File.WriteAllText(Path.Combine(job, "status.md"), "status\n");
        File.WriteAllText(Path.Combine(job, "logs", "cli-output.log"), "raw output\n");
        File.WriteAllText(Path.Combine(job, "logs", "nested", "events.jsonl"), "{}\n");

        var first = _service.TryCommitRunBoundary(_root, "ASS-LOGS", null, job, ReviewDecisionKind.Reissue);
        File.AppendAllText(Path.Combine(job, "logs", "cli-output.log"), "more output\n");
        var logsOnly = _service.TryCommitArtifactUpload(_root, "ASS-LOGS", job, ["logs/cli-output.log"]);

        Assert.True(first.DidCommit, first.Error);
        Assert.Equal((true, false, "nothing-to-commit"), (logsOnly.Success, logsOnly.DidCommit, logsOnly.Error));
        Assert.Contains("status.md", RunGitCapture(_root, "show", "--name-only", "--format=", "HEAD"));
        Assert.Empty(RunGitCapture(_root, "ls-files", "--", Relative(Path.Combine(job, "logs"))));
        Assert.True(File.Exists(Path.Combine(job, "logs", "nested", "events.jsonl")));
    }

    [Fact]
    public void RunBoundaryCommit_TwoRunsProduceTwoFollowHistoryEntries()
    {
        var job = JobFolder("ASS-7");
        Directory.CreateDirectory(Path.Combine(job, "logs"));
        var codeReview = Path.Combine(job, "code-review.md");
        var sessions = Path.Combine(job, "logs", "session-events.jsonl");

        File.WriteAllText(codeReview, "run 1 review\n");
        File.WriteAllText(sessions, "{}\n");
        File.WriteAllText(Path.Combine(job, "pipeline-execution.json"), PipelineJson("aspect-code-quality", "Warn"));
        var first = _service.TryCommitRunBoundary(_root, "ASS-7", null, job, ReviewDecisionKind.Reissue);
        Assert.True(first.Success, first.Error);
        Assert.True(first.DidCommit);

        File.WriteAllText(codeReview, "run 2 review\n");
        File.AppendAllText(sessions, "{}\n");
        File.WriteAllText(Path.Combine(job, "pipeline-execution.json"), PipelineJson("aspect-code-quality", "Pass"));
        var second = _service.TryCommitRunBoundary(_root, "ASS-7", job, job, ReviewDecisionKind.AcceptAsDone);
        Assert.True(second.Success, second.Error);
        Assert.True(second.DidCommit);

        var history = RunGitCapture(_root, "log", "--follow", "--format=%B%x00", "--", Relative(codeReview))
            .Split('\0', StringSplitOptions.RemoveEmptyEntries)
            .Where(m => m.Contains("Run-Index:", StringComparison.Ordinal))
            .ToList();
        Assert.Equal(2, history.Count);
        Assert.Contains(history, m => m.Contains("Run-Index: 1") && m.Contains("Verdict: reissue"));
        Assert.Contains(history, m => m.Contains("Run-Index: 2") && m.Contains("Verdict: accept"));
        Assert.Contains(history, m => m.Contains("Steps: aspect-code-quality=pass"));
    }

    [Fact]
    public void RunBoundaryCommit_UsesPipelineAttemptForRunIndex()
    {
        var job = JobFolder("ASS-8");
        Directory.CreateDirectory(Path.Combine(job, "logs"));
        File.WriteAllText(Path.Combine(job, "code-review.md"), "review\n");
        File.WriteAllText(Path.Combine(job, "pipeline-execution.json"), PipelineJson("aspect-code-quality", "Pass", attempt: 2));
        File.WriteAllText(Path.Combine(job, "logs", "session-events.jsonl"), "{}\n{}\n{}\n{}\n");

        var result = _service.TryCommitRunBoundary(
            _root,
            "ASS-8",
            beforeMoveFolderPath: null,
            afterMoveFolderPath: job,
            ReviewDecisionKind.AcceptAsDone);

        Assert.True(result.Success, result.Error);
        Assert.True(result.DidCommit);
        Assert.Equal(2, result.RunIndex);

        var message = RunGitCapture(_root, "log", "-1", "--format=%B");
        Assert.Contains("Run-Index: 2", message);
        Assert.Contains("Verdict: accept", message);
    }

    [Fact]
    public void RunBoundaryCommit_ParsesNumericPipelineStatusesForStepsTrailer()
    {
        var job = JobFolder("ASS-9");
        Directory.CreateDirectory(job);
        File.WriteAllText(Path.Combine(job, "pipeline-execution.json"), NumericPipelineJson());

        var result = _service.TryCommitRunBoundary(
            _root,
            "ASS-9",
            beforeMoveFolderPath: null,
            afterMoveFolderPath: job,
            ReviewDecisionKind.Reissue);

        Assert.True(result.Success, result.Error);
        Assert.True(result.DidCommit);
        Assert.Equal(
            "pre-loop-guard=passed,aspect-code-quality=warn,post-orchestrator-decision=skipped",
            result.Steps);

        var message = RunGitCapture(_root, "log", "-1", "--format=%B");
        Assert.Contains("Steps: pre-loop-guard=passed,aspect-code-quality=warn,post-orchestrator-decision=skipped", message);
    }

    [Fact]
    public void RunBoundaryCommit_EnqueuesEveryCommitForImmediatePush()
    {
        var queue = new WorkspaceArtifactPushQueue();
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["TaskRepository"] = _root })
            .Build();
        var service = new WorkspaceArtifactCommitService(
            config, NullLogger<WorkspaceArtifactCommitService>.Instance, queue);
        var job = JobFolder("ASS-PUSH");
        Directory.CreateDirectory(job);

        File.WriteAllText(Path.Combine(job, "status.md"), "one\n");
        Assert.True(service.TryCommitArtifactUpload(_root, "ASS-PUSH", job, ["status.md"]).DidCommit);
        File.AppendAllText(Path.Combine(job, "status.md"), "two\n");
        Assert.True(service.TryCommitArtifactUpload(_root, "ASS-PUSH", job, ["status.md"]).DidCommit);

        Assert.True(queue.Reader.TryRead(out var first));
        Assert.True(queue.Reader.TryRead(out var second));
        Assert.Equal("ASS-PUSH", first!.JobId);
        Assert.Equal("ASS-PUSH", second!.JobId);
    }

    [Fact]
    public async Task WorkspacePushWorker_FailureIsToleratedAfterBoundedRetries()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = _root,
                ["WorkspaceArtifacts:PushRetrySeconds"] = "0"
            })
            .Build();
        var store = new AgentStudio.Bus.AgentMessageBusStore();
        var bus = new AgentStudio.Bus.AgentMessageBusBridge(
            store, config, NullLogger<AgentStudio.Bus.AgentMessageBusBridge>.Instance);
        var worker = new WorkspaceArtifactPushWorker(
            new WorkspaceArtifactPushQueue(),
            NullLogger<WorkspaceArtifactPushWorker>.Instance,
            config,
            bus);

        var pushed = await worker.ProcessAsync(
            new WorkspaceArtifactPushRequest(_root, "ASS-OFFLINE"), default);

        Assert.False(pushed);
        var pushFailure = Assert.Single(store.Recent(_root, project: null, limit: 10));
        Assert.Equal("managed-repo-push-failed", pushFailure.Topic);
        Assert.Equal("error", pushFailure.Kind);
        Assert.Equal("ASS-OFFLINE", pushFailure.JobId);
    }

    [Fact]
    public async Task WorkspacePushWorker_PushesTheRequestedShaToTheRequestedBranch()
    {
        var firstSha = RunGitCapture(_root, "rev-parse", "HEAD").Trim();
        File.WriteAllText(Path.Combine(_root, "later.txt"), "later\n");
        RunGit(_root, "add", "later.txt");
        RunGit(_root, "commit", "-q", "-m", "later");
        var remote = Path.Combine(_root, "remote.git");
        RunGit(_root, "init", "-q", "--bare", remote);
        RunGit(_root, "remote", "add", "origin", remote);
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["WorkspaceArtifacts:PushRetrySeconds"] = "0",
            })
            .Build();
        var worker = new WorkspaceArtifactPushWorker(
            new WorkspaceArtifactPushQueue(),
            NullLogger<WorkspaceArtifactPushWorker>.Instance,
            config);

        var pushed = await worker.ProcessAsync(
            new WorkspaceArtifactPushRequest(
                _root,
                "service-mutation",
                TargetBranch: "develop",
                Sha: firstSha,
                Project: "Project"),
            default);

        Assert.True(pushed);
        Assert.Equal(
            firstSha,
            RunGitCapture(_root, $"--git-dir={remote}", "rev-parse", "refs/heads/develop").Trim());
    }

    [Fact]
    public async Task WorkspacePushWorker_UsesCatchUpBudgetAfterTimeout()
    {
        var pushTimeouts = new List<TimeSpan>();
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["WorkspaceArtifacts:PushRetrySeconds"] = "0",
                ["WorkspaceArtifacts:PushTimeoutSeconds"] = "3",
                ["WorkspaceArtifacts:CatchUpPushTimeoutSeconds"] = "120",
            })
            .Build();
        Task<WorkspaceArtifactPushWorker.PushGitResult> Run(
            string _, IReadOnlyList<string> args, TimeSpan timeout, CancellationToken __)
        {
            if (args[0] != "push")
                return Task.FromResult(new WorkspaceArtifactPushWorker.PushGitResult(0, "1", "", GitProcessFailureKind.None));
            pushTimeouts.Add(timeout);
            return Task.FromResult(pushTimeouts.Count == 1
                ? new WorkspaceArtifactPushWorker.PushGitResult(-1, "", "timed out", GitProcessFailureKind.TimedOut)
                : new WorkspaceArtifactPushWorker.PushGitResult(0, "", "", GitProcessFailureKind.None));
        }

        var worker = new WorkspaceArtifactPushWorker(
            new WorkspaceArtifactPushQueue(),
            NullLogger<WorkspaceArtifactPushWorker>.Instance,
            config,
            bus: null,
            advisories: null,
            time: TimeProvider.System,
            runGit: Run);

        Assert.True(await worker.ProcessAsync(new WorkspaceArtifactPushRequest(_root, "ASS-CATCHUP"), default));
        Assert.Equal([TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(120)], pushTimeouts);
    }

    [Fact]
    public void WorkspacePushWorker_SchedulesConfiguredRepositoryForStartupCatchUp()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["TaskRepository"] = _root })
            .Build();
        var worker = new WorkspaceArtifactPushWorker(
            new WorkspaceArtifactPushQueue(),
            NullLogger<WorkspaceArtifactPushWorker>.Instance,
            config);

        var request = Assert.IsType<WorkspaceArtifactPushRequest>(worker.StartupCatchUpRequest());
        Assert.Equal(Path.GetFullPath(_root), Path.GetFullPath(request.RepositoryRoot));
        Assert.Equal("workspace-startup-catch-up", request.JobId);
    }

    [Fact]
    public async Task WorkspacePushWorker_PersistsFinalAdvisoryWithAheadCount()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = _root,
                ["WorkspaceArtifacts:PushRetrySeconds"] = "0",
            })
            .Build();
        var advisories = new AgentStudio.Infrastructure.State.SupervisorAdvisoryStore();
        Task<WorkspaceArtifactPushWorker.PushGitResult> Run(
            string _, IReadOnlyList<string> args, TimeSpan __, CancellationToken ___)
        {
            if (args.Contains("--count"))
                return Task.FromResult(new WorkspaceArtifactPushWorker.PushGitResult(0, "73\n", "", GitProcessFailureKind.None));
            if (args.Contains("--disk-usage"))
                return Task.FromResult(new WorkspaceArtifactPushWorker.PushGitResult(0, "1024\n", "", GitProcessFailureKind.None));
            return Task.FromResult(new WorkspaceArtifactPushWorker.PushGitResult(1, "", "offline", GitProcessFailureKind.None));
        }
        var worker = new WorkspaceArtifactPushWorker(
            new WorkspaceArtifactPushQueue(),
            NullLogger<WorkspaceArtifactPushWorker>.Instance,
            config,
            bus: null,
            advisories: advisories,
            time: TimeProvider.System,
            runGit: Run);

        Assert.False(await worker.ProcessAsync(
            new WorkspaceArtifactPushRequest(_root, "ASS-ADVISORY", Project: "demo"), default));

        var advisory = Assert.Single(advisories.Snapshot(_root, "demo"));
        Assert.Equal("workspace-repository-push-failed", advisory.Topic);
        Assert.Contains(_root, advisory.Message);
        Assert.Contains("ahead: 73", advisory.Message);
    }

    [Fact]
    public async Task WorkspacePushWorker_DrainsSimulatedTwoThousandCommitBacklogWithOnePush()
    {
        var pushes = 0;
        var config = new ConfigurationBuilder().Build();
        Task<WorkspaceArtifactPushWorker.PushGitResult> Run(
            string _, IReadOnlyList<string> args, TimeSpan __, CancellationToken ___)
        {
            if (args.Contains("--count"))
                return Task.FromResult(new WorkspaceArtifactPushWorker.PushGitResult(0, "2000\n", "", GitProcessFailureKind.None));
            if (args.Contains("--disk-usage"))
                return Task.FromResult(new WorkspaceArtifactPushWorker.PushGitResult(0, "2147483648\n", "", GitProcessFailureKind.None));
            pushes++;
            return Task.FromResult(new WorkspaceArtifactPushWorker.PushGitResult(0, "", "", GitProcessFailureKind.None));
        }
        var worker = new WorkspaceArtifactPushWorker(
            new WorkspaceArtifactPushQueue(),
            NullLogger<WorkspaceArtifactPushWorker>.Instance,
            config,
            bus: null,
            advisories: null,
            time: TimeProvider.System,
            runGit: Run);

        Assert.True(await worker.ProcessAsync(new WorkspaceArtifactPushRequest(_root, "backlog"), default));
        Assert.Equal(1, pushes);
    }

    [Fact]
    public void ArtifactCommit_RefusesOversizedFileBeforeStaging()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = _root,
                ["WorkspaceArtifacts:MaximumFileBytes"] = (1024 * 1024).ToString(),
            })
            .Build();
        var service = new WorkspaceArtifactCommitService(
            config, NullLogger<WorkspaceArtifactCommitService>.Instance);
        var job = JobFolder("ASS-LARGE");
        Directory.CreateDirectory(job);
        File.WriteAllText(Path.Combine(job, "small.txt"), "evidence\n");
        using (var stream = File.Create(Path.Combine(job, "large.bin")))
            stream.SetLength(2 * 1024 * 1024);

        var result = service.TryCommitArtifactUpload(_root, "ASS-LARGE", job, ["small.txt", "large.bin"]);

        Assert.True(result.DidCommit, result.Error);
        Assert.Contains("small.txt", RunGitCapture(_root, "show", "--name-only", "--format=", "HEAD"));
        Assert.DoesNotContain("large.bin", RunGitCapture(_root, "show", "--name-only", "--format=", "HEAD"));
        Assert.Contains("large.bin", RunGitCapture(_root, "status", "--short"));
    }

    [Fact]
    public void RunBoundaryCommit_IgnoredLogsAndOversizedResults_DoNotFailTheAdd()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = _root,
                ["WorkspaceArtifacts:MaximumFileBytes"] = "1024",
            })
            .Build();
        var service = new WorkspaceArtifactCommitService(
            config, NullLogger<WorkspaceArtifactCommitService>.Instance);
        File.WriteAllText(Path.Combine(_root, ".gitignore"), "results/\nlogs/\n");
        var job = JobFolder("ASS-IGNORED");
        Directory.CreateDirectory(Path.Combine(job, "results"));
        Directory.CreateDirectory(Path.Combine(job, "logs"));
        File.WriteAllText(Path.Combine(job, "status.md"), "status\n");
        using (var stream = File.Create(Path.Combine(job, "results", "trace.zip"))) stream.SetLength(4096);
        File.WriteAllText(Path.Combine(job, "logs", "cli-output.log.1"), "rotated\n");

        var result = service.TryCommitRunBoundary(_root, "ASS-IGNORED", null, job, ReviewDecisionKind.Reissue);

        Assert.True(result.DidCommit, result.Error);
        var committed = RunGitCapture(_root, "show", "--name-only", "--format=", "HEAD");
        Assert.Contains("status.md", committed);
        Assert.DoesNotContain("trace.zip", committed);
        Assert.DoesNotContain("cli-output.log.1", committed);
    }

    [Fact]
    public void RunBoundaryCommit_IgnoredFolderWithTrackedChange_FailsAndUnstagesIt()
    {
        File.WriteAllText(Path.Combine(_root, ".gitignore"), "ASS-TRACKED-IGNORED/\n");
        var job = JobFolder("ASS-TRACKED-IGNORED");
        var results = Path.Combine(job, "results");
        Directory.CreateDirectory(results);
        var tracked = Path.Combine(results, "status.md");
        File.WriteAllText(tracked, "before\n");
        RunGit(_root, "add", "-f", Relative(tracked));
        RunGit(_root, "commit", "-m", "seed tracked report");
        File.WriteAllText(tracked, "after\n");
        File.WriteAllText(Path.Combine(results, "ignored.txt"), "ignored\n");

        var result = _service.TryCommitRunBoundary(_root, "ASS-TRACKED-IGNORED", null, job,
            ReviewDecisionKind.Reissue);

        Assert.False(result.DidCommit);
        Assert.NotNull(result.Error);
        Assert.Contains("tracked changes", result.Error);
        Assert.Empty(RunGitCapture(_root, "diff", "--cached", "--name-only"));
        Assert.Contains(Relative(tracked), RunGitCapture(_root, "diff", "--name-only"));
    }

    [Fact]
    public void Ignored_path_notice_is_once_per_set_across_flushes()
    {
        var logger = new RefusalLogger();
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["TaskRepository"] = _root })
            .Build();
        var service = new WorkspaceArtifactCommitService(config, logger);
        File.WriteAllText(Path.Combine(_root, ".gitignore"), "logs/\nresults/\n");
        var job = JobFolder("ASS-NOTICES");
        Directory.CreateDirectory(Path.Combine(job, "logs"));
        Directory.CreateDirectory(Path.Combine(job, "results"));
        File.WriteAllText(Path.Combine(job, "logs", "first.log"), "first\n");
        File.WriteAllText(Path.Combine(job, "results", "second.txt"), "second\n");

        service.TryCommitArtifactUpload(_root, "ASS-NOTICES", job, ["logs/first.log"]);
        service.TryCommitArtifactUpload(_root, "ASS-NOTICES", job, ["logs/first.log"]);
        Assert.Single(logger.Messages, message => message.Contains("workspace-artifact-ignored-paths-dropped"));
        var secondJob = JobFolder("ASS-NOTICES-B");
        Directory.CreateDirectory(Path.Combine(secondJob, "logs"));
        File.WriteAllText(Path.Combine(secondJob, "logs", "second.log"), "second\n");
        service.TryCommitArtifactUpload(_root, "ASS-NOTICES-B", secondJob, ["logs/second.log"]);
        service.TryCommitArtifactUpload(_root, "ASS-NOTICES", job, ["logs/first.log"]);
        service.TryCommitArtifactUpload(_root, "ASS-NOTICES-B", secondJob, ["logs/second.log"]);
        Assert.Equal(2, logger.Messages.Count(message => message.Contains("workspace-artifact-ignored-paths-dropped")));

        File.AppendAllText(Path.Combine(_root, ".gitignore"), "ASS-FALLBACK/\n");
        var ignoredJob = JobFolder("ASS-FALLBACK");
        Directory.CreateDirectory(ignoredJob);
        var tracked = Path.Combine(ignoredJob, "status.md");
        File.WriteAllText(tracked, "before\n");
        RunGit(_root, "add", "-f", Relative(tracked));
        RunGit(_root, "commit", "-m", "seed fallback report");
        File.WriteAllText(tracked, "after\n");
        service.TryCommitRunBoundary(_root, "ASS-FALLBACK", null, ignoredJob, ReviewDecisionKind.Reissue);
        service.TryCommitRunBoundary(_root, "ASS-FALLBACK", null, ignoredJob, ReviewDecisionKind.Reissue);
        Assert.Single(logger.Messages, message => message.Contains("reason=git-add-refused"));
    }

    [Fact]
    public void EvidenceCommit_TrackedOversizedFileBelowNewlyIgnoredFolder_NeverWritesBlob()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = _root,
                ["WorkspaceArtifacts:MaximumFileBytes"] = "1024",
            })
            .Build();
        var service = new WorkspaceArtifactCommitService(
            config, NullLogger<WorkspaceArtifactCommitService>.Instance);
        var job = JobFolder("ASS-TRACKED-IGNORED");
        var results = Path.Combine(job, "results");
        Directory.CreateDirectory(results);
        var large = Path.Combine(results, "trace.bin");
        File.WriteAllText(large, "original\n");
        RunGit(_root, "add", Relative(large));
        RunGit(_root, "commit", "-q", "-m", "track result");
        File.WriteAllText(Path.Combine(_root, ".gitignore"), "results/\n");
        File.WriteAllBytes(large, System.Security.Cryptography.RandomNumberGenerator.GetBytes(4096));
        var blob = RunGitCapture(_root, "hash-object", large).Trim();
        Assert.NotEqual(0, RunGitResult(_root, "cat-file", "-e", blob).Code);
        var evidence = Path.Combine(job, "status.md");
        File.WriteAllText(evidence, "first\n");

        var result = service.TryCommitEvidence(_root, [job], [], "evidence: first\n");

        Assert.True(result.DidCommit, result.Error);
        Assert.Contains(Relative(evidence), RunGitCapture(_root, "show", "--name-only", "--format=", "HEAD"));
        Assert.DoesNotContain(Relative(large), RunGitCapture(_root, "show", "--name-only", "--format=", "HEAD"));
        Assert.Empty(RunGitCapture(_root, "diff", "--cached", "--name-only"));
        Assert.Equal("original\n", RunGitCapture(_root, "show", $":{Relative(large)}"));
        Assert.NotEqual(0, RunGitResult(_root, "cat-file", "-e", blob).Code);
    }

    [Fact]
    public void ArtifactCommit_DefaultLimitRefusesSixMegabytes()
    {
        var logger = new RefusalLogger();
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["TaskRepository"] = _root })
            .Build();
        var service = new WorkspaceArtifactCommitService(config, logger);
        var job = JobFolder("ASS-DEFAULT-LIMIT");
        Directory.CreateDirectory(job);
        File.WriteAllText(Path.Combine(job, "small.txt"), "small\n");
        var large = Path.Combine(job, "large.bin");
        using (var stream = File.Create(large)) stream.SetLength(6 * 1024 * 1024);

        var result = service.TryCommitArtifactUpload(_root, "ASS-DEFAULT-LIMIT", job,
            ["small.txt", "large.bin"]);
        service.TryCommitArtifactUpload(_root, "ASS-DEFAULT-LIMIT", job, ["large.bin"]);

        Assert.True(result.DidCommit, result.Error);
        Assert.Contains("small.txt", RunGitCapture(_root, "show", "--name-only", "--format=", "HEAD"));
        Assert.Empty(RunGitCapture(_root, "ls-files", Relative(large)));
        Assert.Single(logger.Messages, message => message.Contains("workspace-artifact-file-refused"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OrchestratorJournal_MigratesTrackedHistoryAndPublishesFreshEvents(bool sweep)
    {
        const int limit = 256;
        var service = JournalCommitService(limit);
        var project = Path.Combine(_root, "projects", "journal-project");
        var runtime = Path.Combine(project, ".orchestrator");
        var legacy = Path.Combine(runtime, "orchestrator.jsonl");
        Directory.CreateDirectory(runtime);
        var historical = Enumerable.Range(1, 12).Select(i => $"historical {i} {new string('é', 32)}").ToArray();
        WriteJournal(legacy, historical);
        Assert.True(new FileInfo(legacy).Length > limit);
        RunGit(_root, "add", Relative(legacy));
        RunGit(_root, "commit", "-qm", "track legacy journal");
        var segments = Path.Combine(project, ".orchestrator-journal");
        Directory.CreateDirectory(segments);
        var interrupted = Path.Combine(segments, "0000000001.jsonl");
        File.WriteAllText(interrupted, "unpublished bytes");
        var journal = new OrchestratorLog(NullLogger<OrchestratorLog>.Instance, JournalConfiguration(limit));
        Assert.Equal(historical, journal.Read(project).Select(entry => entry.Summary));
        var session = Path.Combine(runtime, "orchestrator-session.json");
        File.WriteAllText(session, "runtime only\n");

        WorkspaceArtifactCommitResult Commit() => sweep
            ? service.TryCommitTrackedSweep(_root)
            : service.TryCommitEvidence(_root, [project], ["*/.orchestrator/*", "*.tmp"], "journal evidence\n");

        var first = Commit();
        Assert.True(first.DidCommit, first.Error);
        Assert.False(first.EvidenceDurabilityIncomplete);
        Assert.False(File.Exists(legacy));
        Assert.DoesNotContain("unpublished bytes", File.ReadAllText(interrupted));
        Assert.Empty(RunGitCapture(_root, "ls-tree", "HEAD", "--", Relative(legacy)));
        Assert.Empty(RunGitCapture(_root, "ls-tree", "HEAD", "--", Relative(session)));

        var fresh = new[] { "fresh " + new string('x', 600), "after split record" };
        foreach (var summary in fresh)
            Assert.True(journal.Append(project, new OrchestratorLogEntry { Summary = summary }));

        var second = Commit();
        Assert.True(second.DidCommit, second.Error);
        Assert.False(second.EvidenceDurabilityIncomplete);
        var projectFiles = RunGitCapture(_root, "ls-tree", "-r", "--name-only", "HEAD", "--", Relative(project))
            .Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.True(projectFiles.Length > 2);
        var snapshot = Path.Combine(_root, "snapshot");
        foreach (var path in projectFiles)
        {
            var bytes = RunGitCapture(_root, "cat-file", "-s", $"HEAD:{path}");
            Assert.InRange(int.Parse(bytes), 1, limit);
        }
        RunGit(_root, "worktree", "add", "-q", "--detach", snapshot, "HEAD");
        var reopened = new OrchestratorLog(NullLogger<OrchestratorLog>.Instance);
        Assert.Equal(historical.Concat(fresh),
            reopened.Read(Path.Combine(snapshot, "projects", "journal-project")).Select(entry => entry.Summary));
        Assert.False(Commit().DidCommit);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OrchestratorJournal_RefusedSegmentKeepsDurabilityIncompleteOnRepeatedFlushes(bool sweep)
    {
        const int limit = 256;
        var logger = new RefusalLogger();
        var service = JournalCommitService(limit, logger);
        var project = Path.Combine(_root, "projects", "refused");
        var journal = new OrchestratorLog(NullLogger<OrchestratorLog>.Instance, JournalConfiguration(limit));
        Assert.True(journal.Append(project, new OrchestratorLogEntry { Summary = "initial entry" }));

        WorkspaceArtifactCommitResult Commit() => sweep
            ? service.TryCommitTrackedSweep(_root)
            : service.TryCommitEvidence(_root, [project], ["*/.orchestrator/*"], "journal evidence\n");

        Assert.True(Commit().DidCommit);
        var directory = Path.Combine(project, OrchestratorLog.JournalDirectory);
        var segment = Directory.GetFiles(directory, "*.jsonl").Single();
        var indexPath = Relative(Path.Combine(directory, OrchestratorLog.IndexName));
        var publishedIndex = RunGitCapture(_root, "show", $"HEAD:{indexPath}");
        var fresh = "fresh " + new string('x', limit * 2);
        Assert.True(journal.Append(project, new OrchestratorLogEntry { Summary = fresh }));
        var original = File.ReadAllBytes(segment);
        File.AppendAllText(segment, new string('x', limit * 2));
        var other = Path.Combine(project, "review.md");
        File.WriteAllText(other, "review evidence\n");

        RunGit(_root, "add", Relative(other));
        var partial = Commit();
        var repeated = Commit();

        Assert.True(partial.DidCommit, partial.Error);
        Assert.True(partial.EvidenceDurabilityIncomplete);
        Assert.Equal(Relative(segment), Assert.Single(partial.RefusedEvidencePaths));
        Assert.False(repeated.DidCommit);
        Assert.True(repeated.EvidenceDurabilityIncomplete);
        Assert.Equal(Relative(segment), Assert.Single(repeated.RefusedEvidencePaths));
        Assert.Single(logger.Messages, message => message.Contains("workspace-artifact-file-refused")
            && message.Contains("durability=incomplete"));
        Assert.Equal(original.Length, int.Parse(RunGitCapture(_root, "cat-file", "-s", $"HEAD:{Relative(segment)}")));
        Assert.Equal(publishedIndex, RunGitCapture(_root, "show", $"HEAD:{indexPath}"));
        Assert.Contains(Relative(other), RunGitCapture(_root, "show", "--format=", "--name-only", "HEAD"));
        Assert.Empty(RunGitCapture(_root, "diff", "--cached", "--name-only"));

        File.WriteAllBytes(segment, original);
        var repaired = Commit();
        Assert.True(repaired.DidCommit, repaired.Error);
        Assert.False(repaired.EvidenceDurabilityIncomplete);
        var snapshot = Path.Combine(_root, "snapshot");
        RunGit(_root, "worktree", "add", "-q", "--detach", snapshot, "HEAD");
        Assert.Equal(new[] { "initial entry", fresh },
            journal.Read(Path.Combine(snapshot, "projects", "refused")).Select(entry => entry.Summary));
    }

    [Theory]
    [InlineData(false, "ignored-segment")]
    [InlineData(true, "ignored-segment")]
    [InlineData(false, "ignored-index")]
    [InlineData(true, "ignored-index")]
    [InlineData(false, "excluded-segment")]
    [InlineData(false, "oversized-segment")]
    [InlineData(true, "oversized-segment")]
    [InlineData(false, "missing-segment")]
    [InlineData(true, "missing-segment")]
    public void OrchestratorJournal_IncompleteReplacementKeepsCommittedLegacy(bool sweep, string refusal)
    {
        const int limit = 256;
        var logger = new RefusalLogger();
        var service = JournalCommitService(limit, logger);
        var project = Path.Combine(_root, "projects", "migration");
        var legacy = Path.Combine(project, OrchestratorLog.LegacyRelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(legacy)!);
        var historical = Enumerable.Range(1, 12).Select(i => $"historical {i} {new string('x', 32)}").ToArray();
        WriteJournal(legacy, historical);
        Assert.True(new FileInfo(legacy).Length > limit);
        RunGit(_root, "add", Relative(legacy));
        RunGit(_root, "commit", "-qm", "track legacy journal");
        var journal = new OrchestratorLog(NullLogger<OrchestratorLog>.Instance, JournalConfiguration(limit));
        Assert.True(journal.Append(project, new OrchestratorLogEntry { Summary = "fresh entry" }));

        var journalDirectory = Path.Combine(project, OrchestratorLog.JournalDirectory);
        var replacement = Path.Combine(journalDirectory,
            refusal == "ignored-index" ? OrchestratorLog.IndexName : OrchestratorLog.SegmentName(1));
        var replacementPath = Relative(replacement);
        var original = File.ReadAllBytes(replacement);
        var ignore = Path.Combine(_root, ".git", "info", "exclude");
        if (refusal.StartsWith("ignored", StringComparison.Ordinal))
            File.AppendAllText(ignore, $"\n/{replacementPath}\n");
        if (refusal == "oversized-segment") File.AppendAllText(replacement, new string('x', limit * 2));
        if (refusal == "missing-segment") File.Delete(replacement);
        string[] excludes = refusal == "excluded-segment"
            ? ["*/.orchestrator/*", replacementPath]
            : ["*/.orchestrator/*"];

        // Simulate an interruption after the predecessor and part of its replacement were staged.
        var other = Path.Combine(project, "review.md");
        File.WriteAllText(other, "review evidence\n");
        RunGit(_root, "add", "-u", "--", Relative(legacy));
        RunGit(_root, "add", Relative(other), Relative(Path.Combine(journalDirectory, OrchestratorLog.SegmentName(2))));
        WorkspaceArtifactCommitResult Commit() => sweep
            ? service.TryCommitTrackedSweep(_root)
            : service.TryCommitEvidence(_root, [project], excludes, "journal evidence\n");

        var partial = Commit();

        Assert.True(partial.DidCommit, partial.Error);
        Assert.Equal(replacementPath, Assert.Single(partial.RefusedEvidencePaths));
        Assert.NotEmpty(RunGitCapture(_root, "ls-tree", "HEAD", "--", Relative(legacy)));
        Assert.Empty(RunGitCapture(_root, "ls-tree", "HEAD", "--", Relative(journalDirectory)));
        Assert.NotEmpty(RunGitCapture(_root, "ls-tree", "HEAD", "--", Relative(other)));
        Assert.Empty(RunGitCapture(_root, "diff", "--cached", "--name-only"));
        var repeated = Commit();
        Assert.False(repeated.DidCommit);
        Assert.True(repeated.EvidenceDurabilityIncomplete);
        Assert.Single(logger.Messages, message => message.Contains("durability=incomplete", StringComparison.Ordinal));

        var snapshot = Path.Combine(_root, "snapshot");
        RunGit(_root, "worktree", "add", "-q", "--detach", snapshot, "HEAD");
        var reopened = new OrchestratorLog(NullLogger<OrchestratorLog>.Instance);
        var snapshotProject = Path.Combine(snapshot, "projects", "migration");
        Assert.Equal(historical, reopened.Read(snapshotProject).Select(entry => entry.Summary));

        File.WriteAllText(ignore, "");
        File.WriteAllBytes(replacement, original);
        excludes = ["*/.orchestrator/*"];
        var repaired = Commit();
        Assert.True(repaired.DidCommit, repaired.Error);
        Assert.False(repaired.EvidenceDurabilityIncomplete);
        Assert.Empty(RunGitCapture(_root, "ls-tree", "HEAD", "--", Relative(legacy)));
        RunGit(snapshot, "checkout", "-q", "--detach", repaired.Sha!);
        Assert.Equal(historical.Append("fresh entry"), reopened.Read(snapshotProject).Select(entry => entry.Summary));
    }

    [Fact]
    public void TrackedSweep_RefusesOversizedStagedBlobWhenWorkingFileIsMissing()
    {
        const int limit = 256;
        const string large = "large staged é.bin";
        const string small = "small staged.txt";
        var logger = new RefusalLogger();
        var service = JournalCommitService(limit, logger);
        File.WriteAllText(Path.Combine(_root, large), new string('x', limit + 1));
        File.WriteAllText(Path.Combine(_root, small), "review evidence\n");
        RunGit(_root, "add", large, small);
        File.Delete(Path.Combine(_root, large));
        File.Delete(Path.Combine(_root, small));

        var result = service.TryCommitTrackedSweep(_root);

        Assert.True(result.DidCommit, result.Error);
        Assert.True(result.EvidenceDurabilityIncomplete);
        Assert.Equal(large, Assert.Single(result.RefusedEvidencePaths));
        Assert.Empty(RunGitCapture(_root, "ls-tree", "HEAD", "--", large));
        Assert.Equal("review evidence\n", RunGitCapture(_root, "show", $"HEAD:{small}"));
        Assert.Empty(RunGitCapture(_root, "diff", "--cached", "--name-only"));
        Assert.Single(logger.Messages, message => message.Contains("durability=incomplete", StringComparison.Ordinal));
    }

    [Fact]
    public void OrchestratorJournal_ReceiptReplaySurvivesMigrationAndSegmentRollover()
    {
        const int limit = 128;
        var project = Path.Combine(_root, "projects", "receipts");
        var first = new OrchestratorLogEntry { ReceiptId = "first", Summary = new string('x', limit * 3) };
        var second = new OrchestratorLogEntry { ReceiptId = "second", Summary = "after migration" };
        var legacyWriter = new OrchestratorLog(NullLogger<OrchestratorLog>.Instance);
        Assert.True(legacyWriter.Append(project, first, item => item.ReceiptId == first.ReceiptId));
        File.AppendAllText(Path.Combine(project, OrchestratorLog.LegacyRelativePath), "{\"torn\":");

        var config = JournalConfiguration(limit);
        var journal = new OrchestratorLog(NullLogger<OrchestratorLog>.Instance, config);
        Assert.True(journal.Append(project, first, item => item.ReceiptId == first.ReceiptId));
        Assert.True(journal.Append(project, second, item => item.ReceiptId == second.ReceiptId));
        var restarted = new OrchestratorLog(NullLogger<OrchestratorLog>.Instance, config);
        Assert.True(restarted.Append(project, first, item => item.ReceiptId == first.ReceiptId));

        var firstSegment = Path.Combine(project, OrchestratorLog.JournalDirectory, OrchestratorLog.SegmentName(1));
        var bytes = File.ReadAllBytes(firstSegment);
        File.Delete(firstSegment);
        Assert.False(restarted.Append(project, first, item => item.ReceiptId == first.ReceiptId));
        File.WriteAllBytes(firstSegment, bytes);
        Assert.True(restarted.Append(project, first, item => item.ReceiptId == first.ReceiptId));

        var committed = JournalCommitService(limit).TryCommitTrackedSweep(_root);
        Assert.True(committed.DidCommit, committed.Error);
        Assert.False(committed.EvidenceDurabilityIncomplete);
        var snapshot = Path.Combine(_root, "snapshot");
        RunGit(_root, "worktree", "add", "-q", "--detach", snapshot, "HEAD");
        Assert.Equal(new[] { first, second }, restarted.Read(Path.Combine(snapshot, "projects", "receipts")));
    }

    [Fact]
    public void OrchestratorJournal_MigrationRetainsLegacyUntilProjectDirectoryIsDurable()
    {
        if (OperatingSystem.IsWindows()) return;
        const int limit = 128;
        var project = Path.Combine(_root, "projects", "unconfirmed-migration");
        var legacy = Path.Combine(project, OrchestratorLog.LegacyRelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(legacy)!);
        WriteJournal(legacy, [new string('x', limit * 3)]);
        RunGit(_root, "add", Relative(legacy));
        RunGit(_root, "commit", "-qm", "track journal before migration");
        var service = JournalCommitService(limit);
        var journal = new OrchestratorLog(NullLogger<OrchestratorLog>.Instance);
        var expected = journal.Read(project).Single().Summary;

        // Fail only the flush that publishes the new directory in its parent.
        using (AtomicJsonFileWriter.OverrideDirectoryOperationsForTests(
            directory => directory == project ? -1 : 1, _ => 0, _ => { }))
        {
            for (var attempt = 0; attempt < 2; attempt++)
            {
                Assert.False(service.TryCommitTrackedSweep(_root).Success);
                Assert.True(File.Exists(legacy));
                Assert.Empty(RunGitCapture(_root, "diff", "--cached", "--name-only"));
            }
        }

        var recovered = service.TryCommitTrackedSweep(_root);
        Assert.True(recovered.DidCommit, recovered.Error);
        Assert.False(File.Exists(legacy));
        var snapshot = Path.Combine(_root, "snapshot");
        RunGit(_root, "worktree", "add", "-q", "--detach", snapshot, "HEAD");
        Assert.Equal(expected, Assert.Single(journal.Read(Path.Combine(snapshot, "projects", "unconfirmed-migration"))).Summary);
    }

    [Fact]
    public void OrchestratorJournal_ReceiptReplayRetriesAnUnconfirmedDirectoryFlush()
    {
        if (OperatingSystem.IsWindows()) return;
        var project = Path.Combine(_root, "projects", "unconfirmed");
        var journal = new OrchestratorLog(NullLogger<OrchestratorLog>.Instance, JournalConfiguration(1024));
        Assert.True(journal.Append(project, new OrchestratorLogEntry { Summary = "initial entry" }));
        var receipt = new OrchestratorLogEntry { ReceiptId = "repair" };
        bool Replay() => journal.Append(project, receipt, item => item.ReceiptId == receipt.ReceiptId);
        using (AtomicJsonFileWriter.OverrideDirectoryOperationsForTests(_ => 1, _ => -1, _ => { }))
        {
            Assert.False(Replay());
            Assert.False(Replay());
        }
        Assert.True(Replay());
        Assert.Single(journal.Read(project), item => item.ReceiptId == receipt.ReceiptId);
    }

    [Fact]
    public void OrchestratorJournal_InterruptedMigrationKeepsLocalOnlyHistoryWhileSegmentIsMissing()
    {
        const int limit = 128;
        var project = Path.Combine(_root, "projects", "interrupted");
        var legacy = Path.Combine(project, OrchestratorLog.LegacyRelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(legacy)!);
        WriteJournal(legacy, ["committed"]);
        RunGit(_root, "add", Relative(legacy));
        RunGit(_root, "commit", "-qm", "track legacy journal");
        string[] history = ["committed", new string('x', limit * 3)];
        WriteJournal(legacy, history);
        var source = File.ReadAllBytes(legacy);
        var journal = new OrchestratorLog(NullLogger<OrchestratorLog>.Instance, JournalConfiguration(limit));
        Assert.True(journal.Append(project, new OrchestratorLogEntry { Summary = "next" }));
        // Recreate the on-disk state after the index rename and before legacy cleanup.
        File.WriteAllBytes(legacy, source);
        var segment = Path.Combine(project, OrchestratorLog.JournalDirectory, OrchestratorLog.SegmentName(2));
        var bytes = File.ReadAllBytes(segment);
        File.Delete(segment);

        var service = JournalCommitService(limit);
        var incomplete = service.TryCommitTrackedSweep(_root);
        Assert.True(incomplete.EvidenceDurabilityIncomplete);
        Assert.True(File.Exists(legacy));
        Assert.Equal(source, File.ReadAllBytes(legacy));
        Assert.Equal(history, journal.Read(project).Select(entry => entry.Summary));
        Assert.Contains(Relative(segment), incomplete.RefusedEvidencePaths);
        File.WriteAllBytes(segment, bytes);
        var repaired = service.TryCommitTrackedSweep(_root);
        Assert.True(repaired.DidCommit, repaired.Error);
        Assert.False(repaired.EvidenceDurabilityIncomplete);
        Assert.False(File.Exists(legacy));
        Assert.Equal(history.Append("next"), journal.Read(project).Select(entry => entry.Summary));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OrchestratorJournal_SweepProtectsStagedRemovalWithNoReplacement(bool removeProject)
    {
        var project = Path.Combine(_root, "projects", "removed");
        var legacy = Path.Combine(project, OrchestratorLog.LegacyRelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(legacy)!);
        WriteJournal(legacy, ["committed"]);
        RunGit(_root, "add", Relative(legacy));
        RunGit(_root, "commit", "-qm", "track legacy journal");
        RunGit(_root, "rm", "-q", Relative(legacy));
        if (removeProject && Directory.Exists(project)) Directory.Delete(project, recursive: true);
        if (!removeProject) Directory.CreateDirectory(project);
        File.AppendAllText(Path.Combine(_root, "README.md"), "other evidence\n");

        var result = _service.TryCommitTrackedSweep(_root);

        Assert.True(result.DidCommit, result.Error);
        Assert.True(result.EvidenceDurabilityIncomplete);
        Assert.NotEmpty(RunGitCapture(_root, "ls-tree", "HEAD", "--", Relative(legacy)));
        Assert.Contains("other evidence", RunGitCapture(_root, "show", "HEAD:README.md"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OrchestratorJournal_SweepPreservesPublishedHistoryWhenReplacementDirectoryIsMissing(bool removeProject)
    {
        const int limit = 128;
        var logger = new RefusalLogger();
        var service = JournalCommitService(limit, logger);
        var project = Path.Combine(_root, "projects", "missing-directory");
        var directory = Path.Combine(project, OrchestratorLog.JournalDirectory);
        var index = Relative(Path.Combine(directory, OrchestratorLog.IndexName));
        var journal = new OrchestratorLog(NullLogger<OrchestratorLog>.Instance, JournalConfiguration(limit));
        var summary = new string('x', limit * 3);
        Assert.True(journal.Append(project, new OrchestratorLogEntry { Summary = summary }));
        Assert.True(service.TryCommitTrackedSweep(_root).DidCommit);
        var published = RunGitCapture(_root, "ls-tree", "-r", "HEAD", "--", Relative(directory));
        Assert.NotEmpty(published);

        RunGit(_root, "rm", "-qr", "--", Relative(directory));
        if (removeProject && Directory.Exists(project)) Directory.Delete(project, recursive: true);
        if (!removeProject) Directory.CreateDirectory(project);
        File.AppendAllText(Path.Combine(_root, "README.md"), "other evidence\n");

        var result = service.TryCommitTrackedSweep(_root);
        Assert.True(result.DidCommit, result.Error);
        Assert.True(result.EvidenceDurabilityIncomplete);
        Assert.Equal(index, Assert.Single(result.RefusedEvidencePaths));
        Assert.Equal(published, RunGitCapture(_root, "ls-tree", "-r", "HEAD", "--", Relative(directory)));
        Assert.Contains("other evidence", RunGitCapture(_root, "show", "HEAD:README.md"));
        Assert.Empty(RunGitCapture(_root, "diff", "--cached", "--name-only"));

        var inventories = logger.Messages.Count(message => message.Contains("workspace-artifact-journal-inventory"));
        var retry = service.TryCommitTrackedSweep(_root);
        Assert.False(retry.DidCommit);
        Assert.Equal(index, Assert.Single(retry.RefusedEvidencePaths));
        Assert.Equal(inventories, logger.Messages.Count(message => message.Contains("workspace-artifact-journal-inventory")));

        RunGit(_root, "restore", "--worktree", "--", Relative(directory));
        Assert.Equal(summary, Assert.Single(journal.Read(project)).Summary);
        Assert.False(service.TryCommitTrackedSweep(_root).EvidenceDurabilityIncomplete);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public void OrchestratorJournal_ReadFallsBackToLegacyWhenActiveCompactIndexPartHasWrongLength(int partLength)
    {
        var project = Path.Combine(_root, "projects", "invalid-compact-index");
        var legacy = Path.Combine(project, OrchestratorLog.LegacyRelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(legacy)!);
        WriteJournal(legacy, ["local history"]);
        var source = File.ReadAllBytes(legacy);
        var journal = new OrchestratorLog(NullLogger<OrchestratorLog>.Instance, JournalConfiguration(1));
        Assert.True(journal.Append(project, new OrchestratorLogEntry { Summary = "fresh entry" }));

        File.WriteAllBytes(legacy, source);
        var directory = Path.Combine(project, OrchestratorLog.JournalDirectory);
        var selector = File.ReadAllText(Path.Combine(directory, OrchestratorLog.IndexName));
        var part = Path.Combine(directory, $"index-v1-{selector}-0");
        var valid = File.ReadAllBytes(part);
        File.WriteAllBytes(part, new byte[partLength]);

        Assert.Equal("local history", Assert.Single(journal.Read(project)).Summary);
        File.WriteAllBytes(part, valid);
        Assert.Equal(new[] { "local history", "fresh entry" }, journal.Read(project).Select(entry => entry.Summary));
    }

    [Fact]
    public void OrchestratorJournal_OneByteLimitPublishesIndexAndFreshEvents()
    {
        const int limit = 1;
        var project = Path.Combine(_root, "projects", "tiny");
        var legacy = Path.Combine(project, OrchestratorLog.LegacyRelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(legacy)!);
        WriteJournal(legacy, ["old"]);
        RunGit(_root, "add", Relative(legacy));
        RunGit(_root, "commit", "-qm", "track legacy journal");
        var service = JournalCommitService(limit);
        var journal = new OrchestratorLog(NullLogger<OrchestratorLog>.Instance, JournalConfiguration(limit));
        Assert.True(service.TryCommitTrackedSweep(_root).DidCommit);
        Assert.True(journal.Append(project, new OrchestratorLogEntry { Summary = "new" }));
        var directory = Path.Combine(project, OrchestratorLog.JournalDirectory);
        var selector = File.ReadAllText(Path.Combine(directory, OrchestratorLog.IndexName));
        if (!OperatingSystem.IsWindows())
        {
            var inactive = selector == "a" ? "b" : "a";
            var oldPart = Path.Combine(directory, $"index-v1-{inactive}-3");
            var previous = File.ReadAllBytes(oldPart);
            using (AtomicJsonFileWriter.OverrideDirectoryOperationsForTests(_ => -1, _ => 0, _ => { }))
                Assert.False(journal.Append(project, new OrchestratorLogEntry { Summary = "unpublished" }));
            Assert.Equal(previous, File.ReadAllBytes(oldPart));
        }
        var part = Path.Combine(directory, $"index-v1-{selector}-0");
        var bytes = File.ReadAllBytes(part);
        File.Delete(part);
        var incomplete = service.TryCommitTrackedSweep(_root);
        Assert.Equal(Relative(part), Assert.Single(incomplete.RefusedEvidencePaths));
        Assert.False(incomplete.DidCommit);
        File.WriteAllBytes(part, bytes);
        var result = service.TryCommitEvidence(_root, [project], [], "publish new entry");
        Assert.True(result.DidCommit, result.Error);
        Assert.False(result.EvidenceDurabilityIncomplete);
        var snapshot = Path.Combine(_root, "snapshot");
        RunGit(_root, "worktree", "add", "-q", "--detach", snapshot, "HEAD");
        var snapshotProject = Path.Combine(snapshot, Relative(project));
        Assert.All(Directory.GetFiles(snapshotProject, "*", SearchOption.AllDirectories),
            file => Assert.InRange(new FileInfo(file).Length, 0, limit));
        Assert.Equal(new[] { "old", "new" }, journal.Read(snapshotProject).Select(entry => entry.Summary));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OrchestratorJournal_RetryProbesOnlyKnownMissingSegment(bool sweep)
    {
        const int limit = 128;
        var logger = new RefusalLogger();
        var service = JournalCommitService(limit, logger);
        var project = Path.Combine(_root, "projects", "missing-tail");
        var journal = new OrchestratorLog(NullLogger<OrchestratorLog>.Instance, JournalConfiguration(limit));
        Assert.True(journal.Append(project, new OrchestratorLogEntry { Summary = new string('x', 32 * limit) }));
        var last = Directory.GetFiles(Path.Combine(project, OrchestratorLog.JournalDirectory), "*.jsonl")
            .Order(StringComparer.Ordinal).Last();
        var bytes = File.ReadAllBytes(last);
        File.Delete(last);
        WorkspaceArtifactCommitResult Commit() => sweep ? service.TryCommitTrackedSweep(_root)
            : service.TryCommitEvidence(_root, [project], [], "publish evidence");
        Assert.Equal(Relative(last), Assert.Single(Commit().RefusedEvidencePaths));
        var initialInventories = logger.Messages.Count(message => message.Contains("workspace-artifact-journal-inventory"));
        Assert.Equal(Relative(last), Assert.Single(Commit().RefusedEvidencePaths));
        Assert.Equal(1, initialInventories);
        Assert.Single(logger.Messages, message => message.Contains("workspace-artifact-journal-inventory"));
        File.WriteAllBytes(last, bytes);
        Assert.True(Commit().DidCommit);
    }

    private WorkspaceArtifactCommitService JournalCommitService(int limit, RefusalLogger? logger = null)
        => new(JournalConfiguration(limit), (Microsoft.Extensions.Logging.ILogger<WorkspaceArtifactCommitService>?)logger
            ?? NullLogger<WorkspaceArtifactCommitService>.Instance);

    private IConfiguration JournalConfiguration(int limit) =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskRepository"] = _root,
            ["WorkspaceArtifacts:MaximumFileBytes"] = limit.ToString(System.Globalization.CultureInfo.InvariantCulture)
        }).Build();

    private static void WriteJournal(string path, IEnumerable<string> summaries)
    {
        var lines = summaries.Select(summary => System.Text.Json.JsonSerializer.Serialize(new { summary },
            new System.Text.Json.JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        File.WriteAllText(path, string.Join("\n", lines));
    }

    private sealed class RefusalLogger : Microsoft.Extensions.Logging.ILogger<WorkspaceArtifactCommitService>
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel,
            Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
            => Messages.Add(formatter(state, exception));
    }

    [Fact]
    public void TrackedSweep_CommitsOrdinaryDriftButLeavesRuntimeStateUnstaged()
    {
        const string round = ".metadata/morning-rounds/ws-default/PROJ-001/2026-12-28.json";
        const string budget = ".metadata/speech/budget.json";
        const string episodes = ".metadata/daily-update/2026-12-28.json";
        const string visit = ".metadata/journal-visits/local.json";
        foreach (var runtime in new[] { round, budget, episodes, visit })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(_root, runtime))!);
            File.WriteAllText(Path.Combine(_root, runtime), "{}\n");
        }
        Directory.CreateDirectory(Path.Combine(_root, "logs", "bus"));
        File.WriteAllText(Path.Combine(_root, "logs", "bus", "events.jsonl"), "one\n");
        File.WriteAllText(Path.Combine(_root, "tracked.txt"), "one\n");
        RunGit(_root, "add", "-f", round, budget, episodes, visit, "logs/bus/events.jsonl", "tracked.txt");
        RunGit(_root, "commit", "-q", "-m", "tracked files");
        File.AppendAllText(Path.Combine(_root, "logs", "bus", "events.jsonl"), "two\n");
        File.AppendAllText(Path.Combine(_root, "tracked.txt"), "two\n");
        File.AppendAllText(Path.Combine(_root, round), "{}\n");
        File.AppendAllText(Path.Combine(_root, budget), "{}\n");
        File.AppendAllText(Path.Combine(_root, episodes), "{}\n");
        File.AppendAllText(Path.Combine(_root, visit), "{}\n");

        var result = _service.TryCommitTrackedSweep(_root);

        Assert.True(result.DidCommit, result.Error);
        var committed = RunGitCapture(_root, "show", "--name-only", "--format=", "HEAD");
        Assert.Contains("tracked.txt", committed);
        Assert.DoesNotContain("logs/bus", committed);
        Assert.DoesNotContain("morning-rounds", committed);
        Assert.DoesNotContain("speech", committed);
        Assert.DoesNotContain("daily-update", committed);
        Assert.DoesNotContain("journal-visits", committed);
        Assert.Contains("logs/bus/events.jsonl", RunGitCapture(_root, "status", "--short").Replace('\\', '/'));
    }

    [Fact]
    public void TrackedSweep_SkipsSecurityStoreDriftAndStagedContent()
    {
        Directory.CreateDirectory(Path.Combine(_root, ".security"));
        File.WriteAllText(Path.Combine(_root, ".security", "access-state.json"), "one\n");
        File.WriteAllText(Path.Combine(_root, "tracked.txt"), "one\n");
        RunGit(_root, "add", ".security/access-state.json", "tracked.txt");
        RunGit(_root, "commit", "-q", "-m", "tracked files");
        File.AppendAllText(Path.Combine(_root, ".security", "access-state.json"), "two\n");
        File.WriteAllText(Path.Combine(_root, ".security", "secret-binding.json"), "{}\n");
        RunGit(_root, "add", "-f", ".security/secret-binding.json");
        File.AppendAllText(Path.Combine(_root, "tracked.txt"), "two\n");

        var result = _service.TryCommitTrackedSweep(_root);

        Assert.True(result.DidCommit, result.Error);
        var committed = RunGitCapture(_root, "show", "--name-only", "--format=", "HEAD");
        Assert.Contains("tracked.txt", committed);
        Assert.DoesNotContain(".security", committed);
        Assert.Equal("one\n", RunGitCapture(_root, "show", "HEAD:.security/access-state.json").Replace("\r\n", "\n"));
        Assert.Empty(RunGitCapture(_root, "diff", "--cached", "--name-only"));
        Assert.Equal("one\ntwo\n", File.ReadAllText(Path.Combine(_root, ".security", "access-state.json")));
        Assert.True(File.Exists(Path.Combine(_root, ".security", "secret-binding.json")));
    }

    [Fact]
    public void EvidenceCommit_ExcludesOversizedFileButCommitsTheRest()
    {
        var job = JobFolder("ASS-EVIDENCE-LARGE");
        Directory.CreateDirectory(Path.Combine(job, "logs"));
        File.WriteAllText(Path.Combine(job, "status.md"), "evidence\n");
        var large = Path.Combine(job, "logs", "cli-output.log");
        using (var stream = File.Create(large)) stream.SetLength(50L * 1024 * 1024 + 1);

        var result = _service.TryCommitEvidence(_root, [job], [], "evidence: large\n");

        Assert.True(result.DidCommit, result.Error);
        var committed = RunGitCapture(_root, "show", "--name-only", "--format=", "HEAD");
        Assert.Contains("status.md", committed);
        Assert.DoesNotContain("cli-output.log", committed);
        Assert.True(File.Exists(large));
        Assert.Empty(RunGitCapture(_root, "ls-files", Relative(large)));
    }

    [Fact]
    public async Task RunBoundaryCommit_BehindATransientLock_IsDeferredAndRetriedUntilItCommits()
    {
        // AGT-3409: the escalation's own artifact commit failed on index.lock.
        // A lock in the workspace repository must not fail the card's commit.
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 1, 3, 0, 0, TimeSpan.Zero));
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = _root,
                ["WorkspaceEvidence:IndexLockRetryAttempts"] = "1",
                ["GitStaleLocks:WaitMilliseconds"] = "0",
            })
            .Build();
        var service = new WorkspaceArtifactCommitService(
            config, NullLogger<WorkspaceArtifactCommitService>.Instance, time: time);
        var job = JobFolder("ASS-LOCKED");
        Directory.CreateDirectory(job);
        File.WriteAllText(Path.Combine(job, "status.md"), "escalated\n");
        var lockPath = Path.Combine(_root, ".git", "index.lock");
        File.WriteAllBytes(lockPath, []);
        var before = RunGitCapture(_root, "rev-parse", "HEAD").Trim();

        var result = service.TryCommitRunBoundary(_root, "ASS-LOCKED", null, job, ReviewDecisionKind.Escalate);

        Assert.True(result.Success, result.Error);
        Assert.True(result.Deferred);
        Assert.False(result.DidCommit);
        Assert.Contains("index.lock", result.Error);
        Assert.Equal(before, RunGitCapture(_root, "rev-parse", "HEAD").Trim());

        // The live writer finishes; the first retry is due after 5 seconds.
        File.Delete(lockPath);
        time.Advance(TimeSpan.FromSeconds(5));
        await service.LockRetriesSettledAsync();

        var message = RunGitCapture(_root, "log", "-1", "--format=%B");
        Assert.Contains("record run artifacts for ASS-LOCKED", message);
        Assert.Contains("Verdict: escalate", message);
        Assert.Contains(Relative(Path.Combine(job, "status.md")),
            RunGitCapture(_root, "show", "--name-only", "--format=", "HEAD"));
    }

    [Fact]
    public void RunBoundaryCommit_WithoutLockRetry_StillReportsTheLockFailure()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = _root,
                ["WorkspaceEvidence:IndexLockRetryAttempts"] = "1",
                ["GitStaleLocks:WaitMilliseconds"] = "0",
                ["WorkspaceArtifacts:LockRetryRounds"] = "0",
            })
            .Build();
        var service = new WorkspaceArtifactCommitService(config, NullLogger<WorkspaceArtifactCommitService>.Instance);
        var job = JobFolder("ASS-NO-RETRY");
        Directory.CreateDirectory(job);
        File.WriteAllText(Path.Combine(job, "status.md"), "done\n");
        File.WriteAllBytes(Path.Combine(_root, ".git", "index.lock"), []);

        var result = service.TryCommitRunBoundary(_root, "ASS-NO-RETRY", null, job, ReviewDecisionKind.AcceptAsDone);

        Assert.False(result.Success);
        Assert.False(result.Deferred);
        Assert.Contains("index.lock", result.Error);
    }

    [Fact]
    public void ArtifactCommit_SizesTheAddTimeoutByTheBytesToAdd()
    {
        var logger = new GitStaleLockGuardTests.CapturingLogger<WorkspaceArtifactCommitService>();
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = _root,
                ["WorkspaceArtifacts:MaximumFileBytes"] = (10 * 1024 * 1024).ToString(),
            })
            .Build();
        var service = new WorkspaceArtifactCommitService(config, logger);
        var job = JobFolder("ASS-SIZED");
        Directory.CreateDirectory(Path.Combine(job, "evidence"));
        File.WriteAllBytes(Path.Combine(job, "evidence", "session.jsonl"), new byte[8 * 1024 * 1024]);

        var result = service.TryCommitArtifactUpload(_root, "ASS-SIZED", job, ["evidence/session.jsonl"]);

        Assert.True(result.DidCommit, result.Error);
        // 30 s base plus 8 MiB at the 2 MiB/s floor rate.
        Assert.Contains(logger.Messages, line =>
            line.Contains("workspace-artifact-add-timeout") && line.Contains("bytes=8388608")
            && line.Contains("timeoutSeconds=34"));
    }

    private string JobFolder(string id) =>
        Path.Combine(_root, "projects", "agent-taskboard", "tasks", "001", id);

    private string Relative(string path) =>
        Path.GetRelativePath(_root, path).Replace('\\', '/');

    private static string PipelineJson(string stepId, string verdict, int? attempt = null)
    {
        var attemptLine = attempt.HasValue
            ? $",\n  \"attempt\": {attempt.Value}"
            : string.Empty;
        return
            "{\n" +
            "  \"steps\": [\n" +
            $"    {{ \"stepId\": \"{stepId}\", \"status\": \"Passed\", \"verdict\": \"{verdict}\" }}\n" +
            "  ]" +
            attemptLine + "\n" +
            "}\n";
    }

    private static string NumericPipelineJson() =>
        """
        {
          "steps": [
            { "stepId": "pre-loop-guard", "status": 2 },
            { "stepId": "core-agent-run", "status": 1 },
            { "stepId": "aspect-code-quality", "status": 2, "verdict": "Warn" },
            { "stepId": "post-orchestrator-decision", "status": 4 },
            { "stepId": "post-git-commit-attribution", "status": 5 }
          ],
          "attempt": 1
        }
        """;

    private static void RunGit(string cwd, params string[] args)
    {
        var result = RunGitResult(cwd, args);
        Assert.Equal(0, result.Code);
    }

    private static string RunGitCapture(string cwd, params string[] args)
    {
        var result = RunGitResult(cwd, args);
        Assert.Equal(0, result.Code);
        return result.Out;
    }

    private static (string Out, string Err, int Code) RunGitResult(string cwd, params string[] args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "git",
            WorkingDirectory = cwd,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEnd();
        var stderr = p.StandardError.ReadToEnd();
        p.WaitForExit(15_000);
        return (stdout, stderr, p.ExitCode);
    }
}
