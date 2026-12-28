namespace AgentStudio.TeamMembers;

public sealed partial class TeamMemberSchedulingService
{
    /// <summary>
    /// Stores why a claim passed over an admitted session and ends the session when the condition is final.
    /// Null when the session is no longer the admitted one the host looked at.
    /// </summary>
    internal TeamMemberOccurrenceReceipt? RecordClaimSkip(TeamMemberOccurrenceReceipt receipt, string code, DateTime now)
    {
        lock (_gate)
        {
            var state = Load(receipt.WorkspaceId);
            var current = state.Receipts.FirstOrDefault(row => row.Key == receipt.Key);
            if (current?.State != TeamMemberOccurrenceStates.Admitted || current.HostId != receipt.HostId
                || current.CreatedAtUtc != receipt.CreatedAtUtc) return null;
            var updated = TeamMemberClaimSkip.EndsSession(code) ? EndUnstarted(current, code, code, now)
                : WithNoCall(current, code, now);
            if (updated.NoCalls.Count != current.NoCalls.Count)
                state = AppendRunEvent(state, updated, TeamMemberClaimSkip.LogKind, now, reason: code);
            Save(receipt.WorkspaceId, state with
                { Receipts = state.Receipts.Select(row => row.Key == receipt.Key ? updated : row).ToArray() });
            return updated;
        }
    }

    /// <summary>One entry per run of the same reason; a repeat moves only the time of the last attempt.</summary>
    private static TeamMemberOccurrenceReceipt WithNoCall(TeamMemberOccurrenceReceipt receipt, string reason, DateTime now)
        => receipt with
        {
            NoCalls = receipt.NoCalls.LastOrDefault()?.Reason == reason ? receipt.NoCalls
                : [.. receipt.NoCalls, new TeamMemberNoCallAttempt(now, reason)],
            LastNoCallAtUtc = now,
        };

    /// <summary>Fails a session that never started and releases its reservation.</summary>
    private static TeamMemberOccurrenceReceipt EndUnstarted(TeamMemberOccurrenceReceipt receipt, string reason,
        string lastAttempt, DateTime now)
        => WithNoCall(receipt, lastAttempt, now) with
        {
            State = TeamMemberOccurrenceStates.Failed,
            Reason = reason,
            ReservedTokens = 0,
            UsageMetered = receipt.ReservedTokens > 0 ? null : receipt.UsageMetered,
        };

    /// <summary>A session nobody took keeps the condition that stopped it as its last entry.</summary>
    private static TeamMemberOccurrenceReceipt EndUnclaimed(TeamMemberOccurrenceReceipt receipt, DateTime now)
    {
        var reason = RoundOccurrence.IsRound(receipt.WakeCause) ? RoundOccurrence.UnstartedReason(receipt) : "runner-lease-unclaimed";
        var last = receipt.NoCalls.LastOrDefault()?.Reason;
        return EndUnstarted(receipt, reason, TeamMemberClaimSkip.IsCode(last) ? last! : reason, now);
    }

    /// <summary>Ends the round sessions of a project that have not started, because the round was switched off.</summary>
    internal void EndUnstartedRounds(string workspaceId, string projectId, DateTime now)
    {
        lock (_gate)
        {
            var state = Load(workspaceId);
            var receipts = state.Receipts.Select(row => row.State is TeamMemberOccurrenceStates.Waiting or TeamMemberOccurrenceStates.Admitted
                && RoundOccurrence.Target(row)?.ProjectId == projectId
                    ? EndUnstarted(row, RoundOccurrence.SwitchedOff, RoundOccurrence.SwitchedOff, now) : row).ToArray();
            if (!receipts.SequenceEqual(state.Receipts)) Save(workspaceId, state with { Receipts = receipts });
        }
    }

    private static bool EndsForLeadChange(TeamMemberOccurrenceReceipt receipt, IReadOnlySet<string>? formerLeadSessions)
        => receipt.State is TeamMemberOccurrenceStates.Waiting or TeamMemberOccurrenceStates.Admitted
            && GoalOccurrence.IsGoal(receipt.WakeCause) && formerLeadSessions?.Contains(receipt.Key) == true;
}
