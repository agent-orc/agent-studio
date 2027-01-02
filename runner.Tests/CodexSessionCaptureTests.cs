using System.Diagnostics;
using System.Text.Json;
using AgentRunner;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TestSupport;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Time.Testing;
using Xunit;
using Xunit.Abstractions;

namespace AgentRunner.Tests;

public sealed class CodexSessionCaptureTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(null, "CLI version probe failed (Win32Exception).")]
    [InlineData("exit 7", "Codex version probe exited 7.")]
    [InlineData("echo unexpected", "Codex version probe returned an invalid first stdout line (10 characters).")]
    [Trait("Category", "MachineBound")]
    [Trait(PlatformGate.TraitName, PlatformGate.Linux)]
    public void Failed_version_probe_reports_the_step_and_still_registers_the_launch(string? command, string expected)
    {
        PlatformGate.LinuxOnly("the version command is a shell stub");
        using var directory = new TempWorkspace("codex-ledger");
        var executable = Path.Combine(directory.Path, "version-probe");
        if (command is not null)
            ExecutableScript.Write(executable, $"#!/bin/sh\n{command}\n");
        var diagnostics = new List<string>();
        var capture = new CodexSessionCapture(new(directory.Path, "runner", "host", "project", "run", "lease", "instance", 1),
            diagnostics.Add);

        capture.Register(executable, directory.Path, new Dictionary<string, string?> { ["HOME"] = directory.Path }, null);

        Assert.Equal(expected, Assert.Single(diagnostics));
        var launch = Assert.Single(new CodexCallOutbox(directory.Path).OpenCaptures("runner")).Launch;
        Assert.Null(launch.CliVersion);
    }

    [Theory]
    [InlineData("2>/dev/null")]
    [InlineData(">/dev/null")]
    [Trait("Category", "MachineBound")]
    [Trait("Category", "ReviewFlaky")]
    public void Registration_records_the_first_version_line_while_a_descendant_holds_a_stream_open(string redirect)
    {
        if (!OperatingSystem.IsLinux()) return;
        using var directory = new TempWorkspace("codex-ledger");
        var executable = Path.Combine(directory.Path, "version-probe");
        ExecutableScript.Write(executable, $"""
            #!/bin/sh
            [ "$1" = "--version" ] || exit 1
            printf 'codex-cli 0.154.0\nextra output\n'
            /bin/sleep 30 {redirect} &
            echo "$!" > descendant.pid
            """);
        var capture = new CodexSessionCapture(new(directory.Path, "runner", "host", "project", "run", "lease", "instance", 1),
            output.WriteLine);

        capture.Register(executable, directory.Path, new Dictionary<string, string?> { ["HOME"] = directory.Path }, null);

        using var descendant = Process.GetProcessById(int.Parse(File.ReadAllText(Path.Combine(directory.Path, "descendant.pid"))));
        try
        {
            Assert.False(descendant.HasExited);
            var launch = Assert.Single(new CodexCallOutbox(directory.Path).OpenCaptures("runner")).Launch;
            Assert.Equal("0.154.0", launch.CliVersion);
        }
        finally
        {
            if (!descendant.HasExited) descendant.Kill();
        }
    }

    [Fact]
    public void Reader_uses_confirmed_thread_and_child_and_resumes_across_partial_lines_and_rotation()
    {
        using var directory = new TempWorkspace("codex-ledger");
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 1, 5, 6, 0, 0, TimeSpan.Zero));
        var now = clock.GetUtcNow();
        var started = now.AddSeconds(-20);
        var at = started.ToUnixTimeMilliseconds();
        var home = Path.Combine(directory.Path, "sessions");
        var folder = Path.Combine(home, now.ToString("yyyy"), now.ToString("MM"), now.ToString("dd"));
        Directory.CreateDirectory(folder);
        var root = Guid.NewGuid().ToString("D");
        var child = Guid.NewGuid().ToString("D");
        var stranger = Guid.NewGuid().ToString("D");
        var turn = Guid.NewGuid().ToString("D");
        var file = Path.Combine(folder, $"rollout-root-{root}.jsonl");
        var previous = started.AddDays(-3);
        File.WriteAllText(file, Meta(previous, root) + Usage(previous, root, turn, "previous"));
        var baseline = new FileInfo(file).Length;
        var anchor = CodexResponseParser.Hash(File.ReadAllBytes(file).AsSpan()[^(int)Math.Min(baseline, 512)..]);
        var launch = new CodexCallLaunch(new string('a', 64), "project", "run", "lease", "instance", "host", 1, at, null, null);
        using var worker = Process.GetCurrentProcess();
        var state = new CodexReaderState(home, worker.Id, new DateTimeOffset(worker.StartTime.ToUniversalTime())
            .ToUnixTimeMilliseconds(), root, new() { [file] = new(baseline, anchor, root, Baseline: true) },
            new(at, null, 0, null, null, "open"));
        var outbox = new CodexCallOutbox(directory.Path);
        outbox.Register("runner", launch, state);
        var observed = started.AddSeconds(1);
        var first = Usage(observed, root, turn, "first");
        File.AppendAllText(file, Context(observed, turn) + Tool(observed, "exec_command", """{"cmd":"tail build.log"}""")
            + first[..^6]);
        state = CodexSessionCapture.Drain(outbox, launch, state, null, _ => { }, clock: clock);
        Assert.Empty(outbox.Batch(launch.StreamId)!.Events);
        Assert.Equal(0, state.Progress.RejectedFrames);

        File.AppendAllText(file, first[^6..] + Tool(observed, "exec_command", """{"cmd":"tail build.log"}""")
            + Usage(observed, root, turn, "second")
            + Tool(observed, "write_stdin", """{"chars":""}""") + Usage(observed, root, turn, "third")
            + Tool(observed, "write_stdin", """{"chars":""}""")
            + Tool(observed, "exec_command", """{"cmd":"apply-fix"}""") + Usage(observed, root, turn, "fourth"));
        File.WriteAllText(Path.Combine(folder, $"rollout-child-{child}.jsonl"),
            Meta(observed, child, root) + Context(observed, turn) + Usage(observed, child, turn, "child"));
        File.WriteAllText(Path.Combine(folder, $"rollout-other-{stranger}.jsonl"),
            Meta(observed, stranger, Guid.NewGuid().ToString("D")) + Usage(observed, stranger, turn, "stranger"));

        outbox = new CodexCallOutbox(directory.Path);
        state = Assert.Single(outbox.OpenCaptures("runner")).Reader;
        state = CodexSessionCapture.Drain(outbox, launch, state, null, _ => { }, clock: clock);
        var batch = outbox.Batch(launch.StreamId)!;
        Assert.Equal(new[] { "work", "status", "wait", "work", "unknown" }, batch.Events.Select(x => x.Kind));
        Assert.Equal(new long[] { 1, 2, 3, 4, 5 }, batch.Events.Select(x => x.Sequence));
        Assert.Equal(2, batch.Events.Select(x => x.SessionRef).Distinct().Count());
        Assert.DoesNotContain(batch.Events, call => call.ResponseAlias == CodexResponseParser.Hash("codex-response-v1:resp_previous"));
        Assert.DoesNotContain(batch.Events, call => call.ResponseAlias == CodexResponseParser.Hash("codex-response-v1:resp_stranger"));

        var rotated = file + ".1";
        File.Move(file, rotated);
        File.AppendAllText(rotated, Usage(observed, root, turn, null));
        state = CodexSessionCapture.Drain(outbox, launch, state, "interrupted", _ => { }, clock: clock);
        var terminal = outbox.Batch(launch.StreamId)!;
        Assert.Equal(6, terminal.Events.Count);
        Assert.Equal(batch.Events, terminal.Events.Take(5));
        Assert.Null(terminal.Events[^1].ResponseAlias);
        Assert.Equal("interrupted", terminal.Progress.State);
        Assert.Null(terminal.Progress.GapFromMs);
        Assert.False(state.Files.ContainsKey(file));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Dead_worker_is_final_drained_and_an_unacknowledged_batch_survives_reconnect(bool review)
    {
        using var directory = new TempWorkspace("codex-ledger");
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 1, 5, 6, 0, 0, TimeSpan.Zero));
        var now = clock.GetUtcNow();
        var start = now.AddSeconds(-20);
        var at = start.ToUnixTimeMilliseconds();
        var sessions = Path.Combine(directory.Path, "sessions");
        var folder = Path.Combine(sessions, now.ToString("yyyy"), now.ToString("MM"), now.ToString("dd"));
        Directory.CreateDirectory(folder);
        var root = Guid.NewGuid().ToString("D");
        var turn = Guid.NewGuid().ToString("D");
        File.WriteAllText(Path.Combine(folder, $"rollout-{root}.jsonl"), Meta(start, root) + Context(start, turn)
            + Usage(start, root, turn, "complete") + "{unfinished");
        var launch = new CodexCallLaunch(new string('e', 64), "project", "run", "lease", "instance", "host", 1, at, null, null,
            ReviewStepId: review ? "aspect-code-quality" : null);
        var outbox = new CodexCallOutbox(directory.Path);
        outbox.Register("runner", launch, new(sessions, int.MaxValue, at, root, new(), new(at, null, 0, null, null, "open")));
        Assert.Empty(outbox.OpenCaptures("runner", !review));
        Assert.Empty(outbox.PendingStreams("runner", !review));
        var failed = new CodexCallDelivery(directory.Path, "runner", (_, _, _) => throw new HttpRequestException(), _ => { }, clock, review);
        await Assert.ThrowsAsync<HttpRequestException>(() => failed.FlushAsync(default));
        var pending = outbox.Batch(launch.StreamId)!;
        Assert.Single(pending.Events);
        Assert.Equal(1, pending.Progress.RejectedFrames);
        Assert.Equal("interrupted", pending.Progress.State);
        Assert.NotNull(pending.Progress.GapFromMs);
        var restarted = new CodexCallDelivery(directory.Path, "runner", (_, batch, _) =>
        {
            Assert.Equal(pending.Events, batch.Events);
            Assert.Equal(pending.Progress, batch.Progress);
            return Task.FromResult(new CodexCallAck(launch.StreamId, 1, batch.Progress.ObservedAtMs, 1, 0, 0));
        }, _ => { }, clock, review);
        await restarted.FlushAsync(default);
        Assert.Empty(outbox.PendingStreams("runner", review));
    }

    [Fact]
    public async Task Failed_final_write_keeps_the_cursor_and_retries_with_the_original_terminal_state()
    {
        using var directory = new TempWorkspace("codex-ledger");
        var (outbox, launch, initial, file, root, started, clock) = Register(directory.Path);
        var turn = Guid.NewGuid().ToString("D");
        File.AppendAllText(file, Context(started, turn) + Usage(started, root, turn, "first")
            + Usage(started, root, turn, "second"));

        using var database = new SqliteConnection($"Data Source={Path.Combine(directory.Path, "model-call-outbox", "codex.sqlite")}");
        database.Open();
        using var sql = database.CreateCommand();
        sql.CommandText = """
            CREATE TRIGGER fail_second_event BEFORE INSERT ON pending_event WHEN NEW.sequence = 2
            BEGIN SELECT RAISE(ABORT, 'test write failure'); END;
            """;
        sql.ExecuteNonQuery();

        var exit = CodexSessionCapture.Drain(outbox, launch, initial, "closed", _ => { }, clock: clock);
        Assert.Equal("open", exit.Progress.State);
        Assert.Equal("closed", exit.PendingTerminal);
        Assert.NotNull(exit.Progress.GapFromMs);
        Assert.Equal(0, exit.Sequence);
        Assert.Empty(exit.Files);
        Assert.Empty(outbox.Batch(launch.StreamId)!.Events);

        var sent = new List<CodexCallBatch>();
        var recovered = new CodexCallDelivery(directory.Path, "runner", (_, batch, _) =>
        {
            sent.Add(batch);
            return Task.FromResult(new CodexCallAck(launch.StreamId, batch.Events.LastOrDefault()?.Sequence ?? 0,
                batch.Progress.ObservedAtMs, batch.Events.Count, 0, 0));
        }, _ => { }, clock);
        await recovered.FlushAsync(default);
        Assert.Equal("open", Assert.Single(sent).Progress.State);
        Assert.Single(outbox.OpenCaptures("runner"));

        sql.CommandText = "DROP TRIGGER fail_second_event;";
        sql.ExecuteNonQuery();
        await recovered.FlushAsync(default);
        Assert.Equal(new long[] { 1, 2 }, sent[1].Events.Select(call => call.Sequence));
        Assert.Equal("closed", sent[1].Progress.State);
        Assert.Empty(outbox.OpenCaptures("runner"));
        Assert.Empty(outbox.PendingStreams("runner"));
    }

    [Fact]
    public void Bounded_final_drain_can_resume_and_stale_recovery_cannot_overwrite_it()
    {
        using var directory = new TempWorkspace("codex-ledger");
        var (outbox, launch, initial, file, root, started, clock) = Register(directory.Path);
        var turn = Guid.NewGuid().ToString("D");
        var count = 32 * CodexCallBatch.MaxEvents + 1;
        var usage = Usage(started, root, turn, null);
        File.AppendAllText(file, Context(started, turn) + string.Concat(Enumerable.Repeat(usage, count)) + "{partial");

        var first = CodexSessionCapture.Drain(outbox, launch, initial, "closed", _ => { }, clock: clock);
        Assert.Equal(count - 1, first.Sequence);
        Assert.Equal("open", first.Progress.State);
        Assert.Equal("closed", first.PendingTerminal);

        // The daemon could have read this snapshot before the worker checkpointed.
        CodexSessionCapture.Drain(outbox, launch, initial, "interrupted", _ => { }, clock: clock);
        var pending = Assert.Single(outbox.OpenCaptures("runner")).Reader;
        Assert.Equal(first.Sequence, pending.Sequence);
        Assert.Equal(first.Progress, pending.Progress);
        Assert.Equal(first.PendingTerminal, pending.PendingTerminal);
        var final = CodexSessionCapture.Drain(outbox, launch, pending, "interrupted", _ => { }, clock: clock);
        Assert.Equal(count, final.Sequence);
        Assert.Equal("closed", final.Progress.State);
        Assert.Equal(1, final.Progress.RejectedFrames);
        Assert.Null(final.PendingTerminal);

        CodexSessionCapture.Drain(outbox, launch, pending, "interrupted", _ => { }, clock: clock);
        Assert.Empty(outbox.OpenCaptures("runner"));
        var page = outbox.Batch(launch.StreamId)!;
        Assert.Equal("open", page.Progress.State);
        Assert.Equal(final.Progress.ObservedAtMs, page.Progress.ObservedAtMs);
        long through = 0;
        while (outbox.Batch(launch.StreamId) is { } batch)
        {
            Assert.Equal(through + 1, batch.Events[0].Sequence);
            through = batch.Events[^1].Sequence;
            Assert.Equal(through == count ? final.Progress : page.Progress, batch.Progress);
            outbox.Acknowledge(batch, new(launch.StreamId, through, batch.Progress.ObservedAtMs, batch.Events.Count, 0, 0));
        }
        Assert.Equal(count, through);
    }

    private static (CodexCallOutbox, CodexCallLaunch, CodexReaderState, string File, string Root,
        DateTimeOffset Started, FakeTimeProvider Clock) Register(string stateRoot)
    {
        var started = new DateTimeOffset(2026, 1, 5, 6, 0, 0, TimeSpan.Zero);
        var clock = new FakeTimeProvider(started.AddSeconds(20));
        var at = started.ToUnixTimeMilliseconds();
        var sessions = Path.Combine(stateRoot, "sessions");
        var folder = Path.Combine(sessions, "2026", "01", "05");
        Directory.CreateDirectory(folder);
        var root = Guid.NewGuid().ToString("D");
        var file = Path.Combine(folder, $"rollout-{root}.jsonl");
        File.WriteAllText(file, Meta(started, root));
        var launch = new CodexCallLaunch(new string('a', 64), "project", "run", "lease", "instance", "host", 1, at, null, null);
        using var worker = Process.GetCurrentProcess();
        var reader = new CodexReaderState(sessions, worker.Id, new DateTimeOffset(worker.StartTime.ToUniversalTime())
            .ToUnixTimeMilliseconds(), root, new(), new(at, null, 0, null, null, "open"));
        var outbox = new CodexCallOutbox(stateRoot);
        outbox.Register("runner", launch, reader);
        return (outbox, launch, reader, file, root, started, clock);
    }

    [Fact]
    public void Cache_write_counter_survives_capture_with_unknown_policy_and_semantics()
    {
        var at = new DateTimeOffset(2026, 11, 29, 0, 0, 0, TimeSpan.Zero);
        var thread = Guid.NewGuid().ToString("D");
        var turn = Guid.NewGuid().ToString("D");
        var launch = new CodexCallLaunch(new string('a', 64), "project", "run", "lease", "instance", "host",
            1, at.ToUnixTimeMilliseconds(), null, null);
        using var frame = JsonDocument.Parse(Frame(at, "token_usage_record", new
        {
            thread_id = thread, turn_id = turn, response_id = "resp_cache_write",
            usage = new { input_tokens = 300, cached_input_tokens = 100, output_tokens = 40, cache_write_input_tokens = 25 },
        }));

        CodexResponseParser.Read(frame.RootElement, new(Thread: thread, Turn: turn, Model: "gpt-6.1-sol"),
            launch, 0, 1, out var call, out var rejected);

        Assert.False(rejected);
        Assert.Equal(new ModelCallCacheWrite(25, null, null), call!.PricingFacts!.CacheWrite);
    }

    private static string Frame(DateTimeOffset at, string type, object payload)
        => JsonSerializer.Serialize(new { timestamp = at, type, payload }) + "\n";

    private static string Meta(DateTimeOffset at, string id, string? parent = null)
        => Frame(at, "session_meta", new { id, model_provider = "openai", source = parent is null
            ? null : new { subagent = new { thread_spawn = new { parent_thread_id = parent } } } });

    private static string Context(DateTimeOffset at, string turn)
        => Frame(at, "turn_context", new { turn_id = turn, model = "gpt-6.2-sol", effort = "high" });

    private static string Tool(DateTimeOffset at, string name, string arguments)
        => Frame(at, "response_item", new { type = "function_call", name, arguments });

    private static string Usage(DateTimeOffset at, string thread, string turn, string? id)
        => Frame(at, "token_usage_record", new
        {
            thread_id = thread, turn_id = turn, response_id = id is null ? null : "resp_" + id,
            usage = new { input_tokens = 300, cached_input_tokens = 100, output_tokens = 40, reasoning_output_tokens = 10 },
        });
}
