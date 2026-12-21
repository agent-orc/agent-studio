using System.Text.RegularExpressions;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.OrchestrationDecisions;

public static class RunSkillPolicy
{
    public const int DefaultBudget = 6000;

    public static bool Matches(RunSkillPackage package, string mode, IEnumerable<string> paths)
    {
        if (!package.Modes.Contains(mode, StringComparer.Ordinal)) return false;
        var matchers = package.Paths.Select(CompileGlob).ToArray();
        return paths.Select(NormalizePath).OfType<string>()
            .Any(path => matchers.Any(matcher => matcher.IsMatch(path)));
    }

    public static string? NormalizePath(string path)
    {
        path = path.Trim().Replace('\\', '/');
        if (path.StartsWith("./", StringComparison.Ordinal)) path = path[2..];
        if (path.EndsWith("/**", StringComparison.Ordinal)) path = path[..^3];
        path = path.TrimEnd('/');
        return path.IndexOfAny([':', '*', '?', '\0']) < 0
            && path.Split('/').All(segment => segment is not ("" or "." or "..")) ? path : null;
    }

    internal static Regex CompileGlob(string glob)
    {
        var segments = glob.Split('/');
        segments = segments.Where((segment, index) => segment != "**" || index == 0 || segments[index - 1] != "**")
            .ToArray();
        var pattern = "\\A";
        for (var index = 0; index < segments.Length; index++)
        {
            var segment = segments[index];
            if (segment == "**")
            {
                pattern += (index, index == segments.Length - 1) switch
                {
                    (0, true) => ".*",
                    (_, true) => "(?:/[^/]+)*",
                    (0, false) => "(?:[^/]+/)*",
                    _ => "(?:/[^/]+)*/",
                };
                continue;
            }

            if (index > 0 && segments[index - 1] != "**") pattern += "/";
            pattern += Regex.Escape(segment).Replace(@"\*", "[^/]*").Replace(@"\?", "[^/]");
        }

        return new Regex(pattern + "\\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    }

    public static IReadOnlyList<RunSkillCandidate> ApplyBudget(
        IEnumerable<RunSkillCandidate> candidates, int remaining = DefaultBudget)
    {
        var result = new List<RunSkillCandidate>();
        foreach (var candidate in candidates)
        {
            if (candidate.Reason is not (RunSkillSelection.Included or RunSkillSelection.Extension)
                || candidate.TokenCount is not { } tokens)
            {
                result.Add(candidate);
                continue;
            }
            if (tokens > remaining)
            {
                result.Add(candidate with { Reason = RunSkillSelection.OmittedBudget });
                continue;
            }
            remaining -= tokens;
            result.Add(candidate);
        }
        return result;
    }

    public static string? AdmissionFailure(IEnumerable<RunSkillCandidate> candidates) =>
        candidates.Any(candidate => candidate.Reason == RunSkillSelection.OmittedBudget)
            ? RunSkillSelection.Overflow : null;

    public static IReadOnlyList<RunSkillCandidate> Delivery(
        RunSkillSelection selection, IReadOnlyList<string> changedPaths)
    {
        var candidates = selection.Receipt.Candidates;
        var missing = candidates.Where(candidate => candidate.Reason == "excluded-trigger"
            && Matches(selection.Packages.Single(package => package.SkillId == candidate.SkillId),
                selection.Receipt.Mode, changedPaths))
            .Select(candidate => candidate with { Reason = RunSkillSelection.Extension });
        var used = candidates.Where(candidate => candidate.Reason == RunSkillSelection.Included)
            .Sum(candidate => candidate.TokenCount ?? 0);
        return ApplyBudget(missing, DefaultBudget - used);
    }
}
