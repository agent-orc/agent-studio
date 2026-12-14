using System.Globalization;
using AgentStudio.DecisionRecords;
using AgentStudio.Tasks;

namespace AgentStudio.TeamMembers;

/// <summary>Weekly Shadow cohorts projected from the installation decision timeline.</summary>
internal static class CardStewardHoldReport
{
    internal const string Template = "Brief-check hold week";

    internal static IReadOnlyList<TeamMemberReportRecordV1> List(string workspaceId, TeamMemberReportStore reports,
        TeamMemberActivationStore activations, StudioDecisionStore decisions) =>
        [.. reports.List(workspaceId), .. activations.Instances(workspaceId).Where(CardStewardRole.Is)
            .SelectMany(activation => Build(activation, decisions.List("team-member", activation.InstanceId!)))];

    private static IReadOnlyList<TeamMemberReportRecordV1> Build(TeamMemberActivationV1 activation,
        IReadOnlyList<StudioDecisionRecord> decisions)
    {
        var holds = decisions.Select(decision => (Decision: decision,
                Held: decision.Timeline.FirstOrDefault(step => step.BriefHold is not null)))
            .Where(row => row.Held is not null)
            .Select(row => ReadHold(row.Decision, row.Held!))
            .OrderBy(row => row.At).ThenBy(row => row.Id, StringComparer.Ordinal).ToArray();
        var seen = new Dictionary<(string Card, string Finding), string>();
        var observations = holds.Select(hold =>
        {
            var recurring = 0;
            foreach (var finding in hold.Evidence.FindingKeys)
            {
                var key = (hold.Card, finding);
                if (seen.TryGetValue(key, out var previous) && previous != hold.Evidence.Revision)
                    recurring++;
                seen[key] = hold.Evidence.Revision;
            }
            return (Hold: hold, Recurring: recurring);
        });
        return observations.GroupBy(row => Monday(row.Hold.At)).OrderByDescending(week => week.Key).Select(week =>
        {
            var rows = week.Select(row => row.Hold).ToArray();
            var pairs = rows.Where(row => row.Verdict is not null && row.Human is not null).ToArray();
            var verdicts = rows.Count(row => row.Verdict is not null);
            var agreements = pairs.Count(row => row.Verdict!.Choice == HumanChoice(row.Human!.Kind));
            var findingCount = rows.Sum(row => row.Evidence.FindingKeys.Count);
            var reportId = FormattableString.Invariant($"brief-hold-week-{activation.InstanceId}-{week.Key:yyyy-MM-dd}");
            var range = FormattableString.Invariant($"{week.Key:yyyy-MM-dd} to {week.Key.AddDays(6):yyyy-MM-dd} UTC");
            return new TeamMemberReportRecordV1(reportId, activation.TeamMemberId, CardStewardRole.Id,
                reportId, Template, "shadow", "completed", rows.Max(row => row.At),
                [
                    Item("holds", $"Week of {range}",
                        $"{Count(rows.Length, "hold")}, {Count(verdicts, "Shadow verdict")}."),
                    Item("agreement", "Agreement with human decisions",
                        $"{agreements} of {pairs.Length} comparable holds. Compares action categories. A skip counts as disagreement."),
                    Item("timing", "Mean time from hold",
                        $"Card steward: {Mean(rows, row => row.Verdict)}. Human: {Mean(rows, row => row.Human)}."),
                    Item("recurrence", "Recurring findings",
                        $"{week.Sum(row => row.Recurring)} of {findingCount} findings also appeared on an earlier checked revision of the same card."),
                ], [], [], 0, 0) { InstanceId = activation.InstanceId };
        }).ToArray();
    }

    private sealed record Hold(string Id, string Card, DateTime At, StudioBriefHoldEvidence Evidence,
        StudioDecisionStep? Verdict, StudioDecisionStep? Human);

    private static Hold ReadHold(StudioDecisionRecord decision, StudioDecisionStep held) => new(decision.Id,
        decision.Places.CardKeys.First().ToUpperInvariant(), held.AtUtc, held.BriefHold!,
        // AGT-4982: the team's Shadow outcome (after second opinion and adjudication) is compared;
        // holds reviewed before the team flow keep their single steward verdict.
        decision.Timeline.FirstOrDefault(step => step.Kind == "brief-check-shadow"
            || step is { TeamDecision.Role: TeamDecisionCoordinator.Outcome, Choice: not null }),
        decision.Timeline.SkipWhile(step => step != held).Skip(1).FirstOrDefault(step =>
            (step.Kind is "run-anyway" or "disagree" or BriefCheckStatuses.Skipped or "edited")
            && step.Deciders.Any(decider => TimelineActors.IsHuman(decider.Identity))));

    private static string? HumanChoice(string action) => action switch
    {
        "run-anyway" or "disagree" => BriefHoldVerdict.Release,
        "edited" => BriefHoldVerdict.Edit,
        _ => null,
    };

    private static string Mean(IEnumerable<Hold> rows, Func<Hold, StudioDecisionStep?> select)
    {
        var seconds = rows.Select(row => (select(row)?.AtUtc - row.At)?.TotalSeconds)
            .Where(value => value >= 0).DefaultIfEmpty().Average();
        return seconds is { } value ? value.ToString("0.#", CultureInfo.InvariantCulture) + " s" : "no decision yet";
    }

    private static string Count(int count, string noun) => $"{count} {noun}{(count == 1 ? "" : "s")}";

    private static DateTime Monday(DateTime time) => time.Date.AddDays(-(((int)time.DayOfWeek + 6) % 7));

    private static TeamMemberReportItemV1 Item(string id, string title, string body) => new(id, title, 0) { Body = body };
}
