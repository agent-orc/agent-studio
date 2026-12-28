using AgentStudio.Deploy;
using AgentStudio.Projects;

namespace AgentStudio.Operator;

/// <summary>One measured value. <see cref="Alarm"/> warns without a target: production does not answer.</summary>
internal sealed record BriefMeasurement(string Id, double? Value)
{
    public string? Environment { get; init; }
    public bool Alarm { get; init; }
}

internal enum VersionEventKind { Live, TakenBack, Check }

/// <summary>Something that happened to a version. <see cref="Minutes"/> is the duration of a check.</summary>
internal sealed record VersionEvent(DateTimeOffset At, VersionEventKind Kind, string Version, double Minutes = 0);

/// <summary>The stored samples of one probe. The primary probe of an environment gives its time to answer.</summary>
internal sealed record ProbeHistory(bool Primary, IReadOnlyList<HealthHourlyAggregate> Hourly, IReadOnlyList<HealthSample> Raw);

/// <summary>
/// Pure arithmetic of the project brief. Every value covers the time before <c>end</c>, so the same
/// functions give the value of now and, from the same evidence, the exact value of a past day.
/// </summary>
internal static class ProjectBriefMeasures
{
    internal static readonly TimeSpan Window = TimeSpan.FromDays(7);
    private const string TelemetryKind = "telemetry";

    internal static IReadOnlyList<BriefMeasurement> Cards(IReadOnlyCollection<TaskCycleTime> finished)
    {
        // A reconstructed completion dates the card but explains neither its time nor its rounds.
        var evidenced = finished.Where(card => card.Stages is not null).ToArray();
        return
        [
            new(BriefNumbers.FinishedCards, finished.Count),
            new(BriefNumbers.StartToFinish, Median(evidenced.Select(card => card.CycleTimeSeconds).OfType<double>()
                .Select(seconds => seconds / 3600))),
            new(BriefNumbers.FirstRound, evidenced.Length == 0 ? null
                : Math.Round(100.0 * evidenced.Count(card => card.BounceRounds == 0) / evidenced.Length, 1)),
        ];
    }

    /// <summary>
    /// The past days whose value is exact: every completion is known and dated by the lane ledger, and the
    /// project already had cards. <paramref name="older"/> says that cards finished before the history.
    /// </summary>
    internal static IEnumerable<(DateOnly Day, IReadOnlyList<BriefMeasurement> Numbers)> PastCards(
        IReadOnlyCollection<TaskCycleTime> history, int unknownCompletions, bool older,
        IEnumerable<(DateOnly Day, DateTimeOffset End)> days)
    {
        // A card without a known completion could belong to any day, so no day is exact then.
        if (unknownCompletions > 0 || history.Count == 0 && !older) yield break;
        var start = older ? DateTime.MinValue : history.Min(card => card.CreatedAt);
        foreach (var (day, end) in days.Where(item => item.End.UtcDateTime > start))
        {
            var finished = history.Where(card => card.CompletedAt < end.UtcDateTime
                && card.CompletedAt >= (end - Window).UtcDateTime).ToArray();
            if (finished.All(card => card.CompletionSource == TaskCycleTimeAnalyzer.LedgerCompletionSource))
                yield return (day, Cards(finished));
        }
    }

    /// <summary>The deployed production environments, and whether every environment could be read.</summary>
    internal static (IReadOnlyList<EnvironmentHealthView> Production, bool Complete) Production(
        IReadOnlyList<EnvironmentHealthView> all)
    {
        // An environment without checks and with an error is a declaration or a state that could not be read.
        static bool Unreadable(EnvironmentHealthView environment) => environment is { Status: "invalid", Checks.Count: 0 };
        return (all.Where(environment => environment.Kind == EnvironmentKinds.Production && !Unreadable(environment)
            && environment.Status != EnvironmentHealthService.NotDeployed).ToArray(), !all.Any(Unreadable));
    }

    /// <summary>Telemetry rules watch load and storage; only the probes say whether somebody gets an answer.</summary>
    internal static IEnumerable<EnvironmentHealthCheckView> Probes(EnvironmentHealthView environment)
        => environment.Checks.Where(check => check.Kind != TelemetryKind);

    /// <summary>True when a production environment is down because of a probe, or of a check that no longer exists.</summary>
    internal static bool Silent(IEnumerable<EnvironmentHealthView> production)
        => production.Any(environment => environment.Status == "down"
            && (Probes(environment).Any(check => check.Status == "down")
                || environment.CurrentIncident is { } open && environment.Checks.All(check => check.Id != open.CheckId)));

    /// <summary>Stored samples give the exact share of a past day, and its latency while the raw samples exist.</summary>
    internal static IEnumerable<(DateOnly Day, IReadOnlyList<BriefMeasurement> Numbers)> PastAnswers(
        IReadOnlyCollection<ProbeHistory> probes, IEnumerable<(DateOnly Day, DateTimeOffset End)> days, DateTimeOffset now)
    {
        foreach (var (day, end) in days)
        {
            var from = end - Window;
            var last = end.AddTicks(-1);
            yield return (day,
            [
                new(BriefNumbers.Answers, Share(probes.Select(probe => HealthSeries.Uptime(
                    probe.Hourly.Where(hour => hour.Hour >= from && hour.Hour < end).ToArray(),
                    probe.Raw.Where(sample => sample.At >= from), last, Window)))),
                // The first raw day can be cut off, so it has no exact median.
                new(BriefNumbers.AnswerTime, end.AddDays(-1) < now - HealthSeries.RawRetention ? null
                    : probes.Where(probe => probe.Primary)
                        .Select(probe => (double?)HealthSeries.Latency(probe.Raw, last, TimeSpan.FromDays(1)).P50Ms).Max()),
            ]);
        }
    }

    internal static double? Share(IEnumerable<double?> shares)
        => shares.Min() is { } lowest ? Math.Round(100 * lowest, 2) : null;

    /// <summary>Empty when nothing ever happened to a version: then nobody measures the stage.</summary>
    internal static IReadOnlyList<BriefMeasurement> Release(IReadOnlyCollection<VersionEvent> events, DateTimeOffset end)
    {
        if (!events.Any(item => item.At <= end)) return [];
        var recent = events.Where(item => item.At > end - Window && item.At <= end).ToArray();
        int Count(VersionEventKind kind) => recent.Where(item => item.Kind == kind).Select(item => item.Version)
            .Distinct(StringComparer.OrdinalIgnoreCase).Count();
        return
        [
            new(BriefNumbers.Versions, Count(VersionEventKind.Live)),
            new(BriefNumbers.TakenBack, Count(VersionEventKind.TakenBack)),
            new(BriefNumbers.VersionCheck, Median(recent.Where(item => item.Kind == VersionEventKind.Check)
                .Select(item => item.Minutes))),
        ];
    }

    /// <summary>The deployments of a project into its production environments.</summary>
    internal static IReadOnlyList<VersionEvent> Events(IReadOnlyList<ReleaseRecord> releases,
        IReadOnlyList<DeploymentRecord> deployments)
    {
        var events = new List<VersionEvent>();
        var kinds = releases.ToDictionary(item => item.Release.Id, item => item.Environments
            .ToDictionary(environment => environment.Id, environment => environment.Kind, StringComparer.Ordinal), StringComparer.Ordinal);
        var live = new HashSet<string>(StringComparer.Ordinal);
        var latest = new Dictionary<(string, string?), string>();
        foreach (var run in deployments.Where(run => run.State == DeploymentStates.Succeeded && run.FinishedAtUtc is not null
                     && kinds.GetValueOrDefault(run.ReleaseId)?.GetValueOrDefault(run.EnvironmentId) == EnvironmentKinds.Production)
                     .OrderBy(run => run.FinishedAtUtc).ThenBy(run => run.Id, StringComparer.Ordinal))
        {
            var at = Utc(run.FinishedAtUtc!.Value);
            var place = (run.EnvironmentId, run.Tenant);
            if (run.Trigger is DeploymentTriggers.Rollback or DeploymentTriggers.AutomaticRollback)
            {
                if (latest.TryGetValue(place, out var bad) && bad != run.ReleaseId)
                    events.Add(new(at, VersionEventKind.TakenBack, bad));
            }
            else if (live.Add(run.ReleaseId)) events.Add(new(at, VersionEventKind.Live, run.ReleaseId));
            latest[place] = run.ReleaseId;
        }
        events.AddRange(deployments.Where(run => run.ReleaseChecks.Count > 0).Select(run => new VersionEvent(
            run.ReleaseChecks.Max(check => check.FinishedAtUtc), VersionEventKind.Check, run.ReleaseId,
            run.ReleaseChecks.Sum(check => (check.FinishedAtUtc - check.StartedAtUtc).TotalMinutes))));
        return events;
    }

    /// <summary>The deploy records of this installation; a record that names a project belongs to that project.</summary>
    internal static IReadOnlyList<VersionEvent> Events(IReadOnlyList<DeployRecord> records)
    {
        var events = new List<VersionEvent>();
        var live = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var record in records.Where(record => record is { Project: null, EndedAtUtc: not null })
                     .OrderBy(record => record.EndedAtUtc))
        {
            var at = record.EndedAtUtc!.Value;
            if (record.Outcome == "succeeded" && live.Add(record.ToCommit))
                events.Add(new(at, VersionEventKind.Live, record.ToCommit));
            if (record.Outcome == "rolled-back") events.Add(new(at, VersionEventKind.TakenBack, record.ToCommit));
            // A deploy that stopped before the switch checked something that never became a version.
            if (record.Rollout?.PreflightSeconds is { } seconds && record.Outcome != "stopped-before-switch")
                events.Add(new(at, VersionEventKind.Check, record.ToCommit, seconds / 60.0));
        }
        return events;
    }

    internal static double? Median(IEnumerable<double> values)
    {
        var sorted = values.Order().ToArray();
        return sorted.Length == 0 ? null : Math.Round(CycleTimeStatistics.Median(sorted), 1);
    }

    private static DateTimeOffset Utc(DateTime value)
        => new(value.Kind == DateTimeKind.Local ? value.ToUniversalTime() : DateTime.SpecifyKind(value, DateTimeKind.Utc));
}
