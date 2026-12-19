using System.Globalization;
using AgentStudio.Registry;
using AgentStudio.Shared;
using AgentStudio.Tasks;

namespace AgentStudio.TeamMembers;

/// <summary>The Design walks of a project's workspace, newest first (AGT-5057).</summary>
public sealed record DesignWalkListResponse(string Project, IReadOnlyList<DesignWalkEntry> Walks);

/// <summary>
/// One weekly Design walk: its Friday, ISO week, finding counts by rule, the
/// findings with the before and after capture of their view and theme, and the
/// card proposals the walk drafted with their card key and lane.
/// </summary>
public sealed record DesignWalkEntry(string Id, string Date, string Week, DateTime PublishedAt,
    string? PreviousWalkId, int FindingCount, IReadOnlyDictionary<string, int> CountsByRule,
    IReadOnlyList<DesignWalkRuleCount> Rules, IReadOnlyList<DesignWalkFindingEntry> Findings,
    IReadOnlyList<DesignWalkProposalEntry> Proposals);

/// <summary>Findings of one rule; <see cref="Change"/> is the difference to the previous walk.</summary>
public sealed record DesignWalkRuleCount(string RuleId, string Kind, string? Statement, int Count, int? Change);

/// <summary>
/// A finding with last walk's capture (<see cref="Before"/>, null on the first
/// walk or when it is no longer kept) and this walk's capture of the same view and theme.
/// </summary>
public sealed record DesignWalkFindingEntry(string View, string Theme, string RuleId, string Region,
    DesignWalkCaptureRef? Before, DesignWalkCaptureRef? After);

/// <summary>A capture path relative to the walk artifact root and the URL that serves it.</summary>
public sealed record DesignWalkCaptureRef(string WalkId, string Path, string Url);

/// <summary>
/// A card proposal of the walk. <see cref="State"/> is the team member item state
/// (open, accepted, rejected, ...); <see cref="CardKey"/> is set once the team lead
/// accepted it and <see cref="Lane"/> is the card's current lane when it is on the board.
/// </summary>
public sealed record DesignWalkProposalEntry(string ItemId, string Title, string State, string? Project,
    IReadOnlyList<string> RuleIds, string? CardKey, string? CardTitle, string? Lane);

/// <summary>
/// What the listing needs besides the stored records, read before it decides:
/// the promoted cards by key, the soft rule statements per walk id and the
/// kept captures as artifact-root-relative paths (<c>&lt;walk&gt;/&lt;view&gt;-&lt;theme&gt;.png</c>).
/// </summary>
internal sealed record DesignWalkFacts(IReadOnlyDictionary<string, TaskInfo> Cards,
    IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> Statements, IReadOnlySet<string> Captures);

/// <summary>
/// Reads the Design walks for the Progress view (AGT-5057) from the completed
/// Design lead reports and the walk's proposal items of the project's
/// workspace. A walk reviews the whole Studio, so every project of the
/// workspace lists the same walks. Reads stored records and the published
/// capture bundle only.
/// </summary>
public sealed class DesignWalkHistory(ProjectRegistry projects, TeamMemberReportStore reports,
    TeamMemberItemStore items, TaskScannerService cards, IConfiguration configuration)
{
    private readonly DesignWalkCapture _capture = new(configuration);

    /// <summary>The walks of the project's workspace, or null when no project has this id or name.</summary>
    public DesignWalkListResponse? List(string projectName)
    {
        if (Workspace(projectName) is not { } scope) return null;
        if (scope.Workspace is not { } workspace) return new(scope.Project, []);
        var completed = DesignWalkListing.Walks(reports.List(workspace));
        var proposals = items.List(workspace);
        return DesignWalkListing.Build(scope.Project, completed, proposals, Facts(completed, proposals));
    }

    /// <summary>The capture file of a listed walk of the project, or null.</summary>
    public string? CaptureFile(string projectName, string walkId, string file)
    {
        if (DesignWalkListing.ParseCapture(walkId, file) is not { } capture
            || Workspace(projectName) is not { Workspace: { } workspace }
            || !DesignWalkListing.Walks(reports.List(workspace)).Any(report => report.DesignWalk!.Id == walkId))
            return null;
        return _capture.CaptureFile(walkId, capture.View, capture.Theme);
    }

    private DesignWalkFacts Facts(IReadOnlyList<TeamMemberReportRecordV1> walks, IReadOnlyList<TeamMemberItemV1> proposals)
    {
        var cardsByKey = new Dictionary<string, TaskInfo>(StringComparer.Ordinal);
        foreach (var key in proposals.Where(item => item.Kind == TeamMemberItemKinds.Proposal && item.DesignWalk is not null)
            .Select(item => item.PromotedTaskKey).OfType<string>().Where(key => key.Trim().Length > 0).Distinct(StringComparer.Ordinal))
            if (cards.FindJob(key) is { } card) cardsByKey[key] = card;
        var statements = walks.ToDictionary(report => report.DesignWalk!.Id, report => _capture.SoftRuleStatements(report.DesignWalk!.Id),
            StringComparer.Ordinal);
        var captures = new HashSet<string>(StringComparer.Ordinal);
        foreach (var walk in walks.Select(report => report.DesignWalk!))
        foreach (var finding in walk.Findings)
        foreach (var id in new[] { walk.Id, walk.PreviousWalkId }.OfType<string>())
            if (_capture.CaptureFile(id, finding.View, finding.Theme) is not null)
                captures.Add(DesignWalkListing.CapturePath(id, finding.View, finding.Theme));
        return new(cardsByKey, statements, captures);
    }

    private (string Project, string? Workspace)? Workspace(string projectName)
    {
        if (projects.FindByIdOrDisplayName(projectName) is not { } project) return null;
        var workspace = project.WorkspaceId;
        return (project.DisplayName, TeamMemberSlug.Pattern().IsMatch(workspace) ? workspace : null);
    }
}

/// <summary>
/// The Design walk listing policy (AGT-5057): which reports count as walks, the
/// entry of each walk from its report, proposals and pre-read facts, and the
/// capture request grammar. Plain inputs and results; no I/O.
/// </summary>
internal static class DesignWalkListing
{
    /// <summary>
    /// The completed walk reports with a well-formed walk id, one per walk (the latest
    /// published), newest walk first.
    /// </summary>
    internal static IReadOnlyList<TeamMemberReportRecordV1> Walks(IReadOnlyList<TeamMemberReportRecordV1> reports) =>
        reports.Where(report => report.IsCompleted && report.DesignWalk is { } walk
                && DesignWalkCapture.WalkId().IsMatch(walk.Id))
            .GroupBy(report => report.DesignWalk!.Id, StringComparer.Ordinal)
            .Select(group => group.MaxBy(report => report.PublishedAtUtc)!)
            .OrderByDescending(report => report.DesignWalk!.Id, StringComparer.Ordinal)
            .ToArray();

    /// <summary>The listing of <paramref name="walks"/> (from <see cref="Walks"/>) with their proposals and facts.</summary>
    internal static DesignWalkListResponse Build(string project, IReadOnlyList<TeamMemberReportRecordV1> walks,
        IReadOnlyList<TeamMemberItemV1> items, DesignWalkFacts facts) =>
        new(project, walks.Select(report => Entry(project, report, items, facts)).ToArray());

    /// <summary>
    /// Parses a capture request: a well-formed walk id and <c>&lt;view&gt;-&lt;theme&gt;.png</c>
    /// with a known theme and a lower-case view name; null for anything else.
    /// </summary>
    internal static (string View, string Theme)? ParseCapture(string walkId, string file)
    {
        if (!DesignWalkCapture.WalkId().IsMatch(walkId) || !file.EndsWith(".png", StringComparison.Ordinal)) return null;
        var name = file[..^4];
        var theme = DesignWalkCapture.Themes.FirstOrDefault(candidate => name.EndsWith("-" + candidate, StringComparison.Ordinal));
        if (theme is null) return null;
        var view = name[..^(theme.Length + 1)];
        return view.Length > 0 && view.All(c => c is >= 'a' and <= 'z' or '-') ? (view, theme) : null;
    }

    internal static string CapturePath(string walkId, string view, string theme) => $"{walkId}/{view}-{theme}.png";

    private static DesignWalkEntry Entry(string project, TeamMemberReportRecordV1 report,
        IReadOnlyList<TeamMemberItemV1> items, DesignWalkFacts facts)
    {
        var walk = report.DesignWalk!;
        var friday = DateTime.ParseExact(walk.Id["design-walk-".Length..], "yyyy-MM-dd", CultureInfo.InvariantCulture);
        var week = $"{ISOWeek.GetYear(friday)}-W{ISOWeek.GetWeekOfYear(friday):00}";
        var statement = facts.Statements.GetValueOrDefault(walk.Id) ?? new Dictionary<string, string>();
        var rules = walk.CountsByRule
            .Select(pair => new DesignWalkRuleCount(pair.Key, "soft", statement.GetValueOrDefault(pair.Key), pair.Value,
                walk.ChangeByRule is { } change && change.TryGetValue(pair.Key, out var delta) ? delta : null))
            .OrderByDescending(rule => rule.Count).ThenBy(rule => RuleOrder(rule.RuleId)).ToArray();
        DesignWalkCaptureRef? Capture(string? walkId, DesignWalkFinding finding)
        {
            if (walkId is null) return null;
            var path = CapturePath(walkId, finding.View, finding.Theme);
            if (!facts.Captures.Contains(path)) return null;
            return new(walkId, path,
                $"/api/projects/{Uri.EscapeDataString(project)}/design-walks/{walkId}/captures/{finding.View}-{finding.Theme}.png");
        }
        var findings = walk.Findings.Select(finding => new DesignWalkFindingEntry(finding.View, finding.Theme,
            finding.RuleId, finding.Region, Capture(walk.PreviousWalkId, finding), Capture(walk.Id, finding))).ToArray();
        var proposals = items
            .Where(item => item.Kind == TeamMemberItemKinds.Proposal && item.DesignWalk?.TriggeredBy == walk.Id)
            .OrderBy(item => item.CreatedAtUtc).ThenBy(item => item.Id, StringComparer.Ordinal)
            .Select(item =>
            {
                var card = item.PromotedTaskKey is { } key ? facts.Cards.GetValueOrDefault(key) : null;
                return new DesignWalkProposalEntry(item.Id, item.DraftTitle ?? item.Title, item.State, item.Project,
                    item.DesignWalk!.RuleIds, item.PromotedTaskKey, card?.Title, card?.State);
            }).ToArray();
        return new(walk.Id, friday.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), week, report.PublishedAtUtc,
            walk.PreviousWalkId, walk.Findings.Count, walk.CountsByRule, rules, findings, proposals);
    }

    /// <summary>DR-13 before DR-20: rule ids sort by their number.</summary>
    private static int RuleOrder(string ruleId) =>
        int.TryParse(ruleId.AsSpan(ruleId.LastIndexOf('-') + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var number)
            ? number : int.MaxValue;
}
