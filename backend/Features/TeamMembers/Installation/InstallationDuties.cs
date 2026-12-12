using AgentStudio.Shared;
using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.Tasks;

namespace AgentStudio.TeamMembers;

public sealed record InstallationDutySnapshot(string Duty, string Principal, MeasurementPeriod Period,
    string Trigger, string CoverageStatus, IReadOnlyList<string> CoverageGaps, DateTime NextRunUtc,
    IReadOnlyList<MeasurementSnapshot> Goals, IReadOnlyList<InstallationFinding> Findings)
{
    public InstallationDecisions? Decisions { get; init; }
    public WardenHosts? Hosts { get; init; }
    public WardenSecurityBackup? SecurityBackup { get; init; }
    public IReadOnlyList<WardenHandoff> Handoffs { get; init; } = [];
    public EfficiencyPeriod? Efficiency { get; init; }
    public IntegrationPeriod? Integration { get; init; }
    public IReadOnlyList<InstallationResearch> Research { get; init; } = [];
    public IReadOnlyList<MeasurementSnapshot> Baselines { get; init; } = [];
}

public sealed class InstallationDuties(InstallationModelWatch installation, AccessSecurityStore security,
    ProjectRegistry projects, TaskScannerService scanner, TeamMemberSchedulingService scheduling,
    InstallationSpendSources spend, InstallationQualitySources quality, InstallationResearchCards research,
    InstallationOperationsDuty operations,
    TimeProvider clock, ILogger<InstallationDuties> logger, InstallationAssignments assignments)
{
    private const string Daily = "daily";
    private readonly SemaphoreSlim _sweep = new(1, 1);

    internal static string? Role(string duty) => duty switch
    {
        InstallationMeasurements.Decisions => InstallationAssignments.Chief,
        InstallationMeasurements.Efficiency => InstallationMeasurements.CostRole,
        InstallationMeasurements.Integration => InstallationMeasurements.QualityRole,
        InstallationMeasurements.Hosts or InstallationMeasurements.SecurityBackup => InstallationMeasurements.OperationsRole,
        _ => null,
    };

    internal object Read(string duty)
    {
        var role = Role(duty)!;
        var active = Active(role);
        var rows = Receipts(duty).OrderByDescending(row => row.WindowEndUtc).ThenByDescending(row => row.CreatedAtUtc)
            .ThenBy(row => row.InstallationDuty!.Trigger == Daily).ToArray();
        return new
        {
            duty,
            role,
            scope = "installation",
            state = active is not null ? "shadow" : "inactive",
            activationRevision = active?.Activation.ActivationRevision,
            latest = rows.FirstOrDefault(),
            daily = rows.FirstOrDefault(row => row.InstallationDuty!.Trigger == Daily),
            recent = rows.Take(30).Select(row => new
            {
                row.Key, row.WindowEndUtc, row.CreatedAtUtc, row.InstallationDuty!.CoverageStatus, row.InstallationDuty.Research, row.InstallationDuty.Handoffs,
            }),
            nextRunUtc = active is null ? (DateTime?)null : NextRun(duty, clock.GetUtcNow().UtcDateTime),
            catalogue = InstallationMeasurements.Catalogue.Where(rule => rule.Owner == role &&
                (duty != InstallationMeasurements.Hosts || rule == InstallationMeasurements.HostCoverage) &&
                (duty != InstallationMeasurements.SecurityBackup || rule != InstallationMeasurements.HostCoverage)),
            rollIn = "GP-D1 B, GP-D2 B, GP-D3 B, GP-D4 B, GP-D5 B, GP-D6 B",
        };
    }

    internal static DateTime NextRun(string duty, DateTime now) => duty switch
    {
        InstallationMeasurements.Decisions => InstallationChiefOfStaff.Hour(now).AddHours(1),
        InstallationMeasurements.Hosts => InstallationOperationsDuty.Slot(now).Add(InstallationOperationsDuty.Interval),
        _ => Next(MeasurementPeriod.DailyCutoff(now)),
    };

    internal async Task SweepAsync(DateTime now, CancellationToken ct)
    {
        if (!await _sweep.WaitAsync(0, ct)) return;
        try
        {
            if (Active(InstallationMeasurements.OperationsRole) is { } warden)
            {
                try { await operations.SweepAsync(warden.Activation, warden.Principal, ct); }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                { logger.LogWarning(ex, "Installation Operations warden sweep failed"); }
            }
            var cost = Active(InstallationMeasurements.CostRole);
            var tests = Active(InstallationMeasurements.QualityRole);
            research.RecoverStoppedReservations(cost?.Activation.ActivationRevision, tests?.Activation.ActivationRevision);
            try { assignments.Sweep(now, ct); }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            { logger.LogWarning(ex, "Installation assignment sweep failed"); }
            if (cost is null && tests is null) return;

            var cutoff = MeasurementPeriod.DailyCutoff(now);
            var day = MeasurementPeriod.DayEnding(cutoff);
            var registry = projects.List();
            var tasks = scanner.ScanAllAutomationJobsWithArchive();
            if (tests is { } lead)
            {
                try { ObserveQuality(lead, registry, tasks, day, now, ct); }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                { logger.LogWarning(ex, "Installation integration and tests duty failed"); }
            }
            if (cost is { } controller)
                await ObserveSpendAsync(controller, registry, tasks, day, now, ct);
        }
        finally { _sweep.Release(); }
    }

    private async Task ObserveSpendAsync((TeamMemberActivationV1 Activation, string Principal) active,
        IReadOnlyList<ProjectRecord> projects, IReadOnlyList<TaskInfo> tasks,
        MeasurementPeriod day, DateTime now, CancellationToken ct)
    {
        var (activation, principal) = active;
        var rows = ForActivation(InstallationMeasurements.Efficiency, activation);
        ReconcileReservations(rows, activation, principal, now);
        if (day.CutoffUtc <= activation.ActivatedAt) return;
        if (rows.LastOrDefault() is { } latest && latest.WindowEndUtc >= day.CutoffUtc)
        {
            Reconcile(latest, activation, principal, now);
            return;
        }

        var week = MeasurementPeriod.Week(day.CutoffUtc);
        if (week.StartUtc == day.CutoffUtc) week = MeasurementPeriod.Week(day.CutoffUtc.AddTicks(-1)) with { CutoffUtc = day.CutoffUtc };
        var prior = week.Previous(MeasurementCadence.Weekly);
        var window = new MeasurementPeriod(MeasurementPeriod.Utc(MeasurementPeriod.Local(day.CutoffUtc).AddDays(-7)),
            day.CutoffUtc, day.CutoffUtc);
        var gaps = new List<string>();
        var old = rows.LastOrDefault()?.InstallationDuty;
        var history = Receipts(InstallationMeasurements.Efficiency).OrderBy(row => row.WindowEndUtc).ToArray();
        var baselines = history.SelectMany(row => row.InstallationDuty!.Baselines)
            .DistinctBy(row => (row.Rule.Id, row.Rule.Version)).ToList();
        // Four full weeks of retained producer history can establish the
        // first baseline, including evidence collected before activation.
        var baselineAsOf = history.FirstOrDefault()?.WindowEndUtc ?? day.CutoffUtc;
        var firstFull = MeasurementPeriod.Utc(MeasurementPeriod.Local(
            MeasurementPeriod.Week(baselineAsOf).StartUtc).AddDays(-28));
        // Once established the baseline is part of the target revision and
        // survives subsequent source retention and corrections.
        var begin = new[] { prior.StartUtc, window.StartUtc, firstFull }.Min();
        var allTasks = tasks.Concat(projects.Where(project => project.Archived)
            .SelectMany(project => scanner.ScanWatchPathRaw(project.StorageLocation))
            .Where(task => !task.Fixture)).DistinctBy(task => (task.WatchPath, task.Id)).ToArray();
        var facts = await spend.ReadAsync(projects, allTasks, begin, day.CutoffUtc, [week, prior, window], gaps, ct);
        var goals = new List<MeasurementSnapshot>
        {
            InstallationMeasurements.Evaluate(InstallationMeasurements.Waits, week, now, facts.Waits(week), facts.Waits(prior)),
        };
        foreach (var mode in facts.Modes)
        {
            var rule = InstallationMeasurements.Tokens with
            {
                Id = $"{InstallationMeasurements.Tokens.Id}/{mode}",
                Population = $"Delivered {mode} cards",
            };
            var baseline = baselines.FirstOrDefault(row => row.Rule.Id == rule.Id && row.Rule.Version == rule.Version);
            if (baseline is null)
            {
                for (var from = firstFull; ; from = MeasurementPeriod.Utc(MeasurementPeriod.Local(from).AddDays(7)))
                {
                    var end = MeasurementPeriod.Utc(MeasurementPeriod.Local(from).AddDays(28));
                    if (end > day.CutoffUtc || week.StartUtc < end) break;
                    var baselinePeriod = new MeasurementPeriod(from, end, end);
                    var data = facts.Tokens(mode, baselinePeriod);
                    if (!data.Comparable(rule)) continue;
                    rule = rule with { Target = data.Value };
                    baseline = InstallationMeasurements.Evaluate(rule, baselinePeriod, now, data);
                    baselines.Add(baseline);
                    break;
                }
            }
            if (baseline is not null) rule = baseline.Rule;
            goals.Add(InstallationMeasurements.Evaluate(rule, week, now, facts.Tokens(mode, week),
                prior.StartUtc >= firstFull ? facts.Tokens(mode, prior) : null));
        }

        var specs = goals.Where(goal => goal.Status == "missed")
            .Select(goal => (Condition: goal.Rule.Id, Kind: "goal-breach", Evidence: goal.Evidence)).ToArray();
        var snapshot = new InstallationDutySnapshot(InstallationMeasurements.Efficiency, principal, day, Daily,
            gaps.Count == 0 && goals.All(goal => goal.Status != "unknown") ? "covered" : "partial",
            gaps, Next(day.CutoffUtc), goals, Findings(old, specs, now))
        {
            Efficiency = facts.Summarize(window),
            Baselines = baselines,
        };
        Publish(activation, principal, now, snapshot);
    }

    private void ObserveQuality((TeamMemberActivationV1 Activation, string Principal) active,
        IReadOnlyList<ProjectRecord> projects, IReadOnlyList<TaskInfo> tasks,
        MeasurementPeriod day, DateTime now, CancellationToken ct)
    {
        var (activation, principal) = active;
        var rows = ForActivation(InstallationMeasurements.Integration, activation);
        ReconcileReservations(rows, activation, principal, now);
        var latest = rows.LastOrDefault();
        if (latest is not null) Reconcile(latest, activation, principal, now);
        var previous = latest?.InstallationDuty?.Integration?.Tips.ToDictionary(row => (row.Project, row.Branch));
        var livePeriod = new MeasurementPeriod(day.CutoffUtc, Next(day.CutoffUtc), now);
        var due = day.CutoffUtc > activation.ActivatedAt &&
            !rows.Any(row => row.WindowEndUtc == day.CutoffUtc && row.InstallationDuty!.Trigger == Daily);
        var facts = quality.Read(projects, tasks, livePeriod, ct);
        var history = rows.Where(row => row.InstallationDuty!.Integration is not null).Select(row =>
            (row.WindowEndUtc, row.InstallationDuty!.Integration!)).ToArray();
        InstallationDutySnapshot? priorConditions = latest?.InstallationDuty;
        if (due)
        {
            var earlier = history.LastOrDefault(row => row.WindowEndUtc <= day.CutoffUtc).Item2;
            var dailyFacts = quality.Read(projects, tasks, day, ct);
            var atCutoff = Project(day.CutoffUtc, dailyFacts, earlier?.Tips.ToDictionary(tip => (tip.Project, tip.Branch)),
                useCurrentRef: day.CutoffUtc == now);
            priorConditions = Store(day, Daily, atCutoff, priorConditions, dailyFacts.Gaps);
            previous = atCutoff.Tips.ToDictionary(tip => (tip.Project, tip.Branch));
            history = [.. history, (day.CutoffUtc, atCutoff)];
        }

        var current = Project(now, facts, previous, useCurrentRef: true);
        var signal = Signal(current, now);
        if (latest?.InstallationDuty?.Integration is not { } old || signal != Signal(old, latest.WindowEndUtc))
            Store(livePeriod, "signal/" + signal, current, priorConditions, facts.Gaps);

        IntegrationPeriod Project(DateTime at, QualityFacts source, Dictionary<(string, string), IntegrationTip>? saved,
            bool useCurrentRef)
        {
            var tips = source.Refs.Select(item =>
            {
                var prior = saved?.GetValueOrDefault((item.Project, item.Branch));
                // Git supplies an observation, not a historical ref log. A
                // later ref change cannot retroactively become the cutoff tip.
                var observed = useCurrentRef ? item : item with { Sha = prior?.Sha };
                return InstallationQuality.Observe(observed, prior, at);
            }).ToArray();
            return new(tips, source.Failures, source.Guards);
        }

        string Signal(IntegrationPeriod projection, DateTime at) => InstallationResearchCards.Hash(string.Join('\n',
            projection.Tips.Select(tip => $"{tip.Project}/{tip.Branch}/{tip.Sha}/{tip.Status}/{tip.Verification?.Id}/{tip.RedSinceUtc:O}/{at - tip.RedSinceUtc > TimeSpan.FromMinutes(120)}")
                .Concat(projection.Failures.Select(failure =>
                    $"{failure.Id}/{failure.LoadLink}/{string.Join(',', failure.Evidence)}"))
                .Concat(projection.Guards.Select(guard => $"{guard.Project}/{guard.Id}/{guard.Sha}"))
                .Order(StringComparer.Ordinal)));

        InstallationDutySnapshot Store(MeasurementPeriod period, string trigger, IntegrationPeriod projection,
            InstallationDutySnapshot? old, IReadOnlyList<string> sourceGaps)
        {
            var rule = InstallationMeasurements.Red;
            var priorSnapshot = rows.LastOrDefault(row => row.InstallationDuty!.Trigger == Daily
                && row.WindowEndUtc == period.Previous(MeasurementCadence.Daily).CutoffUtc)?.InstallationDuty;
            var currentScope = projection.Tips.Select(tip => (tip.Project, tip.Branch)).ToHashSet();
            var prior = priorSnapshot?.Integration is { } earlier &&
                currentScope.SetEquals(earlier.Tips.Select(tip => (tip.Project, tip.Branch)))
                ? priorSnapshot.Goals.SingleOrDefault(goal => goal.Rule == rule) : null;
            MeasurementInput? trend = prior is null ? null : new(prior.Value, prior.Numerator, prior.Denominator,
                prior.Sample, (prior.Status is "met" or "missed") && prior.Coverage == 1, null, prior.Evidence);
            var input = InstallationQuality.Red(period, projection, history, activation.ActivatedAt);
            var goal = InstallationMeasurements.Evaluate(rule, period, now, input, trend);
            var specs = projection.Failures.Select(row => (row.Id, "test-failure", row.Evidence))
                .Concat(projection.Guards.Select(row => ($"guard/{row.Project}/{row.Id}", "guard-failure", row.Evidence)))
                .Concat(projection.Tips.Where(tip => tip.RedSinceUtc is { } red && period.CutoffUtc - red > TimeSpan.FromHours(2))
                    .Select(tip => ($"red/{tip.Project}/{tip.Branch}", "red-tip",
                        (IReadOnlyList<string>)(tip.Verification is { } proof ? [proof.Id] : []))));
            var gaps = sourceGaps.Concat(projection.Tips.Where(tip => tip.Status is "unverified" or "unknown")
                .Select(tip => $"exact-tip-verification/{tip.Project}/{tip.Branch}")).Distinct().ToArray();
            var snapshot = new InstallationDutySnapshot(InstallationMeasurements.Integration, principal, period, trigger,
                gaps.Length == 0 && goal.Status != "unknown" ? "covered" : "partial", gaps, Next(day.CutoffUtc),
                [goal], Findings(old, specs, now)) { Integration = projection };
            Publish(activation, principal, now, snapshot);
            return snapshot;
        }
    }

    private void Publish(TeamMemberActivationV1 activation, string principal, DateTime now, InstallationDutySnapshot snapshot)
        => installation.WithActiveDuty(activation.TeamMemberId, activation.ActivationRevision, principal, current =>
        {
            var receipt = scheduling.RecordInstallationDuty(current, now, snapshot);
            research.Reconcile(receipt, current, now);
            return 0;
        });

    private void ReconcileReservations(IEnumerable<TeamMemberOccurrenceReceipt> rows, TeamMemberActivationV1 activation,
        string principal, DateTime now)
    {
        foreach (var row in rows.Where(row => row.InstallationDuty!.Research.Any(action => action.Status == "reserved")))
            Reconcile(row, activation, principal, now);
    }

    private void Reconcile(TeamMemberOccurrenceReceipt receipt, TeamMemberActivationV1 activation, string principal, DateTime now)
    {
        if (!receipt.InstallationDuty!.Research.Any(row => row.Status == "reserved") &&
            receipt.InstallationDuty.Research.Count == receipt.InstallationDuty.Findings.Count) return;
        installation.WithActiveDuty(activation.TeamMemberId, activation.ActivationRevision, principal, current =>
        {
            research.Reconcile(receipt, current, now);
            return 0;
        });
    }

    private static InstallationFinding[] Findings(InstallationDutySnapshot? previous,
        IEnumerable<(string Condition, string Kind, IReadOnlyList<string> Evidence)> specs, DateTime now)
        => specs.GroupBy(row => row.Condition).Select(group => new InstallationFinding(group.Key, group.First().Kind,
            previous?.Findings.FirstOrDefault(finding => finding.Condition == group.Key)?.OpenedAtUtc ?? now,
            group.SelectMany(row => row.Evidence).Distinct().Take(30).ToArray())).ToArray();

    private IEnumerable<TeamMemberOccurrenceReceipt> Receipts(string duty) =>
        scheduling.Receipts(InstallationModelWatch.ScopeId).Where(row => row.InstallationDuty?.Duty == duty);

    private TeamMemberOccurrenceReceipt[] ForActivation(string duty, TeamMemberActivationV1 activation) =>
        Receipts(duty).Where(row => row.ActivationRevision == activation.ActivationRevision
            && activation.OwnsRecord(row.TeamMemberId, row.InstanceId))
            .OrderBy(row => row.WindowEndUtc).ToArray();

    private (TeamMemberActivationV1 Activation, string Principal)? Active(string role)
    {
        var activation = installation.CurrentActivation(role);
        var principal = security.InstallationTeamMemberPrincipal(role);
        return activation is { State: TeamMemberStates.Active or TeamMemberStates.Shadow } && principal is not null
            ? (activation, principal) : null;
    }

    private static DateTime Next(DateTime cutoff) => MeasurementPeriod.Utc(MeasurementPeriod.Local(cutoff).AddDays(1));
}
