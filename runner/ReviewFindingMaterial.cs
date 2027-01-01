using System.Text;
using AgentStudio.TaskServer.Contracts;

namespace AgentRunner;

/// <summary>Prior citations refer to the full delivery, including files outside the last diff.</summary>
internal sealed record ReviewFindingMaterial(ReviewFindingClaim Claim, string Text, string? Reason, int? LastLine = null)
{
    internal static async Task<IReadOnlyList<ReviewFindingMaterial>> BuildAsync(
        IReadOnlyList<ReviewFindingClaim> open, Func<string, CancellationToken, Task<string?>> read, CancellationToken ct,
        int limit = ReviewAspectInputBudget.MaximumRecheckCharacters)
    {
        if (open.Count == 0) return [];
        // A per-ID reservation keeps the omission list from displacing the short excerpts.
        // Leave space for the instructions, the fence, its nonce and separators.
        var share = Math.Min(2600, (limit - 1600) / open.Count);
        var result = new List<ReviewFindingMaterial>();
        foreach (var group in open.GroupBy(item => ReviewFindingIdentity.Location(item.Evidence)?.Path))
        {
            var path = group.Key;
            var usable = path is { Length: > 0 } && !path.StartsWith('/') && !path.Contains(':')
                && !path.Split('/').Any(part => part is "." or ".." or ".git" or "");
            var source = usable && share >= 360 ? await read(path!, ct) : null;
            var lines = source is null || source.Contains('\0') ? null : source.Split('\n');
            foreach (var claim in group)
            {
                ct.ThrowIfCancellationRequested();
                var header = $"{claim.Id} {claim.Subject}\nContract: {claim.Contract}\nDefect: {claim.Violation}\nPrior: {claim.Evidence}\n";
                if (share < 360 || share < header.Length + 100)
                {
                    var label = $"{claim.Id} {claim.Subject} [excerpt omitted: input limit]";
                    if (label.Length > share)
                        label = $"{claim.Id} [input limit]";
                    result.Add(new(claim, label, "Input limit"));
                    continue;
                }
                var line = ReviewFindingIdentity.Location(claim.Evidence)?.Line ?? 0;
                if (lines is null || line <= 0 || line > lines.Length || (line == lines.Length && lines[^1] == ""))
                {
                    var issue = lines is null ? "File missing at delivery or unreadable" : "Cited line no longer exists";
                    result.Add(new(claim, header + issue, "Material missing",
                        lines is null ? 0 : lines.Length - (lines[^1] == "" ? 1 : 0)));
                    continue;
                }
                var excerpt = Excerpt(lines, line, share - header.Length);
                var lastLine = lines[^1] == "" ? lines.Length - 1 : lines.Length;
                result.Add(new(claim, header + excerpt, null, lastLine));
            }
        }
        return result;
    }

    private static string Excerpt(string[] lines, int line, int limit)
    {
        string Numbered(int number) => $"{number}: {lines[number - 1].TrimEnd('\r')}\n";
        var focus = Numbered(line);
        if (focus.Length > limit) return focus[..(limit - 4)] + "...";
        var excerpt = new StringBuilder(focus);
        var above = line - 1;
        var below = line + 1;
        // Grow a contiguous window from the citation until neither side fits.
        for (var distance = 1; distance <= 12 && (above > 0 || below <= lines.Length); distance++)
        {
            if (above > 0)
            {
                var before = Numbered(above);
                if (excerpt.Length + before.Length > limit) above = 0;
                else
                {
                    excerpt.Insert(0, before);
                    above--;
                }
            }
            if (below <= lines.Length)
            {
                var after = Numbered(below);
                if (excerpt.Length + after.Length > limit) below = lines.Length + 1;
                else
                {
                    excerpt.Append(after);
                    below++;
                }
            }
        }
        return excerpt.ToString();
    }

    internal static string Prompt(IReadOnlyList<ReviewFindingMaterial> material)
    {
        if (material.Count == 0) return "";
        var lines = material.Select(item => item.Text).ToArray();
        var prompt = ReviewFindingIdentity.RecheckInstructions + ReviewFindingRoundPrompt.RenderData(lines);
        if (prompt.Length <= ReviewAspectInputBudget.MaximumRecheckCharacters) return prompt;
        // An exceptional round can have more IDs than even an ID-only manifest can hold.
        // List the overflow in the budget receipt and keep every unresolved ID in settlement.
        return ReviewFindingIdentity.RecheckInstructions + ReviewFindingRoundPrompt.RenderData(
            material.Select(item => item.Claim.Id!).Take(750).Prepend(
                $"Excerpts omitted for input limit. {material.Count} IDs in the review input budget receipt.").ToArray());
    }
}
