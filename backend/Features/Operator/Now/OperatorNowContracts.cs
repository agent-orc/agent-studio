using System.Text.Json.Serialization;

namespace AgentStudio.Operator;

/// <summary>
/// Answer of <c>GET /api/operator/now</c> (AGT-5398): the state of the Studio
/// on one phone screen. A part that could not be read is null and named in
/// <see cref="Unavailable"/>; the other parts are still answered.
/// </summary>
public sealed record OperatorNowResponse(DateTime At, string TimeZone, NowHealth? Health, NowCounts? Counts,
    IReadOnlyList<NowDay>? Days, IReadOnlyList<NowRunningCard>? Running, NowVersion? Version,
    IReadOnlyList<NowSubscription>? Subscriptions, IReadOnlyList<string> Unavailable)
{
    /// <summary>
    /// Changes the Studio found after a crash that wait for a person (AGT-5489).
    /// Null for a caller without installation access, or when it is unavailable.
    /// </summary>
    public int? Recoveries { get; init; }

    /// <summary>
    /// How sure the live version of each target with quick changes is (AGT-5585),
    /// the least sure first. Null when it is unavailable.
    /// </summary>
    public IReadOnlyList<NowSureness>? QuickChanges { get; init; }
}

/// <param name="Target">Beta or Master.</param>
/// <param name="Percent">Null until Studio counted the changes for the first time after its start.</param>
/// <param name="Open">Quick changes whose tests are not known yet.</param>
/// <param name="Estimate">There are too few changes to measure how often one has a fault.</param>
/// <param name="LastFullCheckAt">Null when no full check gave a result yet.</param>
/// <param name="CoveredDays">The days the kept test runs cover when that is less than 60; otherwise null.</param>
public sealed record NowSureness(string Project, string Target, int? Percent, int Open, bool Estimate, DateTime? LastFullCheckAt, int? CoveredDays);

/// <param name="State"><c>good</c>, <c>slow</c> or <c>broken</c>: the worst open problem.</param>
/// <param name="Problems">At most three, worst first.</param>
public sealed record NowHealth(string State, IReadOnlyList<NowProblem> Problems);

/// <param name="Text">One plain sentence.</param>
/// <param name="Target">Hash address of the Studio page that helps.</param>
public sealed record NowProblem(string Level, string Text, string Target);

/// <param name="Running">Cards somebody works on now, whatever their step.</param>
/// <param name="Waiting">Cards in Ready, in coding or in review that nobody works on now; parked cards are left out.</param>
/// <param name="InReview">Every card in automatic review, so it overlaps the two counts above.</param>
/// <param name="FinishedToday">The last entry of the days; null while the days are unavailable.</param>
public sealed record NowCounts(int Running, int Waiting, int InReview, int? FinishedToday);

/// <param name="Date">Local date of the workspace time zone, <c>yyyy-MM-dd</c>.</param>
public sealed record NowDay(string Date, int Finished);

/// <param name="Step"><c>coding</c>, <c>review</c> or <c>merge</c>.</param>
/// <param name="Minutes">Whole minutes in this step; null when its start is not recorded.</param>
public sealed record NowRunningCard(string Key, string Title, string Project, string Step, int? Minutes,
    IReadOnlyList<NowStep> Steps)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Summary { get; init; }
}

public sealed record NowStep(string Step, DateTime? StartedAt, DateTime? EndedAt);

/// <param name="Name">Version without commit hash; null when only a hash is known.</param>
/// <param name="SwitchedAt">When the server switched to it; null when no switch is recorded.</param>
/// <param name="Healthy">Null while a switch is running or when none is recorded.</param>
public sealed record NowVersion(string? Name, DateTime? SwitchedAt, bool? Healthy);

public sealed record NowSubscription(string Provider, double UsedPercent, DateTime? ResetsAt);
