using System.Text.RegularExpressions;
using AgentStudio.Deploy;
using AgentStudio.Pipeline;
using AgentStudio.Projects;
using AgentStudio.Tasks;
using AgentStudio.TeamMembers;

namespace AgentStudio.Operator;

/// <summary>Pure rules of the phone's card page: the state in one word, the steps, the result text and the live version.</summary>
internal static partial class OperatorCardBriefProjection
{
    public const int MaxPictures = 6;
    public const int MaxWaits = 20;
    private const int SummaryLimit = 600;
    private const int ResultLimit = 500;
    private const int ResultSentences = 3;

    /// <param name="finishedAt">When the card was finished; null while it is not, also for an archived card that never was.</param>
    public static string State(string lane, DateTime? finishedAt, bool live) => lane switch
    {
        TaskStates.Ready => CardBriefStates.InLine,
        TaskStates.Progress => CardBriefStates.InWork,
        TaskStates.AutoReview => CardBriefStates.InReview,
        TaskStates.HumanReview => CardBriefStates.WaitsForPerson,
        TaskStates.FailedPickup or TaskStates.CodeNotComplete or TaskStates.Escalated => CardBriefStates.Stuck,
        TaskStates.Completed or TaskStates.Archive => live ? CardBriefStates.Live
            : finishedAt is null && lane == TaskStates.Archive ? CardBriefStates.Closed : CardBriefStates.Finished,
        _ => CardBriefStates.NotStarted,
    };

    /// <summary>
    /// The steps of the last round. Work that runs now has the steps of the Now
    /// page; everything else comes from the recorded lane changes. A card that
    /// waits for its next round has none.
    /// </summary>
    public static IReadOnlyList<NowStep> Steps(NowCardFacts card, IEnumerable<TimelineEvent> ledger, DateTime? finishedAt, DateTime now)
    {
        if (OperatorNowProjection.Running(card, now) is { } running) return running.Steps;
        var task = card.Task;
        if (LaneOrder.Level(task.State) < LaneOrder.Level(TaskStates.Progress)) return [];

        var rows = ledger.OrderBy(row => row.Ts).ToArray();
        var moves = rows.Where(row => row.Kind == TimelineEventKinds.LaneChanged)
            .Select(row => (At: Utc(row.Ts), To: row.Details?.GetValueOrDefault("to"))).ToArray();
        DateTime? Left(int index) => index + 1 < moves.Length ? moves[index + 1].At : null;

        var steps = new List<NowStep>();
        var coded = Array.FindLastIndex(moves, move => move.To == TaskStates.Progress);
        if (coded >= 0) steps.Add(new(NowSteps.Coding, moves[coded].At, Left(coded)));
        else if (task.State == TaskStates.Progress && task.EnteredLaneAt != default)
            steps.Add(new(NowSteps.Coding, Utc(task.EnteredLaneAt), null));

        var reviewed = Array.FindIndex(moves, Math.Max(coded, 0), move => move.To == TaskStates.AutoReview);
        var review = reviewed < 0 ? null : new NowStep(NowSteps.Review, moves[reviewed].At, Left(reviewed));

        // Only a merge of this round counts; an earlier one belongs to work that was done again.
        var since = review?.StartedAt ?? steps.LastOrDefault()?.StartedAt;
        var merged = rows.LastOrDefault(row => row.Kind == TimelineEventKinds.IntegrationSucceeded && !(Utc(row.Ts) < since));
        if (merged is not null)
        {
            var end = Utc(merged.Ts);
            var start = card.Execution?.Steps.Where(step => PipelineCatalogue.GitStepIds.Contains(step.StepId))
                .Select(step => step.StartedAt is { } at ? Utc(at) : (DateTime?)null).Where(at => !(at < since) && at <= end).Min();
            // The merge runs inside the review lane, so the review ends where the merge begins.
            if (review is not null && start > review.StartedAt && !(review.EndedAt < start)) review = review with { EndedAt = start };
            if (review is not null) steps.Add(review);
            steps.Add(new(NowSteps.Merge, start, end));
        }
        else if (review is not null) steps.Add(review);

        if (finishedAt is { } finished) steps.Add(new(NowSteps.Finished, null, Utc(finished)));
        return steps;
    }

    /// <summary>The short version a person or the Studio wrote, else the summary of the card.</summary>
    public static string? Summary(TaskInfo task, TeamBriefText text)
        => text.Sentences(task.ShortVersion ?? task.Summary, 4, SummaryLimit) is { Length: > 0 } summary ? summary : null;

    /// <summary>
    /// What came out: the solution sentence of the Studio's report, else the
    /// first sentences the agent wrote. A scaffold the Studio wrote because a
    /// report was missing is no result.
    /// </summary>
    public static string? Result(string? report, string? agentReport, TeamBriefText text)
    {
        if (report?.Contains(TaskTransitionService.ResultScaffoldMarker, StringComparison.Ordinal) == false
            && Solution().Match(report) is { Success: true } solution
            && text.Sentences(solution.Groups["text"].Value, ResultSentences, ResultLimit) is { Length: > 0 } sentence) return sentence;
        return agentReport is not null
            && text.Sentences(ReportFact().Replace(agentReport, ""), ResultSentences, ResultLimit) is { Length: > 0 } words ? words : null;
    }

    /// <summary>
    /// The version of a project with deploy records that brought the card live: the first production
    /// deployment of a release that lists it. Null after that place went back to an older release.
    /// </summary>
    public static CardBriefVersion? Version(string key, IReadOnlyList<ReleaseRecord> releases, IReadOnlyList<DeploymentRecord> deployments)
    {
        var byId = releases.ToDictionary(item => item.Release.Id, StringComparer.Ordinal);
        return deployments.Where(run => run.State == DeploymentStates.Succeeded && run.FinishedAtUtc is not null
                && byId.GetValueOrDefault(run.ReleaseId)?.Environments
                    .Any(environment => environment.Id == run.EnvironmentId && environment.Kind == EnvironmentKinds.Production) == true)
            .OrderBy(run => run.FinishedAtUtc).ThenBy(run => run.Id, StringComparer.Ordinal)
            .GroupBy(run => (run.EnvironmentId, run.Tenant))
            .Select(place => (First: place.FirstOrDefault(run => byId[run.ReleaseId].Release.CardKeys.Contains(key, StringComparer.OrdinalIgnoreCase)),
                Now: byId[place.Last().ReleaseId].Release))
            .Where(place => place.First is not null && place.Now.CreatedAtUtc >= byId[place.First.ReleaseId].Release.CreatedAtUtc)
            .OrderBy(place => place.First!.FinishedAtUtc)
            .Select(place => Named(byId[place.First!.ReleaseId].Release, place.First.FinishedAtUtc!.Value)).FirstOrDefault();
    }

    /// <summary>The version of the running Studio that brought the card.</summary>
    public static CardBriefVersion? Version(string key, InstanceDeployOverlay instance)
        => instance.LiveCardReleases.TryGetValue(key, out var id)
            && instance.LiveReleases.FirstOrDefault(release => release.Id == id) is { } release
            ? Named(release, instance.LiveSince.GetValueOrDefault(id, release.CreatedAtUtc)) : null;

    private static CardBriefVersion Named(Release release, DateTime at)
        => new(OperatorNowProjection.VersionName(release.Version, release.CommitSha), Utc(at));

    private static DateTime Utc(DateTime value)
        => value.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(value, DateTimeKind.Utc) : value.ToUniversalTime();

    [GeneratedRegex(@"(?m)^[ \t]*[-*][ \t]+\**Solution:?\**:?[ \t]*(?<text>[^\r\n]+)")]
    private static partial Regex Solution();

    /// <summary>Facts at the head of a report that are no sentence about the result.</summary>
    [GeneratedRegex(@"(?m)^[ \t]*(?:[-*][ \t]+)?\**(?:Result|Case|Duration|Files|Tests|Grade|Status|Category|Result SHA|Branch|Commit|Problem)\**:.*$",
        RegexOptions.IgnoreCase)]
    private static partial Regex ReportFact();
}
