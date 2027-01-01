using System.Globalization;
using AgentStudio.DecisionRecords;
using AgentStudio.Shared;

namespace AgentStudio.Milestones;

/// <summary>
/// The Progress and Story numbers over stored milestones (AGT-5024, owner
/// prototype update of 13 December 2026): the list filter, the summary, the
/// day rollup and the usage sum. Pure, so tests check the rules without a host.
/// </summary>
public static class MilestoneProgress
{
    /// <summary>Whether <paramref name="filter"/> is empty or one of <see cref="MilestoneFilters.All"/>.</summary>
    public static bool IsFilter(string? filter) =>
        string.IsNullOrWhiteSpace(filter) || MilestoneFilters.All.Contains(filter.Trim());

    /// <summary>The milestones that pass <paramref name="filter"/> for <paramref name="caller"/>, in their order.</summary>
    public static IReadOnlyList<Milestone> Filter(IReadOnlyList<Milestone> milestones, string? filter, string caller) =>
        filter?.Trim() switch
        {
            null or "" => milestones,
            MilestoneFilters.Unread => milestones.Where(milestone => !SeenBy(milestone, caller)).ToArray(),
            MilestoneFilters.Autonomous => milestones.Where(IsAutonomous).ToArray(),
            MilestoneFilters.Ui or MilestoneFilters.Ops =>
                milestones.Where(milestone => milestone.Category == filter.Trim()).ToArray(),
            _ => throw new ArgumentOutOfRangeException(nameof(filter), filter, "Unknown milestone filter."),
        };

    public static bool SeenBy(Milestone milestone, string caller) =>
        milestone.SeenBy.Contains(caller, StringComparer.OrdinalIgnoreCase);

    /// <summary>Confirmed by a team member, not by the owner.</summary>
    public static bool IsAutonomous(Milestone milestone) =>
        milestone.State == MilestoneStates.Confirmed && milestone.DecidedByKind == MilestoneDeciderKinds.TeamMember;

    /// <summary>
    /// The summary of <paramref name="all"/> milestones of the project for
    /// <paramref name="caller"/>, with the code totals by area of the
    /// <paramref name="listed"/> ones. The autonomy share counts each linked
    /// decision record once, among those decided by a team member or the
    /// owner; open records and records of the engine or an operator account
    /// do not count. It is null when no record counts.
    /// </summary>
    public static MilestoneSummary Summarize(IReadOnlyList<Milestone> all, IReadOnlyList<Milestone> listed, string caller)
    {
        var decided = all.SelectMany(milestone => milestone.Decisions)
            .Where(link => link.Choice is not null)
            .GroupBy(link => link.Key, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First().DecidedByKind)
            .ToArray();
        var team = decided.Count(kind => kind == MilestoneDeciderKinds.TeamMember);
        var owner = decided.Count(kind => kind == MilestoneDeciderKinds.Owner);
        return new(
            all.Count(milestone => !SeenBy(milestone, caller)),
            all.SelectMany(milestone => milestone.CourseCorrections
                    .Where(entry => entry.State == MilestoneCourseCorrectionStates.Open)
                    .Select(entry => new MilestoneOpenCourseCorrection(milestone.Id, entry.Id, entry.Text, entry.Author,
                        entry.At, entry.DecisionRecordKey)))
                .OrderByDescending(entry => entry.At)
                .ToArray(),
            team + owner == 0 ? null : Math.Round((decimal)team / (team + owner), 4),
            team,
            owner,
            listed.SelectMany(milestone => milestone.CodeChange.Areas)
                .GroupBy(area => area.Area, StringComparer.Ordinal)
                .Select(group => new MilestoneAreaChange(group.Key, group.Sum(area => area.FilesChanged),
                    group.Sum(area => area.LinesAdded), group.Sum(area => area.LinesRemoved)))
                .OrderByDescending(area => area.LinesAdded + area.LinesRemoved)
                .ThenBy(area => area.Area, StringComparer.Ordinal)
                .ToArray());
    }

    /// <summary>One entry per UTC calendar day of the milestones' <c>createdAt</c>, newest day first.</summary>
    public static IReadOnlyList<MilestoneDay> Days(IReadOnlyList<Milestone> milestones) => milestones
        .GroupBy(milestone => DateOnly.FromDateTime(Utc(milestone.CreatedAt)))
        .OrderByDescending(group => group.Key)
        .Select(group => new MilestoneDay(
            group.Key.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            group.Count(),
            group.Sum(milestone => milestone.CodeChange.LinesAdded),
            group.Sum(milestone => milestone.CodeChange.LinesRemoved),
            group.Sum(milestone => milestone.UiChange.ViewsChanged),
            group.Sum(milestone => milestone.Usage.Tokens),
            group.Sum(milestone => milestone.Usage.Cost),
            MergeModels(group.SelectMany(milestone => milestone.Usage.Models))))
        .ToArray();

    /// <summary>
    /// The usage of a set of cards: tokens (input, output, cache read and
    /// cache creation) and list-price cost per call, summed per model and in total.
    /// </summary>
    public static MilestoneUsage SumUsage(IReadOnlyList<TaskTokenSummary> cards)
    {
        var calls = cards.SelectMany(card => card.Entries).ToArray();
        return new(cards.Count,
            calls.Sum(Tokens),
            calls.Sum(call => call.EstimatedApiCostUsd),
            calls.All(call => call.ModelPriced || Tokens(call) == 0),
            MergeModels(calls.Select(call => new MilestoneModelUsage(
                string.IsNullOrWhiteSpace(call.Model) ? "(unknown)" : call.Model.Trim(), Tokens(call), call.EstimatedApiCostUsd))));

        static long Tokens(TaskTokenCall call) =>
            call.InputTokens + call.OutputTokens + call.CacheReadTokens + call.CacheCreationTokens;
    }

    /// <summary>
    /// The kind of an actor identity: team-member actors and instance ids
    /// (<see cref="TimelineActors.IsTeamMember"/>) are a team member, <c>human:</c> is the owner,
    /// service and operator-agent accounts are an operator, <c>engine</c> and
    /// <c>system</c> the engine.
    /// </summary>
    public static string KindOf(string? identity) =>
        TimelineActors.IsTeamMember(identity) ? MilestoneDeciderKinds.TeamMember
        : TimelineActors.IsOperatorAgent(identity) ? MilestoneDeciderKinds.Operator
        : StudioChangeActorKinds.Of(identity) switch
        {
            StudioChangeActorKinds.TeamMember => MilestoneDeciderKinds.TeamMember,
            StudioChangeActorKinds.Owner => MilestoneDeciderKinds.Owner,
            StudioChangeActorKinds.Engine => MilestoneDeciderKinds.Engine,
            _ => MilestoneDeciderKinds.Operator,
        };

    /// <summary>
    /// The kind of a decider on a record: its stored kind when it names the
    /// owner, a team member or the engine, otherwise the kind of its identity.
    /// </summary>
    public static string KindOf(StudioDecisionDecider decider) => decider.Kind switch
    {
        MilestoneDeciderKinds.Owner or MilestoneDeciderKinds.TeamMember or MilestoneDeciderKinds.Engine => decider.Kind,
        _ => KindOf(decider.Identity),
    };

    /// <summary>A decision record as a link: the first decider of its effective step that is no shadow; no choice while the record is open.</summary>
    public static MilestoneDecisionLink Link(StudioDecisionRecord record, string relation, string? cardKey = null)
    {
        var decider = record.Timeline.LastOrDefault(step => !step.IsAdvisory)?
            .Deciders.FirstOrDefault(candidate => !candidate.Shadow);
        var open = record.Status == StudioDecisionStatuses.Open;
        return new(record.Id, open ? null : record.Choice, decider?.Identity,
            decider is null ? MilestoneDeciderKinds.Engine : KindOf(decider), relation, cardKey);
    }

    private static IReadOnlyList<MilestoneModelUsage> MergeModels(IEnumerable<MilestoneModelUsage> models) => models
        .GroupBy(model => model.Model, StringComparer.OrdinalIgnoreCase)
        .Select(group => new MilestoneModelUsage(group.First().Model, group.Sum(model => model.Tokens),
            group.Sum(model => model.Cost)))
        .OrderByDescending(model => model.Tokens)
        .ThenBy(model => model.Model, StringComparer.Ordinal)
        .ToArray();

    private static DateTime Utc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
    };
}
