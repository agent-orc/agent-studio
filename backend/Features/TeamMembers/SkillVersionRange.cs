using System.Globalization;
using System.Text.RegularExpressions;

namespace AgentStudio.TeamMembers;

/// <summary>
/// Evaluates a version range in the role declaration grammar
/// (<see cref="RoleSkillValidator.IsRange"/>) against a concrete Semantic
/// Versioning 2.0.0 version. Comparators follow the npm desugaring: partial
/// versions and wildcards widen to the covered interval, <c>^</c> keeps the
/// leftmost nonzero part, <c>~</c> keeps the minor version, and a prerelease
/// version matches only a comparator set that names a prerelease of the same
/// major, minor and patch.
/// </summary>
internal static partial class SkillVersionRange
{
    private readonly record struct Version(long Major, long Minor, long Patch, IReadOnlyList<string> Prerelease)
    {
        internal bool SameCore(Version other) => (Major, Minor, Patch) == (other.Major, other.Minor, other.Patch);
    }

    private readonly record struct Comparator(string Operator, Version Version);

    [GeneratedRegex(@"\A(?:[xX*]|0|[1-9][0-9]*)(?:\.(?:[xX*]|0|[1-9][0-9]*))?(?:\.(?:[xX*]|0|[1-9][0-9]*)(?:-[0-9A-Za-z.-]+)?(?:\+[0-9A-Za-z.-]+)?)?\z")]
    private static partial Regex PartialPattern();

    [GeneratedRegex(@"\G[ \t]*(?<op><=|>=|<|>|=|\^|~)?[ \t]*(?<version>[^ \t]+)")]
    private static partial Regex ComparatorPattern();

    [GeneratedRegex(@"\A(?<low>[^ \t]+)[ \t]+-[ \t]+(?<high>[^ \t]+)\z")]
    private static partial Regex HyphenPattern();

    /// <summary>True when <paramref name="version"/> satisfies <paramref name="range"/>.
    /// A malformed range or version satisfies nothing.</summary>
    internal static bool Satisfies(string? range, string? version)
    {
        if (!RoleSkillValidator.IsRange(range) || !RoleSkillValidator.IsVersion(version)) return false;
        var candidate = Parse(version!)!.Value.Version;
        foreach (var alternative in range!.Split("||", StringSplitOptions.TrimEntries))
        {
            var set = ComparatorSet(alternative);
            if (set is not null && set.All(comparator => Test(comparator, candidate))
                && (candidate.Prerelease.Count == 0
                    || set.Any(comparator => comparator.Version.Prerelease.Count > 0 && comparator.Version.SameCore(candidate))))
                return true;
        }
        return false;
    }

    /// <summary>Semantic Versioning 2.0.0 precedence of two valid concrete versions.</summary>
    internal static int CompareVersions(string left, string right) =>
        Compare(Parse(left)!.Value.Version, Parse(right)!.Value.Version);

    private static List<Comparator>? ComparatorSet(string alternative)
    {
        var set = new List<Comparator>();
        if (HyphenPattern().Match(alternative) is { Success: true } hyphen)
        {
            var low = Parse(hyphen.Groups["low"].Value);
            var high = Parse(hyphen.Groups["high"].Value);
            if (low is null || high is null) return null;
            if (low.Value.Parts > 0) set.Add(new(">=", low.Value.Version));
            if (high.Value.Parts == 3) set.Add(new("<=", high.Value.Version));
            else if (high.Value.Parts > 0) set.Add(new("<", Bump(high.Value.Version, high.Value.Parts)));
            return set;
        }

        var position = 0;
        while (position < alternative.Length)
        {
            var match = ComparatorPattern().Match(alternative, position);
            if (!match.Success) return null;
            position = match.Index + match.Length;
            var parsed = Parse(match.Groups["version"].Value);
            if (parsed is null) return null;
            if (!Desugar(match.Groups["op"].Value, parsed.Value.Version, parsed.Value.Parts, set)) return null;
        }
        return set;
    }

    // Parts is the number of concrete numeric parts before the first wildcard.
    private static (Version Version, int Parts)? Parse(string text)
    {
        if (!PartialPattern().IsMatch(text)) return null;
        var core = text.Split('+')[0];
        var dash = core.IndexOf('-');
        var prerelease = dash < 0 ? [] : core[(dash + 1)..].Split('.');
        var numbers = (dash < 0 ? core : core[..dash]).Split('.');
        var parts = 0;
        var values = new long[3];
        while (parts < numbers.Length && numbers[parts] is not ("x" or "X" or "*"))
        {
            if (!long.TryParse(numbers[parts], NumberStyles.None, CultureInfo.InvariantCulture, out values[parts])) return null;
            parts++;
        }
        return (new(values[0], values[1], values[2], parts == 3 ? prerelease : []), parts);
    }

    private static bool Desugar(string op, Version version, int parts, List<Comparator> set)
    {
        switch (op)
        {
            case "" or "=" when parts == 3:
                set.Add(new("=", version));
                break;
            case "" or "=" or ">=":
                if (parts > 0) set.Add(new(">=", version));
                if (op != ">=" && parts > 0) set.Add(new("<", Bump(version, parts)));
                break;
            case "<":
                // "<*" excludes every version.
                set.Add(new("<", parts == 0 ? new(0, 0, 0, ["0"]) : version with { Prerelease = parts == 3 ? version.Prerelease : ["0"] }));
                break;
            case "<=":
                if (parts == 3) set.Add(new("<=", version));
                else if (parts > 0) set.Add(new("<", Bump(version, parts)));
                break;
            case ">":
                if (parts == 3) set.Add(new(">", version));
                else set.Add(parts == 0 ? new("<", new(0, 0, 0, ["0"])) : new(">=", Bump(version, parts) with { Prerelease = [] }));
                break;
            case "~":
                if (parts > 0) set.Add(new(">=", version));
                if (parts > 0) set.Add(new("<", Bump(version, Math.Min(parts, 2))));
                break;
            case "^":
                if (parts == 0) break;
                set.Add(new(">=", version));
                // Keep the leftmost nonzero part, or the last concrete part when all are zero.
                var keep = version.Major != 0 ? 1 : version.Minor != 0 || parts < 3 ? Math.Min(parts, 2) : 3;
                set.Add(new("<", Bump(version, keep)));
                break;
            default:
                return false;
        }
        return true;
    }

    // The first version above every version that shares the leading parts, as
    // a "-0" lower bound so prereleases of the next version stay excluded.
    private static Version Bump(Version version, int parts) => parts switch
    {
        1 => new(version.Major + 1, 0, 0, ["0"]),
        2 => new(version.Major, version.Minor + 1, 0, ["0"]),
        _ => new(version.Major, version.Minor, version.Patch + 1, ["0"]),
    };

    private static bool Test(Comparator comparator, Version version)
    {
        var order = Compare(version, comparator.Version);
        return comparator.Operator switch
        {
            "=" => order == 0,
            "<" => order < 0,
            "<=" => order <= 0,
            ">" => order > 0,
            _ => order >= 0,
        };
    }

    private static int Compare(Version left, Version right)
    {
        var core = (left.Major, left.Minor, left.Patch).CompareTo((right.Major, right.Minor, right.Patch));
        if (core != 0) return core;
        if (left.Prerelease.Count == 0 || right.Prerelease.Count == 0)
            return left.Prerelease.Count == 0 ? (right.Prerelease.Count == 0 ? 0 : 1) : -1;
        for (var index = 0; index < Math.Min(left.Prerelease.Count, right.Prerelease.Count); index++)
        {
            var a = left.Prerelease[index];
            var b = right.Prerelease[index];
            var aNumeric = long.TryParse(a, NumberStyles.None, CultureInfo.InvariantCulture, out var aValue);
            var bNumeric = long.TryParse(b, NumberStyles.None, CultureInfo.InvariantCulture, out var bValue);
            var result = (aNumeric, bNumeric) switch
            {
                (true, true) => aValue.CompareTo(bValue),
                (true, false) => -1,
                (false, true) => 1,
                _ => string.CompareOrdinal(a, b),
            };
            if (result != 0) return result;
        }
        return left.Prerelease.Count.CompareTo(right.Prerelease.Count);
    }
}
