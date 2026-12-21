using System.Globalization;
using System.Numerics;

namespace AgentStudio.TeamMembers;

/// <summary>
/// AGT-5258: decides whether a concrete Semantic Versioning 2.0.0 version lies inside a role
/// skill range (<see cref="RoleSkillDeclaration.Version"/>). The grammar is the one
/// <see cref="RoleSkillValidator"/> accepts; the meaning of each comparator follows the npm
/// semver ranges the contract names (caret, tilde, X-ranges, hyphen ranges and <c>||</c>).
/// A prerelease version satisfies a set only when a comparator of that set carries a
/// prerelease on the same major, minor and patch. A malformed range or version is outside.
/// </summary>
internal static class SkillVersionRange
{
    internal static bool Satisfies(string? range, string? version)
    {
        if (!RoleSkillValidator.IsVersion(version) || !RoleSkillValidator.IsRange(range)) return false;
        var concrete = Parse(version!)!;
        foreach (var alternative in range!.Split("||", StringSplitOptions.TrimEntries))
        {
            var comparators = Comparators(alternative);
            if (comparators is null || !comparators.All(comparator => comparator.Test(concrete))) continue;
            if (concrete.Prerelease.Length == 0 || comparators.Any(comparator => comparator.Version is { } bound
                    && bound.Prerelease.Length > 0 && bound.Core == concrete.Core))
                return true;
        }
        return false;
    }

    private sealed record Version(BigInteger Major, BigInteger Minor, BigInteger Patch, string[] Prerelease)
        : IComparable<Version>
    {
        internal (BigInteger, BigInteger, BigInteger) Core => (Major, Minor, Patch);

        public int CompareTo(Version? other)
        {
            if (other is null) return 1;
            var core = Major != other.Major ? Major.CompareTo(other.Major)
                : Minor != other.Minor ? Minor.CompareTo(other.Minor) : Patch.CompareTo(other.Patch);
            if (core != 0) return core;
            if (Prerelease.Length == 0 || other.Prerelease.Length == 0)
                return other.Prerelease.Length.CompareTo(Prerelease.Length);
            for (var index = 0; index < Math.Min(Prerelease.Length, other.Prerelease.Length); index++)
            {
                var order = CompareIdentifier(Prerelease[index], other.Prerelease[index]);
                if (order != 0) return order;
            }
            return Prerelease.Length.CompareTo(other.Prerelease.Length);
        }

        private static int CompareIdentifier(string left, string right)
        {
            var leftNumber = left.All(char.IsAsciiDigit);
            var rightNumber = right.All(char.IsAsciiDigit);
            if (leftNumber && rightNumber)
                return BigInteger.Parse(left, CultureInfo.InvariantCulture).CompareTo(BigInteger.Parse(right, CultureInfo.InvariantCulture));
            if (leftNumber != rightNumber) return leftNumber ? -1 : 1;
            return string.CompareOrdinal(left, right);
        }
    }

    /// <summary>A bound; a null version matches every version (<c>*</c>), and <c>Never</c> matches none.</summary>
    private sealed record Comparator(string Operator, Version? Version, bool Never = false)
    {
        internal bool Test(Version candidate)
        {
            if (Never) return false;
            if (Version is null) return true;
            var order = candidate.CompareTo(Version);
            return Operator switch
            {
                ">" => order > 0,
                ">=" => order >= 0,
                "<" => order < 0,
                "<=" => order <= 0,
                _ => order == 0,
            };
        }
    }

    /// <summary>A partial version: missing or wildcard parts are null, and a prerelease requires a full version.</summary>
    private sealed record Partial(BigInteger? Major, BigInteger? Minor, BigInteger? Patch, string[] Prerelease)
    {
        internal Version Floor() => new(Major ?? 0, Minor ?? 0, Patch ?? 0, Patch is null ? [] : Prerelease);
    }

    private static Version? Parse(string text) =>
        ParsePartial(text) is { Major: { } major, Minor: { } minor, Patch: { } patch } partial
            ? new(major, minor, patch, partial.Prerelease) : null;

    private static Partial? ParsePartial(string text)
    {
        var build = text.IndexOf('+');
        if (build >= 0) text = text[..build];
        var dash = text.IndexOf('-');
        var prerelease = dash >= 0 ? text[(dash + 1)..].Split('.') : [];
        var parts = (dash >= 0 ? text[..dash] : text).Split('.');
        if (parts.Length is < 1 or > 3) return null;
        var numbers = new BigInteger?[3];
        for (var index = 0; index < parts.Length; index++)
        {
            if (parts[index] is "x" or "X" or "*") continue;
            if (!BigInteger.TryParse(parts[index], NumberStyles.None, CultureInfo.InvariantCulture, out var number))
                return null;
            // A number after a wildcard is not part of the grammar; the validator already rejects it.
            numbers[index] = number;
        }
        return new(numbers[0], numbers[1], numbers[2], prerelease);
    }

    private static IReadOnlyList<Comparator>? Comparators(string alternative)
    {
        var tokens = alternative.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 3 && tokens[1] == "-")
            return Hyphen(tokens[0], tokens[2]);
        var result = new List<Comparator>();
        for (var index = 0; index < tokens.Length; index++)
        {
            var token = tokens[index];
            var length = token.StartsWith(">=", StringComparison.Ordinal) || token.StartsWith("<=", StringComparison.Ordinal) ? 2
                : token.Length > 0 && token[0] is '>' or '<' or '=' or '^' or '~' ? 1 : 0;
            var op = token[..length];
            var operand = token[length..];
            // Spaces may follow the operator, so the version can be the next token.
            if (operand.Length == 0 && length > 0 && index + 1 < tokens.Length) operand = tokens[++index];
            if (ParsePartial(operand) is not { } partial) return null;
            result.AddRange(Expand(op, partial));
        }
        return result;
    }

    private static IReadOnlyList<Comparator>? Hyphen(string from, string to)
    {
        if (ParsePartial(from) is not { } lower || ParsePartial(to) is not { } upper) return null;
        var result = new List<Comparator> { new(">=", lower.Floor()) };
        if (upper.Major is null) return result;
        result.Add(upper.Patch is not null ? new("<=", upper.Floor()) : new("<", NextExcluded(upper)));
        return result;
    }

    private static IEnumerable<Comparator> Expand(string op, Partial partial)
    {
        var (major, minor, patch) = (partial.Major, partial.Minor, partial.Patch);
        switch (op)
        {
            case "^":
                if (major is null) return [new("", null)];
                var caretUpper = major != 0 || minor is null ? new Version(major.Value + 1, 0, 0, ["0"])
                    : minor != 0 || patch is null ? new Version(0, minor.Value + 1, 0, ["0"])
                    : new Version(0, 0, patch.Value + 1, ["0"]);
                return [new(">=", partial.Floor()), new("<", caretUpper)];
            case "~":
                if (major is null) return [new("", null)];
                var tildeUpper = minor is null ? new Version(major.Value + 1, 0, 0, ["0"])
                    : new Version(major.Value, minor.Value + 1, 0, ["0"]);
                return [new(">=", partial.Floor()), new("<", tildeUpper)];
            case ">":
                if (major is null) return [new(">", null, Never: true)];
                if (patch is not null) return [new(">", partial.Floor())];
                return [new(">=", NextExcluded(partial) with { Prerelease = [] })];
            case ">=":
                return major is null ? [new("", null)] : [new(">=", partial.Floor())];
            case "<":
                if (major is null) return [new("<", null, Never: true)];
                return [new("<", patch is not null ? partial.Floor() : partial.Floor() with { Prerelease = ["0"] })];
            case "<=":
                if (major is null) return [new("", null)];
                return [patch is not null ? new("<=", partial.Floor()) : new("<", NextExcluded(partial))];
            default:
                if (major is null) return [new("", null)];
                if (patch is not null) return [new("=", partial.Floor())];
                return [new(">=", partial.Floor()), new("<", NextExcluded(partial))];
        }
    }

    /// <summary>The first version above a partial, as the lowest prerelease: <c>1.2</c> gives <c>1.3.0-0</c>.</summary>
    private static Version NextExcluded(Partial partial) => partial.Minor is null
        ? new(partial.Major!.Value + 1, 0, 0, ["0"])
        : new(partial.Major!.Value, partial.Minor.Value + 1, 0, ["0"]);
}
