using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

public sealed class TokenEndpointReadsTests
{
    [Theory]
    [InlineData("summary:Studio")]
    [InlineData("unpriced:Studio")]
    public async Task SlowRead_ReturnsJsonProblem_ThenReusesTheCompletedFlight(string key)
    {
        var reads = new TokenEndpointReads(new FakeTimeProvider(), NullLogger<TokenEndpointReads>.Instance);
        var pending = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        Task<object> Load() { Interlocked.Increment(ref calls); return pending.Task; }
        var waiting = Assert.IsType<ProblemHttpResult>(await reads.ReadAsync(key, Load, wait: TimeSpan.FromMilliseconds(20)));
        Assert.Equal(503, waiting.StatusCode);
        Assert.Contains("still loading", waiting.ProblemDetails.Detail!);
        var payload = new { hasData = false };
        pending.SetResult(payload);
        var ready = Assert.IsAssignableFrom<IValueHttpResult>(await reads.ReadAsync(key, Load));
        Assert.Same(payload, ready.Value);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task PermissionScopes_AreIsolated_AndFailuresAreRetryable()
    {
        var reads = new TokenEndpointReads(new FakeTimeProvider(), NullLogger<TokenEndpointReads>.Instance);
        var failed = await reads.ReadAsync("unpriced:private", () => Task.FromException<object>(new IOException()));
        Assert.IsType<ProblemHttpResult>(failed);
        var first = Assert.IsAssignableFrom<IValueHttpResult>(await reads.ReadAsync("unpriced:private", () => Task.FromResult<object>("private")));
        var other = Assert.IsAssignableFrom<IValueHttpResult>(await reads.ReadAsync("unpriced:public", () => Task.FromResult<object>("public")));
        Assert.Equal("private", first.Value);
        Assert.Equal("public", other.Value);
    }

    [Fact]
    public async Task PendingReads_AreBoundedAndAnExistingScopeCanStillRetry()
    {
        var reads = new TokenEndpointReads(new FakeTimeProvider(), NullLogger<TokenEndpointReads>.Instance);
        var pending = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        Task<object> Load()
        {
            if (Interlocked.Increment(ref calls) == 64) started.SetResult();
            return pending.Task;
        }
        try
        {
            for (var index = 0; index < 64; index++)
                await reads.ReadAsync("scope:" + index, Load, wait: TimeSpan.Zero);
            var busy = Assert.IsType<ProblemHttpResult>(await reads.ReadAsync("scope:extra", Load, wait: TimeSpan.Zero));
            Assert.Contains("busy", busy.ProblemDetails.Detail!);
            await reads.ReadAsync("scope:0", Load, wait: TimeSpan.Zero);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(64, calls);
        }
        finally { pending.TrySetResult("ready"); }
    }

    [Fact]
    public async Task ExpiredSummary_ReturnsLastValueWhileOneRefreshRuns_ThenPublishesNewValue()
    {
        var clock = new FakeTimeProvider();
        var reads = new TokenEndpointReads(clock, NullLogger<TokenEndpointReads>.Instance);
        var old = Summary(100, clock) with
        {
            Freshness = new ProjectTokenDataFreshness { Status = "partial", AsOf = "2025-12-31T23:00:00Z", Warning = "Source unreadable." },
        };
        var first = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        Task<object> LoadFirst() { Interlocked.Increment(ref calls); return first.Task; }
        await reads.ReadAsync("summary", LoadFirst, wait: TimeSpan.Zero);
        clock.Advance(TimeSpan.FromMinutes(1));
        await reads.ReadAsync("summary", LoadFirst, wait: TimeSpan.Zero);
        first.SetResult(old);
        Assert.Same(old, Payload(await reads.ReadAsync("summary", LoadFirst)));
        Assert.Equal(1, calls);

        clock.Advance(TimeSpan.FromSeconds(31));
        var refresh = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<object> LoadRefresh() { Interlocked.Increment(ref calls); started.TrySetResult(); return refresh.Task; }
        var updated = Summary(200, clock);
        try
        {
            var requests = Enumerable.Range(0, 10).Select(_ => reads.ReadAsync("summary", LoadRefresh));
            var stale = await Task.WhenAll(requests).WaitAsync(TimeSpan.FromSeconds(2));
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(2, calls);
            Assert.All(stale, result =>
            {
                var summary = Assert.IsType<ProjectTokenUsageSummary>(Payload(result));
                Assert.Equal(old.LifetimeTotalTokens, summary.LifetimeTotalTokens);
                Assert.Equal(old.FetchedAt, summary.FetchedAt);
                Assert.Equal(old.Freshness.AsOf, summary.Freshness.AsOf);
                Assert.Equal("partial", summary.Freshness.Status);
                Assert.Contains("Source unreadable.", summary.Freshness.Warning);
                Assert.Contains("refresh is running", summary.Freshness.Warning);
            });
        }
        finally { refresh.TrySetResult(updated); }
        await AssertPublished(reads, updated, LoadRefresh);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task FailedRefresh_KeepsLastValue_LogsFailure_AndRetriesAfterTtl()
    {
        var clock = new FakeTimeProvider();
        var logger = new FailureLogger();
        var reads = new TokenEndpointReads(clock, logger);
        var old = Summary(100, clock);
        Assert.Same(old, Payload(await reads.ReadAsync("summary", () => Task.FromResult<object>(old))));
        clock.Advance(TimeSpan.FromSeconds(31));
        var failure = new IOException("Scan failed");
        var stale = Assert.IsType<ProjectTokenUsageSummary>(Payload(await reads.ReadAsync("summary", () => throw failure)));
        Assert.Equal(100, stale.LifetimeTotalTokens);
        Assert.Same(failure, await logger.Failure.Task.WaitAsync(TimeSpan.FromSeconds(5)));

        var updated = Summary(200, clock);
        var calls = 0;
        Task<object> Load() { Interlocked.Increment(ref calls); return Task.FromResult<object>(updated); }
        var afterFailure = Assert.IsType<ProjectTokenUsageSummary>(Payload(await reads.ReadAsync("summary", Load)));
        Assert.Equal(old.FetchedAt, afterFailure.FetchedAt);
        Assert.Equal(old.LifetimeTotalTokens, afterFailure.LifetimeTotalTokens);
        Assert.Contains("refresh failed", afterFailure.Freshness.Warning);
        Assert.Equal(0, calls);
        clock.Advance(TimeSpan.FromSeconds(31));
        await AssertPublished(reads, updated, Load);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task CancelledColdWait_DoesNotCancelTheSharedLoad()
    {
        var reads = new TokenEndpointReads(new FakeTimeProvider(), NullLogger<TokenEndpointReads>.Instance);
        var pending = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        Task<object> Load() { Interlocked.Increment(ref calls); started.TrySetResult(); return pending.Task; }
        using var cancellation = new CancellationTokenSource();
        var waiting = reads.ReadAsync("summary", Load, cancellation.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        pending.SetResult("ready");
        Assert.Equal("ready", Payload(await reads.ReadAsync("summary", Load)));
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task ExpiredPricingDiagnostic_ReturnsThePreviousCheckedAtWhileRefreshing()
    {
        var clock = new FakeTimeProvider();
        var reads = new TokenEndpointReads(clock, NullLogger<TokenEndpointReads>.Instance);
        var old = new UnpricedModelsResponse([], clock.GetUtcNow().ToString("o"),
            clock.GetUtcNow().UtcDateTime, clock.GetUtcNow().UtcDateTime.AddDays(7), "UTC");
        Assert.Same(old, Payload(await reads.ReadAsync("unpriced:scope", () => Task.FromResult<object>(old))));
        clock.Advance(TimeSpan.FromSeconds(31));
        var refresh = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            Assert.Same(old, Payload(await reads.ReadAsync("unpriced:scope", () => refresh.Task, wait: TimeSpan.Zero)));
            Assert.Equal("other scope", Payload(await reads.ReadAsync("unpriced:other", () => Task.FromResult<object>("other scope"))));
        }
        finally { refresh.TrySetResult(old with { CheckedAt = clock.GetUtcNow().ToString("o") }); }
    }

    [Fact]
    public async Task CapacityEvictsIdleEntriesOnlyOnAdmission_NotOnExpiry()
    {
        var clock = new FakeTimeProvider();
        var reads = new TokenEndpointReads(clock, NullLogger<TokenEndpointReads>.Instance);
        for (var index = 0; index < 64; index++)
        {
            Assert.Equal(index, Payload(await reads.ReadAsync("scope:" + index, () => Task.FromResult<object>(index))));
            clock.Advance(TimeSpan.FromSeconds(1));
        }
        var pending = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            Assert.Equal(0, Payload(await reads.ReadAsync("scope:0", () => pending.Task, wait: TimeSpan.Zero)));
            Assert.Equal("extra", Payload(await reads.ReadAsync("extra", () => Task.FromResult<object>("extra"))));
            Assert.Equal(0, Payload(await reads.ReadAsync("scope:0", () => pending.Task, wait: TimeSpan.Zero)));
            Assert.Equal("reloaded", Payload(await reads.ReadAsync("scope:1", () => Task.FromResult<object>("reloaded"))));
        }
        finally { pending.TrySetResult("ready"); }
    }

    private static ProjectTokenUsageSummary Summary(long total, FakeTimeProvider clock)
        => new() { LifetimeTotalTokens = total, FetchedAt = clock.GetUtcNow().ToString("o") };

    private static object? Payload(IResult result) => Assert.IsAssignableFrom<IValueHttpResult>(result).Value;

    private static async Task AssertPublished(TokenEndpointReads reads, ProjectTokenUsageSummary expected, Func<Task<object>> load)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!ReferenceEquals(expected, Payload(await reads.ReadAsync("summary", load, deadline.Token))))
            await Task.Delay(10, deadline.Token);
    }

    private sealed class FailureLogger : ILogger<TokenEndpointReads>
    {
        public TaskCompletionSource<Exception> Failure { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning && exception is not null) Failure.TrySetResult(exception);
        }
    }
}
