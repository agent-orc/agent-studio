using AgentStudio.Shared;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Tasks;

/// <summary>Body of <c>GET /api/tasks/{jobId}/pictures</c> (AGT-5869). The first scene is the one Overview shows.</summary>
public sealed record CardPicturesResponse(IReadOnlyList<CardScene> Scenes);

/// <summary>All pictures of one view.</summary>
/// <param name="Id">Stands in the address of the gallery; the same pictures always give the same id.</param>
/// <param name="Description">What changed, from the marks of the delivery; null when it has none.</param>
/// <param name="Pictures">The latest attempt first. Two pictures of one variant are both listed.</param>
public sealed record CardScene(string Id, string Title, string? Description, IReadOnlyList<CardPicture> Pictures);

/// <param name="ViewWidth">Viewport width from the pair or the name, else the width of the picture.</param>
/// <param name="Theme"><c>light</c>, <c>dark</c>, or null when neither pair nor name states one.</param>
/// <param name="Seen">A <see cref="PictureReviewStates"/> value.</param>
/// <param name="Attempt">The attempt of the agent that was the latest when the picture was taken; null before the first.</param>
/// <param name="Source">A <see cref="ScreenshotSources"/> value.</param>
/// <param name="Marks">The marked differences of the pair this picture belongs to.</param>
public sealed record CardPicture(string Path, string Url, string Stage, string Device, int? ViewWidth, string? Theme,
    int? Width, int? Height, long SizeBytes, string Seen, DateTime TakenAt, int? Attempt, string Source,
    IReadOnlyList<PictureMark> Marks);

/// <summary>Values of <see cref="CardPicture.Seen"/>.</summary>
public static class PictureReviewStates
{
    public const string Yes = "yes";
    public const string No = "no";
    /// <summary>A visual review ran after the picture was taken and did not record which pictures it judged.</summary>
    public const string NotRecorded = "not-recorded";
}

/// <summary>One visual review that answered.</summary>
/// <param name="Pictures">The pictures it judged; null for a review from before that record.</param>
/// <param name="Evidence">The reviewer's own list of evidence, as text.</param>
internal sealed record PictureReview(DateTime At, IReadOnlyList<string>? Pictures, string? Evidence);

/// <summary>Groups the pictures of a card into scenes. Pure: no files and no clock.</summary>
internal static class CardPictureScenes
{
    private const int WidestPhone = 600;

    private sealed record Placed(string Key, string Title, PicturePair? Pair, CardPicture Picture, bool Named);

    /// <param name="attemptStarts">Number and start of each attempt of the agent.</param>
    internal static IReadOnlyList<CardScene> Group(IReadOnlyList<TaskScreenshot> pictures, IReadOnlyList<PicturePair> pairs,
        IReadOnlyList<PictureReview> reviews, IReadOnlyList<(int Number, DateTime Start)> attemptStarts)
    {
        var pairOf = new Dictionary<string, PicturePair>(StringComparer.Ordinal);
        foreach (var pair in pairs.OrderByDescending(ChangedArea))
        {
            pairOf.TryAdd(pair.After, pair);
            pairOf.TryAdd(pair.Before, pair);
        }
        // The delivery may name a view differently than the files. A single picture
        // whose name points to exactly one such view belongs to it.
        var viewOfName = pairOf.Where(item => ScreenshotName.Parse(item.Key).HasView)
            .GroupBy(item => ScreenshotName.Parse(item.Key).View, item => item.Value.View, StringComparer.Ordinal)
            .Where(group => group.Distinct(StringComparer.OrdinalIgnoreCase).Count() == 1)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);

        var scenes = pictures.Select(Place)
            .GroupBy(item => item.Key, StringComparer.Ordinal)
            .Select(group => (Title: group.Select(item => item.Title).Order(StringComparer.Ordinal).First(),
                Group: group, Lead: group.Select(item => item.Pair).OfType<PicturePair>().MaxBy(ChangedArea)))
            .OrderBy(scene => scene.Title, StringComparer.OrdinalIgnoreCase).ThenBy(scene => scene.Group.Key, StringComparer.Ordinal)
            .ToList();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var named = scenes.Select(scene => (scene.Lead, Scene: new CardScene(Id(scene.Group.Key, ids), scene.Title,
            Description(scene.Lead), Ordered(scene.Group)))).ToList();
        var first = named.Where(item => item.Lead is not null).OrderByDescending(item => ChangedArea(item.Lead!))
            .Select(item => item.Scene).FirstOrDefault();
        return first is null ? [.. named.Select(item => item.Scene)]
            : [first, .. named.Select(item => item.Scene).Where(scene => scene != first)];

        Placed Place(TaskScreenshot file)
        {
            var name = ScreenshotName.Parse(file.RelativePath);
            var pair = pairOf.GetValueOrDefault(file.RelativePath);
            var view = pair?.View ?? (name.HasView ? viewOfName.GetValueOrDefault(name.View, name.View) : null);
            var width = pair?.Width ?? name.Width ?? file.Width;
            return new Placed(view?.Trim().ToLowerInvariant() ?? file.RelativePath,
                Title(view ?? Path.GetFileNameWithoutExtension(file.FileName)), pair,
                new CardPicture(file.RelativePath, file.Url, name.IsAfter ? "after" : "before",
                    width <= WidestPhone ? "phone" : "desktop", width, pair?.Theme ?? name.Theme, file.Width, file.Height,
                    file.SizeBytes, Seen(file.RelativePath, file.TimestampUtc, reviews), file.TimestampUtc,
                    attemptStarts.Where(attempt => attempt.Start <= file.TimestampUtc)
                        .Select(attempt => (int?)attempt.Number).Max(),
                    file.Source, pair?.Marks ?? []), name.Named);
        }
    }

    /// <summary>A review counts only when it ended after the picture was taken: a new picture under the same name is not seen yet.</summary>
    internal static string Seen(string path, DateTime takenAt, IReadOnlyList<PictureReview> reviews)
    {
        var later = reviews.Where(review => review.At >= takenAt).ToArray();
        var name = path.StartsWith("results/", StringComparison.Ordinal) ? path["results/".Length..] : path;
        if (later.Any(review => review.Pictures is { } judged ? judged.Contains(path, StringComparer.Ordinal) || judged.Contains(name, StringComparer.Ordinal)
                : Cites(review.Evidence, path) || Cites(review.Evidence, name)))
            return PictureReviewStates.Yes;
        return later.Any(review => review.Pictures is null) ? PictureReviewStates.NotRecorded : PictureReviewStates.No;
    }

    /// <summary>The whole name, not the end or the beginning of a longer one.</summary>
    private static bool Cites(string? evidence, string name)
    {
        if (evidence is null) return false;
        for (var at = evidence.IndexOf(name, StringComparison.Ordinal); at >= 0; at = evidence.IndexOf(name, at + 1, StringComparison.Ordinal))
        {
            var end = at + name.Length;
            if ((at == 0 || !IsNamePart(evidence[at - 1])) && (end == evidence.Length || !char.IsLetterOrDigit(evidence[end])))
                return true;
        }
        return false;
    }

    private static bool IsNamePart(char value) => char.IsLetterOrDigit(value) || value is '/' or '-' or '_' or '.';

    private static IReadOnlyList<CardPicture> Ordered(IEnumerable<Placed> pictures)
        => [.. pictures.OrderByDescending(item => item.Picture.Attempt ?? 0)
            .ThenByDescending(item => item.Pair is not null)
            .ThenByDescending(item => item.Named)
            .ThenByDescending(item => item.Picture.ViewWidth ?? 0)
            .ThenBy(item => item.Picture.Path, StringComparer.Ordinal)
            .Select(item => item.Picture)];

    /// <summary>The marked part of the picture in percent. A pair without marks tells no size of its change.</summary>
    private static double ChangedArea(PicturePair pair) => pair.Marks.Sum(mark => mark.Rect.Width * mark.Rect.Height) / 100;

    private static string? Description(PicturePair? pair)
        => pair is not { Marks.Count: > 0 } ? null
            : string.Join(' ', pair.Marks.Select(mark => mark.After.Trim()).Select(text => text[^1] is '.' or '!' or '?' ? text : text + "."));

    private static string Title(string view)
    {
        var words = view.Trim().Replace("/", ", ", StringComparison.Ordinal).Replace('-', ' ').Replace('_', ' ');
        return words.Length == 0 ? view : char.ToUpperInvariant(words[0]) + words[1..];
    }

    private static string Id(string key, HashSet<string> taken)
    {
        var slug = string.Join('-', new string([.. key.Select(value => char.IsAsciiLetterOrDigit(value) ? char.ToLowerInvariant(value) : ' ')])
            .Split(' ', StringSplitOptions.RemoveEmptyEntries));
        if (slug.Length == 0) slug = "scene";
        var id = slug;
        for (var number = 2; !taken.Add(id); number++) id = $"{slug}-{number}";
        return id;
    }
}
