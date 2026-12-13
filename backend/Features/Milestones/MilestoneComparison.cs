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

    /// <summary>The most files <see cref="MilestoneCodeChange.TopFiles"/> lists.</summary>
    public const int TopFileLimit = 10;

    private static readonly string[] TestFolders = ["test", "tests", "__tests__", "e2e", "spec", "specs"];

    /// <summary>
    /// Whether a repository path is a test: a file in a <c>*.Tests</c> or
    /// <c>*.Test</c> project or in a <c>test</c>, <c>tests</c>, <c>__tests__</c>,
    /// <c>e2e</c>, <c>spec</c> or <c>specs</c> folder, or a file named
    /// <c>*.spec.*</c>, <c>*.test.*</c>, <c>*Tests.cs</c>, <c>*Test.cs</c>,
    /// <c>test_*.py</c> or <c>*_test.*</c>.
    /// </summary>
    public static bool IsTestPath(string path)
    {
        var parts = path.Replace('\\', '/').Trim('/').Split('/');
        foreach (var folder in parts[..^1])
        {
            if (folder.EndsWith(".Tests", StringComparison.OrdinalIgnoreCase)
                || folder.EndsWith(".Test", StringComparison.OrdinalIgnoreCase)
                || TestFolders.Contains(folder, StringComparer.OrdinalIgnoreCase)) return true;
        }
        var name = parts[^1];
        var stem = Path.GetFileNameWithoutExtension(name);
        return stem.EndsWith(".spec", StringComparison.OrdinalIgnoreCase)
            || stem.EndsWith(".test", StringComparison.OrdinalIgnoreCase)
            || stem.EndsWith("_test", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("test_", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".py", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith("Tests.cs", StringComparison.Ordinal)
            || name.EndsWith("Test.cs", StringComparison.Ordinal);
    }

    /// <summary>
    /// The compared code change: per area, the totals, the test files and
    /// their lines, and the <see cref="TopFileLimit"/> files with the most
    /// changed lines. Binary files count as files without lines.
    /// </summary>
    public static MilestoneCodeChange Compared(string? fromMilestoneId, string? fromCommit,
        IReadOnlyList<GitFileLineChange> files)
    {
        var tests = files.Where(file => IsTestPath(file.Path)).ToArray();
        return new(MilestoneCodeChangeStates.Compared, fromMilestoneId, fromCommit, null, GroupByArea(files))
        {
            FilesChanged = files.Count,
            LinesAdded = files.Sum(file => file.Added ?? 0),
            LinesRemoved = files.Sum(file => file.Removed ?? 0),
            TestFilesChanged = tests.Length,
            TestLinesAdded = tests.Sum(file => file.Added ?? 0),
            TestLinesRemoved = tests.Sum(file => file.Removed ?? 0),
            TopFiles = files
                .Select(file => new MilestoneFileChange(file.Path, file.Added ?? 0, file.Removed ?? 0))
                .OrderByDescending(file => file.LinesAdded + file.LinesRemoved)
                .ThenBy(file => file.Path, StringComparer.Ordinal)
                .Take(TopFileLimit)
                .ToArray(),
        };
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
        DateTime? afterUtc, DateTime untilUtc, string? project = null) =>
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
                return new MilestoneViewChange(group.Key, Shot(ordered[0]), Shot(ordered[^1]))
                {
                    Route = RouteOf(group.Key, ordered[^1], ordered[0], project),
                };
            })
            .OrderBy(view => view.View, StringComparer.Ordinal)
            .ToArray();

    private static readonly Regex ExplicitRoute = new("#/[A-Za-z0-9._~/?=&%+-]+",
        RegexOptions.CultureInvariant);

    /// <summary>Studio surfaces a view name can start with, and their hash routes; <c>{project}</c> and <c>{card}</c> are filled in.</summary>
    private static readonly (string Surface, string Route)[] Surfaces =
    [
        ("board", "#/board"),
        ("project-hub", "#/projects/{project}"),
        ("task-detail", "#/tasks/{card}"),
        ("workspace-settings", "#/workspace/settings"),
        ("workbenches", "#/workbenches"),
        ("dossiers", "#/workbenches"),
        ("feed", "#/feed"),
        ("activity", "#/feed"),
        ("magazine", "#/magazine"),
        ("decision-desk", "#/decision-desk"),
        ("decisions", "#/decisions"),
        ("chat-history", "#/chat-history"),
    ];

    /// <summary>
    /// The Studio route of a view, when a screenshot names one: a hash route
    /// (<c>#/...</c>) in the caption of the after or before screenshot, or
    /// else a view name that starts with a Studio surface such as
    /// <c>board</c>, <c>project-hub</c> or <c>task-detail</c> (the surfaces of
    /// the visual QA routes). Null when neither names a route.
    /// </summary>
    public static string? RouteOf(string view, CardScreenshot after, CardScreenshot before, string? project)
    {
        foreach (var entry in new[] { after, before })
        {
            if (ExplicitRoute.Match(entry.Screenshot.Caption ?? "") is { Success: true } match)
                return match.Value.TrimEnd('.', ',');
        }
        foreach (var (surface, route) in Surfaces)
        {
            if (view != surface && !view.StartsWith(surface + "-", StringComparison.Ordinal)) continue;
            if (route.Contains("{project}", StringComparison.Ordinal) && string.IsNullOrWhiteSpace(project)) return null;
            return route.Replace("{project}", Uri.EscapeDataString(project ?? ""), StringComparison.Ordinal)
                .Replace("{card}", Uri.EscapeDataString(after.CardKey), StringComparison.Ordinal);
        }
        return null;
    }

    private static MilestoneScreenshot Shot(CardScreenshot entry) => new(entry.CardKey,
        entry.Screenshot.TimestampUtc, entry.Screenshot.RelativePath, entry.Screenshot.Url, entry.Screenshot.Caption);
}
