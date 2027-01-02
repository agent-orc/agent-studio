using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentStudio.TaskServer.Contracts;

/// <summary>
/// Design-rule material for the visual review (AGT-5041): the soft rules of the
/// Studio design rules file and the Increment 3 reference image of each
/// delivered screenshot whose view has one. The local aspect runner and the
/// remote review runner share this selection; each attaches the references
/// within its own image limit.
/// </summary>
public static class DesignReviewReferences
{
    public const string RulesPath = "docs/quality/design/studio-design-rules.md";
    public const string RouteMapPath = "docs/design/reference/routes.json";
    public const string ReferenceDirectory = "docs/design/reference";

    /// <summary>A soft rule from the <c>design-rules</c> block.</summary>
    public sealed record SoftRule(string Id, string Statement);

    /// <summary>
    /// One reference image: the mapped view, its title and Studio routes, the
    /// theme, the repository-relative image path, and the delivered
    /// screenshots it is the reference for.
    /// </summary>
    public sealed record ReferenceImage(
        string View,
        string Title,
        IReadOnlyList<string> Routes,
        string Theme,
        string RelativePath,
        IReadOnlyList<string> Screenshots);

    /// <summary>The soft rules of the repository's rules file, with a note when none could be read.</summary>
    public sealed record SoftRuleSet(IReadOnlyList<SoftRule> Rules, string? Problem);

    private sealed record RouteMap(IReadOnlyList<RouteView>? Views);

    private sealed record RouteView(string View, string? Title, IReadOnlyList<string>? Match, IReadOnlyList<string>? Routes);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>Reads the soft rules (id and statement) from the fenced <c>design-rules</c> block.</summary>
    public static SoftRuleSet ParseSoftRules(string markdown)
    {
        var block = Regex.Match(markdown, @"^```design-rules[ \t]*\r?\n(?<json>[\s\S]*?)^```[ \t]*\r?$", RegexOptions.Multiline);
        if (!block.Success) return new([], "The rules file has no design-rules block.");
        try
        {
            using var document = JsonDocument.Parse(block.Groups["json"].Value);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
                return new([], "The design-rules block is not a JSON array.");
            var rules = document.RootElement.EnumerateArray()
                .Where(rule => rule.ValueKind == JsonValueKind.Object
                    && Text(rule, "kind") == "soft"
                    && Regex.IsMatch(Text(rule, "id") ?? string.Empty, @"^DR-\d+$")
                    && !string.IsNullOrWhiteSpace(Text(rule, "statement")))
                .Select(rule => new SoftRule(Text(rule, "id")!, Text(rule, "statement")!.Trim()))
                .ToArray();
            return new(rules, rules.Length == 0 ? "The design-rules block lists no soft rule." : null);
        }
        catch (JsonException ex)
        {
            return new([], $"The design-rules block is not valid JSON: {ex.Message}");
        }

        static string? Text(JsonElement rule, string name) =>
            rule.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    public static SoftRuleSet LoadSoftRules(string? repositoryPath)
    {
        if (string.IsNullOrWhiteSpace(repositoryPath)) return new([], "No repository checkout was available.");
        var path = Path.Combine(repositoryPath, RulesPath);
        try
        {
            return File.Exists(path) ? ParseSoftRules(File.ReadAllText(path)) : new([], $"{RulesPath} does not exist.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new([], $"{RulesPath} could not be read: {ex.Message}");
        }
    }

    /// <summary>Reads <c>light</c> or <c>dark</c> from screenshot names such as <c>after-1920-light.png</c>.</summary>
    public static string? Theme(string name)
    {
        var match = Regex.Match(Path.ChangeExtension(name.Replace('\\', '/'), null) ?? name,
            @"(?:^|[-_./])(light|dark)(?=$|[-_./])", RegexOptions.IgnoreCase | RegexOptions.RightToLeft);
        return match.Success ? match.Groups[1].Value.ToLowerInvariant() : null;
    }

    /// <summary>
    /// Selects at most <paramref name="limit"/> reference images for the
    /// delivered after screenshots, in screenshot order. A screenshot maps to
    /// the view whose match key appears rightmost in its name as a whole
    /// segment (<c>board/after-1440-light.png</c>, <c>projects-wiki-after.png</c>);
    /// the longer key wins at the same position. The theme comes from the name
    /// and defaults to light. A screenshot without a mapped view or without a
    /// rendered image gets no reference.
    /// </summary>
    public static IReadOnlyList<ReferenceImage> Select(string? repositoryPath, IEnumerable<string> screenshotNames, int limit)
    {
        if (limit <= 0 || string.IsNullOrWhiteSpace(repositoryPath)) return [];
        var views = LoadViews(repositoryPath);
        if (views.Count == 0) return [];
        var selected = new List<ReferenceImage>();
        foreach (var name in screenshotNames.Where(VisualReviewEvidence.IsAfterScreenshot))
        {
            var view = MatchView(name, views);
            if (view is null) continue;
            var theme = Theme(name) ?? "light";
            var relative = $"{ReferenceDirectory}/{view.View}-{theme}.png";
            var existing = selected.FindIndex(reference => reference.RelativePath == relative);
            if (existing >= 0)
            {
                selected[existing] = selected[existing] with { Screenshots = [.. selected[existing].Screenshots, name] };
                continue;
            }
            if (selected.Count == limit || !File.Exists(Path.Combine(repositoryPath, relative))) continue;
            selected.Add(new ReferenceImage(view.View, view.Title ?? view.View, view.Routes ?? [], theme, relative, [name]));
        }
        return selected;
    }

    /// <summary>
    /// The design-rule section of a visual-review prompt. <paramref name="locate"/>
    /// names where the reviewer finds each reference (an attachment number or
    /// an absolute path).
    /// </summary>
    public static string PromptSection(SoftRuleSet rules, IReadOnlyList<ReferenceImage> references,
        Func<int, ReferenceImage, string> locate, bool cardDesign = false)
    {
        var lines = new List<string>
        {
            string.Empty,
            $"## Studio soft design rules ({RulesPath})",
        };
        if (rules.Rules.Count == 0)
            lines.Add($"No soft rule is available: {rules.Problem}");
        else
        {
            lines.Add("Check every delivered after screenshot against each soft rule below. Hard rules are enforced by lint and are not judged here.");
            lines.AddRange(rules.Rules.Select(rule => $"- {rule.Id}: {rule.Statement}"));
        }
        lines.Add(string.Empty);
        if (cardDesign)
        {
            lines.Add("For soft-rule violations cite the rule id, screenshot and region. Compare each approved pair independently of the soft rules.");
            return string.Join('\n', lines) + "\n";
        }
        lines.Add("## Increment 3 reference images");
        if (references.Count == 0)
            lines.Add($"No reference image is attached: no delivered after screenshot names a view mapped in {RouteMapPath}, or the image limit leaves no room.");
        else
        {
            for (var i = 0; i < references.Count; i++)
            {
                var reference = references[i];
                lines.Add($"- {locate(i, reference)}: {reference.RelativePath} ({reference.Title}, {reference.Theme} theme; " +
                    $"Studio routes {string.Join(", ", reference.Routes)}) for {string.Join(", ", reference.Screenshots.Select(name => JsonSerializer.Serialize(name)))}");
            }
            lines.Add("Each reference shows the approved Increment 3 look of the same view. Compare the matching screenshot with it.");
        }
        lines.Add(string.Empty);
        lines.Add("For every soft-rule violation, return `concerns`, start the summary with the rule id (for example `DR-23: ...`), " +
            "and name the rule id, the screenshot and the region in `evidence_checked`. A difference from a reference image is a finding " +
            "only when a soft rule covers it; cite that rule. Do not report other differences from the reference.");
        return string.Join('\n', lines) + "\n";
    }

    private static IReadOnlyList<RouteView> LoadViews(string repositoryPath)
    {
        try
        {
            var path = Path.Combine(repositoryPath, RouteMapPath);
            if (!File.Exists(path)) return [];
            var map = JsonSerializer.Deserialize<RouteMap>(File.ReadAllText(path), Json);
            return map?.Views?.Where(view => Regex.IsMatch(view?.View ?? string.Empty, "^[a-z0-9-]+$")).ToArray() ?? [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return [];
        }
    }

    internal static string? MatchCardView(string name, IEnumerable<string> views)
        => MatchView(name, views.Distinct().Select(view => new RouteView(view, null, null, null)).ToArray())?.View;

    private static RouteView? MatchView(string screenshotName, IReadOnlyList<RouteView> views)
    {
        var name = (Path.ChangeExtension(screenshotName.Replace('\\', '/'), null) ?? screenshotName).ToLowerInvariant();
        RouteView? best = null;
        var bestEnd = -1;
        var bestLength = 0;
        foreach (var view in views)
        {
            foreach (var key in (view.Match ?? []).Append(view.View).Where(key => !string.IsNullOrWhiteSpace(key)))
            {
                var match = Regex.Match(name, $@"(?:^|[-_./]){Regex.Escape(key.ToLowerInvariant())}(?=$|[-_./])", RegexOptions.RightToLeft);
                if (!match.Success) continue;
                var end = match.Index + match.Length;
                if (end > bestEnd || (end == bestEnd && key.Length > bestLength))
                    (best, bestEnd, bestLength) = (view, end, key.Length);
            }
        }
        return best;
    }
}
