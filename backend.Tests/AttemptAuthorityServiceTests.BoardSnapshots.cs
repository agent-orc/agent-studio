using AgentStudio.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Diagnostics;

using Xunit;
using Xunit.Abstractions;

namespace AgentStudio.Tests;

// clock-independent: Dated authority scenarios inject their clock through the shared NewService fixture.

public sealed partial class AttemptAuthorityServiceTests
{
    [Fact]
    public void AuthorityMutations_UseStructuredAtomicWrites_AndRemainDurable()
    {
        var writer = new StructuredOnlyWriter();
        var service = NewService(writer: writer);
        var run = service.AcquireRun("AGT-stream", "PROJ-1", null, "runner-a", "host-a", 120, "claim-stream");

        Assert.Equal(AttemptWriteStatus.Accepted, run.Status);
        Assert.Equal(AttemptWriteStatus.Accepted, service.RenewRun(
            new AttemptWriteReference(run.RunAttempt!.AttemptId, run.RunAttempt.LastFence,
                run.RunAttempt.AuthorityEpoch, "renew-stream"), "runner-a", 120).Status);
        var restarted = NewService(writer: writer);
        Assert.True(writer.StructuredWrites >= 2);
        Assert.Equal(run.RunAttempt!.AttemptId,
            restarted.GetTaskProjection("AGT-stream").CurrentRunAttempt!.AttemptId);
        Assert.Equal(AttemptWriteStatus.Duplicate,
            restarted.AcquireRun("AGT-stream", "PROJ-1", null, "runner-a", "host-a", 120, "claim-stream").Status);
    }

    [Fact]
    public async Task BoardReviewSnapshot_remains_readable_while_authority_write_is_blocked()
    {
        var writer = new BoardSnapshotWriter();
        var service = NewService(writer: writer);
        var (_, review) = CompletedRunWithReview(service, "sha-a");
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        writer.BeforeWrite = () =>
        {
            entered.Set();
            if (!release.Wait(TimeSpan.FromSeconds(30)))
                throw new TimeoutException("Test did not release the authority writer.");
        };
        var mutation = Task.Factory.StartNew(
            () => service.ClaimReview(review.AttemptId, "reviewer", "host", 60, "claim-review"),
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        Task<System.Collections.Immutable.ImmutableDictionary<string, BoardReviewActivity>>? read = null;
        Task<IReadOnlyDictionary<string, ReviewQueueEntry>>? queueRead = null;
        var completedBeforeRelease = false;
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(10)), "Authority writer did not enter.");
            read = Task.Factory.StartNew(service.ReadBoardReviewActivity,
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            queueRead = Task.Factory.StartNew(service.ReadReviewQueue,
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            var bothReads = Task.WhenAll(read, queueRead);
            completedBeforeRelease = await Task.WhenAny(bothReads, Task.Delay(TimeSpan.FromSeconds(3))) == bothReads;
        }
        finally
        {
            release.Set();
            await mutation.WaitAsync(TimeSpan.FromSeconds(10));
        }
        var duringWrite = await read!.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(completedBeforeRelease, "A board read waited for the authority persistence lock.");
        Assert.Equal(AttemptLifecycleState.Pending, duringWrite["AGT-1"].State);
        Assert.True((await queueRead!).ContainsKey("AGT-1"));
        Assert.Equal(AttemptLifecycleState.Leased, service.ReadBoardReviewActivity()["AGT-1"].State);
    }

    [Fact]
    public async Task BoardRunLeaseReads_StayBoundedDuringAClaimWriteBurst()
    {
        var now = new DateTime(2026, 10, 15, 12, 0, 0, DateTimeKind.Utc);
        var writer = new BoardSnapshotWriter();
        var service = NewService(() => now, writer: writer);
        var lease = new RunLeaseService(NullLogger<RunLeaseService>.Instance, service, () => now);
        var first = service.AcquireRun("AGT-BOARD", "PROJ-1", null, "runner", "host", 120, "first");
        Assert.Equal(AttemptWriteStatus.Accepted, first.Status);
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        writer.BeforeWrite = () =>
        {
            entered.Set();
            if (!release.Wait(TimeSpan.FromSeconds(10)))
                throw new TimeoutException("Test did not release the authority writer.");
        };
        var claim = Task.Factory.StartNew(
            () => service.AcquireRun("AGT-OTHER", "PROJ-1", null, "runner", "host", 120, "second"),
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        Task<RunLeaseInspection>? reads = null;
        var completedBeforeRelease = false;
        var elapsed = new System.Diagnostics.Stopwatch();
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
            elapsed.Start();
            reads = Task.Factory.StartNew(() =>
            {
                RunLeaseInspection result = default;
                for (var i = 0; i < 1000; i++)
                    result = lease.InspectBoard("AGT-BOARD");
                return result;
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            completedBeforeRelease = await Task.WhenAny(reads, Task.Delay(TimeSpan.FromSeconds(2))) == reads;
            elapsed.Stop();
        }
        finally
        {
            release.Set();
            await claim.WaitAsync(TimeSpan.FromSeconds(5));
        }
        Assert.True(completedBeforeRelease, "Card lease reads waited for an authority claim write.");
        _output.WriteLine($"1000 board lease reads during blocked claim: {elapsed.Elapsed.TotalMilliseconds:0.###} ms");
        Assert.Equal("active", (await reads!).State);
        Assert.Equal("AGT-BOARD", (await reads).Lease?.TaskKey);
        Assert.Equal("active", lease.InspectBoard("AGT-OTHER").State);
    }

    [Fact]
    public void BoardReviewSnapshot_does_not_publish_a_write_that_fails()
    {
        var writer = new BoardSnapshotWriter();
        var service = NewService(writer: writer);
        var (_, review) = CompletedRunWithReview(service, "sha-a");
        var committed = service.ReadBoardReviewActivity();
        BoardReviewActivity? observedDuringWrite = null;
        writer.BeforeWrite = () => observedDuringWrite = service.ReadBoardReviewActivity()["AGT-1"];
        writer.Fail = true;

        Assert.Throws<IOException>(() =>
            service.ClaimReview(review.AttemptId, "reviewer", "host", 60, "claim-review"));

        Assert.Equal(AttemptLifecycleState.Pending, observedDuringWrite!.Value.State);
        Assert.Same(committed, service.ReadBoardReviewActivity());
        Assert.Equal(AttemptLifecycleState.Pending, service.GetReview(review.AttemptId)!.State);
        Assert.Equal(AttemptLifecycleState.Pending, NewService().ReadBoardReviewActivity()["AGT-1"].State);
    }

    [Fact]
    public void BranchRetentionVersionInvalidatesOnPublicationAfterFailedWrite()
    {
        var writer = new BoardSnapshotWriter();
        var service = NewService(writer: writer);
        var run = service.AcquireRun("AGT-1", "PROJ-1", null, "runner", "host", 120, "run").RunAttempt!;
        var before = service.ReadBoardAuthoritySnapshot();
        var renew = new AttemptWriteReference(run.AttemptId, run.LastFence, run.AuthorityEpoch, "renew");
        writer.Fail = true;

        Assert.Throws<IOException>(() => service.RenewRun(renew, "runner", 120));
        Assert.Same(before, service.ReadBoardAuthoritySnapshot());

        writer.Fail = false;
        Assert.Equal(AttemptWriteStatus.Accepted, service.RenewRun(renew, "runner", 120).Status);
        var after = service.ReadBoardAuthoritySnapshot();
        Assert.True(after.BranchRetentionVersion > before.BranchRetentionVersion);
        Assert.Equal(AttemptWriteStatus.Duplicate, service.RenewRun(renew, "runner", 120).Status);
        Assert.Same(after, service.ReadBoardAuthoritySnapshot());
    }

    [Fact]
    public void BoardReviewSnapshot_tracks_committed_lease_changes_without_mutating_previous_reads()
    {
        var now = new DateTime(2026, 10, 4, 12, 0, 0, DateTimeKind.Utc);
        var service = NewService(() => now);
        var (_, review) = CompletedRunWithReview(service, "sha-a");
        var pending = service.ReadBoardReviewActivity();
        var claimed = service.ClaimReview(review.AttemptId, "reviewer", "host", 60, "claim-review").ReviewAttempt!;
        var leased = service.ReadBoardReviewActivity();
        now = now.AddSeconds(20);
        var renewed = service.RenewReview(new AttemptWriteReference(
            claimed.AttemptId, claimed.LastFence, claimed.AuthorityEpoch, "renew-review"),
            "reviewer", 120).ReviewAttempt!;

        Assert.Equal(AttemptLifecycleState.Pending, pending["AGT-1"].State);
        Assert.Null(pending["AGT-1"].LeaseExpiresAt);
        Assert.Equal(claimed.Lease!.ExpiresAt, leased["agt-1"].LeaseExpiresAt);
        Assert.Null(pending["AGT-1"].ExecutorId);
        Assert.Null(pending["AGT-1"].AcquiredAt);
        Assert.Equal("reviewer", leased["AGT-1"].ExecutorId);
        Assert.Equal(claimed.Lease.AcquiredAt, leased["AGT-1"].AcquiredAt);
        Assert.Equal(renewed.Lease!.ExpiresAt, service.ReadBoardReviewActivity()["AGT-1"].LeaseExpiresAt);
        Assert.Equal(renewed.Lease.ExpiresAt, NewService(() => now).ReadBoardReviewActivity()["agt-1"].LeaseExpiresAt);
        Assert.False(service.ReadBoardReviewActivity().ContainsKey("AGT-UNKNOWN"));

        service.SettleReview(new SettleReviewAttemptRequest(
            new AttemptWriteReference(renewed.AttemptId, renewed.LastFence, renewed.AuthorityEpoch, "settle-review"),
            "sha-a", ReviewTerminalOutcome.Pass));
        Assert.Equal(AttemptLifecycleState.Completed, service.ReadBoardReviewActivity()["AGT-1"].State);
        Assert.Equal(AttemptLifecycleState.Leased, leased["AGT-1"].State);
    }

    // AGT-3094: a failed review must tell the board its outcome and whether a
    // retry is scheduled, without the authority lock.
    [Fact]
    public void BoardReviewSnapshot_carries_the_terminal_outcome_and_the_scheduled_retry()
    {
        var now = new DateTime(2026, 10, 4, 12, 0, 0, DateTimeKind.Utc);
        var service = NewService(() => now);
        var (_, review) = CompletedRunWithReview(service, "sha-a");
        var claimed = service.ClaimReview(review.AttemptId, "kori-review", "host", 60, "claim-review").ReviewAttempt!;
        service.SettleReview(new SettleReviewAttemptRequest(
            new AttemptWriteReference(claimed.AttemptId, claimed.LastFence, claimed.AuthorityEpoch, "settle-review"),
            "sha-a", ReviewTerminalOutcome.InfrastructureFailure, "DiagnosisMissing"));
        var failed = service.ReadBoardReviewActivity()["AGT-1"];

        var schedule = service.ScheduleReviewInfrastructureRetry(claimed.AttemptId, "DiagnosisMissing");
        var scheduled = service.ReadBoardReviewActivity()["AGT-1"];

        Assert.Equal(AttemptLifecycleState.Failed, failed.State);
        Assert.Equal(ReviewTerminalOutcome.InfrastructureFailure, failed.Outcome);
        Assert.Null(failed.PendingInfrastructureRetryAt);
        Assert.Equal(AttemptWriteStatus.Accepted, schedule.Status);
        Assert.Equal(now + schedule.Delay, scheduled.PendingInfrastructureRetryAt);
        Assert.Equal(ReviewTerminalOutcome.InfrastructureFailure, scheduled.Outcome);
        Assert.True(service.ReadBoardAuthoritySnapshot().KnownTaskKeys.Contains("agt-1"));
    }

    // AGT-3094: a task with only a run attempt is known to the authority (it is
    // no legacy card), but it has no review to queue.
    [Fact]
    public void BoardAuthoritySnapshot_knows_a_task_with_only_a_run_attempt()
    {
        var service = NewService();
        service.AcquireRun("AGT-RUN-ONLY", "PROJ-1", null, "runner", "host", 60, "run-only");

        var snapshot = service.ReadBoardAuthoritySnapshot();

        Assert.Contains("AGT-RUN-ONLY", snapshot.KnownTaskKeys);
        Assert.False(snapshot.KnownTaskKeys.Contains("AGT-UNKNOWN"));
        Assert.False(service.GetTaskProjection("AGT-RUN-ONLY").LegacyTask);
        Assert.False(snapshot.Reviews.ContainsKey("AGT-RUN-ONLY"));
        Assert.False(service.ReadReviewQueue().ContainsKey("AGT-RUN-ONLY"));
    }

    [Fact]
    public void BoardReviewSnapshot_uses_current_review_pointer_and_supports_in_memory_authority()
    {
        var service = new AttemptAuthorityService(NullLogger<AttemptAuthorityService>.Instance);
        var (oldRun, oldReview) = CompletedRunWithReview(service, "sha-a");
        var oldClaim = service.ClaimReview(oldReview.AttemptId, "reviewer", "host", 60, "claim-old").ReviewAttempt!;
        service.SettleReview(new SettleReviewAttemptRequest(
            new AttemptWriteReference(oldClaim.AttemptId, oldClaim.LastFence, oldClaim.AuthorityEpoch, "settle-old"),
            "sha-a", ReviewTerminalOutcome.Pass));
        var next = service.AcquireRun("AGT-1", "PROJ-1", oldRun.AttemptId,
            "runner", "host", 60, "run-next").RunAttempt!;
        service.SettleRun(new SettleRunAttemptRequest
        {
            Write = new AttemptWriteReference(next.AttemptId, next.LastFence, next.AuthorityEpoch, "complete-next"),
            Outcome = "done",
            ResultSha = "sha-b",
        });
        var current = service.CreateReviewAttempt(new CreateReviewAttemptRequest(
            "AGT-1", "PROJ-1", "sha-b", next.AttemptId, "req", "policy", [], "review-next")).ReviewAttempt!;

        Assert.NotEqual(oldReview.AttemptId, current.AttemptId);
        var snapshot = service.ReadBoardReviewActivity();
        Assert.Single(snapshot);
        Assert.Equal(AttemptLifecycleState.Pending, snapshot["agt-1"].State);
        Assert.Null(snapshot["agt-1"].LeaseExpiresAt);
    }

    private sealed class BoardSnapshotWriter : IAtomicJsonFileWriter
    {
        private readonly IAtomicJsonFileWriter _inner = new AtomicJsonFileWriter();
        public Action? BeforeWrite { get; set; }
        public bool Fail { get; set; }

        public void Write(string path, string content) => _inner.Write(path, content);

        public void WriteJson<T>(string path, T value, JsonSerializerOptions? options = null)
        {
            BeforeWrite?.Invoke();
            if (Fail) throw new IOException("Simulated authority persistence failure.");
            _inner.WriteJson(path, value, options);
        }
    }

    private sealed class StructuredOnlyWriter : IAtomicJsonFileWriter
    {
        public int StructuredWrites { get; private set; }

        public void Write(string path, string content)
            => throw new InvalidOperationException("Authority persistence must not materialize the complete JSON string.");

        public void WriteJson<T>(string path, T value, JsonSerializerOptions? options = null)
        {
            StructuredWrites++;
            IAtomicJsonFileWriter writer = new AtomicJsonFileWriter();
            writer.WriteJson(path, value, options);
        }
    }

    private sealed class JournalTruncationLogger(Action capture) : ILogger<AttemptAuthorityService>
    {
        private bool _captured;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var message = formatter(state, exception);
            if (_captured || (!message.StartsWith("attempt-authority-journal-recovered ", StringComparison.Ordinal)
                && !message.StartsWith("attempt-authority-journal-tail-truncated ", StringComparison.Ordinal)))
                return;
            _captured = true;
            capture();
        }
    }
}
