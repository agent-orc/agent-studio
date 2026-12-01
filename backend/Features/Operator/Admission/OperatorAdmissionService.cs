using System.Text.Json;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.Pipeline;
using AgentStudio.Runner;
using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.TaskServer;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Operator;

internal sealed class OperatorAdmissionService(OperatorAdmissionJournal journal, OperatorAdmissionCases cases,
    OperatorFamilyAuthority authority, OperatorFamilyEffects effects, AiOperatorDecisionGateway gateway,
    OperatorCoordinationStore coordination, TaskScannerService scanner, ProjectRegistry projects, BatchIsolationGuard isolation,
    ActiveBatchMemberGuard batchMembers, TimeProvider clock, CapacityTrialAdapter? capacity = null)
{
    private static readonly TimeSpan PermitLifetime = TimeSpan.FromMinutes(10);

    internal async Task<OperatorPreviewReceipt> PreviewAsync(OperatorFamilyScope scope, string familyId,
        OperatorPreviewRequest request, OperatorRequestActor actor, CancellationToken ct)
    {
        if (request.RequestId == Guid.Empty || request.CaseId == Guid.Empty ||
            request.CaseRevision < 1 || request.AdviceRevision < 2 || !OperatorFamilyCatalog.Identity(familyId))
            throw new OperatorAdmissionException(400, "invalid-admission-request");
        OperatorPreviewReceipt? Prior(OperatorAdmissionState state)
        {
            var prior = state.Previews.Find(row => row.Scope == scope && row.Actor == actor &&
                row.RequestId == request.RequestId);
            if (prior is not null && (prior.Request != request || prior.Family != familyId))
                throw new OperatorAdmissionException(409, "request-id-conflict");
            return prior;
        }

        var previous = journal.Read(Prior);
        if (previous is not null) return previous;
        var family = OperatorFamilyCatalog.Find(familyId);
        var handler = family is null ? null : effects.Find(family);
        var view = family is null ? null : await ReadCaseAsync(scope, request.CaseId, ct);
        var exact = view is not null && view.Case.Revision == request.CaseRevision && !view.Case.DetailExpired
            && (family?.Delegable != true && family?.Id != OperatorFamilyCatalog.Capacity || view.Case.Provenance == "prospective");
        var args = !exact || family is null ? null : OperatorAdmissionCases.Arguments(view!, request.AdviceRevision, family);
        var generation = view is null ? null : OperatorAdmissionCases.Generation(view);
        var factDigest = view?.Revisions.FirstOrDefault()?.FactDigest;
        var normalized = JsonSerializer.SerializeToElement(args, OperatorAdmissionJournal.Json);
        if (args is not null && family?.NeedsHost == true)
        {
            var host = normalized.GetProperty("host").GetString()!;
            if (actor.PrincipalId is not null && !authority.CanRequestHost(scope, host))
                throw new OperatorAdmissionException(403, "host-outside-persona-scope");
            if ((family.Delegable || family.Id == OperatorFamilyCatalog.Capacity) && OperatorAdmissionCases.Host(view!) != host) args = null;
        }
        var evidence = args is CapacityTrialPlan plan && capacity is not null
            ? new TargetEvidence(capacity.Preview(scope, plan), null, false, true, true)
            : handler is null || args is null ? null : await ReadAsync(handler, scope, normalized, ct);

        return journal.Update(state =>
        {
            if (Prior(state) is { } replay) return replay;
            var now = clock.GetUtcNow();
            var issued = state.Current(scope, familyId)?.Authorization;
            var permit = family is null || args is null || generation is null || factDigest is null ? null
                : MakePermit(family, scope, request, actor, generation, factDigest, normalized, evidence, issued, now);
            var decision = Decide(state, family, handler, permit, evidence, exact,
                permit?.Frozen?.Revision, undo: false, now, view is null ? OperatorQueueWait.Unknown : OperatorAdmissionCases.QueueWait(view));
            var receipt = new OperatorPreviewReceipt(request.RequestId, scope, familyId, request, actor, decision, permit, now);
            state.Previews.Add(receipt);
            return receipt;
        });
    }

    private static OperatorAdmissionPermit MakePermit(OperatorFamilyDefinition family, OperatorFamilyScope scope,
        OperatorPreviewRequest request, OperatorRequestActor actor, string generation, string factDigest,
        JsonElement normalized, TargetEvidence? evidence, OperatorFamilyAuthorization? issued, DateTimeOffset now)
    {
        var expires = issued is not null && issued.ExpiresAt < now + PermitLifetime
            ? issued.ExpiresAt : now + PermitLifetime;
        var permit = new OperatorAdmissionPermit(Guid.NewGuid(), family.Id, scope, family.OperationId,
            family.Operation.Tier, request.CaseId, request.CaseRevision, request.AdviceRevision, factDigest, generation,
            normalized, actor, evidence?.Facts, evidence?.Attention, 1, expires, issued?.Id, issued?.Owner,
            issued?.Review.Revision, issued?.Grant, evidence?.Facts.Compensation ?? "human-owned", "");
        return permit with { ApprovalDigest = OperatorAdmissionJournal.Digest(permit) };
    }

    internal async Task<OperatorEffectReceipt> ApplyAsync(OperatorFamilyScope scope, string familyId,
        Guid permitId, bool undo, string requestedBy, CancellationToken ct)
    {
        var preview = journal.Read(state => state.Previews.Find(row =>
            row.Scope == scope && row.Family == familyId && row.Permit?.Id == permitId));
        if (preview?.Permit is not { } permit)
            throw new OperatorAdmissionException(404, "permit-not-in-scope");
        if (permit.ApprovalDigest != OperatorAdmissionJournal.Digest(permit with { ApprovalDigest = "" }))
            throw new InvalidDataException("The operator admission permit digest does not match.");
        if (preview.Decision.Outcome != OperatorAdmissionOutcome.WouldApply)
            return new("refused", preview.Decision.Reason);

        var family = OperatorFamilyCatalog.Find(familyId);
        var handler = family is null ? null : effects.Find(family);
        using var lease = journal.TryEffect(scope.Workspace, permitId);
        if (lease is null) return new("pending", "effect-in-progress");

        var key = $"operator-admission:{permit.Id:N}:{(undo ? "undo" : "apply")}";
        var (intent, original) = journal.Read(state => (
            state.Effects.Find(row => row.Command.WriteKey == key),
            undo ? state.Effects.Find(row => row.Command.Permit.Id == permitId && !row.Command.Undo)?.Receipt : null));
        if (intent?.Receipt is { } prior) return prior;
        if (handler is null) return intent is not null
            ? new("pending", "reconciliation-handler-unavailable", key)
            : new("refused", "operation-handler-unavailable", key);

        // An earlier request might have changed the target, timed out, or
        // lost its authority. Settle the old write key before testing replay.
        if (intent is not null)
        {
            var reconciled = await handler.ReconcileAsync(intent.Command, ct);
            if (reconciled.Status != OperatorKeyedStatus.NotApplied)
                return Settle(intent, reconciled);
        }

        var expected = undo ? original?.Platform?.After : permit.Frozen?.Revision;
        if (undo && (expected is null || permit.Compensation == "none"))
            return new("refused", "compensation-unavailable", key);

        var (exact, evidence) = await ReadCurrentAsync(ct);
        var next = journal.Update(state =>
        {
            var decision = Decide(state, family, handler, permit, evidence, exact, expected, undo, clock.GetUtcNow());
            if (decision.Outcome != OperatorAdmissionOutcome.WouldApply)
            {
                var refusal = new OperatorEffectReceipt("refused", decision.Reason, key);
                if (intent is null) return (null, refusal);
                Replace(state, intent, refusal);
                return (null, refusal);
            }

            if (intent is not null) return (intent, (OperatorEffectReceipt?)null);
            var command = new OperatorKeyedCommand(key, permit, evidence!.Facts, undo, original?.Platform?.Receipt, requestedBy);
            var prepared = new OperatorEffectIntent(command, clock.GetUtcNow());
            state.Effects.Add(prepared);
            return (prepared, (OperatorEffectReceipt?)null);
        });
        if (next.Item1 is not { } ready) return next.Item2!;

        return Settle(ready, await handler.ApplyAsync(ready.Command, CommitAsync, ct));

        async Task<(bool CaseMatches, TargetEvidence? Target)> ReadCurrentAsync(CancellationToken cancellationToken)
        {
            // Read the target first so the case read is the latest evidence
            // the decision uses.
            var target = await ReadAsync(handler, scope, permit.Arguments, cancellationToken);
            return (await CaseMatchesAsync(cancellationToken), target);
        }

        async Task<bool> CaseMatchesAsync(CancellationToken cancellationToken)
        {
            var view = await ReadCaseAsync(scope, permit.CaseId, cancellationToken);
            return view is not null && !view.Case.DetailExpired && view.Case.Provenance == "prospective"
                && view.Case.Revision == permit.CaseRevision &&
                view.Revisions.FirstOrDefault()?.FactDigest == permit.FactDigest;
        }

        async Task<OperatorKeyedResult> CommitAsync(
            Func<OperatorEffectAdmit, CancellationToken, Task<OperatorKeyedResult>> write, CancellationToken cancellationToken)
        {
            // The journal lock fences family controls; the authority fence
            // keeps grant, persona and kill changes out until the receiver
            // has committed, and the receiver fences its own target. Neither
            // fence covers the case store or the clock, so the receiver's
            // admit check reads the case again and tests expiry right before
            // its mutation. It must not read IAM state: an authority change
            // waiting on the fence may hold the security store.
            return await journal.CommitEffectAsync(async state =>
            {
                var current = await ReadCurrentAsync(cancellationToken);
                return await authority.CommitAsync(() => Refuse(state, current),
                    () => write(async admitCancellation =>
                    {
                        var matches = await CaseMatchesAsync(admitCancellation);
                        if (permit.ExpiresAt <= clock.GetUtcNow()) return "permit-expired";
                        return matches ? null : "case-revision-changed";
                    }, cancellationToken),
                    new OperatorKeyedResult(OperatorKeyedStatus.NotApplied, Refusal: "authority-changed"), cancellationToken);
            });
        }

        OperatorKeyedResult? Refuse(OperatorAdmissionState state, (bool CaseMatches, TargetEvidence? Target) current)
        {
            ct.ThrowIfCancellationRequested();
            var decision = Decide(state, family, handler, permit, current.Target, current.CaseMatches, expected, undo,
                clock.GetUtcNow());
            return decision.Outcome == OperatorAdmissionOutcome.WouldApply ? null
                : new OperatorKeyedResult(OperatorKeyedStatus.NotApplied, Refusal: decision.Reason);
        }
    }

    private OperatorEffectReceipt Settle(OperatorEffectIntent intent, OperatorKeyedResult result)
    {
        var key = intent.Command.WriteKey;
        if (result.Status == OperatorKeyedStatus.NotApplied)
        {
            var reason = OperatorFamilyCatalog.Identity(result.Refusal) ? result.Refusal! : "platform-write-refused";
            var rejected = new OperatorEffectReceipt("refused", reason, key);
            return journal.Update(state => Replace(state, intent, rejected));
        }
        if (result.Status != OperatorKeyedStatus.Applied || !OperatorFamilyCatalog.Identity(result.Receipt)
            || result.AppliedAt is not { } at || at < intent.RecordedAt || at > clock.GetUtcNow())
            return new("pending", "outcome-unknown", key);

        var receipt = new OperatorEffectReceipt("applied", intent.Command.Undo ? "compensated" : "applied", key, result);
        return journal.Update(state => Replace(state, intent, receipt));
    }

    private static OperatorEffectReceipt Replace(OperatorAdmissionState state, OperatorEffectIntent intent,
        OperatorEffectReceipt receipt)
    {
        var index = state.Effects.FindIndex(row => row.Command.WriteKey == intent.Command.WriteKey);
        state.Effects[index] = state.Effects[index] with { Receipt = receipt };
        return receipt;
    }

    private OperatorAdmissionDecision Decide(OperatorAdmissionState state, OperatorFamilyDefinition? family,
        IOperatorFamilyEffect? handler, OperatorAdmissionPermit? permit, TargetEvidence? current, bool caseMatches,
        OperatorTargetRevision? expected, bool undo, DateTimeOffset now, OperatorQueueWait queueWait = OperatorQueueWait.Unknown)
    {
        var frozen = permit?.Frozen;
        var issued = permit is null ? null : state.Current(permit.Scope, permit.Family)?.Authorization;
        var familyCurrent = issued is not null && permit?.Authorization == issued.Id && issued.ExpiresAt > now
            && (current is not null && (family?.NeedsHost == true ? current.Facts.Host == issued.Host : issued.Host is null))
            && (permit!.Actor.PrincipalId is null || permit.Actor.PrincipalId == issued.Principal);
        var grant = familyCurrent ? authority.CurrentGrant(issued!.Scope, family!, issued.Host, issued.Grant, issued.Owner) : null;
        var keyEffects = state.Effects.Where(row => permit is not null &&
            !(row.Command.Permit.Id == permit.Id && row.Command.Undo == undo)).ToArray();
        var busy = keyEffects.Any(row => row.Receipt is null && Overlaps(row.Command, permit!, current));
        var repeated = keyEffects.Any(row => row.Receipt?.Status != "refused" && permit is not null &&
            row.Command.Permit.CaseId == permit.CaseId &&
            row.Command.Expected.Revision.FactsRevision == expected?.FactsRevision);
        var reserved = permit is null ? 0 : keyEffects.Count(row =>
            row.Command.Permit.Scope.Workspace == permit.Scope.Workspace && (row.Receipt is null ||
                row.Receipt.Platform?.AppliedAt?.UtcDateTime.Date >= now.UtcDateTime.Date));

        var fits = current is { Available: true } && frozen is not null && permit is not null;
        return gateway.AdmitOperatorRequest(new(
            Mapped: family is not null && (!caseMatches || permit is not null),
            Restart: family?.Id == OperatorFamilyCatalog.Restart,
            HumanRequired: family is { Delegable: false } || family?.Operation.Tier == OperatorTier.T2,
            HandlerAvailable: handler is not null,
            CaseMatches: caseMatches,
            FactsAvailable: fits,
            RevisionsMatch: fits && current!.Facts.Revision == expected &&
                current.Facts.Revision.Generation == permit!.TargetGeneration &&
                current.Facts.Card == frozen!.Card && current.Facts.Host == frozen.Host &&
                current.ArgumentsMatch && current.Facts.Compensation == permit.Compensation,
            LeaseCurrent: fits && current!.Facts.LeaseCurrent && current.Facts.Lease == frozen!.Lease,
            AttentionCurrent: fits && current!.Attention == permit!.Attention &&
                (current.Facts.Card is null || current.Attention?.Holder == permit.Actor.Id),
            BatchIsolating: current?.BatchIsolating == true,
            QueueWait: queueWait,
            RecoveryOwned: current?.Facts.RecoveryOwned == true,
            WithinPlatformBound: fits && current!.Facts.Remaining >= permit!.Bound && permit.Bound == 1,
            FamilyCurrent: familyCurrent,
            GrantCurrent: grant is not null,
            Expired: permit?.ExpiresAt <= now,
            TargetBusy: busy,
            CaseAlreadyActed: repeated,
            EffectsReservedToday: reserved,
            PlatformRefusal: family?.Id == OperatorFamilyCatalog.Capacity && permit is not null
                ? current?.Facts.Capacity?.Observed.Refusal ?? (current is null ? "current-evidence-unavailable" : null)
                : null));
    }

    private static bool Overlaps(OperatorKeyedCommand command, OperatorAdmissionPermit permit, TargetEvidence? other)
        => other is not null &&
            (command.Expected.Host is not null && command.Expected.Host == other.Facts.Host ||
             command.Expected.Card is not null && command.Expected.Card == other.Facts.Card &&
             command.Permit.Scope.Project == permit.Scope.Project);

    private async Task<TargetEvidence?> ReadAsync(IOperatorFamilyEffect handler, OperatorFamilyScope scope,
        JsonElement arguments, CancellationToken ct)
    {
        var facts = await handler.ReadAsync(scope, arguments, ct);
        if (facts is null) return null;
        var card = facts.Card is null ? null : scanner.ScanAllJobs().FirstOrDefault(candidate =>
            candidate.TaskKey == facts.Card && projects.FindByIdOrDisplayName(candidate.ProjectName)?.Id == scope.Project);
        var attention = card is null ? null : coordination.Current(card.TaskKey);
        var isolating = card is not null && (isolation.Find(card) is not null || batchMembers.Find(card, TaskStates.Ready) is not null);
        var available = (facts.Card is null || card is not null) &&
            OperatorFamilyCatalog.Identity(facts.Revision.Generation) && OperatorFamilyCatalog.Identity(facts.Revision.Revision) &&
            OperatorFamilyCatalog.Identity(facts.Revision.FactsRevision) && OperatorFamilyCatalog.Identity(facts.Lease) &&
            OperatorFamilyCatalog.Identity(facts.Compensation) &&
            (facts.Host is null || OperatorFamilyCatalog.Identity(facts.Host));
        var match = handler.Family switch
        {
            OperatorFamilyCatalog.Continuation => facts.Card is not null && arguments.GetProperty("card").ValueEquals(facts.Card),
            OperatorFamilyCatalog.ArtifactRetry => facts.Host is not null && arguments.GetProperty("host").ValueEquals(facts.Host),
            _ => false,
        };
        return new(facts, attention, isolating, available, match);
    }

    private async Task<OperatorCaseView?> ReadCaseAsync(OperatorFamilyScope scope, Guid id, CancellationToken ct)
    {
        try { return await cases.ReadAsync(scope, id, ct); }
        catch (OperatorCaseException error) when (error.Status is 404 or 410) { return null; }
    }

    private sealed record TargetEvidence(OperatorEffectFacts Facts, CardAttentionLease? Attention, bool BatchIsolating,
        bool Available, bool ArgumentsMatch);
}
