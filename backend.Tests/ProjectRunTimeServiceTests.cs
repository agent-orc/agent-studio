using System.Diagnostics;
using System.Text.Json;
using AgentStudio.Pipeline;
using AgentStudio.Projects;
using AgentStudio.Runner;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using Xunit.Abstractions;

namespace AgentStudio.Tests;

/// <summary>
/// File-backed run-time report: a coding completion and a stored review
/// settlement are computed once into the run-time store, the backfill fills a
/// window once (old, unfinished and in-flight attempts included), a report
/// request reads only the store, and the cycle-time <c>testGate</c> stage is
/// filled from the stored review breakdowns.
/// </summary>
public sealed class ProjectRunTimeServiceTests : IDisposable
{
    private static readonly DateTime T0 = new(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "project-run-time-" + Guid.NewGuid().ToString("N"));
    private readonly ITestOutputHelper _output;

    public ProjectRunTimeServiceTests(ITestOutputHelper output) => _output = output;

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public void CodingCompletion_IsComputedOnceAndTheReportNeverReadsTheLog()
    {
        var (watch, scanner, store, recorder, service) = Setup();
        var folder = SeedTask(watch, TaskStates.Completed, "AGT-1");
        WriteSessions(folder, ("run_1", T0, T0.AddMinutes(21)));
        WriteLog(folder,
            System(T0.AddSeconds(1), "[runner] Started codex CLI (PID 4), model=gpt-5.5-codex, thinking=high"),
            Line(RunTimeBreakdownTests.CodexStarted(T0.AddMinutes(1), "c1", "bash -lc 'scripts/agent-check.sh build'")),
            Line(RunTimeBreakdownTests.CodexCompleted(T0.AddMinutes(11), "c1", "bash -lc 'scripts/agent-check.sh build'", 124)),
            System(T0.AddMinutes(20), "[runner] worker-envelope attempt=run_1 method=process-tree cpuSeconds=202.62 memoryPeakBytes=12345678"),
            System(T0.AddMinutes(20).AddSeconds(1), "[runner] CLI exited 0; launchFailed=False typedOutcome=SuccessfulCompletion recovery=TerminateHonestly"));
        var task = scanner.ScanAllJobsWithArchive().Single(t => t.Key == "AGT-1");

        recorder.EnqueueCodingAttempt(task, "run_1", "runner-01");
        Assert.Equal(1, recorder.DrainForTests());

        // The report is built from the store alone: removing the task's logs
        // changes nothing.
        Directory.Delete(Path.Combine(folder, "logs"), recursive: true);
        var report = service.Build("Demo", "7d", T0.AddDays(1))!;
        var coding = report.Composition.Single(c => c.Kind == RunTimeAttemptKinds.Coding);
        Assert.Equal(1, coding.Attempts);
        Assert.Equal(20 * 60, coding.WallSeconds);
        Assert.Equal(0.5, coding.Categories.Single(c => c.Category == RunTimeCategories.Build).Share);
        var build = report.Checks.Single(c => c.Name == "agent-check build" && c.Host is null);
        Assert.Equal(1, build.Timeouts);
        Assert.Equal("runner-01", report.Checks.Single(c => c.Name == "agent-check build" && c.Host is not null).Host);

        var attempts = service.BuildTask("Demo", "AGT-1")!.Attempts;
        Assert.Equal("run_1", Assert.Single(attempts).AttemptId);
        Assert.Equal("process-tree", attempts[0].MeasurementMethod);
        var row = Assert.Single(report.WorkerResources);
        Assert.Equal("runner-01", row.Host);
        Assert.Equal(202.62, row.Cpu.P50Seconds);
        Assert.Equal(12345678, row.P50MemoryPeakBytes);
    }

    [Fact]
    public void ReviewSettlement_QueueDecoratorRecordsTheReview()
    {
        var (watch, _, store, recorder, service) = Setup();
        SeedTask(watch, TaskStates.AutoReview, "AGT-2");
        var inner = new CapturingQueue();
        var queue = new RunTimeReviewQueue(inner, recorder);
        var report = RunTimeBreakdownTests.Report("Pass",
            RunTimeBreakdownTests.Command("v", "verification", "tool", "sh", ["-lc", "dotnet test x"], T0, T0.AddMinutes(7), 0))
            with { WorkerResources = new(75.5, 78901234, "cgroup") };

        queue.Enqueue(new RemoteReviewEvidenceProjectionRequest("rev_1", "AGT-2", null!, report, "e.json", "sha", T0, T0));
        recorder.DrainForTests();

        Assert.Single(inner.Requests);
        var stored = Assert.Single(store.Read(null, T0.AddDays(1)));
        Assert.Equal(RunTimeAttemptKinds.Review, stored.Kind);
        Assert.Equal(7 * 60, stored.Categories[RunTimeCategories.Tests]);
        Assert.Equal("cgroup", stored.MeasurementMethod);
        var row = Assert.Single(service.Build("Demo", "7d", T0.AddDays(1))!.WorkerResources);
        Assert.Equal(75.5, row.Cpu.P90Seconds);
        Assert.Equal(78901234, row.P90MemoryPeakBytes);
    }

    [Fact]
    public void Backfill_FillsTheWindowOnceAndSkipsAttemptsStillRunning()
    {
        var (watch, _, store, recorder, service) = Setup();
        var done = SeedTask(watch, TaskStates.Completed, "AGT-3");
        // run_a never closed (the runner died); run_b superseded it and finished.
        WriteSessions(done, ("run_a", T0, null), ("run_b", T0.AddMinutes(30), T0.AddMinutes(50)));
        WriteLog(done,
            System(T0.AddSeconds(1), "[runner] Started codex CLI (PID 4), model=gpt-5.5, thinking=high"),
            Line(RunTimeBreakdownTests.CodexStarted(T0.AddMinutes(5), "a1", "bash -lc 'scripts/agent-check.sh build'")),
            System(T0.AddMinutes(30).AddSeconds(1), "[runner] Started codex CLI (PID 5), model=gpt-5.5, thinking=high"),
            Line(RunTimeBreakdownTests.CodexStarted(T0.AddMinutes(31), "b1", "bash -lc 'scripts/agent-check.sh test X'")),
            Line(RunTimeBreakdownTests.CodexCompleted(T0.AddMinutes(41), "b1", "bash -lc 'scripts/agent-check.sh test X'", 0)),
            System(T0.AddMinutes(50), "[runner] CLI exited 0; launchFailed=False typedOutcome=SuccessfulCompletion recovery=TerminateHonestly"));
        RemoteReviewSettlementJournal.Write(done, new RemoteReviewSettlementEntry
        {
            AttemptId = "rev_3", TaskKey = "AGT-3", IdempotencyKey = "key",
            ReportSha256 = RemoteReviewSettlementJournal.Hash(Review()), Report = Review(), ReceivedAtUtc = T0.AddHours(1),
        });
        File.WriteAllText(Path.Combine(done, PipelineExecutionLog.FileName), JsonSerializer.Serialize(new PipelineExecutionRecord
        {
            JobId = "AGT-3", StartedAt = T0,
            Steps =
            [
                new PipelineStepExecution
                {
                    StepId = PipelineCatalogue.MergeIntoDevelopStepId, Status = PipelineStepStatus.Passed,
                    StartedAt = T0.AddHours(2), CompletedAt = T0.AddHours(2).AddMinutes(7), DurationMs = 420_000,
                    EarlierRuns = [new PipelineStepRunSummary { Status = PipelineStepStatus.Failed, StartedAt = T0.AddHours(1.5), DurationMs = 300_000 }],
                },
            ],
        }, Json));
        var running = SeedTask(watch, TaskStates.Progress, "AGT-4");
        WriteSessions(running, ("run_c", T0.AddMinutes(10), null));

        var first = service.Backfill("Demo", "7d", T0.AddDays(1), recompute: false)!;
        Assert.Equal(2, first.CodingRecorded);
        Assert.Equal(1, first.ReviewsRecorded);
        Assert.Equal(2, first.IntegrationChecksRecorded);
        Assert.Equal(1, first.SkippedInFlight);

        var second = service.Backfill("Demo", "7d", T0.AddDays(1), recompute: false)!;
        Assert.Equal(0, second.CodingRecorded + second.ReviewsRecorded + second.IntegrationChecksRecorded);
        Assert.Equal(5, second.AlreadyRecorded);

        var rows = store.Read(null, T0.AddDays(1));
        var runA = rows.Single(r => r.AttemptId == "run_a");
        Assert.False(runA.Finished);
        // The open attempt ends where its successor started.
        Assert.InRange(runA.WallSeconds, 29 * 60, 30 * 60);
        Assert.False(Assert.Single(runA.Checks).Finished);
        Assert.True(rows.Single(r => r.AttemptId == "run_b").Finished);

        var report = service.Build("Demo", "7d", T0.AddDays(1))!;
        Assert.Equal(2, report.Integration.Count);
        Assert.Equal(1, report.Integration.Failed);
        Assert.Equal(1, report.Coverage.CodingUnfinished);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    [Trait("Measurement", "true")]
    public void Report_SevenDaysOfAFullStoreAnswersUnderTwoSeconds()
    {
        var (watch, _, store, _, service) = Setup();
        var batch = new List<RunTimeBreakdown>();
        var random = new Random(4740);
        for (var i = 0; i < 6000; i++)
        {
            var start = T0.AddDays(-23).AddMinutes(i * 7.5);
            var build = 300 + random.Next(1500);
            var tests = 200 + random.Next(900);
            batch.Add(new RunTimeBreakdown
            {
                Kind = i % 5 == 0 ? RunTimeAttemptKinds.Review : RunTimeAttemptKinds.Coding,
                AttemptId = "a" + i, TaskKey = "AGT-" + (i / 3), WatchPath = watch,
                StartedAt = start, FinishedAt = start.AddSeconds(build + tests + 600), Finished = true,
                Host = "runner-0" + (i % 3), Cli = i % 2 == 0 ? "codex" : "claude", Model = "m" + (i % 4),
                WallSeconds = build + tests + 600, HasCommandEvents = true, CommandCount = 40,
                Categories = new Dictionary<string, double>
                    { [RunTimeCategories.Build] = build, [RunTimeCategories.Tests] = tests, [RunTimeCategories.Model] = 600 },
                CpuSeconds = random.Next(4000), CpuQuotaPercent = 300, Outcome = "Pass",
                Checks = Enumerable.Range(0, 6).Select(n => new RunTimeCheck(n % 2 == 0 ? "agent-check build" : "agent-check test",
                    n % 2 == 0 ? RunTimeCategories.Build : RunTimeCategories.Tests, start.AddMinutes(n), 60 + random.Next(1500),
                    n == 0 && i % 2 == 0 ? 124 : 0, n == 0 && i % 2 == 0, true) { Load1 = random.Next(130), CpuCores = 12 }).ToList(),
                ComputedAt = start.AddHours(1),
            });
        }
        store.AppendMany(batch);

        var fresh = new ProjectRunTimeService(new RunTimeStore(store.Root), Scanner(watch), Recorder(store, Scanner(watch)));
        var timer = Stopwatch.StartNew();
        var cold = fresh.Build("Demo", "7d", T0)!;
        var coldMs = timer.Elapsed.TotalMilliseconds;
        timer.Restart();
        fresh.Build("Demo", "7d", T0);
        var warmMs = timer.Elapsed.TotalMilliseconds;
        _output.WriteLine($"run-time report 7d: cold {coldMs:0} ms, warm {warmMs:0} ms, attempts {cold.Coverage.CodingAttempts + cold.Coverage.Reviews}, response {JsonSerializer.Serialize(cold, Json).Length} bytes");

        Assert.InRange(cold.Coverage.CodingAttempts + cold.Coverage.Reviews, 1300, 1400);
        Assert.True(coldMs < 2000, $"cold 7d report took {coldMs:0} ms");
        Assert.True(JsonSerializer.Serialize(cold, Json).Length < 64 * 1024);
    }

    [Fact]
    public void CycleTime_TestGateComesFromTheStoredReviewBreakdown()
    {
        var (watch, scanner, store, _, _) = Setup();
        var folder = SeedTask(watch, TaskStates.Completed, "AGT-5", T0, T0.AddMinutes(90));
        var timeline = new TimelineLog(NullLogger<TimelineLog>.Instance);
        foreach (var evt in new[]
                 {
                     new TimelineEvent { Ts = T0, Kind = TimelineEventKinds.PromptCreated, Details = new() { ["targetState"] = TaskStates.Ready } },
                     Lane(T0.AddMinutes(5), TaskStates.Ready, TaskStates.Progress),
                     Lane(T0.AddMinutes(30), TaskStates.Progress, TaskStates.AutoReview),
                     new TimelineEvent { Ts = T0.AddMinutes(32), Kind = TimelineEventKinds.ReviewAttemptClaimed, RunId = "rev_5",
                         Details = new() { ["attemptId"] = "rev_5" } },
                     new TimelineEvent { Ts = T0.AddMinutes(45), Kind = TimelineEventKinds.PostStepFinished, RunId = "rev_5",
                         Details = new() { ["attemptId"] = "rev_5", ["pipelineStepId"] = "aspect-code-quality", ["durationMs"] = "60000" } },
                     Lane(T0.AddMinutes(90), TaskStates.AutoReview, TaskStates.Completed),
                 })
            timeline.Append(folder, evt);
        var service = new ProjectCycleTimeService(scanner, timeline,
            new PipelineExecutionLog(TokenTestServices.Pricing(), NullLogger<PipelineExecutionLog>.Instance),
            NullLogger<ProjectCycleTimeService>.Instance, runTime: store);

        Assert.Equal(0, service.BuildTask("Demo", "AGT-5", T0.AddHours(2))!.Value.Response!.Task!.Stages!.TestGate);

        store.Append(ReviewRunTimeBuilder.Build("rev_5", "AGT-5", watch, RunTimeBreakdownTests.Report("Pass",
            RunTimeBreakdownTests.Command("b", "verification", "tool", "sh", ["-lc", "dotnet build x"], T0.AddMinutes(33), T0.AddMinutes(38), 0),
            RunTimeBreakdownTests.Command("t", "verification", "tool", "sh", ["-lc", "dotnet test x"], T0.AddMinutes(38), T0.AddMinutes(42), 0)),
            null, T0.AddHours(1)));

        var stages = service.BuildTask("Demo", "AGT-5", T0.AddHours(2))!.Value.Response!.Task!.Stages!;
        Assert.Equal(9 * 60, stages.TestGate);
    }

    [Fact]
    public void Cards_CountBuildsPerStageAndCarryTheCycleTimeWaitsUnchanged()
    {
        var (watch, scanner, store, recorder, _) = Setup();
        var folder = SeedTask(watch, TaskStates.Completed, "AGT-6", T0, T0.AddMinutes(90));
        var timeline = new TimelineLog(NullLogger<TimelineLog>.Instance);
        foreach (var evt in new[]
                 {
                     new TimelineEvent { Ts = T0, Kind = TimelineEventKinds.PromptCreated, Details = new() { ["targetState"] = TaskStates.Ready } },
                     Lane(T0.AddMinutes(5), TaskStates.Ready, TaskStates.Progress),
                     Lane(T0.AddMinutes(30), TaskStates.Progress, TaskStates.AutoReview),
                     Lane(T0.AddMinutes(90), TaskStates.AutoReview, TaskStates.Completed),
                 })
            timeline.Append(folder, evt);
        var cycleTime = new ProjectCycleTimeService(scanner, timeline,
            new PipelineExecutionLog(TokenTestServices.Pricing(), NullLogger<PipelineExecutionLog>.Instance),
            NullLogger<ProjectCycleTimeService>.Instance, runTime: store);
        var service = new ProjectRunTimeService(store, scanner, recorder, cycleTime: cycleTime);

        RunTimeCheck Check(string name, string category, int minute, double seconds, double load)
            => new(name, category, T0.AddMinutes(minute), seconds, 0, false, true) { Load1 = load, CpuCores = 12 };
        store.AppendMany(
        [
            new RunTimeBreakdown
            {
                Kind = RunTimeAttemptKinds.Coding, AttemptId = "run_6", TaskKey = "AGT-6", WatchPath = watch,
                StartedAt = T0.AddMinutes(5), FinishedAt = T0.AddMinutes(30), Finished = true, WallSeconds = 1500,
                HasCommandEvents = true,
                Categories = new Dictionary<string, double>
                    { [RunTimeCategories.Build] = 900, [RunTimeCategories.Tests] = 300, [RunTimeCategories.Model] = 300 },
                Checks =
                [
                    Check("agent-check build", RunTimeCategories.Build, 6, 600, 30),
                    Check("agent-check build", RunTimeCategories.Build, 20, 300, 6),
                    Check("agent-check test", RunTimeCategories.Tests, 26, 300, 6),
                ],
                ComputedAt = T0.AddHours(1),
            },
            ReviewRunTimeBuilder.Build("rev_6", "AGT-6", watch, RunTimeBreakdownTests.Report("Pass",
                RunTimeBreakdownTests.Command("b", "verification", "tool", "sh", ["-lc", "dotnet build x"], T0.AddMinutes(40), T0.AddMinutes(48), 0),
                RunTimeBreakdownTests.Command("a", "aspect", "agent-aspect", "codex", [], T0.AddMinutes(48), T0.AddMinutes(50), 0)),
                null, T0.AddHours(1)),
            new RunTimeBreakdown
            {
                Kind = RunTimeAttemptKinds.Integration, AttemptId = "AGT-6:i", TaskKey = "AGT-6", WatchPath = watch,
                StartedAt = T0.AddMinutes(80), WallSeconds = 420, Finished = true, Outcome = "Passed", ComputedAt = T0.AddHours(1),
            },
            // A card that did not complete in the window stays out of every count.
            new RunTimeBreakdown
            {
                Kind = RunTimeAttemptKinds.Coding, AttemptId = "run_7", TaskKey = "AGT-7", WatchPath = watch,
                StartedAt = T0.AddMinutes(10), WallSeconds = 600, Finished = true, HasCommandEvents = true,
                Checks = [Check("agent-check build", RunTimeCategories.Build, 11, 300, 6)], ComputedAt = T0.AddHours(1),
            },
        ]);

        var cards = service.BuildCards("Demo", "7d", T0.AddHours(2))!;
        var cycle = cycleTime.Build("Demo", "7d", T0.AddHours(2))!;

        var row = Assert.Single(cards.Rows);
        Assert.Equal("AGT-6", row.TaskKey);
        Assert.Equal((1, 1, 2, 1, 1), (row.CodingRuns, row.Reviews, row.CodingBuilds, row.ReviewBuilds, row.IntegrationChecks));
        Assert.Equal(900 + 8 * 60, row.RunSeconds[RunTimeCategories.Build]);
        Assert.Equal(420, row.RunSeconds[RunTimeCardReport.Integration]);
        Assert.Equal(600, row.HighLoadCheckSeconds);
        Assert.Equal(1200, row.MeasuredCheckSeconds);
        Assert.Equal(300, row.WaitSeconds[RunTimeCardReport.CodingSlot]);

        var coding = cards.Builds.Single(b => b.Stage == RunTimeAttemptKinds.Coding);
        Assert.Equal((1, 1, 2, 2.0), (coding.Cards, coding.CardsWithBuilds, coding.Builds, coding.P50PerCard!.Value));
        Assert.Equal(0.25, coding.Hours);
        Assert.Equal(1, cards.Builds.Single(b => b.Stage == RunTimeAttemptKinds.Review).Builds);
        Assert.Equal(1, cards.Builds.Single(b => b.Stage == RunTimeAttemptKinds.Integration).Builds);
        Assert.Equal(1, cards.ReviewsPerCard.Count);

        // The waits are the cycle-time report's numbers for the same window, not a second computation.
        Assert.Equal(JsonSerializer.Serialize(cycle.Resources, Json), JsonSerializer.Serialize(cards.Waits, Json));
        Assert.Equal(cycle.Resources.Single(r => r.Id == "codingSlot").Duration.Total, row.WaitSeconds[RunTimeCardReport.CodingSlot]);
        Assert.Equal(cycle.Tasks.Single().HumanWaitSeconds ?? 0, row.WaitSeconds[RunTimeCardReport.Human]);
        var day = Assert.Single(cards.Days);
        Assert.Equal(1, day.Cards);
        Assert.Equal(row.WaitSeconds[RunTimeCardReport.ReviewSlot], day.WaitSeconds[RunTimeCardReport.ReviewSlot]);
    }

    [Fact]
    public void HostLoad_IsTheMeanOfTheSamplesInsideTheCheckElseTheNearestWithinTenMinutes()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["TaskRepository"] = _root }).Build();
        var telemetry = new AgentStudio.Clients.HostTelemetryStore(config,
            NullLogger<AgentStudio.Clients.HostTelemetryStore>.Instance, new FixedTime(T0.AddHours(1)));
        foreach (var (minute, load) in new[] { (10, 30.0), (20, 40.0), (40, 90.0) })
            telemetry.Append("runner-01", new AgentStudio.TaskServer.Contracts.RunnerWire.HostTelemetrySample(T0.AddMinutes(minute), null, load,
                null, null, null, null, null, null, null, null, 12, 4));
        var lookup = new RunTimeRecorder.HostLoadLookup(telemetry, T0.AddHours(1));

        var inside = lookup.At("runner-01", T0.AddMinutes(5), T0.AddMinutes(25));
        Assert.Equal(35.0, inside.Load1);
        Assert.Equal(12, inside.Cores);
        Assert.Equal(90.0, lookup.At("runner-01", T0.AddMinutes(44), T0.AddMinutes(46)).Load1);
        Assert.Null(lookup.At("runner-01", T0.AddHours(3), T0.AddHours(3).AddMinutes(1)).Load1);
        Assert.Null(lookup.At("unknown-host", T0, T0.AddMinutes(30)).Load1);
        Assert.Equal("4x-8x", RunTimeReport.LoadBucket(lookup.At("runner-01", T0.AddMinutes(44), T0.AddMinutes(46)).Load1, 12));
    }

    // ---- fixture ----

    private (string Watch, TaskScannerService Scanner, RunTimeStore Store, RunTimeRecorder Recorder, ProjectRunTimeService Service) Setup()
    {
        var watch = Path.Combine(_root, "tasks");
        Directory.CreateDirectory(watch);
        var scanner = Scanner(watch);
        var store = new RunTimeStore(Path.Combine(_root, "run-time"));
        var recorder = Recorder(store, scanner);
        return (watch, scanner, store, recorder, new ProjectRunTimeService(store, scanner, recorder));
    }

    private static RunTimeRecorder Recorder(RunTimeStore store, TaskScannerService scanner)
        => new(store, scanner, NullLogger<RunTimeRecorder>.Instance, time: new FixedTime(T0.AddDays(1)));

    private TaskScannerService Scanner(string watch)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskRepository"] = _root,
            ["WatchPaths:0:Name"] = "Demo",
            ["WatchPaths:0:Path"] = watch,
            ["WatchPaths:0:RootPath"] = watch,
        }).Build();
        return new TaskScannerService(config, NullLogger<TaskScannerService>.Instance,
            new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config));
    }

    private static string SeedTask(string watch, string state, string key, DateTime? created = null, DateTime? entered = null)
    {
        var dir = Path.Combine(watch, state, key);
        Directory.CreateDirectory(Path.Combine(dir, "logs"));
        File.WriteAllText(Path.Combine(dir, "task.json"), JsonSerializer.Serialize(new
        {
            id = key, key, title = key, state, order = 1, agent = "codex",
            createdAt = created ?? T0, enteredLaneAt = entered ?? T0,
        }, Json));
        File.WriteAllText(Path.Combine(dir, "prompt.md"), $"# {key}\n");
        return dir;
    }

    private static void WriteSessions(string folder, params (string Id, DateTime Start, DateTime? Finished)[] attempts)
        => File.WriteAllLines(TaskPaths.SessionEventsLog(folder), attempts.Select(a => JsonSerializer.Serialize(new SessionEvent
        {
            Ts = a.Start, Kind = "start", Cli = "remote-runner", RunAttemptId = a.Id, FinishedAt = a.Finished,
            ExecutionLocation = new TaskExecutionLocation { RunnerId = "runner-01" },
        }, Json)));

    private static void WriteLog(string folder, params string[] lines)
        => File.WriteAllLines(TaskPaths.CliOutputLog(folder), lines);

    private static string System(DateTime ts, string text) => $"[{ts:yyyy-MM-ddTHH:mm:ss.fffZ}] [system] {text}";

    private static string Line((DateTime Ts, string Stream, string Text) line)
        => $"[{line.Ts:yyyy-MM-ddTHH:mm:ss.fffZ}] [{line.Stream}] {line.Text}";

    private static TimelineEvent Lane(DateTime at, string from, string to) => new()
    {
        Ts = at, Kind = TimelineEventKinds.LaneChanged, Actor = "system",
        Details = new Dictionary<string, string> { ["from"] = from, ["to"] = to },
    };

    private static TaskServer.Contracts.ReviewReportRequest Review() => RunTimeBreakdownTests.Report("ReviewInfra",
        RunTimeBreakdownTests.Command("v", "verification", "tool", "sh", ["-lc", "dotnet build x"], T0.AddHours(1), T0.AddHours(1).AddMinutes(8), 1));

    private sealed class CapturingQueue : IRemoteReviewEvidenceProjectionQueue
    {
        public List<RemoteReviewEvidenceProjectionRequest> Requests { get; } = [];
        public void Enqueue(RemoteReviewEvidenceProjectionRequest request) => Requests.Add(request);
    }

    private sealed class FixedTime(DateTime now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(now, TimeSpan.Zero);
    }
}
