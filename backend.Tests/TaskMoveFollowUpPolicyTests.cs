using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

// clock-independent: the fixed instants are anchor payload; no age or date verdict is asserted.

/// <summary>
/// AGT-5318: the decisions of the lane-move follow-up queue, tested directly,
/// and the worker's failure boundary: an invalid file is parked at once, a
/// failed follow-up stays on disk with a pause, a done one is deleted.
/// </summary>
public sealed class TaskMoveFollowUpPolicyTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "move-follow-up-policy-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (DirectoryNotFoundException) { }
        catch (IOException) { }
    }

    private static readonly TaskProvenanceAnchor Anchor =
        new(TaskStates.Ready, new DateTime(2026, 12, 22, 8, 8, 8, DateTimeKind.Utc), "/repo", "task/card-1", "develop");

    private static TaskMoveFollowUp FollowUp(string kind = TaskMoveFollowUpKinds.Provenance,
        TaskProvenanceAnchor? anchor = null, string? repositoryRoot = null, string jobId = "card-1", string taskKey = "FU-1")
        => new("id", 0, kind, "board", "/watch", jobId, taskKey, "/watch/folder", TaskStates.Ready,
            Anchor.AtUtc, anchor, repositoryRoot);

    [Fact]
    public void Valid_follow_ups_are_accepted()
    {
        Assert.Null(TaskMoveFollowUpPolicy.Invalid(FollowUp(anchor: Anchor)));
        Assert.Null(TaskMoveFollowUpPolicy.Invalid(FollowUp(TaskMoveFollowUpKinds.BranchReclaim, repositoryRoot: "/repo")));
        Assert.Null(TaskMoveFollowUpPolicy.Invalid(FollowUp(anchor: Anchor, jobId: "")));
    }

    [Fact]
    public void Invalid_follow_ups_name_their_reason()
    {
        Assert.Equal("empty", TaskMoveFollowUpPolicy.Invalid(null));
        Assert.Equal("no card", TaskMoveFollowUpPolicy.Invalid(FollowUp(anchor: Anchor, jobId: "", taskKey: " ")));
        Assert.Equal("provenance without an anchor", TaskMoveFollowUpPolicy.Invalid(FollowUp()));
        Assert.Equal("branch reclaim without a repository",
            TaskMoveFollowUpPolicy.Invalid(FollowUp(TaskMoveFollowUpKinds.BranchReclaim)));
        Assert.Equal("unknown kind 'push'", TaskMoveFollowUpPolicy.Invalid(FollowUp("push", Anchor)));
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(3, 4)]
    [InlineData(7, 64)]
    public void Failures_retry_with_a_doubling_pause(int attempts, int seconds)
        => Assert.Equal(new TaskMoveFollowUpRetry(false, TimeSpan.FromSeconds(seconds)),
            TaskMoveFollowUpPolicy.AfterFailure(attempts));

    [Theory]
    [InlineData(TaskMoveFollowUpPolicy.MaxAttempts)]
    [InlineData(TaskMoveFollowUpPolicy.MaxAttempts + 3)]
    public void The_eighth_failure_parks_the_follow_up(int attempts)
        => Assert.True(TaskMoveFollowUpPolicy.AfterFailure(attempts).Park);

    [Fact]
    public void A_failure_count_below_one_is_refused()
        => Assert.Throws<ArgumentOutOfRangeException>(() => TaskMoveFollowUpPolicy.AfterFailure(0));

    [Theory]
    [InlineData(100, 50, 101)]
    [InlineData(100, 500, 500)]
    [InlineData(0, 0, 1)]
    public void The_sequence_rises_and_never_falls_below_the_clock(long last, long now, long expected)
        => Assert.Equal(expected, TaskMoveFollowUpPolicy.NextSequence(last, now));

    [Fact]
    public void The_queue_refuses_an_invalid_follow_up_so_the_move_runs_it_itself()
    {
        var queue = Queue();
        Assert.False(queue.TryEnqueue(FollowUp()));
        Assert.Empty(queue.Pending());
        Assert.True(queue.TryEnqueue(FollowUp(anchor: Anchor)));
        Assert.Single(queue.Pending());
    }

    [Fact]
    public async Task The_worker_parks_an_invalid_file_without_running_it()
    {
        var queue = Queue();
        Directory.CreateDirectory(queue.Directory!);
        var path = Path.Combine(queue.Directory!, "0000000000000000001-bad.json");
        File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(FollowUp("push", Anchor), TaskMoveFollowUpQueue.Json));
        var handler = new CountingHandler(done: true);

        Assert.Null(await Worker(queue, handler).RunPendingAsync(CancellationToken.None));

        Assert.Equal(0, handler.Calls);
        Assert.False(File.Exists(path));
        Assert.True(File.Exists(Path.Combine(queue.Directory!, "failed", Path.GetFileName(path))));
    }

    [Fact]
    public async Task A_failed_follow_up_stays_and_holds_the_ones_behind_it()
    {
        var queue = Queue();
        Assert.True(queue.TryEnqueue(FollowUp(anchor: Anchor)));
        Assert.True(queue.TryEnqueue(FollowUp(anchor: Anchor) with { Id = "second" }));
        var handler = new CountingHandler(done: false);

        var pause = await Worker(queue, handler).RunPendingAsync(CancellationToken.None);

        Assert.Equal(TaskMoveFollowUpPolicy.FirstRetry, pause);
        Assert.Equal(1, handler.Calls);
        Assert.Equal(2, queue.Pending().Count);
    }

    [Fact]
    public async Task Restart_after_a_clock_rollback_keeps_pending_moves_ahead_of_new_ones()
    {
        var first = Queue(new FakeTimeProvider(Anchor.AtUtc));
        Assert.True(first.TryEnqueue(FollowUp(anchor: Anchor) with { Id = "first" }));
        var restarted = Queue(new FakeTimeProvider(Anchor.AtUtc.AddMinutes(-1)));
        Assert.True(restarted.TryEnqueue(FollowUp(anchor: Anchor) with { Id = "second" }));
        var handler = new CountingHandler(done: true);

        Assert.Null(await Worker(restarted, handler).RunPendingAsync(CancellationToken.None));

        Assert.Equal(["first", "second"], handler.Ids);
        Assert.Empty(restarted.Pending());
    }

    [Fact]
    public async Task A_busy_follow_up_retries_before_later_moves_run()
    {
        var queue = Queue();
        Assert.True(queue.TryEnqueue(FollowUp(anchor: Anchor) with { Id = "first" }));
        Assert.True(queue.TryEnqueue(FollowUp(anchor: Anchor) with { Id = "second" }));
        var handler = new CountingHandler(done: true);
        var worker = Worker(queue, handler);

        using (File.Open(queue.Pending()[0], FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Equal(TaskMoveFollowUpPolicy.FirstRetry, await worker.RunPendingAsync(CancellationToken.None));
            Assert.Empty(handler.Ids);
            Assert.Equal(2, queue.Pending().Count);
        }

        Assert.Null(await worker.RunPendingAsync(CancellationToken.None));
        Assert.Equal(["first", "second"], handler.Ids);
        Assert.Empty(queue.Pending());
    }

    [Fact]
    public async Task Done_follow_ups_are_deleted_in_order()
    {
        var queue = Queue();
        Assert.True(queue.TryEnqueue(FollowUp(anchor: Anchor) with { Id = "first" }));
        Assert.True(queue.TryEnqueue(FollowUp(anchor: Anchor) with { Id = "second" }));
        var handler = new CountingHandler(done: true);

        Assert.Null(await Worker(queue, handler).RunPendingAsync(CancellationToken.None));

        Assert.Equal(["first", "second"], handler.Ids);
        Assert.Empty(queue.Pending());
    }

    private TaskMoveFollowUpQueue Queue(TimeProvider? time = null)
        => new(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskRepository"] = _root,
        }).Build(), NullLogger<TaskMoveFollowUpQueue>.Instance, time);

    // RunPendingAsync uses neither the scanner nor the handler's services.
    private static TaskMoveFollowUpWorker Worker(TaskMoveFollowUpQueue queue, TaskMoveFollowUpHandler handler)
        => new(queue, handler, null!, NullLogger<TaskMoveFollowUpWorker>.Instance);

    private sealed class CountingHandler(bool done)
        : TaskMoveFollowUpHandler(null!, null!, NullLogger<TaskMoveFollowUpHandler>.Instance)
    {
        public int Calls { get; private set; }
        public List<string> Ids { get; } = [];

        public override bool Handle(TaskMoveFollowUp followUp, CancellationToken ct)
        {
            Calls++;
            Ids.Add(followUp.Id);
            return done;
        }
    }
}
