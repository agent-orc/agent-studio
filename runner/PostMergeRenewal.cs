using System.Net;

namespace AgentRunner;

/// <summary>
/// AGT-5677: how long a server lease (window grant or run custody) is known to be valid. It counts
/// from the moment its request was sent, on the monotonic clock, so a slow answer, a clock step or a
/// clock behind the server's never makes the lease look longer than it is.
/// </summary>
internal sealed record PostMergeLeaseTerm(long SentAt, DateTimeOffset SentAtUtc, TimeSpan Duration)
{
    public static PostMergeLeaseTerm Send(TimeProvider clock, TimeSpan duration)
        => new(clock.GetTimestamp(), clock.GetUtcNow(), duration);

    /// <summary>The term the server answered with; without an expiry the protocol duration stays.</summary>
    public PostMergeLeaseTerm Until(DateTimeOffset? expiresAtUtc)
        => expiresAtUtc is { } expires && expires != default && expires - SentAtUtc < Duration
            ? this with { Duration = expires - SentAtUtc } : this;

    public TimeSpan Age(TimeProvider clock) => clock.GetElapsedTime(SentAt);
}

/// <summary>AGT-5677: which failed renewals are tried again, and until when.</summary>
internal static class PostMergeRenewalPolicy
{
    public static readonly TimeSpan RequestLimit = TimeSpan.FromSeconds(20);
    public static readonly TimeSpan RetryWait = TimeSpan.FromSeconds(5);

    /// <summary>Kept before the expiry so that the commands can stop and the receipt can still be delivered.</summary>
    public static readonly TimeSpan SafetyMargin = TimeSpan.FromSeconds(30);

    /// <summary>A time limit, a connection error or a server fault says nothing about the lease. Any other answer ends the run.</summary>
    public static bool MayRetry(Exception failure)
        => failure is TimeoutException
            or HttpRequestException { StatusCode: null or HttpStatusCode.RequestTimeout or >= HttpStatusCode.InternalServerError };

    /// <summary>How long renewals may still be tried; zero when the run has to end.</summary>
    public static TimeSpan Remaining(TimeSpan duration, TimeSpan age)
        => duration - SafetyMargin - age is { Ticks: > 0 } left ? left : TimeSpan.Zero;
}

/// <summary>
/// AGT-5677: renews one lease until it is cancelled. A failure that says nothing about the lease is
/// tried again while the lease is valid; a refusal is thrown at once. When the time runs out it throws a
/// <see cref="TimeoutException"/> that names the attempts and the time since the last success.
/// </summary>
internal sealed class PostMergeRenewal(string name, TimeSpan interval, TimeProvider clock, Action<string> log,
    Func<TimeSpan, CancellationToken, Task<PostMergeLeaseTerm>> renew)
{
    public async Task RunAsync(PostMergeLeaseTerm term, CancellationToken ct)
    {
        while (true)
        {
            await Task.Delay(interval, clock, ct);
            term = await RenewAsync(term, ct);
        }
    }

    private async Task<PostMergeLeaseTerm> RenewAsync(PostMergeLeaseTerm term, CancellationToken ct)
    {
        TimeSpan Remaining() => PostMergeRenewalPolicy.Remaining(term.Duration, term.Age(clock));
        var limit = PostMergeRenewalPolicy.RequestLimit;
        for (var attempts = 1; ; attempts++)
        {
            try
            {
                var renewed = await renew(limit, ct);
                if (attempts > 1) log($"{name} works again, failed attempts: {attempts - 1}");
                return renewed;
            }
            catch (Exception exception) when (!ct.IsCancellationRequested && PostMergeRenewalPolicy.MayRetry(exception))
            {
                var remaining = Remaining();
                if (remaining > TimeSpan.Zero)
                {
                    if (attempts == 1)
                        log($"{name} failed: {exception.Message} The run goes on, trying again for up to {remaining.TotalSeconds:0} s");
                    await Task.Delay(Min(PostMergeRenewalPolicy.RetryWait, remaining), clock, ct);
                    remaining = Remaining();
                }
                if (remaining == TimeSpan.Zero)
                    throw new TimeoutException(
                        $"attempts: {attempts}, last success {term.Age(clock).TotalSeconds:0} s ago: {exception.Message}", exception);
                limit = Min(PostMergeRenewalPolicy.RequestLimit, remaining);
            }
        }
    }

    private static TimeSpan Min(TimeSpan left, TimeSpan right) => left < right ? left : right;
}
