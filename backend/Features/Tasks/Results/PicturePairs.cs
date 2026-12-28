using System.Text.RegularExpressions;
using AgentStudio.Shared;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Tasks;

/// <summary>
/// One matched pair of delivered pictures: the same view, width and theme,
/// one taken before the change and one after it. Paths begin with <c>results/</c>.
/// </summary>
public sealed record PicturePair(
    string View,
    int Width,
    string? Theme,
    string Before,
    string After,
    IReadOnlyList<PictureMark> Marks);

/// <summary>One changed place: a rectangle in percent of the picture and what was and is there.</summary>
public sealed record PictureMark(int Number, PictureMarkRect Rect, string Before, string After);

/// <summary>Left, top, width and height in percent of the picture.</summary>
public sealed record PictureMarkRect(double X, double Y, double Width, double Height);

/// <summary>One delivered picture as the pairing reads it: its path and the width from its header.</summary>
public sealed record DeliveredPicture(string Path, int? Width);

/// <summary>
/// Pairs before and after pictures by name (AGT-5597). Before and after follow
/// <see cref="VisualReviewEvidence.IsAfterScreenshot"/>, the theme follows
/// <see cref="DesignReviewReferences.Theme"/>. The width is the viewport width
/// in the name, or the width of the picture when the name has none. The view is
/// the rest of the path. A picture without a partner is in no pair.
/// </summary>
public static partial class PicturePairing
{
    public static IReadOnlyList<PicturePair> Pair(IEnumerable<DeliveredPicture> pictures)
        => pictures
            .Where(picture => VisualReviewEvidence.IsScreenshot(picture.Path)
                // A stitched picture already holds both states.
                && ScreenshotSourceParser.Parse(picture.Path).Source != ScreenshotSources.Composite)
            .Select(Describe)
            .Where(picture => picture.Width is not null)
            .GroupBy(picture => (picture.View, picture.Width, picture.Theme))
            .Select(group =>
            {
                var before = Pick(group.Where(picture => !picture.IsAfter));
                var after = Pick(group.Where(picture => picture.IsAfter));
                return before is null || after is null ? null
                    : new PicturePair(group.Key.View, group.Key.Width!.Value, group.Key.Theme, before.Path, after.Path, []);
            })
            .OfType<PicturePair>()
            .OrderBy(pair => pair.View, StringComparer.Ordinal)
            .ThenByDescending(pair => pair.Width)
            .ThenByDescending(pair => pair.Theme, StringComparer.Ordinal)
            .ToArray();

    private sealed record Described(string Path, bool IsAfter, bool Named, string View, int? Width, string? Theme);

    /// <summary>A picture named <c>after</c> wins over an unmarked one of the same view.</summary>
    private static Described? Pick(IEnumerable<Described> pictures)
        => pictures.OrderByDescending(picture => picture.Named)
            .ThenBy(picture => picture.Path, StringComparer.Ordinal)
            .FirstOrDefault();

    private static Described Describe(DeliveredPicture picture)
    {
        var path = picture.Path.Replace('\\', '/');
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
        return new Described(picture.Path, VisualReviewEvidence.IsAfterScreenshot(name),
            stem.Split([.. Separators, '/']).Any(IsStage), view.Length == 0 ? "page" : view, width ?? picture.Width, theme);
    }

    private static readonly char[] Separators = ['-', '_', '.'];

    private static bool IsStage(string token)
        => token.Equals("before", StringComparison.OrdinalIgnoreCase) || token.Equals("after", StringComparison.OrdinalIgnoreCase);

    /// <summary>The source label of section 4.4 of the protocol contract; it does not name the view.</summary>
    [GeneratedRegex("--(real|mocked|pinned)(-[^/]*)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SourceLabel();

    [GeneratedRegex(@"^w?(?<width>\d{3,4})(px)?(x\d{3,4})?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Viewport();
}
