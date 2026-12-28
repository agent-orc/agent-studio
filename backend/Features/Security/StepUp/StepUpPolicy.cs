namespace AgentStudio.Security;

internal enum StepUpAdmission
{
    /// <summary>The confirmation was given for exactly this request.</summary>
    Admitted,
    /// <summary>No confirmation is left: none was given, it is spent, or it expired.</summary>
    Required,
    /// <summary>A confirmation is left, for another action or other content. It stays valid for that one.</summary>
    OtherAction,
}

/// <summary>
/// Decides whether a session's confirmation admits the running request, with
/// plain inputs: no state, clock or services. The store reads the mark and the
/// time, asks this policy, and spends the mark or refuses.
/// </summary>
internal static class StepUpPolicy
{
    internal static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);

    /// <summary>A mark written before confirmations had a purpose admits nothing, so it counts as none.</summary>
    internal static bool IsHeld(DateTime? verifiedAt, StepUpPurpose? purpose, DateTime now)
        => verifiedAt is { } at && purpose is not null && at <= now && now - at <= Lifetime;

    /// <param name="digest">The parameter digest of the running request; null when it could not be digested in full.</param>
    internal static StepUpAdmission Decide(DateTime? verifiedAt, StepUpPurpose? purpose, string action, string? digest, DateTime now)
        => !IsHeld(verifiedAt, purpose, now) ? StepUpAdmission.Required
            : string.Equals(purpose!.Action, action, StringComparison.Ordinal) && string.Equals(purpose.Digest, digest, StringComparison.Ordinal)
                ? StepUpAdmission.Admitted : StepUpAdmission.OtherAction;
}
