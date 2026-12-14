using AgentStudio.Clients;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.Runner;
using AgentStudio.Security;
using AgentStudio.Shared;

namespace AgentStudio.Operator;

internal sealed class CapacityTrialAdapter(ClientIdentityStore clients, OperatorAdmissionJournal journal,
    OperatorAdmissionCases cases, OperatorFamilyAuthority authority, CapacityTrialEvidence evidence,
    AiOperatorDecisionGateway decisions, TimeProvider clock)
{
    internal OperatorEffectFacts Preview(OperatorFamilyScope scope, CapacityTrialPlan plan)
    {
        var client = clients.Find(plan.Host);
        var now = clock.GetUtcNow();
        var observed = evidence.Read(scope, plan, client, now);
        var before = client is null ? new(null, null, null, null) : CapacityTrialTargets.From(client);
        var reason = StartRefusal(plan, before, observed, now);
        if (reason is null && clients.ListPublished().SelectMany(ClientIdentityStore.UnrestoredCapacityTrials)
                .Any(trial => Conflicts(trial, scope, plan, observed)))
            reason = "capacity-trial-conflict";
        var snapshot = new CapacityTrialBaseline(before, observed with { Refusal = reason });
        var revision = OperatorAdmissionJournal.Digest(before);
        return new(new(observed.HostRevision, revision, revision), null, plan.Host,
            "settings-owner", true, 1, plan.RestoreAuthority, Capacity: snapshot);
    }

    internal async Task<CapacityTrialRecord> ApplyAsync(OperatorFamilyScope scope, Guid id,
        CapacityTrialConfirmation confirmation, HumanPrincipal owner, CancellationToken ct)
    {
        var preview = journal.Read(state => state.Previews.SingleOrDefault(row => row.Scope == scope
            && row.Family == OperatorFamilyCatalog.Capacity && row.Permit?.Id == id));
        if (preview?.Permit is not { Frozen.Capacity: { } baseline } permit ||
            preview.Decision.Outcome != OperatorAdmissionOutcome.HumanRequired)
            throw new OperatorAdmissionException(409, "capacity-trial-preview-required");
        if (confirmation.Comparison is not null || confirmation.Digest != permit.ApprovalDigest ||
            permit.ApprovalDigest != OperatorAdmissionJournal.Digest(permit with { ApprovalDigest = "" }))
            throw new OperatorAdmissionException(409, "capacity-trial-confirmation-mismatch");
        if (OperatorFamilyCatalog.Find(OperatorFamilyCatalog.Capacity)!.Normalize(permit.Arguments) is not CapacityTrialPlan plan)
            throw new OperatorAdmissionException(409, "capacity-trial-plan-invalid");

        using var lease = journal.TryEffect(scope.Workspace, id)
            ?? throw new OperatorAdmissionException(409, "effect-in-progress");
        var client = clients.Find(plan.Host);
        if (client?.CapacityTrials?.SingleOrDefault(trial => trial.Id == id && trial.Scope == scope) is { } replay)
        {
            clients.ConfirmCapacityTrialDurability(client.Id);
            return replay;
        }
        if (permit.ExpiresAt <= clock.GetUtcNow())
            throw new OperatorAdmissionException(409, "permit-expired");

        await RequireCurrentCaseAsync();
        authority.ConfirmCapacityTrial(owner);
        return await CommitAsync(owner, async () =>
        {
            await RequireCurrentCaseAsync();
            return Start(scope, id, plan, baseline, permit.ApprovalDigest, permit.ExpiresAt, owner.User.Id);
        }, ct);

        async Task RequireCurrentCaseAsync()
        {
            var current = await cases.ReadAsync(scope, permit.CaseId, ct);
            if (current.Case.DetailExpired || current.Case.Provenance != "prospective" ||
                current.Case.Revision != permit.CaseRevision || current.Revisions.FirstOrDefault()?.FactDigest != permit.FactDigest)
                throw new OperatorAdmissionException(409, "case-revision-changed");
        }
    }

    private CapacityTrialRecord Start(OperatorFamilyScope scope, Guid id, CapacityTrialPlan plan,
        CapacityTrialBaseline baseline, string digest, DateTimeOffset expiresAt, string owner)
    {
        return clients.UpdateCapacityTrial(plan.Host, (client, trials) =>
        {
            var now = clock.GetUtcNow();
            var before = CapacityTrialTargets.From(client);
            if (now >= expiresAt)
                throw new OperatorAdmissionException(409, "permit-expired");
            if (before != baseline.Configured)
                throw new OperatorAdmissionException(409, "target-revision-changed");
            var observed = evidence.Read(scope, plan, client, now);
            if (StartRefusal(plan, before, observed, now) is { } refusal)
                throw new OperatorAdmissionException(409, refusal);
            if (observed.HostRevision != baseline.Observed.HostRevision)
                throw new OperatorAdmissionException(409, "target-revision-changed");
            if (trials.Any(trial => Conflicts(trial, scope, plan, observed)))
                throw new OperatorAdmissionException(409, "capacity-trial-conflict");

            var after = before.With(plan.Field, plan.Target) with { Revision = ClientIdentityStore.NextCapacityRevision(before.Revision, now.UtcDateTime) };
            return new(id, scope, plan, digest, owner, now, new(before, baseline.Observed), after,
                observed, observed, [], null, null);
        });
    }

    internal async Task<CapacityTrialRecord> RestoreAsync(OperatorFamilyScope scope, Guid id,
        CapacityTrialConfirmation confirmation, HumanPrincipal owner, CancellationToken ct)
    {
        using var lease = journal.TryEffect(scope.Workspace, id)
            ?? throw new OperatorAdmissionException(409, "effect-in-progress");
        var trial = Find(scope, id);
        if (RestoreDigest(trial) != confirmation.Digest)
            throw new OperatorAdmissionException(409, "capacity-trial-confirmation-mismatch");
        if (trial.Restored is not null)
        {
            if (trial.Comparison != confirmation.Comparison)
                throw new OperatorAdmissionException(409, "capacity-trial-confirmation-mismatch");
            clients.ConfirmCapacityTrialDurability(trial.Plan.Host);
            return trial;
        }
        if (confirmation.Comparison is { } comparison &&
            (comparison.Baseline is null || comparison.Trial is null ||
             !OperatorFamilyCatalog.Identity(comparison.Baseline.EvidenceReference) ||
             !OperatorFamilyCatalog.Identity(comparison.Trial.EvidenceReference) ||
             comparison.Baseline.WorkloadMix != trial.Plan.WorkloadMix ||
             comparison.Trial.WorkloadMix != trial.Plan.WorkloadMix ||
             comparison.Baseline.CodingPublications < 0 || comparison.Trial.CodingPublications < 0))
            throw new OperatorAdmissionException(400, "invalid-throughput-evidence");

        authority.ConfirmCapacityTrial(owner);
        return await CommitAsync(owner, () => Task.FromResult(Restore(trial, confirmation.Comparison, owner.User.Id)), ct);
    }

    private CapacityTrialRecord Restore(CapacityTrialRecord trial, CapacityTrialComparison? comparison, string owner)
        => clients.UpdateCapacityTrial(trial.Plan.Host, (client, _) =>
        {
            var live = client.CapacityTrials!.Single(row => row.Id == trial.Id);
            if (live.Restored is not null) return live;
            if (CapacityTrialTargets.From(client) != live.After)
                throw new OperatorAdmissionException(409, "restore-target-revision-changed");
            var now = clock.GetUtcNow();
            return live with
            {
                StoppedAt = live.StoppedAt ?? Min(now, live.Plan.EndsAt),
                StopReason = live.StopReason ?? (now >= live.Plan.EndsAt ? "trial-ended" : "owner-stopped"),
                Restored = live.Before.Configured with { Revision = ClientIdentityStore.NextCapacityRevision(live.After.Revision, now.UtcDateTime) },
                RestoredAt = now, RestoredBy = owner, Comparison = comparison,
            };
        });

    internal CapacityTrialRecord Find(OperatorFamilyScope scope, Guid id) =>
        clients.ListPublished().SelectMany(client => client.CapacityTrials ?? [])
            .SingleOrDefault(row => row.Scope == scope && row.Id == id)
        ?? throw new OperatorAdmissionException(404, "capacity-trial-not-in-scope");

    internal object Receipt(CapacityTrialRecord trial)
    {
        var client = clients.Find(trial.Plan.Host);
        var configured = client is null ? trial.Restored ?? trial.After : CapacityTrialTargets.From(client);
        return Receipt(trial, configured, evidence.Read(trial.Scope, trial.Plan, client, clock.GetUtcNow()));
    }

    private static string RestoreDigest(CapacityTrialRecord trial) => OperatorAdmissionJournal.Digest(new
    {
        trial.Id, trial.Scope, trial.Plan.Host, trial.Before.Configured, trial.After, trial.Plan.RestoreAuthority,
    });

    private static object Receipt(CapacityTrialRecord trial, CapacityTrialTargets configured, CapacityTrialObservation observed) => new
    {
        trial, configured, observed, actualClaims = trial.Claims.Count,
        unattainedTarget = trial.Plan.Field == "max-parallelism" && (trial.PeakActiveSlots is null || trial.Plan.Target.Number > trial.PeakActiveSlots)
            ? trial.Plan.Target.Number : null,
        localOperatorStep = trial.Plan.LocalOperatorStep ??
            (trial.Plan.Field == "max-parallelism" && trial.Plan.Target.Number > trial.AtApply.EffectiveHostCeiling
                ? "confirm-local-limit-and-reload" : null),
        restoreDigest = RestoreDigest(trial),
        restoreRequest = trial.StoppedAt is not null && trial.Restored is null && configured == trial.After
            ? new { authority = trial.Plan.RestoreAuthority, digest = RestoreDigest(trial) } : null,
        throughput = MonolithTransitionAdapter.CapacityTrialThroughput(trial.Comparison, trial.Plan.WorkloadMix, trial.StartedAt, trial.StoppedAt ?? trial.RestoredAt),
    };

    internal void ObserveActive()
    {
        foreach (var client in clients.ListPublished())
            foreach (var trial in client.CapacityTrials ?? [])
                if (trial.StoppedAt is null && trial.Restored is null) Observe(client, trial);
    }

    private void Observe(ClientIdentity client, CapacityTrialRecord trial)
    {
        var observed = evidence.Read(trial.Scope, trial.Plan, client, clock.GetUtcNow());
        clients.UpdateCapacityTrial(client.Id, (current, _) =>
        {
            var live = current.CapacityTrials!.Single(row => row.Id == trial.Id);
            if (live.StoppedAt is not null || live.Restored is not null) return live;

            var now = clock.GetUtcNow();
            var stop = decisions.StopCapacityTrial(new(now >= live.Plan.EndsAt,
                CapacityTrialTargets.From(current) == live.After, live.AtApply.HostRevision == observed.HostRevision,
                observed.Refusal));
            if (stop is null && live.Latest == observed) return live;
            var inWindow = observed.ObservedAt >= live.StartedAt && observed.ObservedAt < live.Plan.EndsAt;
            return live with
            {
                Latest = observed,
                StoppedAt = stop is null ? null : Min(now, live.Plan.EndsAt),
                StopReason = stop,
                PeakActiveSlots = CapacityTrialRecord.Peak(live.PeakActiveSlots, inWindow ? observed.ActiveSlots : null),
                PeakEffectiveCeiling = CapacityTrialRecord.Peak(live.PeakEffectiveCeiling, inWindow ? observed.EffectiveHostCeiling : null),
            };
        });
    }

    private async Task<CapacityTrialRecord> CommitAsync(HumanPrincipal owner, Func<Task<CapacityTrialRecord>> write,
        CancellationToken ct)
        => await authority.CommitAsync<CapacityTrialRecord>(() =>
        {
            authority.RequireOwner(owner);
            return null;
        }, write, null!, ct)
        ?? throw new OperatorAdmissionException(409, "authority-changed");

    private static bool Conflicts(CapacityTrialRecord trial, OperatorFamilyScope scope, CapacityTrialPlan plan,
        CapacityTrialObservation observed) =>
        trial.Scope.Project == scope.Project || string.Equals(trial.Plan.Host, plan.Host, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(trial.Before.Observed.PhysicalHost, observed.PhysicalHost, StringComparison.OrdinalIgnoreCase);

    private static string? StartRefusal(CapacityTrialPlan plan, CapacityTrialTargets before,
        CapacityTrialObservation observed, DateTimeOffset now)
    {
        if (observed.Refusal is not null) return observed.Refusal;
        if (plan.EndsAt <= now) return "trial-end-in-past";
        if (before.MaxParallelism is null) return "central-capacity-unavailable";
        if (before.With(plan.Field, plan.Target) == before) return "capacity-target-unchanged";
        if (plan.Field == "target-load" && !HostCapacityPolicy.HonoursTargetLoad(before.Profile))
            return "profile-ignores-target-load";
        return null;
    }

    private static DateTimeOffset Min(DateTimeOffset left, DateTimeOffset right) => left < right ? left : right;
}

internal sealed class CapacityTrialMonitor(CapacityTrialAdapter trials, TimeProvider clock, ILogger<CapacityTrialMonitor> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15), clock);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try { trials.ObserveActive(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperatorAdmissionException)
            {
                logger.LogWarning(ex, "Capacity trial observation could not be saved");
            }
        }
    }
}
