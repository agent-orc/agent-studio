using System.Text.RegularExpressions;

namespace AgentStudio.TaskServer.Contracts;

/// <summary>View and viewport shared by picture pairing and visual review.</summary>
public sealed partial record ScreenshotName(bool IsAfter, bool Named, string View, int? Width, string? Theme)
{
    /// <summary>False when the name holds only stage, width, theme and source; <see cref="View"/> is then a stand-in.</summary>
    public bool HasView { get; init; } = true;

    public static ScreenshotName Parse(string deliveredName)
    {
        var path = deliveredName.Replace('\\', '/');
        var name = path.StartsWith("results/", StringComparison.OrdinalIgnoreCase) ? path["results/".Length..] : path;
        var stem = SourceLabel().Replace(name[..^Path.GetExtension(name).Length], string.Empty);
        var theme = DesignReviewReferences.Theme(name);

        var folders = stem.Split('/').Select(part => part.Split(Separators, StringSplitOptions.RemoveEmptyEntries).ToList()).ToList();
        int? width = null;
        var themeRemoved = false;
        for (var folder = folders.Count - 1; folder >= 0; folder--)
        for (var index = folders[folder].Count - 1; index >= 0; index--)
        {
            var token = folders[folder][index];
            if (width is null && Viewport().Match(token) is { Success: true } match)
                width = int.Parse(match.Groups["width"].Value, System.Globalization.CultureInfo.InvariantCulture);
            else if (!themeRemoved && string.Equals(token, theme, StringComparison.OrdinalIgnoreCase))
                themeRemoved = true;
            else if (!IsStage(token))
                continue;
            folders[folder].RemoveAt(index);
        }
        var view = string.Join('/', folders.Where(parts => parts.Count > 0).Select(parts => string.Join('-', parts)))
            .ToLowerInvariant();
        return new ScreenshotName(VisualReviewEvidence.IsAfterScreenshot(name),
            stem.Split([.. Separators, '/']).Any(IsStage), view.Length == 0 ? "page" : view, width, theme)
            { HasView = view.Length > 0 };
    }

    private static readonly char[] Separators = ['-', '_', '.'];

    private static bool IsStage(string token)
        => VisualReviewEvidence.IsBaselineMarker(token) || token.Equals("after", StringComparison.OrdinalIgnoreCase);

    /// <summary>The source label of section 4.4 of the protocol contract; it does not name the view.</summary>
    [GeneratedRegex("--(real|mocked|pinned)(-[^/]*)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SourceLabel();

    [GeneratedRegex(@"^w?(?<width>\d{3,4})(px)?(x\d{3,4})?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Viewport();
}
