using System.Text.RegularExpressions;

namespace AgentStudio.DailyUpdate;

/// <summary>Compares the numbers of a script with their sources before anything is stored or spoken. Pure.</summary>
internal static partial class EpisodeNumbers
{
    /// <summary>Every number of the text stands in the value of one of the sources. A number without a source never passes.</summary>
    internal static bool Hold(string text, IEnumerable<EpisodeSource> sources)
    {
        var known = sources.SelectMany(source => Of(source.Value)).ToHashSet(StringComparer.Ordinal);
        return Of(text).All(known.Contains);
    }

    /// <summary>
    /// The episode without the sentences whose numbers do not hold. A title with a wrong number gives way to the
    /// plain one, and a chapter without a sentence goes.
    /// </summary>
    internal static Episode Checked(Episode episode, Func<EpisodeChapter, string> plainTitle) => episode with
    {
        Chapters = episode.Chapters.Select(chapter =>
        {
            var sentences = chapter.Sentences.Where(sentence => Hold(sentence.Text, sentence.Sources)).ToArray();
            return chapter with
            {
                Sentences = sentences,
                Title = Hold(chapter.Title, sentences.SelectMany(sentence => sentence.Sources)) ? chapter.Title : plainTitle(chapter),
            };
        }).Where(chapter => chapter.Sentences.Count > 0).ToArray(),
    };

    private static IEnumerable<string> Of(string text) => Number().Matches(text).Select(match => match.Value);

    // "3.2" and "06:45" are one number each; the full stop after a number ends the sentence.
    [GeneratedRegex(@"\p{Nd}+(?:[.,:]\p{Nd}+)*", RegexOptions.CultureInvariant)]
    private static partial Regex Number();
}
