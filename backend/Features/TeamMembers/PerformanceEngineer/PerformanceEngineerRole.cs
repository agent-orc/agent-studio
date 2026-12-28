using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.TeamMembers;

/// <summary>
/// The Performance engineer (AGT-5640): reads the page speed measurements of the last deploys and
/// drafts cards for the slowest pages. It changes no code and no limit.
/// </summary>
internal static class PerformanceEngineerRole
{
    internal const string Id = "performance-engineer";
    internal const string Area = "frontend.speed";
    internal const string PageKind = "page-speed";
    internal const string CardKind = "page-speed-card";
    internal const string MeasuredBefore = "Measured before:";
    internal const string ValueToReach = "Value to reach:";
    private const int CardsShown = 5;
    private const int BriefLength = 600;

    internal const string Prompt = """
        The platform writes status, statusReason and figures from the page speed measurements. statusReason is the first line of the report, so do not repeat it.
        The source page-speed:deploys names the measured deploys and explains the columns; each other page-speed source is one page over these deploys.
        Report a page that is over a limit with the page, the value, the limit and the cause, and cite its source. Name a cause only when the columns, the largest answers or the change between two deploys support it. Otherwise say that the cause is open.
        A draft card is for one page and cites the source of that page. Its draftPrompt has one line "Measured before:" with the value and the deploy, and one line "Value to reach:" with the value the card has to reach. Never propose to change a limit.
        A page-speed-card source is a card you drafted before. When it is delivered and a later deploy is measured, compare the value with its "Value to reach:" and say whether the card reached it.
        When there are no measurements, say so and name no values.
        """;

    internal static bool Is(TeamMemberActivationV1 activation) => (activation.RoleId ?? activation.Descriptor.Id) == Id;

    /// <summary>A card of this role needs a measured page and both values, so its result can be checked after delivery.</summary>
    internal static string? Validate(TeamMemberItemDraftV1 item, TeamMemberActivationV1 activation, TeamMemberGroundsV1 grounds)
    {
        if (!Is(activation) || !item.DraftCard) return null;
        if (!grounds.Sources.Any(source => source is { Kind: PageKind, Measured: true } && source.Ref != PerformanceEngineerSources.DeploysRef
                && item.Evidence.Any(evidence => evidence.Ref == source.Ref)))
            return "page-speed-evidence-required";
        return item.DraftPrompt is { } brief && brief.Contains(MeasuredBefore, StringComparison.OrdinalIgnoreCase)
            && brief.Contains(ValueToReach, StringComparison.OrdinalIgnoreCase) ? null : "page-speed-values-required";
    }

    /// <summary>The cards this member drafted, newest first, with their brief and the lane of the card they became.</summary>
    internal static IEnumerable<TeamMemberGroundsSourceV1> CardSources(IEnumerable<TeamMemberItemV1> priorItems,
        Func<string, TaskInfo?> findCard)
        => priorItems.Where(item => item is { Kind: TeamMemberItemKinds.Proposal, DraftCard: true })
            .OrderByDescending(item => item.CreatedAtUtc).Take(CardsShown).Select(item =>
            {
                var card = item.PromotedTaskKey is { } key ? findCard(key) : null;
                var progress = item.PromotedTaskKey is null ? $"no card yet, proposal {item.State}"
                    : card is null ? $"card {item.PromotedTaskKey}, lane unknown"
                    : FormattableString.Invariant($"card {item.PromotedTaskKey} in {card.State} since {card.EnteredLaneAt:yyyy-MM-dd HH:mm} UTC");
                var brief = (item.DraftPrompt ?? item.Body).Trim();
                return new TeamMemberGroundsSourceV1("page-speed-card:" + item.Id, CardKind, item.Project, 90,
                    $"{item.Title}. Drafted {item.CreatedAtUtc:yyyy-MM-dd}; {progress}. {ValuesOf(brief)}", false,
                    ObservedAtUtc: item.UpdatedAtUtc) { Area = Area };
            });

    /// <summary>The two value lines of a brief; a long brief keeps them wherever they stand.</summary>
    private static string ValuesOf(string brief)
    {
        var lines = brief.Split('\n').Select(line => line.Trim())
            .Where(line => line.Contains(MeasuredBefore, StringComparison.OrdinalIgnoreCase)
                || line.Contains(ValueToReach, StringComparison.OrdinalIgnoreCase)).ToArray();
        var text = lines.Length > 0 ? string.Join(" ", lines) : brief;
        return text.Length > BriefLength ? text[..BriefLength] : text;
    }
}
