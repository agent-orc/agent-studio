namespace AgentStudio.Tokens;

/// <summary>Single-flight diagnostic reads with a bounded cold HTTP wait and retained successful results.</summary>
public sealed class TokenEndpointReads(TimeProvider time, ILogger<TokenEndpointReads> logger)
{
    private sealed class Read
    {
        public Task<IResult>? Work { get; set; }
        public object? LastValue { get; set; }
        public DateTimeOffset LastAttemptCompletedAt { get; set; }
        public DateTimeOffset LastAccess { get; set; }
        public bool Failed { get; set; }
    }

    private readonly object _admission = new();
    private readonly Dictionary<string, Read> _reads = new(StringComparer.Ordinal);
    private static readonly TimeSpan Ttl = TimeSpan.FromSeconds(30);
    private const int Capacity = 64;

    public async Task<IResult> ReadAsync(string key, Func<Task<object>> load,
        CancellationToken ct = default, TimeSpan? wait = null)
    {
        Task<IResult> work;
        lock (_admission)
        {
            var now = time.GetUtcNow();
            if (!_reads.TryGetValue(key, out var read))
            {
                if (_reads.Count >= Capacity)
                {
                    var oldest = _reads.Where(pair => pair.Value.Work is null)
                        .OrderBy(pair => pair.Value.LastAccess).FirstOrDefault();
                    if (oldest.Key is null)
                        return Unavailable("Token diagnostics are busy. Retry shortly.");
                    _reads.Remove(oldest.Key);
                }
                _reads[key] = read = new Read();
            }
            read.LastAccess = now;
            if (read.Work is null && (read.LastValue is null || now - read.LastAttemptCompletedAt >= Ttl))
                read.Work = Task.Run(() => RefreshAsync(key, read, load));

            if (read.LastValue is { } value)
                return Results.Ok(WithRefreshWarning(value, read.Work is not null, read.Failed));

            work = read.Work!;
        }
        try
        {
            return await work.WaitAsync(wait ?? TimeSpan.FromSeconds(5), ct);
        }
        catch (TimeoutException)
        {
            return Unavailable("Token diagnostics are still loading. Retry shortly.");
        }
    }

    private async Task<IResult> RefreshAsync(string key, Read read, Func<Task<object>> load)
    {
        try
        {
            var value = await load();
            lock (_admission)
            {
                read.LastValue = value;
                read.LastAttemptCompletedAt = time.GetUtcNow();
                read.Failed = false;
                read.Work = null;
            }
            return Results.Ok(value);
        }
        catch (Exception ex)
        {
            lock (_admission)
            {
                read.LastAttemptCompletedAt = time.GetUtcNow();
                read.Failed = true;
                read.Work = null;
                if (read.LastValue is null) _reads.Remove(key);
            }
            logger.LogWarning(ex, "Token diagnostics refresh failed for {Key}", key);
            return Unavailable("Token diagnostics could not be loaded. Retry shortly.");
        }
    }

    private static object WithRefreshWarning(object value, bool refreshing, bool failed)
    {
        if (value is not ProjectTokenUsageSummary summary || (!refreshing && !failed)) return value;

        var warning = failed ? "The last token summary refresh failed." : "";
        if (refreshing) warning += " A token summary refresh is running.";
        warning += $" Showing the summary fetched at {summary.FetchedAt}.";
        return summary with
        {
            Freshness = summary.Freshness with
            {
                Warning = string.Join(" ", new[] { summary.Freshness.Warning, warning.Trim() }
                    .Where(text => !string.IsNullOrWhiteSpace(text))),
            },
        };
    }

    private static IResult Unavailable(string detail)
        => Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable,
            title: "Token diagnostics unavailable", detail: detail);
}
