using System.Text.RegularExpressions;

namespace AgentStudio.Pipeline;

/// <summary>Evaluates the VSTest properties used by the review planner for source estimates.</summary>
internal static class DotNetReviewCaseFilter
{
    private static readonly Regex Term = new(
        @"\A(?<property>FullyQualifiedName|Category)(?<op>!=|!~|=|~)(?<value>[\w.]+)\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static Func<DotNetReviewCase, bool?>? Parse(string? expression)
    {
        if (expression is null) return _ => true;
        // An explicit filter may come from a repository declaration. Bound
        // parsing and report unsupported expressions as missing estimates.
        var terms = new List<(char Operator, Func<DotNetReviewCase, bool?> Match)>();
        var groups = new List<(int Depth, char Operator)>();
        var pending = '\0';
        var depth = 0;
        var expectTerm = true;
        foreach (var token in Regex.Matches(expression, @"[^()&|]+|[()&|]").Select(match => match.Value.Trim()))
        {
            if (token.Length == 0) continue;
            if (token == "(" && expectTerm)
            {
                if (++depth > 32) return null;
                groups.Add((terms.Count, pending));
                pending = '\0';
            }
            else if (token == ")" && !expectTerm && depth > 0)
            {
                var group = groups[^1];
                groups.RemoveAt(groups.Count - 1);
                var match = Combine(terms, group.Depth);
                terms.RemoveRange(group.Depth, terms.Count - group.Depth);
                terms.Add((group.Operator, match));
                depth--;
            }
            else if ((token is "&" or "|") && !expectTerm)
            {
                pending = token[0];
                expectTerm = true;
                continue;
            }
            else if (expectTerm && ParseTerm(token) is { } match)
            {
                terms.Add((pending, match));
                pending = '\0';
                expectTerm = false;
            }
            else return null;
        }
        return expectTerm || depth != 0 ? null : Combine(terms, 0);
    }

    private static Func<DotNetReviewCase, bool?> Combine(
        List<(char Operator, Func<DotNetReviewCase, bool?> Match)> terms, int start)
    {
        var alternatives = new List<List<Func<DotNetReviewCase, bool?>>> { new() };
        for (var index = start; index < terms.Count; index++)
        {
            var (op, match) = terms[index];
            if (op == '|') alternatives.Add([]);
            alternatives[^1].Add(match);
        }
        return test =>
        {
            bool? result = false;
            foreach (var group in alternatives)
            {
                bool? matches = true;
                foreach (var match in group)
                {
                    matches &= match(test);
                    if (matches == false) break;
                }
                result |= matches;
                if (result == true) break;
            }
            return result;
        };
    }

    private static Func<DotNetReviewCase, bool?>? ParseTerm(string text)
    {
        var term = Term.Match(text);
        if (!term.Success) return null;
        var op = term.Groups["op"].Value;
        var value = term.Groups["value"].Value;
        var byName = term.Groups["property"].Value.Equals("FullyQualifiedName", StringComparison.OrdinalIgnoreCase);
        bool Compare(string actual) => op.EndsWith('~')
            ? actual.Contains(value, StringComparison.OrdinalIgnoreCase)
            : actual.Equals(value, StringComparison.OrdinalIgnoreCase);
        var negate = op.StartsWith('!');
        return test =>
        {
            if (byName) return Compare(test.Name) != negate;
            if (test.Categories.Any(category => category is not null && Compare(category))) return !negate;
            if (test.Categories.Contains(null)) return null;
            return negate;
        };
    }
}
