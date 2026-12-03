using AgentStudio.TaskServer.Contracts;

namespace AgentRunner;

/// <summary>Classifies remote push failures before a bounded retry of the same refspec.</summary>
internal static class RepositoryPushRecoveryPolicy
{
    public static readonly IReadOnlyList<TimeSpan> Delays =
    [
        TimeSpan.FromSeconds(30),
        TimeSpan.FromMinutes(2),
        TimeSpan.FromMinutes(5),
        TimeSpan.FromMinutes(15),
    ];

    private static readonly string[] AuthorizationMarkers =
    [
        "returned error: 401", "returned error: 403", "authentication failed",
        "invalid username or password", "could not read username", "permission denied",
        "write access to repository not granted",
    ];

    private static readonly string[] FinalMarkers =
    [
        .. AuthorizationMarkers, "non-fast-forward", "fetch first",
        "protected branch", "repository rule violations", "push protection",
    ];

    public static TimeSpan? NextDelay(string failure, int retriesSoFar)
        => NextDelay(IsRetryable(failure), retriesSoFar);

    public static TimeSpan? NextDelay(bool retryable, int retriesSoFar)
        => retryable && retriesSoFar >= 0 && retriesSoFar < Delays.Count ? Delays[retriesSoFar] : null;

    public static ResultPushRefusal Refusal(string failure)
    {
        if (PushProtection.ParseGitHubRejection(failure) is not null)
            return ResultPushRefusal.PushProtection;
        if (GitPushProbe.IsWorkflowScopeFailure(failure))
            return ResultPushRefusal.WorkflowScope;
        if (IsRetryable(failure))
            return ResultPushRefusal.TransientRetriesExhausted;
        if (failure.Contains("non-fast-forward", StringComparison.OrdinalIgnoreCase)
            || failure.Contains("fetch first", StringComparison.OrdinalIgnoreCase))
            return ResultPushRefusal.RefConflict;
        if (AuthorizationMarkers.Any(marker => failure.Contains(marker, StringComparison.OrdinalIgnoreCase)))
            return ResultPushRefusal.Authorization;
        return failure.Contains("rejected", StringComparison.OrdinalIgnoreCase)
            ? ResultPushRefusal.RemoteRejected : ResultPushRefusal.GitFailure;
    }

    public static bool IsRetryable(string failure)
    {
        if (string.IsNullOrWhiteSpace(failure)
            || PushProtection.ParseGitHubRejection(failure) is not null
            || GitPushProbe.IsWorkflowScopeFailure(failure)
            || FinalMarkers.Any(marker => failure.Contains(marker, StringComparison.OrdinalIgnoreCase)))
            return false;
        if (failure.Contains("Internal Server Error", StringComparison.OrdinalIgnoreCase)
            || failure.Contains("fatal error in commit_refs", StringComparison.OrdinalIgnoreCase)
            || failure.Contains("connection reset", StringComparison.OrdinalIgnoreCase)
            || failure.Split('\n').Any(line =>
                line.TrimStart().StartsWith("! [remote rejected]", StringComparison.Ordinal)))
            return true;
        for (var code = 500; code <= 599; code++)
        {
            if (failure.Contains($"returned error: {code}", StringComparison.OrdinalIgnoreCase)
                || failure.Contains($"HTTP {code}", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }
}

/// <summary>The wait between publication attempts or remote ref checks, replaceable by tests.</summary>
internal sealed record RepositoryPushRecovery(Func<TimeSpan, CancellationToken, Task> DelayAsync)
{
    public static RepositoryPushRecovery Host { get; } = new((delay, ct) => Task.Delay(delay, ct));
}

internal sealed class RepositoryPushFailedException(
    string message, bool retryable, bool remoteOutcomeKnown, Exception? inner = null)
    : InvalidOperationException(message, inner)
{
    public bool Retryable { get; } = retryable;
    public bool RemoteOutcomeKnown { get; } = remoteOutcomeKnown;
}

internal sealed class RepositoryRefLookupException(string message) : InvalidOperationException(message);
