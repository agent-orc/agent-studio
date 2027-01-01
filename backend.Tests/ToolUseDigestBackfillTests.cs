using System.Text.Json;
using AgentStudio.Projects;
using AgentStudio.Secrets;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using Xunit.Abstractions;

namespace AgentStudio.Tests;

/// <summary>
/// The tool-use digest is computed in the same log read as the run-time
/// breakdown (AGT-5769, Do item 4): a live coding completion records both,
/// and the backfill fills in a digest even for an attempt whose breakdown
/// was already stored before this store existed.
/// </summary>
public sealed class ToolUseDigestBackfillTests : IDisposable
{
    private static readonly DateTime T0 = new(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "tool-use-digest-backfill-" + Guid.NewGuid().ToString("N"));
    private readonly ITestOutputHelper _output;

    public ToolUseDigestBackfillTests(ITestOutputHelper output) => _output = output;

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public void Sequence_uses_the_attempt_window_and_returns_only_ten_redacted_call_measurements()
    {
        var (watch, scanner, _, digests, recorder) = Setup();
        var folder = SeedTask(watch, "AGT-17");
        WriteSessions(folder, ("run_17", T0, T0.AddMinutes(21)));
        var lines = new List<string>();
        for (var index = 0; index < 17; index++)
        {
            var at = T0.AddMinutes(index + 1);
            var command = index == 8 ? "agent-check.sh build" : "pwd";
            lines.Add(Line(RunTimeBreakdownTests.CodexStarted(at, $"c{index}", command)));
            lines.Add(Line(RunTimeBreakdownTests.CodexCompleted(at.AddSeconds(2), $"c{index}", command,
                index == 8 ? 1 : 0, "hidden-message")));
        }
        WriteLog(folder, [.. lines]);
        recorder.EnqueueCodingAttempt(scanner.ScanAllJobsWithArchive().Single(task => task.Key == "AGT-17"), "run_17", "runner-01");
        Assert.Equal(1, recorder.DrainForTests());
        var digest = Assert.Single(digests.Read(null, T0.AddDays(1)));
        var fingerprint = Assert.Single(digest.FailedCalls).Fingerprint;
        var calls = recorder.ToolUseSequence(digest, fingerprint);
        Assert.Equal(10, calls.Count);
        Assert.Equal(fingerprint, calls[5].Fingerprint);
        Assert.Equal(1, calls[5].ExitCode);
        Assert.Equal(2000d, calls[5].DurationMs);
        Assert.Equal(14L, calls[5].OutputBytes);
        Assert.DoesNotContain("hidden-message", JsonSerializer.Serialize(calls));
        Assert.Empty(recorder.ToolUseSequence(digest, "missing"));
        Assert.Empty(recorder.ToolUseSequence(digest with { WatchPath = watch + "-other" }, fingerprint));
    }

    [Fact]
    public void LiveCompletion_RecordsTheDigestBesideTheBreakdown()
    {
        var (watch, scanner, store, digests, recorder) = Setup();
        var folder = SeedTask(watch, "AGT-1");
        WriteSessions(folder, ("run_1", T0, T0.AddMinutes(21)));
        WriteLog(folder,
            System(T0.AddSeconds(1), "[runner] Started codex CLI (PID 4), model=gpt-5.5-codex, thinking=high"),
            Line(RunTimeBreakdownTests.CodexStarted(T0.AddMinutes(1), "c1", "bash -lc 'scripts/agent-check.sh build'")),
            Line(RunTimeBreakdownTests.CodexCompleted(T0.AddMinutes(11), "c1", "bash -lc 'scripts/agent-check.sh build'", 0)),
            System(T0.AddMinutes(20).AddSeconds(1), "[runner] CLI exited 0; launchFailed=False typedOutcome=SuccessfulCompletion recovery=TerminateHonestly"));
        var task = scanner.ScanAllJobsWithArchive().Single(t => t.Key == "AGT-1");

        recorder.EnqueueCodingAttempt(task, "run_1", "runner-01");
        Assert.Equal(1, recorder.DrainForTests());

        Assert.Single(store.Read(null, T0.AddDays(1)));
        var digest = Assert.Single(digests.Read(null, T0.AddDays(1)));
        Assert.Equal("run_1", digest.AttemptId);
        Assert.Equal("AGT-1", digest.TaskKey);
        Assert.Equal(1, digest.CheckCalls);
        Assert.Contains(digest.Calls, c => c.Class == ToolUseClasses.Shell && c.Count == 1);
    }

    [Fact]
    public void Store_ASuccessfulAppendProducesAReadableDigestAfterATornPriorAppend()
    {
        var root = Path.Combine(_root, "tool-use-digest-torn");
        Directory.CreateDirectory(root);
        var store = new ToolUseDigestStore(root);
        // A crash mid-write leaves the day file's last line without a trailing newline.
        File.WriteAllText(Path.Combine(root, T0.ToString("yyyy-MM-dd") + ".jsonl"),
            "{\"attemptId\":\"run_earlier\",\"taskKe");

        store.Append(new ToolUseDigest { AttemptId = "run_torn", TaskKey = "AGT-9", WatchPath = "/w", StartedAt = T0, ComputedAt = T0.AddHours(1) });

        var read = Assert.Single(store.Read(null, T0.AddDays(1)));
        Assert.Equal("run_torn", read.AttemptId);
    }

    [Fact]
    public void Backfill_FillsAMissingDigestEvenWhenTheBreakdownAlreadyExists()
    {
        var (watch, scanner, store, digests, recorder) = Setup();
        var folder = SeedTask(watch, "AGT-2");
        WriteSessions(folder, ("run_2", T0, T0.AddMinutes(10)));
        WriteLog(folder,
            System(T0.AddSeconds(1), "[runner] Started codex CLI (PID 4), model=gpt-5.5, thinking=high"),
            Line(RunTimeBreakdownTests.CodexStarted(T0.AddMinutes(1), "c1", "bash -lc 'scripts/agent-check.sh test Foo'")),
            Line(RunTimeBreakdownTests.CodexCompleted(T0.AddMinutes(5), "c1", "bash -lc 'scripts/agent-check.sh test Foo'", 0)),
            System(T0.AddMinutes(9).AddSeconds(1), "[runner] CLI exited 0; launchFailed=False typedOutcome=SuccessfulCompletion recovery=TerminateHonestly"));
        // Simulate a breakdown recorded before this store existed: present in RunTimeStore, absent from ToolUseDigestStore.
        store.Append(new RunTimeBreakdown
        {
            Kind = RunTimeAttemptKinds.Coding, AttemptId = "run_2", TaskKey = "AGT-2", WatchPath = watch,
            StartedAt = T0, FinishedAt = T0.AddMinutes(10), Finished = true, WallSeconds = 600, ComputedAt = T0.AddHours(1),
        });

        var project = new WatchPathEntry { Name = "Demo", Path = watch };
        var result = recorder.Backfill(project, T0, T0.AddDays(1));

        Assert.Equal(0, result.CodingRecorded);
        Assert.Equal(1, result.ToolUseDigestsRecorded);
        var digest = Assert.Single(digests.Read(null, T0.AddDays(1)));
        Assert.Equal("run_2", digest.AttemptId);
        Assert.Equal(1, digest.CheckCalls);

        var rerun = recorder.Backfill(project, T0, T0.AddDays(1));
        Assert.Equal(0, rerun.ToolUseDigestsRecorded);
    }

    /// <summary>
    /// AGT-5769, Do item 6: run the backfill once over a full week and report counts only.
    /// This runner host holds no card folders from a live development installation (no
    /// <c>TaskRepository</c> with real history is reachable from an isolated task worktree),
    /// so the week is a synthetic fixture spanning the same seven scenario shapes the G1 to G8
    /// unit tests cover, one card per day. The printed counts are what Do item 6 asks for;
    /// they are copied into <c>results/backfill-counts.md</c> as a labeled synthetic run.
    /// </summary>
    [Fact]
    public void Backfill_OneSyntheticWeekProducesBoundedCounts()
    {
        var (watch, scanner, store, digests, recorder) = Setup();
        var scenarios = new Func<DateTime, string, IEnumerable<string>>[]
        {
            NormalBuildPass, FailThenRetrySameFingerprint, RepeatedReadsOfOneFile,
            PollingWhileACheckWaits, TimeoutThenRerunSameFamily, OneLargeOutput, MixedClassesWithOneFailure,
        };

        for (var day = 0; day < 7; day++)
        {
            for (var n = 0; n < 2; n++)
            {
                var key = $"AGT-{100 + day * 2 + n}";
                var attemptId = $"run_{day}_{n}";
                var start = T0.AddDays(day).AddHours(n * 6);
                var folder = SeedTask(watch, key);
                WriteSessions(folder, (attemptId, start, start.AddMinutes(20)));
                WriteLog(folder, scenarios[(day * 2 + n) % scenarios.Length](start, attemptId).ToArray());
            }
        }

        var project = new WatchPathEntry { Name = "Demo", Path = watch };
        var result = recorder.Backfill(project, T0, T0.AddDays(8));
        var all = digests.Read(null, T0.AddDays(8));
        var view = ToolUseWeeklyFold.Fold("Demo", "7d", T0, T0.AddDays(8), all);

        var digestBytes = all.Select(d => (double)JsonSerializer.SerializeToUtf8Bytes(d, Json).Length)
            .OrderBy(v => v).ToList();
        var viewBytes = JsonSerializer.SerializeToUtf8Bytes(view, Json).Length;
        var callsByClass = all.SelectMany(d => d.Calls).GroupBy(c => c.Class)
            .ToDictionary(g => g.Key, g => g.Sum(c => c.Count));

        _output.WriteLine("AGT-5769 backfill counts (synthetic 7-day fixture, no live development installation reachable):");
        _output.WriteLine($"attempts={all.Count} codingRecorded={result.CodingRecorded} digestsRecorded={result.ToolUseDigestsRecorded}");
        _output.WriteLine($"calls.byClass={string.Join(",", callsByClass.Select(kv => $"{kv.Key}={kv.Value}"))}");
        _output.WriteLine($"findings.failedCalls={all.Sum(d => d.FailedCalls.Sum(f => f.Count))} " +
            $"retries={all.Sum(d => d.Retries.Sum(r => r.Count))} " +
            $"repeatedReads={all.Sum(d => d.RepeatedReads.Sum(r => r.Count))} " +
            $"timeoutReruns={all.Sum(d => d.TimeoutReruns.Sum(r => r.Reruns))} " +
            $"largeOutputs={all.Sum(d => d.LargeOutputs.Sum(o => o.Count))}");
        _output.WriteLine($"digestBytes.median={CycleTimeStatistics.Median(digestBytes)} " +
            $"digestBytes.p90={Percentile(digestBytes, 0.90)} viewBytes={viewBytes}");

        Assert.Equal(14, all.Count);
        Assert.True(viewBytes <= ToolUseWeeklyFold.MaxViewBytes);
    }

    private static double Percentile(IReadOnlyList<double> sorted, double p)
    {
        if (sorted.Count == 0) return 0;
        var rank = (int)Math.Ceiling(p * sorted.Count) - 1;
        return sorted[Math.Clamp(rank, 0, sorted.Count - 1)];
    }

    // ---- synthetic scenarios (mirror the G1-G8 unit tests, one card per shape) ----

    private static IEnumerable<string> NormalBuildPass(DateTime t, string id) =>
    [
        System(t, "[runner] Started codex CLI (PID 1), model=gpt-5.5"),
        Line(RunTimeBreakdownTests.CodexStarted(t.AddMinutes(1), "c1", "bash -lc 'scripts/agent-check.sh build'")),
        Line(RunTimeBreakdownTests.CodexCompleted(t.AddMinutes(5), "c1", "bash -lc 'scripts/agent-check.sh build'", 0)),
        System(t.AddMinutes(6), "[runner] CLI exited 0; launchFailed=False typedOutcome=SuccessfulCompletion recovery=TerminateHonestly"),
    ];

    private static IEnumerable<string> FailThenRetrySameFingerprint(DateTime t, string id) =>
    [
        System(t, "[runner] Started claude CLI (PID 1), model=claude-opus-5-5"),
        Line(ClaudeUse(t.AddMinutes(1), "t1", "Bash", new { command = "scripts/agent-check.sh test Foo" })),
        Line(ClaudeResult(t.AddMinutes(2), "t1", "Exit code 1\nfail", true)),
        Line(ClaudeUse(t.AddMinutes(3), "t2", "Read", new { file_path = "backend/Foo.cs" })),
        Line(ClaudeResult(t.AddMinutes(4), "t2", "contents", false)),
        Line(ClaudeUse(t.AddMinutes(5), "t3", "Bash", new { command = "scripts/agent-check.sh test Foo" })),
        Line(ClaudeResult(t.AddMinutes(6), "t3", "ok", false)),
        System(t.AddMinutes(7), "[runner] CLI exited 0; launchFailed=False typedOutcome=SuccessfulCompletion recovery=TerminateHonestly"),
    ];

    private static IEnumerable<string> RepeatedReadsOfOneFile(DateTime t, string id) =>
    [
        System(t, "[runner] Started claude CLI (PID 1), model=claude-opus-5-5"),
        Line(ClaudeUse(t.AddMinutes(1), "r1", "Read", new { file_path = "backend/Bar.cs" })),
        Line(ClaudeResult(t.AddMinutes(2), "r1", "a", false)),
        Line(ClaudeUse(t.AddMinutes(3), "r2", "Read", new { file_path = "backend/Bar.cs" })),
        Line(ClaudeResult(t.AddMinutes(4), "r2", "a", false)),
        Line(ClaudeUse(t.AddMinutes(5), "r3", "Read", new { file_path = "backend/Bar.cs" })),
        Line(ClaudeResult(t.AddMinutes(6), "r3", "a", false)),
        System(t.AddMinutes(7), "[runner] CLI exited 0; launchFailed=False typedOutcome=SuccessfulCompletion recovery=TerminateHonestly"),
    ];

    private static IEnumerable<string> PollingWhileACheckWaits(DateTime t, string id) =>
    [
        System(t, "[runner] Started codex CLI (PID 1), model=gpt-5.5"),
        Line(RunTimeBreakdownTests.CodexStarted(t.AddMinutes(1), "c1", "bash -lc 'scripts/agent-check.sh build'")),
        Line(RunTimeBreakdownTests.CodexStarted(t.AddMinutes(2), "c2", "sleep 300")),
        Line(RunTimeBreakdownTests.CodexCompleted(t.AddMinutes(2.1), "c2", "sleep 300", 0)),
        Line(RunTimeBreakdownTests.CodexStarted(t.AddMinutes(3), "c3", "tail -n 20 results/agent-check/build.log")),
        Line(RunTimeBreakdownTests.CodexCompleted(t.AddMinutes(3.1), "c3", "tail -n 20 results/agent-check/build.log", 0)),
        Line(RunTimeBreakdownTests.CodexCompleted(t.AddMinutes(5), "c1", "bash -lc 'scripts/agent-check.sh build'", 0)),
        System(t.AddMinutes(6), "[runner] CLI exited 0; launchFailed=False typedOutcome=SuccessfulCompletion recovery=TerminateHonestly"),
    ];

    private static IEnumerable<string> TimeoutThenRerunSameFamily(DateTime t, string id) =>
    [
        System(t, "[runner] Started codex CLI (PID 1), model=gpt-5.5"),
        Line(RunTimeBreakdownTests.CodexStarted(t.AddMinutes(1), "c1", "bash -lc 'scripts/agent-check.sh build'")),
        Line(RunTimeBreakdownTests.CodexCompleted(t.AddMinutes(11), "c1", "bash -lc 'scripts/agent-check.sh build'", 124)),
        Line(RunTimeBreakdownTests.CodexStarted(t.AddMinutes(12), "c2", "bash -lc 'scripts/agent-check.sh build'")),
        Line(RunTimeBreakdownTests.CodexCompleted(t.AddMinutes(18), "c2", "bash -lc 'scripts/agent-check.sh build'", 0)),
        System(t.AddMinutes(19), "[runner] CLI exited 0; launchFailed=False typedOutcome=SuccessfulCompletion recovery=TerminateHonestly"),
    ];

    private static IEnumerable<string> OneLargeOutput(DateTime t, string id)
    {
        var big = new string('x', 45_000);
        return
        [
            System(t, "[runner] Started claude CLI (PID 1), model=claude-opus-5-5"),
            Line(ClaudeUse(t.AddMinutes(1), "t1", "Bash", new { command = "cat backend/Generated.cs" })),
            Line(ClaudeResult(t.AddMinutes(2), "t1", big, false)),
            System(t.AddMinutes(3), "[runner] CLI exited 0; launchFailed=False typedOutcome=SuccessfulCompletion recovery=TerminateHonestly"),
        ];
    }

    private static IEnumerable<string> MixedClassesWithOneFailure(DateTime t, string id) =>
    [
        System(t, "[runner] Started claude CLI (PID 1), model=claude-opus-5-5"),
        Line(ClaudeUse(t.AddMinutes(1), "t1", "Grep", new { pattern = "TODO" })),
        Line(ClaudeResult(t.AddMinutes(2), "t1", "no matches", false)),
        Line(ClaudeUse(t.AddMinutes(3), "t2", "Edit", new { file_path = "backend/Baz.cs" })),
        Line(ClaudeResult(t.AddMinutes(4), "t2", "edited", false)),
        Line(ClaudeUse(t.AddMinutes(5), "t3", "Write", new { file_path = "backend/Qux.cs" })),
        Line(ClaudeResult(t.AddMinutes(6), "t3", "written", false)),
        Line(ClaudeUse(t.AddMinutes(7), "t4", "WebFetch", new { url = "https://example.com/a" })),
        Line(ClaudeResult(t.AddMinutes(8), "t4", "fetched", false)),
        Line(ClaudeUse(t.AddMinutes(9), "t5", "Bash", new { command = "rg -n Foo" })),
        Line(ClaudeResult(t.AddMinutes(10), "t5", "Exit code 2\nno matches", true)),
        System(t.AddMinutes(11), "[runner] CLI exited 0; launchFailed=False typedOutcome=SuccessfulCompletion recovery=TerminateHonestly"),
    ];

    private static (DateTime, string, string) ClaudeUse(DateTime ts, string id, string name, object input)
        => (ts, "stdout", JsonSerializer.Serialize(new
        {
            type = "assistant",
            message = new { content = new object[] { new { type = "tool_use", id, name, input } } },
        }));

    private static (DateTime, string, string) ClaudeResult(DateTime ts, string id, string content, bool isError)
        => (ts, "stdout", JsonSerializer.Serialize(new
        {
            type = "user",
            message = new { role = "user", content = new object[] { new { tool_use_id = id, type = "tool_result", content, is_error = isError } } },
        }));

    // ---- fixture ----

    private (string Watch, TaskScannerService Scanner, RunTimeStore Store, ToolUseDigestStore Digests, RunTimeRecorder Recorder) Setup()
    {
        var watch = Path.Combine(_root, "tasks");
        Directory.CreateDirectory(watch);
        var scanner = Scanner(watch);
        var store = new RunTimeStore(Path.Combine(_root, "run-time"));
        var digests = new ToolUseDigestStore(Path.Combine(_root, "tool-use-digest"));
        var recorder = new RunTimeRecorder(store, scanner, NullLogger<RunTimeRecorder>.Instance,
            time: new FixedTime(T0.AddDays(1)), toolUseDigests: digests, secrets: new SecretValueScrubber(new FixedTime(T0.AddDays(1))));
        return (watch, scanner, store, digests, recorder);
    }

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

    private static string SeedTask(string watch, string key)
    {
        var dir = Path.Combine(watch, TaskStates.Completed, key);
        Directory.CreateDirectory(Path.Combine(dir, "logs"));
        File.WriteAllText(Path.Combine(dir, "task.json"), JsonSerializer.Serialize(new
        {
            id = key, key, title = key, state = TaskStates.Completed, order = 1, agent = "codex",
            createdAt = T0, enteredLaneAt = T0,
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

    private sealed class FixedTime(DateTime now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(now, TimeSpan.Zero);
    }
}
