using System.Globalization;
using System.Text;
using AgentStudio.Magazine;
using AgentStudio.Security;
using AgentStudio.Shared;

namespace AgentStudio.TeamMembers;

/// <summary>
/// One reviewed decision from an OP-04 case receipt (adapter-produced or manually entered).
/// <see cref="Status"/> is <c>proposed</c> or <c>applied</c>; <see cref="Timing"/> is
/// <c>retrospective</c> or <c>prospective</c>; <see cref="Verification"/> is
/// <c>manual-green</c>, <c>attested</c> or <c>none</c>.
/// </summary>
public sealed record OperatorBriefDecision(
    string Id, string ProjectId, DateTime AtUtc, string Actor, string Reason, string Target,
    string Before, string After, string? ReceiptRef, string Outcome, string Status, string Timing,
    string Verification, string Family, string Provenance)
{
    public string? FrozenAdvice { get; init; }
    public string? ComparisonRef { get; init; }
    public string? AnnotationRef { get; init; }
    public string? ReversalOf { get; init; }
    /// <summary>Decision id this decision corrects; the correction is appended as a new revision.</summary>
    public string? Supersedes { get; init; }
    public IReadOnlyList<MagazineSource> Sources { get; init; } = [];
    public int Importance { get; init; } = 50;
}

/// <summary>A step that still needs a person.</summary>
public sealed record OperatorBriefAction(
    string Id, string ProjectId, string Title, string Evidence, string Owner, string Urgency, DateTime NextCheckUtc)
{
    public string? ReceiptRef { get; init; }
    public int Importance { get; init; } = 60;
}

/// <summary>
/// Night facts. A null <see cref="CostUsd"/> or <see cref="CacheHitRate"/> is unknown, never zero.
/// </summary>
public sealed record OperatorBriefFacts(
    IReadOnlyList<string> Waits, IReadOnlyList<string> Misses, IReadOnlyList<string> Unknowns,
    int Throughput, double ElapsedHours, decimal? CostUsd, double? CacheHitRate, string? Quota,
    int HostsCovered, int HostsTotal)
{
    public static readonly OperatorBriefFacts None = new([], [], [], 0, 0, null, null, null, 0, 0);
}

public sealed record OperatorBriefInput(
    string WorkspaceId, DateTime WindowStartUtc, DateTime WindowEndUtc,
    IReadOnlyList<OperatorBriefDecision> Decisions, IReadOnlyList<OperatorBriefAction> Actions,
    OperatorBriefFacts Facts, bool ModelDenied = false);

/// <summary>OP-04 family/provenance filter of the Team team member detail; null keeps every value.</summary>
public sealed record OperatorBriefFilter(string? Family = null, string? Provenance = null)
{
    public static readonly OperatorBriefFilter All = new();
    internal bool Keeps(OperatorBriefDecision decision)
        => (Family is null || string.Equals(Family, decision.Family, StringComparison.Ordinal))
        && (Provenance is null || string.Equals(Provenance, decision.Provenance, StringComparison.Ordinal));
}

public sealed record OperatorBriefDocument(
    string Slug, string Title, string Summary, string Body, IReadOnlyList<MagazineSource> Sources,
    IReadOnlyList<TeamMemberReportItemV1> Items, bool NoCall)
{
    public IReadOnlyList<DailyLeadContribution> DailyContributions { get; init; } = [];

    public MagazineUpsertRequest ToRequest() => new(Title, Summary, Body, "decision-brief",
        OperatorDecisionBrief.TeamMemberName, Sources, FleetOperatorPolicy.RoleId, FleetOperatorPolicy.RoleId,
        DailyContributions: DailyContributions);
}

/// <summary>Renders the operator decision-brief for one explicit overnight UTC interval.</summary>
public static class OperatorDecisionBrief
{
    public const string TeamMemberName = "Fleet operator";
    /// <summary>The brief cites at most this many card, dossier or batch sources.</summary>
    public const int MaxSources = 24;
    public const int RetainedWeeks = 52;

    public static string Slug(DateTime windowStartUtc)
        => "operator-night-" + windowStartUtc.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    public static OperatorBriefDocument Render(OperatorBriefInput input, IReadOnlySet<string> audienceProjects,
        OperatorBriefFilter? filter = null, Func<OperatorBriefDecision, IReadOnlyList<AgentStudio.Goals.GoalView>>? goalsFor = null)
    {
        if (input.WindowEndUtc <= input.WindowStartUtc)
            throw new ArgumentException("The overnight interval must end after it starts.");
        filter ??= OperatorBriefFilter.All;
        bool InWindow(DateTime at) => at >= input.WindowStartUtc && at < input.WindowEndUtc;
        // Out-of-scope projects are removed before anything is composed.
        var decisions = input.Decisions
            .Where(d => audienceProjects.Contains(d.ProjectId) && InWindow(d.AtUtc) && filter.Keeps(d))
            .OrderBy(d => d.AtUtc).ThenBy(d => d.Id, StringComparer.Ordinal).ToArray();
        var actions = input.Actions.Where(a => audienceProjects.Contains(a.ProjectId))
            .OrderByDescending(a => a.Importance).ThenBy(a => a.Id, StringComparer.Ordinal).ToArray();
        var slug = Slug(input.WindowStartUtc);
        var window = $"{Stamp(input.WindowStartUtc)} – {Stamp(input.WindowEndUtc)} UTC";

        if (input.ModelDenied || decisions.Length == 0 && actions.Length == 0)
        {
            var reason = input.ModelDenied ? "the model call was denied" : "no reviewed decision or open action was in scope";
            var note = new StringBuilder()
                .AppendLine($"# Operator night {input.WindowStartUtc:yyyy-MM-dd}: no call")
                .AppendLine().AppendLine($"Interval: {window}. No brief was composed because {reason}.")
                .AppendLine().AppendLine("## Coverage");
            AppendFacts(note, input.Facts);
            return new(slug, $"Operator night {input.WindowStartUtc:yyyy-MM-dd}: no call",
                $"No-call note for {window}: {reason}.", note.ToString(), [], [], true);
        }

        var body = new StringBuilder()
            .AppendLine($"# Operator decision brief, {input.WindowStartUtc:yyyy-MM-dd}")
            .AppendLine().AppendLine($"Interval: {window}.").AppendLine().AppendLine("## Decisions taken");
        foreach (var d in decisions)
        {
            body.AppendLine().AppendLine($"### {d.Id}: {d.Target}")
                .AppendLine($"- {(d.Status == "applied" ? "Applied" : "Proposed, not applied")} · "
                    + $"{(d.Timing == "retrospective" ? "Retrospective (already happened)" : "Prospective (planned)")}")
                .AppendLine($"- Actor: {d.Actor} at {Stamp(d.AtUtc)} UTC · project {d.ProjectId}")
                .AppendLine($"- Reason: {d.Reason}")
                .AppendLine($"- Before → after: {d.Before} → {d.After}")
                .AppendLine($"- Receipt: {d.ReceiptRef ?? "none (unmatched action)"}")
                .AppendLine($"- Outcome: {d.Outcome}")
                .AppendLine($"- Verification: {Verification(d.Verification)}")
                .AppendLine($"- Family/provenance: {d.Family} / {d.Provenance}");
            var affected = goalsFor?.Invoke(d) ?? [];
            body.AppendLine("- " + TeamMemberGoals.DescribeAffectedGoals(
                affected.Select(goal => (goal.Key, goal.Rank)), "Rank priority goes to"));
            if (d.ReversalOf is not null) body.AppendLine($"- Reverses: {d.ReversalOf}");
            if (d.Supersedes is not null) body.AppendLine($"- Correction: supersedes decision {d.Supersedes}");
            if (d.FrozenAdvice is not null)
                body.AppendLine($"- Frozen advice: {d.FrozenAdvice} | Actual action: {d.After}")
                    .AppendLine($"- Comparison: {d.ComparisonRef ?? "none"} · Review annotation: {d.AnnotationRef ?? "none"}");
        }
        body.AppendLine().AppendLine("## Outstanding human actions");
        if (actions.Length == 0) body.AppendLine().AppendLine("None.");
        foreach (var a in actions)
            body.AppendLine().AppendLine($"### {a.Title}")
                .AppendLine($"- Owner: {a.Owner} · urgency {a.Urgency} · next check {Stamp(a.NextCheckUtc)} UTC")
                .AppendLine($"- Evidence: {a.Evidence}")
                .AppendLine($"- Receipt: {a.ReceiptRef ?? "none"}");
        body.AppendLine().AppendLine("## Waits, misses and coverage");
        AppendFacts(body, input.Facts);

        var sources = decisions.SelectMany(d => d.Sources)
            .Where(s => MagazineLimits.SourceKinds.Contains(s.Kind)).Distinct().Take(MaxSources).ToArray();
        var items = decisions.Select(d => new TeamMemberReportItemV1(d.Id, d.Target, d.Importance)
            { Body = $"{d.Status}: {d.Before} → {d.After} ({d.ReceiptRef ?? "unmatched"})" })
            .Concat(actions.Select(a => new TeamMemberReportItemV1(a.Id, a.Title, a.Importance)
            { Body = $"Owner {a.Owner}, urgency {a.Urgency}" })).ToArray();
        var applied = decisions.Count(d => d.Status == "applied");
        return new(slug, $"Operator decision brief, {input.WindowStartUtc:yyyy-MM-dd}",
            $"{decisions.Length} decisions ({applied} applied) and {actions.Length} open human actions for {window}.",
            body.ToString(), sources, items, false)
        {
            DailyContributions = decisions.Take(20).Select(decision => new DailyLeadContribution(
                decision.Status == "applied" ? "decision" : "recommendation",
                Clip(decision.Target), Clip($"{decision.Before} → {decision.After}"), Clip(decision.Reason),
                Clip(decision.Outcome), decision.ReceiptRef is { Length: <= 800 } ? decision.ReceiptRef : null,
                Reverses: decision.ReversalOf is { Length: <= 800 } ? decision.ReversalOf : null,
                Actor: Clip(decision.Actor), RecordedChoice: Clip(decision.After))).Where(copy => !string.IsNullOrWhiteSpace(copy.Title)).ToArray(),
        };

        static string Clip(string value) => value[..Math.Min(value.Length, 800)];
    }

    /// <summary>Report refs for the team issue: the published article revision.</summary>
    public static string ReportRef(MagazineScope scope, string slug, int revision) => $"magazine:{scope}/{slug}@{revision}";

    private static void AppendFacts(StringBuilder body, OperatorBriefFacts f)
    {
        body.AppendLine().AppendLine($"- Waits: {List(f.Waits)}")
            .AppendLine($"- Misses: {List(f.Misses)}")
            .AppendLine($"- Unknowns: {List(f.Unknowns)}")
            .AppendLine($"- Throughput: {f.Throughput} cases in {f.ElapsedHours.ToString("0.0", CultureInfo.InvariantCulture)} elapsed hours")
            .AppendLine($"- Cost: {(f.CostUsd is { } cost ? "$" + cost.ToString("0.00", CultureInfo.InvariantCulture) : "unknown")}"
                + $" · cache hit rate: {(f.CacheHitRate is { } hit ? hit.ToString("P0", CultureInfo.InvariantCulture) : "unknown")}")
            .AppendLine($"- Quota: {f.Quota ?? "unknown"}")
            .AppendLine($"- Host coverage: {f.HostsCovered} of {f.HostsTotal}");
    }

    private static string List(IReadOnlyList<string> values) => values.Count == 0 ? "none" : string.Join("; ", values);

    private static string Verification(string value) => value switch
    {
        "attested" => "attested (signed attestation)",
        "manual-green" => "manual check green (not an attestation)",
        _ => "not verified",
    };

    private static string Stamp(DateTime at) => at.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
}

/// <summary>The caller's actual grants; the publisher never widens or impersonates them.</summary>
public sealed record OperatorBriefAuthorization(string Principal, IReadOnlySet<string> Operations, bool MayWriteMagazine);

/// <summary>Publishes the brief through the Magazine contract with If-Match, idempotently.</summary>
public sealed class OperatorBriefPublisher(MagazineStore magazine)
{
    public (MagazineArticle Article, string Outcome) Publish(MagazineScope scope, OperatorBriefDocument brief,
        OperatorBriefAuthorization authorization)
    {
        if (scope.Kind != MagazineScopeKind.Workspace)
            throw new MagazineException(StatusCodes.Status403Forbidden, "operator-brief-scope",
                "The operator brief publishes to one workspace; a deployment-wide summary needs a separate scope.");
        if (!authorization.MayWriteMagazine
            || !authorization.Operations.Contains(OperatorOperationIds.TeamMemberReportPublish))
            throw new MagazineException(StatusCodes.Status403Forbidden, "operator-brief-forbidden",
                "Publishing the brief needs team-member.report.publish and Magazine write on the workspace.");
        var request = brief.ToRequest();
        for (var attempt = 0; ; attempt++)
        {
            var current = magazine.Get(scope, brief.Slug);
            if (current is not null && Same(current, brief)) return (current, attempt == 0 ? "unchanged" : "reconciled");
            try
            {
                var (article, created) = magazine.Upsert(scope, brief.Slug, request, authorization.Principal,
                    current?.CurrentRevision);
                return (article, created ? "created" : "updated");
            }
            // A replayed publish raced another writer: re-read and settle on the stored revision.
            catch (MagazineException error) when (attempt == 0 && error.Code is "revision-conflict" or "if-match-required")
            {
                SilentCatch.Note(error, "OperatorBriefPublisher: concurrent publish, reconciling against the stored revision");
            }
        }
    }

    private static bool Same(MagazineArticle article, OperatorBriefDocument brief)
        => article.Title == brief.Title && article.Summary == brief.Summary
        && article.Body.ReplaceLineEndings("\n") == brief.Body.ReplaceLineEndings("\n")
        && article.Sources.ToHashSet().SetEquals(brief.Sources)
        && article.DailyContributions.SequenceEqual(brief.DailyContributions);
}

/// <summary>Weekly operator aggregate for the team issue; only the latest 52 weeks are kept.</summary>
public sealed record OperatorWeeklyAggregate(DateOnly WeekStart, int Decisions, int Applied, int OpenActions,
    int NoCallNights, IReadOnlyList<string> ReportRefs)
{
    /// <summary>Per-night contribution keyed by report stem, so a correction can replace its earlier counts.
    /// Records written before this field load with an empty list.</summary>
    public IReadOnlyList<OperatorNightContribution> Nights { get; init; } = [];
}

public sealed record OperatorNightContribution(string Stem, int Decisions, int Applied, int OpenActions, int NoCallNights);

public static class OperatorWeeklyAggregates
{
    public static IReadOnlyList<OperatorWeeklyAggregate> Fold(IReadOnlyList<OperatorWeeklyAggregate> weeks,
        OperatorBriefInput input, OperatorBriefDocument brief, string reportRef)
    {
        var day = DateOnly.FromDateTime(input.WindowStartUtc);
        var start = day.AddDays(-(((int)day.DayOfWeek + 6) % 7));
        var existing = weeks.FirstOrDefault(w => w.WeekStart == start)
            ?? new OperatorWeeklyAggregate(start, 0, 0, 0, 0, []);
        var stem = reportRef[..(reportRef.LastIndexOf('@') is var at and > 0 ? at : reportRef.Length)];
        bool SameNight(string r) => r.StartsWith(stem + "@", StringComparison.Ordinal) || r == reportRef || r == stem;
        var nights = existing.Nights ?? [];
        var decisions = brief.NoCall ? 0 : brief.Items.Count(i => input.Decisions.Any(d => d.Id == i.ItemId));
        var night = new OperatorNightContribution(stem, decisions,
            brief.NoCall ? 0 : input.Decisions.Count(d => d.Status == "applied" && brief.Items.Any(i => i.ItemId == d.Id)),
            brief.Items.Count - decisions, brief.NoCall ? 1 : 0);
        var previous = nights.FirstOrDefault(n => n.Stem == stem);
        if (previous is null && existing.ReportRefs.Any(SameNight))
        {
            // Legacy record without a per-night breakdown: its counts cannot be separated, so only swap the ref.
            existing = existing with { ReportRefs = [.. existing.ReportRefs.Where(r => !SameNight(r)), reportRef] };
        }
        else
        {
            // A replayed or corrected night replaces its own contribution rather than counting twice.
            existing = existing with
            {
                Decisions = existing.Decisions - (previous?.Decisions ?? 0) + night.Decisions,
                Applied = existing.Applied - (previous?.Applied ?? 0) + night.Applied,
                OpenActions = existing.OpenActions - (previous?.OpenActions ?? 0) + night.OpenActions,
                NoCallNights = existing.NoCallNights - (previous?.NoCallNights ?? 0) + night.NoCallNights,
                ReportRefs = [.. existing.ReportRefs.Where(r => !SameNight(r)), reportRef],
                Nights = [.. nights.Where(n => n.Stem != stem), night],
            };
        }
        var cutoff = start.AddDays(-7 * (OperatorDecisionBrief.RetainedWeeks - 1));
        return [.. weeks.Where(w => w.WeekStart != start && w.WeekStart >= cutoff).Append(existing)
            .OrderBy(w => w.WeekStart)];
    }
}
