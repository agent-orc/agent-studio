namespace AgentStudio.Shared;

/// <summary>Why acceptance of this card needs an operator override.</summary>
public sealed record AcceptanceAttemptGap(
    long AuthorityEpoch,
    string SubjectRunAttemptId,
    string ResultSha,
    string Reason);
