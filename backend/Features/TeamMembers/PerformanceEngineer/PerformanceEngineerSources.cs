using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentStudio.Deploy;
using AgentStudio.Diagnostics;
using AgentStudio.Operator;
using AgentStudio.Registry;
using AgentStudio.Shared;

namespace AgentStudio.TeamMembers;

/// <summary>
/// The reading material and the wake of the Performance engineer (AGT-5640): the measurements of
/// the last ten deploys from <see cref="PageSpeedHistory"/> and the last finished deploy of Studio.
/// </summary>
public sealed partial class PerformanceEngineerSources
{
    internal const string DeploysRef = "page-speed:deploys";
    internal const string DeployRolledBack = "deploy.rolled-back";
    internal const int Deploys = 10;

    /// <summary>The measurement starts within a minute after a deploy and takes about four; a failing one must not hold the session for good.</summary>
    internal static readonly TimeSpan MeasurementWait = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan WakeWithin = TimeSpan.FromDays(7);

    private readonly PageSpeedHistory _history;
    private readonly PageSpeedPolicy _policy;
    private readonly Func<bool> _setUp;
    private readonly Func<IReadOnlyList<DeployRecord>> _deploys;
    private readonly Func<ProjectRecord?> _studio;

    internal PerformanceEngineerSources(PageSpeedHistory history, PageSpeedPolicy policy, Func<bool> setUp,
        Func<IReadOnlyList<DeployRecord>> deploys, Func<ProjectRecord?> studio)
        => (_history, _policy, _setUp, _deploys, _studio) = (history, policy, setUp, deploys, studio);

    /// <summary>
    /// The last finished deploy of Studio itself. A successful one waits for its measurement, so the
    /// session reads the values of that deploy. An app deploy does not change the pages of Studio.
    /// </summary>
    internal TeamMemberTrigger? DeployTrigger(IReadOnlyList<ProjectRecord> projects, DateTime now)
    {
        if (Studio(projects) is not { } studio || LastFinished() is not { } deploy) return null;
        var ended = deploy.EndedAtUtc!.Value.UtcDateTime;
        if (ended > now || ended < now - WakeWithin) return null;
        var succeeded = deploy.Outcome == "succeeded";
        if (succeeded && now - ended < MeasurementWait && _setUp()
            && Measurements()?.Any(item => item.Deploy.Id == deploy.Id) != true) return null;
        return new(ended, succeeded ? OperatorDecisionTypes.DeployCompleted : DeployRolledBack,
            "deploy-record:" + deploy.Id, Project: studio.DisplayName);
    }

    /// <summary>One source per page over the last ten deploys, and the short version the report starts with.</summary>
    internal DepartmentMeasurements Read(IReadOnlyList<ProjectRecord> projects)
    {
        if (Studio(projects) is not { } studio)
            return Missing(null, "Only the pages of Studio itself are measured, so there are no values for this project.");
        if (Measurements() is not { } stored)
            return Missing(studio, "The stored page speed measurements could not be read, so there are no values.");
        var history = stored.Take(Deploys).ToArray();
        if (history.Length == 0)
            return Missing(studio, _setUp() ? "No deploy was measured yet, so there are no values."
                : "The page speed measurement is not set up, so there are no values.");

        var rows = _policy.Rows(history, "").OrderByDescending(row => row.State == PageSpeedPolicy.Over)
            .ThenByDescending(row => row.Values?.ReadableSeconds ?? -1).ToArray();
        var measured = rows.Where(row => row.Values is not null).ToArray();
        var deploy = SentencePart(history[0].Deploy.Name);
        var overview = Source(studio, DeploysRef, Overview(history), measured.Length > 0);
        var pages = rows.Select(row => Source(studio, "page-speed:" + row.Id, Page(row, history),
            history.Any(item => Result(item, row.Id)?.Values is not null))).ToArray();
        if (measured.Length == 0)
            return new(overview, EmptyFigures(history.Length),
                $"No page could be measured after {deploy}, so there are no current values.") { Details = pages };

        var within = rows.Count(row => row.State == PageSpeedPolicy.Within);
        var slowest = measured.MaxBy(row => row.Values!.ReadableSeconds)!;
        var gap = rows.Length - measured.Length;
        var shortVersion = $"{within} of {rows.Length} pages are within their limits after {deploy}"
            + (gap == 0 ? "" : $", {gap} not measured")
            + $"; the slowest is {slowest.Title}, readable after {Number(slowest.Values!.ReadableSeconds)} s.";
        IReadOnlyList<TeamMemberFigureDraft> figures =
        [
            new("Pages within their limits", within, "pages", DeploysRef),
            new("Pages over a limit", measured.Length - within, "pages", DeploysRef),
            new("Pages not measured", gap, "pages", DeploysRef),
            new("Slowest page readable after", slowest.Values.ReadableSeconds, "s", DeploysRef),
            new("Most data of one page", Math.Round(measured.Max(row => row.Values!.DataBytes) / 1e6, 2), "MB", DeploysRef),
        ];
        return within == rows.Length ? new(overview, figures) { Details = pages, GoodReason = shortVersion }
            : new(overview, figures, shortVersion) { Details = pages };
    }

    private DepartmentMeasurements Missing(ProjectRecord? studio, string reason)
        => new(Source(studio, DeploysRef, reason, false), EmptyFigures(0), reason);

    private IReadOnlyList<TeamMemberFigureDraft> EmptyFigures(int deploys) =>
    [
        new("Pages with a limit", _policy.Pages.Count, "pages", DeploysRef),
        new("Pages measured", 0, "pages", DeploysRef),
        new("Deploys read", deploys, "deploys", DeploysRef),
    ];

    private static TeamMemberGroundsSourceV1 Source(ProjectRecord? studio, string reference, string summary, bool measured)
        => new(reference, PerformanceEngineerRole.PageKind, studio?.DisplayName, 100, summary, measured) { Area = PerformanceEngineerRole.Area };

    private string Overview(IReadOnlyList<PageSpeedMeasurement> history)
    {
        var last = LastFinished();
        return "Measured deploys, newest first: "
            + string.Join("; ", history.Select((item, index) => FormattableString.Invariant(
                $"d{index + 1} = {SentencePart(item.Deploy.Name)}, {item.Deploy.CompletedAtUtc.UtcDateTime:yyyy-MM-dd HH:mm} UTC"))) + ". "
            + (last is null || history.Any(item => item.Deploy.Id == last.Id) ? ""
                : $"The last finished deploy, {SentencePart(last.Id)} ({last.Outcome}), has no measurement. ")
            + $"Limits of every page: readable {Number(_policy.Limits.ReadableSeconds)} s, "
            + $"main thread idle {Number(_policy.Limits.IdleMainThreadSeconds)} s, data {Number(_policy.Limits.DataMegabytes)} MB. "
            + "Columns of a page: deploy | readable after, s | main thread while loading, s | main thread in 10 idle seconds, s"
            + " | heap, MB | requests | unpacked data, MB | largest API answers, kB.";
    }

    private static string Page(PageSpeedRow row, IReadOnlyList<PageSpeedMeasurement> history)
    {
        var paths = new List<string>();
        var lines = history.Select((item, index) =>
        {
            var deploy = $"d{index + 1} | ";
            if (Result(item, row.Id) is not { Values: { } values })
                return deploy + "not measured: " + Cut(Result(item, row.Id)?.Reason ?? "the page was not part of this measurement", 100);
            var largest = values.Largest.Select(answer =>
            {
                if (!paths.Contains(answer.Path)) paths.Add(answer.Path);
                return $"p{paths.IndexOf(answer.Path) + 1} {Number(answer.Bytes / 1e3)}";
            });
            return deploy + string.Join(" | ", Number(values.ReadableSeconds), Number(values.LoadMainThreadSeconds),
                Number(values.IdleMainThreadSeconds), Number(values.HeapBytes / 1e6), Number(values.Requests),
                Number(values.DataBytes / 1e6), string.Join(", ", largest));
        }).ToArray();
        var over = row.Metrics.Where(metric => metric.Over)
            .Select(metric => $"{metric.Id} {Number(metric.Value!.Value)} {metric.Unit}, limit {Number(metric.Limit)} {metric.Unit}").ToArray();
        return $"{row.Title}{(row.Route is null ? "" : $" ({row.Route})")}: {row.State}"
            + (over.Length == 0 ? "" : $" ({string.Join("; ", over)})") + "\n" + string.Join("\n", lines)
            + (paths.Count == 0 ? "" : "\nPaths: " + string.Join("; ", paths.Select((path, index) => $"p{index + 1} {Cut(path, 120)}")));
    }

    private ProjectRecord? Studio(IReadOnlyList<ProjectRecord> projects)
        => _studio() is { } studio ? projects.FirstOrDefault(project => project.Id == studio.Id) : null;

    private DeployRecord? LastFinished()
        => Try(_deploys)?.Where(row => row.Project is null && row.EndedAtUtc is not null && row.Outcome is "succeeded" or "rolled-back")
            .MaxBy(row => row.EndedAtUtc);

    private IReadOnlyList<PageSpeedMeasurement>? Measurements() => Try(_history.Read);

    // One unreadable file must not stop the sweep or the session of the member.
    private static T? Try<T>(Func<T?> read) where T : class
    {
        try { return read(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            SilentCatch.Warn(error, "Page speed evidence could not be read.");
            return null;
        }
    }

    private static PageSpeedPageResult? Result(PageSpeedMeasurement measurement, string page)
        => measurement.Pages.FirstOrDefault(result => result.Page == page);

    private static string Number(double value) => value.ToString("0.##", CultureInfo.InvariantCulture);

    private static string Cut(string text, int length) => text.Length > length ? text[..length] : text;

    /// <summary>A deploy id is free text; the short version must stay one sentence.</summary>
    private static string SentencePart(string name) => Cut(Breaks().Replace(name, " ").Trim(), 60);

    [GeneratedRegex(@"[.!?]*[\s\p{C}]+", RegexOptions.CultureInvariant)]
    private static partial Regex Breaks();
}
