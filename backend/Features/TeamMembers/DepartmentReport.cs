using System.Text.RegularExpressions;

namespace AgentStudio.TeamMembers;

public sealed record TeamMemberFigureDraft(string Name, double Value, string Unit, string Source);
public sealed record TeamMemberFigureTrend(string Direction, double PreviousValue, DateTimeOffset PreviousAt);
public sealed record TeamMemberFigure(string Name, double Value, string Unit, string Source, TeamMemberFigureTrend? Trend);

internal static partial class DepartmentReport
{
    internal const string Template = "department-v1";

    // Older project activations still carry their role's previous descriptor revision.
    internal static bool AppliesTo(TeamMemberActivationV1 activation) =>
        activation.Descriptor.Report.Template == Template ||
        activation.Place is { Kind: TeamMemberPlaces.Project } && activation.Descriptor.Report.Template is
            "security-v1" or "reliability-v1" or "quality-v1" or "design-v1" or "product-v1" or "docs-v1" or "cost-v1";

    internal const string Prompt = """
        For department-v1 also supply top-level "status" (good, watch or bad), "statusReason" (one sentence),
        and "figures" (3 to 5 entries, each with a distinct stable name, numeric value, unit and source reference).
        Use measured values from your sources. When grounds include measuredFigures, the platform publishes
        those figures and computes weekly trends. When departmentWatchReason is present, report watch with that reason.
        """;

    internal static TeamMemberOccurrenceResponseV1 WithMeasurements(TeamMemberOccurrenceResponseV1 response, TeamMemberGroundsV1 grounds)
    {
        if (grounds.MeasuredFigures is { } figures)
            response = response with { Figures = figures };
        if (grounds.DepartmentWatchReason is { } reason)
            response = response with { Status = "watch", StatusReason = reason };
        else if (grounds.DepartmentGoodReason is { } good)
            response = response with { Status = "good", StatusReason = good };
        return response;
    }

    internal static string? Validate(TeamMemberOccurrenceResponseV1 response)
    {
        if (response.Status is not ("good" or "watch" or "bad") ||
            !Text(response.StatusReason, 300) || SentenceBoundary().IsMatch(response.StatusReason!.Trim()))
            return "department-status-invalid";
        if (response.Figures is not { Count: >= 3 and <= 5 } figures ||
            figures.Any(figure => figure is null || !Text(figure.Name, 80) ||
                !double.IsFinite(figure.Value) || !Text(figure.Unit, 40) || !Text(figure.Source, 240)) ||
            figures.Select(figure => figure!.Name.Trim()).Distinct(StringComparer.Ordinal).Count() != figures.Count)
            return "department-figures-invalid";
        return null;
    }

    private static bool Text(string? value, int limit) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= limit && !value.Any(char.IsControl);

    [GeneratedRegex(@"[.!?]\s+\p{Lu}", RegexOptions.CultureInvariant)]
    private static partial Regex SentenceBoundary();
}
