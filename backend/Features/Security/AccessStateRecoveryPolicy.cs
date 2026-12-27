using System.Text.Json;

namespace AgentStudio.Security;

/// <summary>
/// The decisions of the last good copies and the start with a copy (AGT-5348),
/// with plain inputs and results: no file access, clock or services. The store
/// reads the files and the time, asks this policy, and applies the result.
/// </summary>
internal static class AccessStateRecoveryPolicy
{
    internal const string Empty = "empty";
    internal const string NotReadable = "not readable";

    /// <summary>At most one new copy per hour.</summary>
    internal static readonly TimeSpan CopyInterval = TimeSpan.FromHours(1);

    /// <summary>
    /// A new copy is due when none exists, or when the newest one is an hour or
    /// more away from <paramref name="now"/>. Either direction counts, so a clock
    /// moved back by more than an hour starts copying again instead of waiting
    /// for the old time to return.
    /// </summary>
    internal static bool CopyDue(DateTime? newestCopyAt, DateTime now)
        => newestCopyAt is not { } newest || (now - newest).Duration() >= CopyInterval;

    /// <summary>
    /// Null when <paramref name="content"/> holds a state; otherwise why it cannot be
    /// used: <see cref="Empty"/> for no bytes, whitespace or NUL bytes only (what a
    /// power loss leaves), <see cref="NotReadable"/> for a truncated or invalid
    /// document, or a JSON <c>null</c>, which must not become an empty installation.
    /// </summary>
    internal static string? Classify(ReadOnlySpan<byte> content, JsonSerializerOptions json, out SecurityState? state)
    {
        state = null;
        if (content.Trim("\0 \t\r\n"u8).IsEmpty) return Empty;
        try { state = JsonSerializer.Deserialize<SecurityState>(content, json); }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or ArgumentException)
        {
            return NotReadable;
        }
        return state is null ? NotReadable : null;
    }

    /// <summary>
    /// Ends the rights of a restored copy that are older than the damaged file:
    /// browser sessions are removed, live operator sessions revoked, open approvals
    /// cancelled, open terminal sign-ins expired and open break-glass windows closed.
    /// Anything created at or after <paramref name="damagedAt"/> and anything already
    /// ended stays as it is. Changes <paramref name="copy"/> in place; the caller owns it.
    /// </summary>
    internal static AccessStateRightsEnded EndRightsOfCopy(SecurityState copy, DateTime damagedAt, DateTime now)
    {
        var browser = copy.Sessions.Where(session => session.CreatedAt < damagedAt).Select(session => session.Id).ToList();
        copy.Sessions.RemoveAll(session => session.CreatedAt < damagedAt);

        var operatorSessions = new List<(string AgentId, string SessionId)>();
        for (var index = 0; index < copy.ServiceAccounts.Count; index++)
        {
            var account = copy.ServiceAccounts[index];
            if (account.Sessions is not { Count: > 0 } sessions) continue;
            var hits = sessions.Where(session => session.RevokedAt is null && session.CreatedAt < damagedAt)
                .Select(session => session.Id).ToHashSet(StringComparer.Ordinal);
            if (hits.Count == 0) continue;
            copy.ServiceAccounts[index] = account with
            {
                Sessions = sessions.Select(session => hits.Contains(session.Id) ? session with { RevokedAt = now } : session).ToList(),
            };
            operatorSessions.AddRange(hits.Select(id => (account.Id, id)));
        }

        var approvals = AccessSecurityStore.CancelOpenApprovalsLocked(copy,
            approval => approval.RequestedAt < damagedAt, now, AccessSecurityStore.StateRestoredReason);

        var signIns = 0;
        for (var index = 0; index < copy.OperatorSignIns.Count; index++)
        {
            var signIn = copy.OperatorSignIns[index];
            if (!AccessSecurityStore.IsOpenSignIn(signIn) || signIn.CreatedAt >= damagedAt) continue;
            copy.OperatorSignIns[index] = signIn with { State = OperatorSignInStates.Expired };
            signIns++;
        }

        var windows = 0;
        for (var index = 0; index < copy.BreakGlassWindows.Count; index++)
        {
            var window = copy.BreakGlassWindows[index];
            if (window.ClosedAt is not null || window.OpenedAt >= damagedAt) continue;
            copy.BreakGlassWindows[index] = window with { ClosedAt = now };
            windows++;
        }
        return new AccessStateRightsEnded(browser, operatorSessions, approvals, signIns, windows);
    }
}

/// <summary>What <see cref="AccessStateRecoveryPolicy.EndRightsOfCopy"/> ended in a restored copy.</summary>
internal sealed record AccessStateRightsEnded(
    IReadOnlyList<string> BrowserSessions,
    IReadOnlyList<(string AgentId, string SessionId)> OperatorSessions,
    IReadOnlyList<OperatorApproval> CancelledApprovals,
    int ExpiredSignIns,
    int ClosedBreakGlassWindows);
