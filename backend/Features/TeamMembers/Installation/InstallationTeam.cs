using AgentStudio.Registry;
using AgentStudio.Security;

namespace AgentStudio.TeamMembers;

internal sealed record InstallationTeamRole(string Id, string Title, string Charter, string State,
    string GrantState, DateTime? GrantExpiresUtc, int? Revision, string CharterRevision,
    IReadOnlyList<string> Operations, bool Available, string? InstanceId = null, string? Name = null, string? Handle = null);

internal sealed record InstallationTeamDuty(string Id, string Title, string State, DateTime? NextDueUtc,
    string? Reason, string? ReceiptKey);

internal sealed record InstallationTeamGoal(string Id, string Title, string Duty, MeasurementRule Rule,
    MeasurementSnapshot? Measurement, string? ReceiptKey, IReadOnlyList<string> Gaps);

internal sealed record InstallationTeamAction(string Id, string Kind, string Actor, DateTime AtUtc, string Result,
    string? ReceiptKey, InstallationTeamCard? Card = null, string? ResultVersion = null);

internal sealed record InstallationTeamCard(string Id, string WatchPath);

internal sealed record InstallationTeamAssignment(string Id, string Title, string Cadence, string State,
    DateTime? NextDueUtc, decimal CapUsd, string? Reason, InstallationTeamCard? Card);

internal sealed record InstallationTeamCost(string Id, string Title, long CeilingTokens, decimal CeilingUsd,
    long SpentTokens, decimal PricedUsd, long ReservedTokens, decimal ReservedUsd, int MissingPrice, int MissingUsage)
{
    internal static InstallationTeamCost Total(string role, long capacity, decimal usd, InstallationTeamCost[] rows)
        => new(role, "Team member total", capacity, usd, rows.Sum(r => r.SpentTokens), rows.Sum(r => r.PricedUsd),
            rows.Sum(r => r.ReservedTokens), rows.Sum(r => r.ReservedUsd), rows.Sum(r => r.MissingPrice),
            rows.Sum(r => r.MissingUsage));

    public long? RemainingTokens => MissingUsage == 0 ? Math.Max(0, CeilingTokens - SpentTokens - ReservedTokens) : null;
    public decimal? RemainingUsd => MissingPrice == 0 && MissingUsage == 0
        ? Math.Max(0, CeilingUsd - PricedUsd - ReservedUsd) : null;
}

internal sealed record InstallationTeamDetail(InstallationTeamRole Role, DateTime AsOfUtc,
    InstallationTeamGoal[] Goals, InstallationTeamDuty[] Duties, InstallationTeamAssignment[] Assignments,
    InstallationTeamAction[] Actions, TeamMemberActivationEventV1[] AuthorityHistory,
    InstallationTeamCost[] Costs, InstallationTeamCost Total,
    DateTime BudgetStartUtc, string Model, string Thinking);

internal sealed class InstallationTeam(InstallationModelWatch modelWatch, InstallationAssignments assignments,
    TeamMemberSchedulingService scheduling, AccessSecurityStore security, InstallationResearchCards research,
    ProjectRegistry projects, TimeProvider clock)
{
    private const string Watch = "model-watch";
    private static readonly MeasurementRule TriageRule = new("triage-within-24h", 1, InstallationModelWatch.RoleId,
        "Verified CLI release and disposition receipts", "Confirmed CLI changes",
        MeasurementReducer.Ratio, MeasurementComparator.AtLeast, 95, "percent", MeasurementCadence.Weekly, 1, 1);
    private static readonly MeasurementRule RoutesRule = new("unexplained-routes", 1, InstallationModelWatch.RoleId,
        "Effective installation route inventory and dispositions", "Installation route rows",
        MeasurementReducer.Count, MeasurementComparator.AtMost, 0, "routes", MeasurementCadence.Daily, 1, 1);
    internal InstallationTeamRole[] Roster() => InstallationAssignments.Roles
        .Join(modelWatch.Roster(), id => id, entry => entry.Id, (_, entry) => Role(entry)).ToArray();

    internal InstallationTeamDetail? Detail(string roleId)
    {
        if (modelWatch.Roster().FirstOrDefault(entry => entry.Id == roleId) is not { } entry) return null;
        var role = Role(entry);
        var now = clock.GetUtcNow().UtcDateTime;
        var rowsByDuty = Receipts().Where(row => row.RoleId == roleId &&
                (entry.Activation is null || entry.Activation.OwnsRecord(row.TeamMemberId, row.InstanceId)))
            .OrderByDescending(row => row.WindowEndUtc).ThenByDescending(row => row.CreatedAtUtc)
            .GroupBy(DutyId).ToDictionary(group => group.Key, group => group.ToArray());
        var history = assignments.History();
        var roleHistory = history.Where(row => row.Current.Preview.Draft.TeamMember == roleId).ToArray();
        var dutyIds = DutyIds(roleId);
        var goals = new List<InstallationTeamGoal>();
        var duties = new List<InstallationTeamDuty>();
        var actions = new List<InstallationTeamAction>();
        var start = now.AddDays(-7);
        var costs = new List<InstallationTeamCost>();

        foreach (var id in dutyIds)
        {
            var rows = rowsByDuty.GetValueOrDefault(id) ?? [];
            var latest = rows.FirstOrDefault();
            var active = role.State is "shadow" or "live";
            DateTime? due = !active ? null : id == Watch
                ? InstallationModelWatch.WindowEnd(now) + InstallationModelWatch.Period
                : InstallationDuties.NextRun(id, now);
            var dutyTitle = DutyTitle(id);
            var gaps = latest?.InstallationDuty?.CoverageGaps ?? latest?.ModelWatch?.CoverageGaps;
            var hold = latest?.InstallationDuty?.Research.OrderByDescending(row => row.AtUtc).FirstOrDefault()?.Reason;
            var dutyState = active ? latest?.InstallationDuty?.CoverageStatus ?? latest?.ModelWatch?.Status ?? "scheduled" : role.State;
            duties.Add(new(id, dutyTitle, dutyState, due,
                hold ?? gaps?.FirstOrDefault(), latest?.Key));

            goals.AddRange(Goals(id, rows, now));
            actions.AddRange(DutyActions(rows));
            costs.Add(DutyCost(id, rows, start));
        }

        if (roleId == InstallationAssignments.Chief)
            costs.Add(Cost("magazine", "Magazine", 35_000, 1.25m, [], [], start));
        var limits = InstallationAssignments.Limits(roleId);
        var assignmentOccurrences = history.SelectMany(row => row.Occurrences.Select(item =>
            (Row: row, Item: item, Revision: row.Revisions.First(revision => revision.Preview.Revision == item.Revision))))
            .Where(item => item.Revision.Preview.Draft.TeamMember == roleId).ToArray();
        costs.Add(Cost("assignments", "Assignments", limits.AssignmentTokens, limits.AssignmentUsd, [],
            assignmentOccurrences.Select(row => row.Item.Reservation).OfType<InstallationResearch>(), start));
        foreach (var row in assignmentOccurrences.Where(row => row.Item.Finish is not null))
        {
            var finish = row.Item.Finish!;
            actions.Add(new(row.Item.Key, "Assignment evidence accepted", finish.AcceptedBy, finish.AcceptedAtUtc,
                row.Revision.Preview.Draft.Deliverable, null, Card(row.Item.Reservation), finish.ResultVersion));
        }
        var costRows = costs.ToArray();
        return new(role, now, goals.OrderBy(goal => GoalOrder(goal.Measurement?.Status)).ToArray(), duties.ToArray(),
            roleHistory.Where(IsOpen).Select(OpenAssignment).ToArray(),
            actions.DistinctBy(action => action.Id).OrderByDescending(action => action.AtUtc).Take(12).ToArray(),
            entry.Activation?.History.TakeLast(6).Reverse().ToArray() ?? [],
            costRows, InstallationTeamCost.Total(roleId,
                Math.Min(limits.TeamMemberTokens, entry.Activation?.Allowance.TokensPerWeek ?? limits.TeamMemberTokens),
                limits.TeamMemberUsd, costRows), start, InstallationMeasurements.StandardModel, InstallationMeasurements.StandardEffort);
    }

    internal TeamMemberOccurrenceReceipt? Receipt(string role, string key) =>
        Receipts().FirstOrDefault(row => row.RoleId == role && row.Key == key && DutyIds(role).Contains(DutyId(row)));

    private IEnumerable<TeamMemberOccurrenceReceipt> Receipts() => scheduling.Receipts(InstallationModelWatch.ScopeId)
        .Where(row => row.InstallationDuty is not null || row.ModelWatch is not null);

    private InstallationTeamRole Role(TeamMemberEntryV1 entry)
    {
        var activation = entry.Activation;
        var account = activation is null ? null : security.FindTeamMemberPrincipal(InstallationModelWatch.ScopeId, activation.InstanceId ?? activation.TeamMemberId);
        var grant = account is null ? null : security.ListStandingGrants(account.Id)
            .OrderBy(row => row.RevokedAt is not null).ThenByDescending(row => row.ExpiresAt).FirstOrDefault();
        var livePrincipal = activation is { State: TeamMemberStates.Active or TeamMemberStates.Shadow }
            && security.InstallationTeamMemberPrincipal(entry.Id) is not null;
        var state = activation?.State switch
        {
            TeamMemberStates.Paused => "paused",
            TeamMemberStates.Active when livePrincipal && entry.Id != InstallationModelWatch.RoleId => "live",
            TeamMemberStates.Active or TeamMemberStates.Shadow => livePrincipal ? "shadow" : "blocked",
            _ => "inactive",
        };
        var grantState = grant is null ? "none" : grant.RevokedAt is not null ? "revoked"
            : grant.ExpiresAt <= clock.GetUtcNow().UtcDateTime ? "expired"
            : livePrincipal ? "standing" : "suspended";
        return new(entry.Id, entry.Title, activation?.Descriptor.Charter ?? entry.Descriptor.Charter, state, grantState,
            grant?.ExpiresAt, activation?.ActivationRevision, activation?.DescriptorRevision ?? entry.Revision,
            livePrincipal ? grant?.Operations.Intersect(activation!.Operations, StringComparer.Ordinal).ToArray() ?? [] : [],
            Available: true, InstanceId: activation?.InstanceId, Name: activation?.Name, Handle: activation?.Handle);
    }

    internal static string[] DutyIds(string role) => role switch
    {
        InstallationModelWatch.RoleId => [Watch, InstallationMeasurements.Efficiency],
        InstallationMeasurements.QualityRole => [InstallationMeasurements.Integration],
        InstallationMeasurements.OperationsRole => [InstallationMeasurements.Hosts, InstallationMeasurements.SecurityBackup],
        InstallationAssignments.Chief => [InstallationMeasurements.Decisions],
        _ => [],
    };

    internal static string DutyId(TeamMemberOccurrenceReceipt row) => row.InstallationDuty?.Duty ?? Watch;

    internal static string DutyTitle(string duty) => duty switch
    {
        Watch => "Model watch",
        InstallationMeasurements.Efficiency => "Spend and efficiency",
        InstallationMeasurements.Integration => "Integration and tests",
        InstallationMeasurements.Hosts => "Hosts",
        InstallationMeasurements.SecurityBackup => "Security and backup",
        _ => "Decisions waiting",
    };

    private static string GoalTitle(string id) => id.Split('/')[0] switch
    {
        "triage-within-24h" => "Changes triaged in 24 hours",
        "unexplained-routes" => "Unexplained stale routes",
        "repeated-wait-calls" => "Repeated wait-only calls",
        "tokens-per-delivered-card" => "Median tokens per delivered card",
        "integration-red-age" => "Longest red integration tip",
        "fresh-host-intervals" => "Fresh host intervals",
        "critical-overdue-findings" => "Overdue critical findings",
        "isolated-restore-age" => "Age of last isolated restore drill",
        _ => "Urgent decisions older than 24 hours",
    };

    internal static IEnumerable<InstallationTeamGoal> Goals(string duty, TeamMemberOccurrenceReceipt[] rows, DateTime now)
    {
        var latest = rows.FirstOrDefault(row => row.InstallationDuty?.Goals.Count > 0) ?? rows.FirstOrDefault();
        if (duty == Watch)
        {
            var cutoff = latest is null ? now : latest.WindowEndUtc;
            var period = MeasurementPeriod.Week(cutoff);
            var current = TriageInput(rows, period);
            var previous = TriageInput(rows, period.Previous(MeasurementCadence.Weekly));
            var triage = latest is null ? null : InstallationMeasurements.Evaluate(TriageRule, period,
                latest.CreatedAtUtc, current, previous);
            yield return Goal(TriageRule, triage, latest, latest?.ModelWatch?.CoverageGaps ?? []);
            yield return Goal(RoutesRule, null, latest, ["No confirmed route-disposition inventory at the daily cutoff."]);
            yield break;
        }

        if (latest?.InstallationDuty is { Goals.Count: > 0 } snapshot)
        {
            foreach (var measurement in snapshot.Goals)
                yield return Goal(measurement.Rule, measurement, latest, snapshot.CoverageGaps);
            yield break;
        }

        MeasurementRule[] expected = duty switch
        {
            InstallationMeasurements.Efficiency => [InstallationMeasurements.Waits, InstallationMeasurements.Tokens],
            InstallationMeasurements.Integration => [InstallationMeasurements.Red],
            InstallationMeasurements.Hosts => [InstallationMeasurements.HostCoverage],
            InstallationMeasurements.SecurityBackup => [InstallationMeasurements.CriticalFindings, InstallationMeasurements.RestoreAge],
            _ => [InstallationMeasurements.DecisionAge],
        };
        foreach (var rule in expected)
            yield return Goal(rule, null, latest, latest?.InstallationDuty?.CoverageGaps ?? []);

        InstallationTeamGoal Goal(MeasurementRule rule, MeasurementSnapshot? measurement,
            TeamMemberOccurrenceReceipt? receipt, IReadOnlyList<string> gaps)
        {
            var prefix = "tokens-per-delivered-card/";
            var title = rule.Id.StartsWith(prefix, StringComparison.Ordinal)
                ? GoalTitle(rule.Id) + " · " + rule.Id[prefix.Length..] : GoalTitle(rule.Id);
            return new(rule.Id, title, duty, rule, measurement, receipt?.Key, gaps);
        }
    }

    private static MeasurementInput TriageInput(TeamMemberOccurrenceReceipt[] rows, MeasurementPeriod period)
    {
        var receipts = rows.Where(row => row.WindowEndUtc > period.StartUtc && row.WindowEndUtc <= period.CutoffUtc).ToArray();
        var result = InstallationModelWatch.Triage(receipts);
        // GP-1 covers the CLI feed subset. Complete provider-change coverage is not yet recorded.
        return new((decimal?)result.Percent, null, result.Count, result.Count, false, null,
            receipts.Select(row => row.Key).ToArray());
    }

    private static int GoalOrder(string? status) => status switch { "missed" => 0, "met" => 2, _ => 1 };

    private IEnumerable<InstallationTeamAction> DutyActions(TeamMemberOccurrenceReceipt[] rows)
    {
        foreach (var row in rows)
        {
            if (row.ModelWatch is { } watch)
                yield return new(row.Key, "Model watch observation", watch.PrincipalId, row.CreatedAtUtc,
                    watch.RouteDisposition, row.Key);
            if (row.InstallationDuty is not { } duty) continue;
            foreach (var action in duty.Research.Where(action => action.Status == "drafted"))
                yield return new(action.Id, "Research card drafted", duty.Principal, action.AtUtc,
                    action.Condition, row.Key, Card(action));
            foreach (var handoff in duty.Handoffs)
                yield return new(handoff.Condition + "/" + handoff.OpenedAtUtc.ToString("O"), "Condition observed",
                    duty.Principal, handoff.OpenedAtUtc, handoff.Summary, row.Key);
            if (duty.Efficiency is not null || duty.Integration is not null || duty.Handoffs.Count == 0)
                yield return new(row.Key, "Duty receipt recorded", duty.Principal, row.CreatedAtUtc, duty.CoverageStatus, row.Key);
        }
    }

    private static bool IsOpen(InstallationAssignment row) => row.State is "active" or "paused"
        || row.Occurrences.Any(item => item.Revision == row.Current.Preview.Revision && item.State == "awaiting-evidence");

    private InstallationTeamAssignment OpenAssignment(InstallationAssignment row)
    {
        var draft = row.Current.Preview.Draft;
        var held = row.Occurrences.LastOrDefault(item => item.Revision == row.Current.Preview.Revision
            && item.State is "held" or "awaiting-evidence");
        return new(row.Id, draft.Deliverable, draft.Cadence, held?.State ?? row.State,
            row.NextDueUtc ?? held?.DueAtUtc, draft.CostCapUsd, held?.Reason, Card(held?.Reservation));
    }

    private InstallationTeamCard? Card(InstallationResearch? action) =>
        action is { Card: { } id, Project: { } project } && projects.FindById(project) is { } registered
            ? new(id, registered.StorageLocation) : null;

    private InstallationTeamCost DutyCost(string duty, TeamMemberOccurrenceReceipt[] rows, DateTime start)
    {
        var cap = duty switch
        {
            Watch => (100_000L, 3.50m),
            InstallationMeasurements.Efficiency => (50_000L, 1.50m),
            InstallationMeasurements.Integration => (75_000L, 3m),
            InstallationMeasurements.Decisions => (25_000L, 1m),
            _ => (0L, 0m), // Other standing duties are deterministic.
        };
        return Cost(duty, DutyTitle(duty), cap.Item1, cap.Item2, rows,
            rows.SelectMany(row => row.InstallationDuty?.Research ?? []), start);
    }

    private InstallationTeamCost Cost(string id, string title, long tokenCap, decimal usdCap,
        TeamMemberOccurrenceReceipt[] receipts, IEnumerable<InstallationResearch> envelopes, DateTime start)
    {
        var usage = receipts.Where(row => row.CreatedAtUtc >= start).ToArray();
        var reserved = envelopes.Where(row => row.Status == "reserved" || row.Status == "drafted" && row.AtUtc >= start)
            .DistinctBy(row => row.Id).ToArray();
        return new(id, title, tokenCap, usdCap, usage.Sum(row => row.Tokens),
            usage.Sum(row => (decimal)(row.CostUsd ?? 0)), reserved.Sum(row => row.ReservedTokens),
            reserved.Sum(row => row.ReservedUsd), usage.Count(row => row.Tokens > 0 && row.CostUsd is null),
            reserved.Count(research.IsUnreconciled));
    }
}
