using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;

namespace AgentStudio.Docs.Dossier;

/// <summary>
/// Counts the same valid inline decision-point convention consumed by the
/// browser host without executing repository-authored HTML.
/// </summary>
public static partial class WorkbenchDecisionPointCounter
{
    private static readonly HashSet<string> Kinds = new(StringComparer.Ordinal)
        { "single", "multi", "confirm" };

    public static int Count(string html) => Points(html, includeDecided: false).Count;

    // Keep decision IDs, kinds, and option validation aligned with the queue.
    internal static IReadOnlyList<WorkbenchDecisionPoint> Points(string html, bool includeDecided)
    {
        if (string.IsNullOrWhiteSpace(html)) return [];
        var document = new HtmlParser().ParseDocument(html);
        var decisionIds = new HashSet<string>(StringComparer.Ordinal);
        var points = new List<WorkbenchDecisionPoint>();
        foreach (var element in document.QuerySelectorAll("[data-decision-id][data-decision-kind]"))
        {
            var decided = element.GetAttribute("data-decision-status") == "decided";
            if (!includeDecided && decided) continue;
            var id = element.GetAttribute("data-decision-id")?.Trim() ?? "";
            var kind = element.GetAttribute("data-decision-kind")?.Trim() ?? "";
            if (!SafeId().IsMatch(id) || !Kinds.Contains(kind) || decisionIds.Contains(id))
                continue;

            var optionIds = new HashSet<string>(StringComparer.Ordinal);
            var options = new List<IElement>();
            foreach (var option in element.QuerySelectorAll("[data-option-id]"))
            {
                var optionId = option.GetAttribute("data-option-id")?.Trim() ?? "";
                if (SafeId().IsMatch(optionId) && optionIds.Add(optionId)) options.Add(option);
            }
            if (optionIds.Count == 0) continue;

            decisionIds.Add(id);
            points.Add(new(id, kind, decided, element, options));
        }
        return points;
    }

    [GeneratedRegex("^[A-Za-z0-9_-]{1,80}$", RegexOptions.CultureInvariant)]
    private static partial Regex SafeId();
}

internal sealed record WorkbenchDecisionPoint(
    string Id, string Kind, bool Decided, IElement Element, IReadOnlyList<IElement> Options);
