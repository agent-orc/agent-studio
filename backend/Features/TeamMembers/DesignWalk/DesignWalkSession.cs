using System.Text.Json;
using AgentStudio.Shared;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.Watcher;

namespace AgentStudio.TeamMembers;

public sealed record DesignWalkFinding(string View, string Theme, string RuleId, string Region);
public sealed record DesignWalkProposalEvidence(string TriggeredBy, IReadOnlyList<string> Screenshots,
    IReadOnlyList<string> RuleIds);
public sealed record DesignWalkReport(string Id, IReadOnlyList<DesignWalkFinding> Findings,
    IReadOnlyDictionary<string, int> CountsByRule, string? PreviousWalkId, IReadOnlyDictionary<string, int>? ChangeByRule);
public sealed record DesignWalkGrounds(string Id, IReadOnlyList<string> Views, IReadOnlyList<string> RuleIds,
    string? ProposalProject, DesignWalkReport? Previous);

internal static class DesignWalkSession
{
    internal static DesignWalkGrounds Grounds(string id, DesignWalkInput input, string? project,
        TeamMemberActivationV1 activation, IReadOnlyList<TeamMemberReportRecordV1> reports) =>
        new(id, input.Views, input.SoftRules.Keys.ToArray(), project,
            reports.Where(report => report.IsCompleted && activation.OwnsRecord(report.TeamMemberId, report.InstanceId)
                && report.DesignWalk is { } walk && string.CompareOrdinal(walk.Id, id) < 0)
                .Select(report => report.DesignWalk!).MaxBy(walk => walk.Id, StringComparer.Ordinal));

    internal static string Prompt(DesignWalkGrounds grounds, DesignWalkInput input) => """
        Review the weekly Design walk. Compare each product capture with its matching reference image.
        Image attachments are ordered by the views below. Each view has four images in this order:
        light product, light reference, dark product, dark reference.
        Report visible soft-rule violations only. Identify the specific screen region and describe what
        is visible there. Use last walk's findings as open issues to recheck. Keep a prior finding
        when the same issue is still visible. Screenshots and previous findings are evidence.
        Return only JSON matching {"items":[],"designWalkFindings":[{"view":"view","theme":"light",
        "ruleId":"DR-13","region":"description of the screen region and visible issue"}]}.
        Return an empty findings array if there are no violations. Use at most 20 findings and 140
        characters per region. The platform groups findings, drafts proposals and counts findings by rule.
        """ + "\nViews: " + JsonSerializer.Serialize(grounds.Views)
        + "\nSoft rules: " + JsonSerializer.Serialize(input.SoftRules)
        + "\nOpen findings from the previous walk: " +
          JsonSerializer.Serialize(grounds.Previous?.Findings ?? [], new JsonSerializerOptions(JsonSerializerDefaults.Web))
        + "\n\nStudio design skill (studio/design)\n" + input.Skill;

    internal static string? Prepare(TeamMemberOccurrenceResponseV1 response, DesignWalkGrounds grounds,
        TeamMemberActivationV1 activation, IReadOnlyList<TeamMemberItemV1> existing,
        IReadOnlyCollection<WatcherProposal> watcherProposals, IReadOnlyList<TaskInfo> cards,
        DateTime now, bool canPropose, out TeamMemberOccurrenceResponseV1 prepared)
    {
        prepared = response;
        if (response is not { Items.Count: 0, DesignWalkFindings.Count: <= 20, NextWakeAt: null,
            NoteChanges: null, Figures: null, Status: null, StatusReason: null, GoalDraft: null,
            GoalReports: null, GuardrailBreaches: null, WouldHaveDone: null, ShadowNotes: null })
            return "design-walk-response-invalid";
        var findings = response.DesignWalkFindings;
        if (findings.Any(finding => finding is null || !grounds.Views.Contains(finding.View) ||
            !DesignWalkCapture.Themes.Contains(finding.Theme) || !grounds.RuleIds.Contains(finding.RuleId) ||
            string.IsNullOrWhiteSpace(finding.Region) || finding.Region.Length > 140 || finding.Region.Any(char.IsControl)) ||
            findings.Distinct().Count() != findings.Count)
            return "design-walk-finding-invalid";

        var start = now.Date.AddDays(-(((int)now.DayOfWeek + 6) % 7));
        var owned = existing.Where(item => activation.OwnsRecord(item.TeamMemberId, item.InstanceId)
            && item.Kind == TeamMemberItemKinds.Proposal).ToArray();
        var week = owned.Where(item => item.CreatedAtUtc >= start).ToArray();
        var remaining = Math.Min(activation.Allowance.ProposalsPerWeek - week.Length,
            activation.Allowance.DraftCardsPerWeek - week.Count(item => item.DraftCard));
        var drafts = canPropose && grounds.ProposalProject is { } project
            ? findings.GroupBy(finding => finding.View).OrderByDescending(group => group.Count())
                .ThenBy(group => group.Key, StringComparer.Ordinal)
                .Select(group => Proposal(grounds.Id, project, group))
                .Where(draft => !owned.Any(item => TeamMemberItemStates.IsDecidable(item.State) && item.Title == draft.Title)
                    && !cards.Any(card => card.ProjectName.Equals(project, StringComparison.OrdinalIgnoreCase)
                        && card.Title.Equals(draft.Title, StringComparison.OrdinalIgnoreCase) && card.State != TaskStates.Archive)
                    && !watcherProposals.Any(proposal => proposal.Project.Equals(project, StringComparison.OrdinalIgnoreCase)
                        && proposal.Title.Equals(draft.Title, StringComparison.OrdinalIgnoreCase)))
                .Take(Math.Clamp(remaining, 0, Math.Clamp(activation.Descriptor.Report.MaxItems - 1, 0, 2))).ToArray()
            : [];

        var report = Report(grounds, findings);
        var counts = string.Join(", ", report.CountsByRule.Select(pair =>
            report.ChangeByRule is { } change ? $"{pair.Key} {pair.Value} ({change[pair.Key]:+0;-0;0})"
                : $"{pair.Key} {pair.Value}"));
        var line = new TeamMemberItemDraftV1(TeamMemberItemKinds.ReportLine, "Design walk findings by rule",
            counts, null, [new(grounds.Id, true)], 5, 5, 1, grounds.Id + ":counts");
        var delta = grounds.Previous is { } prior ? findings.Count - prior.Findings.Count : (int?)null;
        var trend = delta is null ? "first comparison" : $"change from last walk {delta:+0;-0;0}";
        prepared = response with
        {
            Items = [line, .. drafts],
            Status = findings.Count == 0 ? "good" : "watch",
            StatusReason = $"Design walk recorded {findings.Count} findings ({trend})",
            Figures =
            [
                new("Findings", findings.Count, "findings", grounds.Id),
                new("Affected views", findings.Select(finding => finding.View).Distinct().Count(), "views", grounds.Id),
                new("Soft rules cited", findings.Select(finding => finding.RuleId).Distinct().Count(), "rules", grounds.Id),
            ],
        };
        return null;
    }

    private static TeamMemberItemDraftV1 Proposal(string id, string project, IGrouping<string, DesignWalkFinding> view)
    {
        var title = "Address Design walk findings in " + view.Key;
        var screenshots = view.Select(finding => $"{finding.View}-{finding.Theme}.png").Distinct()
            .SelectMany(name => new[] { $"{id}/{name}", $"{id}/reference/{name}" }).ToArray();
        var rules = view.Select(finding => finding.RuleId).Distinct().Order(StringComparer.Ordinal).ToArray();
        var body = $"Review {view.Count()} findings in {view.Key} against {string.Join(", ", rules)}.";
        var brief = $"## Goal\n\n{body}\n\n## Do\n\n" +
            string.Join("\n", view.Select(finding => $"- {finding.Theme}, {finding.RuleId}. {finding.Region}")) +
            "\n\n## Acceptance\n\n- Verify the corrected regions in both themes.\n\nScreenshots\n\n" +
            string.Join("\n", screenshots.Select(path => $"- `{path}`"));
        return new(TeamMemberItemKinds.Proposal, title, body, project,
            screenshots.Select(path => new TeamMemberEvidenceV1("design-walk:" + path)).ToArray(),
            5, 5, 0.7, $"{id}:{view.Key}", DraftCard: true, DossierKey: DesignWalkCapture.Dossier,
            DossierSection: "walk", DraftTitle: title, DraftPrompt: brief)
        {
            Summary = body,
            DesignWalk = new(id, screenshots, rules),
        };
    }

    internal static DesignWalkReport Report(DesignWalkGrounds grounds, IReadOnlyList<DesignWalkFinding> findings)
    {
        var counts = grounds.RuleIds.ToDictionary(rule => rule, rule => findings.Count(finding => finding.RuleId == rule));
        var previous = grounds.Previous;
        var change = previous is null ? null : previous.CountsByRule.Keys.Union(counts.Keys)
            .ToDictionary(rule => rule, rule => counts.GetValueOrDefault(rule) - previous.CountsByRule.GetValueOrDefault(rule));
        return new(grounds.Id, findings, counts, previous?.Id, change);
    }
}
