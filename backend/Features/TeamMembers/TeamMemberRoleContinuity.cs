namespace AgentStudio.TeamMembers;

/// <summary>
/// AGT-5654: a revision Studio took over by itself changes only text. Rights, budget, rhythm and
/// probation continue, so a session, a duty or a review that began before it stays valid, and a
/// window that already ran does not run again.
/// </summary>
internal static class TeamMemberRoleContinuity
{
    /// <summary>The activation has had the same terms since this activation revision.</summary>
    internal static bool SameTerms(this TeamMemberActivationV1 activation, int activationRevision)
    {
        if (activationRevision == activation.ActivationRevision) return true;
        var first = activation.ActivationRevision;
        while (activation.History.Any(change => change.Action == TeamMemberActivationEventV1.Adopted
            && change.ActivationRevision == first)) first--;
        return activationRevision >= first && activationRevision < activation.ActivationRevision;
    }

    /// <summary>The descriptor revision that names the member's session windows.</summary>
    internal static string ScheduleRevision(this TeamMemberActivationV1 activation) => Revisions(activation).Last();

    /// <summary>A session planned under this descriptor revision still belongs to the member's schedule.</summary>
    internal static bool Continues(this TeamMemberActivationV1 activation, string descriptorRevision)
        => descriptorRevision == activation.DescriptorRevision || Revisions(activation).Contains(descriptorRevision, StringComparer.Ordinal);

    /// <summary>The planned session as it runs now: with the revision the member has taken over since.</summary>
    internal static TeamMemberOccurrenceReceipt Current(this TeamMemberActivationV1 activation, TeamMemberOccurrenceReceipt receipt)
        => receipt.DescriptorRevision == activation.DescriptorRevision || !activation.Continues(receipt.DescriptorRevision) ? receipt
            : receipt with
            {
                DescriptorRevision = activation.DescriptorRevision, DescriptorDigest = activation.DescriptorDigest,
                ActivationRevision = activation.SameTerms(receipt.ActivationRevision)
                    ? activation.ActivationRevision : receipt.ActivationRevision,
            };

    private static IEnumerable<string> Revisions(TeamMemberActivationV1 activation)
    {
        yield return activation.DescriptorRevision;
        foreach (var change in activation.History.Reverse())
        {
            if (change.Action is "activate" or "adopt") yield break;
            if (change is { Action: TeamMemberActivationEventV1.Adopted, PreviousRevision: { } previous }) yield return previous;
        }
    }
}
