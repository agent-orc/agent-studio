using AgentStudio.DecisionRecords;
using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.TeamMembers;

namespace AgentStudio.Deploy;

/// <summary>Decision records are the durable authority for the exact PROD plan and the owner hold.</summary>
internal sealed class ProdPromotionService(StudioDecisionStore records, TeamDecisionCoordinator coordinator,
    TeamDefinitionReader teams, TeamMemberActivationStore activations, ProjectRegistry projects,
    DeployRecordStore deployRecords, TimeProvider clock, ProdPromotionVerdictRunner runner, AccessSecurityStore security)
{
    internal const string GroundsKind = "prod-promotion-grounds";
    internal const string Playbook = "docs/operations/agt-prod/promotion-and-rollback.md";
    private static readonly StudioDecisionOption[] Options = [new(ProdPromotionPolicy.Approve, "Promote"), new(ProdPromotionPolicy.Hold, "Hold")];
    private readonly SemaphoreSlim _decisions = new(1, 1);

    internal ProdPromotionView View(string project)
    {
        var key = records.ProjectKey(project)!;
        var hold = HoldRecord(key);
        var candidate = records.List("document", Playbook).FirstOrDefault(row =>
            row.Project == key && row.Timeline[0].Kind == GroundsKind);
        var grounds = candidate?.Timeline[0].ProdPromotion;
        var held = hold?.Choice == ProdPromotionPolicy.Hold;
        var last = candidate?.Timeline.Last();
        var mode = last?.Deciders.FirstOrDefault()?.Kind
            ?? (last?.TeamDecision is { Role: TeamDecisionCoordinator.Outcome } && last.Choice is null
                ? "owner" : last?.TeamDecision is not null ? "team-member" : null);
        return new(hold?.Id, held, candidate?.Id, grounds?.ReleaseId, candidate?.Choice, mode,
            held ? hold?.Reasons : candidate?.Reasons)
        {
            Expired = grounds is not null && grounds.PlanExpiresAt <= clock.GetUtcNow(),
            RolloutOutcome = candidate is null ? null : deployRecords.PromotionOutcome(candidate.Id),
        };
    }

    internal StudioDecisionRecord EnsureHold(string project)
    {
        var key = records.ProjectKey(project)!;
        if (HoldRecord(key) is { } existing) return existing;
        var id = records.Create("prod-promotion-hold:" + key, key, "Should PROD promotions be held?",
            [new(ProdPromotionPolicy.Hold, "Hold promotions"), new(ProdPromotionPolicy.Lift, "Lift hold")],
            new() { DocumentPaths = [Playbook] },
            new("prod-promotion-hold", Now, StudioDecisionStatuses.Decided, ProdPromotionPolicy.Lift,
                "No owner hold has been placed.", [new("policy", "initial-promotion-state", ProdPromotionPolicy.Lift, Now)]))!;
        return records.Read(id)!;
    }

    internal async Task<ProdPromotionResponse> DecideAsync(ProdPromotionRequest request, bool propose, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        if (ProdPromotionPolicy.Refusal(request, now) is { } refusal)
            return new("", request.PlanSha256, false, refusal);
        var project = projects.FindByIdOrDisplayName(request.Project);
        if (project is null || project.Archived)
            return new("", request.PlanSha256, false, "The installation source project is unavailable.");
        var hold = EnsureHold(project.Id);
        if (hold.Choice == ProdPromotionPolicy.Hold)
            return new("", request.PlanSha256, false, "The Owner has held PROD promotions.");
        var source = $"{ProdPromotionPolicy.Kind}:{project.Id}:{request.PlanSha256}";
        var id = records.FindId(source);
        if (!propose && id is null)
            return new("", request.PlanSha256, false, "There is no decision for this plan.");

        await _decisions.WaitAsync(ct);
        try
        {
            id ??= records.FindId(source);
            id ??= records.Create(source, project.Id, $"Promote {request.ReleaseId} to PROD?", Options,
                new() { DocumentPaths = [Playbook] },
                new(GroundsKind, Now, StudioDecisionStatuses.Open, null,
                    GroundsText(request), [])
                { ProdPromotion = request })!;
            var record = records.Read(id)!;
            var saved = record.Timeline[0].ProdPromotion!;
            if (!SamePlan(saved, request))
                return new(id, request.PlanSha256, false, "The exact candidate or recovery plan changed.");
            if (propose && record.Status == StudioDecisionStatuses.Open
                && !record.Timeline.Any(step => step.TeamDecision?.Role == TeamDecisionCoordinator.Outcome))
                await DecideOpenAsync(project, request, id, ct);
            record = records.Read(id)!;
            var reason = ProdPromotionPolicy.Refusal(request, clock.GetUtcNow());
            if (HoldRecord(project.Id)?.Choice == ProdPromotionPolicy.Hold) reason = "The Owner has held PROD promotions.";
            if (security.OperatorKillRequested) reason = "The installation operator kill switch is active.";
            if (record.Timeline.Last(step => !step.IsAdvisory).Kind == "prod-promotion-policy"
                && !ProdPromotionPolicy.AutomaticAllowed(deployRecords.Page(0, int.MaxValue).Items,
                    clock.GetUtcNow(), id))
                reason = "The 28-day automatic approval qualification no longer holds.";
            var approved = reason is null && record.Status != StudioDecisionStatuses.Open
                && record.Choice == ProdPromotionPolicy.Approve;
            return new(id, request.PlanSha256, approved, reason ?? record.Reasons);
        }
        finally { _decisions.Release(); }
    }

    private async Task DecideOpenAsync(ProjectRecord project, ProdPromotionRequest request, string id, CancellationToken ct)
    {
        if (request.SchemaCompatible && request.RollbackApproved
            && ProdPromotionPolicy.AutomaticAllowed(deployRecords.Page(0, int.MaxValue).Items, clock.GetUtcNow()))
        {
            records.Append(id, "automatic", new("prod-promotion-policy", Now, StudioDecisionStatuses.Decided,
                ProdPromotionPolicy.Approve, "28 clean days of observed PROD promotions.",
                [new("policy", ProdPromotionPolicy.Automatic, ProdPromotionPolicy.Approve, Now)]));
            return;
        }
        var scope = new TeamScope(project.WorkspaceId, project.Id);
        var decision = new TeamDecisionRequest(id, scope, TeamDecisionRight.Owner, ProdPromotionPolicy.Kind,
            request.ReleaseId, request.PlanSha256, Options.Select(option => option.Id).ToArray(), request, false);
        await coordinator.DecideAsync(decision, () =>
        {
            var resolved = teams.ResolveDecisionHolder(scope, decision.DecisionKind);
            if (request.SchemaCompatible && resolved is not null && resolved.Warnings.All(issue => !TeamDefinitionValidator.IsError(issue))
                && activations.FindInstance(scope.WorkspaceId, resolved.MemberId) is { State: TeamMemberStates.Active } member
                && ReleaseManagerRole.Is(member))
                return (TeamDecisionCoordinator.Plan(resolved, decision.Outcomes), resolved.TeamVersion);
            return (new StudioTeamDecisionPlan(TeamDecisionRight.Owner, TeamDecisionRight.OwnerOnly, null, null, null,
                [TeamDecisionRight.Owner], decision.Outcomes), resolved?.TeamVersion);
        }, runner, () => request.PlanSha256, effect: null, ct: ct);
    }

    private StudioDecisionRecord? HoldRecord(string project) =>
        records.FindId("prod-promotion-hold:" + project) is { } id ? records.Read(id) : null;

    // Sampling continues during the approval window. The qualified deployment,
    // start of the continuous interval, digests and recovery plan must stay identical.
    private static bool SamePlan(ProdPromotionRequest saved, ProdPromotionRequest current) =>
        saved with { Digests = current.Digests, SoakFinishedAt = current.SoakFinishedAt } == current
        && saved.Digests.Count == current.Digests.Count
        && saved.Digests.All(pair => current.Digests.TryGetValue(pair.Key, out var digest) && digest == pair.Value);

    private static string GroundsText(ProdPromotionRequest request) =>
        $"Qualified DEV release {request.ReleaseId} ({request.Commit}).\n"
        + $"Plan SHA-256 {request.PlanSha256}, expires {request.PlanExpiresAt:O}.\n"
        + $"Recovery: {(request.RollbackApproved ? "compatible rollback" : "maintenance recovery")}.\n"
        + string.Join("\n", request.Digests.OrderBy(pair => pair.Key).Select(pair => $"{pair.Key}: {pair.Value}"));

    private DateTime Now => clock.GetUtcNow().UtcDateTime;
}
