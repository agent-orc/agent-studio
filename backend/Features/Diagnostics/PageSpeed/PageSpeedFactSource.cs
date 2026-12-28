using AgentStudio.Operator;

namespace AgentStudio.Diagnostics;

/// <summary>
/// One Needs-you item per page and deploy that made it too slow. The key names both, so a page that
/// stays slow raises nothing new; the item ends when the values it names are within their limits.
/// </summary>
internal sealed class PageSpeedFactSource(PageSpeedHistory history, PageSpeedService pages) : IOperatorDecisionFactSource
{
    public IReadOnlyList<string> Types { get; } = [OperatorDecisionTypes.PageTooSlow];

    public IReadOnlyList<OperatorDecisionFact>? Collect(DateTime nowUtc)
        => history.Read() is not { } measurements ? null : pages.Policy.Crossings(measurements).Select(crossing =>
        {
            var reason = $"{crossing.Page.Title} became too slow with {crossing.Deploy.Name}: {PageSpeedPolicy.Describe(crossing)}.";
            return new OperatorDecisionFact(OperatorDecisionTypes.PageTooSlow,
                $"{OperatorDecisionTypes.PageTooSlow}|{crossing.Page.Id}|{crossing.Deploy.Id}", null, null, reason,
                crossing.Measurement.MeasuredAtUtc.UtcDateTime, [new("Speed of the pages", "/#/insights")],
                Title: $"{crossing.Page.Title} became too slow")
            {
                PlainReason = reason,
            };
        }).ToArray();
}
