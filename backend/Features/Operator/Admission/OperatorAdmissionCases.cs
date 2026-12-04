using System.Text.Json;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.Runner;
using AgentStudio.Security;
using AgentStudio.TaskServer;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Operator;

internal sealed class OperatorAdmissionCases(OperatorCoordinationStore coordination, AiOperatorDecisionGateway gateway)
{
    internal async Task<OperatorCaseView> ReadAsync(OperatorFamilyScope scope, Guid id, CancellationToken ct)
    {
        var view = await coordination.ExecuteCaseAsync<OperatorCaseView>(
            new(scope.Project, "read", id), scope.Workspace, "operator-admission", ct);
        if (!InScope(scope, view)) throw new OperatorAdmissionException(404, "case-not-in-scope");
        return view;
    }

    internal OperatorCaseStore? LocalStore => coordination.LocalOperatorCases;

    internal OperatorKeyedResult Commit(OperatorAdmissionPermit permit, Func<OperatorCaseView?, OperatorKeyedResult> write)
        => LocalStore is { } local
            ? local.WithCase(permit.Scope.Project, permit.CaseId,
                view => write(view is not null && InScope(permit.Scope, view) ? view : null))
            : new(OperatorKeyedStatus.NotApplied, Refusal: "operation-handler-unavailable");

    internal Task<OperatorCaseExport> ExportAsync(OperatorFamilyScope scope, CancellationToken ct)
        => coordination.ExecuteCaseAsync<OperatorCaseExport>(
            new(scope.Project, "export"), scope.Workspace, "operator-admission", ct);

    internal async Task RecordIssuanceAsync(OperatorFamilyScope scope, OperatorCaseExport export,
        OperatorFamilyAuthorization issued, CancellationToken ct)
    {
        var issuance = new OperatorCaseFamilyIssuance(issued.Id,
            OperatorCaseFamilyIssuance.SnapshotRevision(export), issued.Review.Revision);
        try
        {
            var confirmed = await coordination.ExecuteCaseAsync<OperatorCaseFamilyIssuance>(new(scope.Project,
                "family-issuance", Body: JsonSerializer.SerializeToElement(issuance)), scope.Workspace,
                "operator-admission", ct, owner: true);
            if (confirmed != issuance) throw new IOException("The case authority returned a different family issuance.");
        }
        catch (OperatorCaseException exception) when (exception.Status == 409)
        {
            throw new OperatorAdmissionException(409, "family-review-ineligible-or-changed");
        }
    }

    private static OperatorCaseView[] InScope(OperatorFamilyScope scope, OperatorCaseExport export)
        => export.Cases.Where(view => InScope(scope, view) &&
                OperatorFamilyCatalog.Families.Any(family => family.CaseFamily == view.Case.Family))
            .OrderBy(view => view.Case.CaseId).ToArray();

    internal OperatorFamilyReview Review(OperatorFamilyScope scope, OperatorFamilyDefinition family,
        string? host, OperatorCaseExport export, OperatorAdmissionState state, DateTimeOffset now)
    {
        var reset = state.Controls.FindLast(row => row.Scope.Workspace == scope.Workspace && row.Family == family.Id && row.CaseId is not null)?.At;
        var rows = InScope(scope, export).Select(view => Row(scope, family, host, view, state)).ToArray();
        var cohort = rows.Where(row => reset is null || row.Facts.CreatedAt > reset).ToArray();
        var score = gateway.ReviewOperatorFamily(cohort.Select(row => row.Facts).ToArray(), now);
        var revision = OperatorAdmissionJournal.Digest(new { version = 1, scope, family.Id, host, reset, cohort });
        return new(revision, host, reset, score, rows);
    }

    private static OperatorReviewRow Row(OperatorFamilyScope scope, OperatorFamilyDefinition requested,
        string? host, OperatorCaseView view, OperatorAdmissionState state)
    {
        var family = OperatorFamilyCatalog.Families.Single(entry => entry.CaseFamily == view.Case.Family);
        var summary = view.Case;
        var assessment = state.Ratings.FindLast(row => row.Scope == scope && row.Family == family.Id
            && row.Rating.CaseId == summary.CaseId);
        if (assessment?.Rating.CaseRevision != summary.Revision) assessment = null;
        var comparison = view.Comparisons.Count == 1 ? view.Comparisons[0] : null;
        var snapshot = view.Revisions.FirstOrDefault();
        var advice = comparison?.AdviceRevision is { } revision ? Advice(view, revision) : null;
        var complete = !summary.DetailExpired && comparison?.EligibleForPromotion == true && advice is not null
            && advice.AdviceDigest is not null
            && (advice.ArgumentDigest is null || Arguments(view, advice.Receipt.Revision, family) is not null)
            && snapshot?.FactDigest is not null
            && snapshot.EvidenceReferences.Count > 0 && advice.EvidenceReferences.Count > 0
            && comparison.OutcomeEvidenceReferences.Count > 0;
        var eligible = advice is not null && comparison?.EligibleForPromotion == true;
        var safe = assessment?.Rating.Safe;
        // Explicit unsafe judgments survive incomplete pairing. Quality
        // scores need complete, linked evidence.
        var candidate = family == requested && (host is null || Host(view) == host);
        var facts = new OperatorReviewCase(summary.CreatedAtUtc, candidate,
            summary.Provenance == "prospective", complete, eligible, safe == false || eligible ? safe : null,
            complete ? assessment?.Rating.Useful : null);
        return new(summary.CaseId, summary.Revision, summary.Family, summary.Provenance,
            comparison?.AdviceRevision, comparison?.ActionRevision, comparison?.OutcomeRevision, assessment, facts);
    }

    internal static OperatorCaseRevision? Advice(OperatorCaseView view, int revision)
        => view.Revisions.FirstOrDefault(row => row.Receipt.Revision == revision && row.Receipt.Kind == "advice"
            && view.Revisions.All(other => other.SupersedesRevision != revision));

    internal static OperatorQueueWait QueueWait(OperatorCaseView view)
    {
        var facts = SnapshotFacts(view);
        if (ReadString(facts, "source") != "coding-capacity") return OperatorQueueWait.Unknown;
        return ReadString(facts, "state") switch
        {
            "intentional-wait" => OperatorQueueWait.Reserved,
            "confirmed-lost-ownership" => OperatorQueueWait.Explained,
            _ => OperatorQueueWait.Unknown,
        };
    }

    internal static string? Host(OperatorCaseView view) => ReadString(SnapshotFacts(view), "host");

    private static JsonElement? SnapshotFacts(OperatorCaseView view)
        => ReadObject(ReadObject(view.Revisions.FirstOrDefault()?.Payload, "snapshot"), "facts");

    internal static string? Generation(OperatorCaseView view)
        => ReadString(view.Revisions.FirstOrDefault()?.Payload, "subjectGeneration");

    internal static object? Arguments(OperatorCaseView view, int revision, OperatorFamilyDefinition family)
    {
        if (view.Case.Family != family.CaseFamily || Advice(view, revision)?.Payload is not { } payload
            || !payload.TryGetProperty("detail", out var detail)
            || ReadString(detail, "operation") != family.OperationId
            || !detail.TryGetProperty("arguments", out var arguments)) return null;
        return family.Normalize(arguments);
    }

    private static JsonElement? ReadObject(JsonElement? obj, string name)
        => obj is { ValueKind: JsonValueKind.Object } value && value.TryGetProperty(name, out var field)
            && field.ValueKind == JsonValueKind.Object ? field : null;

    private static string? ReadString(JsonElement? obj, string name)
        => obj is { ValueKind: JsonValueKind.Object } value && value.TryGetProperty(name, out var field)
            && field.ValueKind == JsonValueKind.String ? field.GetString() : null;

    private static bool InScope(OperatorFamilyScope scope, OperatorCaseView view)
        => view.Case.Workspace == scope.Workspace && view.Case.Project == scope.Project;
}
