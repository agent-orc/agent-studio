using System.Text;
using System.Text.RegularExpressions;

namespace AgentStudio.CodeQualityMetrics;

public enum SourceLanguage { CSharp, TypeScript, Markup }

/// <summary>Item 5 "Lines"/"Branches": strips comments, blanks and string contents first, so the
/// counts and the identifier scan in <see cref="LinkGraph"/> never see commented-out or quoted code.</summary>
public static partial class LineCounter
{
    public sealed record Stripped(string[] Lines, bool[] IsCommentOnly);

    public static Stripped Strip(string source, SourceLanguage language)
    {
        var builder = new StringBuilder(source.Length);
        var commentOnly = new List<bool>();
        var lineHasCode = false;
        var lineHadComment = false;
        var i = 0;
        var n = source.Length;
        while (i < n)
        {
            var c = source[i];
            if (c == '\n')
            {
                builder.Append('\n');
                commentOnly.Add(lineHadComment && !lineHasCode);
                lineHasCode = false;
                lineHadComment = false;
                i++;
                continue;
            }
            // Line comment.
            if (c == '/' && i + 1 < n && source[i + 1] == '/')
            {
                lineHadComment = true;
                while (i < n && source[i] != '\n') i++;
                continue;
            }
            // Block comment.
            if (c == '/' && i + 1 < n && source[i + 1] == '*')
            {
                lineHadComment = true;
                i += 2;
                while (i + 1 < n && !(source[i] == '*' && source[i + 1] == '/'))
                {
                    if (source[i] == '\n') { builder.Append('\n'); commentOnly.Add(true); }
                    i++;
                }
                i = Math.Min(i + 2, n);
                continue;
            }
            if (language == SourceLanguage.CSharp && c is '"' or '@' or '$')
            {
                var consumed = TryConsumeCSharpString(source, i, builder);
                if (consumed > 0) { lineHasCode = true; i += consumed; continue; }
            }
            if (language != SourceLanguage.CSharp && c is '"' or '\'' or '`')
            {
                var consumed = TryConsumeJsString(source, i, c, builder);
                if (consumed > 0) { lineHasCode = true; i += consumed; continue; }
            }
            if (!char.IsWhiteSpace(c)) lineHasCode = true;
            builder.Append(c);
            i++;
        }
        commentOnly.Add(lineHadComment && !lineHasCode);
        var lines = builder.ToString().Split('\n');
        return new Stripped(lines, commentOnly.ToArray());
    }

    /// <summary>Consumes a C# string/char literal starting at <paramref name="start"/>, replacing its
    /// content with spaces so quoted text never counts as code or a branch keyword. Returns the
    /// number of source characters consumed, or 0 when <paramref name="start"/> is not a literal.</summary>
    private static int TryConsumeCSharpString(string source, int start, StringBuilder builder)
    {
        var i = start;
        var n = source.Length;
        var verbatim = false;
        if (source[i] == '$') { i++; if (i < n && source[i] == '@') { verbatim = true; i++; } }
        else if (source[i] == '@') { verbatim = true; i++; if (i < n && source[i] == '$') i++; }
        if (i >= n || source[i] != '"') return 0;
        var openLength = i - start + 1;
        i++;
        // Raw string literal: """ ... """.
        if (!verbatim && i + 1 < n && source[i] == '"' && source[i + 1] == '"')
        {
            i += 2;
            while (i + 2 < n && !(source[i] == '"' && source[i + 1] == '"' && source[i + 2] == '"'))
            {
                if (source[i] == '\n') builder.Append('\n'); else builder.Append(' ');
                i++;
            }
            i = Math.Min(i + 3, n);
            Pad(builder, openLength); Pad(builder, i == n ? 0 : 3);
            return i - start;
        }
        while (i < n)
        {
            if (verbatim && source[i] == '"')
            {
                if (i + 1 < n && source[i + 1] == '"') { i += 2; continue; }
                i++; break;
            }
            if (!verbatim && source[i] == '\\' && i + 1 < n) { i += 2; continue; }
            if (!verbatim && source[i] == '"') { i++; break; }
            if (source[i] == '\n') { if (!verbatim) break; builder.Append('\n'); i++; continue; }
            i++;
        }
        Pad(builder, i - start);
        return i - start;
    }

    private static int TryConsumeJsString(string source, int start, char quote, StringBuilder builder)
    {
        var i = start + 1;
        var n = source.Length;
        while (i < n)
        {
            if (source[i] == '\\' && i + 1 < n) { i += 2; continue; }
            if (source[i] == quote) { i++; break; }
            if (source[i] == '\n')
            {
                if (quote != '`') break; // Unterminated string on one line; stop defensively.
                builder.Append('\n');
                i++;
                continue;
            }
            i++;
        }
        Pad(builder, i - start);
        return i - start;
    }

    private static void Pad(StringBuilder builder, int length)
    {
        for (var j = 0; j < length; j++) builder.Append(' ');
    }

    /// <summary>Item 5 "Branches": if/for/foreach/while/case/catch/when, &amp;&amp;, ||, ??, and conditional ?.</summary>
    [GeneratedRegex(@"\b(if|for|foreach|while|case|catch|when)\b|&&|\|\||\?\?")]
    private static partial Regex BranchKeywords();

    [GeneratedRegex(@"(?<=\s)\?(?![.?])")]
    private static partial Regex ConditionalOperator();

    public static int CountBranches(string strippedCode)
        => BranchKeywords().Matches(strippedCode).Count + ConditionalOperator().Matches(strippedCode).Count;

    public static int CountNonBlankLines(IEnumerable<string> strippedLines)
        => strippedLines.Count(line => line.Trim().Length > 0);

    /// <summary>Item 6 "duplicate lines": ten equal lines in a row, space-insensitive.</summary>
    public static int CountDuplicateLines(IReadOnlyList<string> strippedLines)
    {
        var normalized = strippedLines.Select(line => line.Replace(" ", "").Replace("\t", "")).ToArray();
        var duplicate = 0;
        var runStart = 0;
        for (var i = 1; i <= normalized.Length; i++)
        {
            var matchesPrevious = i < normalized.Length && normalized[i].Length > 0
                && normalized[i] == normalized[runStart];
            if (!matchesPrevious)
            {
                var runLength = i - runStart;
                if (normalized[runStart].Length > 0 && runLength >= 10) duplicate += runLength;
                runStart = i;
            }
        }
        return duplicate;
    }
}
