using System.Text.Json;

namespace AgentStudio.TaskServer.Contracts;

public sealed record OperatorCaseReceipt(Guid CaseId, int Revision, string Kind, DateTimeOffset RecordedAtUtc,
    string AuditReference);

public sealed record OperatorCaseRevision(OperatorCaseReceipt Receipt, int? SupersedesRevision,
    string? Actor, JsonElement? Payload, string? FactDigest, string? ArgumentDigest,
    int? AdviceRevision, int? ActionRevision, IReadOnlyList<string> EvidenceReferences, string? AdviceDigest = null);

public sealed record OperatorCaseSummary(string Workspace, string Project, Guid CaseId, string Family,
    string Provenance, int Revision, DateTimeOffset CreatedAtUtc, DateTimeOffset DetailExpiresAtUtc,
    bool DetailExpired, bool LegalHold);

public sealed record OperatorCaseComparison(int? AdviceRevision, int? ActionRevision, int? OutcomeRevision,
    string Classification, string? Reviewer, IReadOnlyList<string> OutcomeEvidenceReferences,
    bool EligibleForPromotion);

public sealed record OperatorCaseView(OperatorCaseSummary Case, IReadOnlyList<OperatorCaseRevision> Revisions,
    IReadOnlyList<OperatorCaseComparison> Comparisons);

public sealed record OperatorCaseExport(int SchemaVersion, string Project, IReadOnlyList<OperatorCaseView> Cases);

public sealed record OperatorCaseFamilyIssuance(Guid AuthorizationId, string CaseStoreRevision, string ReviewRevision)
{
    public static string SnapshotRevision(OperatorCaseExport export)
    {
        var snapshot = JsonSerializer.SerializeToUtf8Bytes(new
        {
            // The whole view is reviewed (revisions and comparisons included),
            // so the issuance fence binds all of it, not only the summaries.
            export.SchemaVersion, export.Project, Cases = export.Cases.OrderBy(view => view.Case.CaseId),
        });
        return Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(snapshot));
    }
}
