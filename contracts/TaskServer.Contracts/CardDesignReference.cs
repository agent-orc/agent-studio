using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentStudio.TaskServer.Contracts;

public sealed record DesignPicture(string View, int Width, string Theme, string Image)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public string FileName => Image["attachments/".Length..];
    [System.Text.Json.Serialization.JsonIgnore]
    public string Label => $"{View}, {Width}px, {Theme}";
}

/// <summary>Null denotes an absent fence. A malformed fence grants no file access.</summary>
public sealed record CardDesignReference(string Source, IReadOnlyList<DesignPicture> Images, string? Problem = null)
{
    public string? TaskKey { get; init; }

    public bool Names(string fileName) => Problem is null && Images.Any(image => image.Image == "attachments/" + fileName);

    public static CardDesignReference? Parse(string? brief)
    {
        if (brief is null) return null;
        var fences = Regex.Matches(brief, @"^[ \t]*```design-reference[ \t]*\r?$", RegexOptions.Multiline);
        if (fences.Count == 0) return null;
        if (fences.Count > 1) return Invalid("multiple blocks");
        var tail = brief[(fences[0].Index + fences[0].Length)..];
        var end = Regex.Match(tail, @"^[ \t]*```[ \t]*\r?$", RegexOptions.Multiline);
        if (!end.Success) return Invalid("missing closing fence");
        try
        {
            var block = JsonSerializer.Deserialize<CardDesignReference>(tail[..end.Index], JsonSerializerOptions.Web);
            if (block is null || string.IsNullOrWhiteSpace(block.Source) || block.Source.Any(char.IsControl))
                return Invalid("missing or invalid source");
            if (block.Images is not { Count: > 0 }) return Invalid("images must be a non-empty array");
            var keys = new HashSet<(string, int, string)>();
            foreach (var item in block.Images)
            {
                if (item?.View is null || !Regex.IsMatch(item.View, @"\A[a-z0-9-]+\z"))
                    return Invalid("invalid view");
                if (item.Width <= 0) return Invalid($"invalid width for {item.View}");
                if (item.Theme is not ("light" or "dark")) return Invalid($"invalid theme for {item.View}");
                if (item.Image is null || !Regex.IsMatch(item.Image, @"\Aattachments/[A-Za-z0-9][A-Za-z0-9._-]{0,254}\z")
                    || item.Image.Contains("..", StringComparison.Ordinal) || !VisualReviewEvidence.IsScreenshot(item.Image))
                    return Invalid($"expected attachments/<image file> for {item.Label}");
                if (!keys.Add((item.View, item.Width, item.Theme))) return Invalid($"duplicate picture for {item.Label}");
            }
            return new(block.Source, block.Images);
        }
        catch (JsonException ex)
        {
            return Invalid($"invalid JSON at line {ex.LineNumber + 1}, position {ex.BytePositionInLine}");
        }

        static CardDesignReference Invalid(string reason) => new("", [], "Invalid design-reference block: " + reason);
    }
}

public sealed record DesignPair(DesignPicture Picture, string Screenshot);

/// <summary>Survives detached review preparation without storing image bytes in the plan or index.</summary>
public sealed record DesignComparison(string Source, List<DesignPair> Pairs, List<string> Concerns, List<string> Omitted)
{
    public string Prompt(Func<int, DesignPair, string> locate)
    {
        var lines = new List<string>
        {
            "",
            $"## Approved card design ({JsonSerializer.Serialize(Source)})",
            "Inspect each pair and report every visible difference, including differences outside the soft rules. " +
            "Return concerns with one entry per difference before the single verdict. Give view, width, theme, region, " +
            "what the mockup shows and what the result shows. Summarize all differences in the verdict.",
            "Check missing or added headings, columns, controls, navigation entries, search and filter fields. " +
            "Check labels, order, grouping, placement and clearly different spacing, size, colour or emphasis.",
            "Ignore example data (names, numbers, dates and row counts) and parts under 'Not in this card'. " +
            "Report contradictions between the brief and picture, citing both.",
        };
        for (var i = 0; i < Pairs.Count; i++)
        {
            var pair = Pairs[i];
            lines.Add($"- {pair.Picture.Label}: mockup {locate(i, pair)} for {JsonSerializer.Serialize(pair.Screenshot)}");
        }
        lines.AddRange(Concerns.Select(issue => "- Required concern: " + issue));
        lines.AddRange(Omitted.Select(pair => "- Pair omitted by image limit: " + pair));
        return string.Join('\n', lines) + "\n";
    }

    public ReviewVerdictDto Enforce(ReviewVerdictDto verdict)
    {
        if (Concerns.Count == 0) return verdict;
        var gaps = string.Join(". ", Concerns);
        var summary = verdict.Status == "pass" ? gaps : gaps + ". " + verdict.Summary;
        return verdict with
        {
            Status = verdict.Status == "block" ? verdict.Status : "concerns",
            Summary = summary,
            Missing = string.IsNullOrWhiteSpace(verdict.Missing) || verdict.Missing == "none"
                ? gaps : gaps + ". " + verdict.Missing,
        };
    }
}
