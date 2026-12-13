using System.Text.RegularExpressions;
using AgentStudio.Git;
using AgentStudio.Shared;

namespace AgentStudio.Milestones;

/// <summary>
/// The two comparisons of a milestone with the previous confirmed one
/// (AGT-5024): code changed per top-level area and the before and after
/// screenshot per view. Pure, so tests check the rules without git or cards.
/// </summary>
public static class MilestoneComparison
{
    /// <summary>Folders whose direct subfolders are areas of their own.</summary>
    private static readonly string[] AreaContainers = ["backend/Features", "frontend/src/app/features", "docs"];

    /// <summary>The area of a file whose path has no folder.</summary>
    public const string RootArea = "(root)";

    /// <summary>
    /// The top-level area of a repository path: <c>backend/Features/&lt;name&gt;</c>,
    /// <c>frontend/src/app/features/&lt;name&gt;</c> and <c>docs/&lt;name&gt;</c> for files
    /// in a subfolder of those, the container itself for a file directly in it,
    /// otherwise the first folder, and <see cref="RootArea"/> for a file at the root.
    /// </summary>
    public static string AreaOf(string path)
    {
        var normalized = path.Replace('\\', '/').Trim('/');
        foreach (var container in AreaContainers)
        {
            if (!normalized.StartsWith(container + "/", StringComparison.Ordinal)) continue;
            var rest = normalized[(container.Length + 1)..];
            var slash = rest.IndexOf('/');
            return slash > 0 ? container + "/" + rest[..slash] : container;
        }
        var first = normalized.IndexOf('/');
        return first > 0 ? normalized[..first] : RootArea;
    }

    /// <summary>Files changed and lines added and removed per area, largest change first. Binary files count as files without lines.</summary>
    public static IReadOnlyList<MilestoneAreaChange> GroupByArea(IEnumerable<GitFileLineChange> files) =>
        files.GroupBy(file => AreaOf(file.Path), StringComparer.Ordinal)
            .Select(group => new MilestoneAreaChange(group.Key, group.Count(),
                group.Sum(file => file.Added ?? 0), group.Sum(file => file.Removed ?? 0)))
            .OrderByDescending(area => area.LinesAdded + area.LinesRemoved)
            .ThenByDescending(area => area.FilesChanged)
            .ThenBy(area => area.Area, StringComparer.Ordinal)
            .ToArray();

    /// <summary>One screenshot of a card, as the comparison reads it.</summary>
    public sealed record CardScreenshot(string CardKey, TaskScreenshot Screenshot);

    private static readonly Regex Variant = new(
        "^(light|dark|desktop|mobile|phone|tablet|wide|narrow|before|after|final|\\d{2,4}(px)?|\\d{2,4}x\\d{2,4}|v\\d+|\\d+)$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static readonly Regex Generic = new("^(test-failed|test-finished|screenshot|image|shot)?$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    /// <summary>
    /// The view a screenshot shows. Screenshots carry no view field, so the
    /// view is the file name without its source label (<c>--real</c>, ...)
    /// and without trailing theme, viewport, step or <c>before</c>/<c>after</c>
    /// parts: <c>progress-view-dark-1440--real.png</c> shows <c>progress-view</c>.
    /// A generic Playwright name such as <c>test-failed-1.png</c> takes the
    /// spec or folder caption instead.
    /// </summary>
    public static string ViewOf(TaskScreenshot screenshot)
    {
        var stem = Path.GetFileNameWithoutExtension(screenshot.FileName);
        var label = stem.LastIndexOf("--", StringComparison.Ordinal);
        if (label > 0) stem = stem[..label];
        var parts = Regex.Split(stem.ToLowerInvariant(), "[-_. ]+").Where(part => part.Length > 0).ToList();
        while (parts.Count > 0 && Variant.IsMatch(parts[^1])) parts.RemoveAt(parts.Count - 1);
        var view = string.Join('-', parts);
        return Generic.IsMatch(view) ? Caption(screenshot) : view;

        static string Caption(TaskScreenshot screenshot) =>
            string.IsNullOrWhiteSpace(screenshot.Caption) ? "(unnamed)" : screenshot.Caption.Trim().ToLowerInvariant();
    }

    /// <summary>
    /// The before and after screenshot of each view taken after
    /// <paramref name="afterUtc"/> (exclusive; null for the first milestone)
    /// up to <paramref name="untilUtc"/> (inclusive): the earliest and the latest.
    /// A screenshot of a failed test shows no state of the view and is left
    /// out. A view with one screenshot has it as both before and after.
    /// </summary>
    public static IReadOnlyList<MilestoneViewChange> SelectViews(IEnumerable<CardScreenshot> screenshots,
        DateTime? afterUtc, DateTime untilUtc) =>
        screenshots
            .Where(entry => (afterUtc is null || entry.Screenshot.TimestampUtc > afterUtc)
                && entry.Screenshot.TimestampUtc <= untilUtc
                && !string.Equals(entry.Screenshot.Status, "failed", StringComparison.OrdinalIgnoreCase))
            .GroupBy(entry => ViewOf(entry.Screenshot), StringComparer.Ordinal)
            .Select(group =>
            {
                var ordered = group.OrderBy(entry => entry.Screenshot.TimestampUtc)
                    .ThenBy(entry => entry.CardKey, StringComparer.Ordinal)
                    .ThenBy(entry => entry.Screenshot.RelativePath, StringComparer.Ordinal)
                    .ToList();
                return new MilestoneViewChange(group.Key, Shot(ordered[0]), Shot(ordered[^1]));
            })
            .OrderBy(view => view.View, StringComparer.Ordinal)
            .ToArray();

    private static MilestoneScreenshot Shot(CardScreenshot entry) => new(entry.CardKey,
        entry.Screenshot.TimestampUtc, entry.Screenshot.RelativePath, entry.Screenshot.Url, entry.Screenshot.Caption);
}
