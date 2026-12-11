namespace AgentStudio.TeamMembers;

public sealed record WardenHandoff(string Condition, string Kind, string Owner, string Summary,
    DateTime OpenedAtUtc, IReadOnlyList<string> Evidence);

public sealed class InstallationOperationsDuty(InstallationModelWatch installation, TeamMemberSchedulingService scheduling,
    InstallationOperationsSources sources)
{
    internal static readonly TimeSpan Interval = TimeSpan.FromMinutes(15);
    internal static DateTime Slot(DateTime at) => at.AddTicks(-(at.Ticks % Interval.Ticks));
    private const string IntervalTrigger = "interval";

    internal async Task SweepAsync(TeamMemberActivationV1 activation, string principal, CancellationToken ct)
    {
        var rows = scheduling.Receipts(InstallationModelWatch.ScopeId)
            .Where(row => row.ActivationRevision == activation.ActivationRevision
                && activation.OwnsRecord(row.TeamMemberId, row.InstanceId) && row.InstallationDuty is not null)
            .OrderBy(row => row.WindowEndUtc).ToArray();
        var hostRows = rows.Where(row => row.InstallationDuty!.Duty == InstallationMeasurements.Hosts).ToArray();
        var securityRows = rows.Where(row => row.InstallationDuty!.Duty == InstallationMeasurements.SecurityBackup).ToArray();
        var previousSecurity = securityRows.LastOrDefault(row => row.InstallationDuty!.Trigger != "daily")?.InstallationDuty;
        var hostRead = sources.HostsAsync(ct);
        var securityRead = sources.SecurityBackupAsync(previousSecurity?.SecurityBackup, ct);
        await Task.WhenAll(hostRead, securityRead);

        ObserveHosts(await hostRead);
        ObserveSecurity(await securityRead);

        void ObserveHosts(WardenHosts facts)
        {
            var now = facts.ObservedAtUtc;
            var slot = Slot(now);
            var latest = hostRows.LastOrDefault(row => row.InstallationDuty!.Trigger != "daily")?.InstallationDuty;
            // A failed registry read still shows the last roster, with no implied fresh samples.
            if (!facts.RegistryRead && latest?.Hosts is { } lastRoster)
                facts = facts with { Hosts = lastRoster.Hosts.Select(host => host with
                {
                    Executors = host.Executors.Select(row => row with
                    {
                        Heartbeat = "unknown", Capability = "unknown", Disk = "unknown", Memory = "unknown",
                        Filesystems = [], MemoryUsedPercent = null, SwapBytesPerSecond = null, LoadPerCore = null,
                        LoadHeld = false, AdmissionAutomaticallyHeld = false,
                    }).ToArray(),
                }).ToArray() };

            var handoffs = HostHandoffs(facts, latest?.Handoffs ?? []);
            var current = InstallationMeasurements.Evaluate(InstallationMeasurements.HostCoverage,
                MeasurementPeriod.Week(now), now,
                HostInput(MeasurementPeriod.Week(now), hostRows, facts, activation.ActivatedAt),
                HostInput(MeasurementPeriod.Week(now).Previous(MeasurementCadence.Weekly), hostRows, facts, activation.ActivatedAt));
            var cutoff = MeasurementPeriod.DailyCutoff(now);
            if (cutoff > activation.ActivatedAt && !HasPeriod(hostRows, cutoff, "daily"))
            {
                var week = MeasurementPeriod.Week(cutoff);
                if (week.StartUtc == cutoff)
                    week = MeasurementPeriod.Week(cutoff.AddTicks(-1)) with { CutoffUtc = cutoff };
                var prior = week.Previous(MeasurementCadence.Weekly);
                var goal = InstallationMeasurements.Evaluate(InstallationMeasurements.HostCoverage, week, now,
                    HostInput(week, hostRows, facts, activation.ActivatedAt),
                    HostInput(prior, hostRows, facts, activation.ActivatedAt));
                var saved = hostRows.Where(row => row.InstallationDuty!.Trigger != "daily")
                    .Select(row => row.InstallationDuty!.Hosts!).LastOrDefault(row => row.ObservedAtUtc <= cutoff);
                var dailyGaps = new List<string>();
                if (saved is null || cutoff - saved.ObservedAtUtc > Interval) dailyGaps.Add("host-observation-at-cutoff");
                if (goal.Status == "unknown") dailyGaps.Add("expected-host-intervals");
                Publish(Make(InstallationMeasurements.Hosts, MeasurementPeriod.DayEnding(cutoff), "daily", now,
                    dailyGaps, [goal], [], saved, null), now);
            }

            var gaps = new List<string>();
            if (!facts.RegistryRead) gaps.Add("host-registry");
            if (!facts.LeasesRead) gaps.Add("coding-lease-deadlines");
            gaps.AddRange(facts.LeaseCoverageGaps);
            if (facts.Hosts.SelectMany(row => row.Executors).Any(row => !row.Retired &&
                (row.Capability == "unknown" || row.Heartbeat == "unknown" || row.Disk == "unknown" || row.Memory == "unknown")))
                gaps.Add("host-telemetry-or-capability");
            if (current.Status == "unknown") gaps.Add("expected-host-intervals");
            var trigger = ObservationTrigger(hostRows, slot, now, HostState(latest?.Hosts), HostState(facts)!);
            if (trigger is not null)
                Publish(Make(InstallationMeasurements.Hosts, new(slot, slot.Add(Interval), trigger == IntervalTrigger ? slot : now),
                    trigger, now, gaps, [current], handoffs, facts, null), now);
        }

        void ObserveSecurity(WardenSecurityBackup facts)
        {
            var now = facts.ObservedAtUtc;
            var slot = Slot(now);
            var cutoff = MeasurementPeriod.DailyCutoff(now);
            var day = MeasurementPeriod.DayEnding(cutoff);
            if (cutoff > activation.ActivatedAt && !HasPeriod(securityRows, cutoff, "daily"))
            {
                var saved = securityRows.Where(row => row.InstallationDuty!.Trigger != "daily")
                    .Select(row => row.InstallationDuty!.SecurityBackup!).LastOrDefault(row => row.ObservedAtUtc <= cutoff);
                var at = saved is not null && cutoff - saved.ObservedAtUtc <= Interval ? AtCutoff(saved, cutoff) : null;
                var previous = securityRows.LastOrDefault(row => row.InstallationDuty!.Trigger == "daily"
                    && row.WindowEndUtc == day.Previous(MeasurementCadence.Daily).CutoffUtc)?.InstallationDuty?.SecurityBackup;
                Publish(Make(InstallationMeasurements.SecurityBackup, day, "daily", now, SecurityGaps(at),
                    SecurityGoals(day, now, at, previous), [], null, at), now);
            }

            var handoffs = SecurityHandoffs(facts, previousSecurity?.Handoffs ?? []);
            var trigger = ObservationTrigger(securityRows, slot, now, SecurityState(previousSecurity?.SecurityBackup), SecurityState(facts)!);
            if (trigger is null) return;
            var period = new MeasurementPeriod(day.CutoffUtc, NextDay(day.CutoffUtc), now);
            Publish(Make(InstallationMeasurements.SecurityBackup,
                period with { CutoffUtc = trigger == IntervalTrigger ? slot : now }, trigger, now, SecurityGaps(facts),
                SecurityGoals(period, now, facts), handoffs, null, facts), now);
        }

        InstallationDutySnapshot Make(string duty, MeasurementPeriod period, string trigger, DateTime now,
            IReadOnlyList<string> gaps, IReadOnlyList<MeasurementSnapshot> goals,
            IReadOnlyList<WardenHandoff> handoffs, WardenHosts? hosts, WardenSecurityBackup? security)
            => new(duty, principal, period, trigger, gaps.Count == 0 ? "covered" : "partial", gaps,
                duty == InstallationMeasurements.Hosts ? Slot(now).Add(Interval) : NextDay(MeasurementPeriod.DailyCutoff(now)),
                goals, handoffs.Select(handoff => new InstallationFinding(handoff.Condition, handoff.Kind,
                    handoff.OpenedAtUtc, handoff.Evidence)).ToArray())
            { Hosts = hosts, SecurityBackup = security, Handoffs = handoffs };

        void Publish(InstallationDutySnapshot snapshot, DateTime now) =>
            installation.WithActiveDuty(activation.TeamMemberId, activation.ActivationRevision, principal,
                current => scheduling.RecordInstallationDuty(current, now, snapshot));
    }

    private static bool HasPeriod(IEnumerable<TeamMemberOccurrenceReceipt> rows, DateTime cutoff, string trigger)
        => rows.Any(row => row.WindowEndUtc == cutoff && row.InstallationDuty!.Trigger == trigger);

    private static string? ObservationTrigger(IEnumerable<TeamMemberOccurrenceReceipt> rows,
        DateTime slot, DateTime now, string? previous, string current)
    {
        if (!HasPeriod(rows, slot, IntervalTrigger)) return IntervalTrigger;
        if (previous == current) return null;
        var trigger = "signal/" + InstallationResearchCards.Hash(current);
        return HasPeriod(rows, now, trigger) ? null : trigger;
    }

    private static DateTime NextDay(DateTime cutoff) => MeasurementPeriod.Utc(MeasurementPeriod.Local(cutoff).AddDays(1));

    internal static MeasurementInput HostInput(MeasurementPeriod period, IReadOnlyList<TeamMemberOccurrenceReceipt> rows,
        WardenHosts current, DateTime activatedAt)
    {
        var observed = rows.Where(row => row.InstallationDuty!.Trigger != "daily")
            .Select(row => (row.Key, Facts: row.InstallationDuty!.Hosts!)).Append((Key: "current-host-registry", Facts: current))
            .Where(row => row.Facts.ObservedAtUtc <= period.CutoffUtc).OrderBy(row => row.Facts.ObservedAtUtc).ToArray();
        var slots = observed.ToLookup(row => Slot(row.Facts.ObservedAtUtc));
        var roster = observed.Where(row => row.Facts.RegistryRead).SelectMany(row =>
            row.Facts.Hosts.SelectMany(host => host.Executors.Select(executor => (host.Id, executor,
                row.Facts.ObservedAtUtc))))
            .GroupBy(row => (Host: row.Id, Executor: row.executor.Id))
            .Select(group =>
            {
                var first = group.First();
                var last = group.Last();
                var retirement = last.executor.Retired
                    ? group.Reverse().TakeWhile(row => row.executor.Retired).Last().ObservedAtUtc : (DateTime?)null;
                return (group.Key.Host, group.Key.Executor, first.executor.RegisteredAtUtc, Retirement: retirement);
            }).ToArray();
        var expected = 0;
        var known = 0;
        var healthy = 0;
        var evidence = new List<string>();
        var complete = period.StartUtc >= activatedAt;
        for (var slot = period.StartUtc; slot.Add(Interval) <= period.CutoffUtc; slot += Interval)
        {
            var sample = slots[slot].LastOrDefault();
            if (sample.Facts?.RegistryRead != true) complete = false;
            foreach (var host in roster.Where(row => row.RegisteredAtUtc < slot.Add(Interval)
                    && !(row.Retirement <= slot)).GroupBy(row => row.Host))
            {
                expected++;
                var hostSample = sample.Facts?.Hosts.FirstOrDefault(row => row.Id == host.Key);
                if (sample.Facts?.RegistryRead != true || hostSample is null) continue;
                var executors = host.Select(expectedExecutor =>
                    hostSample.Executors.FirstOrDefault(row => row.Id == expectedExecutor.Executor)).ToArray();
                var met = executors.All(row => row is { Retired: false, Heartbeat: "fresh", Capability: "fresh" });
                var failed = executors.Any(row => row is { Retired: false }
                    && (row.Heartbeat == "stale" || row.Capability is "stale" or "unavailable"));
                if (met || failed) known++;
                if (met) healthy++;
                evidence.Add(sample.Key);
            }
        }
        return new(known == 0 ? null : 100m * healthy / known, healthy, expected, known, complete,
            complete && expected > 0 ? (decimal?)(100m * (healthy + expected - known) / expected) : null,
            evidence.Distinct().TakeLast(30).ToArray());
    }

    internal static MeasurementSnapshot[] SecurityGoals(MeasurementPeriod period, DateTime now,
        WardenSecurityBackup? data, WardenSecurityBackup? prior = null)
        =>
        [
            InstallationMeasurements.Evaluate(InstallationMeasurements.CriticalFindings, period, now,
                Critical(data), prior is null ? null : Critical(prior)),
            InstallationMeasurements.Evaluate(InstallationMeasurements.RestoreAge, period, now,
                Drill(data?.RestoreDrill), prior is null ? null : Drill(prior.RestoreDrill)),
        ];

    private static MeasurementInput Critical(WardenSecurityBackup? data)
    {
        var critical = (data?.Findings ?? []).Where(row => row.Severity == "critical").ToArray();
        var overdue = critical.Where(row => row.Overdue).ToArray();
        var complete = data?.SecurityComplete == true;
        return new(data?.SecurityRead == true ? overdue.Length : null, overdue.Length, Math.Max(1, critical.Length),
            data?.SecurityRead != true ? 0 : critical.Length == 0 ? 1 : critical.Count(row => row.DueAtUtc is not null),
            complete, overdue.Length, overdue.Select(row => row.Id).ToArray());
    }

    private static MeasurementInput Drill(WardenAssurance? drill)
        => new(drill?.AgeHours / 24m, null, 1, drill?.VerifiedAtUtc is null ? 0 : 1,
            drill?.Complete == true || drill?.State == "current",
            drill?.State == "none" ? InstallationMeasurements.RestoreAge.Target + 1 : drill?.State == "overdue" ? drill.AgeHours / 24m : null,
            drill?.Evidence is { } id ? [id] : []);

    private static WardenSecurityBackup AtCutoff(WardenSecurityBackup facts, DateTime cutoff) => facts with
    {
        Findings = facts.Findings.Select(finding => finding with { Overdue = finding.DueAtUtc < cutoff }).ToArray(),
        OffHostCopy = AgeAt(facts.OffHostCopy, cutoff, facts.CopyMaximumAgeHours),
        RestoreDrill = AgeAt(facts.RestoreDrill, cutoff, 30 * 24),
    };

    private static IReadOnlyList<string> SecurityGaps(WardenSecurityBackup? facts)
    {
        if (facts is null) return ["security-backup-observation-at-cutoff"];
        var gaps = new List<string>();
        if (!facts.SecurityComplete) gaps.Add("iam-security-findings");
        if (facts.Findings.Any(row => row.Severity == "critical" && row.DueAtUtc is null)) gaps.Add("critical-finding-sla");
        if (!facts.OffHostCopy.Complete) gaps.Add("verified-off-host-copy");
        if (!facts.RestoreDrill.Complete) gaps.Add("isolated-restore-drill");
        if (!facts.Storage.Observed) gaps.Add("structure-backup-coverage");
        return gaps;
    }

    private static string? HostState(WardenHosts? facts) => facts is null ? null : string.Join('\n',
        facts.Hosts.SelectMany(host => host.Executors.Select(row =>
            $"{host.Id}/{row.Id}/{row.Retired}/{row.Heartbeat}/{row.Capability}/{row.Disk}/{row.Memory}/{row.LoadHeld}/{row.AdmissionAutomaticallyHeld}"))
            .Concat(facts.Stalls.Select(row => $"{row.Host}/{row.Id}/{row.State}"))
            .Append($"{facts.RegistryRead}/{facts.LeasesRead}"));

    private static string? SecurityState(WardenSecurityBackup? facts) => facts is null ? null : string.Join('\n',
        facts.Findings.Select(row => $"{row.Id}/{row.Severity}/{row.DueAtUtc:O}/{row.Overdue}").Order(StringComparer.Ordinal)
            .Append($"{facts.SecurityComplete}/{facts.OffHostCopy.State}/{facts.OffHostCopy.Evidence}/{facts.RestoreDrill.State}/{facts.RestoreDrill.Evidence}/{facts.Storage}"));

    internal static IReadOnlyList<WardenHandoff> HostHandoffs(WardenHosts facts, IReadOnlyList<WardenHandoff> previous)
    {
        var open = new List<WardenHandoff>();
        foreach (var host in facts.Hosts)
        {
            var roles = host.Executors.Where(row => !row.Retired).ToArray();
            var stalled = facts.Stalls.Where(row => row.Host == host.Id).ToArray();
            var conditions = roles.SelectMany(row => new[]
                {
                    row.Heartbeat == "stale" ? "stale heartbeat" : null,
                    row.Capability is "stale" or "unavailable" ? "capability unavailable" : null,
                    row.Disk is "warning" or "critical" ? "disk pressure" : null,
                    row.Memory == "pressure" ? "memory pressure" : null,
                    row.LoadHeld ? "admission load hold" : null,
                    row.AdmissionAutomaticallyHeld ? "automatic admission drain" : null,
                }).OfType<string>().Distinct().ToArray();
            if (conditions.Length == 0 && stalled.Length == 0) continue;
            var oldest = roles.Where(row => row.Heartbeat == "stale").Select(row => row.HeartbeatAtUtc).Min();
            var age = oldest.HasValue ? $" Oldest stale heartbeat {oldest:O}." : "";
            open.Add(new("host/" + host.Id, "host-posture", "Fleet operator",
                $"{host.Id}: {string.Join(", ", conditions.Concat(stalled.Select(row => row.State)).Distinct())}.{age}"
                + $" Heartbeat limit {facts.HeartbeatLimitMinutes} min, memory limit {facts.MemoryLimit:g}%."
                + $" Critical disk limit {facts.DiskThresholds.CriticalFreePercent:g}% or {facts.DiskThresholds.CriticalFreeBytes} bytes.",
                facts.ObservedAtUtc, stalled.Select(row => InstallationResearchCards.Hash(row.Id)).ToArray()));
        }
        foreach (var group in facts.Stalls.Where(stall => facts.Hosts.All(host => host.Id != stall.Host)).GroupBy(row => row.Host))
            open.Add(new("host/" + group.Key, "host-posture", "Fleet operator", $"{group.Key}: lease stall needs inspection.",
                facts.ObservedAtUtc, group.Select(row => InstallationResearchCards.Hash(row.Id)).ToArray()));
        var incompleteHosts = facts.Hosts.Where(host => host.Executors.Any(row => !row.Retired &&
            (row.Capability == "unknown" || row.Heartbeat == "unknown" || row.Disk == "unknown" || row.Memory == "unknown")))
            .Select(row => "host/" + row.Id).ToHashSet(StringComparer.Ordinal);
        return Reconcile(open, previous, handoff => !facts.RegistryRead || !facts.LeasesRead || incompleteHosts.Contains(handoff.Condition));
    }

    internal static IReadOnlyList<WardenHandoff> SecurityHandoffs(WardenSecurityBackup facts, IReadOnlyList<WardenHandoff> previous)
    {
        var open = facts.Findings.Select(row => new WardenHandoff("finding/" + row.Id, "security-finding", row.Owner,
            $"Open {row.Severity} security finding. First observed {row.FirstSeenAtUtc:O}."
            + (row.DueAtUtc is { } due ? $" SLA due {due:O}." : " SLA deadline unavailable."),
            facts.ObservedAtUtc, [row.Id])).ToList();
        AddAssurance("off-host-copy", facts.OffHostCopy, "Verify the off-host archive and record the result.");
        AddAssurance("isolated-restore", facts.RestoreDrill, "Plan an isolated restore drill and record data and key recovery.");
        if (facts.Storage.WithoutCopy > 0)
            open.Add(new("backup/coverage", "backup-coverage", "Operations",
                $"{facts.Storage.WithoutCopy} observed data locations have no backup source or git remote.", facts.ObservedAtUtc, []));
        return Reconcile(open, previous, handoff => handoff.Kind == "security-finding" && !facts.SecurityComplete
            || handoff.Condition == "backup/coverage" && !facts.Storage.Observed);

        void AddAssurance(string key, WardenAssurance assurance, string next)
        {
            if (assurance.State != "current")
                open.Add(new("backup/" + key, key, "Operations", $"Backup assurance is {assurance.State}. {next}",
                    facts.ObservedAtUtc, assurance.Evidence is { } id ? [id] : []));
        }
    }

    private static WardenHandoff[] Reconcile(IEnumerable<WardenHandoff> open, IReadOnlyList<WardenHandoff> prior,
        Func<WardenHandoff, bool> keepOnMissing)
    {
        var current = open.Select(row => prior.FirstOrDefault(previous => previous.Condition == row.Condition) is { } saved
            ? row with { OpenedAtUtc = saved.OpenedAtUtc } : row).ToDictionary(row => row.Condition, StringComparer.Ordinal);
        return current.Values.Concat(prior.Where(row => !current.ContainsKey(row.Condition) && keepOnMissing(row))).ToArray();
    }

    private static WardenAssurance AgeAt(WardenAssurance proof, DateTime cutoff, double limit)
    {
        if (proof.VerifiedAtUtc is not { } verified) return proof;
        var hours = (decimal)(cutoff - verified).TotalHours;
        return proof with { AgeHours = hours, State = hours <= (decimal)limit ? "current" : proof.Complete ? "overdue" : "unknown" };
    }
}
