using System.Text.RegularExpressions;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TeamMembers;

namespace AgentStudio.MorningRound;

/// <summary>Reads the week quota of the subscriptions and what it was used for.</summary>
internal sealed partial class RoundQuotaSource(QuotaService quota, QuotaHistoryStore history, TokenAnalysisService tokens,
    TeamMemberSchedulingService teamRuns, ProjectRegistry projects)
{
    private const string NoWeek = "No subscription reports a week quota.";

    internal QuotaFacts Quota(RoundClock clock)
        => Quota(quota.GetCached(), clock, (snapshot, week) => [.. history.Read(snapshot.CliType, clock.NowUtc - QuotaHistoryStore.Retention)
            .Where(point => point.Window == week.Label.Trim() && point.SubscriptionKey == snapshot.SubscriptionKey && point.At <= clock.NowUtc)
            .Select(point => new QuotaReading(point.At, point.UsedPct, Utc(point.ResetAt)))]);

    internal static QuotaFacts Quota(QuotaReport report, RoundClock clock,
        Func<Shared.QuotaSnapshot, QuotaWindow, IReadOnlyList<QuotaReading>> readings)
    {
        var weeks = Weeks(report).Select(row => new WeekQuota(row.Snapshot.CliType, row.Snapshot.SubscriptionKey, CliName(row.Snapshot.CliType),
            row.Week.UsedPct!.Value, RoundTeamSource.Utc(row.Snapshot.FetchedAt), row.Snapshot.ProbeFailedAt is not null
                || clock.NowUtc - RoundTeamSource.Utc(row.Snapshot.FetchedAt) > TimeSpan.FromSeconds(report.TtlSeconds),
            Utc(row.Week.ObservedStartAt) ?? Utc(row.Week.ResetAt)?.AddDays(-7), Utc(row.Week.ResetAt),
            SelectionQuotaMath.Project(row.Week, clock.NowUtc, 100)?.ProjectedUsedPct,
            readings(row.Snapshot, row.Week))).ToArray();
        return weeks.Length == 0 ? throw new RoundNotMeasuredException(NoWeek) : new(weeks);
    }

    /// <summary>The subscriptions with a trusted reading of their week, the most used one first.</summary>
    private static IEnumerable<(Shared.QuotaSnapshot Snapshot, QuotaWindow Week)> Weeks(QuotaReport report)
        => report.Snapshots.Select(snapshot => (Snapshot: snapshot, Week: WeekOf(snapshot)!))
            .Where(row => row.Week?.UsedPct is not null && !row.Snapshot.Suspicious && string.IsNullOrEmpty(row.Week.ProjectionSuspiciousReason))
            .OrderByDescending(row => RoundWords.Whole(row.Week.UsedPct!.Value));

    /// <summary>The week over all models, as in the usage footer; the buckets of single models do not count.</summary>
    private static QuotaWindow? WeekOf(Shared.QuotaSnapshot snapshot)
    {
        var weeks = snapshot.Windows.Where(window => Week().IsMatch(window.Label) && !SingleModel().IsMatch(window.Label)).ToArray();
        return weeks.FirstOrDefault(window => window.Label.Contains("all", StringComparison.OrdinalIgnoreCase)) ?? weeks.FirstOrDefault();
    }

    private static DateTime? Utc(DateTime? at) => at is { } known ? RoundTeamSource.Utc(known) : null;

    /// <summary>What the most used subscription worked on since its week began, by the tokens of its runs.</summary>
    internal QuotaSplitFacts Split(ProjectRecord project)
    {
        var report = quota.GetCached();
        var (top, topWeek) = Weeks(report).FirstOrDefault();
        if (top is null) throw new RoundNotMeasuredException(NoWeek);
        var cli = top.CliType;
        if (report.Snapshots.Count(snapshot => string.Equals(snapshot.CliType, cli, StringComparison.OrdinalIgnoreCase)) > 1)
            throw new RoundNotMeasuredException($"Several subscriptions use {CliName(cli)}, and a run does not say which one it used.");
        // The quota belongs to the subscription, so the runs of every project of the workspace count.
        var sources = projects.List().Where(record => !record.Archived && string.Equals(record.WorkspaceId, project.WorkspaceId, StringComparison.OrdinalIgnoreCase))
            .Select(record => new TokenAnalysisProjectSource(record.Id, record.DisplayName, record.StorageLocation)).ToList();
        var week = tokens.SubscriptionWeek(cli, top.SubscriptionKey, topWeek, top.FetchedAt, sources, sharedProvider: false);
        if (week.StartUtc is not { } start) throw new RoundNotMeasuredException("The subscription does not report when its week ends.");
        long Of(params string[] kinds) => week.Kinds.Where(row => kinds.Contains(row.Name)).Sum(row => row.Tokens);
        var checks = Of(TokenUsageKinds.ReviewAspect, TokenUsageKinds.ReviewGrade, TokenUsageKinds.DeepReview, TokenUsageKinds.Gate);
        var coding = Of(TokenUsageKinds.Coding, TokenUsageKinds.FixRound);
        // The runs of the team members carry no model in the token ledger, so the week above does not have them.
        var reports = teamRuns.Receipts(project.WorkspaceId).Where(run => string.Equals(run.CliType, cli, StringComparison.OrdinalIgnoreCase)
            && (run.FinishedAtUtc ?? run.CreatedAtUtc) >= start).Sum(run => run.Tokens);
        return new(topWeek.UsedPct!.Value, checks, coding, reports, week.TotalTokens - checks - coding);
    }

    /// <summary>The name <c>cliLabel</c> of the page gives a CLI.</summary>
    private static string CliName(string cli) => cli.Trim().ToLowerInvariant() switch
    {
        "codex" => "Codex", "claude" => "Claude", "gemini" => "Gemini", "copilot" => "Copilot", _ => cli,
    };

    [GeneratedRegex("week", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Week();

    [GeneratedRegex("spark|fable", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SingleModel();
}
