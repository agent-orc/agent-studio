using AgentStudio.TaskServer.Contracts;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-2850 regression. 16.09.2026: a finished remote run uploaded its result,
/// the Haiku summary one-shot sat in the host load throttle until the upload
/// request was aborted, and the resulting <c>TaskCanceledException</c> turned a
/// delivered run into a requeued one. The delivered result must survive a
/// cancelled summary: the runner is acknowledged, the card carries a pending
/// summary, and a later retry makes the summary real - even after the card has
/// moved on to its review lane.
/// </summary>
public sealed class RemoteResultFinalizationServiceTests : IDisposable
{
    private readonly string _root;
    private readonly string _progressFolder;

    public RemoteResultFinalizationServiceTests()
    {
        _root = Path.Combine(
            Path.GetTempPath(),
            "remote-result-finalization-tests",
            Guid.NewGuid().ToString("N"));
        _progressFolder = Path.Combine(_root, TaskStates.Progress, "AGT-2850");
        Directory.CreateDirectory(Path.Combine(_progressFolder, "logs"));
        File.WriteAllText(
            Path.Combine(_progressFolder, "logs", "cli-output.log"),
            """
            [2026-09-16T13:40:00Z] [stdout] Implemented and verified.
            [2026-09-16T13:48:00Z] [stdout] [[TASK_DONE]]
            [2026-09-16T13:48:01Z] [stdout] [taskboard] claude CLI exited: status=completed, exitCode=0, duration=1180.0s

            """);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (Exception) { /* best-effort cleanup of an isolated test folder */ }
    }

    [Fact]
    public async Task Cancelled_summary_still_acknowledges_the_result_and_a_later_retry_succeeds()
    {
        var oneShot = new ScriptedSummaryOneShot(
            SummaryAttempt.Throws(new TaskCanceledException("A task was canceled.")),
            SummaryAttempt.Throws(new TaskCanceledException("A task was canceled.")),
            SummaryAttempt.Throws(new TaskCanceledException("A task was canceled.")),
            SummaryAttempt.Succeeds());
        var scanner = new MutableScanner(Task(_progressFolder, TaskStates.Progress));
        var timeline = new TimelineLog(NullLogger<TimelineLog>.Instance);
        var service = Service(oneShot, scanner, timeline, new StubLoadGate(throttled: false));

        var plan = await service.FinalizeForAcknowledgementAsync(scanner.Single);

        // The delivered result is acknowledged; only the summary is owed.
        Assert.Equal(ResultSummaryDelivery.Degraded, plan.Delivery);
        Assert.False(plan.Generated);
        Assert.False(plan.CommitStatusDocument);
        Assert.True(plan.ScheduleRetry);
        Assert.StartsWith("degraded:", plan.ResultDocumentStatus);
        Assert.Contains("canceled", plan.ResultDocumentStatus!, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(Path.Combine(_progressFolder, "status.md")));

        var pending = Assert.Single(service.Pending);
        Assert.Equal("AGT-2850", pending.TaskKey);
        var pendingRow = Assert.Single(
            timeline.ReadAll(_progressFolder),
            row => row.Kind == TimelineEventKinds.ResultSummaryPending);
        Assert.StartsWith("Summary pending (degraded:", pendingRow.Summary);

        // The run completed, so the card left Progress for 4-auto-review before
        // the retry came due. The retry has to find the card's CURRENT folder.
        var reviewFolder = MoveTo(TaskStates.AutoReview);
        scanner.Replace(Task(reviewFolder, TaskStates.AutoReview));

        var recovered = await service.RunDueRetriesAsync(DateTime.UtcNow.AddMinutes(10));

        Assert.Equal(1, recovered);
        Assert.Empty(service.Pending);
        Assert.Equal(4, oneShot.SummaryCalls);
        var status = await File.ReadAllTextAsync(Path.Combine(reviewFolder, "status.md"));
        Assert.Contains("- Result: Success", status, StringComparison.Ordinal);
        Assert.DoesNotContain(
            TaskTransitionService.ResultScaffoldMarker,
            status,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_throttled_host_defers_the_summary_without_spending_a_one_shot()
    {
        var oneShot = new ScriptedSummaryOneShot(SummaryAttempt.Succeeds());
        var scanner = new MutableScanner(Task(_progressFolder, TaskStates.Progress));
        var timeline = new TimelineLog(NullLogger<TimelineLog>.Instance);
        var gate = new StubLoadGate(throttled: true);
        var service = Service(oneShot, scanner, timeline, gate);

        var plan = await service.FinalizeForAcknowledgementAsync(scanner.Single);

        Assert.Equal(ResultSummaryDelivery.Pending, plan.Delivery);
        Assert.Equal("pending:load-throttle", plan.ResultDocumentStatus);
        Assert.True(plan.ScheduleRetry);
        Assert.Equal(0, oneShot.SummaryCalls);
        Assert.Single(service.Pending);
        Assert.Equal(
            "Summary pending (load throttle)",
            Assert.Single(
                timeline.ReadAll(_progressFolder),
                row => row.Kind == TimelineEventKinds.ResultSummaryPending).Summary);

        // Still saturated: every due pass re-defers without burning the budget,
        // so a long saturation window cannot abandon the owed summary.
        for (var pass = 1; pass <= RemoteResultFinalizationService.DefaultMaxRetries + 2; pass++)
        {
            Assert.Equal(0, await service.RunDueRetriesAsync(DateTime.UtcNow.AddMinutes(10 * pass)));
            Assert.Equal(0, oneShot.SummaryCalls);
            Assert.Equal(0, Assert.Single(service.Pending).Attempts);
        }

        gate.Throttled = false;
        Assert.Equal(1, await service.RunDueRetriesAsync(DateTime.UtcNow.AddHours(4)));
        Assert.Empty(service.Pending);
        Assert.Contains(
            "- Result: Success",
            await File.ReadAllTextAsync(Path.Combine(_progressFolder, "status.md")),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task Quota_deferral_survives_restart_and_acknowledgement_reuses_the_pair()
    {
        var oneShot = new ScriptedSummaryOneShot(SummaryAttempt.Succeeds());
        var scanner = new MutableScanner(Task(_progressFolder, TaskStates.Progress));
        var timeline = new TimelineLog(NullLogger<TimelineLog>.Instance);
        var gate = new StubLoadGate(throttled: false);
        var selection = new CapacitySelection();
        var sha = new string('a', 40);
        var service = Service(oneShot, scanner, timeline, gate, selection);

        Assert.Equal(ResultSummaryDelivery.Pending,
            (await service.FinalizeForAcknowledgementAsync(scanner.Single, resultSha: sha)).Delivery);
        selection.RetryAtUtc = Assert.Single(service.Pending).NextAttemptUtc.AddMinutes(5);
        Assert.Equal(ResultSummaryDelivery.Pending,
            (await service.FinalizeForAcknowledgementAsync(scanner.Single, resultSha: sha)).Delivery);
        Assert.Single(service.Pending);
        Assert.Equal(0, selection.Dispatches);
        Assert.Equal(0, oneShot.SummaryCalls);

        var root = MoveTo(TaskStates.AutoReview);
        scanner.Replace(Task(root, TaskStates.AutoReview));
        var dueAt = Assert.Single(service.Pending).NextAttemptUtc;
        Assert.Equal(selection.RetryAtUtc, dueAt);
        service = Service(oneShot, scanner, timeline, gate, selection);
        for (var pass = 1; pass <= 7; pass++)
            Assert.Equal(0, await service.RunDueRetriesAsync(dueAt.AddMinutes(10 * pass)));
        Assert.Equal(0, Assert.Single(service.Pending).Attempts);
        Assert.Equal(0, selection.Dispatches);

        selection.Admissible = true;
        Assert.Equal(1, await service.RunDueRetriesAsync(dueAt.AddHours(4)));
        Assert.Equal(1, oneShot.SummaryCalls);
        Assert.Equal(1, selection.Dispatches);
        Assert.Empty(service.Pending);

        var status = File.ReadAllText(Path.Combine(root, "status.md"));
        Assert.Equal(sha, SummaryAssessmentStore.ReadFor(root, status)?.EvidenceVersion?.ResultSha);
        gate.Throttled = true;
        service = Service(oneShot, scanner, timeline, gate, selection);
        Assert.True((await service.FinalizeForAcknowledgementAsync(scanner.Single, resultSha: sha)).Generated);
        Assert.Equal(1, selection.Dispatches);
        Assert.Equal(1, oneShot.SummaryCalls);
    }

    [Fact]
    public async Task Quota_refused_at_dispatch_honors_retry_times_and_recovers_after_owner_notification()
    {
        var oneShot = new ScriptedSummaryOneShot(SummaryAttempt.Succeeds());
        var scanner = new MutableScanner(Task(_progressFolder, TaskStates.Progress));
        using var timeline = new TimelineLog(NullLogger<TimelineLog>.Instance);
        var gate = new StubLoadGate(throttled: false);
        var selection = new CapacitySelection { PreviewAdmissible = true };
        var service = Service(oneShot, scanner, timeline, gate, selection);

        var plan = await service.FinalizeForAcknowledgementAsync(scanner.Single);

        Assert.Equal(ResultSummaryDelivery.Pending, plan.Delivery);
        Assert.Equal(1, selection.Dispatches);
        Assert.Equal(0, oneShot.SummaryCalls);

        var start = Assert.Single(service.Pending).NextAttemptUtc;
        var firstRetry = start.AddHours(1);
        selection.RetryAtUtc = firstRetry;
        Assert.Equal(0, await service.RunDueRetriesAsync(start));
        Assert.Equal(firstRetry, Assert.Single(service.Pending).NextAttemptUtc);
        Assert.Equal(2, selection.Dispatches);

        service = Service(oneShot, scanner, timeline, gate, selection);
        Assert.Equal(0, await service.RunDueRetriesAsync(start.AddMinutes(5)));
        Assert.DoesNotContain(timeline.ReadAll(_progressFolder),
            row => row.Details?.ContainsKey("ownerAction") == true);
        Assert.Equal(0, await service.RunDueRetriesAsync(start.AddMinutes(20)));
        Assert.Equal(2, selection.Dispatches);
        Assert.Equal(firstRetry, Assert.Single(service.Pending).NextAttemptUtc);
        var ownerAction = Assert.Single(timeline.ReadAll(_progressFolder),
            row => row.Details?.ContainsKey("ownerAction") == true);
        Assert.Equal(TimelineEventKinds.ResultSummaryPending, ownerAction.Kind);
        Assert.Contains("quota", ownerAction.Summary, StringComparison.OrdinalIgnoreCase);

        service = Service(oneShot, scanner, timeline, gate, selection);
        var dueAt = firstRetry;
        for (var pass = 1; pass <= RemoteResultFinalizationService.DefaultMaxRetries + 2; pass++)
        {
            selection.RetryAtUtc = dueAt.AddMinutes(5);
            Assert.Equal(0, await service.RunDueRetriesAsync(dueAt));
            var pending = Assert.Single(service.Pending);
            Assert.Equal(0, pending.Attempts);
            Assert.Equal(selection.RetryAtUtc, pending.NextAttemptUtc);
            Assert.Equal(pass + 2, selection.Dispatches);
            dueAt = pending.NextAttemptUtc;
        }
        Assert.Equal(0, oneShot.SummaryCalls);
        Assert.Single(timeline.ReadAll(_progressFolder), row => row.Details?.ContainsKey("ownerAction") == true);

        selection.Admissible = true;
        Assert.Equal(1, await service.RunDueRetriesAsync(dueAt));
        Assert.Equal(1, oneShot.SummaryCalls);
        Assert.Empty(service.Pending);
        Assert.False(File.Exists(Path.Combine(TaskPaths.LogsDir(_progressFolder),
            RemoteResultFinalizationService.PendingFileName)));
        Assert.Contains("- Result: Success", File.ReadAllText(Path.Combine(_progressFolder, "status.md")));
    }

    [Fact]
    public async Task A_failed_model_attempt_still_spends_budget_when_the_next_call_is_deferred()
    {
        var maxRetries = RemoteResultFinalizationService.DefaultMaxRetries;
        var oneShot = new ScriptedSummaryOneShot(Enumerable.Repeat(
            SummaryAttempt.Throws(new InvalidOperationException("Summary model failed.")), maxRetries).ToArray());
        var scanner = new MutableScanner(Task(_progressFolder, TaskStates.Progress));
        using var timeline = new TimelineLog(NullLogger<TimelineLog>.Instance);
        var selection = new CapacitySelection
        {
            PreviewAdmissible = true,
            DispatchAdmissible = dispatch => dispatch % 2 == 0,
        };
        var service = Service(oneShot, scanner, timeline, new StubLoadGate(throttled: false), selection);

        Assert.Equal(ResultSummaryDelivery.Pending,
            (await service.FinalizeForAcknowledgementAsync(scanner.Single)).Delivery);
        for (var attempt = 1; attempt <= maxRetries; attempt++)
        {
            var pending = Assert.Single(service.Pending);
            Assert.Equal(attempt - 1, pending.Attempts);
            Assert.Equal(0, await service.RunDueRetriesAsync(pending.NextAttemptUtc));
            Assert.Equal(attempt, oneShot.SummaryCalls);
        }

        Assert.Empty(service.Pending);
        Assert.False(File.Exists(Path.Combine(_progressFolder, "status.md")));
    }

    [Fact]
    public async Task Due_retry_reuses_pair_published_while_the_summary_was_pending()
    {
        var oneShot = new ScriptedSummaryOneShot(SummaryAttempt.Succeeds());
        var scanner = new MutableScanner(Task(_progressFolder, TaskStates.Progress));
        var timeline = new TimelineLog(NullLogger<TimelineLog>.Instance);
        var gate = new StubLoadGate(throttled: true);
        var sha = new string('a', 40);
        var pending = Service(oneShot, scanner, timeline, gate);
        var plan = await pending.FinalizeForAcknowledgementAsync(scanner.Single, resultSha: sha);
        Assert.Equal(ResultSummaryDelivery.Pending, plan.Delivery);
        var dueAt = Assert.Single(pending.Pending).NextAttemptUtc;
        var publisher = new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance,
            new ConfigurationBuilder().Build(), new RuntimePromptService(new ConfigurationBuilder().Build(),
                NullLogger<RuntimePromptService>.Instance), oneShotRegistry: new CliOneShotRegistry([oneShot]));
        Assert.True((await publisher.FinalizeAsync(scanner.Single, resultSha: sha)).Generated);
        Assert.Equal(1, oneShot.SummaryCalls);

        Assert.Equal(1, await pending.RunDueRetriesAsync(dueAt));
        Assert.Empty(pending.Pending);
        Assert.Equal(1, oneShot.SummaryCalls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Admission_attention_checks_for_a_published_pair_for_the_pending_evidence(bool matchingEvidence)
    {
        var oneShot = new ScriptedSummaryOneShot(SummaryAttempt.Succeeds());
        var scanner = new MutableScanner(Task(_progressFolder, TaskStates.Progress));
        using var timeline = new TimelineLog(NullLogger<TimelineLog>.Instance);
        var gate = new StubLoadGate(throttled: false);
        var selection = new CapacitySelection { PreviewAdmissible = true };
        var sha = new string('a', 40);
        var configuration = new ConfigurationBuilder().Build();
        var publisher = new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance,
            configuration, new RuntimePromptService(configuration, NullLogger<RuntimePromptService>.Instance),
            oneShotRegistry: new CliOneShotRegistry([oneShot]));

        if (!matchingEvidence)
        {
            Assert.True((await publisher.FinalizeAsync(scanner.Single, resultSha: sha)).Generated);
            File.AppendAllText(TaskPaths.CliOutputLog(_progressFolder), "[stdout] Additional run evidence.\n");
        }

        var service = Service(oneShot, scanner, timeline, gate, selection);
        Assert.Equal(ResultSummaryDelivery.Pending,
            (await service.FinalizeForAcknowledgementAsync(scanner.Single, resultSha: sha)).Delivery);
        var firstRetry = Assert.Single(service.Pending).NextAttemptUtc;
        var retryAt = firstRetry.AddHours(1);
        selection.RetryAtUtc = retryAt;
        Assert.Equal(0, await service.RunDueRetriesAsync(firstRetry));
        Assert.Equal(retryAt, Assert.Single(service.Pending).NextAttemptUtc);

        if (matchingEvidence)
            Assert.True((await publisher.FinalizeAsync(scanner.Single, resultSha: sha)).Generated);

        service = Service(oneShot, scanner, timeline, gate, selection);
        var recovered = await service.RunDueRetriesAsync(retryAt.AddMinutes(-30));
        var ownerActions = timeline.ReadAll(_progressFolder)
            .Where(row => row.Details?.ContainsKey("ownerAction") == true).ToList();
        var pendingPath = Path.Combine(TaskPaths.LogsDir(_progressFolder), RemoteResultFinalizationService.PendingFileName);
        if (matchingEvidence)
        {
            Assert.Empty(ownerActions);
            Assert.Equal(1, recovered);
            Assert.Empty(service.Pending);
            Assert.False(File.Exists(pendingPath));
        }
        else
        {
            Assert.Single(ownerActions);
            Assert.Equal(0, recovered);
            Assert.Equal(retryAt, Assert.Single(service.Pending).NextAttemptUtc);
            Assert.True(File.Exists(pendingPath));
        }
        Assert.Equal(2, selection.Dispatches);
        Assert.Equal(1, oneShot.SummaryCalls);
    }

    [Fact]
    public async Task A_refused_summary_input_is_neither_retried_nor_queued()
    {
        var refusal = OrchestratorPromptBoundary.FailurePrefix + "oversize-orchestrator-prompt";
        var oneShot = new ScriptedSummaryOneShot(
            SummaryAttempt.Throws(new InvalidOperationException(refusal)),
            SummaryAttempt.Succeeds());
        var scanner = new MutableScanner(Task(_progressFolder, TaskStates.Progress));
        var timeline = new TimelineLog(NullLogger<TimelineLog>.Instance);
        var service = Service(oneShot, scanner, timeline, new StubLoadGate(throttled: false));

        var plan = await service.FinalizeForAcknowledgementAsync(scanner.Single);

        Assert.Equal(ResultSummaryDelivery.Degraded, plan.Delivery);
        Assert.False(plan.ScheduleRetry);
        Assert.Equal("degraded:" + refusal, plan.ResultDocumentStatus);
        Assert.Equal(1, oneShot.SummaryCalls);
        Assert.Empty(service.Pending);
        Assert.Equal(
            "Summary degraded (input refused: " + refusal + ")",
            Assert.Single(
                timeline.ReadAll(_progressFolder),
                row => row.Kind == TimelineEventKinds.ResultSummaryPending).Summary);
        Assert.Equal(0, await service.RunDueRetriesAsync(DateTime.MaxValue));
        Assert.Equal(1, oneShot.SummaryCalls);
    }

    /// <summary>AGT-5597: storing a delivery checks its picture pairs, also when no summary could be written.</summary>
    [Fact]
    public async Task An_invalid_picture_pairs_file_is_named_in_the_log_of_the_card()
    {
        var results = Directory.CreateDirectory(Path.Combine(_progressFolder, "results"));
        File.WriteAllText(Path.Combine(results.FullName, "picture-pairs.json"), "{ \"pairs\": 1 }");
        var scanner = new MutableScanner(Task(_progressFolder, TaskStates.Progress));
        var timeline = new TimelineLog(NullLogger<TimelineLog>.Instance);
        using var files = new TaskArtifactFixture();
        var pairs = new PicturePairService(
            new ScreenshotIndexService(files.Scanner, NullLogger<ScreenshotIndexService>.Instance),
            files.Scanner, timeline, NullLogger<PicturePairService>.Instance);
        var service = Service(new ScriptedSummaryOneShot(SummaryAttempt.Succeeds()), scanner, timeline,
            new StubLoadGate(throttled: false), picturePairs: pairs);

        await service.FinalizeForAcknowledgementAsync(scanner.Single);
        await service.FinalizeLocalAsync(scanner.Single, null);

        Assert.StartsWith("results/picture-pairs.json was ignored: it does not match the schema", Assert.Single(
            timeline.ReadAll(_progressFolder), row => row.Kind == TimelineEventKinds.PicturePairsIgnored).Summary);
    }

    private string MoveTo(string state)
    {
        var target = Path.Combine(_root, state, "AGT-2850");
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        Directory.Move(_progressFolder, target);
        return target;
    }

    private static TaskInfo Task(string folderPath, string state) => new()
    {
        Id = "AGT-2850",
        TaskKey = "AGT-2850",
        Key = "AGT-2850",
        Title = "A degraded result summary must not lose a delivered run",
        TaskType = "bugfix",
        Mode = TaskModes.Coding,
        State = state,
        FolderPath = folderPath,
        WatchPath = Path.GetDirectoryName(Path.GetDirectoryName(folderPath))!,
        ProjectName = "agent-runner-01",
    };

    private static RemoteResultFinalizationService Service(
        ICliOneShot oneShot,
        ITaskScanner scanner,
        TimelineLog timeline,
        ILoadThrottleGate gate,
        IModelSelectionService? selection = null,
        PicturePairService? picturePairs = null)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["PromptTemplates:RuntimePath"] = Path.Combine(
                    Directory.GetCurrentDirectory(),
                    "prompts",
                    "runtime"),
                ["SummaryGeneration:FinalizationMaxAttempts"] = "3",
                ["SummaryGeneration:AcknowledgementBudgetSeconds"] = "30",
            })
            .Build();
        var summaries = new SummaryGenerationService(
            NullLogger<SummaryGenerationService>.Instance,
            configuration,
            new RuntimePromptService(configuration, NullLogger<RuntimePromptService>.Instance),
            oneShotRegistry: new CliOneShotRegistry([oneShot], modelSelection: selection));
        return new RemoteResultFinalizationService(
            summaries,
            scanner,
            timeline,
            configuration,
            NullLogger<RemoteResultFinalizationService>.Instance,
            gate,
            picturePairs: picturePairs);
    }

    private sealed class CapacitySelection : IModelSelectionService
    {
        public bool Admissible { get; set; }
        public bool? PreviewAdmissible { get; init; }
        public Func<int, bool>? DispatchAdmissible { get; init; }
        public DateTime? RetryAtUtc { get; set; }
        public int Dispatches { get; private set; }

        public ModelSelectionDecision Select(ModelSelectionCall call)
        {
            if (!call.Preview) Dispatches++;
            var admissible = (call.Preview ? PreviewAdmissible : DispatchAdmissible?.Invoke(Dispatches))
                ?? Admissible;
            var route = new SelectionRoute(CliTypes.Claude, call.Request.Pins.Model, call.Request.Pins.ThinkingLevel);
            var result = new SelectionResult
            {
                Outcome = admissible ? SelectionOutcome.Primary : SelectionOutcome.Wait,
                Route = route,
                Primary = route,
                Rule = SelectionRules.Capacity,
                Reason = admissible ? "Capacity available." : "Waiting for quota.",
                RetryAt = RetryAtUtc,
            };
            return new ModelSelectionDecision(result, QuotaAdmissionPlan.From(result));
        }

        public bool IsOperatorSwitchActive(string? cliType) => false;
    }

    private sealed class MutableScanner(TaskInfo task) : ITaskScanner
    {
        private TaskInfo _task = task;

        public TaskInfo Single => _task;

        public void Replace(TaskInfo task) => _task = task;

        public List<TaskInfo> ScanAllJobs() => [_task];
    }

    private sealed class StubLoadGate(bool throttled) : ILoadThrottleGate
    {
        public bool Throttled { get; set; } = throttled;

        public LoadThrottleDecision Current => new(Throttled, Throttled ? 97 : 12, TimeSpan.Zero);

        public bool WasRecentlyActive => Throttled;

        public Task WaitUntilReadyAsync(string reason, CancellationToken ct) => System.Threading.Tasks.Task.CompletedTask;
    }

    private sealed record SummaryAttempt(Exception? Throw)
    {
        public static SummaryAttempt Throws(Exception exception) => new(exception);
        public static SummaryAttempt Succeeds() => new((Exception?)null);
    }

    /// <summary>
    /// Stands in for the Haiku summary one-shot. The load throttle surfaces as a
    /// <see cref="TaskCanceledException"/> out of the queued call, which is
    /// exactly the shape that lost the two runs on 16.09.2026.
    /// </summary>
    private sealed class ScriptedSummaryOneShot(params SummaryAttempt[] attempts) : ICliOneShot
    {
        private readonly Queue<SummaryAttempt> _attempts = new(attempts);

        public string CliType => CliTypes.Claude;

        public int SummaryCalls { get; private set; }

        public Task<CliOneShotResult> RunAsync(CliOneShotRequest request, CancellationToken ct = default)
        {
            if (!string.Equals(
                    request.Source,
                    AdHocUsageSources.SummaryGeneration,
                    StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"Unexpected one-shot source '{request.Source}'.");
            }

            SummaryCalls++;
            var attempt = _attempts.Count > 0 ? _attempts.Dequeue() : SummaryAttempt.Succeeds();
            if (attempt.Throw is not null) throw attempt.Throw;

            const string markdown = """
                # Status

                - Result: Success
                - Case: bugfix
                - Duration: unknown

                ## Overview

                - Problem: A cancelled summary must not lose the delivered result.
                - Solution: The delivered remote result kept its acknowledgement.

                ## What Was Done

                - The retried summary produced this document.

                ## Open Items

                - None.
                """;
            var requestedAt = DateTime.UtcNow;
            var completedAt = requestedAt.AddMilliseconds(1);
            return System.Threading.Tasks.Task.FromResult(new CliOneShotResult(
                Ok: true,
                ExitCode: 0,
                Stdout: markdown,
                Stderr: string.Empty,
                Duration: TimeSpan.FromMilliseconds(1),
                ParsedText: markdown,
                Usage: null,
                RichUsage: null,
                Latency: new AgentMessageLatency(
                    RequestedAt: requestedAt,
                    CompletedAt: completedAt,
                    TotalMs: 1),
                Error: null));
        }
    }
}
