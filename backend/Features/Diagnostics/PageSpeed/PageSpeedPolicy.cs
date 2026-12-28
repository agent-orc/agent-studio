using System.Globalization;
using System.Text.Json;
using AgentStudio.Deploy;

namespace AgentStudio.Diagnostics;

internal sealed record PageSpeedLimits(double ReadableSeconds, double IdleMainThreadSeconds, double DataMegabytes);

/// <summary>A measured page. <see cref="Route"/> can hold <c>{project}</c>, <c>{runningCard}</c> or <c>{finishedCard}</c>.</summary>
internal sealed record PageSpeedPage(string Id, string Title, string Route, int Width);

/// <summary>
/// The pages, their limits and every rule over measured values (AGT-5639). The numbers live in
/// <c>backend/Policies/page-speed.v1.json</c>. Pure: no clock, file or browser.
/// </summary>
internal sealed record PageSpeedPolicy(PageSpeedLimits Limits, IReadOnlyList<PageSpeedPage> Pages)
{
    internal const string Within = "within";
    internal const string Over = "over";
    internal const string NotMeasured = "not-measured";
    private const string Resource = "Policies.page-speed.v1.json";

    internal static PageSpeedPolicy Load()
    {
        using var stream = typeof(PageSpeedPolicy).Assembly.GetManifestResourceStream(Resource)
            ?? throw new InvalidOperationException($"The page speed policy {Resource} is missing.");
        return JsonSerializer.Deserialize<PageSpeedPolicy>(stream, JsonSerializerOptions.Web)
            ?? throw new InvalidOperationException("The page speed policy is empty.");
    }

    /// <summary>
    /// The last successful deploy of Studio when it has no measurement yet. Records without a
    /// project are Studio's own deploys; an app deploy does not change these pages.
    /// </summary>
    internal static PageSpeedDeploy? Due(IReadOnlyList<DeployRecord> deploys, IReadOnlyList<PageSpeedMeasurement> history)
    {
        var latest = deploys.Where(row => row.Project is null && row.Outcome == "succeeded" && row.EndedAtUtc is not null)
            .MaxBy(row => row.EndedAtUtc);
        return latest is null || history.Any(item => item.Deploy.Id == latest.Id
                || item.Deploy.CompletedAtUtc >= latest.EndedAtUtc) ? null
            : new(latest.Id, latest.Version, latest.ToCommit, latest.EndedAtUtc!.Value);
    }

    /// <summary>The better of the runs value by value, so a busy server does not count as a slow page.</summary>
    internal static PageSpeedValues? Better(IReadOnlyList<PageSpeedValues> runs) => runs.Count == 0 ? null : new(
        runs.Min(run => run.ReadableSeconds), runs.Min(run => run.LoadMainThreadSeconds),
        runs.Min(run => run.IdleMainThreadSeconds), runs.Min(run => run.HeapBytes), runs.Min(run => run.Requests),
        runs.Min(run => run.DataBytes), runs.MinBy(run => run.DataBytes)!.Largest);

    internal bool IsOver(PageSpeedValues values) => Metrics(values, null).Any(metric => metric.Over);

    internal IReadOnlyList<PageSpeedMetric> Metrics(PageSpeedValues? values, PageSpeedValues? previous) =>
    [
        Metric("readable", "s", Limits.ReadableSeconds, values?.ReadableSeconds, previous?.ReadableSeconds),
        Metric("idle-main-thread", "s", Limits.IdleMainThreadSeconds, values?.IdleMainThreadSeconds, previous?.IdleMainThreadSeconds),
        Metric("data", "MB", Limits.DataMegabytes, values?.DataBytes / 1e6, previous?.DataBytes / 1e6),
    ];

    private static PageSpeedMetric Metric(string id, string unit, double limit, double? value, double? previous) =>
        new(id, unit, value, limit, previous, value - previous, value > limit);

    /// <summary>One row per page of the latest measurement; <paramref name="history"/> is newest first.</summary>
    internal IReadOnlyList<PageSpeedRow> Rows(IReadOnlyList<PageSpeedMeasurement> history, string emptyReason) => Pages.Select(page =>
    {
        var result = history.Count == 0 ? null : Result(history[0], page);
        var earlier = history.Skip(1).FirstOrDefault(measurement => Result(measurement, page)?.Values is not null);
        var previous = earlier is null ? null : Result(earlier, page)!.Values;
        var state = result?.Values is not { } values ? NotMeasured : IsOver(values) ? Over : Within;
        return new PageSpeedRow(page.Id, page.Title, result?.Route, state,
            state != NotMeasured ? null : result?.Reason ?? (history.Count == 0 ? emptyReason : "The page was not part of this measurement."),
            Metrics(result?.Values, previous), result?.Values, earlier?.Deploy);
    }).ToArray();

    /// <summary>
    /// The pages that are over a limit now and were within it before, one crossing per page and
    /// deploy. A crossing keeps its deploy until the value is back within the limit. A deploy that
    /// did not measure the page changes nothing, and a value that was always over the limit has no
    /// crossing. Each limit counts for itself, so a page with too much data still reports that it
    /// also became slow.
    /// </summary>
    internal IReadOnlyList<PageSpeedCrossing> Crossings(IReadOnlyList<PageSpeedMeasurement> history) => Pages.SelectMany(page =>
    {
        var measured = history.Select(measurement => (Measurement: measurement, Result(measurement, page)?.Values))
            .Where(row => row.Values is not null).ToArray();
        // One line per deploy, newest first, each with the values of the deploy before it.
        var lines = measured.Select((row, index) => Metrics(row.Values, measured.ElementAtOrDefault(index + 1).Values)).ToArray();
        return Enumerable.Range(0, Metrics(null, null).Count)
            .Select(metric => (Metric: metric, Over: lines.TakeWhile(line => line[metric].Over).Count()))
            .Where(run => run.Over > 0 && run.Over < lines.Length)
            .GroupBy(run => run.Over - 1, run => lines[run.Over - 1][run.Metric])
            .Select(crossing => new PageSpeedCrossing(page, measured[crossing.Key].Measurement, crossing.ToArray()));
    }).ToArray();

    /// <summary>Both values of every limit the page broke, for example <c>readable after 2.6 s, before 1.8 s, limit 2 s</c>.</summary>
    internal static string Describe(PageSpeedCrossing crossing) => string.Join("; ", crossing.Metrics
        .Select(metric => $"{Label(metric.Id)} {Number(metric.Value)} {metric.Unit}, before {Number(metric.Previous)} {metric.Unit}, limit {Number(metric.Limit)} {metric.Unit}"));

    private static string Label(string metric) => metric switch
    {
        "readable" => "readable after",
        "idle-main-thread" => "main thread busy in 10 idle seconds",
        _ => "data",
    };

    private static string Number(double? value) => value?.ToString("0.##", CultureInfo.InvariantCulture) ?? "";

    private static PageSpeedPageResult? Result(PageSpeedMeasurement measurement, PageSpeedPage page) =>
        measurement.Pages.FirstOrDefault(result => result.Page == page.Id);
}
