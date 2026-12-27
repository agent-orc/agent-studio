using System.Text.RegularExpressions;

namespace AgentStudio.Git;

/// <summary>The order a registered row list keeps.</summary>
public enum RowListOrder
{
    /// <summary>No declared order: the integration rows first, then the rows only the delivery has.</summary>
    None,
    /// <summary>Ordinal order of the first column.</summary>
    Ordinal,
    /// <summary>Case-insensitive order of the first column without HTML tags and backticks.</summary>
    IgnoreCase,
}

/// <summary>
/// AGT-5429: resolves a conflicted list file row by row. The first column is
/// the key of a row; rows with one key form one entry. An entry that only one
/// side changed, added or removed takes that side. An entry both sides changed
/// differently, a line that is no row, or a version that breaks the declared
/// order refuses the whole file, so it goes to the agent as before.
/// <para>The input is the diff3 text <see cref="AddAddUnionResolution"/> reads.</para>
/// </summary>
public static partial class RowListResolution
{
    [GeneratedRegex("<[^>]*>|`", RegexOptions.CultureInvariant)]
    private static partial Regex Markup();

    [GeneratedRegex(@"(?<!\\)\|", RegexOptions.CultureInvariant)]
    private static partial Regex CellBorder();

    private sealed record Entry(string Key, List<string> Lines);

    public static AddAddUnionResult Resolve(string path, string diff3Text, RowListOrder order = RowListOrder.None)
        => AddAddUnionResolution.ResolveHunks(path, diff3Text, null,
            (ours, baseLines, theirs) => Combine(ours, baseLines, theirs, order));

    private static AddAddUnionResolution.HunkAnswer Combine(
        IReadOnlyList<string> ours, IReadOnlyList<string> baseLines, IReadOnlyList<string> theirs, RowListOrder order)
    {
        var versions = new List<Entry>[3];
        foreach (var (index, lines) in new[] { ours, baseLines, theirs }.Index())
        {
            if (ReadEntries(lines, order, out var refusal) is not { } entries) return new(null, refusal);
            versions[index] = entries;
        }

        var (integration, mergeBase, delivery) = (versions[0], versions[1], versions[2]);
        var integrationKeys = integration.Select(entry => entry.Key).ToHashSet(StringComparer.Ordinal);
        var kept = new List<Entry>();
        // An entry that only the merge base has was removed by both sides.
        foreach (var key in integration.Concat(delivery.Where(entry => !integrationKeys.Contains(entry.Key)))
                     .Select(entry => entry.Key))
        {
            var (mine, before, other) = (Find(integration, key), Find(mergeBase, key), Find(delivery, key));
            Entry? taken;
            if (Same(mine, other) || Same(other, before)) taken = mine;
            else if (Same(mine, before)) taken = other;
            else return new(null, $"both sides changed \"{key}\"");
            if (taken is not null) kept.Add(taken);
        }
        // OrderBy is stable, so keys that compare equal keep the integration side first.
        IEnumerable<Entry> result = order == RowListOrder.None
            ? kept
            : kept.OrderBy(entry => SortKey(entry.Key, order), Comparer(order));
        return new(result.SelectMany(entry => entry.Lines).ToArray(), null);
    }

    private static List<Entry>? ReadEntries(IReadOnlyList<string> lines, RowListOrder order, out string? refusal)
    {
        refusal = null;
        var entries = new List<Entry>();
        string? previous = null;
        foreach (var line in lines)
        {
            var text = line.TrimEnd('\r', '\n');
            if (KeyOf(text) is not { } key)
            {
                refusal = $"\"{text.Trim()}\" is not a list row with a first column";
                return null;
            }
            if (order != RowListOrder.None)
            {
                var sortKey = SortKey(key, order);
                if (previous is not null && Comparer(order).Compare(previous, sortKey) > 0)
                {
                    refusal = $"the list is not in the registered order at \"{key}\"";
                    return null;
                }
                previous = sortKey;
            }
            if (Find(entries, key) is { } known) known.Lines.Add(line);
            else entries.Add(new Entry(key, [line]));
        }
        return entries;
    }

    /// <summary>
    /// The first column, or null when the line is no row. A row with an empty
    /// first column has nothing that identifies it and counts as no row.
    /// </summary>
    private static string? KeyOf(string text)
    {
        var trimmed = text.Trim();
        string key;
        if (trimmed.Length > 1 && trimmed[0] == '|'
            && (trimmed[^1] == '|' || trimmed.Contains(" | ", StringComparison.Ordinal)))
            key = CellBorder().Split(trimmed[1..], 2)[0];
        else if (text.Contains('\t'))
            key = text[..text.IndexOf('\t')];
        else if (text.Contains(" | ", StringComparison.Ordinal))
            key = text[..text.IndexOf(" | ", StringComparison.Ordinal)];
        else
            return null;
        key = key.Trim();
        return key.Length == 0 ? null : key;
    }

    private static string SortKey(string key, RowListOrder order)
        => order == RowListOrder.IgnoreCase ? Markup().Replace(key, string.Empty).Trim() : key;

    private static StringComparer Comparer(RowListOrder order)
        => order == RowListOrder.IgnoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private static Entry? Find(List<Entry> entries, string key)
        => entries.Find(entry => entry.Key == key);

    private static bool Same(Entry? left, Entry? right)
        => left is null || right is null ? left is null && right is null : left.Lines.SequenceEqual(right.Lines);
}
