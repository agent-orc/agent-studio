using AgentStudio.Cli;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.Runner;
using AgentStudio.Shared;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Operator;

/// <summary>Human confirmation at the quota policy authority, with OP-06 exact-evidence and keyed-write fences.</summary>
internal sealed class QuotaChangeAdapter(IQuotaChangePolicyStore store, IQuotaChangeEvidence evidence,
    ModelSelectionLedger ledger, TimeProvider clock)
{
    internal const string Reserve = "reserve";
    internal const string Cap = "cap";
    internal const string PaceTarget = "pace-target";
    private const string RestoreAuthority = "installation-owner";

    internal QuotaChangeRecord Preview(QuotaChangeInput input, string actor)
    {
        var reason = Reason(input.RequestId, input.Reason);
        var identity = ValidateWindow(input.Window);
        var deadline = input.Deadline.ToUniversalTime();
        var requested = input.Field switch
        {
            Reserve when input.Points is >= 0 and <= 50 && input.UseBy is null => new QuotaSetting(input.Points),
            Cap when input.Points is >= 1 and <= 100 && input.UseBy is null => new QuotaSetting(input.Points),
            PaceTarget when input.Points is null && input.UseBy is { } useBy
                && useBy <= deadline => new QuotaSetting(null, new("useBy", useBy.ToUniversalTime())),
            Reserve or Cap or PaceTarget => throw Error(400, "invalid-quota-setting"),
            _ => throw Error(400, "unsupported-quota-field"),
        };
        if (input.Field == PaceTarget && SelectionQuotaMath.InferWindowLength(identity.Window) is null)
            throw Error(400, "unsupported-pace-window");
        if (input.PlannedStarts < 0 || deadline > identity.ResetAt)
            throw Error(400, "invalid-quota-plan");

        return evidence.WithReport(report => store.Transact<QuotaChangeRecord>(policy =>
        {
            if (Find(policy, input.RequestId) is { } prior)
            {
                var plan = prior.Plan;
                if (plan.Restores is not null || !SameWindow(plan.Window, identity) || plan.Field != input.Field
                    || plan.Requested != requested || plan.Deadline != deadline || plan.Reason != reason
                    || plan.RequestedBy != actor || plan.PlannedStarts != input.PlannedStarts)
                    throw Error(409, "request-id-conflict");
                return (null, prior);
            }

            var now = clock.GetUtcNow();
            var before = ReadWindow(report, identity, input.Field, now);
            if (deadline <= now || requested.Pace?.UseBy <= now)
                throw Error(409, "quota-deadline-passed");
            RequireReading(before);
            if (ActiveOverlap(policy, input.Field, identity, now, null))
                throw Error(409, "overlapping-quota-change-active");

            var record = Freeze(policy, input.RequestId, null, input.Field, identity, deadline, reason, actor,
                requested, input.PlannedStarts, now, RequireReading(before),
                new(deadline, identity.ResetAt, RestoreAuthority));
            return (Add(policy, record), record);
        }));
    }

    /// <summary>
    /// Prepares the restore of an applied change. <paramref name="early"/> allows it before the change's
    /// deadline, for a system actor that undoes its own change (AGT-5246 round undo).
    /// </summary>
    internal QuotaChangeReceipt PreviewRestore(Guid id, QuotaRestoreInput input, string actor, bool early = false)
    {
        var reason = Reason(input.RequestId, input.Reason);
        var record = evidence.WithReport(report => store.Transact<QuotaChangeRecord?>(policy =>
        {
            if (Find(policy, input.RequestId) is { } prior)
            {
                if (prior.Plan.Restores != id || prior.Plan.Reason != reason || prior.Plan.RequestedBy != actor)
                    throw Error(409, "request-id-conflict");
                return (null, prior);
            }

            var original = Require(policy, id);
            var now = clock.GetUtcNow();
            var plan = original.Plan;
            if (original.Applied is null || plan.Restores is not null)
                throw Error(409, "quota-change-not-restorable");
            if (RestoredBy(policy, id) is not null) return (null, null);
            if (!early && now < plan.Deadline) throw Error(409, "quota-restore-not-due");
            var reading = ReadWindow(report, plan.Window, plan.Field, now);
            if (RestoreRefusal(policy, original, reading) is not null) return (null, null);

            var restore = Freeze(policy, input.RequestId, id, plan.Field, plan.Window, plan.Window.ResetAt, reason,
                actor, plan.Baseline, null, now, RequireReading(reading), null);
            return (Add(policy, restore), restore);
        }));
        return Read(record?.Plan.Id ?? id);
    }

    internal QuotaChangeReceipt Acknowledge(Guid id, QuotaChangeAcknowledgement acknowledgement, string actor)
    {
        var refusal = evidence.WithReport(report => store.Transact<string?>(policy =>
        {
            var record = Require(policy, id);
            var plan = record.Plan;
            var digestMatches = acknowledgement.ApprovalDigest == record.ApprovalDigest
                && record.ApprovalDigest == OperatorAdmissionJournal.Digest(plan);
            if (!digestMatches) throw Error(409, "exact-acknowledgement-required");
            if (record.Applied is not null) return (null, null);
            if (record.Refusal is { } prior) return (null, prior.Reason);

            var now = clock.GetUtcNow();
            var reading = ReadWindow(report, plan.Window, plan.Field, now);
            var check = AiOperatorDecisionGateway.ConfirmExactOperatorChange(new(
                RevisionMatches: policy.Revision == plan.PolicyRevision,
                WindowMatches: !reading.WindowChanged,
                EvidenceCurrent: reading.Evidence is not null,
                EvidenceMatches: reading.Evidence == plan.Evidence,
                Expired: now >= plan.ExpiresAt || (plan.Restores is null && plan.Requested.Pace?.UseBy <= now),
                OverlapsActiveChange: ActiveOverlap(policy, plan.Field, plan.Window, now, plan.Restores)));
            if (check is not null)
                return (Replace(policy, record with { Refusal = new(check, now) }), check);

            var revision = checked(policy.Revision + 1);
            var updated = Set(policy, plan.Field, plan.Window, plan.Requested) with { Revision = revision };
            return (Replace(updated, record with { Applied = new(actor, now, revision) }), null);
        }));
        if (refusal is null) return Read(id);

        var current = Require(store.Get(), id);
        if (current.Plan.Restores is { } original) return Read(original);
        throw Error(409, refusal);
    }

    internal QuotaChangeReceipt Read(Guid id) => evidence.WithReport(report =>
    {
        var policy = store.Get();
        return Receipt(policy, Require(policy, id), report, clock.GetUtcNow());
    });

    internal IReadOnlyList<QuotaRestoreRequest> RestoreRequests() => evidence.WithReport(report =>
    {
        var policy = store.Get();
        var now = clock.GetUtcNow();
        return policy.QuotaChanges.Select(record => PendingRestore(policy, record, report, now))
            .OfType<QuotaRestoreRequest>().ToArray();
    });

    private QuotaChangeReceipt Receipt(ModelSelectionPolicy policy, QuotaChangeRecord record, QuotaReport report, DateTimeOffset now)
    {
        var plan = record.Plan;
        var through = record.Applied is null ? (DateTimeOffset?)null : Earlier(now, plan.Deadline);
        var starts = through is { } end
            ? ledger.ObservedQuotaStarts(plan.Window.Provider, plan.Window.SubscriptionKey, record.Applied!.At, end)
            : (int?)null;
        var original = plan.Restores is { } id ? Require(policy, id) : record;
        return new(record, plan.PlannedStarts, starts, through, PendingRestore(policy, original, report, now),
            RestoredBy(policy, original.Plan.Id));
    }

    private static QuotaRestoreRequest? PendingRestore(ModelSelectionPolicy policy, QuotaChangeRecord original,
        QuotaReport report, DateTimeOffset now)
    {
        var plan = original.Plan;
        if (original.Applied is null || plan.RestoreCondition is not { } condition || now < condition.DueAt
            || RestoredBy(policy, plan.Id) is not null || ResetRestored(plan, now)) return null;
        var reading = ReadWindow(report, plan.Window, plan.Field, now);
        var latestRefusal = policy.QuotaChanges.Where(row => row.Plan.Restores == plan.Id && row.Refusal is not null)
            .MaxBy(row => row.Refusal!.At)?.Refusal;
        var refusal = RestoreRefusal(policy, original, reading) ?? latestRefusal?.Reason ?? "quota-restore-confirmation-required";
        return new($"quota-restore:{plan.Id:N}", plan.Id, condition.Authority, refusal, condition.DueAt, condition.BeforeReset);
    }

    // A subscription-window cap applies only to its approved reset. When it replaced no configured
    // cap, that reset already restored the baseline and leaves nothing to confirm (AGT-5244 tail allowance).
    private static bool ResetRestored(QuotaChangePlan plan, DateTimeOffset now) =>
        plan.Field == Cap && plan.Restores is null && plan.Window.SubscriptionKey is not null
        && plan.Baseline.Points is null && now >= plan.Window.ResetAt;

    private static string? RestoreRefusal(ModelSelectionPolicy policy, QuotaChangeRecord original, WindowReading reading) =>
        AiOperatorDecisionGateway.ConfirmExactOperatorChange(new(
            RevisionMatches: StillApplied(policy, original),
            WindowMatches: !reading.WindowChanged,
            EvidenceCurrent: reading.Evidence is not null,
            EvidenceMatches: true,
            Expired: false,
            OverlapsActiveChange: false));

    private static QuotaChangeRecord Freeze(ModelSelectionPolicy policy, Guid id, Guid? restores, string field,
        QuotaWindowIdentity identity, DateTimeOffset deadline, string reason, string actor, QuotaSetting requested,
        int? plannedStarts, DateTimeOffset now, WindowReading reading, QuotaRestoreCondition? restore)
    {
        var baseline = Current(policy, field, identity);
        var affected = Set(policy, field, identity, requested);
        var plan = new QuotaChangePlan(id, restores, field, field switch
        {
            Reserve => "installation",
            Cap when identity.SubscriptionKey is not null => "subscription-window",
            _ => "provider-window",
        }, identity, deadline, reason, actor, policy.Revision, baseline, requested, reading.Evidence!,
            Effect(policy, identity, reading.Window!, now), Effect(affected, identity, reading.Window!, now), plannedStarts,
            Earlier(deadline, now + OperatorAdmissionPolicy.PermitLifetime), restore);
        return new(plan, OperatorAdmissionJournal.Digest(plan));
    }

    private static QuotaSetting Current(ModelSelectionPolicy policy, string field, QuotaWindowIdentity identity) => field switch
    {
        Reserve => new QuotaSetting(policy.ShortStepReservePoints),
        Cap => new QuotaSetting(policy.ConfiguredCap(identity.Provider, identity.Window, identity.SubscriptionKey, identity.ResetAt)),
        _ => new QuotaSetting(null, policy.WindowPaces.FirstOrDefault(entry =>
            entry.Matches(identity.Provider, identity.Window))?.Pace),
    };

    // Restoring is safe while the changed setting still holds the approved value; edits to
    // unrelated settings advance the shared revision but neither end the change nor block its restore.
    private static bool StillApplied(ModelSelectionPolicy policy, QuotaChangeRecord record) =>
        record.Applied is not null && Current(policy, record.Plan.Field, record.Plan.Window) == record.Plan.Requested;

    private static ModelSelectionPolicy Set(ModelSelectionPolicy policy, string field, QuotaWindowIdentity window,
        QuotaSetting value) => field switch
    {
        Reserve => policy with { ShortStepReservePoints = value.Points!.Value },
        Cap => ModelSelectionPolicyStore.WithCap(policy, window.Provider, window.Window, window.SubscriptionKey, value.Points,
            window.SubscriptionKey is null ? null : window.ResetAt),
        PaceTarget => ModelSelectionPolicyStore.WithPace(policy, window.Provider, window.Window, value.Pace),
        _ => throw Error(400, "unsupported-quota-field"),
    };

    private static QuotaChangeEffect Effect(ModelSelectionPolicy policy, QuotaWindowIdentity identity, QuotaWindow window,
        DateTimeOffset now)
    {
        var cap = policy.CapFor(identity.Provider, identity.Window, identity.SubscriptionKey, identity.ResetAt);
        var pace = policy.PaceFor(identity.Provider, identity.Window);
        var regular = SelectionQuotaMath.EffectiveCap(cap, policy.ShortStepReservePoints);
        var projection = SelectionQuotaMath.Project(window, now.UtcDateTime, regular, pace);
        return new(policy.ShortStepReservePoints, cap, regular, pace,
            pace.Mode == "unpaced" ? regular : projection?.AllowedPct,
            window.UsedPct >= cap, window.UsedPct >= regular,
            pace.Mode == "unpaced" ? false : projection?.BreachesBeforeReset, projection?.FreeAt, projection?.AssumedStartAt);
    }

    private static WindowReading ReadWindow(QuotaReport report, QuotaWindowIdentity identity, string field, DateTimeOffset now)
    {
        if (now >= identity.ResetAt) return new(WindowChanged: true);
        var provider = report.Snapshots.Where(row => OperatorPressureProjection.Same(row.CliType, identity.Provider)).ToArray();
        // AGT-4248 sets a provider-wide pace for the label. A single account
        // observation cannot justify an experiment that affects other accounts.
        if (field == PaceTarget && provider.Any(row => row.SubscriptionKey != identity.SubscriptionKey))
            return new();
        var snapshot = provider.Where(row => row.SubscriptionKey == identity.SubscriptionKey)
            .MaxBy(row => row.ProbeFailedAt ?? row.FetchedAt);
        if (snapshot is null || OperatorPressureProjection.SnapshotState(snapshot, report, now.UtcDateTime) != "fresh")
            return new();
        var windows = snapshot.Windows.Where(row => OperatorPressureProjection.Same(row.Label, identity.Window)).ToArray();
        if (windows.Length != 1 || windows[0] is not { ResetAt: { } reset, UsedPct: { } used } window
            || !double.IsFinite(used) || used is < 0 or > 100 || !string.IsNullOrWhiteSpace(window.ProjectionSuspiciousReason))
            return new();
        if (reset != identity.ResetAt.UtcDateTime) return new(WindowChanged: true);
        return new(window, new(snapshot.FetchedAt, snapshot.Source, used, window.ObservedStartAt));
    }

    private static WindowReading RequireReading(WindowReading reading) => reading.Evidence is null
        ? throw Error(409, reading.WindowChanged ? "quota-window-changed" : "fresh-quota-evidence-required")
        : reading;

    // A change stays effective until its restore is applied; its deadline only makes the restore due.
    // A subscription-window cap stops affecting admission once its approved window has reset.
    // A change whose restore can never pass (window reset or its setting was edited away) stops fencing:
    // PendingRestore keeps raising its named restore request for the restore authority instead.
    private static bool ActiveOverlap(ModelSelectionPolicy policy, string field, QuotaWindowIdentity identity,
        DateTimeOffset now, Guid? restoring) =>
        policy.QuotaChanges.Any(record => record.Applied is not null && record.Plan.Restores is null
            && record.Plan.Id != restoring && RestoredBy(policy, record.Plan.Id) is null
            && !(record.Plan.Field == Cap && record.Plan.Window.SubscriptionKey is not null && now >= record.Plan.Window.ResetAt)
            && !RestoreImpossible(policy, record, now)
            && (field == Reserve || record.Plan.Field == Reserve
                || (OperatorPressureProjection.Same(record.Plan.Window.Provider, identity.Provider)
                    && OperatorPressureProjection.Same(record.Plan.Window.Window, identity.Window)
                    && (field == PaceTarget || record.Plan.Field == PaceTarget
                        || record.Plan.Window.SubscriptionKey == identity.SubscriptionKey))));

    private static bool RestoreImpossible(ModelSelectionPolicy policy, QuotaChangeRecord record, DateTimeOffset now) =>
        now >= record.Plan.Window.ResetAt || !StillApplied(policy, record);

    private static QuotaWindowIdentity ValidateWindow(QuotaWindowIdentity? window)
    {
        if (window is null || !CliTypes.IsValid(window.Provider)
            || string.IsNullOrWhiteSpace(window.Window) || window.Window.Length > 100 || window.ResetAt == default
            || (window.SubscriptionKey is { } key && (!HostQuotaCoordinator.Valid(window.Provider.ToLowerInvariant(), key)
                || key == ProviderAccountDigest.Create(window.Provider.ToLowerInvariant(), null))))
            throw Error(400, "invalid-quota-window");
        return window with { Provider = window.Provider.ToLowerInvariant(), Window = window.Window.Trim(),
            ResetAt = window.ResetAt.ToUniversalTime() };
    }

    private static bool SameWindow(QuotaWindowIdentity left, QuotaWindowIdentity right) =>
        OperatorPressureProjection.Same(left.Provider, right.Provider) && OperatorPressureProjection.Same(left.Window, right.Window)
        && left.SubscriptionKey == right.SubscriptionKey && left.ResetAt == right.ResetAt;

    private static string Reason(Guid id, string? reason) =>
        id == Guid.Empty || string.IsNullOrWhiteSpace(reason) || reason.Length > 500
            ? throw Error(400, "invalid-quota-request")
            : OperatorCoordinationStore.Redact(reason.Trim());

    private static ModelSelectionPolicy Add(ModelSelectionPolicy policy, QuotaChangeRecord record) =>
        policy with { QuotaChanges = [.. policy.QuotaChanges, record] };

    private static ModelSelectionPolicy Replace(ModelSelectionPolicy policy, QuotaChangeRecord record) =>
        policy with { QuotaChanges = policy.QuotaChanges.Select(row => row.Plan.Id == record.Plan.Id ? record : row).ToArray() };

    private static QuotaChangeRecord? Find(ModelSelectionPolicy policy, Guid id) =>
        policy.QuotaChanges.FirstOrDefault(record => record.Plan.Id == id);

    private static QuotaChangeRecord Require(ModelSelectionPolicy policy, Guid id) =>
        Find(policy, id) ?? throw Error(404, "quota-request-not-found");

    private static Guid? RestoredBy(ModelSelectionPolicy policy, Guid id) =>
        policy.QuotaChanges.FirstOrDefault(record => record.Plan.Restores == id && record.Applied is not null)?.Plan.Id;

    private static DateTimeOffset Earlier(DateTimeOffset first, DateTimeOffset second) => first < second ? first : second;

    private static OperatorAdmissionException Error(int status, string code) => new(status, code);

    private sealed record WindowReading(QuotaWindow? Window = null, QuotaWindowEvidence? Evidence = null,
        bool WindowChanged = false);
}
