using System.Diagnostics;
using CodexCliRelease = AgentStudio.TaskServer.Contracts.CodexCliRelease;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// Drives the <see cref="ReviewDecisionOrchestrator"/> tick against a temp
/// workspace. The fast-model CLI is stubbed: tests inject the response the
/// orchestrator should "receive", then assert the lane transition, the
/// chat-log line, the decision-journal entry, and (for escalate) the
/// human-decision intake creation.
///
/// ADR-0025 routing: tasks land in <c>4-auto-review</c>; reissue moves
/// to <c>2-ready</c> at order 0 (the runner picks it next without
/// displacing a currently active job); accept-as-done and escalate
/// accept promotes to <c>5-human-review</c>, while escalation parks the
/// original card in <c>5e-escalated</c>.
/// </summary>
public partial class ReviewDecisionOrchestratorTests : IDisposable
{
    [Fact]
    public async Task Control_plane_keeps_legacy_code_reviews_off_the_api_host()
    {
        const string slug = "remote-review-only";
        SeedReviewJobWithNeedsInput(slug, "Which option should the task use?");
        var cliCalls = 0;
        var orchestrator = BuildOrchestrator(
            "[[ORCHESTRATOR_DECISION: action=reissue; reason=Use the recorded option.]]\n[[TASK_DONE]]",
            onCall: () => cliCalls++, controlPlaneOnly: true);

        await orchestrator.TickOnceAsync(_workspace, CancellationToken.None);
        var result = await orchestrator.ProcessCardAsync(_workspace, Project, slug, _watchPath, CancellationToken.None);

        Assert.Equal(PostProcessingCardStatus.Deferred, result.Status);
        Assert.Equal("remote-review-required", result.Reason);
        Assert.Equal(0, cliCalls);
        Assert.True(Directory.Exists(Path.Combine(_watchPath, TaskStates.AutoReview, slug)));
    }

    [Fact]
    public void RecentLogTruncation_PreservesTerminalAndDropsEarlyFailure()
    {
        var log = "Build FAILED.\n" + new string('x', 7_000) +
                  "\n67/67 tests passed.\n[[TASK_DONE]]\n[taskboard] CLI exited: status=completed, exitCode=0";

        var recent = ReviewDecisionOrchestrator.TruncateTail(log, 6_000);

        Assert.DoesNotContain("Build FAILED", recent);
        Assert.Contains("67/67 tests passed", recent);
        Assert.Contains("[[TASK_DONE]]", recent);
        Assert.Contains("exitCode=0", recent);
    }

    [Fact]
    public void ReviewBasis_SelectsLastSuccessfulRun_NotLaterLaunchFailure()
    {
        var runs = new[]
        {
            new RunRecord
            {
                Index = 1, Status = "completed", HeadShaBefore = "base", HeadShaAfter = "success",
            },
            new RunRecord
            {
                Index = 2, Status = "failed", HeadShaBefore = "success", HeadShaAfter = "success",
            },
        };

        var selected = ReviewDecisionOrchestrator.SelectAuthoritativeReviewRuns(runs);

        var run = Assert.Single(selected);
        Assert.Equal(1, run.Index);
        Assert.Equal("success", run.HeadShaAfter);
    }

    [Fact]
    public void LaunchFailure_AfterGradedSuccess_PreservesHumanReviewBasis()
    {
        var runs = new[]
        {
            new RunRecord { Index = 1, Status = "completed" },
            new RunRecord { Index = 2, Status = "failed" },
        };

        Assert.True(ProjectRunner.HasSuccessfulGradedRun(
            new[] { "code-review:grade-a" }, runs));
        Assert.False(ProjectRunner.HasSuccessfulGradedRun(
            Array.Empty<string>(), runs));
        Assert.False(ProjectRunner.HasSuccessfulGradedRun(
            new[] { "code-review:grade-a" }, new[] { new RunRecord { Status = "failed" } }));
    }

    private readonly string _workspace;
    private readonly string _watchPath;
    private readonly TimelineLog _timeline = new(NullLogger<TimelineLog>.Instance);
    private const string Project = "demo";
    private const string ReceiptPath = "backend/Other.cs";
    private const string ReceiptFailureVerdict =
        $"[[ASPECT_VERDICT: status=block; classification=quality-confirmed; summary=A write failure leaves the receipt marked complete in {ReceiptPath}.; evidence_checked={ReceiptPath} SaveReceipt; missing=The error branch must leave the receipt pending.]]\n[[TASK_DONE]]";

    public ReviewDecisionOrchestratorTests()
    {
        _workspace = Path.Combine(Path.GetTempPath(), "rdo-tests-" + Guid.NewGuid().ToString("N"));
        _watchPath = Path.Combine(_workspace, "projects", Project);
        foreach (var state in TaskStates.All)
        {
            Directory.CreateDirectory(Path.Combine(_watchPath, state));
        }
    }

    public void Dispose()
    {
        try { Directory.Delete(_workspace, recursive: true); } catch { /* best-effort */ }
    }

    [Fact]
    public async Task TickOnce_RecordsPendingCountForHeaderStatus()
    {
        SeedReviewJobWithDone("status-job", includeRunnerActiveClearedMarker: true);
        var statusSnapshot = new AutoReviewStatusSnapshot();
        var orchestrator = BuildOrchestratorWithAspects(
            aspectStub: _ => "[[ASPECT_VERDICT: status=pass; summary=ok]]\n[[TASK_DONE]]",
            statusSnapshot: statusSnapshot);

        await orchestrator.TickOnceAsync(_workspace, CancellationToken.None);

        var status = statusSnapshot.Read();
        Assert.Equal(1, status.Pending);
        Assert.Equal(5, status.AspectsRun);
    }

    private void SeedHumanReviewCard(string slug, IReadOnlyList<string> tags)
    {
        var dir = Path.Combine(_watchPath, TaskStates.HumanReview, slug);
        Directory.CreateDirectory(Path.Combine(dir, "logs"));
        var tagsJson = "[" + string.Join(",", tags.Select(t => $"\"{t}\"")) + "]";
        File.WriteAllText(Path.Combine(dir, "task.json"),
            $"{{\"id\":\"{slug}\",\"title\":\"{slug} title\",\"state\":\"{TaskStates.HumanReview}\",\"order\":1,\"agent\":\"claude\",\"tags\":{tagsJson}}}");
        File.WriteAllText(Path.Combine(dir, "prompt.md"), $"# {slug}\n");
        File.WriteAllText(Path.Combine(dir, "logs", "cli-output.log"),
            $"[12:00:00.000] [stdout] done{Environment.NewLine}");
    }

    private void SeedHumanReviewCardWithLog(string slug, string log)
    {
        var dir = Path.Combine(_watchPath, TaskStates.HumanReview, slug);
        Directory.CreateDirectory(Path.Combine(dir, "logs"));
        File.WriteAllText(Path.Combine(dir, "task.json"),
            $"{{\"id\":\"{slug}\",\"title\":\"{slug} title\",\"state\":\"{TaskStates.HumanReview}\",\"order\":1,\"agent\":\"claude\"}}");
        File.WriteAllText(Path.Combine(dir, "prompt.md"), $"# {slug}\n");
        File.WriteAllText(Path.Combine(dir, "logs", "cli-output.log"), log);
    }

    private string? OutcomeKind(string state, string slug)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["WatchPaths:0:Name"] = Project,
                ["WatchPaths:0:Path"] = _watchPath
            })
            .Build();
        var summary = new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config);
        var scanner = new TaskScannerService(config, NullLogger<TaskScannerService>.Instance, summary);
        return scanner.FindJob(slug, _watchPath)?.OutcomeIssue?.Kind;
    }

    private void AppendAcceptDecision(string slug, string reason)
    {
        ReviewDecisionLog.Append(_workspace, new ReviewDecisionRecord(
            CreatedAt: DateTime.UtcNow,
            JobId: slug,
            Project: Project,
            Kind: ReviewDecisionKind.AcceptAsDone,
            Reason: reason,
            Prompt: string.Empty,
            Response: string.Empty,
            FollowUp: string.Empty));
    }

    private static void SeedLocalReviewDelivery(string folder, string? repository = null)
    {
        var startedAt = new DateTime(2026, 11, 26, 10, 0, 0, DateTimeKind.Utc);
        File.WriteAllText(TaskPaths.SessionEventsLog(folder), System.Text.Json.JsonSerializer.Serialize(new SessionEvent
        {
            Ts = startedAt, Kind = "start", Status = "completed", Result = "done",
            FinishedAt = startedAt.AddMinutes(1), ExitCode = 0, CapturedSessionId = "local-session",
            HeadShaBefore = repository is null ? new string('0', 40) : RunRequiredGit(repository, "rev-parse develop"),
            HeadShaAfter = repository is null ? new string('a', 40) : RunRequiredGit(repository, "rev-parse HEAD"),
        }) + "\n");
        CompletionContentEvidence.StampLocalRun(folder);
    }

    private void SeedReviewJobWithDone(
        string slug,
        bool includeRunnerActiveClearedMarker = false,
        IReadOnlyList<string>? initialTags = null,
        string agent = CliTypes.Claude,
        string? mode = null,
        bool withLocalDelivery = true,
        string? repository = null)
    {
        var dir = Path.Combine(_watchPath, TaskStates.AutoReview, slug);
        Directory.CreateDirectory(Path.Combine(dir, "logs"));
        var tagsJson = initialTags is { Count: > 0 }
            ? ",\"tags\":[" + string.Join(",", initialTags.Select(t => $"\"{t}\"")) + "]"
            : string.Empty;
        var modeJson = string.IsNullOrWhiteSpace(mode)
            ? string.Empty
            : $",\"mode\":\"{mode}\"";
        File.WriteAllText(Path.Combine(dir, "task.json"),
            $"{{\"id\":\"{slug}\",\"title\":\"{slug} title\",\"state\":\"{TaskStates.AutoReview}\",\"order\":1,\"agent\":\"{agent}\",\"cliType\":\"{agent}\"{modeJson}{tagsJson}}}");
        File.WriteAllText(Path.Combine(dir, "prompt.md"), $"# {slug}\n\nDo the thing.\n");
        if (withLocalDelivery) SeedLocalReviewDelivery(dir, repository);
        var suffix = includeRunnerActiveClearedMarker
            ? $"[12:00:02.000] [orchestrator] [decision] Runner active state cleared: job moved out of 3-progress externally (3-progress -> 4-auto-review){Environment.NewLine}"
            : string.Empty;
        File.WriteAllText(Path.Combine(dir, "logs", "cli-output.log"),
            $"[12:00:00.000] [stdout] starting{Environment.NewLine}" +
            $"[12:00:01.000] [stdout] [[TASK_DONE]]{Environment.NewLine}" +
            suffix);
    }

    /// <summary>
    /// Seed a 4-auto-review card whose agent sentinel is already resolved by a
    /// trailing [orchestrator] follow-up line (the verdict-recorded state) and
    /// whose log mtime is aged 30 min past the stale-verdict grace window. This
    /// is the move-after-verdict failure shape: a verdict was journalled but the
    /// lane move never completed, leaving the card stuck.
    /// </summary>
    private void SeedResolvedReviewCardPastGrace(string slug)
    {
        var dir = Path.Combine(_watchPath, TaskStates.AutoReview, slug);
        Directory.CreateDirectory(Path.Combine(dir, "logs"));
        File.WriteAllText(Path.Combine(dir, "task.json"),
            $"{{\"id\":\"{slug}\",\"title\":\"{slug} title\",\"state\":\"{TaskStates.AutoReview}\",\"order\":1,\"agent\":\"claude\"}}");
        File.WriteAllText(Path.Combine(dir, "prompt.md"), $"# {slug}\n\nDo the thing.\n");
        var logPath = Path.Combine(dir, "logs", "cli-output.log");
        File.WriteAllText(logPath,
            $"[12:00:00.000] [stdout] starting{Environment.NewLine}" +
            $"[12:00:01.000] [stdout] [[TASK_DONE]]{Environment.NewLine}" +
            $"[12:00:30.000] [orchestrator] [decision] verdict recorded{Environment.NewLine}");
        File.SetLastWriteTimeUtc(logPath, DateTime.UtcNow.AddMinutes(-30));
    }

    private int ReadJobOrder(string state, string slug)
    {
        var jobJsonPath = Path.Combine(_watchPath, state, slug, "task.json");
        var json = System.Text.Json.JsonDocument.Parse(File.ReadAllText(jobJsonPath));
        if (json.RootElement.TryGetProperty("order", out var orderEl) &&
            orderEl.ValueKind == System.Text.Json.JsonValueKind.Number)
        {
            return orderEl.GetInt32();
        }
        return -1;
    }

    private List<string> ReadJobTags(string state, string slug)
    {
        var jobJsonPath = Path.Combine(_watchPath, state, slug, "task.json");
        var json = System.Text.Json.JsonDocument.Parse(File.ReadAllText(jobJsonPath));
        var tags = new List<string>();
        if (json.RootElement.TryGetProperty("tags", out var tagsEl) &&
            tagsEl.ValueKind == System.Text.Json.JsonValueKind.Array)
        {
            foreach (var t in tagsEl.EnumerateArray())
            {
                if (t.ValueKind == System.Text.Json.JsonValueKind.String)
                {
                    var s = t.GetString();
                    if (!string.IsNullOrWhiteSpace(s)) tags.Add(s!);
                }
            }
        }
        return tags;
    }

    private List<PostProcessingOutcomeRecord> ReadPostProcessingOutcomes(string state, string slug)
    {
        var path = Path.Combine(_watchPath, state, slug, PostProcessingOutcomeLog.FileName);
        Assert.True(File.Exists(path), $"missing {PostProcessingOutcomeLog.FileName} for {slug}");
        return File.ReadAllLines(path)
            .Where(line => !string.IsNullOrWhiteSpace(line))
            .Select(line => System.Text.Json.JsonSerializer.Deserialize<PostProcessingOutcomeRecord>(line, new System.Text.Json.JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true
            })!)
            .ToList();
    }

    private ReviewDecisionOrchestrator BuildOrchestratorWithAspects(
        Func<string, string> aspectStub,
        IReadOnlyList<string>? aspectRunners = null,
        AutoReviewStatusSnapshot? statusSnapshot = null,
        bool withTaskMutations = false,
        PipelineExecutionLog? pipelineLog = null,
        string? repository = null)
    {
        var dict = new Dictionary<string, string?>
        {
            ["TaskRepository"] = _workspace,
            ["WatchPaths:0:Name"] = Project,
            ["WatchPaths:0:Path"] = _watchPath,
            ["WatchPaths:0:RootPath"] = _watchPath,
            ["ReviewDecisionOrchestrator:Enabled"] = "true",
            ["ReviewDecisionOrchestrator:CallsPerHour"] = "100",
            ["ReviewDecisionOrchestrator:AspectsEnabled"] = "true"
        };
        if (repository is not null)
            dict["WatchPaths:0:RepositoryPath"] = repository;
        if (aspectRunners != null)
        {
            for (var i = 0; i < aspectRunners.Count; i++)
            {
                dict[$"ReviewDecisionOrchestrator:AspectRunners:{i}"] = aspectRunners[i];
            }
            if (aspectRunners.Count == 0)
            {
                // Force the section to exist as an empty array so the kill
                // switch path is tested. Configuration "exists" when any
                // child key is present; we sentinel-add and remove via a
                // placeholder so the section binds to an empty list.
                dict["ReviewDecisionOrchestrator:AspectRunners:0"] = string.Empty;
            }
        }
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(dict)
            .Build();
        var summary = new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config);
        var scanner = new TaskScannerService(config, NullLogger<TaskScannerService>.Instance, summary);
        var stateMachine = new TaskStateMachine(scanner, NullLogger<TaskStateMachine>.Instance);
        var chatLog = new OrchestratorChatLog(NullLogger<OrchestratorChatLog>.Instance);
        var prompts = new RuntimePromptService(config, NullLogger<RuntimePromptService>.Instance);
        var aspectRunner = new AspectRunnerService(prompts, NullLogger<AspectRunnerService>.Instance,
            pipelineLog: pipelineLog);
        aspectRunner.CliRunner = (aspectId, _, _, _, _, _) => Task.FromResult(aspectStub(aspectId));
        // No real wall-clock wait on the AGT-2021 environmental retry path.
        aspectRunner.VerdictRetryBackoff = _ => TimeSpan.Zero;
        var taskAccess = BuildTaskAccess(scanner, stateMachine, config);
        var orchestrator = new ReviewDecisionOrchestrator(
            scanner, stateMachine, taskAccess, chatLog, prompts, aspectRunner, statusSnapshot ?? new AutoReviewStatusSnapshot(), config,
            NullLogger<ReviewDecisionOrchestrator>.Instance,
            timeline: _timeline,
            sessions: new TaskSessionLog(scanner, NullLogger<TaskSessionLog>.Instance),
            git: repository is null ? null : new GitService(NullLogger<GitService>.Instance, scanner, config),
            pipelineLog: pipelineLog,
            taskMutations: withTaskMutations ? BuildTaskMutations(scanner, config) : null);
        return orchestrator;
    }

    private static TaskMutationService BuildTaskMutations(TaskScannerService scanner, IConfiguration config)
        => new(scanner, new ClientIdentityStore(config, NullLogger<ClientIdentityStore>.Instance), new ProjectRegistry(config, NullLogger<ProjectRegistry>.Instance), new TaskChangeNotifier(NullLogger<TaskChangeNotifier>.Instance), NullLogger<TaskMutationService>.Instance);

    private static AgentStudio.TaskAccess.TaskAccessService BuildTaskAccess(
        TaskScannerService scanner,
        TaskStateMachine stateMachine,
        IConfiguration config)
    {
        var indexCache = new TaskIndexCache(scanner, NullLogger<TaskIndexCache>.Instance, config);
        scanner.SetIndexCache(indexCache);
        var mutations = BuildTaskMutations(scanner, config);
        var git = new GitService(NullLogger<GitService>.Instance, scanner, config);
        var settings = new ProjectSettingsService(NullLogger<ProjectSettingsService>.Instance, config);
        var transitions = new TaskTransitionService(scanner, stateMachine, mutations, git, settings, NullLogger<TaskTransitionService>.Instance);
        return new AgentStudio.TaskAccess.TaskAccessService(
            scanner, mutations, stateMachine, transitions, indexCache,
            NullLogger<AgentStudio.TaskAccess.TaskAccessService>.Instance);
    }

    private void SeedProgressJob(string slug)
    {
        var dir = Path.Combine(_watchPath, TaskStates.Progress, slug);
        Directory.CreateDirectory(Path.Combine(dir, "logs"));
        File.WriteAllText(Path.Combine(dir, "task.json"),
            $"{{\"id\":\"{slug}\",\"title\":\"{slug} title\",\"state\":\"{TaskStates.Progress}\",\"order\":1,\"agent\":\"claude\"}}");
        File.WriteAllText(Path.Combine(dir, "prompt.md"), $"# {slug}\n\nDo the thing.\n");
    }

    private void SeedReviewJobWithoutCoreRun(string slug)
    {
        // A card placed in 4-auto-review with task.json + prompt.md but NO
        // logs/cli-output.log: the decomposition-bug fingerprint (a freshly
        // created sub-task that never ran a core agent run). 0 commits, no run.
        var dir = Path.Combine(_watchPath, TaskStates.AutoReview, slug);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "task.json"),
            $"{{\"id\":\"{slug}\",\"title\":\"{slug} title\",\"state\":\"{TaskStates.AutoReview}\",\"order\":1,\"agent\":\"claude\"}}");
        File.WriteAllText(Path.Combine(dir, "prompt.md"), $"# {slug}\n\nDo the thing.\n");
    }

    private void SeedReviewJobWithBlocked(string slug, string reason)
    {
        var dir = Path.Combine(_watchPath, TaskStates.AutoReview, slug);
        Directory.CreateDirectory(Path.Combine(dir, "logs"));
        File.WriteAllText(Path.Combine(dir, "task.json"),
            $"{{\"id\":\"{slug}\",\"title\":\"{slug} title\",\"state\":\"{TaskStates.AutoReview}\",\"order\":1,\"agent\":\"claude\"}}");
        File.WriteAllText(Path.Combine(dir, "prompt.md"), $"# {slug}\n\nDo the thing.\n");
        File.WriteAllText(Path.Combine(dir, "logs", "cli-output.log"),
            $"[12:00:00.000] [stdout] starting{Environment.NewLine}" +
            $"[12:00:01.000] [stdout] [[TASK_BLOCKED: {reason}]]{Environment.NewLine}");
    }

    private void SeedReviewJobWithoutSentinel(
        string slug,
        string title,
        string promptBody,
        bool includeRunnerActiveClearedMarker = true,
        IReadOnlyList<(string ShortSha, string Message)>? commits = null)
    {
        var dir = Path.Combine(_watchPath, TaskStates.AutoReview, slug);
        Directory.CreateDirectory(Path.Combine(dir, "logs"));
        var commitJson = commits == null || commits.Count == 0
            ? string.Empty
            : ",\"commits\":[" + string.Join(",", commits.Select(c =>
                $"{{\"sha\":\"{c.ShortSha}\",\"shortSha\":\"{c.ShortSha}\",\"message\":{System.Text.Json.JsonSerializer.Serialize(c.Message)},\"filesChanged\":1,\"files\":[],\"at\":\"2026-06-01T00:00:00Z\"}}")) + "]";
        File.WriteAllText(Path.Combine(dir, "task.json"),
            $"{{\"id\":\"{slug}\",\"title\":{System.Text.Json.JsonSerializer.Serialize(title)},\"state\":\"{TaskStates.AutoReview}\",\"order\":1,\"agent\":\"claude\"{commitJson}}}");
        File.WriteAllText(Path.Combine(dir, "prompt.md"), promptBody);
        var suffix = includeRunnerActiveClearedMarker
            ? $"[12:00:02.000] [orchestrator] [decision] Runner active state cleared: job moved out of 3-progress externally (3-progress -> 4-auto-review){Environment.NewLine}"
            : string.Empty;
        // No terminal sentinel anywhere - just prose plus the technical
        // "Runner active state cleared" bookkeeping marker that does not
        // resolve anything. This is the heuristic-done / Unknown-completed
        // shape that requirement 4 must not treat as silently completed.
        File.WriteAllText(Path.Combine(dir, "logs", "cli-output.log"),
            $"[12:00:00.000] [stdout] starting{Environment.NewLine}" +
            $"[12:00:01.000] [stdout] I think the work is finished, everything looks good.{Environment.NewLine}" +
            suffix);
    }

    private void AppendReissueDecision(string slug, string reason)
    {
        ReviewDecisionLog.Append(_workspace, new ReviewDecisionRecord(
            CreatedAt: DateTime.UtcNow,
            JobId: slug,
            Project: Project,
            Kind: ReviewDecisionKind.Reissue,
            Reason: reason,
            Prompt: string.Empty,
            Response: string.Empty,
            FollowUp: string.Empty));
    }

    private void SeedReviewJobWithNoOp(string slug, string title, string promptBody)
    {
        var dir = Path.Combine(_watchPath, TaskStates.AutoReview, slug);
        Directory.CreateDirectory(Path.Combine(dir, "logs"));
        File.WriteAllText(Path.Combine(dir, "task.json"),
            $"{{\"id\":\"{slug}\",\"title\":{System.Text.Json.JsonSerializer.Serialize(title)},\"state\":\"{TaskStates.AutoReview}\",\"order\":1,\"agent\":\"claude\"}}");
        File.WriteAllText(Path.Combine(dir, "prompt.md"), promptBody);
        File.WriteAllText(Path.Combine(dir, "logs", "cli-output.log"),
            $"[12:00:00.000] [stdout] starting{Environment.NewLine}" +
            $"[12:00:01.000] [stdout] [[TASK_NOOP]]{Environment.NewLine}");
    }

    private void SeedReviewJobWithDoubleNoProgressNoOp(string slug, string title, string promptBody)
    {
        var dir = Path.Combine(_watchPath, TaskStates.AutoReview, slug);
        Directory.CreateDirectory(Path.Combine(dir, "logs"));
        File.WriteAllText(Path.Combine(dir, "task.json"),
            $"{{\"id\":\"{slug}\",\"title\":{System.Text.Json.JsonSerializer.Serialize(title)},\"state\":\"{TaskStates.AutoReview}\",\"order\":1,\"agent\":\"codex\"}}");
        File.WriteAllText(Path.Combine(dir, "prompt.md"), promptBody);
        File.WriteAllText(Path.Combine(dir, "logs", "cli-output.log"),
            $"[12:00:00.000] [stdout] {{\"type\":\"thread.started\",\"thread_id\":\"test-session\"}}{Environment.NewLine}" +
            $"[12:00:01.000] [stdout] {{\"type\":\"turn.started\"}}{Environment.NewLine}" +
            $"[12:00:02.000] [stdout] {{\"type\":\"item.completed\",\"item\":{{\"type\":\"agent_message\",\"text\":\"[[TASK_NOOP]]\"}}}}{Environment.NewLine}" +
            $"[12:00:02.001] [stdout] [[TASK_NOOP]]{Environment.NewLine}" +
            $"[12:00:30.000] [orchestrator] [reissue] Decision: reissue (NOOP recovery). Reason: Agent emitted [[TASK_NOOP]] but the task description is real; reissuing with sharpened framing.{Environment.NewLine}" +
            $"[12:01:00.000] [stdout] {{\"type\":\"turn.started\"}}{Environment.NewLine}" +
            $"[12:01:01.000] [stdout] {{\"type\":\"item.completed\",\"item\":{{\"type\":\"agent_message\",\"text\":\"[[TASK_NOOP]]\"}}}}{Environment.NewLine}" +
            $"[12:01:01.001] [stdout] [[TASK_NOOP]]{Environment.NewLine}");
    }

    private string TaskPathLog(string state, string slug) =>
        Path.Combine(_watchPath, state, slug, "logs", "cli-output.log");

    private string ReadCliLog(string state, string slug) =>
        File.ReadAllText(TaskPathLog(state, slug));

    private List<TimelineEvent> ReadTimeline(string state, string slug) =>
        _timeline.ReadAll(Path.Combine(_watchPath, state, slug));

    private void SeedReviewJobWithNeedsInput(string slug, string reason)
    {
        var dir = Path.Combine(_watchPath, TaskStates.AutoReview, slug);
        Directory.CreateDirectory(Path.Combine(dir, "logs"));
        File.WriteAllText(Path.Combine(dir, "task.json"),
            $"{{\"id\":\"{slug}\",\"title\":\"{slug} title\",\"state\":\"{TaskStates.AutoReview}\",\"order\":1,\"agent\":\"claude\"}}");
        File.WriteAllText(Path.Combine(dir, "prompt.md"), $"# {slug}\n\nDo the thing.\n");
        File.WriteAllText(Path.Combine(dir, "logs", "cli-output.log"),
            $"[12:00:00.000] [stdout] starting{Environment.NewLine}" +
            $"[12:00:01.000] [stdout] [[TASK_NEEDS_INPUT: {reason}]]{Environment.NewLine}");
    }

    private ReviewDecisionRecord ReadOnlyDecisionRecord()
    {
        var records = ReviewDecisionLog.ReadAll(_workspace, Project);
        Assert.Single(records);
        return records[0];
    }

    private sealed class RecordingDecisionOneShot(string reply) : ICliOneShot
    {
        public string CliType => CliTypes.Codex;
        public CliOneShotRequest? Request { get; private set; }

        public Task<CliOneShotResult> RunAsync(CliOneShotRequest request, CancellationToken ct)
        {
            Request = request;
            var result = new CliOneShotResult(true, 0, "", "", TimeSpan.Zero, reply, null, null,
                new(), null);
            return Task.FromResult(result);
        }
    }

    private ReviewDecisionOrchestrator BuildOrchestrator(
        string cliResponse,
        Action? onCall = null,
        OrchestratorChatLog? chatLogOverride = null,
        string? reviewCli = null,
        AttemptAuthorityService? attemptAuthority = null,
        bool withDecisionRequests = false,
        CliOneShotRegistry? oneShots = null,
        string? decisionEffort = null,
        bool controlPlaneOnly = false)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = _workspace,
                ["Security:ControlPlaneOnly"] = controlPlaneOnly.ToString(),
                ["WatchPaths:0:Name"] = Project,
                ["WatchPaths:0:Path"] = _watchPath,
                ["WatchPaths:0:RootPath"] = _watchPath,
                ["ReviewDecisionOrchestrator:Enabled"] = "true",
                ["ReviewDecisionOrchestrator:CallsPerHour"] = "100",
                ["ReviewDecisionOrchestrator:Cli"] = reviewCli ?? CliTypes.Codex,
                ["ReviewDecisionOrchestrator:ThinkingLevel"] = decisionEffort,
            })
            .Build();
        var summary = new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config);
        var scanner = new TaskScannerService(config, NullLogger<TaskScannerService>.Instance, summary);
        var stateMachine = new TaskStateMachine(scanner, NullLogger<TaskStateMachine>.Instance);
        var chatLog = chatLogOverride ?? new OrchestratorChatLog(NullLogger<OrchestratorChatLog>.Instance);
        var prompts = new RuntimePromptService(config, NullLogger<RuntimePromptService>.Instance);
        var aspectRunner = new AspectRunnerService(prompts, NullLogger<AspectRunnerService>.Instance);
        var statusSnapshot = new AutoReviewStatusSnapshot();
        var taskAccess = BuildTaskAccess(scanner, stateMachine, config);
        var decisionRequests = withDecisionRequests
            ? new DecisionCardRequests(scanner,
                new TaskMutationService(scanner,
                    new ClientIdentityStore(config, NullLogger<ClientIdentityStore>.Instance),
                    new ProjectRegistry(config, NullLogger<ProjectRegistry>.Instance),
                    new TaskChangeNotifier(NullLogger<TaskChangeNotifier>.Instance),
                    NullLogger<TaskMutationService>.Instance, _timeline),
                NullLogger<DecisionCardRequests>.Instance)
            : null;
        var orchestrator = new ReviewDecisionOrchestrator(
            scanner, stateMachine, taskAccess, chatLog, prompts, aspectRunner, statusSnapshot, config,
            NullLogger<ReviewDecisionOrchestrator>.Instance,
            timeline: _timeline,
            attemptAuthority: attemptAuthority,
            decisionRequests: decisionRequests,
            oneShotRegistry: oneShots);
        orchestrator.CliRunner = (_, _) =>
        {
            onCall?.Invoke();
            return Task.FromResult(cliResponse);
        };
        return orchestrator;
    }
}

/// <summary>
/// Test double that records every <see cref="OrchestratorChatLog.Append"/>
/// call and the <see cref="TaskInfo.FolderPath"/> at write time. Used to
/// assert the firing-order rule: operator-facing decision notifications
/// must only fire after the lane move has succeeded, never while the job
/// is still in the source lane.
/// </summary>
internal sealed class RecordingChatLog : OrchestratorChatLog
{
    public RecordingChatLog() : base(NullLogger<OrchestratorChatLog>.Instance) { }

    public List<RecordedCall> Calls { get; } = new();

    public override bool Append(TaskInfo info, OrchestratorMessageKind kind, string text, ICollection<CliOutputLine>? liveBuffer = null)
    {
        Calls.Add(new RecordedCall(kind, info?.FolderPath ?? string.Empty, text));
        return base.Append(info!, kind, text, liveBuffer);
    }

    internal record RecordedCall(OrchestratorMessageKind Kind, string FolderPath, string Text);
}
