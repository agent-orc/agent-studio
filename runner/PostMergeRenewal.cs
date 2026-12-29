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

    /// <summary>
    /// The term the server answered with; without an expiry the protocol duration stays. It also stays for an
    /// expiry before the request: no server grants an expired lease, so this host's clock is ahead.
    /// </summary>
    public PostMergeLeaseTerm Until(DateTimeOffset? expiresAtUtc)
        => expiresAtUtc is { } expires && expires > SentAtUtc && expires - SentAtUtc < Duration
            ? this with { Duration = expires - SentAtUtc } : this;

    public TimeSpan Age(TimeProvider clock) => clock.GetElapsedTime(SentAt);
}

/// <summary>AGT-5677: when a lease is renewed, which failed renewals are tried again, and until when.</summary>
internal static class PostMergeRenewalPolicy
{
    public static readonly TimeSpan RequestLimit = TimeSpan.FromSeconds(20);
    public static readonly TimeSpan RetryWait = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Kept before the expiry so that the commands can stop and the receipt can still be delivered.
    /// A lease shorter than two minutes keeps a quarter of its duration.
    /// </summary>
    public static readonly TimeSpan SafetyMargin = TimeSpan.FromSeconds(30);

    /// <summary>A time limit, a connection error or a server fault says nothing about the lease. Any other answer ends the run.</summary>
    public static bool MayRetry(Exception failure)
        => failure is TimeoutException
            or HttpRequestException { StatusCode: null or HttpStatusCode.RequestTimeout or >= HttpStatusCode.InternalServerError };

    /// <summary>How long renewals may still be tried; zero when the run has to end.</summary>
    public static TimeSpan Remaining(TimeSpan duration, TimeSpan age)
        => duration - Min(SafetyMargin, duration / 4) - age is { Ticks: > 0 } left ? left : TimeSpan.Zero;

    /// <summary>The wait before a renewal. A short or already aged lease keeps half of its remaining time for the attempts.</summary>
    public static TimeSpan NextRenewal(TimeSpan interval, TimeSpan remaining) => Min(interval, remaining / 2);

    public static TimeSpan Min(TimeSpan left, TimeSpan right) => left < right ? left : right;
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
            await Task.Delay(PostMergeRenewalPolicy.NextRenewal(interval, Remaining(term)), clock, ct);
            term = await RenewAsync(term, ct);
        }
    }

    private TimeSpan Remaining(PostMergeLeaseTerm term) => PostMergeRenewalPolicy.Remaining(term.Duration, term.Age(clock));

    private async Task<PostMergeLeaseTerm> RenewAsync(PostMergeLeaseTerm term, CancellationToken ct)
    {
        var window = Remaining(term);
        var wait = PostMergeRenewalPolicy.Min(PostMergeRenewalPolicy.RetryWait, window / 3);
        var valid = term.Duration - term.Age(clock);
        // A first request without an answer leaves time for the wait and an equally long retry. Only a
        // process that did not run in time gets here later. It sends one request: inside the margin it ends
        // with the lease, after the expiry it is short and the server decides.
        var limit = PostMergeRenewalPolicy.Min(PostMergeRenewalPolicy.RequestLimit,
            window > TimeSpan.Zero ? (window - wait) / 2
            : valid > TimeSpan.Zero ? valid : PostMergeRenewalPolicy.RetryWait);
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
                var remaining = Remaining(term);
                if (remaining > TimeSpan.Zero)
                {
                    if (attempts == 1)
                        log($"{name} failed: {exception.Message} The run goes on, trying again for up to {remaining.TotalSeconds:0} s");
                    await Task.Delay(PostMergeRenewalPolicy.Min(wait, remaining), clock, ct);
                    remaining = Remaining(term);
                }
                if (remaining == TimeSpan.Zero)
                    throw new TimeoutException(
                        $"attempts: {attempts}, last success {term.Age(clock).TotalSeconds:0} s ago: {exception.Message}", exception);
                limit = PostMergeRenewalPolicy.Min(PostMergeRenewalPolicy.RequestLimit, remaining);
            }
        }
    }
}
