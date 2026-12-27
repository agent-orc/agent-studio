namespace AgentStudio.Integration;

/// <summary>
/// AGT-5469: the commit that identifies the current delivery of a card.
/// <paramref name="VerifiedIn"/> is the integration-branch commit verified to
/// carry it, which differs from <paramref name="Sha"/> when the integration
/// applied the net change instead of merging the delivered commit.
/// </summary>
public sealed record CurrentDelivery(string Sha, string? VerifiedIn)
{
    /// <summary>
    /// Null when the card has no recorded delivery, its review subject cannot be read,
    /// or its last delivery was superseded by a new attempt.
    /// </summary>
    public static CurrentDelivery? Read(string taskFolder)
    {
        var verification = IntegrationVerificationStore.Read(taskFolder);
        var verifiedIn = verification is { State: IntegrationVerificationStates.Verified }
            && ReviewSubjectStore.IsValidResultSha(verification.Sha) ? verification.Sha!.ToLowerInvariant() : null;
        if (ReviewSubjectStore.Read(taskFolder)?.ResultSha is { } sha && ReviewSubjectStore.IsValidResultSha(sha))
            return new(sha.ToLowerInvariant(),
                verification?.DeliveryShas.Contains(sha, StringComparer.OrdinalIgnoreCase) == true ? verifiedIn : null);
        // Only a card without a review subject, such as one integrated by hand, is identified by its verified commit.
        // An unreadable or superseded subject may name a newer delivery than that commit.
        var subject = ReviewSubjectStore.PathFor(taskFolder);
        return verifiedIn is null || File.Exists(subject) || File.Exists(subject + ".invalidated")
            ? null : new(verifiedIn, verifiedIn);
    }
}
