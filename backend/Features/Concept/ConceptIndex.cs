using System.Text.RegularExpressions;

namespace AgentStudio.Concept;

internal static class ConceptIndex
{
    internal const string Path = "docs/start/README.md";

    internal static string? ReadDiff(GitService? git, string? repository, string? target, string? result,
        IReadOnlyList<string>? paths)
        => paths?.Contains(Path) == true && git is not null && repository is not null
           && target is not null && result is not null
            ? git.DiffDirectoryAgainstMergeBase(repository, target, result, Path)
            : null;

    internal static bool AddsOnlyOwnRows(string? diff, string directory)
    {
        if (string.IsNullOrEmpty(diff) || Path.StartsWith(directory + "/", StringComparison.Ordinal)) return false;

        // Only a regular file modification has this header. A creation, deletion,
        // mode change or binary patch must never qualify as a row insertion.
        using var lines = new StringReader(diff);
        if (lines.ReadLine() != $"diff --git a/{Path} b/{Path}"
            || lines.ReadLine() is not { } index || !index.StartsWith("index ", StringComparison.Ordinal)
            || !index.EndsWith(" 100644", StringComparison.Ordinal)
            || lines.ReadLine() != $"--- a/{Path}" || lines.ReadLine() != $"+++ b/{Path}")
            return false;

        var topic = directory[ConceptWorkbenchContract.DossierPrefix.Length..];
        var added = false;
        var inHunk = false;
        var precedingRow = false;
        var afterAddition = false;
        while (lines.ReadLine() is { } line)
        {
            if (line.StartsWith("@@ ", StringComparison.Ordinal))
            {
                inHunk = true;
                precedingRow = false;
                afterAddition = false;
                continue;
            }
            if (!inHunk) return false;
            if (line.StartsWith(' '))
            {
                var row = line[1..].Trim();
                var delimiter = IsTableDelimiter(row);
                if (afterAddition && delimiter) return false;
                precedingRow = delimiter || IsTableRow(row);
                afterAddition = false;
                continue;
            }
            // A following row could be the header. Require table context above the insertion.
            if (!precedingRow || !line.StartsWith('+') || !IsOwnRow(line[1..], topic)) return false;
            afterAddition = true;
            added = true;
        }
        return added;
    }

    private static bool IsTableDelimiter(string row)
    {
        var cells = row.Trim('|').Split('|', StringSplitOptions.TrimEntries);
        return cells.Length == 2 && cells.All(cell =>
            cell.Trim(':') is { Length: > 0 } marks && marks.All(c => c == '-'));
    }

    private static bool IsTableRow(string row)
    {
        var cells = row.Split('|');
        return cells.Length == 4 && cells[0] == "" && cells[3] == ""
            && !string.IsNullOrWhiteSpace(cells[1]) && !string.IsNullOrWhiteSpace(cells[2]);
    }

    // Match the source line literally. Parsing a link across the cell separator
    // would accept a row whose rendered first cell contains no link.
    private const string PlainText = @"[\p{L}\p{N} .,()&'!?-]+(?:: [\p{L}\p{N} .,()&'!?-]+)*";
    private static readonly Regex OwnRow = new(
        @"\A\| \[(?<label>" + PlainText + @")\]\(\.\./(?<topic>[a-zA-Z0-9_-]+)/"
        + @"(?:[a-zA-Z0-9_-][a-zA-Z0-9._-]*/)*(?:[a-zA-Z0-9_-][a-zA-Z0-9._-]*)?"
        + @"(?:#[a-zA-Z0-9_-]+)?\) \| (?<text>" + PlainText + @") \|\z",
        RegexOptions.NonBacktracking);

    private static bool IsOwnRow(string row, string topic)
    {
        var match = OwnRow.Match(row);
        return match.Success && match.Groups["topic"].Value == topic
            && !string.IsNullOrWhiteSpace(match.Groups["label"].Value)
            && !string.IsNullOrWhiteSpace(match.Groups["text"].Value)
            && !row.Contains("www.", StringComparison.OrdinalIgnoreCase);
    }
}
