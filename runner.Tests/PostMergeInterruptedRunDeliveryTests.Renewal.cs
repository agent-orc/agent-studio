using System.Collections.Concurrent;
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

    // A grant of 48 seconds is shorter than the normal interval of a minute. Its margin is 12 seconds, so the
    // first renewal comes after 18 seconds and the attempts end after 36.
    private static readonly TimeSpan ShortGrant = TimeSpan.FromSeconds(48);
    private static readonly TimeSpan ShortFirst = TimeSpan.FromSeconds(18);

    [Fact]
    public async Task AShortGrantIsRenewedBeforeItExpires()
    {
        using var studio = await RunningStudioAsync();
        studio.GrantDuration = ShortGrant;
        Renewals(studio, "grant", _ =>
        {
            _attempts.Release();
            return Task.FromResult<HttpResponseMessage?>(null);
        });
        var tick = await StartAsync(studio);

        // The third renewal comes after the expiry of the first grant.
        for (var renewal = 1; renewal <= 3; renewal++)
        {
            Assert.True(SpinWait.SpinUntil(() => _clock.Armed(ShortFirst) == renewal, TestLimit));
            _clock.Advance(ShortFirst);
            await AttemptAsync();
        }
        Assert.True(_clock.GetUtcNow() > Now + ShortGrant);
        _release.SetResult();
        await tick.WaitAsync(TestLimit);

        Assert.Equal("green", Assert.Single(studio.Store.Read(ProjectId).Runs).Status);
        Assert.Empty(Lines("renewal failed"));
    }

    [Fact]
    public async Task AShortGrantWithoutARenewalEndsTheRunBeforeTheExpiry()
    {
        using var studio = await RunningStudioAsync();
        studio.GrantDuration = ShortGrant;
        // No request is answered, so each attempt takes its whole time limit.
        Renewals(studio, "grant", async ct =>
        {
            _attempts.Release();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return null;
        });
        var tick = await StartAsync(studio);
        var limit = TimeSpan.FromSeconds(6.5);

        Assert.True(SpinWait.SpinUntil(() => _clock.Armed(ShortFirst) == 1, TestLimit));
        _clock.Advance(ShortFirst);
        await AttemptAsync();
        _clock.Advance(limit);
        await RetryArmedAsync();
        _clock.Advance(PostMergeRenewalPolicy.RetryWait);
        await AttemptAsync();
        Assert.False(tick.IsCompleted);
        _clock.Advance(limit);
        await tick.WaitAsync(TestLimit);

        Assert.Equal(Now.AddSeconds(36), _clock.GetUtcNow());
        var state = studio.Store.Read(ProjectId);
        Assert.Null(state.ActiveRun);
        var run = Assert.Single(state.Runs);
        Assert.Equal("inconclusive", run.Status);
        Assert.Contains("grant renewal failed: attempts: 2, last success 36 s ago: ", run.Reason);
    }

    [Theory]
    // Duration, age and interval; then the wait before the renewal and the time left for it, in seconds.
    [InlineData(180, 0, 60, 60, 150)]
    [InlineData(120, 0, 30, 30, 90)]
    [InlineData(120, 60, 30, 15, 30)]
    [InlineData(48, 0, 60, 18, 36)]
    [InlineData(120, 100, 30, 0, 0)]
    public void TheNextRenewalDependsOnTheTimeThatIsLeft(int duration, int age, int interval, int wait, int left)
    {
        var remaining = PostMergeRenewalPolicy.Remaining(TimeSpan.FromSeconds(duration), TimeSpan.FromSeconds(age));
        Assert.Equal(TimeSpan.FromSeconds(left), remaining);
        Assert.Equal(TimeSpan.FromSeconds(wait), PostMergeRenewalPolicy.NextRenewal(TimeSpan.FromSeconds(interval), remaining));
    }

    [Theory]
    // Inside the margin the request ends with the lease; after a suspension past the expiry it is short.
    [InlineData(100, 20)]
    [InlineData(7200, 5)]
    public async Task ALateRenewalSendsOneShortRequest(int age, int expected)
    {
        var term = PostMergeLeaseTerm.Send(_clock, TimeSpan.FromSeconds(120));
        _clock.Advance(TimeSpan.FromSeconds(age));
        var limits = new List<TimeSpan>();
        var renewal = new PostMergeRenewal("lease renewal", TimeSpan.FromSeconds(30), _clock, _logs.Enqueue, (limit, _) =>
        {
            limits.Add(limit);
            throw new TimeoutException("no answer");
        });

        var failure = await Assert.ThrowsAsync<TimeoutException>(() => renewal.RunAsync(term, default).WaitAsync(TestLimit));

        Assert.StartsWith($"attempts: 1, last success {age} s ago: ", failure.Message);
        Assert.Equal(TimeSpan.FromSeconds(expected), Assert.Single(limits));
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
        Assert.Equal(TimeSpan.FromMinutes(3), term.Until(Now.AddHours(-1)).Duration);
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

    /// <summary>Reports the timers of the renewal, so a test advances only when the renewal waits.</summary>
    private sealed class RetryClock(DateTimeOffset start) : FakeTimeProvider(start)
    {
        private readonly ConcurrentQueue<TimeSpan> _armed = new();
        public int Armed(TimeSpan dueTime) => _armed.Count(item => item == dueTime);
        public SemaphoreSlim RetryArmed { get; } = new(0);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            _armed.Enqueue(dueTime);
            if (dueTime == PostMergeRenewalPolicy.RetryWait) RetryArmed.Release();
            return timer;
        }
    }
}
