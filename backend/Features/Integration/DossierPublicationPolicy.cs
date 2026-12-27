namespace AgentStudio.Integration;

internal static class DossierPublicationPolicy
{
    /// <summary>
    /// AGT-5338: lane attempts a Dossier publication gets before it is parked:
    /// the first one, and one more once the published branch has advanced.
    /// </summary>
    internal const int MaxFailedAttempts = 2;

    // The operation ID is already in both generations of the managed outbox.
    // Older pending Dossier receipts must use the lane as well.
    internal static bool IsDossierWrite(string operation) =>
        operation.StartsWith("workbench-", StringComparison.Ordinal)
        || operation.StartsWith("dossier-", StringComparison.Ordinal)
        || operation.StartsWith(ManagedRepositoryMutationService.ConceptAcceptancePrefix, StringComparison.Ordinal)
        || operation.StartsWith("decision-", StringComparison.Ordinal);

    /// <summary>
    /// AGT-5338: the record of a failed attempt on <paramref name="publishedTip"/>
    /// and whether the receipt is parked. A failure on the tip that already
    /// failed does not occur: the worker waits for a new tip before it tries.
    /// </summary>
    internal static (DossierPublicationAttempt Attempt, bool Park) AfterFailure(
        DossierPublicationAttempt? previous, string? publishedTip, string error, DateTimeOffset now)
    {
        var failures = (previous?.Failures ?? 0) + 1;
        return (new DossierPublicationAttempt
        {
            PublishedTip = publishedTip,
            Failures = failures,
            Error = error,
            RecordedAtUtc = now,
        }, failures >= MaxFailedAttempts);
    }
}
