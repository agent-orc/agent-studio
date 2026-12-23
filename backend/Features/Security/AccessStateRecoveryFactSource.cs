using AgentStudio.Operator;

namespace AgentStudio.Security;

/// <summary>
/// AGT-5348: a start with a last good copy of <c>access-state.json</c> stays in
/// Needs you until the Owner dismisses it. Changes made after the copy are lost
/// and the sessions of the copy were ended, so the Owner checks the access setup.
/// </summary>
public sealed class AccessStateRecoveryFactSource(AccessSecurityStore store) : IOperatorDecisionFactSource
{
    internal const string AlertCode = "access-state-restored";

    public IReadOnlyList<string> Types { get; } = [OperatorDecisionTypes.AuditAlert];

    public IReadOnlyList<OperatorDecisionFact> Collect(DateTime nowUtc)
    {
        if (store.LastStateRecovery is not { } notice) return [];
        return [new OperatorDecisionFact(OperatorDecisionTypes.AuditAlert,
            $"{OperatorDecisionTypes.AuditAlert}|{AlertCode}|{notice.Occurrence}", null, null,
            $"The access state was {notice.Damage} at start and Studio loaded the copy from {notice.CopyTakenAt:yyyy-MM-dd HH:mm} UTC. "
                + $"Changes to users, roles, tokens and hosts after that time are lost. {notice.EndedSessions} sign-in sessions and "
                + $"{notice.EndedOperatorSessions} operator sessions were ended and {notice.CancelledApprovals} approvals cancelled. "
                + $"The damaged file is kept as .security/{notice.DamagedFile}.",
            notice.RestoredAt, [new("Access", "/workspace/settings/access")],
            Title: "Access state restored from a copy")];
    }
}
