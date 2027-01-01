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

/// <summary>
/// Integration-before-review regression coverage. Remote deliveries are fenced
/// by <c>logs/review-subject.json</c>; immediate integration consumes that exact
/// ref and SHA, while acceptance validates current lineage, Git ancestry, and
/// exact-tree gate evidence.
/// </summary>
public sealed partial class AcceptanceIntegrationRoundTripTests : IDisposable
{
    // Generous on purpose: several call sites wait on a WebApplicationFactory's
    // first HTTP round trip, which JITs and spins up the whole app in-process.
    // Under CPU contention (e.g. two backend suites running concurrently) that
    // startup alone can eat tens of seconds, so a short fixed budget flakes
    // under load even though the awaited condition is genuinely reached.
    private static readonly TimeSpan AsyncTestDeadline = TimeSpan.FromSeconds(120);
    private const string Project = "Fixture";
    private const string Slug = "remote-delivery";
    private const string TaskKey = "AGT-2227";
    private const string DeliveryRef = "runner/agent-runner-01/AGT-2227";
    // Exact-tree evidence is independent of wall-clock recency in these fixtures.
    private static readonly DateTime VerificationFixtureAtUtc = DateTime.UnixEpoch.AddDays(1);

    private readonly string _tempDir;
    private readonly string _watchPath;
    private readonly string _repo;
    private readonly string _origin;

    public AcceptanceIntegrationRoundTripTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "accept-integration-" + Guid.NewGuid().ToString("N"));
        _watchPath = Path.Combine(_tempDir, "project-store");
        _repo = Path.Combine(_tempDir, "repo");
        _origin = Path.Combine(_tempDir, "origin.git");
        Directory.CreateDirectory(_tempDir);
        foreach (var state in TaskStates.All) Directory.CreateDirectory(Path.Combine(_watchPath, state));
        // No test here simulates a power loss. Card, settings and attempt
        // authority writes stay atomic but skip their fsyncs, a third of the
        // class on a loaded runner (AGT-3567).
        AgentStudio.Infrastructure.Persistence.AtomicJsonFileWriter.SuspendDiskFlushForTests();

        // Built once per test process; each test starts from a copy (AGT-3419).
        GitRepositoryTemplate.CopyTo("acceptance-integration:repo-and-origin:v2",
            SeedRepositoryAndOrigin, ("repo", _repo), ("origin.git", _origin));
    }

    private static void SeedRepositoryAndOrigin(string root)
    {
        var repo = Path.Combine(root, "repo");
        var origin = Path.Combine(root, "origin.git");
        RunGit(root, "init", "--bare", "-q", "--initial-branch=main", origin);
        RunGit(root, "init", "-q", "-b", "main", repo);
        RunGit(repo, "config", "user.email", "test@example.com");
        RunGit(repo, "config", "user.name", "test");
        // Commit, merge and fetch here, the product's included, start no
        // automatic maintenance child, and a push ends without the receiving
        // side's gc --auto child (AGT-3567).
        RunGit(repo, "config", "maintenance.auto", "false");
        RunGit(root, $"--git-dir={origin}", "config", "receive.autoGc", "false");
        File.WriteAllText(Path.Combine(repo, "shared.txt"), "base\n");
        RunGit(repo, "add", "-A");
        RunGit(repo, "commit", "-q", "-m", "seed");
        RunGit(repo, "remote", "add", "origin", origin);
        RunGit(repo, "push", "-q", "-u", "origin", "main");
        RunGit(repo, "remote", "set-head", "origin", "main");
        RunGit(repo, "checkout", "-q", "-b", "develop");
        RunGit(repo, "push", "-q", "-u", "origin", "develop");
        RunGit(repo, "checkout", "-q", "main");
        RunGit(repo, "branch", "-D", "develop");
    }

    private TaskInfo CompleteAsAlreadyMergedWithoutEvidence(Deps deps)
    {
        Assert.Equal(MoveJobStatus.Success, deps.States.MoveJob(Slug, TaskStates.Completed, _watchPath).Status);
        var completed = deps.Scanner.FindJob(Slug, _watchPath)!;
        deps.Pipeline.RecordStep(completed.FolderPath, new PipelineStepExecution
        {
            StepId = PipelineCatalogue.MergeIntoDevelopStepId,
            Kind = StepKind.Tool,
            Status = PipelineStepStatus.Passed,
            StartedAt = VerificationFixtureAtUtc,
            CompletedAt = VerificationFixtureAtUtc.AddSeconds(1),
            Verdict = "already-merged",
            Reason = "Task branch already contained in develop; no merge needed.",
        });
        return deps.Scanner.FindJob(Slug, _watchPath)!;
    }

    /// <summary>The harness runner plus the task scanner and timeline the verification reads and writes.</summary>
    private static MergeIntoDevelopRunner VerifyingRunner(Deps deps, IBuildTestGateRunner gate,
        TimeProvider? timeProvider = null)
        => new(
            new GitService(NullLogger<GitService>.Instance, deps.Scanner, deps.Configuration),
            deps.Pipeline,
            NullLogger<MergeIntoDevelopRunner>.Instance,
            projectSettings: deps.Settings,
            preDevelopBuildGate: new PreDevelopBuildGate(gate),
            preDevelopTimeout: TimeSpan.FromSeconds(30),
            attemptAuthority: deps.Authority,
            taskScanner: deps.Scanner,
            timeline: deps.Timeline,
            timeProvider: timeProvider);

    /// <summary>
    /// Publishes the remote delivery: origin's <see cref="DeliveryRef"/> gets one
    /// commit on top of <c>origin/develop</c> that adds <paramref name="relativePath"/>.
    /// The local repository keeps the commit object without a ref to it and
    /// stays on its clean <c>main</c>. The same <c>git fast-import</c> stream
    /// runs in both repositories and writes the same commit there (AGT-3567:
    /// three processes instead of a checkout, commit, push and clean-up of nine,
    /// in 71 tests). A path may name subdirectories; the import creates them.
    /// </summary>
    private string PublishDelivery(string relativePath, string content)
    {
        Assert.Equal("ref: refs/heads/main", File.ReadAllText(Path.Combine(_repo, ".git", "HEAD")).Trim());
        Assert.DoesNotContain(relativePath, c => char.IsWhiteSpace(c) || c is '"' or '\\');
        // The commit carries its parent's time, so both imports write the same commit.
        var parentFacts = Git(_repo, "show", "-s", "--format=%H %ct", "refs/remotes/origin/develop").Out.Trim();
        var (parent, committed) = (parentFacts.Split(' ')[0], parentFacts.Split(' ')[1]);
        string Import(string targetRef) => string.Join('\n',
            "feature done",
            $"commit {targetRef}",
            "mark :1",
            $"committer test <test@example.com> {committed} +0000",
            Data($"feat({TaskKey}): remote delivery\n") + $"from {parent}",
            $"M 100644 inline {relativePath}",
            Data(content),
            "get-mark :1",
            "");
        const string scratch = "refs/fixture/delivery";
        var local = GitWithInput(_repo, Import(scratch) + $"reset {scratch}\ndone\n",
            "fast-import", "--quiet");
        var published = GitWithInput(_repo, Import($"refs/heads/{DeliveryRef}") + "done\n",
            $"--git-dir={_origin}", "fast-import", "--quiet");
        Assert.True(local.Code == 0, $"local fast-import failed: {local.Err}");
        Assert.True(published.Code == 0, $"origin fast-import failed: {published.Err}");
        var sha = local.Out.Trim();
        Assert.Equal(sha, published.Out.Trim());
        return sha;
    }

    private static string Data(string text) => $"data {Encoding.UTF8.GetByteCount(text)}\n{text}";

    private string PublishLocalDelivery(string relativePath, string content)
    {
        var branch = WorktreeTaskLifecycle.BranchFor(Slug);
        RunGit(_repo, "branch", "develop", "origin/develop");
        RunGit(_repo, "checkout", "-q", "-b", branch, "develop");
        File.WriteAllText(Path.Combine(_repo, relativePath), content);
        RunGit(_repo, "add", "-A");
        RunGit(_repo, "commit", "-q", "-m", $"feat({TaskKey}): local delivery");
        var sha = Git(_repo, "rev-parse", "HEAD").Out.Trim();
        RunGit(_repo, "checkout", "-q", "main");
        return sha;
    }

    private Deps Build(
        string deliverySha,
        string integrationStrategy = IntegrationStrategies.DirectMerge,
        bool backgroundIntegration = false,
        IBuildTestGateRunner? gateRunner = null,
        bool writeReviewSubject = true,
        IntegrationPushQueue? pushQueue = null,
        BatchIntegrationReservationService? reservations = null,
        bool configureIntegrationBranch = true,
        string? recordedIntegrationBranch = null,
        string initialState = TaskStates.HumanReview,
        string mode = TaskModes.Coding,
        string? briefVersion = null,
        bool seedContent = true,
        Contract.ReviewPlanDto? reviewPlan = null,
        IReadOnlyList<Contract.ReviewVerdictDto>? reviewVerdicts = null,
        bool authorityRebuilt = false,
        bool guarded = false,
        bool engineMode = false,
        Func<DateTime>? authorityClock = null,
        BatchGateStore? batchGates = null,
        string contentStatus = "pass",
        string contentSummary = "The fixture delivery answers its brief.",
        string taskKey = TaskKey,
        string slug = Slug,
        PostMergeRunStore? postMergeRuns = null,
        bool canonicalRepository = false,
        Func<ProcessStartInfo, string?, TimeSpan, CancellationToken, GitProcessResult>? integrationGit = null,
        IReadOnlyList<string>? reviewedPaths = null,
        IServiceProvider? services = null)
    {
        var repositoryId = canonicalRepository ? Contract.RepositoryIdentityContract.FromUrl(_origin)! : "PROJ-FIXTURE";
        var deliveryRef = taskKey == TaskKey ? DeliveryRef : $"runner/agent-runner-01/{taskKey}";
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["WatchPaths:0:Name"] = Project,
                ["WatchPaths:0:Path"] = _watchPath,
                ["WatchPaths:0:RootPath"] = _repo,
                ["WatchPaths:0:RepositoryPath"] = _repo,
                ["TaskRepository"] = _tempDir,
                ["DeliveryChain:Guarded"] = guarded ? "true" : "false",
                ["Orchestration:Transitions:CodingCompletion"] = engineMode ? "Engine" : "Monolith",
                ["Orchestration:Transitions:ReviewReport"] = engineMode ? "Engine" : "Monolith",
            })
            .Build();
        var summary = new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config);
        var scanner = new TaskScannerService(config, NullLogger<TaskScannerService>.Instance, summary);
        var timeline = new TimelineLog(NullLogger<TimelineLog>.Instance);
        // The state machine writes the lane_changed rows; the same ledger
        // instance is read back by the integration assertions below.
        var states = new TaskStateMachine(scanner, NullLogger<TaskStateMachine>.Instance, timeline: timeline);
        var notifier = new TaskChangeNotifier(NullLogger<TaskChangeNotifier>.Instance);
        var mutations = new TaskMutationService(
            scanner,
            new ClientIdentityStore(config, NullLogger<ClientIdentityStore>.Instance),
            new ProjectRegistry(config, NullLogger<ProjectRegistry>.Instance),
            notifier,
            NullLogger<TaskMutationService>.Instance);
        var settings = new ProjectSettingsService(NullLogger<ProjectSettingsService>.Instance, config);
        if (configureIntegrationBranch)
            settings.SetIntegrationBranch(Project, "develop");
        settings.SetIntegrationStrategy(Project, integrationStrategy);
        settings.SetAutoPushStrategy(Project, AutoPushStrategies.Never);
        if (gateRunner != null)
            settings.SetBuildProfile(Project, new BuildProfile { BuildCmds = ["cd ."] });
        // A scripted transport sees every command of the service; the
        // scenario's handler answers the integration commands it targets.
        var git = integrationGit is null
            ? new GitService(NullLogger<GitService>.Instance, scanner, config)
            : new GitService(new ScriptedGitCommandTransport(call =>
                    integrationGit(call.StartInfo, call.Stdin, call.Timeout, call.CancellationToken)),
                NullLogger<GitService>.Instance, scanner, config);
        var pipeline = new PipelineExecutionLog(TokenTestServices.Pricing(), NullLogger<PipelineExecutionLog>.Instance);
        var authority = new AttemptAuthorityService(
            config,
            NullLogger<AttemptAuthorityService>.Instance,
            authorityClock);
        var deliveryBriefVersion = briefVersion ?? RunDispositionPolicy.BriefVersion("Fixture brief");
        var sourceRun = authority.AcquireRun(
            taskKey,
            repositoryId,
            null,
            "agent-runner-01",
            "host-fixture",
            60,
            "claim-fixture",
            briefVersion: deliveryBriefVersion).RunAttempt!;
        var settled = authority.SettleRun(new SettleRunAttemptRequest
        {
            Write = new AttemptWriteReference(
                sourceRun.AttemptId,
                sourceRun.LastFence,
                sourceRun.AuthorityEpoch,
                "settle-fixture"),
            Outcome = "done",
            ResultSha = deliverySha,
            ResultEnvelope = new AgentStudio.TaskServer.Contracts.ImmutableResultEnvelope(
                repositoryId,
                sourceRun.AttemptId,
                Git(_repo, "rev-parse", $"{deliverySha}^").Out.Trim(),
                deliverySha,
                $"refs/heads/{deliveryRef}",
                null,
                new string('a', 64),
                RepositoryUrl: _origin),
        });
        Assert.True(settled.Accepted);
        var merge = new MergeIntoDevelopRunner(
            git,
            pipeline,
            NullLogger<MergeIntoDevelopRunner>.Instance,
            pushQueue: pushQueue,
            batchReservations: reservations,
            attemptAuthority: authority,
            projectSettings: settings,
            preMainTestGate: gateRunner == null ? null : new PreMainTestGate(gateRunner),
            preDevelopBuildGate: gateRunner == null ? null : new PreDevelopBuildGate(gateRunner),
            preDevelopTimeout: TimeSpan.FromSeconds(30));
        var registry = postMergeRuns is null ? null : new ProjectRegistry(config, NullLogger<ProjectRegistry>.Instance);
        registry?.EnsureProjectForStorage(_watchPath, Project, DefaultWorkspace.Id);
        var integration = new TaskIntegrationStatusService(git, settings, pipeline,
            NullLogger<TaskIntegrationStatusService>.Instance, new FakeTimeProvider(new DateTimeOffset(VerificationFixtureAtUtc)),
            registry, batchGates: batchGates, postMerge: postMergeRuns);
        var provenance = new TaskProvenanceService(
            git,
            settings,
            mutations,
            NullLogger<TaskProvenanceService>.Instance);
        var acceptedQueue = backgroundIntegration ? new AcceptedIntegrationQueue() : null;

        var jobFolder = Path.Combine(_watchPath, initialState, slug);
        Directory.CreateDirectory(jobFolder);
        BriefVersionStore.Record(jobFolder, "Fixture brief");
        var job = new
        {
            id = slug,
            key = taskKey,
            title = "Remote delivery",
            state = initialState,
            order = 1,
            agent = "codex",
            cliType = "codex",
            mode,
            projectName = Project,
            integrationBranch = recordedIntegrationBranch,
            codeActivityDetected = true,
            tags = initialState == TaskStates.HumanReview
                ? new[] { IntegrationStatuses.PendingTag }
                : Array.Empty<string>(),
            commit = Commit(deliverySha),
            commits = new[] { Commit(deliverySha) },
        };
        File.WriteAllText(
            Path.Combine(jobFolder, "task.json"),
            JsonSerializer.Serialize(job, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }));
        if (writeReviewSubject)
        {
            ReviewSubjectStore.Write(jobFolder, new ReviewSubjectRecord
            {
                TaskKey = taskKey,
                RunAttemptId = sourceRun.AttemptId,
                Project = Project,
                Repository = _origin,
                ResultSha = deliverySha,
                ResultRef = deliveryRef,
                BaseSha = canonicalRepository ? settled.RunAttempt!.ResultEnvelope!.BaseSha : null,
                AttemptChainId = sourceRun.Lease!.LeaseId,
                Executor = "agent-runner-01",
                LeaseId = sourceRun.Lease.LeaseId,
                FencingToken = sourceRun.LastFence,
                ImmutableResultRef = $"refs/heads/{deliveryRef}",
                IntegrationBranch = recordedIntegrationBranch,
                CompletedAtUtc = DateTimeOffset.UtcNow,
            });
        }
        if (seedContent)
            SeedPassedContentReview(authority, sourceRun, jobFolder, deliverySha, deliveryBriefVersion,
                reviewPlan, reviewVerdicts, contentStatus, contentSummary, taskKey, deliveryRef, reviewedPaths);
        pipeline.Begin(jobFolder, PipelineCatalogue.Standard, Project, slug);
        Assert.NotNull(scanner.FindJob(slug, _watchPath));
        // AGT-3076: the 11.10. crash rebuilt the attempt authority store into
        // epoch 2; the card keeps its review subject and delivery evidence,
        // but the store no longer holds the RunAttempt the subject names.
        if (authorityRebuilt) authority = RebuiltAuthority();

        var transitions = new TaskTransitionService(
            scanner,
            states,
            mutations,
            git,
            settings,
            NullLogger<TaskTransitionService>.Instance,
            provenance: provenance,
            integrationStatus: integration,
            timeline: timeline,
            pipelineLog: pipeline,
            attemptAuthority: authority,
            configuration: config, services: services);
        return new Deps(
            scanner,
            states,
            mutations,
            transitions,
            pipeline,
            integration,
            settings,
            merge,
            config,
            timeline,
            provenance,
            acceptedQueue,
            authority,
            notifier);
    }

    private AttemptAuthorityService RebuiltAuthority()
    {
        var root = Path.Combine(_tempDir, "rebuilt-authority");
        var store = Path.Combine(root, AttemptAuthorityService.RelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(store)!);
        File.WriteAllText(store, """{"authorityEpoch":2}""");
        var rebuilt = new AttemptAuthorityService(
            new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["TaskRepository"] = root })
                .Build(),
            NullLogger<AttemptAuthorityService>.Instance);
        Assert.Equal(2, rebuilt.AuthorityEpoch);
        return rebuilt;
    }

    private static object Commit(string sha) => new
    {
        sha,
        shortSha = sha[..8],
        message = "remote delivery",
        filesChanged = 1,
        files = Array.Empty<object>(),
        at = DateTimeOffset.UtcNow,
        attribution = "automatic",
        confidence = 1,
    };

    private void SeedPassedContentReview(
        AttemptAuthorityService authority, RunAttemptDto sourceRun,
        string folder, string deliverySha, string briefVersion,
        Contract.ReviewPlanDto? plan = null, IReadOnlyList<Contract.ReviewVerdictDto>? verdicts = null,
        string contentStatus = "pass", string contentSummary = "The fixture delivery answers its brief.",
        string taskKey = TaskKey, string deliveryRef = DeliveryRef, IReadOnlyList<string>? reviewedPaths = null)
    {
        var created = authority.CreateReviewAttempt(new CreateReviewAttemptRequest(
            taskKey, sourceRun.RepositoryId, deliverySha, sourceRun.AttemptId,
            briefVersion, AttemptAuthorityService.Hash("fixture-review-policy"), [],
            $"content-fixture:{sourceRun.AttemptId}", RepositoryUrl: _origin, ResultRef: deliveryRef, Plan: plan));
        Assert.True(created.Accepted, created.Message);
        var claimed = authority.ClaimReview(created.AttemptId, "fixture-reviewer", "fixture-host",
            60, $"claim-content-fixture:{sourceRun.AttemptId}");
        Assert.True(claimed.Accepted, claimed.Message);
        var review = claimed.ReviewAttempt!;
        var report = new Contract.ReviewReportRequest(
            "fixture-reviewer", "fixture-instance", review.Lease!.LeaseId,
            review.LastFence, $"settle-content-fixture:{sourceRun.AttemptId}", "Pass", null, "Content fits the brief.",
            new Contract.ReviewWorkspaceProofDto(sourceRun.RepositoryId, deliverySha, deliverySha,
                "fixture-tree", false, false, "fixture-workspace", "fixture-namespace") { DeliveryChangedPaths = reviewedPaths },
            new Contract.ReviewEnvironmentDto("fixture-host", "fixture-reviewer", "fixture-instance",
                "fixture-os", "fixture-arch", "fixture-runtime",
                new Dictionary<string, string>(), new Dictionary<string, string>()),
            [], [], verdicts ?? [new Contract.ReviewVerdictDto("requirement-fit", contentStatus, "Product",
                contentSummary, Missing: contentStatus == "pass" ? null : "The fixture names no missing file.")],
            AuthorityEpoch: review.AuthorityEpoch, BriefSha256: briefVersion);
        var entry = new RemoteReviewSettlementEntry
        {
            AttemptId = review.AttemptId,
            TaskKey = taskKey,
            IdempotencyKey = report.IdempotencyKey,
            ReportSha256 = RemoteReviewSettlementJournal.Hash(report),
            Report = report,
            ReceivedAtUtc = VerificationFixtureAtUtc,
        };
        RemoteReviewSettlementJournal.Write(folder, entry);
        var settled = authority.SettleReview(new SettleReviewAttemptRequest(
            new AttemptWriteReference(review.AttemptId, review.LastFence,
                review.AuthorityEpoch, report.IdempotencyKey),
            deliverySha, ReviewTerminalOutcome.Pass));
        Assert.True(settled.Accepted, settled.Message);
    }

    private static IntegrationAgentRoundService AgentRounds(Deps deps)
        => new(
            deps.Scanner,
            deps.Mutations,
            deps.States,
            deps.Timeline,
            NullLogger<IntegrationAgentRoundService>.Instance);

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    private static void RunGit(string cwd, params string[] args)
    {
        var result = Git(cwd, args);
        Assert.True(result.Code == 0, $"git {string.Join(' ', args)} failed: {result.Err}");
    }

    private static bool IsRetryableFileSharingViolation(IOException exception)
    {
        if (!OperatingSystem.IsWindows()) return false;
        var nativeErrorCode = exception.HResult & 0xffff;
        return nativeErrorCode is 32 or 33;
    }

    private static (string Out, string Err, int Code) Git(string cwd, params string[] args)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo("git")
            {
                WorkingDirectory = cwd,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            },
        };
        foreach (var arg in args) process.StartInfo.ArgumentList.Add(arg);
        process.Start();
        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();
        return (stdout, stderr, process.ExitCode);
    }

    private static (string Out, string Err, int Code) GitWithInput(string cwd, string input, params string[] args)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo("git")
            {
                WorkingDirectory = cwd,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardInputEncoding = new UTF8Encoding(false),
                UseShellExecute = false,
                CreateNoWindow = true,
            },
        };
        foreach (var arg in args) process.StartInfo.ArgumentList.Add(arg);
        process.Start();
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        process.StandardInput.Write(input);
        process.StandardInput.Close();
        process.WaitForExit();
        return (stdout.GetAwaiter().GetResult(), stderr.GetAwaiter().GetResult(), process.ExitCode);
    }

    private sealed record Deps(
        TaskScannerService Scanner,
        TaskStateMachine States,
        TaskMutationService Mutations,
        TaskTransitionService Transitions,
        PipelineExecutionLog Pipeline,
        TaskIntegrationStatusService Integration,
        ProjectSettingsService Settings,
        MergeIntoDevelopRunner Merge,
        IConfiguration Configuration,
        TimelineLog Timeline,
        TaskProvenanceService Provenance,
        AcceptedIntegrationQueue? AcceptedQueue,
        AttemptAuthorityService Authority,
        TaskChangeNotifier Notifier);

    private sealed class BlockingBuildTestGateRunner(BuildTestGateResult result)
        : IBuildTestGateRunner
    {
        private readonly TaskCompletionSource _entered =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _released =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Entered => _entered.Task;

        public BuildTestGateRequest? Request { get; private set; }

        public void Release() => _released.TrySetResult();

        public async Task<BuildTestGateResult> RunAsync(
            BuildTestGateRequest request,
            IReadOnlyList<string>? changedFiles,
            BuildProfile? profile,
            PostStepMode mode,
            TimeSpan timeout,
            CancellationToken ct)
        {
            Request = request;
            _entered.TrySetResult();
            await _released.Task.WaitAsync(ct);
            return result with
            {
                ExpectedSha = request.ExpectedSha,
                TestedSha = request.ExpectedSha,
            };
        }
    }

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        private readonly TaskCompletionSource _logged = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        /// <summary>Completes on the first entry, for loggers written off the test thread.</summary>
        public Task Logged => _logged.Task;

        public IReadOnlyList<(LogLevel Level, string Message)> Snapshot()
        {
            lock (Entries) return [.. Entries];
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (Entries) Entries.Add((logLevel, formatter(state, exception)));
            _logged.TrySetResult();
        }
    }

    private sealed class CountingBuildTestGateRunner(
        BuildTestGateVerdict verdict = BuildTestGateVerdict.Ok,
        string reason = "gate passed") : IBuildTestGateRunner
    {
        public int Invocations { get; private set; }

        public Task<BuildTestGateResult> RunAsync(
            BuildTestGateRequest request,
            IReadOnlyList<string>? changedFiles,
            BuildProfile? profile,
            PostStepMode mode,
            TimeSpan timeout,
            CancellationToken ct)
        {
            Invocations++;
            return Task.FromResult(new BuildTestGateResult(
                verdict,
                verdict == BuildTestGateVerdict.Ok ? 0 : 1,
                0,
                string.Empty,
                reason,
                true,
                false)
            {
                ExpectedSha = request.ExpectedSha,
                TestedSha = request.ExpectedSha,
                TestSelection = new TestSelectionAudit
                {
                    Level = TestExecutionLevels.Full,
                    FullSuiteRequired = true,
                    FullSuiteRan = true,
                },
            });
        }
    }
}
