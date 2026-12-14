namespace AgentStudio.TeamMembers;

public enum MeasurementReducer { Ratio, Median, Maximum, Count }
public enum MeasurementComparator { AtMost, AtLeast }
public enum MeasurementCadence { Daily, Weekly }

public sealed record MeasurementRule(string Id, int Version, string Owner, string FactSource,
    string Population, MeasurementReducer Reducer, MeasurementComparator Comparator, decimal? Target,
    string Unit, MeasurementCadence Cadence, decimal MinimumCoverage, int MinimumSample);

public sealed record MeasurementPeriod(DateTime StartUtc, DateTime EndUtc, DateTime CutoffUtc)
{
    public bool Provisional => CutoffUtc < EndUtc;
    public bool Contains(DateTime at) => at >= StartUtc && at < CutoffUtc;

    private static readonly TimeZoneInfo Zone = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");

    internal static DateTime Local(DateTime utc) => TimeZoneInfo.ConvertTimeFromUtc(utc, Zone);
    internal static DateTime Utc(DateTime local) =>
        TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), Zone);

    internal static DateTime DailyCutoff(DateTime utc)
    {
        var local = Local(utc);
        var cutoff = local.Date.AddHours(9);
        return Utc(local < cutoff ? cutoff.AddDays(-1) : cutoff);
    }

    internal static MeasurementPeriod DayEnding(DateTime cutoff) =>
        new(Utc(Local(cutoff).AddDays(-1)), cutoff, cutoff);

    internal static MeasurementPeriod Week(DateTime asOf)
    {
        var local = Local(asOf);
        var monday = local.Date.AddDays(-(((int)local.DayOfWeek + 6) % 7)).AddHours(9);
        if (local < monday) monday = monday.AddDays(-7);
        return new(Utc(monday), Utc(monday.AddDays(7)), asOf);
    }

    internal MeasurementPeriod Previous(MeasurementCadence cadence)
    {
        var days = cadence == MeasurementCadence.Daily ? -1 : -7;
        return new(Utc(Local(StartUtc).AddDays(days)), Utc(Local(EndUtc).AddDays(days)),
            Utc(Local(CutoffUtc).AddDays(days)));
    }
}

public sealed record MeasurementSnapshot(MeasurementRule Rule, MeasurementPeriod Period, DateTime ObservedAtUtc,
    decimal? Value, decimal? Numerator, int Denominator, int Sample, int Missing, decimal? Coverage,
    decimal? DistanceToTarget, string Status, decimal? Trend, IReadOnlyList<string> Evidence);

internal sealed record MeasurementInput(decimal? Value, decimal? Numerator, int Population, int Sample,
    bool SourceComplete, decimal? ProvenBound, IReadOnlyList<string> Evidence)
{
    internal decimal? Coverage => Population == 0 ? null : (decimal)Sample / Population;

    internal bool Comparable(MeasurementRule rule) => SourceComplete && Sample >= rule.MinimumSample
        && Coverage >= rule.MinimumCoverage && Value.HasValue;
}

internal static class InstallationMeasurements
{
    internal const string Efficiency = "spend-efficiency";
    internal const string Decisions = "decisions";
    internal const string Integration = "integration-tests";
    internal const string CostRole = InstallationModelWatch.RoleId;
    internal const string QualityRole = "quality-lead";
    internal const string OperationsRole = "operations-warden";
    internal const string Hosts = "hosts";
    internal const string SecurityBackup = "security-backup";
    internal const string StandardModel = "gpt-6.2-sol";
    internal const string StandardEffort = "medium";

    internal static readonly MeasurementRule Waits = new("repeated-wait-calls", 1, CostRole,
        "model-call and process receipts", "Unique provider invocations in the installation",
        MeasurementReducer.Ratio, MeasurementComparator.AtMost, 5, "percent", MeasurementCadence.Weekly, .90m, 1);

    internal static readonly MeasurementRule Tokens = new("tokens-per-delivered-card", 1, CostRole,
        "task history, attempts and token receipts", "Delivered cards of one mode",
        MeasurementReducer.Median, MeasurementComparator.AtMost, null, "tokens", MeasurementCadence.Weekly, .90m, 10);

    internal static readonly MeasurementRule Red = new("integration-red-age", 1, QualityRole,
        "integration refs and exact-tip verification", "Registered active integration refs",
        MeasurementReducer.Maximum, MeasurementComparator.AtMost, 120, "minutes", MeasurementCadence.Daily, 1, 1);

    internal static readonly MeasurementRule HostCoverage = new("fresh-host-intervals", 1, OperationsRole,
        "registered hosts, heartbeat and role capabilities", "Expected host intervals",
        MeasurementReducer.Ratio, MeasurementComparator.AtLeast, 99, "percent", MeasurementCadence.Weekly, 1, 1);

    internal static readonly MeasurementRule CriticalFindings = new("critical-overdue-findings", 1, OperationsRole,
        "IAM security posture", "Unresolved critical security findings",
        MeasurementReducer.Count, MeasurementComparator.AtMost, 0, "findings", MeasurementCadence.Daily, 1, 1);

    internal static readonly MeasurementRule RestoreAge = new("isolated-restore-age", 1, OperationsRole,
        "Operations backup assurance", "Successful isolated data and key recovery drills",
        MeasurementReducer.Maximum, MeasurementComparator.AtMost, 30, "days", MeasurementCadence.Daily, 1, 1);

    internal static readonly MeasurementRule DecisionAge = new("urgent-decisions-overdue", 1, InstallationAssignments.Chief,
        "Decision desk occurrences", "Open urgent human decisions",
        MeasurementReducer.Count, MeasurementComparator.AtMost, 0, "decisions", MeasurementCadence.Daily, 1, 1);

    internal static readonly IReadOnlyList<MeasurementRule> Catalogue =
        [Waits, Tokens, Red, HostCoverage, CriticalFindings, RestoreAge, DecisionAge];

    internal static MeasurementSnapshot Evaluate(MeasurementRule rule, MeasurementPeriod period,
        DateTime observed, MeasurementInput current, MeasurementInput? previous = null)
    {
        bool Breaches(decimal value) => rule.Comparator == MeasurementComparator.AtMost
            ? value > rule.Target : value < rule.Target;
        var comparable = current.Comparable(rule);
        var value = current.Value;
        string status;
        if (current.ProvenBound is { } bound && Breaches(bound)) status = "missed";
        else if (!current.SourceComplete) status = "unknown";
        else if (current.Population == 0) status = "no-observations";
        else if (!comparable) status = "unknown";
        else if (rule.Target is null) status = "collecting-data";
        else if (period.Provisional) status = "in-progress";
        else status = Breaches(value!.Value) ? "missed" : "met";

        return new(rule, period, observed, value, current.Numerator, current.Population, current.Sample,
            current.Population - current.Sample, current.Coverage, value - rule.Target, status,
            comparable && previous?.Comparable(rule) == true ? value - previous.Value : null, current.Evidence);
    }

    internal static decimal? Median(IEnumerable<long> values)
    {
        var sorted = values.Order().ToArray();
        var n = sorted.Length;
        return n == 0 ? null : ((decimal)sorted[(n - 1) / 2] + sorted[n / 2]) / 2;
    }
}
