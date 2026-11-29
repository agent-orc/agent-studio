using System.Diagnostics;
using System.Text.Json;
using AgentRunner;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TestSupport;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentRunner.Tests;

public sealed class CodexSessionCaptureTests
{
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

    [Fact]
    public async Task Dead_worker_is_final_drained_and_an_unacknowledged_batch_survives_reconnect()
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
        var launch = new CodexCallLaunch(new string('e', 64), "project", "run", "lease", "instance", "host", 1, at, null, null);
        var outbox = new CodexCallOutbox(directory.Path);
        outbox.Register("runner", launch, new(sessions, int.MaxValue, at, root, new(), new(at, null, 0, null, null, "open")));
        var failed = new CodexCallDelivery(directory.Path, "runner", (_, _, _) => throw new HttpRequestException(), _ => { }, clock);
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
        }, _ => { }, clock);
        await restarted.FlushAsync(default);
        Assert.Empty(outbox.PendingStreams("runner"));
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
