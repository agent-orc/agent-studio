using AgentStudio.TaskServer.Contracts;

namespace AgentRunner;

/// <summary>
/// Logs changes in empty review claim reasons and periodically repeats a
/// reason while it persists.
/// </summary>
internal sealed class ReviewClaimEmptyWarning
{
    public static readonly TimeSpan RepeatInterval = TimeSpan.FromMinutes(15);

    private (string Reason, string? AdmissionReason, string Missing)? _lastSignature;
    private DateTime _lastLoggedAt;

    public string? Next(ReviewClaimResponse claim, DateTime nowUtc)
    {
        if (!string.Equals(claim.Status, "empty", StringComparison.OrdinalIgnoreCase))
        {
            _lastSignature = null;
            return null;
        }

        var reason = claim.Reason ?? "unspecified";
        var missing = string.Join(",", (claim.MissingCapabilities ?? []).Order(StringComparer.Ordinal));
        var signature = (reason, claim.AdmissionReason, missing);
        if (_lastSignature == signature && nowUtc - _lastLoggedAt < RepeatInterval)
            return null;
        _lastSignature = signature;
        _lastLoggedAt = nowUtc;

        var admission = claim.AdmissionReason is { Length: > 0 } detail
            ? $" admissionReason={detail}"
            : "";
        var message = string.IsNullOrWhiteSpace(claim.Message) ? "" : $" {claim.Message}";
        if (reason != ReviewClaimEmptyReasons.UnclaimablePlanRequirements)
            return $"review claim waiting: reason={reason}{admission}{message}";

        var oldest = claim.UnclaimableAttempts?.FirstOrDefault();
        return $"review claim warning: reason={reason}{admission} missing={missing} "
               + $"unclaimableAttempts={claim.UnclaimableAttempts?.Count ?? 0} "
               + $"oldestAttempt={oldest?.AttemptId ?? "unknown"} oldestTask={oldest?.TaskKey ?? "unknown"}; "
               + "put the missing toolchain on this review unit's PATH and restart it, "
               + "or add the key to RUNNER_REQUIRED_CAPABILITIES. "
               + (claim.Message ?? string.Empty);
    }
}
