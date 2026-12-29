using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.Pipeline;
using AgentStudio.Runner;
using AgentStudio.Shared;
using AgentStudio.Tasks;
using AgentStudio.TaskServer.Contracts.BatchGate;
using AgentStudio.TestSupport;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

using Contract = AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Tests;

/// <summary>
/// Drives the documentation-only batch pilot through the real host wiring:
/// attempt authority, task lanes, Git publication and the review-report
/// endpoint. Only the gate runner is scripted, and the pilot's background
/// tick is removed so each test owns the tick order.
/// This fixture holds no tests. Its tests sit in sealed classes, one per
/// topic, because the gate shards a suite by class and one class of 234
/// tests set the length of its shard (AGT-3566).
/// </summary>
public abstract partial class BatchGatePilotServiceTests : IDisposable
{
    private protected const string ProjectName = "batch-pilot";
    private protected const string RepositoryId = "batch-pilot-repo";
    private protected const string ReviewRunnerId = "batch-review-runner";
    private protected const string ReviewInstance = "batch-review-host:7001";

    private readonly TempWorkspace _ownedWorkspace = new("atp-batch-pilot");
    private protected readonly string _workspace;
    private protected readonly string _watchPath;
    private protected readonly string _repo;
    private protected readonly string _origin;
    private protected readonly ScriptedGate _gate = new();
    /// <summary>Without a host the outage probes with one gate run per backoff step (AGT-3746).</summary>
    private protected readonly ScriptedGateHostProbe _probe = new();
    private protected readonly ErrorLog _errors = new();
    private protected DateTimeOffset _clock = new(2026, 9, 27, 10, 0, 0, TimeSpan.Zero);

    public BatchGatePilotServiceTests() : this("batch-gate-pilot:repo-and-origin:v1", SeedRepositoryAndOrigin) { }

    private protected BatchGatePilotServiceTests(string template, Action<string> seed)
    {
        _workspace = _ownedWorkspace.Path;
        _watchPath = Path.Combine(_workspace, "projects", ProjectName);
        _repo = Path.Combine(_workspace, "repo");
        _origin = Path.Combine(_workspace, "origin.git");
        try
        {
            foreach (var state in TaskStates.All)
                Directory.CreateDirectory(Path.Combine(_watchPath, state));
            GitRepositoryTemplate.CopyTo(template, _workspace, seed);
        }
        catch
        {
            _ownedWorkspace.Dispose();
            throw;
        }
    }

    // Built once per test process; each test starts from a copy (AGT-3419).
    private protected static void SeedRepositoryAndOrigin(string root)
    {
        var repo = Path.Combine(root, "repo");
        var origin = Path.Combine(root, "origin.git");
        Directory.CreateDirectory(repo);
        Git(root, "init", "-q", "--bare", "--initial-branch=develop", origin);
        Git(repo, "init", "-q", "-b", "develop");
        Git(repo, "config", "user.email", "batch-test@example.invalid");
        Git(repo, "config", "user.name", "Batch Test");
        Directory.CreateDirectory(Path.Combine(repo, ".agent-studio"));
        File.WriteAllText(Path.Combine(repo, ".agent-studio", "prepare"), "#!/bin/sh\nexit 0\n");
        File.WriteAllText(Path.Combine(repo, ".agent-studio", "project.yml"),
            "schemaVersion: 1\nstack: [custom]\ntoolVersions:\ncommands:\n"
            + "  prepare: .agent-studio/prepare\n  build:\n  test: [echo test]\n"
            + "  lint:\ntestSuites:\ncachePaths:\ncapabilities: [linux]\nenvironment:\n");
        File.WriteAllText(Path.Combine(repo, "README.md"), "Batch pilot.\n");
        Git(repo, "add", ".");
        Git(repo, "commit", "-qm", "base");
        Git(repo, "remote", "add", "origin", origin);
        Git(repo, "push", "-q", "origin", "develop");
        // Publication fast-forwards the local integration ref; keep it unchecked-out.
        Git(repo, "checkout", "-q", "--detach");
    }

    public void Dispose() => _ownedWorkspace.Dispose();
}

/// <summary>
/// Base checks of a red candidate, push markers, publication recovery,
/// superseded members, lost coordinator leases and emergency fallbacks.
/// </summary>
public sealed partial class BatchGatePilotRecoveryTests : BatchGatePilotServiceTests
{
    public BatchGatePilotRecoveryTests()
    {
        // Transition failures reopen real files; none simulates kernel or power loss.
        AgentStudio.Infrastructure.Persistence.AtomicJsonFileWriter.SuspendDiskFlushForTests();
    }
}

public abstract partial class BatchGatePilotServiceTests
{
    private protected BatchGateManifest ClosePendingBatch(WebApplicationFactory<Program> factory)
    {
        var store = factory.Services.GetRequiredService<BatchGateStore>();
        var pending = store.ListPending();
        var first = pending[0].Subject;
        var scope = new BatchGateScope(first.Project, first.Repository, first.IntegrationBranch,
            first.GateProfile, first.GateProfileDigest, first.PlatformVersion);
        var formed = BatchGatePolicy.Close(pending.Select(item => item.Subject), scope,
            RemoteTip(), Settings(factory), pending.Select(item => item.Subject.TaskKey).ToArray(), _clock);
        var manifest = Assert.IsType<BatchGateManifest>(formed.Manifest);
        store.CloseManifest(manifest);
        foreach (var item in pending)
            BatchGateOwnershipStore.Write(item.JobFolderPath,
                new BatchGateOwnership(item.ReviewAttemptId, item.Subject, manifest.BatchId));
        return manifest;
    }

    private protected static void ReplaceDelivery(WebApplicationFactory<Program> factory, SeededMember member)
    {
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        var run = authority.AcquireRun(member.Key, RepositoryId, null, "coding-runner",
            "coding-host", 600, "replacement-" + member.Key).RunAttempt!;
        var sha = new string('b', 40);
        var settled = authority.SettleRun(new SettleRunAttemptRequest
        {
            Write = new AttemptWriteReference(run.AttemptId, run.LastFence, run.AuthorityEpoch,
                "replacement-settle-" + member.Key),
            Outcome = "done", ResultSha = sha,
            ResultEnvelope = new Contract.ImmutableResultEnvelope(RepositoryId, run.AttemptId,
                member.ResultSha, sha, "refs/heads/agent-studio/results/replacement-" + member.Key,
                null, new string('a', 64)),
        });
        Assert.True(settled.Accepted, settled.Message);
    }

    private protected void SaveContinuation(WebApplicationFactory<Program> factory, SeededMember member)
    {
        var scanner = factory.Services.GetRequiredService<TaskScannerService>();
        var task = scanner.FindJob(member.Key, _watchPath)!;
        File.WriteAllText(Path.Combine(task.FolderPath, "pending-intent.json"),
            JsonSerializer.Serialize(new PendingIntent
            {
                Prompt = "Fix the review findings.", SavedAt = _clock.UtcDateTime,
            }));
        scanner.InvalidateCache();
        Assert.NotNull(scanner.FindJob(member.Key, _watchPath)!.PendingIntent);
    }

    private protected sealed record SeededMember(string Key, string RunAttemptId, string ReviewAttemptId, string ResultSha);

    /// <summary>Where <see cref="SeedMember"/> stores a card: its lane folder, or the flat store in an override.</summary>
    private protected virtual string SeedFolder(string state, string key) => Path.Combine(_watchPath, state, key);

    private protected SeededMember SeedMember(WebApplicationFactory<Program> factory, string key,
        string changedFile, bool settleReview = true, string? parentSha = null,
        bool deferredPlan = true, string? taskId = null,
        Contract.ReviewCommandDto? verificationCommand = null, string? content = null,
        string? mergeFrom = null, string generation = "",
        string initialState = TaskStates.AutoReview, string? commitMessage = null, string? integrationRef = null)
    {
        var tips = Git(_repo, "rev-parse", "origin/develop", "HEAD").Split('\n');
        var baseSha = tips[0].Trim();
        var resultRef = "refs/heads/agent-studio/results/" + key;
        string resultSha;
        if (mergeFrom is null)
        {
            // One fast-import writes the commit and the remote-tracking ref a
            // fetch of the pushed result would write (AGT-3566).
            resultSha = ImportCommit(_repo, parentSha ?? baseSha, changedFile, content ?? key + "\n",
                commitMessage ?? key,
                $"refs/remotes/origin/agent-studio/results/{key}");
            Git(_repo, "push", "-q", "origin", $"{resultSha}:{resultRef}");
            Assert.Empty(Git(_repo, "for-each-ref", resultRef));
            if (tips[1].Trim() != baseSha) Git(_repo, "checkout", "-q", "--detach", baseSha);
        }
        else
        {
            Git(_repo, "checkout", "-q", "--detach", parentSha ?? baseSha);
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(_repo, changedFile))!);
            File.WriteAllText(Path.Combine(_repo, changedFile), content ?? key + "\n");
            Git(_repo, "add", ".");
            Git(_repo, "commit", "-qm", key);
            // A fix round told to "merge current origin/develop first" leaves a
            // merge commit inside its delivery range.
            Git(_repo, "merge", "-q", "--no-ff", "--no-edit", mergeFrom);
            resultSha = Git(_repo, "rev-parse", "HEAD");
            PublishResult(key, resultSha);
            Git(_repo, "checkout", "-q", "--detach", baseSha);
        }

        return RegisterMember(factory, key, baseSha, resultSha, settleReview, deferredPlan, taskId,
            verificationCommand, generation, initialState, integrationRef);
    }

    private protected SeededMember RegisterMember(WebApplicationFactory<Program> factory, string key,
        string baseSha, string resultSha, bool settleReview = true, bool deferredPlan = true,
        string? taskId = null, Contract.ReviewCommandDto? verificationCommand = null,
        string generation = "", string initialState = TaskStates.AutoReview, string? integrationRef = null)
    {
        var resultRef = "refs/heads/agent-studio/results/" + key;
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        var run = authority.AcquireRun(key, RepositoryId, null, "coding-runner", "coding-host",
            600, "acquire-" + key + generation).RunAttempt!;
        var settledRun = authority.SettleRun(new SettleRunAttemptRequest
        {
            Write = new AttemptWriteReference(run.AttemptId, run.LastFence, run.AuthorityEpoch,
                "settle-" + key + generation),
            Outcome = "done",
            ResultSha = resultSha,
            ResultEnvelope = new Contract.ImmutableResultEnvelope(RepositoryId, run.AttemptId,
                baseSha, resultSha, resultRef, null, new string('a', 64)),
        });
        Assert.True(settledRun.Accepted, settledRun.Message);
        // The card carries what a remote completion records: the attributed
        // result commit and the card-local review subject.
        var folder = SeedFolder(initialState, key);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "task.json"), JsonSerializer.Serialize(new
        {
            id = taskId ?? key, key, title = key, state = initialState, order = 1, agent = "claude",
            kind = TaskKinds.Task, enteredLaneAt = _clock.UtcDateTime,
            commits = new[]
            {
                new
                {
                    sha = resultSha, shortSha = resultSha[..9], message = key,
                    repository = RepositoryId, branch = "agent-studio/results/" + key,
                    runAttemptId = run.AttemptId, resultSha, at = _clock.UtcDateTime,
                },
            },
        }));
        File.WriteAllText(Path.Combine(folder, "prompt.md"), "Document the pilot.\n");
        File.WriteAllText(Path.Combine(folder, "status.md"), "Result: pending.");
        ReviewSubjectStore.Write(folder, new ReviewSubjectRecord
        {
            TaskKey = key, RunAttemptId = run.AttemptId, AttemptChainId = "chain-" + key,
            Project = ProjectName, Repository = RepositoryId, ResultSha = resultSha,
            ImmutableResultRef = resultRef, CompletedAtUtc = _clock,
        });
        Contract.ReviewCommandDto[] commands =
        [
            new("aspect-requirement-fit", "requirement-fit", "claude", [],
                ExecutionKind: Contract.ReviewCommandKinds.AgentAspect, Prompt: "Review the delivery."),
            .. verificationCommand is null ? [] : new[] { verificationCommand },
        ];
        var plan = new Contract.ReviewPlanDto(commands, ["requirement-fit"],
            IntegrationRef: integrationRef, BuildTestDeferredToBatch: deferredPlan);
        var created = authority.CreateReviewAttempt(new CreateReviewAttemptRequest(
            key, RepositoryId, resultSha, run.AttemptId, "requirements", "policy", [],
            "create-" + key + generation, ResultRef: resultRef, Plan: plan));
        Assert.True(created.Accepted, created.Message);
        var reviewId = created.ReviewAttempt!.AttemptId;
        factory.Services.GetRequiredService<TaskScannerService>().InvalidateCache();
        if (!settleReview) return new SeededMember(key, run.AttemptId, reviewId, resultSha);

        var claimed = authority.ClaimReview(reviewId, "review-executor", "review-host", 600,
            "claim-" + key);
        Assert.True(claimed.Accepted, claimed.Message);
        var lease = claimed.ReviewAttempt!;
        var passed = authority.SettleReview(new SettleReviewAttemptRequest(
            new AttemptWriteReference(reviewId, lease.LastFence, lease.AuthorityEpoch, "pass-" + key),
            resultSha, ReviewTerminalOutcome.Pass));
        Assert.True(passed.Accepted, passed.Message);
        var task = factory.Services.GetRequiredService<TaskScannerService>().FindJob(key, _watchPath)!;
        factory.Services.GetRequiredService<BatchGatePilotService>()
            .EnqueueAsync(task, passed.ReviewAttempt!, authority.GetRun(run.AttemptId)!,
                _clock, CancellationToken.None).GetAwaiter().GetResult();
        return new SeededMember(key, run.AttemptId, reviewId, resultSha);
    }

    // The production Studio checkout only holds what the completion fetch
    // stores: the result commit under refs/remotes/origin, never a local
    // refs/heads result ref. Replay fetches that ref itself.
    private protected void PublishResult(string key, string resultSha)
    {
        Git(_repo, "push", "-q", "origin", $"{resultSha}:refs/heads/agent-studio/results/{key}");
        Git(_repo, "fetch", "-q", "--no-tags", "origin",
            $"+refs/heads/agent-studio/results/{key}:refs/remotes/origin/agent-studio/results/{key}");
        Assert.Empty(Git(_repo, "for-each-ref", $"refs/heads/agent-studio/results/{key}"));
    }

    // The commit a clean checkout of the parent plus one written file would
    // commit, without the checkout, add, commit and rev-parse processes.
    private protected static string ImportCommit(string repo, string parentSha, string changedFile, string content, string message, string targetRef)
    {
        var body = System.Text.Encoding.UTF8.GetBytes(content);
        var subject = System.Text.Encoding.UTF8.GetBytes(message + "\n");
        using var script = new MemoryStream();
        void Write(string text) => script.Write(System.Text.Encoding.UTF8.GetBytes(text));
        Write($"commit {targetRef}\nmark :1\n");
        // As git commit, git stamps the commit with its own clock.
        Write("author Batch Test <batch-test@example.invalid> now\n");
        Write("committer Batch Test <batch-test@example.invalid> now\n");
        Write($"data {subject.Length}\n"); script.Write(subject);
        Write($"from {parentSha}\nM 100644 inline {changedFile.Replace('\\', '/')}\n");
        Write($"data {body.Length}\n"); script.Write(body);
        Write("\nget-mark :1\n");
        return GitWithInput(repo, script.ToArray(), "fast-import", "--quiet", "--force", "--date-format=now");
    }

    private protected BatchPlanInput BuildSnapshot(WebApplicationFactory<Program> factory,
        bool idleGateHost = false)
    {
        var store = factory.Services.GetRequiredService<BatchGateStore>();
        var builder = new BatchGateSnapshotBuilder(store,
            factory.Services.GetRequiredService<AttemptAuthorityService>(),
            factory.Services.GetRequiredService<TaskScannerService>(),
            factory.Services.GetRequiredService<AgentStudio.Git.GitService>());
        var settings = factory.Services.GetRequiredService<AgentStudio.Projects.ProjectSettingsService>()
            .Get(ProjectName).BatchGate;
        return builder.Build(ProjectName, "develop", store.ListPending(), settings, _clock,
            idleGateHost: idleGateHost);
    }

    private protected static ReviewAttemptDto Settle(WebApplicationFactory<Program> factory,
        SeededMember member, ReviewTerminalOutcome outcome)
    {
        var authority = factory.Services.GetRequiredService<AttemptAuthorityService>();
        var claimed = authority.ClaimReview(member.ReviewAttemptId, "review-executor", "review-host",
            600, "claim-" + member.Key);
        Assert.True(claimed.Accepted, claimed.Message);
        var settled = authority.SettleReview(new SettleReviewAttemptRequest(
            new AttemptWriteReference(member.ReviewAttemptId, claimed.ReviewAttempt!.LastFence,
                claimed.ReviewAttempt.AuthorityEpoch, "settle-review-" + member.Key),
            member.ResultSha, outcome));
        Assert.True(settled.Accepted, settled.Message);
        return settled.ReviewAttempt!;
    }

    private protected static Contract.ReviewCommandDto VerificationCommand()
        => new("verify-build", "review-verification", "dotnet", ["build"]);

    private protected static Contract.ReviewCommandEvidenceDto Evidence(string sha, string workspaceRole,
        DateTimeOffset startedAt, double minutes)
        => new("verify-build", "review-verification", "dotnet", ["build"], sha, sha,
            new string('c', 64), startedAt.UtcDateTime, startedAt.AddMinutes(minutes).UtcDateTime,
            0, null, new string('d', 64), new string('e', 64), WorkspaceRole: workspaceRole);

    private protected static void Supersede(AttemptAuthorityService authority, string key)
    {
        var reissued = authority.AcquireRun(key, RepositoryId, null, "coding-runner",
            "coding-host", 600, "reissue-" + key);
        Assert.True(reissued.Accepted, reissued.Message);
    }

    private protected static void EnableBatchGate(WebApplicationFactory<Program> factory, int closeSize,
        string scope = "documentation")
    {
        var settings = factory.Services.GetRequiredService<AgentStudio.Projects.ProjectSettingsService>();
        settings.SetIntegrationBranch(ProjectName, "develop");
        settings.SetBatchGate(ProjectName, new BatchGateFormationOptions(
            Enabled: true, Scope: scope, CloseSize: closeSize,
            MinimumSize: Math.Min(2, closeSize), PressureSize: 1));
    }

    private protected static BatchGateSnapshotBuilder Builder(WebApplicationFactory<Program> factory,
        ILogger? logger = null)
        => new(factory.Services.GetRequiredService<BatchGateStore>(),
            factory.Services.GetRequiredService<AttemptAuthorityService>(),
            factory.Services.GetRequiredService<TaskScannerService>(),
            factory.Services.GetRequiredService<AgentStudio.Git.GitService>(), logger);

    private protected static BatchGateFormationOptions Settings(WebApplicationFactory<Program> factory)
        => factory.Services.GetRequiredService<AgentStudio.Projects.ProjectSettingsService>()
            .Get(ProjectName).BatchGate;

    // A fresh builder per call so a moved integration ref is read again.
    private protected BatchPlanInput Snapshot(WebApplicationFactory<Program> factory)
        => Builder(factory).Build(ProjectName, "develop",
            factory.Services.GetRequiredService<BatchGateStore>().ListPending(),
            Settings(factory), _clock);

    private protected int DeliveryLines(WebApplicationFactory<Program> factory, SeededMember member)
    {
        var git = factory.Services.GetRequiredService<AgentStudio.Git.GitService>();
        var tip = git.GetBranchTip(_repo, BatchGateDeliveryDiff.IntegrationRef("develop"))!;
        return BatchGateDeliveryDiff.ReadAtTip(git, _repo, tip, member.ResultSha)!.Lines;
    }

    // Moves origin's develop past every seeded card while the local develop
    // branch stays where the fixture left it, as on the Studio checkout.
    private protected void AdvanceOriginDevelop(string changedFile)
    {
        var restore = Git(_repo, "rev-parse", "HEAD");
        Git(_repo, "checkout", "-q", "--detach", "refs/remotes/origin/develop");
        Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(_repo, changedFile))!);
        File.WriteAllText(Path.Combine(_repo, changedFile),
            string.Concat(Enumerable.Range(0, 40).Select(line => $"drift {line}\n")));
        Git(_repo, "add", ".");
        Git(_repo, "commit", "-qm", "unrelated develop change");
        Git(_repo, "push", "-q", "origin", "HEAD:develop");
        Git(_repo, "fetch", "-q", "origin");
        Git(_repo, "checkout", "-q", "--detach", restore);
    }

    private protected BatchGateOwnership? Ownership(string key)
        => TaskStates.All.Select(state => Path.Combine(_watchPath, state, key))
            .Where(Directory.Exists)
            .Select(BatchGateOwnershipStore.Read)
            .SingleOrDefault();

    /// <summary>
    /// The per-task gate can open its own shadow occurrence for the seeded card;
    /// claims keep other occurrences leased until the batch occurrence is claimed.
    /// </summary>
    private protected static Contract.OrchestrationClaimResponse ClaimShadow(
        MonolithOrchestrationStore orchestration, string runId)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var claim = orchestration.Claim(new("engine", "shadow",
                [Contract.OrchestrationStage.GateDispatch]));
            if (claim.Run?.RunId == runId) return claim;
        }
        throw new Xunit.Sdk.XunitException($"Shadow occurrence {runId} was not claimable.");
    }

    // A patch-equal member is not an ancestor of the branch, so the Auto
    // Review delivery resume can still write into its old lane folder while
    // the release moves it. That race predates AGT-3143; read the released lane.
    private protected BatchGateOwnership? HumanReviewOwnership(string key)
    {
        var folder = Path.Combine(_watchPath, TaskStates.HumanReview, key);
        Assert.True(Directory.Exists(folder), $"{key} did not reach {TaskStates.HumanReview}. Errors: {_errors}");
        return BatchGateOwnershipStore.Read(folder);
    }

    private protected void AssertLane(string key, string expected)
    {
        var lane = Assert.Single(TaskStates.All, state => Directory.Exists(Path.Combine(_watchPath, state, key)));
        Assert.True(lane == expected, $"{key} is in {lane}, expected {expected}. Errors: {_errors}");
    }

    private protected string RemoteTip() => Git(_origin, "rev-parse", "refs/heads/develop");

    private protected static BatchGateState AssertPhase(BatchGateStore store, string batchId, BatchPhase expected)
    {
        var state = store.LatestState(batchId);
        Assert.True(state.Phase == expected, $"Expected {expected}, got {state.Phase}: {state.Reason}");
        return state;
    }

    // Bounds a hang only. Every wait below completes on an explicit signal or
    // on durable state the awaited step writes, never on elapsed time.
    private protected static readonly TimeSpan HangGuard = TimeSpan.FromMinutes(2);

    // Polls durable state that only an unobservable step writes: the parked
    // Git hook or the fire-and-forget re-plan of the settings endpoint.
    private protected static async Task WaitForAsync(Func<bool> condition)
    {
        var elapsed = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(elapsed.Elapsed < HangGuard,
                "The pilot did not reach the awaited phase.");
            await Task.Delay(50);
        }
    }

    private protected static BuildTestGateResult Green(string? sha)
        => new(BuildTestGateVerdict.Ok, 0, 1, "ok", "ok", false, false) { TestedSha = sha };

    private protected static BuildTestGateResult Red(string? sha)
        => new(BuildTestGateVerdict.Fail, 1, 1, "failed", "deterministic-suite-red", false, false)
        {
            TestedSha = sha,
            FailureKind = BuildTestGateFailureKind.Code,
        };

    private protected static BuildTestGateResult Infrastructure()
        => new(BuildTestGateVerdict.Fail, null, 1, "host lost", "GateInfra", false, false)
        {
            FailureKind = BuildTestGateFailureKind.Environment,
        };

    private protected async Task RegisterReviewExecutorAsync(HttpClient http)
    {
        var registration = await http.PutAsJsonAsync(
            $"/api/v1/runners/{ReviewRunnerId}",
            new Contract.RegisterRunnerRequest(
                ReviewRunnerId, "review-host", ReviewInstance, "1.0.0",
                Contract.TaskServerProtocol.Current,
                [
                    Contract.ReviewCapabilities.ReviewExecutor,
                    Contract.ReviewCapabilities.BaselineComparison,
                    Contract.ReviewCapabilities.DependencyPreparation,
                    Contract.ReviewCapabilities.GitMaterialization,
                    Contract.ReviewCapabilities.SemanticReview,
                ]));
        registration.EnsureSuccessStatusCode();
    }

    private protected static Contract.ReviewReportRequest PassingReport(
        Contract.ReviewClaimResponse claim, string idempotencyKey)
    {
        var lease = claim.Lease!;
        var subject = claim.Subject!;
        return new Contract.ReviewReportRequest(
            lease.ExecutorId, lease.InstanceId, lease.LeaseId, lease.Fence, idempotencyKey,
            "Pass", null, "The documentation review passed.",
            new Contract.ReviewWorkspaceProofDto(
                subject.RepositoryId, subject.ExpectedResultSha, subject.ExpectedResultSha,
                "0123456789abcdef0123456789abcdef01234567", false, false,
                new string('c', 64), lease.ResourceNamespace),
            new Contract.ReviewEnvironmentDto(
                lease.HostId, lease.ExecutorId, lease.InstanceId, "linux", "x64", "10.0",
                new Dictionary<string, string>(), new Dictionary<string, string>()),
            [], [],
            [new Contract.ReviewVerdictDto("requirement-fit", "pass", "RemoteAspectVerdict",
                "The documentation matches the card.")],
            lease.AuthorityEpoch);
    }

    private protected WebApplicationFactory<Program> BuildFactory(
        IReadOnlyDictionary<string, string?>? configuration = null, Action<IServiceCollection>? testServices = null)
    {
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Test");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["TaskRepository"] = _workspace,
                    ["WatchPaths:0:Name"] = ProjectName,
                    ["WatchPaths:0:Path"] = _watchPath,
                    ["WatchPaths:0:RootPath"] = _repo,
                    ["WatchPaths:0:RepositoryPath"] = _repo,
                    ["ReviewDecisionOrchestrator:Enabled"] = "false",
                    // Each test drives one reader at a time, so a refresh has no
                    // concurrent readers to wait for (AGT-3566).
                    ["TaskIndexCache:RefreshCoalesceMilliseconds"] = "0",
                    // These tests drive the suite through the fake build/test gate runner.
                    [ClaimedBatchGateRunner.ExecutionKey] = ClaimedBatchGateRunner.BridgeMode,
                    ["RemoteGate:SshHost"] = "gate-test",
                    ["RemoteGate:WorkerPath"] = "/opt/studio/OrchestratorApi.dll",
                }).AddInMemoryCollection(configuration ?? new Dictionary<string, string?>()));
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<BatchGateStore>();
                services.AddSingleton(new BatchGateStore(Path.Combine(_workspace, "batch-gates")));
                services.RemoveAll<BatchGateLeaseService>();
                services.AddSingleton(new BatchGateLeaseService(
                    Path.Combine(_workspace, "batch-gate-leases"), () => _clock));
                services.RemoveAll<RefMutationLeaseService>();
                services.AddSingleton(new RefMutationLeaseService(
                    Path.Combine(_workspace, "ref-mutation-leases")));
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(new PilotTimeProvider(() => _clock));
                services.AddSingleton<ILoggerProvider>(_errors);
                services.RemoveAll<IBuildTestGateRunner>();
                services.AddSingleton<IBuildTestGateRunner>(_gate);
                services.RemoveAll<IGateHostProbe>();
                services.AddSingleton<IGateHostProbe>(_probe);
                // AGT-3866: disk admission never reads the host running the suite.
                services.RemoveAll<Contract.IHostFilesystemProbe>();
                services.AddSingleton<Contract.IHostFilesystemProbe>(Contract.FixedHostFilesystemProbe.Healthy);
                services.RemoveAll<AttemptAuthorityService>();
                services.AddSingleton(sp => new AttemptAuthorityService(
                    sp.GetRequiredService<IConfiguration>(),
                    sp.GetRequiredService<ILogger<AttemptAuthorityService>>(),
                    () => _clock.UtcDateTime));
                // State transitions in this fixture are driven explicitly.
                // Keep only the queue consumer needed by report requests; the
                // periodic host loops can otherwise resume a seeded review or
                // move its lane between the tick and the assertion.
                services.RemoveAll<IHostedService>();
                services.AddHostedService<RemoteReviewEvidenceProjectionWorker>();
                services.AddSingleton<MonolithOrchestrationRecoveryService>();
            });
            if (testServices is not null) builder.ConfigureTestServices(testServices);
        });
        factory.Services.GetRequiredService<BatchGatePilotService>().WaitForFlightsInTick = true;
        // AGT-3965: these tests pin the pre-merge batch gate, which only strict keeps;
        // a project without a stored strategy is fast and integrates post-merge.
        factory.Services.GetRequiredService<AgentStudio.Projects.ProjectSettingsService>()
            .SetTestingStrategy(ProjectName, TestingStrategies.Strict);
        return factory;
    }

    private protected sealed class PilotTimeProvider(Func<DateTimeOffset> now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now();
    }

    /// <summary>The gate host transport probe (AGT-3792); it never opens a connection.</summary>
    private protected sealed class ScriptedGateHostProbe : IGateHostProbe
    {
        private int _probes;

        public string? Host { get; set; }
        public Func<GateHostProbeResult> Answer { get; set; } = () => new GateHostProbeResult(true);
        public int Probes => Volatile.Read(ref _probes);

        public Task<GateHostProbeResult> ProbeAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref _probes);
            return Task.FromResult(Answer());
        }
    }

    private protected static string Git(string cwd, params string[] args)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = cwd,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"git {string.Join(' ', args)}: {error}");
        return output.Trim();
    }

    private static string GitWithInput(string cwd, byte[] input, params string[] args)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = cwd,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEndAsync();
        process.StandardInput.BaseStream.Write(input);
        process.StandardInput.Close();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"git {string.Join(' ', args)}: {error.Result}");
        return output.Result.Trim();
    }

    private protected sealed class CapturingLog : ILogger
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _entries = new();
        public IReadOnlyList<string> Entries => _entries.ToArray();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
            => _entries.Enqueue(formatter(state, exception));
    }

    private protected sealed class ErrorLog : ILoggerProvider, ILogger
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _entries = new();
        public System.Collections.Concurrent.ConcurrentQueue<string> IllegalBatchTransitions { get; } = new();
        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (exception?.GetBaseException() is BatchPhaseTransitionRefusedException
                { Refusal: BatchPhaseTransitionPolicy.IllegalTransition } refusal)
                IllegalBatchTransitions.Enqueue(refusal.Message);
            if (logLevel >= LogLevel.Error) _entries.Enqueue(formatter(state, exception) + " " + exception?.Message);
        }
        public void Dispose() { }
        public override string ToString() => string.Join(" | ", _entries);
    }

    private protected sealed class ScriptedGate : IBuildTestGateRunner
    {
        public Func<BuildTestGateRequest, BuildTestGateResult> Batch { get; set; }
            = _ => throw new InvalidOperationException("No batch gate result is scripted.");
        public Func<BuildTestGateRequest, BuildTestGateResult> Base { get; set; }
            = request => Green(request.ExpectedSha);
        public Func<BuildTestGateRequest, BuildTestGateResult> Fallback { get; set; }
            = _ => throw new InvalidOperationException("No per-task gate result is scripted.");
        /// <summary>
        /// The merge-into-develop gate of the publish step. Unset, it counts as
        /// a per-task gate as before.
        /// </summary>
        public Func<BuildTestGateRequest, BuildTestGateResult>? Merge { get; set; }
        public Func<BuildTestGateRequest, BuildTestGateResult> PreCheck { get; set; }
            = request => Green(request.ExpectedSha);
        public Func<BuildTestGateRequest, CancellationToken, Task<BuildTestGateResult>>? BatchAsync { get; set; }
        public Func<BuildTestGateRequest, CancellationToken, Task<BuildTestGateResult>>? FallbackAsync { get; set; }
        private int _batchRuns;
        private int _baseRuns;
        private int _fallbackRuns;
        private int _mergeRuns;
        private int _preCheckRuns;
        private readonly TaskCompletionSource _batchStarted =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _fallbackStarted =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int BatchRuns => Volatile.Read(ref _batchRuns);
        public int BaseRuns => Volatile.Read(ref _baseRuns);
        public int FallbackRuns => Volatile.Read(ref _fallbackRuns);
        public int MergeRuns => Volatile.Read(ref _mergeRuns);
        public int PreCheckRuns => Volatile.Read(ref _preCheckRuns);
        /// <summary>Completes when the first batch suite starts.</summary>
        public Task FirstBatchStarted => _batchStarted.Task.WaitAsync(HangGuard);
        /// <summary>Completes when the first per-task gate starts.</summary>
        public Task FirstFallbackStarted => _fallbackStarted.Task.WaitAsync(HangGuard);

        /// <summary>Every request in arrival order.</summary>
        public System.Collections.Concurrent.ConcurrentQueue<BuildTestGateRequest> Requests { get; } = new();
        public System.Collections.Concurrent.ConcurrentQueue<(BuildTestGateRequest Request, IReadOnlyList<string>? Paths)> SelectionInputs { get; } = new();

        public Task<BuildTestGateResult> RunAsync(BuildTestGateRequest request,
            IReadOnlyList<string>? changedFiles, BuildProfile? profile, PostStepMode mode,
            TimeSpan timeout, CancellationToken ct)
        {
            Requests.Enqueue(request);
            SelectionInputs.Enqueue((request, changedFiles));
            if (request.GateId == "batch-gate")
            {
                Interlocked.Increment(ref _batchRuns);
                _batchStarted.TrySetResult();
                return BatchAsync?.Invoke(request, ct) ?? Task.FromResult(Batch(request));
            }
            if (request.GateId == "batch-base")
            {
                Interlocked.Increment(ref _baseRuns);
                return Task.FromResult(Base(request));
            }
            if (Merge is not null && request.Executor == "merge-into-develop-build-gate")
            {
                Interlocked.Increment(ref _mergeRuns);
                return Task.FromResult(Merge(request));
            }
            if (request.GateId == "batch-pre-check")
            {
                Interlocked.Increment(ref _preCheckRuns);
                return Task.FromResult(PreCheck(request));
            }
            Interlocked.Increment(ref _fallbackRuns);
            _fallbackStarted.TrySetResult();
            return FallbackAsync?.Invoke(request, ct) ?? Task.FromResult(Fallback(request));
        }
    }

    private protected sealed class GitReadRecorder : AgentStudio.Git.IGitReadRequestObserver
    {
        public System.Collections.Concurrent.ConcurrentQueue<AgentStudio.Git.GitReadRequestRecord> Records { get; } = new();
        public void OnCompleted(AgentStudio.Git.GitReadRequestRecord record) => Records.Enqueue(record);
    }

    // The single per-task gate request's test level.
    private protected string? FallbackLevel()
        => Assert.Single(_gate.Requests, request => request.Executor == "batch-fallback").RequiredTestLevel;

    // The build-only level needs a non-test command to run: the integration
    // branch's project definition gains a build command.
    private protected void WithBuildStep()
    {
        Git(_repo, "checkout", "-q", "--detach", "refs/remotes/origin/develop");
        File.WriteAllText(Path.Combine(_repo, ".agent-studio", "project.yml"),
            "schemaVersion: 1\nstack: [custom]\ntoolVersions:\ncommands:\n"
            + "  prepare: .agent-studio/prepare\n  build: [echo build]\n  test: [echo test]\n"
            + "  lint:\ntestSuites:\ncachePaths:\ncapabilities: [linux]\nenvironment:\n");
        Git(_repo, "add", ".");
        Git(_repo, "commit", "-qm", "build step");
        Git(_repo, "push", "-q", "origin", "HEAD:develop");
        Git(_repo, "fetch", "-q", "origin");
    }

    // A disabled pilot hands every queued member to its per-task gate.
    private protected static void DisableBatchGate(WebApplicationFactory<Program> factory)
        => factory.Services.GetRequiredService<AgentStudio.Projects.ProjectSettingsService>()
            .SetBatchGate(ProjectName, new BatchGateFormationOptions(Enabled: false));

    // A code commit on top of origin's develop that is not published there.
    private protected string CodeCommit(string path)
    {
        Git(_repo, "checkout", "-q", "--detach", RemoteTip());
        Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(_repo, path))!);
        File.WriteAllText(Path.Combine(_repo, path), "class Code {}\n");
        Git(_repo, "add", ".");
        Git(_repo, "commit", "-qm", "code " + path);
        return Git(_repo, "rev-parse", "HEAD");
    }

    /// <summary>Publishes the result's patch on top of unrelated work, under another SHA.</summary>
    private protected string PublishPatchEquivalent(string resultSha)
    {
        Git(_repo, "checkout", "-q", "--detach", "origin/develop");
        File.WriteAllText(Path.Combine(_repo, "unrelated.txt"), "other published work\n");
        Git(_repo, "add", "unrelated.txt");
        Git(_repo, "commit", "-qm", "unrelated publication");
        Git(_repo, "cherry-pick", resultSha);
        Git(_repo, "push", "-q", "origin", "HEAD:develop");
        var tip = RemoteTip();
        Assert.NotEqual(resultSha, tip);
        return tip;
    }

    private protected TaskInfo Card(WebApplicationFactory<Program> factory, string key)
    {
        var scanner = factory.Services.GetRequiredService<TaskScannerService>();
        scanner.InvalidateCache();
        return scanner.FindJob(key, _watchPath)!;
    }

    // A merged member keeps every delivery SHA: the candidate merge has the
    // tip before it and the untouched result SHA as its exact parents, so the
    // result maps to that merge and no commit of the card is rewritten.
    private protected void AssertMergedMember(BatchGateStore store, string batchId, string runId,
        SeededMember member)
    {
        var replay = store.ReadReplay(batchId, member.Key);
        Assert.Equal("admitted", replay.Outcome);
        Assert.Equal("merge", replay.Strategy);
        var replacement = Assert.Single(replay.Replacements);
        Assert.Equal(member.ResultSha, replacement.OriginalSha);
        Assert.Equal(replay.TipAfterSha, replacement.RebasedSha);
        Assert.Equal($"{replay.TipAfterSha} {replay.TipBeforeSha} {member.ResultSha}",
            Git(_repo, "rev-list", "--parents", "-n", "1", replay.TipAfterSha!));
        Git(_origin, "merge-base", "--is-ancestor", member.ResultSha, "refs/heads/develop");
        var record = store.TryReadMember(batchId, member.Key, runId);
        Assert.NotNull(record);
        Assert.Equal([replay.TipAfterSha!], record!.ReplacementShas);
        AssertLane(member.Key, TaskStates.HumanReview);
        var task = JsonDocument.Parse(File.ReadAllText(Path.Combine(
            _watchPath, TaskStates.HumanReview, member.Key, "task.json"))).RootElement;
        Assert.All(task.GetProperty("commits").EnumerateArray(), commit =>
            Assert.False(commit.TryGetProperty("supersededBySha", out var by)
                && by.ValueKind == JsonValueKind.String));
        Assert.Contains(task.GetProperty("integrationRecords").EnumerateArray(), item =>
            item.GetProperty("classification").GetString() == "curated-mapping"
            && item.GetProperty("sourceSha").GetString() == member.ResultSha
            && item.GetProperty("integrationSha").GetString() == replay.TipAfterSha);
    }

    private protected bool TreeHas(string sha, string path)
        => Git(_repo, "ls-tree", "--name-only", sha, path).Length > 0;
}
