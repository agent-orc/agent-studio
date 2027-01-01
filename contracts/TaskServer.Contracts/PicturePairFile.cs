using System.Text.Json;
using System.Text.Json.Serialization;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Tasks;

/// <summary>The pairs of a valid file, or the reasons it is refused.</summary>
public sealed record PicturePairFileResult(IReadOnlyList<PicturePair> Pairs, IReadOnlyList<string> Issues)
{
    public bool IsValid => Issues.Count == 0;
}

/// <summary>
/// Checks <c>results/picture-pairs.json</c> of a delivery against
/// <c>docs/app/schemas/picture-pairs.schema.json</c> and against the pictures
/// the card holds (AGT-5597). One wrong entry refuses the whole file.
/// </summary>
public static class PicturePairFile
{
    public const string FileName = "picture-pairs.json";
    public const string RelativePath = "results/" + FileName;
    public const int MaximumBytes = 256 * 1024;
    public const int MaximumPairs = 100;
    public const int MaximumMarks = 4;
    public const int MaximumTextLength = 80;

    private static readonly JsonSerializerOptions ReadOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    public static PicturePairFileResult Parse(string json, IEnumerable<string> deliveredPaths)
    {
        Document? document;
        try
        {
            document = JsonSerializer.Deserialize<Document>(json, ReadOptions);
        }
        catch (JsonException ex)
        {
            return Refused($"it does not match the schema at {ex.Path ?? "$"}");
        }
        if (document?.Pairs is null) return Refused("it has no pairs list");
        if (document.Pairs.Count > MaximumPairs) return Refused($"it has {document.Pairs.Count} pairs, the limit is {MaximumPairs}");

        var delivered = deliveredPaths.ToHashSet(StringComparer.Ordinal);
        var issues = new List<string>();
        var pairs = new List<PicturePair>();
        var seen = new HashSet<(string, int, string?)>();
        for (var index = 0; index < document.Pairs.Count; index++)
        {
            var where = $"pair {index + 1}";
            if (document.Pairs[index] is not { } entry)
            {
                issues.Add($"{where} is empty");
                continue;
            }
            var found = issues.Count;
            if (entry.View is not { } view || !IsText(view)) issues.Add($"{where}: view must have 1 to {MaximumTextLength} characters");
            if (entry.Width is not > 0) issues.Add($"{where}: width must be a positive number of pixels");
            if (entry.Theme is not ("light" or "dark")) issues.Add($"{where}: theme must be light or dark");
            CheckPath(entry.Before, "before", expectAfter: false);
            CheckPath(entry.After, "after", expectAfter: true);
            var marks = Marks(entry.Marks, where, issues);
            if (issues.Count > found) continue;
            if (!seen.Add((entry.View!, entry.Width!.Value, entry.Theme)))
            {
                issues.Add($"{where} repeats the view, width and theme of an earlier pair");
                continue;
            }
            pairs.Add(new PicturePair(entry.View!, entry.Width.Value, entry.Theme, entry.Before!, entry.After!, marks));

            void CheckPath(string? path, string side, bool expectAfter)
            {
                if (path is null || !path.StartsWith("results/", StringComparison.Ordinal)
                    || path.Contains('\\') || path.Split('/').Any(segment => segment is "" or "." or ".."))
                    issues.Add($"{where}: the {side} path is outside results/");
                else if (!VisualReviewEvidence.IsScreenshot(path) || !delivered.Contains(path))
                    issues.Add($"{where}: the {side} path names no delivered picture");
                else if (VisualReviewEvidence.IsAfterScreenshot(path["results/".Length..]) != expectAfter)
                    issues.Add($"{where}: the {side} path names {(expectAfter ? "a before" : "an after")} picture");
            }
        }
        return issues.Count > 0 ? new([], issues) : new(pairs, []);
    }

    public static PicturePairFileResult Refused(string issue) => new([], [issue]);

    private static IReadOnlyList<PictureMark> Marks(IReadOnlyList<MarkEntry?>? entries, string where, List<string> issues)
    {
        if (entries is null) return [];
        if (entries.Count > MaximumMarks)
        {
            issues.Add($"{where} has {entries.Count} marks, the limit is {MaximumMarks}");
            return [];
        }
        var marks = new List<PictureMark>();
        foreach (var (entry, index) in entries.Select((entry, index) => (entry, index)))
        {
            var mark = $"{where}, mark {index + 1}";
            var found = issues.Count;
            if (entry?.Number is not (>= 1 and <= MaximumMarks) || marks.Any(other => other.Number == entry.Number))
                issues.Add($"{mark}: number must be 1 to {MaximumMarks} and used once");
            if (entry?.Rect is not { X: { } x, Y: { } y, Width: { } width, Height: { } height }
                || x < 0 || y < 0 || width <= 0 || height <= 0 || x + width > 100 || y + height > 100)
                issues.Add($"{mark}: the rectangle is outside the picture");
            else if (issues.Count == found)
            {
                if (!IsText(entry.Before)) issues.Add($"{mark}: the before text must have 1 to {MaximumTextLength} characters");
                if (!IsText(entry.After)) issues.Add($"{mark}: the after text must have 1 to {MaximumTextLength} characters");
                if (issues.Count == found)
                    marks.Add(new PictureMark(entry.Number!.Value, new PictureMarkRect(x, y, width, height), entry.Before!, entry.After!));
            }
        }
        return marks.OrderBy(mark => mark.Number).ToArray();
    }

    private static bool IsText(string? text)
        => !string.IsNullOrWhiteSpace(text) && text.EnumerateRunes().Count() <= MaximumTextLength;

    private sealed record Document(IReadOnlyList<PairEntry?>? Pairs);
    private sealed record PairEntry(string? View, int? Width, string? Theme, string? Before, string? After, IReadOnlyList<MarkEntry?>? Marks);
    private sealed record MarkEntry(int? Number, RectEntry? Rect, string? Before, string? After);
    private sealed record RectEntry(double? X, double? Y, double? Width, double? Height);
}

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
