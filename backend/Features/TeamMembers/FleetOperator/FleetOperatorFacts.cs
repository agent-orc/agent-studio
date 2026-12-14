using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentStudio.Cli;
using AgentStudio.Operator;
using AgentStudio.Shared;
using AgentStudio.Projects;
using AgentStudio.Tasks;
using static AgentStudio.TeamMembers.FleetOperatorPolicy;

namespace AgentStudio.TeamMembers;

internal enum FleetAdviceKind { Wait, Handoff, OwnerRequest }

internal sealed record FleetFact(string Area, string Subject, string Source, string Revision,
    DateTime ObservedAtUtc, string State, FleetAdviceKind Advice, string Owner, string Reason, JsonElement Evidence,
    string? Host = null, bool Measured = true)
{
    internal static FleetFact From(string area, string subject, string source, DateTime observedAt,
        string state, FleetAdviceKind advice, string owner, string reason, object evidence,
        string? host = null, bool measured = true, string? generation = null)
    {
        var payload = JsonSerializer.SerializeToElement(evidence, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var revision = Hash(string.Join("\n", source, generation, state, advice, owner, reason, payload.GetRawText()));
        return new(area, subject, source, revision, observedAt, state, advice, owner, reason, payload, host, measured);
    }

    internal static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    internal static string Excerpt(string? text)
    {
        var redacted = OperatorCoordinationStore.Redact(text ?? "");
        return redacted[..Math.Min(redacted.Length, 360)];
    }
}

internal interface IFleetOperatorFacts
{
    Task<IReadOnlyList<FleetFact>> ReadAsync(ProjectRecord project, TeamMemberActivationV1 activation,
        DateTime now, CancellationToken ct);
}

/// <summary>Reads current product projections and freezes only the fields used by shadow advice.</summary>
internal sealed class FleetOperatorFacts(TaskScannerService scanner, CodingCapacityService capacity,
    OperatorPressureReader pressure, QuotaService quota, ModelSelectionPolicyStore policy,
    IModelSelectionService selection, ProjectSettingsService settings, OperatorDecisionPublisher publisher,
    OperatorDecisionLog decisions, ILogger<FleetOperatorFacts> logger) : IFleetOperatorFacts
{
    public async Task<IReadOnlyList<FleetFact>> ReadAsync(ProjectRecord project, TeamMemberActivationV1 activation,
        DateTime now, CancellationToken ct)
    {
        bool Area(string area) => TeamMemberGroundsPolicy.AllowsArea(activation, area);
        bool Host(string id) => TeamMemberGroundsPolicy.AllowsHost(activation, id);
        var rows = new List<FleetFact>();
        var tasks = scanner.TryGetPublishedBoard()?.Live.Where(task => !task.Fixture
            && WatchPathComparison.PathsEqual(task.WatchPath, project.StorageLocation)
            && string.Equals(task.ProjectName, project.DisplayName, StringComparison.OrdinalIgnoreCase)).ToArray();
        var pressureRead = Area(QuotaArea) || Area(Pressure) && activation.Scope.Hosts is { Count: > 0 };
        if (pressureRead)
            await ReadSourceAsync("operator-pressure", [Pressure, QuotaArea], async () =>
            {
                if (tasks is null) return false;
                var config = new Dictionary<string, ProjectSettings>(StringComparer.OrdinalIgnoreCase)
                    { [project.DisplayName] = settings.Get(project.DisplayName) };
                var report = await pressure.ReadAsync(now, scoped: false, quota.GetCached(), policy.Get(),
                    tasks, config, task => OperatorCapacityEndpoints.Forecast(selection, null, task, tasks, now), [], ct);
                if (Area(Pressure) && activation.Scope.Hosts is { Count: > 0 })
                    rows.AddRange(PressureFacts(report, activation, now, Host));
                if (Area(QuotaArea)) rows.AddRange(QuotaFacts(report, now));
                return true;
            });

        if (Area(DispatchArea) || Area(Chains) || Area(FleetOperatorPolicy.Gates))
            await ReadSourceAsync("coding-capacity", [DispatchArea, Chains, FleetOperatorPolicy.Gates], () =>
            {
                if (tasks is null) return Task.FromResult(false);
                var row = capacity.Read(now, name =>
                    string.Equals(name, project.DisplayName, StringComparison.OrdinalIgnoreCase), includeQuota: false)
                    ?.Projects.SingleOrDefault();
                if (row?.Wait is null) return Task.FromResult(false);
                var scopedKeys = tasks.Select(CodingCapacityProjection.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
                rows.AddRange(DeliveryFacts(row, scopedKeys, now).Where(fact => Area(fact.Area)));
                return Task.FromResult(true);
            });

        if (Area(Acceptance))
            await ReadSourceAsync("acceptance-readiness", [Acceptance], () =>
            {
                if (tasks is null) return Task.FromResult(false);
                var active = decisions.ReadOpenAcceptanceCandidates().Where(pair => pair.Key.Project == project.Id);
                rows.AddRange(active.Select(pair => pair.Value).Where(candidate =>
                    tasks.Any(task => task.Id == candidate.JobId && AcceptanceReadinessService.SelectCandidate(task)))
                    .Select(AcceptanceFact));
                return Task.FromResult(decisions.AcceptanceReconciled);
            });

        string[] decisionAreas = [DispatchArea, Recovery, Guardian, FleetOperatorPolicy.Gates];
        if (decisionAreas.Any(Area))
            await ReadSourceAsync("operator-decisions", decisionAreas, async () =>
            {
                var snapshot = await publisher.ReadFactsAsync(ct);
                var scoped = snapshot.Facts.Where(fact => string.Equals(fact.Project, project.Id, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(fact.Project, project.DisplayName, StringComparison.OrdinalIgnoreCase))
                    .Where(fact => fact.CardKey is null || tasks?.Any(task =>
                        CodingCapacityProjection.Key(task) == fact.CardKey) == true);
                foreach (var fact in scoped)
                    if (EventArea(fact.Type) is { } area && decisionAreas.Contains(area)
                        && Area(area) && snapshot.ObservedTypes.Contains(fact.Type))
                        rows.Add(DecisionFact(fact, area));
                foreach (var area in decisionAreas.Where(Area))
                    if (OperatorDecisionTypes.All.Any(type => EventArea(type) == area && !snapshot.ObservedTypes.Contains(type)
                        && type != OperatorDecisionTypes.OperatorApprovalPending))
                        rows.Add(Unknown(area, "operator-decisions", now));
                return true;
            });

        if (Area(DeployArea))
            await ReadSourceAsync("operator-decisions", [DeployArea], async () =>
            {
                var snapshot = await publisher.ReadFactsAsync(ct);
                if (!snapshot.ObservedTypes.Contains(OperatorDecisionTypes.DeployCompleted)) return false;
                var deployment = snapshot.Facts.Where(fact => fact.Type == OperatorDecisionTypes.DeployCompleted
                    && FleetOperatorSubscriber.SameProject(project, fact.Project ?? "")).MaxBy(fact => fact.ObservedAtUtc);
                if (deployment is not null)
                    rows.Add(FleetFact.From(DeployArea, "deployment", "operator-decisions", deployment.ObservedAtUtc,
                        "verification-needed", FleetAdviceKind.Handoff, "deployment-operator",
                        "Check post-deploy verification for the published deployment.", new { deployment.Type },
                        generation: deployment.Key));
                return true;
            });
        return rows;

        async Task ReadSourceAsync(string source, string[] areas, Func<Task<bool>> read)
        {
            try
            {
                if (await read()) return;
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                logger.LogWarning(error, "Fleet operator source {Source} failed for project {ProjectId}", source, project.Id);
            }
            foreach (var area in areas.Where(Area))
                rows.Add(Unknown(area, source, now));
        }
    }

    internal static FleetFact Unknown(string area, string source, DateTime now)
        => FleetFact.From(area, "coverage:" + source, source, now, "unknown", FleetAdviceKind.Wait,
            RoleId, "Wait for current source evidence.", new { coverage = "unavailable" }, measured: false);

    private static IEnumerable<FleetFact> DeliveryFacts(CodingCapacityFact row, HashSet<string> keys, DateTime now)
    {
        var wait = row.Wait!;
        if (wait.ActivePlan is not null)
            yield return FleetFact.From(DispatchArea, "active-plan", "coding-capacity",
                wait.ActivePlan.RecordedAtUtc.UtcDateTime, "plan-active", FleetAdviceKind.Wait, "dispatcher",
                "Allow the recorded dispatcher plan to run while its ownership remains current.",
                new { wait.DispatchMode, plan = wait.ActivePlan.DecisionId, fence = wait.DispatchLease?.Fence });
        foreach (var delivery in wait.Deliveries.Where(item => keys.Contains(item.CardKey)))
        {
            var intentional = delivery.Status == "intentional-wait";
            var observed = delivery.ReservationObservedAtUtc ?? wait.Sources.QueuePublishedAtUtc;
            yield return FleetFact.From(FleetOperatorPolicy.Gates, delivery.CardKey, "coding-capacity", observed?.UtcDateTime ?? now,
                delivery.Status, intentional || delivery.Status == "unknown" ? FleetAdviceKind.Wait : FleetAdviceKind.Handoff,
                intentional ? "integration-holder" : "integration-operator",
                intentional ? "Wait for the recorded holder to release its reservation."
                    : delivery.Status == "unknown" ? "Wait for current delivery ownership evidence."
                    : "Reconcile the superseded delivery with the integration owner.",
                new
                {
                    delivery.CardKey, delivery.Generation, delivery.QueuePhase, delivery.Lane,
                    gate = wait.GateOwner?.Kind, integration = wait.IntegrationOwner?.Kind,
                    holders = delivery.Reservations.Where(holder => keys.Contains(holder.CardKey))
                        .Select(holder => holder.CardKey).Order(StringComparer.Ordinal).ToArray(),
                    delivery.Reason, wait.Truncated,
                }, measured: delivery.Status != "unknown");
        }
        foreach (var head in row.Heads.Where(head => head.CardsBehind > 0 && keys.Contains(head.CardKey)).Take(25))
            yield return FleetFact.From(Chains, head.CardKey, "coding-capacity", now, head.State,
                FleetAdviceKind.Handoff, head.State == TaskStates.Escalated ? "recovery-owner" : "dispatcher",
                "Review the blocking chain head with its existing owner.", head);
    }

    private static IEnumerable<FleetFact> PressureFacts(CapacityPressureSnapshot report, TeamMemberActivationV1 activation,
        DateTime now, Func<string, bool> allows)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var hosts = report.Hosts.Where(host => allows(host.ExecutorId) || allows(host.HostId));
        foreach (var host in hosts)
        {
            var id = allows(host.ExecutorId) ? host.ExecutorId : host.HostId;
            seen.Add(id);
            if (allows(host.HostId)) seen.Add(host.HostId);
            var stale = host.TelemetryState != "fresh" || host.DiskLevel == "unknown";
            var held = host.ClaimHold is not null || host.ClaimLoadGate?.State == "closed";
            var diskPressure = host.DiskLevel is "warning" or "critical";
            if (!stale && !held && !diskPressure) continue;
            var state = stale ? "unknown" : diskPressure ? "disk-pressure" : "claims-held";
            yield return FleetFact.From(Pressure, id + ":" + host.Role, "operator-pressure",
                host.ObservedAt ?? now, state, diskPressure && !stale ? FleetAdviceKind.OwnerRequest : FleetAdviceKind.Wait,
                diskPressure && !stale ? "owner" : "fleet-operator",
                stale ? "Wait for fresh telemetry from the expected host." : diskPressure
                    ? "Review product-owned storage and confirm any cleanup separately."
                    : "Wait for the host claim hold to clear.",
                new { host.Role, host.Source, host.TelemetryState, host.DiskLevel,
                    claimHold = host.ClaimHold?.Code }, id, measured: !stale);
        }
        foreach (var expected in (activation.Scope.Hosts ?? []).Where(id => id != "*" && allows(id) && !seen.Contains(id)))
            yield return FleetFact.From(Pressure, expected, "operator-pressure", now, "unknown",
                FleetAdviceKind.Wait, RoleId, "Wait for telemetry from the expected host.",
                new { report.HostInventory, coverage = "host-not-observed" }, expected, measured: false);
        if (report.HostInventory != "observed" || seen.Count == 0)
            yield return Unknown(Pressure, "operator-pressure", now);
    }

    private static IEnumerable<FleetFact> QuotaFacts(CapacityPressureSnapshot report, DateTime now)
    {
        if (report.Quota.Count == 0 || report.Quota.All(window => window.State != "fresh"))
            yield return Unknown(QuotaArea, "operator-pressure", now);
        foreach (var admission in report.CodingAdmissions.Where(row => row.Outcome != "primary"))
            yield return FleetFact.From(QuotaArea, admission.CardKey, "operator-pressure", now, admission.Outcome,
                admission.Outcome is "wait" or "throttle" ? FleetAdviceKind.Wait : FleetAdviceKind.Handoff,
                admission.Outcome == "refused" ? "dispatcher" : "budget-steward",
                admission.RetryAt is not null ? "Wait for the recorded quota release."
                    : "Review the current route admission with its owner.",
                new { admission.Class, admission.HardPinned, admission.Provider, admission.RetryAt,
                    admission.AcceptedFallback },
                measured: admission.RetryAt is not null || admission.Outcome == "fallback",
                generation: admission.Reason);
    }

    internal static FleetFact AcceptanceFact(AcceptanceCandidate candidate)
    {
        var request = candidate.EvidenceRequest;
        var available = candidate.Status == "available";
        var advice = available ? FleetAdviceKind.Handoff : request?.WaitFor is not null
            ? FleetAdviceKind.Wait : request is not null ? FleetAdviceKind.OwnerRequest : FleetAdviceKind.Wait;
        return FleetFact.From(Acceptance, candidate.TaskKey, "acceptance-readiness", candidate.ObservedAtUtc,
            candidate.Status, advice, available ? candidate.RailOwner : request?.Owner ?? "acceptance-rail",
            available ? "Hand the verified opportunity to the current acceptance rail owner."
                : FleetFact.Excerpt(request?.Request ?? candidate.Reason),
            new
            {
                candidate.Disposition, candidate.RunAttemptId, candidate.ReviewAttemptId, candidate.BriefVersion,
                candidate.ResultSha, candidate.ContainingPublication, candidate.PendingClaim,
                verification = candidate.Verification?.State, verifiedSha = candidate.Verification?.Sha,
                verificationSource = FleetFact.Excerpt(candidate.Verification?.Evidence),
                request = request?.Kind, waitFor = request?.WaitFor, candidate.ObservedCutoffUtc,
            }, generation: candidate.OpportunityId);
    }

    private static FleetFact DecisionFact(OperatorDecisionFact fact, string area)
    {
        var (advice, owner, reason) = fact.Type switch
        {
            OperatorDecisionTypes.OperatorApprovalPending or OperatorDecisionTypes.DecisionCardOpened
                => (FleetAdviceKind.OwnerRequest, "owner", "Review the outstanding authority request."),
            OperatorDecisionTypes.PostMergeRunsMissing => (FleetAdviceKind.OwnerRequest, "owner", "Review the missing post-merge coverage."),
            _ => (FleetAdviceKind.Handoff, area switch
            {
                DispatchArea => "dispatcher", Recovery => "recovery-owner", Guardian => "line-guardian", _ => "gate-operator",
            }, "Review the observed decision fact with the responsible specialist."),
        };
        return FleetFact.From(area, fact.CardKey ?? fact.Type, "operator-decisions", fact.ObservedAtUtc,
            fact.Type, advice, owner, reason, new { fact.Type },
            generation: FleetFact.Hash(fact.Key + "\n" + fact.Reason));
    }
}
