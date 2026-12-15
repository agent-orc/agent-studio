namespace AgentStudio.Integration;

internal static class DossierPublicationPolicy
{
    // The operation ID is already in both generations of the managed outbox.
    // Older pending Dossier receipts must use the lane as well.
    internal static bool IsDossierWrite(string operation) =>
        operation.StartsWith("workbench-", StringComparison.Ordinal)
        || operation.StartsWith("dossier-", StringComparison.Ordinal)
        || operation.StartsWith(ManagedRepositoryMutationService.ConceptAcceptancePrefix, StringComparison.Ordinal)
        || operation.StartsWith("decision-", StringComparison.Ordinal);
}
