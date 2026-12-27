using System.Net;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentStudio.Docs;

/// <summary>One document of <c>GET /api/workbenches?view=brief</c>.</summary>
/// <param name="Sentence">One plain sentence of the summary, at most <see cref="WorkbenchBriefPolicy.SentenceLimit"/> characters.</param>
/// <param name="Minutes">Reading time in minutes, at least 1.</param>
/// <param name="Questions">Open questions that still wait for an answer.</param>
/// <param name="Current">True for a current document, false for history.</param>
public sealed record WorkbenchBriefDocument(string Id, string? Key, string Title, string? Kind,
    DateTime UpdatedAt, string Sentence, int Minutes, int Questions, bool Current);

/// <summary>The documents of one project, newest first. The project is named once to keep the answer small.</summary>
public sealed record WorkbenchBriefProject(string Id, string Name, IReadOnlyList<WorkbenchBriefDocument> Documents);

/// <summary>The answer of <c>GET /api/workbenches?view=brief</c>.</summary>
public sealed record WorkbenchBriefResponse(int Count, IReadOnlyList<WorkbenchBriefProject> Projects);

/// <summary>
/// AGT-5396: the small document list of the phone view. It carries no decision
/// and no history entry, and a size budget of 300 bytes per document keeps 200
/// documents below 60 KB: when long sentences exceed it, the sentences of
/// history documents are shortened first, then those of current ones. Pure.
/// </summary>
public static partial class WorkbenchBriefPolicy
{
    public const int SentenceLimit = 160;
    private const int WordsPerMinute = 200;
    private const int BytesPerDocument = 300;
    private const int BudgetedDocuments = 200;
    private const int SentenceStep = 20;
    private const int ShortSentence = 60;
    /// <summary>Room for the project names and the frame of the answer.</summary>
    private const int ReservedBytes = 1000;
    private static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>The brief row of a catalogued document. <paramref name="page"/> is the text of its entry page.</summary>
    public static WorkbenchBriefDocument Document(WorkbenchListItem item, string page)
    {
        var updated = item.UpdatedAtUtc;
        return new(item.Id, item.Key, PlainText(item.Title), item.Kind,
            new DateTime(updated.Ticks - updated.Ticks % TimeSpan.TicksPerSecond, updated.Kind),
            Shorten(FirstSentence(PlainText(item.Summary)), SentenceLimit),
            ReadingMinutes(page, item.EntryFormat), OpenQuestions(item, page),
            WorkbenchCatalogueService.IsCurrent(item));
    }

    /// <summary>Applies the size budget to the whole answer.</summary>
    public static WorkbenchBriefResponse Overview(IReadOnlyList<WorkbenchBriefProject> projects)
    {
        var count = projects.Sum(project => project.Documents.Count);
        var budget = BytesPerDocument * Math.Max(count, BudgetedDocuments) - ReservedBytes;
        var overview = new WorkbenchBriefResponse(count, projects);
        foreach (var (history, current) in SentenceLimits())
        {
            if (Bytes(overview) <= budget) break;
            overview = overview with
            {
                Projects = overview.Projects.Select(project => project with
                {
                    Documents = project.Documents.Select(document => document with
                    {
                        Sentence = Shorten(document.Sentence, document.Current ? current : history),
                    }).ToArray(),
                }).ToArray(),
            };
        }
        return overview;
    }

    /// <summary>The next shorter limits: history down to a short line, then current documents, then both down to nothing.</summary>
    private static IEnumerable<(int History, int Current)> SentenceLimits()
    {
        for (var limit = SentenceLimit - SentenceStep; limit >= ShortSentence; limit -= SentenceStep) yield return (limit, SentenceLimit);
        for (var limit = SentenceLimit - SentenceStep; limit >= ShortSentence; limit -= SentenceStep) yield return (ShortSentence, limit);
        for (var limit = ShortSentence - SentenceStep; limit >= 0; limit -= SentenceStep) yield return (limit, limit);
    }

    /// <summary>
    /// The questions the phone reader can still send an answer for. A settled
    /// document takes no more answers, and an answer recorded in the Dossier
    /// closes its question. A document without decision entries counts its
    /// inline questions; its lifecycle gate alone is no question to read.
    /// </summary>
    public static int OpenQuestions(WorkbenchListItem item, string page)
    {
        if (item.OpenDecisionCount == 0 || item.Status is "decided" or "documented" or "archived"
            || item.Decision is { State: "succeeded" } settled && settled.Outcome != "record-only") return 0;
        var answered = item.RecordedResponses.Where(response => response.SelectedOptionIds.Count > 0)
            .Select(response => response.DecisionId).ToHashSet(StringComparer.Ordinal);
        if (item.DecisionEntries is { } entries)
            return entries.Count(entry => entry.Status == "open"
                && !answered.Contains(entry.Id) && !(entry.DecisionId is { } id && answered.Contains(id)));
        return item.EntryFormat == DossierEntryFormats.Html
            ? WorkbenchDecisionPointCounter.Points(page, includeDecided: false).Count(point => !answered.Contains(point.Id))
            : 0;
    }

    public static int ReadingMinutes(string page, string entryFormat)
    {
        var text = entryFormat == DossierEntryFormats.Html ? VisibleText(page) : page;
        var words = 0;
        var inWord = false;
        foreach (var character in text)
        {
            if (!char.IsLetterOrDigit(character)) { if (char.IsWhiteSpace(character)) inWord = false; continue; }
            if (!inWord) words++;
            inWord = true;
        }
        return Math.Max(1, (int)Math.Round(words / (double)WordsPerMinute, MidpointRounding.AwayFromZero));
    }

    /// <summary>Text without Markdown marks, HTML tags and line breaks.</summary>
    public static string PlainText(string? markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown)) return "";
        var text = Image().Replace(markdown, " ");
        text = Link().Replace(text, "$1");
        text = LinePrefix().Replace(text, "");
        text = Tag().Replace(text, " ");
        text = Emphasis().Replace(text, "");
        return Whitespace().Replace(WebUtility.HtmlDecode(text), " ").Trim();
    }

    private static string FirstSentence(string text)
    {
        var end = SentenceEnd().Match(text);
        return end.Success ? text[..(end.Index + 1)] : text;
    }

    /// <summary>Cuts at a word end and marks the cut with an ellipsis; a limit of 0 leaves nothing.</summary>
    private static string Shorten(string text, int limit)
    {
        if (text.Length <= limit) return text;
        if (limit == 0) return "";
        var cut = text.LastIndexOf(' ', limit - 1);
        var end = cut > limit / 2 ? cut : limit - 1;
        if (char.IsHighSurrogate(text[end - 1])) end--;
        return text[..end].TrimEnd(' ', ',', ';', ':', '.', '(', '…') + "…";
    }

    private static int Bytes(WorkbenchBriefResponse overview) => JsonSerializer.SerializeToUtf8Bytes(overview, Wire).Length;

    /// <summary>The text between the tags; comments and the content of script, style, svg and head are skipped.</summary>
    private static string VisibleText(string html)
    {
        var text = new StringBuilder(Math.Min(html.Length, 64 * 1024));
        var position = 0;
        while (position < html.Length)
        {
            var open = html.IndexOf('<', position);
            if (open < 0) { text.Append(html, position, html.Length - position); break; }
            text.Append(html, position, open - position).Append(' ');
            var hidden = html.AsSpan(open).StartsWith("<!--") ? "-->" : HiddenElementEnd(html, open);
            if (hidden != null)
            {
                var close = html.IndexOf(hidden, open, StringComparison.OrdinalIgnoreCase);
                // An element that never closes hides the rest of the page, as in a browser.
                if (close < 0) break;
                position = close + hidden.Length;
                continue;
            }
            var end = html.IndexOf('>', open);
            if (end < 0) break;
            position = end + 1;
        }
        return text.ToString();
    }

    private static string? HiddenElementEnd(string html, int open)
    {
        foreach (var name in new[] { "script", "style", "svg", "head" })
        {
            var after = open + 1 + name.Length;
            if (after < html.Length && !char.IsLetterOrDigit(html[after])
                && string.Compare(html, open + 1, name, 0, name.Length, StringComparison.OrdinalIgnoreCase) == 0)
                return $"</{name}>";
        }
        return null;
    }

    [GeneratedRegex(@"!\[[^\]]*\]\([^)]*\)")] private static partial Regex Image();
    [GeneratedRegex(@"\[([^\]]*)\]\([^)]*\)")] private static partial Regex Link();
    [GeneratedRegex(@"^[ \t]*(?:(?:#{1,6}|>|[-+*]|\d+\.)[ \t]+|-{3,}[ \t]*$|```.*$)+", RegexOptions.Multiline)] private static partial Regex LinePrefix();
    [GeneratedRegex(@"</?[A-Za-z][^<>]*>")] private static partial Regex Tag();
    [GeneratedRegex(@"[*`]|~~|(?<![\p{L}\p{N}])_{1,2}|_{1,2}(?![\p{L}\p{N}_])")] private static partial Regex Emphasis();
    [GeneratedRegex(@"\s+")] private static partial Regex Whitespace();
    // A number ("9. August") or a short abbreviation ("e.g.", "z. B.", "vs.") does not end the sentence.
    [GeneratedRegex(@"(?<!\b(?:\p{L}|\d+|e\.g|i\.e|vs|bzw|ca|etc|No|Nr))[.!?](?=\s+[\p{Lu}\p{N}""'(])")] private static partial Regex SentenceEnd();
}
