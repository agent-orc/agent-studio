using System.Text;
using AgentStudio.TaskServer.Contracts;

namespace AgentRunner;

/// <summary>Prior citations refer to the full delivery, including files outside the last diff.</summary>
internal sealed record ReviewFindingMaterial(ReviewFindingClaim Claim, string Text, string? Reason, int LastLine)
{
    internal static async Task<IReadOnlyList<ReviewFindingMaterial>> BuildAsync(
        IReadOnlyList<ReviewFindingClaim> open, Func<string, CancellationToken, Task<string?>> read, CancellationToken ct,
        int limit = ReviewAspectInputBudget.MaximumRecheckCharacters)
    {
        if (open.Count == 0) return [];
        // Reserve instructions, fencing, separators and a label for every omission.
        var available = limit - 1600 - (open.Count - 1);
        var share = Math.Min(2600, available / open.Count);
        var labels = open.Select(claim => $"{claim.Id} {claim.Subject} [excerpt omitted: input limit]").ToArray();
        if (labels.Sum(label => label.Length) > available)
            labels = open.Select(claim => $"{claim.Id} [input limit]").ToArray();
        var remaining = available - labels.Sum(label => label.Length);
        var result = new ReviewFindingMaterial[open.Count];
        var indexed = open.Select((claim, index) => (claim, index));
        foreach (var group in indexed.GroupBy(item => ReviewFindingIdentity.Location(item.claim.Evidence)?.Path))
        {
            var path = group.Key;
            var usable = path is { Length: > 0 } && !path.StartsWith('/') && !path.Contains(':')
                && !path.Split('/').Any(part => part is "." or ".." or ".git" or "");
            // Even omitted excerpts need the delivery's line bounds to validate recheck evidence.
            var source = usable ? await read(path!, ct) : null;
            var lines = source is null || source.Contains('\0') ? null : source.Split('\n');
            var lastLine = lines is null ? 0 : lines.Length - (lines[^1] == "" ? 1 : 0);
            foreach (var (claim, index) in group)
            {
                ct.ThrowIfCancellationRequested();
                var header = $"{claim.Id} {claim.Subject}\nContract: {claim.Contract}\nDefect: {claim.Violation}\nPrior: {claim.Evidence}\n";
                var line = ReviewFindingIdentity.Location(claim.Evidence)?.Line ?? 0;
                if (lines is null || line <= 0 || line > lastLine)
                {
                    var issue = lines is null ? "File missing at delivery or unreadable" : "Cited line no longer exists";
                    result[index] = new(claim, header + issue, "Material missing", lastLine);
                    continue;
                }
                // Shrink context to a short citation before dropping any excerpts.
                var excerpt = Excerpt(lines, line, Math.Max(100, share - header.Length));
                result[index] = new(claim, header + excerpt, null, lastLine);
            }
        }
        // Read each file once, but spend the budget in the original finding order.
        for (var index = 0; index < result.Length; index++)
        {
            var item = result[index];
            var cost = item.Text.Length - labels[index].Length;
            if (cost <= remaining)
                remaining -= cost;
            else
                result[index] = item with { Text = labels[index], Reason = "Input limit" };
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
