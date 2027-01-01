using AgentRunner.Execution;
using AgentRunner.WorkContainers;
using AgentStudio.TaskServer.Contracts;
using Xunit;

namespace AgentRunner.Tests.Execution;

public sealed class AttemptExecutionChoiceRecorderTests : IDisposable
{
    private readonly string _state = Path.Combine(Path.GetTempPath(), $"execution-choice-{Guid.NewGuid():N}");
    private readonly List<string> _log = [];
    private static readonly AttemptExecutionKey Key = new("run-1", "lease-1", 3);

    public void Dispose()
    {
        if (Directory.Exists(_state)) Directory.Delete(_state, true);
    }

    private AttemptExecutionChoiceRecorder Recorder() => new(_state, _log.Add);

    private static AttemptExecutionChoice Choice(string identity, DateTime at)
        => AttemptExecutionChoices.ForDaemonWorker(
            new AttemptContainmentDecision(Enum.Parse<ContainmentVerdict>(identity, ignoreCase: true), false, "test"), at);

    private static Task NoDelay(TimeSpan _, CancellationToken __) => Task.CompletedTask;

    [Fact]
    public async Task A_lost_reply_is_recorded_again_with_the_same_choice()
    {
        var sent = new List<AttemptExecutionChoice>();
        var calls = 0;

        var recorded = await Recorder().RecordBeforeLaunchAsync(AttemptExecutionRoles.Coding, Key,
            at => Choice("process", at),
            (choice, _) =>
            {
                sent.Add(choice);
                return ++calls == 1 ? throw new HttpRequestException("reply lost") : Task.CompletedTask;
            }, CancellationToken.None, NoDelay);

        Assert.Equal(2, sent.Count);
        Assert.Equal(sent[0], sent[1]);
        Assert.Equal(recorded, sent[1]);
        Assert.Equal(AttemptExecutorKinds.Process, recorded.Executor);
        Assert.Equal(CapabilityProtocol.AttemptContainment, recorded.Capability);
    }

    [Fact]
    public async Task A_restarted_daemon_records_the_persisted_choice_instead_of_deciding_again()
    {
        var attempts = 0;
        var first = await Recorder().RecordBeforeLaunchAsync(
            AttemptExecutionRoles.Review, Key, at => Choice("process", at),
            (_, _) => { attempts++; throw new TaskServerException(503, "unavailable"); }, CancellationToken.None, NoDelay);
        Assert.Equal(AttemptExecutionChoiceRecorder.RecordAttempts, attempts);
        Assert.Contains(_log, line => line.Contains("launch continues with the host-persisted choice", StringComparison.Ordinal));

        AttemptExecutionChoice? sent = null;
        var recorded = await Recorder().RecordBeforeLaunchAsync(AttemptExecutionRoles.Review, Key,
            at => Choice("container", at),
            (choice, _) => { sent = choice; return Task.CompletedTask; }, CancellationToken.None, NoDelay);

        Assert.Equal("process", recorded.CapabilityIdentity);
        Assert.Equal(first, recorded);
        Assert.Equal(recorded, sent);
        Assert.Equal(recorded, Recorder().Read(AttemptExecutionRoles.Review, Key));
    }

    [Fact]
    public async Task An_older_task_server_without_the_route_does_not_block_launch()
    {
        var recorded = await Recorder().RecordBeforeLaunchAsync(AttemptExecutionRoles.Verification, Key,
            at => Choice("process", at),
            (_, _) => throw new TaskServerException(404, "POST -> 404: "), CancellationToken.None, NoDelay);

        Assert.Equal(AttemptExecutorKinds.Process, recorded.Executor);
        Assert.Contains(_log, line => line.Contains("does not map the route", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_request_timeout_after_the_retries_launches_with_the_persisted_choice()
    {
        var attempts = 0;

        var recorded = await Recorder().RecordBeforeLaunchAsync(AttemptExecutionRoles.Coding, Key,
            at => Choice("process", at),
            (_, _) => { attempts++; throw new TaskCanceledException("request timed out"); }, CancellationToken.None, NoDelay);

        Assert.Equal(AttemptExecutionChoiceRecorder.RecordAttempts, attempts);
        Assert.Equal(recorded, Recorder().Read(AttemptExecutionRoles.Coding, Key));
    }

    [Fact]
    public async Task Daemon_shutdown_stops_the_record_before_launch()
    {
        using var shutdown = new CancellationTokenSource();
        await shutdown.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Recorder().RecordBeforeLaunchAsync(
            AttemptExecutionRoles.Coding, Key, at => Choice("process", at),
            (_, token) => Task.FromCanceled(token), shutdown.Token, NoDelay));
    }

    [Theory]
    [InlineData(409, "execution-choice-conflict")]
    [InlineData(409, "stale-fence")]
    [InlineData(404, "not-found")]
    [InlineData(403, "runner-identity-mismatch")]
    public async Task A_refused_choice_stops_the_launch(int status, string code)
    {
        var refused = await Assert.ThrowsAsync<TaskServerException>(() => Recorder().RecordBeforeLaunchAsync(
            AttemptExecutionRoles.Coding, Key, at => Choice("process", at),
            (_, _) => throw new TaskServerException(status, code, code), CancellationToken.None, NoDelay));

        Assert.True(AttemptExecutionChoiceRecorder.IsAuthorityRefusal(refused));
    }
}
