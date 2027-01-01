using System.Text.RegularExpressions;

namespace AgentStudio.CodeQualityMetrics;

public enum SourceLanguage { CSharp, TypeScript, Markup }

/// <summary>Item 5 "Lines"/"Branches": strips comments, blanks and string contents first, so the
/// counts and the identifier scan in <see cref="LinkGraph"/> never see commented-out or quoted code.</summary>
public static partial class LineCounter
{
    public sealed record Stripped(string[] Lines, bool[] IsCommentOnly);

    // A single lexical pass keeps comment markers inside quotes and quotes inside comments inert.
    [GeneratedRegex("""//[^\n]*|/\*[\s\S]*?\*/|"(?:\\.|[^"\\\n])*"|'(?:\\.|[^'\\\n])*'""")]
    private static partial Regex CommentsAndQuotes();

    public static Stripped Strip(string source, SourceLanguage language)
    {
        var comments = new bool[source.Count(c => c == '\n') + 1];
        var line = 0;
        var start = 0;
        var stripped = CommentsAndQuotes().Replace(source, match =>
        {
            line += source.AsSpan(start, match.Index - start).Count('\n');
            var last = line + match.ValueSpan.Count('\n');
            if (source[match.Index] == '/')
            {
                var lineStart = source.LastIndexOf('\n', match.Index) + 1;
                var first = source.AsSpan(lineStart, match.Index - lineStart).IsWhiteSpace() ? line : line + 1;
                if (first <= last) Array.Fill(comments, true, first, last - first + 1);
            }
            line = last;
            start = match.Index + match.Length;
            return " ";
        });
        var lines = stripped.Split('\n');
        return new Stripped(lines, comments);
    }

    [GeneratedRegex(@"\b(?:if|for|foreach|while|case|catch|when)\b|&&|\|\||\?\?|\?(?=[^.?:\[>),;])")]
    private static partial Regex Branches();

    public static int CountBranches(string strippedCode) => Branches().Count(strippedCode);

    public static int CountNonBlankLines(IEnumerable<string> strippedLines)
        => strippedLines.Count(line => line.Trim().Length > 0);

    /// <summary>Mark both occurrences of a repeated ten-line window, merging overlaps.</summary>
    public static int CountDuplicateLines(IReadOnlyList<string> strippedLines)
    {
        const int window = 10;
        var lines = strippedLines.Select(line => line.Replace(" ", "").Replace("\t", "").TrimEnd('\r'))
            .Where(line => line.Length > 0).ToArray();
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);
        var duplicate = new bool[lines.Length];
        for (var start = 0; start + window <= lines.Length; start++)
        {
            var key = string.Join('\n', lines, start, window);
            if (seen.TryAdd(key, start)) continue;
            Array.Fill(duplicate, true, seen[key], window);
            Array.Fill(duplicate, true, start, window);
        }
        return duplicate.Count(marked => marked);
    }
}
