using System.Globalization;
using System.Text;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.Tokens;

namespace AgentStudio.Magazine;

internal sealed record ModelCallUsagePeriod(string Kind, DateOnly Date, string Zone, long FromMs, long UntilMs, long DueMs)
{
    internal static readonly string[] Kinds = ["day", "week"];
    internal string Slug => $"model-usage-{Kind}-{Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}";

    internal static bool ReservedSlug(string slug) => Kinds.Any(kind =>
        slug.StartsWith($"model-usage-{kind}-", StringComparison.Ordinal) &&
        DateOnly.TryParseExact(slug[(13 + kind.Length)..], "yyyy-MM-dd",
            CultureInfo.InvariantCulture, DateTimeStyles.None, out _));

    internal static ModelCallUsagePeriod For(string kind, DateOnly date, TimeZoneInfo zone)
    {
        if (kind == "week") date = date.AddDays(-((int)date.DayOfWeek + 6) % 7);
        var end = date.AddDays(Days(kind));
        long Cutoff(DateOnly day, TimeOnly time) => new DateTimeOffset(UsageCockpitProjection.ToUtc(day.ToDateTime(time), zone))
            .ToUnixTimeMilliseconds();
        return new(kind, date, zone.Id, Cutoff(date, TimeOnly.MinValue), Cutoff(end, TimeOnly.MinValue), Cutoff(end, new(8, 0)));
    }

    internal static int Days(string kind) => kind == "week" ? 7 : 1;

    internal static ModelCallUsagePeriod LatestDue(string kind, DateTimeOffset now, TimeZoneInfo zone)
    {
        var date = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
        var period = For(kind, date.AddDays(-Days(kind)), zone);
        return period.DueMs <= now.ToUnixTimeMilliseconds() ? period : For(kind, period.Date.AddDays(-Days(kind)), zone);
    }
}

internal sealed record ModelCallUsageProject(string Id, ModelCallReportQuery? Query);
internal sealed record ModelCallUsageTopCard(string Project, ModelCallReportCard Card);

internal sealed record ModelCallUsageSnapshot(string Workspace, ModelCallUsagePeriod Period,
    IReadOnlyList<ModelCallUsageProject> Projects)
{
    public ModelCallTotals Totals => Sum(Projects.Select(project => project.Query?.Window.Totals).OfType<ModelCallTotals>());
    public bool Preliminary => Projects.Any(project => project.Query is not { } query
        || query.Window.Explorer!.DetailFromMs > Period.FromMs
        || query.Evidence.Sources.Count == 0
        || query.Evidence.Sources.Any(source => source.LaggingStreams + source.GapStreams + source.RejectedFrames + source.Quarantined > 0)
        || (query.Window.OneShotCoverage?.UsageGaps ?? 0) > 0);

    public IReadOnlyList<ModelCallPointTotal> ProviderPoints => Projects
        .SelectMany(project => project.Query?.Window.Explorer?.ProviderPoints ?? [])
        .GroupBy(point => point.Unit, StringComparer.Ordinal).OrderBy(unit => unit.Key, StringComparer.Ordinal)
        .Select(unit => new ModelCallPointTotal(unit.Key, unit.Sum(point => point.Amount), unit.Sum(point => point.Calls))).ToArray();

    public IReadOnlyList<ModelCallUsageTopCard> TopCards => Projects
        .SelectMany(project => (project.Query?.Evidence.TopCards ?? []).Select(card => new ModelCallUsageTopCard(project.Id, card)))
        .OrderByDescending(entry => entry.Card.Totals.ListUsd).ThenBy(entry => entry.Project, StringComparer.Ordinal)
        .ThenBy(entry => entry.Card.Card, StringComparer.Ordinal).Take(10).ToArray();

    internal static ModelCallTotals Sum(IEnumerable<ModelCallTotals> source) =>
        source.Aggregate(new ModelCallTotals(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, null, WorkCalls: 0), ModelCallTotals.Add);

}

internal static class ModelCallUsageArticle
{
    internal const string Principal = "system:model-call-reports";
    private const int MinimumWaitResponses = 10;
    private const int ProjectDetailsLimit = 6;
    private const int DisplayGroupLimit = 6;

    internal static MagazineUpsertRequest Render(MagazineScope scope, ModelCallUsageSnapshot snapshot, int revision)
    {
        var period = snapshot.Period;
        var title = $"Model usage · {(period.Kind == "day" ? "Daily" : "Weekly")} · {period.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}";
        var body = new StringBuilder();
        void Line(FormattableString line) => body.AppendLine(line.ToString(CultureInfo.InvariantCulture));
        Line($"**Revision {revision} · {(snapshot.Preliminary ? "Preliminary" : "Observed coverage")}**");
        Line($"");
        Line($"Calendar: {Text(period.Zone)}. UTC window: {Utc(period.FromMs):u} inclusive to {Utc(period.UntilMs):u} exclusive.");
        Line($"[Structured snapshot]({ReportLink(scope, snapshot, revision)})");
        Line($"");
        Line($"## Usage and cost");
        var total = snapshot.Totals;
        Line($"{total.Calls:N0} observed requests · {total.Tokens:N0} known tokens · {Usd(total.ListUsd)} priced subtotal.");
        Line($"Price coverage: {total.PricedCalls:N0} of {total.Calls:N0} requests. {total.Calls - total.PricedCalls:N0} unpriced requests, {total.UnpricedTokens:N0} known unpriced tokens and {total.MissingUsage:N0} requests with missing usage.");
        Line($"Fresh input {total.FreshInput:N0} · cache reads {total.CachedInput:N0} · unclassified input {total.UnclassifiedInput:N0} · output {total.Output:N0}.");
        var evidence = snapshot.Projects.Select(project => project.Query?.Evidence).OfType<ModelCallReportEvidence>().ToArray();
        Line($"Reported cache writes {evidence.Sum(item => item.CacheWriteTokens):N0} from {evidence.Sum(item => item.CacheWriteReportedCalls):N0} requests. Cache writes may be an input subset.");
        Line($"Reported reasoning {evidence.Sum(item => item.ReasoningTokens):N0} from {evidence.Sum(item => item.ReasoningReportedCalls):N0} requests, included in output.");
        foreach (var point in snapshot.ProviderPoints)
            Line($"- {point.Amount:0.############################} {Text(point.Unit)} observed across {point.Calls:N0} requests.");
        if (snapshot.ProviderPoints.Count == 0) Line($"Provider points: unavailable.");
        Line($"");
        Line($"## Waiting and repeat evidence");
        Line($"{total.Waits:N0} waiting responses · {total.StatusChecks:N0} status checks · {evidence.Sum(item => item.TechnicalRepeatRuns):N0} runs linked to a technical retry.");
        var cardsWithOneShots = evidence.Sum(item => item.CardsWithOneShots);
        var shots = evidence.Sum(item => item.OneShots);
        var sharedShots = evidence.Sum(item => item.SharedOneShots);
        Line($"{shots:N0} observed one-shot executions. {sharedShots:N0} were shared, and {cardsWithOneShots:N0} cards had attributed one-shots.");
        if (cardsWithOneShots > 0) Line($"Mean per card with one-shots: {(decimal)(shots - sharedShots) / cardsWithOneShots:N2}.");
        Line($"");
        Line($"## Top cards by priced list USD");
        var cards = snapshot.TopCards;
        foreach (var (projectId, card) in cards)
        {
            var project = snapshot.Projects.First(item => item.Id == projectId).Query!;
            var drivers = string.Join(", ", card.LeadingSteps.Select(step => $"{Text(step.Key)} {Usd(step.Totals.ListUsd)}"));
            Line($"- [{Text(card.Card)}]({ExplorerLink(project, period, "step", card: card.Card)}) · {Text(project.Project)} · {Usd(card.Totals.ListUsd)} · {card.Totals.PricedCalls:N0}/{card.Totals.Calls:N0} priced · {card.OneShots:N0} one-shots. Leading steps: {drivers}.");
        }
        if (cards.Count == 0) Line($"No cards with priced requests in the observed scope.");
        Line($"");
        Line($"## Projects and source coverage");
        foreach (var project in snapshot.Projects.Take(ProjectDetailsLimit))
        {
            Line($"");
            Line($"### {(project.Id.Length == 0 ? "Shared workspace work" : Text(project.Id))}");
            if (project.Query is not { } query)
            {
                Line($"Source unavailable. Published totals cover the available projects.");
                continue;
            }

            var counts = query.Window.Totals;
            var coverage = query.Window.Explorer!;
            var label = query.Project.Length == 0 ? "Shared workspace ledger" : $"[Explorer]({ExplorerLink(query, period, "card")})";
            Line($"{label} · ledger snapshot `{Text(coverage.Snapshot)}` · {counts.Calls:N0} requests · {counts.Tokens:N0} known tokens · {Usd(counts.ListUsd)} · {counts.PricedCalls:N0}/{counts.Calls:N0} priced.");
            if (coverage.DetailFromMs > period.FromMs)
                Line($"Retained detail starts at {Utc(coverage.DetailFromMs):u}. Coverage of this window is partial.");
            var receipts = query.Window.OneShotCoverage;
            Line($"Unsplit receipts: {receipts?.TurnReceipts ?? 0:N0} turn, {receipts?.SessionReceipts ?? 0:N0} session and {query.Evidence.UnsplitReviewOrLegacyReceipts:N0} review or legacy. Invocation usage gaps: {receipts?.UsageGaps ?? 0:N0}. Receipt counts use separate source units.");
            if (query.Evidence.Sources.Count == 0)
                Line($"Capture stream lag is unknown.");
            foreach (var source in query.Evidence.Sources.Take(DisplayGroupLimit))
                Line($"- {Text(source.Host)} · {source.Streams:N0} streams · {source.LaggingStreams:N0} behind cutoff · longest open lag {TimeSpan.FromMilliseconds(source.LongestLagMs):g} · {source.GapStreams:N0} with gaps · {source.RejectedFrames:N0} rejected · {source.Quarantined:N0} quarantined · last source {Stamp(source.LastSourceMs)} · last receipt {Stamp(source.LastReceiptMs)}.");
            if (WaitingHotspot(query, period) is { } hotspot)
            {
                Line($"- Waiting and status hotspot · {hotspot.MatchingCalls:N0}/{hotspot.ObservedCalls:N0} observed requests · {hotspot.KnownTokens:N0} known tokens · {hotspot.PricedCalls:N0}/{hotspot.MatchingCalls:N0} priced · threshold {hotspot.Threshold:N0} responses.");
                foreach (var filter in hotspot.Filters)
                    Line($"  - [{filter.Kind}]({filter.Url})");
            }
            foreach (var shotCard in (query.Evidence.OneShotsByCard ?? []).Take(DisplayGroupLimit))
                Line($"- [{Text(shotCard.Card)}]({ExplorerLink(query, period, "step", card: shotCard.Card)}) · {shotCard.Executions:N0} one-shot executions.");
            foreach (var round in query.Evidence.FindingRounds.Take(DisplayGroupLimit))
                Line($"- Finding rounds · {Text(round.Aspect)} · {Text(round.Attribution)} · {round.Rounds:N0} linked rounds · {round.Totals.Calls:N0} requests · {Usd(round.Totals.ListUsd)}.");
            string Label(string text, string dimension, string? value = null) => query.Project.Length == 0
                ? Text(text) : $"[{Text(text)}]({ExplorerLink(query, period, dimension, value)})";
            foreach (var breakdown in query.Evidence.Breakdowns)
            {
                Line($"");
                Line($"**{Label(DimensionLabel(breakdown.Dimension), breakdown.Dimension)}**");
                foreach (var group in breakdown.Groups.Take(DisplayGroupLimit))
                    Line($"- {Label(group.Key, breakdown.Dimension, group.Key)} · {group.Totals.Calls:N0} requests · {group.Totals.Tokens:N0} known tokens · {Usd(group.Totals.ListUsd)} · {group.Totals.PricedCalls:N0}/{group.Totals.Calls:N0} priced.");
                var visible = ModelCallUsageSnapshot.Sum(breakdown.Groups.Take(DisplayGroupLimit).Select(group => group.Totals));
                if (counts.Calls > visible.Calls)
                    Line($"- Other · {counts.Calls - visible.Calls:N0} requests · {counts.Tokens - visible.Tokens:N0} known tokens · {Usd(counts.PricedCalls == visible.PricedCalls ? null : counts.ListUsd - (visible.ListUsd ?? 0))} · {counts.PricedCalls - visible.PricedCalls:N0}/{counts.Calls - visible.Calls:N0} priced.");
            }
        }
        if (snapshot.Projects.Count > ProjectDetailsLimit)
        {
            Line($"");
            Line($"The structured snapshot includes all {snapshot.Projects.Count:N0} projects.");
        }
        Line($"");
        Line($"Capture coverage describes recorded sources. A complete inventory of upstream requests is unavailable.");
        return new(title, "Observed model requests, cost, coverage and waiting evidence.", body.ToString(), "report", null, []);
    }

    internal sealed record HotspotFilter(string Kind, string Url);
    internal sealed record Hotspot(long MatchingCalls, long ObservedCalls, long KnownTokens,
        long PricedCalls, int Threshold, string Snapshot, IReadOnlyList<HotspotFilter> Filters);

    internal static Hotspot? WaitingHotspot(ModelCallReportQuery query, ModelCallUsagePeriod period)
    {
        if (query.Project.Length == 0) return null;
        var waiting = query.Evidence.Breakdowns.First(group => group.Dimension == "kind").Groups
            .Where(group => group.Key is "wait" or "status").ToArray();
        var totals = ModelCallUsageSnapshot.Sum(waiting.Select(group => group.Totals));
        return totals.Calls < MinimumWaitResponses ? null : new(totals.Calls, query.Window.Totals.Calls,
            totals.Tokens, totals.PricedCalls, MinimumWaitResponses, query.Window.Explorer!.Snapshot,
            waiting.Select(group => new HotspotFilter(group.Key, ExplorerLink(query, period, "kind", group.Key))).ToArray());
    }

    private static string DimensionLabel(string value) => value switch
    {
        "cardClass" => "Card class", "step" => "Pipeline step", "host" => "Host", "model" => "Model",
        "level" => "Reasoning level", "cause" => "Run cause", "kind" => "Call kind", _ => value,
    };

    private static string Text(string value) => value.Replace("\r", " ").Replace("\n", " ")
        .Replace("\\", "\\\\").Replace("[", "\\[").Replace("]", "\\]").Replace("`", "\\`")
        .Replace("*", "\\*").Replace("_", "\\_");

    private static DateTime Utc(long ms) => DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime;
    private static string Stamp(long? ms) => ms.HasValue ? Utc(ms.Value).ToString("u", CultureInfo.InvariantCulture) : "unknown";
    private static string Usd(decimal? value) => value?.ToString("'USD '0.00#######", CultureInfo.InvariantCulture) ?? "USD unknown";
    private static string Escape(string value) => Uri.EscapeDataString(value);

    private static string ReportLink(MagazineScope scope, ModelCallUsageSnapshot snapshot, int revision) =>
        FormattableString.Invariant($"/api/workspace/model-calls/reports?workspaceId={Escape(snapshot.Workspace)}&period={snapshot.Period.Kind}&date={snapshot.Period.Date:yyyy-MM-dd}&revision={revision}")
        + (scope.Kind == MagazineScopeKind.Project ? "&project=" + Escape(scope.Id!) : "");

    private static string ExplorerLink(ModelCallReportQuery query, ModelCallUsagePeriod period, string dimension,
        string? value = null, string? card = null)
    {
        var parameters = FormattableString.Invariant($"project={Escape(query.Project)}&from={Utc(period.FromMs):yyyy-MM-ddTHH:mm:ss.fff}&until={Utc(period.UntilMs):yyyy-MM-ddTHH:mm:ss.fff}&group={Escape(dimension)}&rank=usd&snapshot={query.Window.Explorer!.Snapshot}");
        if (card is not null) parameters += "&card=" + Escape(card);
        if (value is not null) parameters += $"&{Escape(dimension)}={Escape(value)}";
        return "/#/workspace/settings/tokens/model-calls&mc=" + Escape(parameters);
    }
}
