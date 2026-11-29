using System.Text.Json;
using AgentStudio.Operator;
using AgentStudio.Shared;
using AgentStudio.TaskServer;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Personas;

internal sealed class FleetOperatorJournal(OperatorCoordinationStore coordination, TimeProvider clock)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal async Task<PersonaGroundsSourceV1?> RecordAsync(ProjectRecord project, string actor,
        string activatingOwner, FleetFact fact, Func<bool> stillAuthorized, CancellationToken ct)
    {
        if (!stillAuthorized()) return null;
        var occurrence = FleetFact.Hash(fact.Subject);
        var caseId = OperatorCaseStore.CaseId(project.Id, fact.Area, occurrence, fact.Revision);
        var reference = "fleet-fact:" + fact.Revision;
        var now = clock.GetUtcNow();
        OperatorCaseView? existing;
        try { existing = await Execute<OperatorCaseView>(new(project.Id, "read", caseId)); }
        catch (OperatorCaseException error) when (error.Status == 404) { existing = null; }
        if (existing is null)
        {
            if (!stillAuthorized()) return null;
            try
            {
                await Execute<OperatorCaseReceipt>(new(project.Id, "create", Body: Body(new
                {
                    idempotencyKey = reference,
                    schemaVersion = 1,
                    family = fact.Area,
                    occurrence,
                    subjectGeneration = fact.Revision,
                    provenance = "prospective",
                    snapshot = new
                    {
                        cutoffUtc = fact.ObservedAtUtc <= now.UtcDateTime ? fact.ObservedAtUtc : now.UtcDateTime,
                        facts = new { fact.Source, fact.Revision, fact.ObservedAtUtc, fact.State,
                            fact.Subject, fact.Host, fact.Evidence, fact.Measured },
                        evidenceRefs = new[] { reference },
                    },
                })));
            }
            catch (OperatorCaseException error) when (error.Status == 409)
            {
                // A prior append or another eligible observation may have created the case.
                existing = await Execute<OperatorCaseView>(new(project.Id, "read", caseId));
            }
        }

        if (existing?.Case.DetailExpired == true) return null;
        var active = ActiveRevisions(existing);
        var advice = active.FirstOrDefault(row => row.Receipt.Kind == "advice");
        if (advice is null)
        {
            if (!stillAuthorized()) return null;
            var disposition = fact.Advice switch
            {
                FleetAdviceKind.Handoff => "specialist-handoff",
                FleetAdviceKind.OwnerRequest => "owner-request",
                _ => "wait",
            };
            await Execute<OperatorCaseReceipt>(new(project.Id, "revisions", caseId, Body(new
            {
                idempotencyKey = "advice:" + fact.Revision,
                expectedRevision = existing?.Case.Revision ?? 1,
                kind = "advice",
                detail = new
                {
                    decision = fact.Advice == FleetAdviceKind.Wait && !fact.Measured ? "insufficient" : "defer",
                    receivingOwner = fact.Owner,
                    disposition,
                    reason = fact.Reason,
                    requestedOwner = fact.Advice == FleetAdviceKind.OwnerRequest && fact.Owner == "owner"
                        ? activatingOwner : null,
                    evidenceRefs = new[] { reference },
                    requiredEvidence = fact.Measured ? null : "current-source-evidence",
                },
            })));
        }
        else if (fact.Advice == FleetAdviceKind.OwnerRequest &&
                 now >= advice.Receipt.RecordedAtUtc.AddMinutes(30) && !Acknowledged(active, advice.Receipt.Revision))
        {
            if (!stillAuthorized()) return null;
            await Execute<OperatorCaseReceipt>(new(project.Id, "reviews", caseId, Body(new
            {
                idempotencyKey = "reminder:" + fact.Revision,
                expectedRevision = existing!.Case.Revision,
                kind = "annotation",
                detail = new
                {
                    targetRevision = advice.Receipt.Revision,
                    annotationType = "owner-reminder",
                    text = $"Reminder for {fact.Owner}. {fact.Reason}",
                },
            })));
        }

        if (active.Any(row => row.Receipt.Kind == "outcome" && row.AdviceRevision == advice?.Receipt.Revision))
            return null;
        return new PersonaGroundsSourceV1("case:" + caseId.ToString("D"), "operator-case", project.DisplayName,
            100, $"Unresolved cases. {fact.Subject} ({fact.State}). {fact.Reason}" +
                (fact.Advice == FleetAdviceKind.OwnerRequest ? $" Owner requests. {fact.Owner}." : "") +
                (fact.Measured ? "" : " Evidence gaps.") + " " + FleetFact.Excerpt(fact.Evidence.GetRawText()),
            fact.Measured, ObservedAtUtc: fact.ObservedAtUtc, Fingerprint: fact.Revision)
        { Area = fact.Area };

        Task<T> Execute<T>(OperatorCaseRequest request)
            => coordination.ExecuteCaseAsync<T>(request, project.WorkspaceId, actor, ct);
    }

    private static JsonElement Body(object body) => JsonSerializer.SerializeToElement(body, Json);

    private static OperatorCaseRevision[] ActiveRevisions(OperatorCaseView? view)
    {
        if (view is null) return [];
        var superseded = view.Revisions.Select(revision => revision.SupersedesRevision).OfType<int>().ToHashSet();
        return view.Revisions.Where(revision => !superseded.Contains(revision.Receipt.Revision)).ToArray();
    }

    private static bool Acknowledged(OperatorCaseRevision[] revisions, int advice)
        => revisions.Any(row =>
            row.Payload?.TryGetProperty("detail", out var detail) == true &&
            (row.Receipt.Kind == "action" && row.AdviceRevision == advice
                && detail.TryGetProperty("disposition", out var disposition) && !disposition.ValueEquals("missing")
            || row.Receipt.Kind == "annotation" && detail.TryGetProperty("targetRevision", out var target)
                && target.TryGetInt32(out var revision) && revision == advice
                && detail.TryGetProperty("annotationType", out var type)
                && (type.ValueEquals("owner-reminder") || type.ValueEquals("acknowledgement"))));
}
