using System.Text.Json;
using AgentStudio.Operator;
using AgentStudio.Shared;
using AgentStudio.TaskServer;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.TeamMembers;

internal sealed class FleetOperatorJournal(OperatorCoordinationStore coordination, TimeProvider clock)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { TypeInfoResolver = TeamMemberDataNames.StorageResolver };

    internal async Task<TeamMemberGroundsSourceV1?> RecordAsync(ProjectRecord project, string actor,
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

        if (active.Any(row => row.Receipt.Kind == "outcome" && row.AdviceRevision == advice?.Receipt.Revision))
            return null;
        return new TeamMemberGroundsSourceV1("case:" + caseId.ToString("D"), "operator-case", project.DisplayName,
            100, $"Unresolved cases. {fact.Subject} ({fact.State}). {fact.Reason}" +
                (fact.Advice == FleetAdviceKind.OwnerRequest ? $" Owner requests. {fact.Owner}." : "") +
                (fact.Measured ? "" : " Evidence gaps.") + " " + FleetFact.Excerpt(fact.Evidence.GetRawText()),
            fact.Measured, ObservedAtUtc: fact.ObservedAtUtc, Fingerprint: fact.Revision)
        { Area = fact.Area };

        Task<T> Execute<T>(OperatorCaseRequest request)
            => coordination.ExecuteCaseAsync<T>(request, project.WorkspaceId, actor, ct);
    }

    internal async Task RemindAsync(FleetObservationScope scope, Func<bool> stillAuthorized, CancellationToken ct)
    {
        var project = scope.Project;
        var now = clock.GetUtcNow();
        if (!stillAuthorized()) return;
        var journal = await coordination.ExecuteCaseAsync<OperatorCaseExport>(
            new(project.Id, "export", Provenance: "prospective"), project.WorkspaceId, scope.Actor, ct);
        foreach (var view in journal.Cases)
        {
            ct.ThrowIfCancellationRequested();
            if (view.Case.DetailExpired || view.Case.Workspace != project.WorkspaceId || view.Case.Project != project.Id ||
                !TeamMemberGroundsPolicy.AllowsArea(scope.Activation, view.Case.Family) ||
                !MayRemindForSnapshot(view.Revisions[0], scope.Activation)) continue;
            var active = ActiveRevisions(view);
            foreach (var advice in active.Where(row => row.Receipt.Kind == "advice" &&
                         now >= row.Receipt.RecordedAtUtc.AddMinutes(30)))
            {
                var target = advice.Receipt.Revision;
                if (advice.Payload?.TryGetProperty("detail", out var detail) != true ||
                    !detail.TryGetProperty("disposition", out var disposition) || !disposition.ValueEquals("owner-request") ||
                    active.Any(row => row.Receipt.Kind == "outcome" && row.AdviceRevision == target) ||
                    Acknowledged(active, target) ||
                    view.Revisions.Any(row => HasAnnotation(row, target, "owner-reminder"))) continue;
                if (!stillAuthorized()) return;
                var owner = ReadText(detail, "requestedOwner") ?? ReadText(detail, "receivingOwner");
                if (owner is null) continue;
                try
                {
                    await coordination.ExecuteCaseAsync<OperatorCaseReceipt>(new(project.Id, "reviews", view.Case.CaseId, Body(new
                    {
                        idempotencyKey = "owner-reminder:" + target,
                        expectedRevision = view.Case.Revision,
                        kind = "annotation",
                        detail = new
                        {
                            targetRevision = target,
                            annotationType = "owner-reminder",
                            text = $"Reminder for {owner}. {ReadText(detail, "reason")}",
                        },
                    })), project.WorkspaceId, scope.Actor, ct);
                    break;
                }
                catch (OperatorCaseException error) when (error.Status is 409 or 410)
                {
                    // A concurrent revision or retention decision wins. Recheck the durable case on the next pass.
                    break;
                }
            }
        }
    }

    private static bool MayRemindForSnapshot(OperatorCaseRevision entry, TeamMemberActivationV1 activation)
        => entry.EvidenceReferences.Any(reference => reference.StartsWith("fleet-fact:", StringComparison.Ordinal)) &&
           entry.Payload?.TryGetProperty("snapshot", out var snapshot) == true &&
           snapshot.TryGetProperty("facts", out var facts) && facts.TryGetProperty("host", out var host) &&
           (host.ValueKind == JsonValueKind.Null || host.ValueKind == JsonValueKind.String &&
               TeamMemberGroundsPolicy.AllowsHost(activation, host.GetString()!));

    private static string? ReadText(JsonElement detail, string property)
        => detail.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;

    private static JsonElement Body(object body) => JsonSerializer.SerializeToElement(body, Json);

    private static OperatorCaseRevision[] ActiveRevisions(OperatorCaseView? view)
    {
        if (view is null) return [];
        var superseded = view.Revisions.Select(revision => revision.SupersedesRevision).OfType<int>().ToHashSet();
        return view.Revisions.Where(revision => !superseded.Contains(revision.Receipt.Revision)).ToArray();
    }

    private static bool Acknowledged(OperatorCaseRevision[] revisions, int advice)
        => revisions.Any(row =>
            HasAnnotation(row, advice, "acknowledgement") ||
            (row.Receipt.Kind == "action" && row.AdviceRevision == advice &&
                row.Payload?.TryGetProperty("detail", out var detail) == true &&
                detail.TryGetProperty("disposition", out var disposition) && !disposition.ValueEquals("missing")));

    private static bool HasAnnotation(OperatorCaseRevision row, int advice, string type)
        => row.Receipt.Kind == "annotation" && row.Payload?.TryGetProperty("detail", out var detail) == true &&
           detail.TryGetProperty("targetRevision", out var target) && target.TryGetInt32(out var revision) &&
           revision == advice && detail.TryGetProperty("annotationType", out var annotation) && annotation.ValueEquals(type);
}
