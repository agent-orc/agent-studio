using System.Text.Json;
using AgentStudio.Projects;
using Xunit;
using Contract = AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Tests;

/// <summary>
/// Run-time report building blocks: the versioned command classifier, the
/// interval union and exclusive attribution, the coding attempt breakdown from
/// CLI log lines (Codex and Claude, timeouts, old records without command
/// events, attempts that never finished), the review split, and the report
/// aggregation.
/// </summary>
public sealed class RunTimeBreakdownTests
{
    private static readonly DateTime T0 = new(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);

    // ---- classifier ----

    [Theory]
    [InlineData("scripts/agent-check.sh build", "build", "agent-check build")]
    [InlineData("/bin/bash -lc 'timeout 1800 scripts/agent-check.sh release-build'", "build", "agent-check release-build")]
    [InlineData("bash -lc \"scripts/agent-check.sh frontend-build\"", "build", "agent-check frontend-build")]
    [InlineData("scripts/agent-check.sh verify --base origin/develop --test backend Foo", "build", "agent-check verify")]
    [InlineData("scripts/agent-check.sh test RunTimeBreakdownTests --project backend", "tests", "agent-check test")]
    [InlineData("scripts/agent-check.sh frontend-specs src/app/x.spec.ts", "tests", "agent-check frontend-specs")]
    [InlineData("scripts/agent-check.sh frontend-lint", "lintGuards", "agent-check frontend-lint")]
    [InlineData("scripts/agent-check.sh guards", "lintGuards", "agent-check guards")]
    [InlineData("SKIP_BILLABLE=1 scripts/agent-check.sh frontend-e2e e2e/a.spec.ts", "e2e", "agent-check frontend-e2e")]
    [InlineData("scripts/agent-check.sh --remote build", "build", "agent-check build")]
    [InlineData("scripts/agent-check.sh docs", "other", "agent-check docs")]
    [InlineData("cd backend && timeout 1800 dotnet build agent-taskboard.sln --no-restore", "build", "dotnet build")]
    [InlineData("dotnet test backend.Tests/X.csproj --no-build --filter Foo", "tests", "dotnet test")]
    [InlineData("npm --prefix frontend run lint", "lintGuards", "npm lint")]
    [InlineData("npm run build", "build", "npm build")]
    [InlineData("npm test", "tests", "npm test")]
    [InlineData("bash scripts/npm-frontend.sh run e2e", "e2e", "npm e2e")]
    [InlineData("npx playwright test e2e/a.spec.ts", "e2e", "playwright")]
    [InlineData("rg -n dotnet backend", "other", "other")]
    [InlineData("sed -n 1,40p scripts/agent-check.py", "other", "other")]
    [InlineData("git status", "other", "other")]
    public void Classifier_AgentCheckDecidesFirstThenToolchainThenOther(string command, string category, string name)
    {
        var classified = RunTimeClassifier.Classify(command);
        Assert.Equal(category, classified.Category);
        Assert.Equal(name, classified.Name);
    }

    [Fact]
    public void Classifier_ReviewAspectIsModelAndPreparationPhaseIsPreparation()
    {
        Assert.Equal(RunTimeCategories.Model,
            RunTimeClassifier.ClassifyReview(Contract.ReviewCommandKinds.AgentAspect, "verification", "claude").Category);
        Assert.Equal(RunTimeCategories.Preparation,
            RunTimeClassifier.ClassifyReview(Contract.ReviewCommandKinds.Tool, "preparation", "sh -lc dotnet build").Category);
        Assert.Equal(RunTimeCategories.Tests,
            RunTimeClassifier.ClassifyReview(Contract.ReviewCommandKinds.Tool, "verification", "sh -lc dotnet test x").Category);
    }

    // ---- intervals ----

    [Fact]
    public void Union_CountsOverlappingCommandsOnce()
    {
        var spans = new[]
        {
            (T0, T0.AddMinutes(10)),
            (T0.AddMinutes(5), T0.AddMinutes(12)),
            (T0.AddMinutes(12), T0.AddMinutes(13)),
            (T0.AddMinutes(20), T0.AddMinutes(21)),
        };
        Assert.Equal(14 * 60, RunTimeIntervals.UnionSeconds(spans));
        Assert.Equal(2, RunTimeIntervals.Union(spans).Count);
    }

    [Fact]
    public void Attribute_GivesEveryInstantToOneCategoryAndTheRestToTheFallback()
    {
        var spans = new[]
        {
            new RunTimeSpan(T0.AddMinutes(10), T0.AddMinutes(40), RunTimeCategories.Tests),
            new RunTimeSpan(T0.AddMinutes(20), T0.AddMinutes(30), RunTimeCategories.Build),
            new RunTimeSpan(T0.AddMinutes(55), T0.AddMinutes(70), RunTimeCategories.Other),
        };
        var result = RunTimeIntervals.Attribute([(T0, T0.AddMinutes(60))], spans, RunTimeCategories.Model);
        Assert.Equal(600, result[RunTimeCategories.Build]);
        Assert.Equal(1200, result[RunTimeCategories.Tests]);
        Assert.Equal(300, result[RunTimeCategories.Other]);
        Assert.Equal(1500, result[RunTimeCategories.Model]);
        Assert.Equal(3600, result.Values.Sum());
    }

    // ---- coding attempts ----

    [Fact]
    public void Coding_CodexCommandsSplitWallTimeAndModelIsTheUncoveredRest()
    {
        var lines = new List<(DateTime, string, string)>
        {
            System(T0, "[runner] project-prepare completed succeeded=True durationMs=42000 cacheHit=False"),
            System(T0.AddMinutes(1), "[runner] Started codex CLI (PID 42), model=gpt-5.5-codex, thinking=high"),
            CodexStarted(T0.AddMinutes(2), "c1", "/bin/bash -lc 'scripts/agent-check.sh build'"),
            CodexStarted(T0.AddMinutes(3), "c2", "/bin/bash -lc 'rg -n Foo'"),
            CodexCompleted(T0.AddMinutes(4), "c2", "/bin/bash -lc 'rg -n Foo'", 0),
            CodexCompleted(T0.AddMinutes(12), "c1", "/bin/bash -lc 'scripts/agent-check.sh build'", 0),
            CodexStarted(T0.AddMinutes(13), "c3", "/bin/bash -lc 'scripts/agent-check.sh test Foo --project backend'"),
            CodexCompleted(T0.AddMinutes(18), "c3", "/bin/bash -lc 'scripts/agent-check.sh test Foo --project backend'", 1),
            System(T0.AddMinutes(21), "[runner] worker-envelope attempt=run_1 applied=yes attachment=verified accounting=measured cpuSeconds=1834.5 peakTasks=120 cores=12 slots=4 coresPerSlot=3.00 cpuQuota=300% cpuWeight=100 tasksMax=4096 killedLeftovers=0"),
            System(T0.AddMinutes(21), "[runner] CLI exited 0; launchFailed=False typedOutcome=SuccessfulCompletion recovery=TerminateHonestly classifier=1 legacyOutcome=Done"),
        };
        var breakdown = CodingRunTimeBuilder.Build(Facts(), lines, (_, _, _) => (30, 12), T0.AddHours(1));

        Assert.True(breakdown.Finished);
        Assert.True(breakdown.HasCommandEvents);
        Assert.Equal("codex", breakdown.Cli);
        Assert.Equal("gpt-5.5-codex", breakdown.Model);
        Assert.Equal("high", breakdown.ThinkingLevel);
        Assert.Equal("SuccessfulCompletion", breakdown.Outcome);
        Assert.Equal(20 * 60, breakdown.WallSeconds);
        Assert.Equal(10 * 60, breakdown.Categories[RunTimeCategories.Build]);
        Assert.Equal(5 * 60, breakdown.Categories[RunTimeCategories.Tests]);
        // rg ran inside the build: it never owns an instant twice.
        Assert.False(breakdown.Categories.ContainsKey(RunTimeCategories.Other));
        Assert.Equal(5 * 60, breakdown.Categories[RunTimeCategories.Model]);
        Assert.Equal(breakdown.WallSeconds, breakdown.Categories.Values.Sum());
        Assert.Equal(15 * 60, breakdown.CommandUnionSeconds);
        Assert.Equal(16 * 60, breakdown.CommandSumSeconds);
        Assert.Equal(42, breakdown.PreparationSeconds);
        Assert.Equal(1834.5, breakdown.CpuSeconds);
        Assert.Equal(300, breakdown.CpuQuotaPercent);
        Assert.Equal(["agent-check build", "agent-check test"], breakdown.Checks.Select(c => c.Name));
        var test = breakdown.Checks[1];
        Assert.True(test.Failed);
        Assert.False(test.TimedOut);
        Assert.Equal(30, test.Load1);
        Assert.Equal(12, test.CpuCores);
    }

    [Theory]
    [InlineData(124)]
    [InlineData(137)]
    [InlineData(143)]
    [InlineData(144)]
    public void Coding_TimeoutExitCodesFlagTheCheck(int exitCode)
    {
        var lines = Started(T0)
            .Append(CodexStarted(T0.AddMinutes(1), "c1", "bash -lc 'scripts/agent-check.sh build'"))
            .Append(CodexCompleted(T0.AddMinutes(26), "c1", "bash -lc 'scripts/agent-check.sh build'", exitCode))
            .Append(Exited(T0.AddMinutes(27), "SuccessfulCompletion"));
        var check = Assert.Single(CodingRunTimeBuilder.Build(Facts(), lines, null, T0).Checks);
        Assert.True(check.TimedOut);
        Assert.False(check.Failed);
        Assert.Equal(exitCode, check.ExitCode);
    }

    [Fact]
    public void Coding_AgentCheckTimeoutSummaryAndRunnerKillFlagTheCheck()
    {
        var summary = CodingRunTimeBuilder.Build(Facts(), Started(T0)
            .Append(CodexStarted(T0.AddMinutes(1), "c1", "bash -lc 'scripts/agent-check.sh build'"))
            .Append(CodexCompleted(T0.AddMinutes(26), "c1", "bash -lc 'scripts/agent-check.sh build'", 1,
                "agent-check build | TIMEOUT after 1800s | 1800.2s | log: results/agent-check/build.log"))
            .Append(Exited(T0.AddMinutes(27), "SuccessfulCompletion")), null, T0);
        Assert.True(Assert.Single(summary.Checks).TimedOut);

        // The runner killed the CLI while the build ran: no completed item, the
        // typed outcome is the runner's own timeout.
        var killed = CodingRunTimeBuilder.Build(Facts(), Started(T0)
            .Append(CodexStarted(T0.AddMinutes(1), "c1", "bash -lc 'scripts/agent-check.sh build'"))
            .Append(Exited(T0.AddMinutes(61), "Timeout")), null, T0);
        var check = Assert.Single(killed.Checks);
        Assert.True(check.TimedOut);
        Assert.False(check.Finished);
        Assert.Equal(60 * 60, check.Seconds);
        Assert.Equal(60 * 60, killed.Categories[RunTimeCategories.Build]);
    }

    [Fact]
    public void Coding_ClaudeBashToolCallsAreCommands()
    {
        var lines = new List<(DateTime, string, string)>
        {
            System(T0, "[runner] Started claude CLI (PID 7), model=claude-opus-5-5, thinking=medium"),
            ClaudeToolUse(T0.AddMinutes(1), "toolu_1", "scripts/agent-check.sh frontend-lint"),
            ClaudeToolResult(T0.AddMinutes(3), "toolu_1", "agent-check frontend-lint | PASS | 120.0s | log: x", false),
            ClaudeToolUse(T0.AddMinutes(4), "toolu_2", "scripts/agent-check.sh test Foo"),
            ClaudeToolResult(T0.AddMinutes(6), "toolu_2", "Exit code 1\nagent-check test Foo | FAIL (exit 1) | 1.0s", true),
            ClaudeToolUse(T0.AddMinutes(7), "toolu_3", "dotnet build agent-taskboard.sln"),
            ClaudeToolResult(T0.AddMinutes(9), "toolu_3", "Command timed out after 2m 0.0s", true),
            Exited(T0.AddMinutes(10), "SuccessfulCompletion"),
        };
        var breakdown = CodingRunTimeBuilder.Build(Facts(), lines, null, T0);
        Assert.Equal("claude", breakdown.Cli);
        Assert.Equal(3, breakdown.CommandCount);
        Assert.Equal(120, breakdown.Categories[RunTimeCategories.LintGuards]);
        Assert.Equal(120, breakdown.Categories[RunTimeCategories.Tests]);
        Assert.Equal(120, breakdown.Categories[RunTimeCategories.Build]);
        Assert.Equal(240, breakdown.Categories[RunTimeCategories.Model]);
        var (lint, test, build) = (breakdown.Checks[0], breakdown.Checks[1], breakdown.Checks[2]);
        Assert.Equal(0, lint.ExitCode);
        Assert.Equal(1, test.ExitCode);
        Assert.True(test.Failed);
        Assert.True(build.TimedOut);
    }

    [Fact]
    public void Coding_OldRecordWithoutCommandEventsKeepsWallTimeUnsplit()
    {
        var facts = Facts() with { SessionStartedAt = T0, SessionFinishedAt = T0.AddMinutes(30) };
        var breakdown = CodingRunTimeBuilder.Build(facts, [(T0.AddMinutes(1), "stdout", "plain prose output")], null, T0);
        Assert.False(breakdown.HasCommandEvents);
        Assert.Equal(30 * 60, breakdown.WallSeconds);
        Assert.Empty(breakdown.Checks);

        var report = RunTimeReport.Build("p", "7d", T0, null, T0.AddDays(1), [breakdown]);
        var coding = report.Composition.Single(c => c.Kind == RunTimeAttemptKinds.Coding);
        Assert.Equal(1, coding.Attempts);
        Assert.Equal(0, coding.AttemptsWithCommands);
        Assert.Empty(coding.Categories);
        Assert.Equal(1, report.Coverage.CodingWithoutCommandEvents);
    }

    [Fact]
    public void Coding_AttemptThatNeverExitedEndsAtTheSessionWindowAndIsUnfinished()
    {
        var facts = Facts() with { SessionStartedAt = T0, SessionFinishedAt = T0.AddMinutes(40) };
        var lines = Started(T0)
            .Append(CodexStarted(T0.AddMinutes(10), "c1", "bash -lc 'scripts/agent-check.sh build'"))
            .Append((T0.AddMinutes(30), "stdout", "{\"type\":\"item.started\",\"item\":{\"id\":\"m1\",\"type\":\"agent_message\"}}"));
        var breakdown = CodingRunTimeBuilder.Build(facts, lines, null, T0);
        Assert.False(breakdown.Finished);
        Assert.Equal(40 * 60, breakdown.WallSeconds);
        var check = Assert.Single(breakdown.Checks);
        Assert.False(check.Finished);
        Assert.False(check.TimedOut);
        Assert.False(check.Failed);
        Assert.Equal(30 * 60, check.Seconds);
        Assert.Equal(10 * 60, breakdown.Categories[RunTimeCategories.Model]);
    }

    [Fact]
    public void Worker_costs_include_both_kinds_and_attempts_without_commands_or_counters()
    {
        var coding = CodingRunTimeBuilder.Build(Facts() with { Host = "runner-01" },
        [
            System(T0, "[runner] worker-envelope attempt=other cpuSeconds=999 memoryPeak=1.0GiB"),
            System(T0, "[runner] worker-envelope attempt=run_1 accounting=measured method=cgroup cpuSeconds=5.1 memoryPeak=1.5GiB cpuQuota=300%"),
        ], null, T0);
        Assert.Equal(5.1, coding.CpuSeconds);
        Assert.Equal(1610612736L, coding.MemoryPeakBytes);
        Assert.Equal("cgroup", coding.MeasurementMethod);
        var old = CodingRunTimeBuilder.Build(Facts() with { Host = "runner-01" }, [], null, T0);
        Assert.Null(old.MeasurementMethod);
        Assert.Null(old.MemoryPeakBytes);
        var report = Report("Pass") with { WorkerResources = new(0.28, 98765432, "process-tree") };
        var review = ReviewRunTimeBuilder.Build("r", "AGT-1", "/w", report, null, T0);
        Assert.Equal("process-tree", review.MeasurementMethod);
        Assert.Equal(98765432, review.MemoryPeakBytes);
        Assert.Equal(0.28, review.CpuSeconds);
        var legacy = ReviewRunTimeBuilder.Build("r2", "AGT-1", "/w", Report("Pass"), null, T0);
        Assert.Null(legacy.CpuSeconds);
        var memoryOnly = CodingRunTimeBuilder.Build(Facts() with { Host = "KORI" },
            [System(T0, "[runner] worker-envelope attempt=run_1 method=process-tree cpuSeconds=unknown memoryPeak=1MiB memoryPeakBytes=1048581")],
            null, T0);

        var rows = RunTimeReport.Build("p", "7d", T0, null, T0.AddDays(1), [coding, old, review, legacy, memoryOnly]).WorkerResources;
        Assert.Equal(3, rows.Count);
        var worker = rows.Single(r => r.Host == "runner-01");
        Assert.Equal(RunTimeAttemptKinds.Coding, worker.Kind);
        Assert.Equal(2, worker.TotalRuns);
        Assert.Equal(1, worker.Cpu.Runs);
        Assert.Equal(1, worker.MemoryRuns);
        Assert.Equal(1610612736L, worker.P90MemoryPeakBytes);
        var other = rows.Single(r => r.Host == "KORI");
        Assert.Equal(0, other.Cpu.Runs);
        Assert.Null(other.Cpu.P50Seconds);
        Assert.Equal(1048581, other.P50MemoryPeakBytes);
        var reviewer = rows.Single(r => r.Kind == RunTimeAttemptKinds.Review);
        Assert.Equal("kori-docker", reviewer.Host);
        Assert.Equal(2, reviewer.TotalRuns);
        Assert.Equal(1, reviewer.Cpu.Runs);
        Assert.Equal(0.28, reviewer.Cpu.MeanSeconds);
        Assert.Equal(1, reviewer.MemoryRuns);
        Assert.Equal(98765432, reviewer.P50MemoryPeakBytes);
    }

    // ---- reviews ----

    [Fact]
    public void Review_SplitsToolUnionSumAspectsAndCategories()
    {
        var report = Report("Pass",
            Command("prep", "preparation", "tool", "sh", ["-lc", "git fetch"], T0, T0.AddMinutes(1), 0),
            Command("verify-1", "verification", "tool", "sh", ["-lc", "dotnet build agent-taskboard.sln"], T0.AddMinutes(1), T0.AddMinutes(8), 0),
            Command("verify-2", "verification", "tool", "sh", ["-lc", "dotnet test backend.Tests/X.csproj"], T0.AddMinutes(8), T0.AddMinutes(13), 0),
            Command("verify-3", "verification", "tool", "sh", ["-lc", "npm --prefix frontend run lint"], T0.AddMinutes(8), T0.AddMinutes(10), 124),
            Command("aspect-a", "verification", "agent-aspect", "claude", [], T0.AddMinutes(12), T0.AddMinutes(13.5), null, "claude-opus-5-5"),
            Command("aspect-b", "verification", "agent-aspect", "codex", [], T0.AddMinutes(12.5), T0.AddMinutes(13.4), null, "gpt-5.5"));
        var breakdown = ReviewRunTimeBuilder.Build("rev_1", "AGT-1", "/w", report, null, T0);

        Assert.Equal(13.5 * 60, breakdown.WallSeconds);
        Assert.Equal(13 * 60, breakdown.CommandUnionSeconds);
        Assert.Equal(15 * 60, breakdown.CommandSumSeconds);
        Assert.Equal(1.5 * 60, breakdown.AspectUnionSeconds);
        Assert.Equal(60, breakdown.Categories[RunTimeCategories.Preparation]);
        Assert.Equal(7 * 60, breakdown.Categories[RunTimeCategories.Build]);
        Assert.Equal(5 * 60, breakdown.Categories[RunTimeCategories.Tests]);
        Assert.Equal(30, breakdown.Categories[RunTimeCategories.Model]);
        Assert.False(breakdown.Categories.ContainsKey(RunTimeCategories.LintGuards));
        Assert.Equal(breakdown.WallSeconds, breakdown.Categories.Values.Sum());
        Assert.Equal(2 * 60, breakdown.CategorySums![RunTimeCategories.LintGuards]);
        Assert.Equal(2.4 * 60, breakdown.CategorySums[RunTimeCategories.Model], 1);
        Assert.Equal(2, breakdown.Aspects!.Count);
        Assert.Contains(breakdown.Aspects, a => a.Model == "gpt-5.5" && a.Seconds == 54);
        Assert.True(breakdown.Checks.Single(c => c.Category == RunTimeCategories.LintGuards).TimedOut);
        Assert.Equal("kori-docker", breakdown.Host);
        Assert.Equal("Pass", breakdown.Outcome);
    }

    // ---- report ----

    [Fact]
    public void Report_AggregatesSharesChecksLoadBucketsAndOutcomes()
    {
        var a = Coding("a", T0, (RunTimeCategories.Build, 600), (RunTimeCategories.Model, 400)) with
        {
            Host = "runner-01", CpuSeconds = 1000, CpuQuotaPercent = 300,
            Checks =
            [
                Check("agent-check build", RunTimeCategories.Build, 300, 0, load: 6),
                Check("agent-check build", RunTimeCategories.Build, 1500, 124, load: 120),
            ],
        };
        var b = Coding("b", T0.AddDays(1), (RunTimeCategories.Tests, 500), (RunTimeCategories.Model, 500)) with
        {
            Host = "runner-02", CpuSeconds = 2000,
            Checks = [Check("agent-check build", RunTimeCategories.Build, 360, 1, load: 30)],
        };
        var review = ReviewRunTimeBuilder.Build("r", "AGT-1", "/w",
            Report("ProductFailure", Command("v", "verification", "tool", "sh", ["-lc", "dotnet build x"], T0, T0.AddMinutes(10), 0)),
            null, T0);
        var integration = new RunTimeBreakdown
        {
            Kind = RunTimeAttemptKinds.Integration, AttemptId = "i", TaskKey = "AGT-1", WatchPath = "/w",
            StartedAt = T0, WallSeconds = 420, Finished = true, Outcome = "Passed",
        };

        var report = RunTimeReport.Build("p", "7d", T0, null, T0.AddDays(7), [a, b, review, integration]);

        var coding = report.Composition.Single(c => c.Kind == RunTimeAttemptKinds.Coding);
        Assert.Equal(2000, coding.WallSeconds);
        Assert.Equal(0.3, coding.Categories.Single(c => c.Category == RunTimeCategories.Build).Share);
        Assert.Equal(0.45, coding.Categories.Single(c => c.Category == RunTimeCategories.Model).Share);
        Assert.Equal(1, coding.Categories.Sum(c => c.Share), 3);

        var build = report.Checks.Single(c => c.Source == RunTimeAttemptKinds.Coding && c.Name == "agent-check build" && c.Host is null);
        Assert.Equal(3, build.Count);
        Assert.Equal(1, build.Timeouts);
        Assert.Equal(1, build.Failures);
        Assert.Equal(0.3333, build.TimeoutShare);
        Assert.Equal(360, build.P50Seconds);
        Assert.Contains(report.Checks, c => c.Name == "agent-check build" && c.Host == "runner-01" && c.Count == 2);

        var buckets = report.LoadBuckets.Where(r => r.Category == RunTimeCategories.Build).ToList();
        Assert.Equal(1, buckets.Single(r => r.Bucket == "below-1x").Count);
        Assert.Equal(1, buckets.Single(r => r.Bucket == "2x-4x").Count);
        Assert.Equal(1, buckets.Single(r => r.Bucket == "above-8x").TimeoutShare);
        Assert.Equal(1, buckets.Single(r => r.Bucket == RunTimeReport.UnknownLoadBucket).Count);

        // Waiting for CPU: the 1,500 s check at load 120 and the 360 s check at load 30 ran at two per thread or more.
        var pressure = report.LoadPressure.Single(r => r.Source == RunTimeAttemptKinds.Coding && r.Category == "all");
        Assert.Equal(0.6, pressure.MeasuredHours);
        Assert.Equal(0.52, pressure.HighLoadHours);
        Assert.Equal(0.8611, pressure.HighLoadShare);
        Assert.Contains(report.LoadPressure, r => r.Source == RunTimeAttemptKinds.Coding && r.Category == RunTimeCategories.Build);
        // The review check carries no load: it counts as check time, never as measured or high-load time.
        var reviewPressure = report.LoadPressure.Single(r => r.Source == RunTimeAttemptKinds.Review && r.Category == "all");
        Assert.Equal(0.17, reviewPressure.CheckHours);
        Assert.Equal(0, reviewPressure.MeasuredHours);
        Assert.Equal(0, reviewPressure.HighLoadShare);

        Assert.Equal(2, report.Cpu.Runs);
        Assert.Equal(1500, report.Cpu.P50Seconds);
        Assert.Equal("ProductFailure", Assert.Single(report.Review.Outcomes).Outcome);
        Assert.Equal(600, report.Review.P50WallSeconds);
        Assert.Equal(420, report.Integration.P50Seconds);
        Assert.Equal(2, report.Days.Count(d => d.Kind == RunTimeAttemptKinds.Coding));
        Assert.Contains(report.Groups, g => g.Dimension == "host" && g.Value == "runner-01");
    }

    [Theory]
    [InlineData(11.9, 12, "below-1x")]
    [InlineData(12, 12, "1x-2x")]
    [InlineData(30, 12, "2x-4x")]
    [InlineData(60, 12, "4x-8x")]
    [InlineData(97, 12, "above-8x")]
    [InlineData(30, 28, "1x-2x")]
    public void LoadBucket_ScalesWithTheHostThreadCount(double load, int cores, string bucket)
    {
        Assert.Equal(bucket, RunTimeReport.LoadBucket(load, cores));
        // High load is exactly the 2x buckets and above.
        var check = new RunTimeCheck("b", RunTimeCategories.Build, T0, 60, 0, false, true) { Load1 = load, CpuCores = cores };
        Assert.Equal(bucket is "2x-4x" or "4x-8x" or "above-8x", RunTimeReport.IsHighLoad(check));
    }

    // ---- helpers ----

    internal static CodingAttemptFacts Facts() =>
        new("run_1", "AGT-1", "/w", null, null, "runner-01", null, null, null);

    private static (DateTime, string, string) System(DateTime ts, string text) => (ts, "system", text);

    private static IEnumerable<(DateTime, string, string)> Started(DateTime ts)
        => [System(ts, "[runner] Started codex CLI (PID 1), model=gpt-5.5, thinking=high")];

    private static (DateTime, string, string) Exited(DateTime ts, string outcome)
        => System(ts, $"[runner] CLI exited 0; launchFailed=False typedOutcome={outcome} recovery=TerminateHonestly classifier=1 legacyOutcome=Done");

    internal static (DateTime, string, string) CodexStarted(DateTime ts, string id, string command)
        => (ts, "stdout", JsonSerializer.Serialize(new
        {
            type = "item.started",
            item = new { id, type = "command_execution", command, aggregated_output = "", exit_code = (int?)null, status = "in_progress" },
        }));

    internal static (DateTime, string, string) CodexCompleted(DateTime ts, string id, string command, int exitCode, string output = "")
        => (ts, "stdout", JsonSerializer.Serialize(new
        {
            type = "item.completed",
            item = new { id, type = "command_execution", command, aggregated_output = output, exit_code = exitCode, status = "completed" },
        }));

    private static (DateTime, string, string) ClaudeToolUse(DateTime ts, string id, string command)
        => (ts, "stdout", JsonSerializer.Serialize(new
        {
            type = "assistant",
            message = new { content = new object[] { new { type = "tool_use", id, name = "Bash", input = new { command } } } },
        }));

    private static (DateTime, string, string) ClaudeToolResult(DateTime ts, string id, string content, bool isError)
        => (ts, "stdout", JsonSerializer.Serialize(new
        {
            type = "user",
            message = new { role = "user", content = new object[] { new { tool_use_id = id, type = "tool_result", content, is_error = isError } } },
        }));

    internal static Contract.ReviewReportRequest Report(string outcome, params Contract.ReviewCommandEvidenceDto[] commands)
        => new("exec", "inst", "lease", 1, "key", outcome, null, null,
            new Contract.ReviewWorkspaceProofDto("repo", "", "", "", false, false, "ws", "ns"),
            new Contract.ReviewEnvironmentDto("kori-docker", "exec", "inst", "linux", "x64", "10",
                new Dictionary<string, string>(), new Dictionary<string, string>()),
            commands, [], []);

    internal static Contract.ReviewCommandEvidenceDto Command(string stepId, string phase, string kind, string file,
        string[] args, DateTime start, DateTime end, int? exit, string? model = null)
        => new(stepId, stepId, file, args, "", "", "", start, end, exit, null, "", "",
            Phase: phase, ExecutionKind: kind, HostId: "kori-docker", Model: model);

    private static RunTimeBreakdown Coding(string id, DateTime start, params (string Category, double Seconds)[] categories) => new()
    {
        Kind = RunTimeAttemptKinds.Coding, AttemptId = id, TaskKey = "AGT-" + id, WatchPath = "/w",
        StartedAt = start, FinishedAt = start.AddSeconds(categories.Sum(c => c.Seconds)), Finished = true,
        WallSeconds = categories.Sum(c => c.Seconds), HasCommandEvents = true,
        Categories = categories.ToDictionary(c => c.Category, c => c.Seconds), Cli = "codex", Model = "gpt-5.5",
    };

    private static RunTimeCheck Check(string name, string category, double seconds, int exit, double load)
        => new(name, category, T0, seconds, exit, CodingRunTimeBuilder.TimeoutExitCodes.Contains(exit), true)
        { Load1 = load, CpuCores = 12 };
}
