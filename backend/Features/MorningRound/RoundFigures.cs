using System.Globalization;
using AgentStudio.Cli;
using AgentStudio.Deploy;
using AgentStudio.Operator;
using AgentStudio.Projects;
using AgentStudio.Tokens;

namespace AgentStudio.MorningRound;

/// <summary>
/// The key figure of each role as facts. The definitions are the ones of the page in
/// <c>frontend/src/app/features/sub-apps/morning-round/models/round-figures.ts</c>; change both together. Pure: no I/O, no clock.
/// </summary>
internal static class RoundFigures
{
    /// <summary>The entries behind a figure, as on the page.</summary>
    internal const int MaxRows = 6;
    internal const string ReviewStage = CycleTimeStages.ReviewWait;

    /// <summary>
    /// What waits for the Owner in a group, longest wait first. As on the page (<c>isRoundQuestion</c>), the questions
    /// of the whole workspace, which name no project, count too.
    /// </summary>
    internal static IReadOnlyList<DecisionBriefItem> Waiting(WaitingDecisions waiting, string projectId, string group)
        => waiting.Items.Where(item => item.Group == group
            && (item.Project == projectId || (group == DecisionBriefGroups.Questions && string.IsNullOrEmpty(item.Project))))
            .OrderBy(item => item.WaitingSince).ToArray();

    internal static void Questions(RoundFacts facts, WaitingDecisions waiting, string projectId, TimeZoneInfo zone)
    {
        const string source = "questions";
        var items = Waiting(waiting, projectId, DecisionBriefGroups.Questions);
        facts.Figure("questions.open", source, items.Count, "Questions of this project and of the whole workspace that wait for the Owner.");
        // A date instead of an age: an age would change every day without news.
        if (items.Count > 0)
            facts.Figure("questions.oldest-since", source, Day(items[0].WaitingSince, zone), "The day the oldest open question started to wait.", RoundFactForms.Date);
        if (waiting.Unread > 0)
            facts.Figure("questions.unread-sources", source, waiting.Unread, "Sources of questions over all projects that could not be read, so the number may be too low.");
        foreach (var item in items.Take(MaxRows)) facts.Card(item.CardKey);
    }

    internal static void Deploys(RoundFacts facts, DeployPage<Deployment> succeeded, DeployPage<Deployment> failed)
    {
        const string source = "deploys";
        facts.Figure("deploys.week", source, succeeded.Total + failed.Total, "Finished deploys of the last seven days, failed ones included.");
        facts.Figure("deploys.week-failed", source, failed.Total, "Failed deploys of the last seven days.");
    }

    /// <summary>The newest successful deploy: its version, its cards, its duration and the errors since the switch.</summary>
    internal static void Live(RoundFacts facts, Deployment deployment, Release? release, OperationsMetrics? metrics, TimeZoneInfo zone)
    {
        void Add(string id, string value, string form, string meaning)
            => facts.Add(new("live." + id, RoundSourceKinds.Deploy, deployment.Id, value, form), meaning);
        void Count(string id, double value, string meaning)
            => Add(id, Math.Round(value).ToString(CultureInfo.InvariantCulture), RoundFactForms.Number, meaning);

        var switched = deployment.FinishedAtUtc ?? deployment.CreatedAtUtc;
        Add("environment", deployment.EnvironmentId, RoundFactForms.Text, "The environment of the newest successful deploy.");
        Add("date", Day(switched, zone), RoundFactForms.Date, "The day of the switch to the live version.");
        Add("time", TimeZoneInfo.ConvertTimeFromUtc(switched, zone).ToString("HH:mm", CultureInfo.InvariantCulture), RoundFactForms.Time, "The time of the switch.");
        if (deployment.StartedAtUtc is { } started)
            Count("minutes", Math.Max(0, (switched - started).TotalMinutes), "Minutes the deploy took until the switch.");
        if (release is not null)
        {
            Add("version", release.Version, RoundFactForms.Version, "The live version.");
            Count("cards", release.CardKeys.Count, "Cards in the live version.");
            foreach (var key in release.CardKeys.Take(MaxRows)) facts.Card(key);
        }
        var since = metrics?.Samples.Where(sample => sample.At.UtcDateTime >= switched && sample.Requests is not null).ToArray();
        if (since is { Length: > 0 })
            Count("errors", since.Sum(sample => (sample.ErrorRate ?? 0) * sample.Requests!.Value), "Failed requests since the switch, measured per hour.");
    }

    internal static void Environments(RoundFacts facts, IReadOnlyList<EnvironmentOperationsView> environments, TimeZoneInfo zone)
    {
        const string source = "environments";
        const string running = "running", unknown = "unknown";
        var rows = environments.Select(row => (View: row, State: State(row))).ToArray();
        facts.Figure("environments.total", source, rows.Length, "Declared environments.");
        // Without a single observation there is nothing to count: zero would say that all are down.
        if (rows.Length == 0 || rows.Any(row => row.State != unknown))
            facts.Figure("environments.running", source, rows.Count(row => row.State == running), "Environments that run.");
        facts.Figure("environments.not-observed", source, rows.Count(row => row.State == unknown), "Environments without an observation.");
        foreach (var (view, state) in rows.OrderBy(row => row.State == running).Take(MaxRows))
        {
            var (id, name) = ("environment." + RoundFacts.Part(view.Environment.Id), view.Environment.Name);
            void Add(string part, string value, string form, string meaning)
                => facts.Add(new($"{id}.{part}", RoundSourceKinds.Figure, "environment:" + view.Environment.Id, value, form), $"{name}: {meaning}");
            Add("name", name, RoundFactForms.Text, "its name.");
            Add("state", state, RoundFactForms.Text, "its state.");
            if (view.RuntimeIncident is { } incident)
            {
                Add("incident", incident.Kind, RoundFactForms.Text, "its latest incident.");
                Add("incident-since", Day(incident.StartedAt, zone), RoundFactForms.Date, "the start of that incident.");
                if (incident.EndedAt is { } ended) Add("incident-end", Day(ended, zone), RoundFactForms.Date, "the end of that incident.");
            }
            if (view.Metrics is { DiskBytes: { } used, DiskReservedBytes: > 0 and { } reserved })
                Add("disk", Math.Round(100d * used / reserved).ToString(CultureInfo.InvariantCulture), RoundFactForms.Number, "used disk in percent.");
        }

        static string State(EnvironmentOperationsView row)
            => row.RuntimeIncident is { EndedAt: null } incident ? incident.Kind : row.Observed?.State ?? unknown;
    }

    internal static void Bugs(RoundFacts facts, ProjectBugsResponse answer)
    {
        const string source = "bugs";
        var (first, today) = (answer.Days[0].OpenBugCards, answer.Days[^1].OpenBugCards);
        var recent = answer.Days.SelectMany(day => day.BugCardsOpened.References).ToHashSet(StringComparer.Ordinal);
        facts.Figure("bugs.open", source, today.Count, "Open bug cards.");
        facts.Figure("bugs.open-week-ago", source, first.Count, "Open bug cards a week ago.");
        if (today.Count != first.Count)
            facts.Figure("bugs.change", source, Math.Abs(today.Count - first.Count), today.Count > first.Count
                ? "So many more open bug cards than a week ago." : "So many fewer open bug cards than a week ago.");
        facts.Figure("bugs.reported-week", source, recent.Count, "Bug cards reported in the last seven days.");
        foreach (var key in today.References.OrderByDescending(recent.Contains).Take(MaxRows)) facts.Card(key);
    }

    internal static void Review(RoundFacts facts, ProjectCycleTimeResponse answer)
    {
        const string source = "review";
        var stage = answer.Aggregates.First(row => row.Stage == ReviewStage);
        facts.Figure("review.cards", source, stage.Count, "Finished cards of the last seven days that waited for their review.");
        if (stage.P50 is { } median)
            facts.Figure("review.median", source, Amount(median), "Median wait of these cards between the end of coding and the review.", RoundFactForms.Text);
        var longest = answer.Tasks.Where(task => task.Stages?.ReviewWait > 0).OrderByDescending(task => task.Stages!.ReviewWait).Take(MaxRows).ToArray();
        for (var index = 0; index < longest.Length; index++)
        {
            var (key, wait) = (longest[index].TaskKey, Amount(longest[index].Stages!.ReviewWait));
            facts.Card(key);
            if (index == 0) facts.Figure("review.longest", source, wait, $"The longest of these waits, card {key}.", RoundFactForms.Text);
            else facts.Figure("review.wait." + RoundFacts.Part(key), source, wait, $"The wait of card {key}.", RoundFactForms.Text);
        }
    }

    internal static void Accept(RoundFacts facts, WaitingDecisions waiting, string projectId)
    {
        var items = Waiting(waiting, projectId, DecisionBriefGroups.Accept);
        facts.Figure("review.owner", "review", items.Count, "Cards that wait for the Owner to accept them.");
        foreach (var item in items.Take(MaxRows)) facts.Card(item.CardKey);
    }

    /// <summary>The weekly window over all models of each subscription; the figure is the one that is used most.</summary>
    internal static bool Quota(RoundFacts facts, IReadOnlyList<UsageCli> clis, IReadOnlyDictionary<UsageCliWindow, double> expected, DateTime now, TimeZoneInfo zone)
    {
        const string source = "quota";
        var rows = clis.Select(cli => (Cli: cli, Week: WeekOf(cli)))
            .Where(row => row.Week is { UsedPct: not null } && !row.Cli.Suspicious && string.IsNullOrEmpty(row.Week.SuspiciousReason))
            .OrderByDescending(row => Math.Round(row.Week!.UsedPct!.Value, MidpointRounding.AwayFromZero)).ToArray();
        if (rows.Length == 0) return false;
        for (var index = 0; index < Math.Min(rows.Length, MaxRows); index++)
        {
            var (cli, week) = rows[index];
            // The most used subscription is the figure of the page; the others follow with their number in this order.
            var prefix = index == 0 ? "quota" : $"quota.{RoundFacts.Part(cli.CliId)}-{index + 1}";
            facts.Figure(prefix + ".name", source, cli.CliId, "The subscription of the following values.", RoundFactForms.Text);
            facts.Figure(prefix + ".used", source, Percent(week!.UsedPct!.Value), "Measured: used part of this week's quota in percent.");
            // An older reading stays useful as long as the text can say when it was taken, as on the page.
            if (cli.FetchedAt is { } fetched && (cli.ProbeFailedAt is not null || Utc(fetched).AddSeconds(cli.TtlSeconds) < now))
                facts.Figure(prefix + ".measured-date", source, Day(fetched, zone), "The day of this measurement. It is not a current one.", RoundFactForms.Date);
            if (expected.TryGetValue(week, out var projected))
                facts.Figure(prefix + ".expected", source, Percent(projected), "Calculated: expected use at the reset in percent.");
            if (week.ResetAtUtc is { } reset)
            {
                facts.Figure(prefix + ".reset-date", source, Day(reset, zone), "The day the quota resets.", RoundFactForms.Date);
                facts.Figure(prefix + ".reset-time", source, TimeZoneInfo.ConvertTimeFromUtc(Utc(reset), zone)
                    .ToString("HH:mm", CultureInfo.InvariantCulture), "The time of the reset.", RoundFactForms.Time);
            }
        }
        return true;

        static string Percent(double value) => Math.Round(value, MidpointRounding.AwayFromZero).ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>The week over all models; the buckets of single models do not count.</summary>
    internal static UsageCliWindow? WeekOf(UsageCli cli)
    {
        bool Has(UsageCliWindow window, string word) => window.Label.Contains(word, StringComparison.OrdinalIgnoreCase);
        var weeks = cli.Windows.Where(window => Has(window, "week") && !Has(window, "spark") && !Has(window, "fable")).ToArray();
        return weeks.FirstOrDefault(window => Has(window, "all")) ?? weeks.FirstOrDefault();
    }

    /// <summary>An amount of time in its largest useful unit, for example 7.1 h.</summary>
    internal static string Amount(double seconds)
    {
        var minutes = Math.Max(0, seconds) / 60;
        var (value, unit) = minutes < 59.5 ? (Math.Round(minutes, MidpointRounding.AwayFromZero), "min")
            : minutes < 48 * 60 ? (Math.Round(minutes / 6, MidpointRounding.AwayFromZero) / 10, "h")
            : (Math.Round(minutes / 144, MidpointRounding.AwayFromZero) / 10, "d");
        return value.ToString(CultureInfo.InvariantCulture) + " " + unit;
    }

    internal static string Day(DateTime utc, TimeZoneInfo zone)
        => TimeZoneInfo.ConvertTimeFromUtc(Utc(utc), zone).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static DateTime Utc(DateTime time) => time.Kind == DateTimeKind.Local ? time.ToUniversalTime() : DateTime.SpecifyKind(time, DateTimeKind.Utc);
}
