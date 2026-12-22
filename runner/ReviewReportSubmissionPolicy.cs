namespace AgentRunner;

public enum ReviewReportSubmissionAction
{
    Retry,
    TerminalTaskMissing,
    TerminalSuperseded,
    TerminalRejected,
    TerminalDeliveryExhausted,
}

/// <summary>
/// Pure classification for a failed terminal review-report delivery. Transport
/// and ordinary 5xx failures are retried. Missing task authority and fenced 4xx
/// replies are terminal because replay cannot make the same identity current.
/// </summary>
public static class ReviewReportSubmissionPolicy
{
    // The reduced payload is durable across host handoff. Give transient
    // failures several chances, but do not renew a failed report indefinitely.
    public const int MaxReducedReportTransientFailures = 5;

    public static ReviewReportSubmissionAction Decide(
        int? statusCode,
        string? errorCode,
        bool transportFailure)
    {
        if (string.Equals(errorCode, "task-not-found", StringComparison.OrdinalIgnoreCase)
            || statusCode == 404)
        {
            return ReviewReportSubmissionAction.TerminalTaskMissing;
        }

        if (string.Equals(errorCode, "Superseded", StringComparison.OrdinalIgnoreCase))
            return ReviewReportSubmissionAction.TerminalSuperseded;

        if (transportFailure
            || statusCode is null
            || statusCode is 408 or 429
            || statusCode >= 500)
            return ReviewReportSubmissionAction.Retry;

        return ReviewReportSubmissionAction.TerminalRejected;
    }

    public static string TerminalClassification(ReviewReportSubmissionAction action) => action switch
    {
        ReviewReportSubmissionAction.TerminalTaskMissing => "TaskNotFound",
        ReviewReportSubmissionAction.TerminalSuperseded => "Superseded",
        ReviewReportSubmissionAction.TerminalDeliveryExhausted => "ReportDeliveryExhausted",
        _ => "ReportRejected",
    };

    /// <summary>
    /// AGT-5336: a report the server refused for good, or one whose delivery is
    /// exhausted, still leaves the attempt leased. A short ReviewInfra report
    /// settles it under the host-failure budget instead of the lease timer. A
    /// missing task or a superseded attempt has nothing left to settle.
    /// </summary>
    public const int MaxSettlementAttempts = 3;

    /// <summary>Short on purpose: the settlement holds the authority gate, which pauses lease renewal.</summary>
    public static readonly TimeSpan SettlementRetryDelay = TimeSpan.FromSeconds(2);

    public static bool SettlesWithInfrastructureReport(ReviewReportSubmissionAction action)
        => action is ReviewReportSubmissionAction.TerminalRejected
            or ReviewReportSubmissionAction.TerminalDeliveryExhausted;

    /// <summary>The readable reason of that settlement report: class, status, code and the server's first message.</summary>
    public static string SettlementSummary(
        ReviewReportSubmissionAction action,
        int? statusCode,
        string? errorCode,
        string? serverMessage)
    {
        var firstMessage = (serverMessage ?? string.Empty)
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault();
        var reason = action == ReviewReportSubmissionAction.TerminalDeliveryExhausted
            ? $"The review report could not be delivered after {MaxReducedReportTransientFailures} failed reduced resends"
            : "The server refused the review report for good";
        return $"{reason} (status={statusCode?.ToString() ?? "transport"}, code={errorCode ?? "none"}): "
               + (string.IsNullOrEmpty(firstMessage)
                   ? "no server message."
                   : ReviewFailureText.Shorten(firstMessage, 500))
               + " The finished review was not recorded; the host-failure budget decides the retry.";
    }

    public static ReviewReportSubmissionAction DecideReduced(
        int? statusCode,
        string? errorCode,
        bool transportFailure,
        int consecutiveTransientFailures)
    {
        var action = Decide(statusCode, errorCode, transportFailure);
        return action == ReviewReportSubmissionAction.Retry
               && consecutiveTransientFailures >= MaxReducedReportTransientFailures
            ? ReviewReportSubmissionAction.TerminalDeliveryExhausted
            : action;
    }

    /// <summary>Base delay for the first transport-failure retry; doubles per consecutive failure.</summary>
    public static readonly TimeSpan TransportRetryBaseDelay = TimeSpan.FromSeconds(1);

    /// <summary>Cap for the transport-failure doubling.</summary>
    public static readonly TimeSpan TransportRetryMaxDelay = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Delay before the next report submission attempt. Transport failures
    /// (timeout, connection reset - the class of fault a tunnel outage or a
    /// momentarily overloaded host produces) back off exponentially so a
    /// recovering server is not immediately re-hammered; other retryable
    /// failures (5xx, 429, 408) keep the existing poll-interval-scaled delay,
    /// since those already came with an authoritative response and do not
    /// need the same caution.
    /// </summary>
    public static TimeSpan RetryDelay(int consecutiveFailures, bool transportFailure, int pollSeconds)
    {
        if (!transportFailure)
            return TaskServerConnectivityMonitor.RetryDelay(pollSeconds, consecutiveFailures);

        var factor = Math.Pow(2, Math.Max(0, consecutiveFailures - 1));
        var seconds = Math.Min(TransportRetryMaxDelay.TotalSeconds, TransportRetryBaseDelay.TotalSeconds * factor);
        return TimeSpan.FromSeconds(seconds);
    }
}
