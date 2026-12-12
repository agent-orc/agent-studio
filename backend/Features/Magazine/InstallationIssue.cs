using System.Globalization;
using System.Text;
using AgentStudio.DecisionRecords;
using AgentStudio.Operator;
using AgentStudio.TeamMembers;
using AgentStudio.TaskServer;

namespace AgentStudio.Magazine;

internal sealed record InstallationEdition(bool Weekly, DateOnly Date)
{
    internal string Slug => $"installation-{WeeklyIssueComposer.Id(Date, !Weekly)}";
    internal DateTime DueUtc => MeasurementPeriod.Utc(Date.ToDateTime(Weekly ? new(11, 0) : new(9, 30)));
    internal MeasurementPeriod Period
    {
        get
        {
            var end = Date.ToDateTime(Weekly ? TimeOnly.MinValue : new(9, 0));
            var cutoff = MeasurementPeriod.Utc(end);
            return new(MeasurementPeriod.Utc(end.AddDays(Weekly ? -7 : -1)), cutoff, cutoff);
        }
    }

    internal static InstallationEdition LatestDue(DateTime now, bool weekly)
    {
        var local = MeasurementPeriod.Local(now);
        var date = DateOnly.FromDateTime(local);
        if (weekly) date = date.AddDays(-((int)date.DayOfWeek + 6) % 7);
        var edition = new InstallationEdition(weekly, date);
        return edition.DueUtc <= now ? edition : edition with { Date = date.AddDays(weekly ? -7 : -1) };
    }

    internal DateTime Next(bool weekly)
    {
        var edition = LatestDue(DueUtc, weekly);
        return (edition with { Date = edition.Date.AddDays(weekly ? 7 : 1) }).DueUtc;
    }

    internal static bool Reserved(string slug) => Parse(slug) is not null;

    internal static InstallationEdition? Parse(string slug)
    {
        var weekly = slug.StartsWith("installation-weekly-", StringComparison.Ordinal);
        var prefix = weekly ? "installation-weekly-" : "installation-daily-";
        return slug.StartsWith(prefix, StringComparison.Ordinal)
            && DateOnly.TryParseExact(slug[prefix.Length..], "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var date) && (!weekly || date.DayOfWeek == DayOfWeek.Monday)
            ? new(weekly, date) : null;
    }
}

internal sealed record InstallationIssueGoal(string Role, InstallationTeamGoal Goal, DateTime? FirstMissUtc,
    int MissedCutoffs, decimal? PreviousValue);

internal sealed record InstallationIssueCost(string Role, string Duty, int Receipts, long Tokens, double PricedUsd, int MissingPrice);

internal sealed record InstallationIssueRoute(string Receipt, string Disposition, DateTime AtUtc);

internal sealed record InstallationIssue(InstallationEdition Edition, InstallationIssueGoal[] Goals,
    InstallationRecordedDecision[] Recorded, InstallationDecision[] Open, string? DeskReceipt,
    bool JournalComplete, string[] Gaps, InstallationIssueCost[] Costs,
    InstallationIssueRoute[] Routes, OperatorJournalArticle[] Articles)
{
    public IReadOnlyList<TeamChangeStory> TeamChanges { get; init; } = [];

    internal static InstallationIssue Compose(InstallationEdition edition, IReadOnlyList<TeamMemberOccurrenceReceipt> receipts,
        IReadOnlyList<InstallationRecordedDecision> journal, bool journalComplete,
        IReadOnlyList<(MagazineArticleHead Head, IReadOnlyList<MagazineRevision> Revisions)> articles,
        InstallationIssue? previous)
    {
        var period = edition.Period;
        var ordered = receipts.Where(row => row.InstallationDuty is not null || row.ModelWatch is not null)
            .OrderByDescending(row => row.WindowEndUtc).ThenByDescending(row => row.CreatedAtUtc)
            .ThenBy(row => row.Key, StringComparer.Ordinal).ToArray();
        // Producers use cutoff timestamps. A receipt can arrive later and still cover the same period.
        var window = ordered.Where(row => row.WindowEndUtc > period.StartUtc && row.WindowEndUtc <= period.CutoffUtc).ToArray();
        var comparison = period.Previous(edition.Weekly ? MeasurementCadence.Weekly : MeasurementCadence.Daily);
        var gaps = new List<string>();
        var goals = new List<InstallationIssueGoal>();
        var costs = new List<InstallationIssueCost>();
        foreach (var role in InstallationAssignments.Roles)
        foreach (var duty in InstallationTeam.DutyIds(role))
        {
            var rows = window.Where(row => row.RoleId == role && InstallationTeam.DutyId(row) == duty).ToArray();
            var latest = rows.FirstOrDefault();
            var title = InstallationTeam.DutyTitle(duty);
            if (latest is null) gaps.Add($"{title} has no receipt in this period.");
            foreach (var gap in (latest?.InstallationDuty?.CoverageGaps ?? latest?.ModelWatch?.CoverageGaps ?? []))
                gaps.Add($"{title}: {gap}");

            var prior = ordered.Where(row => row.RoleId == role && InstallationTeam.DutyId(row) == duty
                && row.WindowEndUtc > comparison.StartUtc && row.WindowEndUtc <= comparison.CutoffUtc).ToArray();
            var earlier = InstallationTeam.Goals(duty, prior, comparison.CutoffUtc).ToLookup(goal => goal.Id);
            foreach (var goal in InstallationTeam.Goals(duty, rows, period.CutoffUtc))
            {
                var misses = rows.SelectMany(row => row.InstallationDuty?.Goals ?? [])
                    .Where(measurement => measurement.Rule.Id == goal.Id && measurement.Rule.Version == goal.Rule.Version
                        && measurement.Status == "missed").DistinctBy(measurement => measurement.Period.CutoffUtc).ToArray();
                var first = goal.Measurement?.Status == "missed"
                    ? FirstDetection(goal, ordered, latest, misses) : (DateTime?)null;
                var baseline = earlier[goal.Id].FirstOrDefault()?.Measurement;
                var comparable = goal.Measurement is { Coverage: { } coverage } current
                    && baseline is { Coverage: { } priorCoverage }
                    && coverage >= goal.Rule.MinimumCoverage && priorCoverage >= goal.Rule.MinimumCoverage
                    && current.Sample >= goal.Rule.MinimumSample && baseline.Sample >= goal.Rule.MinimumSample
                    && current.Status != "unknown" && baseline.Status != "unknown"
                    && current.Rule.Version == baseline.Rule.Version
                    && current.Period.Provisional == baseline.Period.Provisional;
                // Keep one normalized row per rule with its source receipt and target revision.
                goals.Add(new(role, goal, first, misses.Length, comparable ? baseline?.Value : null));
            }
            var billed = ordered.Where(row => row.RoleId == role && InstallationTeam.DutyId(row) == duty &&
                period.Contains(row.FinishedAtUtc ?? row.CreatedAtUtc)).ToArray();
            costs.Add(new(role, duty, rows.Length, billed.Sum(row => row.Tokens),
                billed.Sum(row => row.CostUsd ?? 0), billed.Count(row => row.Tokens > 0 && row.CostUsd is null)));
        }

        // The outstanding-choices section is a snapshot of the desk at the edition's deadline.
        // Changes in the live queue do not rewrite that historical view.
        var decision = ordered.FirstOrDefault(row => row.CreatedAtUtc <= edition.DueUtc
            && row.CreatedAtUtc >= edition.DueUtc.AddHours(-2) && row.InstallationDuty?.Decisions is not null);
        var pending = previous is { DeskReceipt: not null } ? previous.Open : decision?.InstallationDuty?.Decisions?.Open.ToArray() ?? [];
        var deskReceipt = previous?.DeskReceipt ?? decision?.Key;
        if (deskReceipt is null) gaps.Add("No decision desk receipt was recorded before the publication deadline.");

        var recorded = journal.Where(row => period.Contains(row.AtUtc))
            .Concat(previous?.Recorded ?? [])
            .GroupBy(row => row.ReceiptId ?? FormattableString.Invariant($"cursor:{row.Cursor}"), StringComparer.Ordinal)
            .Select(group => group.FirstOrDefault(row => row.Article is not null) ?? group.First())
            .OrderBy(row => row.AtUtc).ThenBy(row => row.Cursor).ToArray();
        var references = articles.SelectMany(row => row.Revisions
                .Where(revision => revision.Kind is "report" or "decision-brief"
                    && (revision.At > period.StartUtc && revision.At <= period.CutoffUtc
                        || window.Any(receipt => receipt.ModelWatch is not null
                            && InstallationModelWatch.Slug(receipt) == row.Head.Slug && revision.Revision == 1)))
                .Select(revision => new OperatorJournalArticle(row.Head.Scope, row.Head.Slug, revision.Revision)))
            .Concat(recorded.Select(row => row.Article).OfType<OperatorJournalArticle>())
            .Concat(previous?.Articles ?? []).Distinct()
            .OrderBy(row => row.Scope, StringComparer.Ordinal).ThenBy(row => row.Slug, StringComparer.Ordinal)
            .ThenBy(row => row.Revision).ToArray();
        var routes = window.Where(row => row.ModelWatch is not null).Select(row =>
            new InstallationIssueRoute(row.Key, row.ModelWatch!.RouteDisposition, row.CreatedAtUtc)).ToArray();
        return new(edition, goals.OrderBy(row => Priority(row.Goal)).ThenByDescending(row => row.MissedCutoffs)
            .ThenBy(row => row.Goal.Id, StringComparer.Ordinal).ToArray(), recorded, pending, deskReceipt,
            journalComplete || previous?.JournalComplete == true, gaps.Distinct().ToArray(), costs.ToArray(), routes, references);
    }

    private static DateTime FirstDetection(InstallationTeamGoal goal, TeamMemberOccurrenceReceipt[] ordered,
        TeamMemberOccurrenceReceipt? latest, MeasurementSnapshot[] misses)
    {
        var series = ordered.Where(row => row.RoleId == goal.Rule.Owner && InstallationTeam.DutyId(row) == goal.Duty
                && row.WindowEndUtc <= latest?.WindowEndUtc)
            .SelectMany(row => row.InstallationDuty?.Goals ?? [])
            .Where(item => item.Rule.Id == goal.Id && item.Rule.Version == goal.Rule.Version)
            .TakeWhile(item => item.Status == "missed");
        return series.Concat(misses).Select(item => item.ObservedAtUtc)
            .DefaultIfEmpty(goal.Measurement!.ObservedAtUtc).Min();
    }

    internal MagazineUpsertRequest Render(int revision, DateTime now, string teamMember, InstallationIssue? prior)
    {
        var title = FormattableString.Invariant($"Installation {(Edition.Weekly ? "weekly" : "daily")} issue · {Edition.Date:yyyy-MM-dd}");
        var body = new StringBuilder();
        void Line(FormattableString line) => body.AppendLine(line.ToString(CultureInfo.InvariantCulture));
        void Row(FormattableString line)
        {
            // Reserve room for the remaining section headings and the structured evidence link.
            if (body.Length < 50_000) Line(line);
        }
        if (prior is not null)
        {
            Line($"Correction recorded {now:u}. [Original issue]({ArticleLink("installation", Edition.Slug, 1)}) · [Prior revision]({ArticleLink("installation", Edition.Slug, revision - 1)}).");
            foreach (var update in Goals.Where(row => row.Goal.ReceiptKey is not null && !prior.Goals.Any(old =>
                old.Goal.Id == row.Goal.Id && old.Goal.ReceiptKey == row.Goal.ReceiptKey)))
                Row($"- Revised measurement for {Text(update.Goal.Title)} · {Number(update.Goal.Measurement?.Value)} · coverage {Coverage(update.Goal.Measurement?.Coverage)}. {ReceiptLink(update.Role, update.Goal.ReceiptKey!)}");
        }
        Line($"UTC period {Edition.Period.StartUtc:u} to {Edition.Period.CutoffUtc:u}. [Issue evidence and measurements](/api/magazine/installation/{Edition.Slug}/issue-evidence?revision={revision}).");
        Line($"");
        Line($"## Team changes");
        foreach (var change in TeamChanges)
            Line($"- [{Text(change.Title)}](/#/decisions/{Uri.EscapeDataString(change.Id)}) · USD {change.WeeklyCostChangeUsd:0.######} per week.");
        if (TeamChanges.Count == 0) Line($"No team changes in this period.");
        Line($"");
        Line($"## Missed and unmeasurable goals");
        var misses = Goals.Where(row => Priority(row.Goal) < 2 || row.MissedCutoffs > 0).ToArray();
        foreach (var row in misses)
        {
            var goal = row.Goal;
            var firstMiss = row.FirstMissUtc is { } first ? first.ToString("u", CultureInfo.InvariantCulture) : "unknown";
            var evidence = goal.ReceiptKey is { } receipt ? ReceiptLink(row.Role, receipt) : "Receipt unavailable.";
            Row($"- **{Text(goal.Title)}** · {goal.Measurement?.Status ?? "unknown"} · actual {Number(goal.Measurement?.Value)} {Text(goal.Rule.Unit)} · target {Number(goal.Rule.Target)} · coverage {Coverage(goal.Measurement?.Coverage)} · first detection {firstMiss}. {evidence}");
            if (Edition.Weekly)
                Row($"  - Missed measured cutoffs {row.MissedCutoffs}. Prior comparable value {Number(row.PreviousValue)}. Change {Number(goal.Measurement?.Value - row.PreviousValue)}.");
        }
        if (misses.Length == 0) Line($"No missed or unmeasurable goals were identified in the available receipts.");
        Line($"");
        Line($"## Decisions taken");
        foreach (var decision in Recorded)
        {
            var receipt = decision.ReceiptId is { } id
                ? $"[Receipt {Text(id)}](/?decisionProject={Uri.EscapeDataString(decision.Project)}&decisionReceipt={Uri.EscapeDataString(id)}#/decision-desk)"
                : $"[Journal entry {decision.Cursor}](/api/operator/log?kind=decided&after={decision.Cursor - 1})";
            Row($"- {decision.AtUtc:u} · {Text(decision.OccurrenceId ?? decision.Project)} · {Text(decision.Choice ?? "Recorded disposition")} · recorded effect {Text(decision.Effect ?? "unavailable")}. {receipt}");
        }
        if (Recorded.Length == 0) Line($"No decisions were recorded in the available journal for this period.");
        if (!JournalComplete) Line($"Decision journal coverage is partial.");
        Line($"");
        Line($"## Route dispositions and verified effects");
        foreach (var group in Routes.GroupBy(row => row.Disposition))
            Row($"- {Text(group.Key)} · {group.Count()} observations. {ReceiptLink(InstallationModelWatch.RoleId, group.First().Receipt)}");
        if (!Routes.Any(row => row.Disposition is "verified" or "reverted"))
            Line($"No verified route change or rollback was recorded in the available receipts.");
        Line($"");
        Line($"## Open human choices");
        Line($"[Open the decision desk](/#/decision-desk) · {Open.Length} pending at publication.");
        if (DeskReceipt is { } desk) Line($"{ReceiptLink(InstallationChiefOfStaff.Role, desk)}");
        foreach (var item in Open.OrderBy(row => row.Severity == "critical" ? 0 : row.Urgent ? 1 : 2))
            Row($"- {Text(item.Project is null ? item.Id : $"{item.Project} · {item.Id}")} · {item.Severity} · {Text(item.Action)} · recommendation {Text(item.Recommendation ?? "unavailable")} · due {item.Deadline?.ToString("u", CultureInfo.InvariantCulture) ?? "unavailable"}.");
        Line($"");
        Line($"## Duty gaps, costs and next commitments");
        foreach (var gap in Gaps) Row($"- {Text(gap)}");
        foreach (var cost in Costs)
            Row($"- {Text(cost.Role)} · {Text(InstallationTeam.DutyTitle(cost.Duty))} · {cost.Receipts} receipts · {cost.Tokens} tokens · USD {cost.PricedUsd:0.00} priced · {cost.MissingPrice} missing prices.");
        Line($"Editor usage was zero. The next daily and weekly deadlines are {Edition.Next(false):u} and {Edition.Next(true):u}.");
        Line($"");
        Line($"## Versioned articles");
        foreach (var article in Articles)
            Row($"- [{Text(article.Scope)}/{Text(article.Slug)}@{article.Revision}]({ArticleLink(article.Scope, article.Slug, article.Revision)})");
        return new(title, "Installation goals, decisions, verified effects and duty coverage.",
            body.ToString(), "report", "Chief of staff",
            TeamChanges.Take(MagazineLimits.MaxSources).Select(change => new MagazineSource("decision", change.Id)).ToArray(),
            teamMember, InstallationChiefOfStaff.Role);
    }

    private static int Priority(InstallationTeamGoal goal) => goal.Measurement?.Status switch
    {
        "missed" => 0,
        "met" or "in-progress" => 2,
        _ => 1,
    };

    private static string Text(string value) => OperatorCoordinationStore.Redact(value).Replace('\r', ' ').Replace('\n', ' ')
        .Replace("\\", "\\\\").Replace("[", "\\[").Replace("]", "\\]").Replace("`", "\\`")
        .Replace("*", "\\*").Replace("<", "&lt;").Replace(">", "&gt;");

    private static string Number(decimal? value) => value?.ToString("0.##", CultureInfo.InvariantCulture) ?? "unknown";
    private static string Coverage(decimal? value) => value?.ToString("P0", CultureInfo.InvariantCulture) ?? "unknown";
    private static string ReceiptLink(string role, string key) =>
        $"[Team member receipt](/api/team-members/installation/team/{Uri.EscapeDataString(role)}/receipt?key={Uri.EscapeDataString(key)})";
    private static string ArticleLink(string scope, string slug, int revision) =>
        $"/#/magazine/{Uri.EscapeDataString(scope)}/{Uri.EscapeDataString(slug)}/{revision}";
}
