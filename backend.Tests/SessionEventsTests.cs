using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// Locks in the contract for session telemetry: every start / continue /
/// recovery must produce a row in <c>logs/session-events.jsonl</c>, the
/// captured session id must backfill the latest row after the run, and the
/// session chain in <c>task.json</c> must accumulate ids and break cleanly
/// at <c>(recovery)</c> markers.
///
/// The user explicitly asked for visibility into "was the session continued
/// or not". Without these tests, a refactor of <c>SetJobSessionName</c> /
/// <c>OnCliFinished</c> can silently drop the chain and the chip in the UI
/// would go quiet.
/// </summary>
public class SessionEventsTests : IDisposable
{
    private readonly string _watchPath;

    public SessionEventsTests()
    {
        _watchPath = Path.Combine(Path.GetTempPath(), "agent-taskboard-tests-" + Guid.NewGuid().ToString("N"));
        foreach (var state in TaskStates.All)
        {
            Directory.CreateDirectory(Path.Combine(_watchPath, state));
        }
    }

    public void Dispose()
    {
        try { Directory.Delete(_watchPath, recursive: true); } catch { /* best-effort */ }
    }

    private (TaskScannerService Scanner, TaskSessionLog Sessions) BuildServices()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["WatchPaths:0:Name"] = "test",
                ["WatchPaths:0:Path"] = _watchPath
            })
            .Build();
        var summary = new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config);
        var scanner = new TaskScannerService(config, NullLogger<TaskScannerService>.Instance, summary);
        var sessions = new TaskSessionLog(scanner, NullLogger<TaskSessionLog>.Instance);
        return (scanner, sessions);
    }

    [Fact]
    public void A_run_recorded_before_the_web_access_level_still_opens()
    {
        WriteJob(TaskStates.Progress, "old-run");
        var (_, sessions) = BuildServices();
        var logs = Directory.CreateDirectory(Path.Combine(_watchPath, TaskStates.Progress, "old-run", "logs")).FullName;
        File.WriteAllText(Path.Combine(logs, "session-events.jsonl"),
            """{"ts":"2026-11-01T10:00:00Z","kind":"start","cli":"claude","model":"claude-opus-5","resumed":false}""" + "\n");
        sessions.AppendSessionEvent("old-run", new SessionEvent
        {
            Ts = new DateTime(2026, 12, 28, 10, 0, 0, DateTimeKind.Utc), Kind = "continue", Cli = "claude",
            WebAccess = AgentStudio.TaskServer.Contracts.RunWebAccess.NoWeb,
        }, _watchPath);

        var runs = RunTimelineBuilder.Build(sessions.ReadSessionEvents("old-run", _watchPath), [],
            new DateTime(2026, 12, 28, 11, 0, 0, DateTimeKind.Utc)).Runs;

        Assert.Equal(2, runs.Count);
        Assert.Equal("claude-opus-5", runs[0].Model);
        Assert.Null(runs[0].WebAccess);
        Assert.Equal("no web", runs[1].WebAccess);
    }

    private void WriteJob(string state, string slug, string? sessionName = null, string[]? sessionChain = null)
    {
        var dir = Path.Combine(_watchPath, state, slug);
        Directory.CreateDirectory(dir);
        var fields = new Dictionary<string, object?>
        {
            ["id"] = slug,
            ["title"] = slug,
            ["state"] = state,
            ["order"] = 1,
            ["agent"] = "claude"
        };
        if (sessionName != null) fields["sessionName"] = sessionName;
        if (sessionChain != null) fields["sessionChain"] = sessionChain;
        File.WriteAllText(Path.Combine(dir, "task.json"),
            JsonSerializer.Serialize(fields, new JsonSerializerOptions { WriteIndented = true }));
    }

    [Fact]
    public void AppendSessionEvent_WritesJsonlRow()
    {
        WriteJob(TaskStates.Progress, "demo-task");
        var (_, sessions) = BuildServices();

        var ok = sessions.AppendSessionEvent("demo-task", new SessionEvent
        {
            Ts = new DateTime(2026, 5, 1, 14, 22, 10, DateTimeKind.Utc),
            Kind = "continue",
            Cli = "claude",
            Model = "claude-opus-4-8",
            ThinkingLevel = "high",
            InputSessionId = "abc-123",
            CapturedSessionId = null,
            Resumed = true,
            Reason = null
        }, _watchPath);

        Assert.True(ok);
        var events = sessions.ReadSessionEvents("demo-task", _watchPath);
        Assert.Single(events);
        Assert.Equal("continue", events[0].Kind);
        Assert.Equal("claude", events[0].Cli);
        Assert.Equal("claude-opus-4-8", events[0].Model);
        Assert.Equal("high", events[0].ThinkingLevel);
        Assert.Equal("abc-123", events[0].InputSessionId);
        Assert.True(events[0].Resumed);
    }

    [Fact]
    public void ReadSessionEvents_TolerantToTornLines()
    {
        WriteJob(TaskStates.Progress, "demo-task");
        var (_, sessions) = BuildServices();
        sessions.AppendSessionEvent("demo-task", new SessionEvent { Ts = DateTime.UtcNow, Kind = "start" }, _watchPath);

        // Inject a malformed trailing line — simulates a torn write.
        var path = Path.Combine(_watchPath, TaskStates.Progress, "demo-task", "logs", "session-events.jsonl");
        File.AppendAllText(path, "{not-valid-json" + Environment.NewLine);

        sessions.AppendSessionEvent("demo-task", new SessionEvent { Ts = DateTime.UtcNow, Kind = "continue" }, _watchPath);

        var events = sessions.ReadSessionEvents("demo-task", _watchPath);
        Assert.Equal(2, events.Count); // torn line was skipped
        Assert.Equal("start", events[0].Kind);
        Assert.Equal("continue", events[1].Kind);
    }

    [Fact]
    public void BackfillLatestSessionEventCapturedId_RewritesLastRow()
    {
        WriteJob(TaskStates.Progress, "demo-task");
        var (_, sessions) = BuildServices();
        sessions.AppendSessionEvent("demo-task", new SessionEvent { Ts = DateTime.UtcNow, Kind = "start", Cli = "claude" }, _watchPath);
        sessions.AppendSessionEvent("demo-task", new SessionEvent { Ts = DateTime.UtcNow, Kind = "continue", Cli = "claude", InputSessionId = "abc-123", Resumed = true }, _watchPath);

        var ok = sessions.BackfillLatestSessionEventCapturedId("demo-task", "def-456", _watchPath);

        Assert.True(ok);
        var events = sessions.ReadSessionEvents("demo-task", _watchPath);
        Assert.Equal(2, events.Count);
        Assert.Null(events[0].CapturedSessionId); // first event untouched
        Assert.Equal("def-456", events[1].CapturedSessionId);
        Assert.Equal("abc-123", events[1].InputSessionId);
    }

    [Fact]
    public void BackfillLatestSessionEventHeadShaRange_RewritesLatestRangeOnly()
    {
        WriteJob(TaskStates.Progress, "demo-task");
        var (_, sessions) = BuildServices();
        sessions.AppendSessionEvent("demo-task", new SessionEvent
        {
            Ts = DateTime.UtcNow.AddMinutes(-2),
            Kind = "start",
            Cli = "claude",
            HeadShaBefore = "old-before",
            HeadShaAfter = "old-after"
        }, _watchPath);
        sessions.AppendSessionEvent("demo-task", new SessionEvent
        {
            Ts = DateTime.UtcNow.AddMinutes(-1),
            Kind = "continue",
            Cli = "claude",
            HeadShaBefore = "spawn-before",
            HeadShaAfter = null
        }, _watchPath);

        var ok = sessions.BackfillLatestSessionEventHeadShaRange(
            "demo-task", "integration-base", "task-tip", _watchPath);

        Assert.True(ok);
        var events = sessions.ReadSessionEvents("demo-task", _watchPath);
        Assert.Equal("old-before", events[0].HeadShaBefore);
        Assert.Equal("old-after", events[0].HeadShaAfter);
        Assert.Equal("integration-base", events[1].HeadShaBefore);
        Assert.Equal("task-tip", events[1].HeadShaAfter);
    }

    [Fact]
    public void CloseSessionEvent_RecordsTerminalResultAndDurationOnMatchingAttempt()
    {
        WriteJob(TaskStates.Progress, "demo-task");
        var (_, sessions) = BuildServices();
        sessions.AppendSessionEvent("demo-task", new SessionEvent
        {
            Ts = new DateTime(2026, 8, 8, 16, 8, 43, DateTimeKind.Utc),
            Kind = "start",
            Cli = "remote-runner",
            RunAttemptId = "run-54"
        }, _watchPath);

        var finishedAt = new DateTime(2026, 8, 8, 16, 36, 42, DateTimeKind.Utc);
        var ok = sessions.CloseSessionEvent("demo-task", new RunSessionCloseout
        {
            RunAttemptId = "run-54",
            FinishedAt = finishedAt,
            Status = RunStatuses.Completed,
            Result = "done",
            ExitCode = 0
        }, _watchPath);

        Assert.True(ok);
        var recorded = Assert.Single(sessions.ReadSessionEvents("demo-task", _watchPath));
        Assert.Equal(finishedAt, recorded.FinishedAt);
        Assert.Equal("done", recorded.Result);
        Assert.Equal(RunStatuses.Completed, recorded.Status);
        Assert.Equal(0, recorded.ExitCode);
        Assert.Equal(1_679, recorded.DurationSeconds);
    }

    [Fact]
    public void AppendSessionEvent_ClosesPreviousOpenRunBeforeWritingSuccessor()
    {
        WriteJob(TaskStates.Progress, "demo-task");
        var (_, sessions) = BuildServices();
        var startedAt = new DateTime(2026, 8, 8, 16, 0, 55, DateTimeKind.Utc);
        var continuedAt = startedAt.AddMinutes(26).AddSeconds(14);

        sessions.AppendSessionEvent("demo-task", new SessionEvent
        {
            Ts = startedAt,
            Kind = "start",
            Cli = "codex"
        }, _watchPath);
        sessions.AppendSessionEvent("demo-task", new SessionEvent
        {
            Ts = continuedAt,
            Kind = "continue",
            Cli = "codex"
        }, _watchPath);

        var recorded = sessions.ReadSessionEvents("demo-task", _watchPath);
        Assert.Equal(2, recorded.Count);
        Assert.Equal(continuedAt, recorded[0].FinishedAt);
        Assert.Equal("superseded", recorded[0].Result);
        Assert.Equal("superseded", recorded[0].Status);
        Assert.Equal(1_574, recorded[0].DurationSeconds);
        Assert.Null(recorded[1].FinishedAt);
        Assert.Single(recorded, item => item.FinishedAt is null);
    }

    /// <summary>
    /// Persistence link of the read-only execution-context data path
    /// (ASS-1739 / T1a): the snapshot the adapter's
    /// <c>DescribeContextSources</c> produces is stamped onto the <i>latest</i>
    /// session-event row at run finish and round-trips back through
    /// <see cref="TaskSessionLog.ReadSessionEvents"/> with its scalar header and
    /// per-source list intact, while the earlier event is left untouched. This
    /// closes the gap between the producer tests (DescribeContextSourcesTests /
    /// CliContextConventionsTests / ClaudeInitContextParserTests) and the
    /// timeline projection test (RunTimelineBuilderTests): without it nothing
    /// proves the context actually survives the durable JSONL it is persisted to.
    /// </summary>
    [Fact]
    public void BackfillLatestSessionEventExecutionContext_RewritesLatestRowOnly()
    {
        WriteJob(TaskStates.Progress, "demo-task");
        var (_, sessions) = BuildServices();
        sessions.AppendSessionEvent("demo-task", new SessionEvent
        {
            Ts = DateTime.UtcNow.AddMinutes(-2),
            Kind = "start",
            Cli = "claude"
        }, _watchPath);
        sessions.AppendSessionEvent("demo-task", new SessionEvent
        {
            Ts = DateTime.UtcNow.AddMinutes(-1),
            Kind = "continue",
            Cli = "claude"
        }, _watchPath);

        var ctx = new CliExecutionContext
        {
            Cli = "claude",
            Model = "claude-opus-4-8",
            PermissionMode = "bypassPermissions",
            Cwd = @"C:\work\checkout",
            CapturedAt = new DateTime(2026, 6, 10, 9, 0, 0, DateTimeKind.Utc),
            Source = "init-frame",
            Sources =
            [
                new CliContextSource
                {
                    Kind = CliContextSourceKinds.Memory,
                    Label = "Project memory",
                    Path = @"C:\work\checkout\CLAUDE.md",
                    Exists = true
                },
                new CliContextSource
                {
                    Kind = CliContextSourceKinds.Mcp,
                    Label = "gmail",
                    Detail = "connected"
                }
            ]
        };

        var ok = sessions.BackfillLatestSessionEventExecutionContext("demo-task", ctx, _watchPath);

        Assert.True(ok);
        var events = sessions.ReadSessionEvents("demo-task", _watchPath);
        Assert.Equal(2, events.Count);
        Assert.Null(events[0].ExecutionContext); // first event untouched

        var stored = events[1].ExecutionContext;
        Assert.NotNull(stored);
        Assert.Equal("claude", stored!.Cli);
        Assert.Equal("claude-opus-4-8", stored.Model);
        Assert.Equal("bypassPermissions", stored.PermissionMode);
        Assert.Equal(@"C:\work\checkout", stored.Cwd);
        Assert.Equal("init-frame", stored.Source);
        Assert.Contains(stored.Sources, s =>
            s.Kind == CliContextSourceKinds.Memory &&
            s.Path == @"C:\work\checkout\CLAUDE.md" &&
            s.Exists == true);
        Assert.Contains(stored.Sources, s =>
            s.Kind == CliContextSourceKinds.Mcp &&
            s.Label == "gmail" &&
            s.Detail == "connected");
    }

    /// <summary>
    /// A null context (the adapter returned nothing - unknown run, no init
    /// frame, no convention sources) is a no-op: the backfill reports false and
    /// leaves the latest row's <see cref="SessionEvent.ExecutionContext"/> unset
    /// rather than blanking an already-recorded snapshot.
    /// </summary>
    [Fact]
    public void BackfillLatestSessionEventExecutionContext_NullContext_IsNoOp()
    {
        WriteJob(TaskStates.Progress, "demo-task");
        var (_, sessions) = BuildServices();
        sessions.AppendSessionEvent("demo-task", new SessionEvent { Ts = DateTime.UtcNow, Kind = "start", Cli = "claude" }, _watchPath);

        var ok = sessions.BackfillLatestSessionEventExecutionContext("demo-task", null, _watchPath);

        Assert.False(ok);
        var events = sessions.ReadSessionEvents("demo-task", _watchPath);
        Assert.Single(events);
        Assert.Null(events[0].ExecutionContext);
    }

    [Fact]
    public void AppendSessionToChain_ExtendsChainAndUpdatesSessionName()
    {
        WriteJob(TaskStates.Progress, "demo-task", sessionName: "abc-123", sessionChain: ["abc-123"]);
        var (scanner, sessions) = BuildServices();

        sessions.AppendSessionToChain("demo-task", "def-456", _watchPath);

        var info = scanner.FindJob("demo-task", _watchPath)!;
        Assert.Equal(["abc-123", "def-456"], info.SessionChain);
        Assert.Equal("def-456", info.SessionName);
    }

    [Fact]
    public void AppendSessionToChain_IsIdempotentForSameTail()
    {
        WriteJob(TaskStates.Progress, "demo-task", sessionName: "abc-123", sessionChain: ["abc-123"]);
        var (scanner, sessions) = BuildServices();

        sessions.AppendSessionToChain("demo-task", "abc-123", _watchPath);

        var info = scanner.FindJob("demo-task", _watchPath)!;
        Assert.Equal(["abc-123"], info.SessionChain);
        Assert.Equal("abc-123", info.SessionName);
    }

    /// <summary>
    /// Recovery marker breaks the chain so the next captured id starts a new
    /// segment. The previous ids stay as history — they're the proof that
    /// the run did happen, even if the live session is gone.
    /// </summary>
    [Fact]
    public void MarkSessionChainRecovery_AppendsMarkerAndClearsCurrent()
    {
        WriteJob(TaskStates.Progress, "demo-task", sessionName: "abc-123", sessionChain: ["abc-123"]);
        var (scanner, sessions) = BuildServices();

        sessions.MarkSessionChainRecovery("demo-task", _watchPath);

        var info = scanner.FindJob("demo-task", _watchPath)!;
        Assert.Equal(["abc-123", "(recovery)"], info.SessionChain);
        // sessionName cleared so the next run mints fresh and AppendSessionToChain
        // doesn't dedupe it against the stale id.
        Assert.True(string.IsNullOrEmpty(info.SessionName));
    }

    [Fact]
    public void MarkSessionChainRecovery_NoOpOnEmptyChain()
    {
        // Brand-new job that's never started — there's nothing to mark a break on.
        WriteJob(TaskStates.Progress, "demo-task");
        var (scanner, sessions) = BuildServices();

        sessions.MarkSessionChainRecovery("demo-task", _watchPath);

        var info = scanner.FindJob("demo-task", _watchPath)!;
        Assert.Empty(info.SessionChain);
    }

    /// <summary>
    /// Job folders written before this PR shipped don't have <c>sessionChain</c>
    /// in <c>task.json</c>. The reader must derive a single-element chain from
    /// the legacy <c>sessionName</c> field so the UI shows continuity for old
    /// jobs instead of treating them as never-started.
    /// </summary>
    [Fact]
    public void SessionChain_ReadsLegacySessionNameAsSingleElement()
    {
        WriteJob(TaskStates.Progress, "legacy-task", sessionName: "legacy-uuid");
        var (scanner, _) = BuildServices();

        var info = scanner.FindJob("legacy-task", _watchPath)!;
        Assert.Equal(["legacy-uuid"], info.SessionChain);
    }

    [Fact]
    public void SessionChain_EmptyForBrandNewJob()
    {
        WriteJob(TaskStates.Progress, "fresh-task");
        var (scanner, _) = BuildServices();

        var info = scanner.FindJob("fresh-task", _watchPath)!;
        Assert.Empty(info.SessionChain);
    }

    /// <summary>
    /// The per-run passed-context snapshot is written to its own file under
    /// <c>logs/run-context/</c> (kept out of the polled events log) and the
    /// returned pointer must be a forward-slashed relative path under the job
    /// folder so the <c>/runs/{index}/context</c> endpoint can dereference it
    /// and the path-traversal guard can verify it stays inside the folder.
    /// </summary>
    [Fact]
    public void PersistRunContext_WritesFileAndReturnsRelativePointer()
    {
        WriteJob(TaskStates.Progress, "demo-task");
        var (scanner, sessions) = BuildServices();
        var folder = scanner.FindJob("demo-task", _watchPath)!.FolderPath;

        const string context = "PROMPT\n\n## Open items\n- carry these forward";
        var rel = sessions.PersistRunContext(folder, context);

        Assert.NotNull(rel);
        Assert.StartsWith("logs/run-context/", rel);
        Assert.DoesNotContain('\\', rel!); // forward-slashed for the endpoint guard

        var full = Path.Combine(folder, rel);
        Assert.True(File.Exists(full));
        Assert.Equal(context, File.ReadAllText(full));
    }
}
