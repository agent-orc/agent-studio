using System.Net;
using AgentRunner;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentRunner.Tests;

/// <summary>AGT-5677: a failed renewal does not end a run while its grant and custody are still valid.</summary>
public sealed partial class PostMergeInterruptedRunDeliveryTests
{
    private const string Definition = """
        schemaVersion: 1
        stack: [custom]
        toolVersions:
        commands:
          prepare: .agent-studio/prepare
          build:
            - build
          test:
            - suite
          lint:
        testSuites:
          - id: routine
            category: routine
            expectedDurationSeconds: 5
            command: suite
        cachePaths:
        capabilities: [git]
        """;
    private static readonly TimeSpan TestLimit = TimeSpan.FromSeconds(60);
    private readonly TaskCompletionSource _held = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly SemaphoreSlim _attempts = new(0);
    private Func<string, CancellationToken, Task<(int ExitCode, bool TimedOut, string Output)>>? _execute;

    [Theory]
    [InlineData("grant", false)]
    [InlineData("grant", true)]
    [InlineData("run custody", false)]
    [InlineData("run custody", true)]
    public async Task ARunSurvivesOneFailedRenewal(string lease, bool timesOut)
    {
        using var studio = await RunningStudioAsync();
        var calls = 0;
        Renewals(studio, lease, async ct =>
        {
            var first = Interlocked.Increment(ref calls) == 1;
            _attempts.Release();
            if (first && timesOut) await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return first ? new(HttpStatusCode.BadGateway) : null;
        });
        var tick = await StartAsync(studio);

        _clock.Advance(lease == "grant" ? TimeSpan.FromMinutes(1) : TimeSpan.FromSeconds(30));
        await AttemptAsync();
        if (timesOut) _clock.Advance(PostMergeRenewalPolicy.RequestLimit);
        await RetryArmedAsync();
        _clock.Advance(PostMergeRenewalPolicy.RetryWait);
        await AttemptAsync();
        Assert.True(SpinWait.SpinUntil(() => Lines("works again").Length > 0, TestLimit));
        _release.SetResult();
        await tick.WaitAsync(TestLimit);

        var run = Assert.Single(studio.Store.Read(ProjectId).Runs);
        Assert.Equal("green", run.Status);
        Assert.Equal([".agent-studio/prepare", "build", "suite"], _commands);
        var failure = Assert.Single(Lines($"{lease} renewal failed"));
        Assert.Contains(timesOut ? "exceeded its time limit" : "502 (Bad Gateway)", failure);
        Assert.Contains("The run goes on", failure);
        Assert.EndsWith($"{lease} renewal works again, failed attempts: 1", Assert.Single(Lines("works again")));
    }

    [Theory]
    // First renewal, end of the retry window (duration minus margin) and the attempts every five seconds between them.
    [InlineData("grant", 60, 150, 18)]
    [InlineData("run custody", 30, 90, 12)]
    public async Task FailingRenewalsEndTheRunBeforeTheExpiryAndNameTheAttempts(string lease, int first, int end, int attempts)
    {
        using var studio = await RunningStudioAsync();
        Renewals(studio, lease, _ =>
        {
            _attempts.Release();
            return Task.FromResult<HttpResponseMessage?>(new(HttpStatusCode.BadGateway));
        });
        var tick = await StartAsync(studio);

        _clock.Advance(TimeSpan.FromSeconds(first));
        for (var attempt = 1; attempt <= attempts; attempt++)
        {
            await AttemptAsync();
            // The limit of the last request is as long as the wait after it, so it counts as well.
            if (attempt == attempts) await RetryArmedAsync();
            await RetryArmedAsync();
            Assert.False(tick.IsCompleted);
            _clock.Advance(PostMergeRenewalPolicy.RetryWait);
        }
        await tick.WaitAsync(TestLimit);

        Assert.Equal(Now.AddSeconds(end), _clock.GetUtcNow());
        Assert.True(TimeSpan.FromSeconds(end) < (lease == "grant" ? PostMergeClaimProtocol.GrantDuration : PostMergeCustodyPolicy.LeaseDuration));
        var state = studio.Store.Read(ProjectId);
        Assert.Null(state.ActiveRun);
        var run = Assert.Single(state.Runs);
        Assert.Equal("inconclusive", run.Status);
        Assert.Contains($"{lease} renewal failed: attempts: {attempts}, last success {end} s ago: ", run.Reason);
        Assert.Contains("502 (Bad Gateway)", run.Reason);
        Assert.Single(Lines("The run goes on"));
        Assert.Empty(Lines("works again"));
    }

    [Fact]
    public async Task ARefusedRenewalEndsTheRunAtOnceAndKeepsTheFinishedResults()
    {
        using var studio = await RunningStudioAsync();
        var calls = 0;
        studio.GrantRenewal = _ => Task.FromResult<HttpResponseMessage?>(
            Interlocked.Increment(ref calls) == 1 ? new(HttpStatusCode.Conflict) : null);
        var suites = 0;
        // The build is finished and the suite has a failed test; the grant is lost during the repeat of the suite.
        _execute = async (command, ct) =>
        {
            if (command != "suite") return (0, false, "");
            if (++suites == 1) return (1, false, "  Failed Product.Tests.One [1 ms]");
            _held.TrySetResult();
            await _release.Task.WaitAsync(ct);
            return (0, false, "");
        };
        var scheduler = Scheduler(studio);
        var tick = Task.Run(() => scheduler.TickAsync(default));
        await _held.Task.WaitAsync(TestLimit);
        _clock.Advance(TimeSpan.FromMinutes(1));
        await tick.WaitAsync(TestLimit);

        Assert.Equal(1, calls);
        Assert.Empty(Lines("The run goes on"));
        Assert.Equal(Now.AddMinutes(1), _clock.GetUtcNow());
        // Without the grant Studio takes the receipt at the next claim.
        Assert.NotNull(studio.Store.Read(ProjectId).ActiveRun);
        await scheduler.TickAsync(default).WaitAsync(TestLimit);

        var run = Assert.Single(studio.Store.Read(ProjectId).Runs);
        Assert.Equal("inconclusive", run.Status);
        Assert.Contains("grant renewal failed: grant renewal (409)", run.Reason);
        Assert.Equal([(".agent-studio/prepare", 0), ("build", 0), ("suite", 1)],
            run.Verdicts.Select(verdict => (verdict.Command, verdict.ExitCode)));
        Assert.Equal(["Product.Tests.One"], run.Verdicts[2].FailedTests);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData(408, true)]
    [InlineData(500, true)]
    [InlineData(503, true)]
    [InlineData(401, false)]
    [InlineData(403, false)]
    [InlineData(404, false)]
    [InlineData(409, false)]
    public void OnlyAnAnswerThatSaysNothingAboutTheLeaseIsTriedAgain(int? status, bool expected)
        => Assert.Equal(expected, PostMergeRenewalPolicy.MayRetry(new HttpRequestException("", null, (HttpStatusCode?)status)));

    [Fact]
    public void TheTermFollowsTheAnswerButNeverExceedsTheProtocolDuration()
    {
        var term = PostMergeLeaseTerm.Send(_clock, TimeSpan.FromMinutes(3));
        Assert.Equal(TimeSpan.FromMinutes(2), term.Until(Now.AddMinutes(2)).Duration);
        Assert.Equal(TimeSpan.FromMinutes(3), term.Until(Now.AddMinutes(9)).Duration);
        Assert.Equal(TimeSpan.FromMinutes(3), term.Until(null).Duration);
        Assert.Equal(TimeSpan.FromMinutes(3), term.Until(default(DateTimeOffset)).Duration);
        Assert.Equal(TimeSpan.Zero, PostMergeRenewalPolicy.Remaining(term.Duration, TimeSpan.FromMinutes(3)));
    }

    private async Task<Studio> RunningStudioAsync()
    {
        _occupied = 0;
        var studio = await StudioAsync(Definition, runsWindow: true);
        _execute = async (command, ct) =>
        {
            if (command != "build") return (0, false, "");
            _held.TrySetResult();
            await _release.Task.WaitAsync(ct);
            return (0, false, "");
        };
        return studio;
    }

    private static void Renewals(Studio studio, string lease, Func<CancellationToken, Task<HttpResponseMessage?>> answer)
    {
        if (lease == "grant") studio.GrantRenewal = answer;
        else studio.CustodyRenewal = answer;
    }

    /// <summary>Starts the poll and returns it once its first command that waits is running.</summary>
    private async Task<Task> StartAsync(Studio studio)
    {
        var tick = Task.Run(() => Scheduler(studio).TickAsync(default));
        await _held.Task.WaitAsync(TestLimit);
        return tick;
    }

    private async Task AttemptAsync() => Assert.True(await _attempts.WaitAsync(TestLimit));
    private async Task RetryArmedAsync() => Assert.True(await _clock.RetryArmed.WaitAsync(TestLimit));
    private string[] Lines(string text) => _logs.Where(line => line.Contains(text, StringComparison.Ordinal)).ToArray();

    /// <summary>Reports each timer of the retry wait, so a test advances only when the renewal waits.</summary>
    private sealed class RetryClock(DateTimeOffset start) : FakeTimeProvider(start)
    {
        public SemaphoreSlim RetryArmed { get; } = new(0);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            if (dueTime == PostMergeRenewalPolicy.RetryWait) RetryArmed.Release();
            return timer;
        }
    }
}
