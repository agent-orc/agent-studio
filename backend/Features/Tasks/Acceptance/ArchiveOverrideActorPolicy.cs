using AgentStudio.Shared;

namespace AgentStudio.Tasks;

/// <summary>
/// An archive override <see cref="OperatorArchivePolicy"/> admitted because the
/// Owner keeps <c>card.archive-override</c> at level <c>free</c> (AGT-5883).
/// It names the one operator principal it was given to; no Owner approved it.
/// </summary>
public sealed record FreeArchiveAdmission(string Actor);

/// <summary>
/// Who may carry out an archive override once the move route admitted it
/// (Dossier operator-elevated-session, ES-2): a person, or the operator
/// session or operator API token (AGT-4747) whose request an Owner approval
/// admitted, or an operator principal whose request the level <c>free</c>
/// admitted (AGT-5883). This guard keeps the lane write from accepting any
/// other automated actor.
/// </summary>
internal static class ArchiveOverrideActorPolicy
{
    public const string Refusal = "An archive override needs a person, or an operator principal that the confirmation level or an Owner approval admitted, and a written reason.";

    public static bool Admits(string? cause, FreeArchiveAdmission? freeAdmission = null)
        => TimelineActors.IsHuman(cause) || IsApprovedOperatorSession(cause)
           || freeAdmission is not null && string.Equals(freeAdmission.Actor, cause?.Trim(), StringComparison.Ordinal);

    /// <summary>
    /// True when <paramref name="cause"/> is the operator session, or the
    /// operator API token in its actor scope, of this request and an Owner
    /// approval admitted it.
    /// </summary>
    public static bool IsApprovedOperatorSession(string? cause)
        => (TimelineActors.IsOperatorAgent(cause)
               || TimelineActors.IsServiceAccount(cause) && OperatorActorScope.Current is { ApiToken: true })
           && OperatorActorScope.Current is { ApprovalId: not null } actor
           && string.Equals(actor.Actor, cause!.Trim(), StringComparison.Ordinal);
}
