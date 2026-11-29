using System.Text.Json;
using AgentStudio.TaskServer.Contracts;
using static AgentStudio.TaskServer.OperatorCasePayload;

namespace AgentStudio.TaskServer;

internal static class OperatorCaseRules
{
    internal static OperatorCaseRevision ValidateAppend(OperatorCaseSummary summary, IReadOnlyList<OperatorCaseRevision> history,
        Append append, JsonElement payload, OperatorCaseReceipt receipt, string actor)
    {
        var active = Active(history).ToArray();
        var previous = append.SupersedesRevision is int number
            ? active.SingleOrDefault(revision => revision.Receipt.Revision == number && revision.Receipt.Kind == receipt.Kind)
                ?? throw Conflict("invalid-superseding-revision")
            : null;
        var entry = new OperatorCaseRevision(receipt, append.SupersedesRevision, actor, payload, null, null, null, null, []);
        var prospective = summary.Provenance == "prospective";

        return append.Kind switch
        {
            "advice" => ValidateAdvice(entry, append.Detail, history, prospective),
            "action" => ValidateAction(entry, append.Detail, active, history, previous, prospective),
            "outcome" => ValidateOutcome(entry, append.Detail, active, history, previous),
            "annotation" => ValidateAnnotation(entry, append.Detail, history, previous),
            "hold" => ValidateHold(entry, append.Detail, previous, summary.LegalHold),
            _ => throw Invalid("invalid-revision-kind"),
        };
    }

    private static OperatorCaseRevision ValidateAdvice(OperatorCaseRevision entry, JsonElement detail,
        IReadOnlyList<OperatorCaseRevision> history, bool prospective)
    {
        var advice = Parse<Advice>(detail);
        if (advice.Decision is not ("act" or "no-action" or "defer" or "insufficient"))
            throw Invalid("invalid-advice-decision");
        _ = RequireIdentity(advice.ReceivingOwner, "receiving-owner");
        if (prospective && history.Any(revision => revision.Receipt.Kind == "action"))
            throw Conflict("advice-must-precede-action");
        return entry with
        {
            FactDigest = history[0].FactDigest,
            AdviceDigest = Digest(detail.GetRawText()),
            ArgumentDigest = OperationDigest(advice.Decision == "act", advice.Operation, advice.Arguments),
            EvidenceReferences = References(advice.EvidenceRefs),
        };
    }

    private static OperatorCaseRevision ValidateAction(OperatorCaseRevision entry, JsonElement detail,
        OperatorCaseRevision[] active, IReadOnlyList<OperatorCaseRevision> history,
        OperatorCaseRevision? previous, bool prospective)
    {
        var action = Parse<ActualAction>(detail);
        if (action.Disposition is not ("acted" or "no-action" or "deferred" or "missing"))
            throw Invalid("invalid-action-disposition");
        var refs = References(action.ReceiptRefs);
        if (action.Disposition != "missing")
        {
            if (action.ActorKind is not ("human" or "system"))
                throw Invalid("invalid-action-actor-kind");
            _ = RequireIdentity(action.Actor, "action-actor");
            if (action.Attestation is not null) _ = RequireText(action.Attestation, "attestation");
            if (refs.Length == 0 && (action.ActorKind != "human" || action.Attestation is null))
                throw Invalid("action-receipt-or-attestation-required");
            if (action.Disposition == "deferred") _ = RequireIdentity(action.ReceivingOwner, "receiving-owner");
        }
        else if (refs.Length > 0 || action.Attestation is not null)
            throw Invalid("missing-action-cannot-have-receipt");

        var advice = previous?.AdviceRevision is int priorAdvice
            && (action.AdviceRevision is null || action.AdviceRevision == priorAdvice)
            ? history[priorAdvice - 1]
            : Resolve(active, "advice", action.AdviceRevision, null);
        var occurred = action.OccurredAtUtc;
        if (occurred > entry.Receipt.RecordedAtUtc
            || prospective && action.Disposition != "missing" && occurred is null)
            throw Invalid("invalid-action-time");
        if (prospective && occurred is not null
            && occurred <= (advice?.Receipt.RecordedAtUtc ?? active[0].Receipt.RecordedAtUtc))
            throw Conflict("action-must-follow-durable-advice");
        if (FirstKnownAction(previous, history) is { } original && occurred != original.OccurredAtUtc)
            throw Conflict("action-time-is-immutable");
        return entry with
        {
            ArgumentDigest = OperationDigest(action.Disposition == "acted", action.Operation, action.Arguments),
            AdviceRevision = advice?.Receipt.Revision,
            EvidenceReferences = refs,
        };
    }

    private static ActualAction? FirstKnownAction(OperatorCaseRevision? previous, IReadOnlyList<OperatorCaseRevision> history)
    {
        ActualAction? firstKnown = null;
        for (var ancestor = previous; ancestor is not null;
            ancestor = ancestor.SupersedesRevision is int number ? history[number - 1] : null)
        {
            var action = ReadDetail<ActualAction>(ancestor);
            if (action.Disposition != "missing") firstKnown = action;
        }
        return firstKnown;
    }

    private static OperatorCaseRevision ValidateOutcome(OperatorCaseRevision entry, JsonElement detail,
        OperatorCaseRevision[] active, IReadOnlyList<OperatorCaseRevision> history, OperatorCaseRevision? previous)
    {
        var outcome = Parse<Outcome>(detail);
        var action = Resolve(active, "action", outcome.ActionRevision, previous?.ActionRevision)
            ?? throw Conflict("outcome-requires-action");
        var actionRevision = action.Receipt.Revision;
        if (previous is not null && previous.ActionRevision != actionRevision
            || active.Any(revision => revision.Receipt.Kind == "outcome" && revision.ActionRevision == actionRevision
                && revision.Receipt.Revision != previous?.Receipt.Revision))
            throw Conflict("outcome-requires-superseding-revision");
        _ = RequireText(outcome.Summary, "outcome-summary");
        if (outcome.Assessment is not (null or "compatible" or "incomparable"))
            throw Invalid("invalid-outcome-assessment");
        var actual = ReadDetail<ActualAction>(action);
        if (outcome.ObservedAtUtc is null || outcome.ObservedAtUtc > entry.Receipt.RecordedAtUtc
            || outcome.ObservedAtUtc < actual.OccurredAtUtc)
            throw Invalid("invalid-outcome-time");

        var refs = References(outcome.EvidenceRefs);
        var advice = action.AdviceRevision is int number ? history[number - 1] : null;
        var basis = history[0].EvidenceReferences.Concat(action.EvidenceReferences)
            .Concat(advice?.EvidenceReferences ?? []);
        if (refs.Length == 0 || refs.Intersect(basis, StringComparer.Ordinal).Any())
            throw Invalid("independent-outcome-evidence-required");
        if (outcome.Assessment == "compatible"
            && (advice is null || actual.Disposition == "missing" || ArgumentsRedacted(advice, action) || Exact(advice, action)))
            throw Invalid("compatible-requires-different-advice-and-action");

        return entry with { ActionRevision = actionRevision, AdviceRevision = action.AdviceRevision, EvidenceReferences = refs };
    }

    private static OperatorCaseRevision ValidateAnnotation(OperatorCaseRevision entry, JsonElement detail,
        IReadOnlyList<OperatorCaseRevision> history, OperatorCaseRevision? previous)
    {
        var note = Parse<Annotation>(detail);
        _ = RequireText(note.Text, "annotation");
        if (note.TargetRevision is not int target || target < 1 || target > history.Count)
            throw Invalid("annotation-target-required");
        if (previous is not null && ReadDetail<Annotation>(previous).TargetRevision != target)
            throw Conflict("annotation-target-is-immutable");
        return entry;
    }

    private static OperatorCaseRevision ValidateHold(OperatorCaseRevision entry, JsonElement detail,
        OperatorCaseRevision? previous, bool held)
    {
        var hold = Parse<Hold>(detail);
        _ = RequireText(hold.Reason, "hold-reason");
        if (hold.Active is null || previous is not null) throw Invalid("invalid-legal-hold");
        if (hold.Active == held) throw Conflict("legal-hold-unchanged");
        return entry;
    }

    private static string? OperationDigest(bool acted, string? operation, JsonElement arguments)
    {
        if (!acted)
        {
            if (operation is not null || arguments.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
                throw Invalid("operation-requires-action");
            return null;
        }
        if (arguments.ValueKind != JsonValueKind.Object) throw Invalid("operation-arguments-required");
        return ArgumentDigest(RequireIdentity(operation, "operation"), arguments);
    }

    private static OperatorCaseRevision? Resolve(OperatorCaseRevision[] active, string kind, int? link, int? previous)
    {
        var candidates = active.Where(revision => revision.Receipt.Kind == kind).ToArray();
        if ((link ?? previous) is int target)
            return candidates.SingleOrDefault(revision => revision.Receipt.Revision == target)
                ?? throw Conflict($"invalid-{kind}-link");
        if (candidates.Length > 1) throw Conflict($"explicit-{kind}-link-required");
        return candidates.SingleOrDefault();
    }

    internal static T ReadDetail<T>(OperatorCaseRevision revision)
        => Parse<T>(revision.Payload!.Value.GetProperty("detail"));

    private static IEnumerable<OperatorCaseRevision> Active(IReadOnlyList<OperatorCaseRevision> history)
    {
        var superseded = history.Select(revision => revision.SupersedesRevision).OfType<int>().ToHashSet();
        return history.Where(revision => !superseded.Contains(revision.Receipt.Revision));
    }

    internal static IReadOnlyList<OperatorCaseComparison> Compare(OperatorCaseSummary summary,
        IReadOnlyList<OperatorCaseRevision> history)
    {
        if (summary.DetailExpired) return [];
        var active = Active(history).ToArray();
        var actions = active.Where(revision => revision.Receipt.Kind == "action").ToArray();
        var outcomes = active.Where(revision => revision.Receipt.Kind == "outcome")
            .ToDictionary(revision => revision.ActionRevision!.Value);
        var rows = actions.Select(action =>
        {
            var advice = action.AdviceRevision is int number ? history[number - 1] : null;
            var outcome = outcomes.GetValueOrDefault(action.Receipt.Revision);
            var classification = Classify(advice, action, outcome);
            return new OperatorCaseComparison(action.AdviceRevision, action.Receipt.Revision, outcome?.Receipt.Revision,
                classification, outcome?.Actor, outcome?.EvidenceReferences ?? [],
                summary.Provenance == "prospective" && classification is "exact" or "compatible" or "different");
        }).ToList();
        var paired = actions.Select(action => action.AdviceRevision).ToHashSet();
        rows.AddRange(active.Where(revision => revision.Receipt.Kind == "advice"
                && !paired.Contains(revision.Receipt.Revision))
            .Select(revision => Pending(revision.Receipt.Revision)));
        if (rows.Count == 0) rows.Add(Pending(null));
        return rows;
    }

    private static OperatorCaseComparison Pending(int? number) => new(number, null, null, "pending", null, [], false);

    private static string Classify(OperatorCaseRevision? advice, OperatorCaseRevision action, OperatorCaseRevision? outcome)
    {
        if (outcome is null) return "pending";
        var assessment = ReadDetail<Outcome>(outcome).Assessment;
        if (assessment == "incomparable" || ReadDetail<ActualAction>(action).Disposition == "missing") return "incomparable";
        if (advice is null) return "missed";
        if (ArgumentsRedacted(advice, action)) return "incomparable";
        if (Exact(advice, action)) return "exact";
        return assessment == "compatible" ? "compatible" : "different";
    }

    private static bool ArgumentsRedacted(OperatorCaseRevision advice, OperatorCaseRevision action)
        => IsRedacted(ReadDetail<Advice>(advice).Arguments) || IsRedacted(ReadDetail<ActualAction>(action).Arguments);

    private static bool IsRedacted(JsonElement arguments)
        => arguments.ValueKind == JsonValueKind.Object
            && arguments.GetRawText().Contains("[redacted]", StringComparison.OrdinalIgnoreCase);

    private static bool Exact(OperatorCaseRevision advice, OperatorCaseRevision action)
    {
        var proposed = ReadDetail<Advice>(advice);
        var actual = ReadDetail<ActualAction>(action);
        return proposed.Decision switch
        {
            "act" => actual.Disposition == "acted" && advice.ArgumentDigest == action.ArgumentDigest,
            "no-action" => actual.Disposition == "no-action",
            "defer" => actual.Disposition == "deferred" && proposed.ReceivingOwner == actual.ReceivingOwner,
            _ => false,
        };
    }
}
