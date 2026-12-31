using Markdig;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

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

        var prefix = "../" + directory[ConceptWorkbenchContract.DossierPrefix.Length..] + "/";
        var added = false;
        var inHunk = false;
        var adjacentRow = false;
        var afterAddition = false;
        while (lines.ReadLine() is { } line)
        {
            if (line.StartsWith("@@ ", StringComparison.Ordinal))
            {
                if (afterAddition && !adjacentRow) return false;
                inHunk = true;
                adjacentRow = false;
                afterAddition = false;
                continue;
            }
            if (!inHunk) return false;
            if (line.StartsWith(' '))
            {
                var row = line[1..].Trim();
                var isRow = IsTableRow(row);
                // A header only forms a table when its delimiter immediately follows it.
                if (afterAddition && (IsTableDelimiter(row) || (!adjacentRow && !isRow))) return false;
                adjacentRow = isRow;
                afterAddition = false;
                continue;
            }
            if (!line.StartsWith('+') || !IsOwnRow(line[1..].Trim(), prefix)) return false;
            afterAddition = true;
            added = true;
        }
        return added && (!afterAddition || adjacentRow);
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

    private static bool IsOwnRow(string row, string prefix)
    {
        if (!IsTableRow(row)) return false;
        var markdown = Markdown.Parse(row);
        if (markdown.Descendants<HtmlInline>().Any()) return false;
        var links = markdown.Descendants<LinkInline>().ToList();
        return links.Count > 0 && links.All(link =>
            !link.IsImage && link.Url is { } target && LinksInside(target, prefix));
    }

    private static bool LinksInside(string target, string prefix)
    {
        if (!target.StartsWith(prefix, StringComparison.Ordinal)) return false;
        var path = target[prefix.Length..].Split('#', '?')[0];
        return !path.Contains('\\') && !path.Contains('%') && !path.Split('/').Contains("..");
    }
}
