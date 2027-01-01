namespace AgentStudio.TeamMembers;

/// <summary>Why members stand still, in the order the attention item lists the cases.</summary>
public static class TeamStandstillKinds
{
    public const string PermissionEnded = "permission-ended";
    public const string PermissionEnding = "permission-ending";
    public const string SessionsFailed = "sessions-failed";
}

/// <summary>One case with its sentence for the owner and the members it applies to.</summary>
public sealed record TeamStandstillCase(string Kind, string Text, IReadOnlyList<string> InstanceIds)
{
    /// <summary>When the first permission of an ending case ends; null for the other cases.</summary>
    internal DateTime? EndsAtUtc { get; init; }
}

/// <summary>
/// AGT-5391: the team of a workspace stands still, or is about to. The sentences are ready to show;
/// Needs you and the Team page state the same facts.
/// </summary>
/// <param name="LastCompletedText">When the last session was completed, or that none was so far.</param>
/// <param name="RenewalDuration">What a renewal grants, one of <see cref="Security.TeamGrantDurations"/>.</param>
public sealed record TeamStandstill(string WorkspaceId, string WorkspaceName, IReadOnlyList<TeamStandstillCase> Cases,
    DateTime SinceUtc, DateTime? LastCompletedAtUtc, string LastCompletedText, string RenewalDuration)
{
    /// <summary>The person is the Owner who may renew; <c>POST .../renew-grants</c> stays the authority.</summary>
    public bool CanRenew { get; init; }
}
